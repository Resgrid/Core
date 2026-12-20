using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using FluentMigrator;
using FluentMigrator.Runner;
using FluentMigrator.Runner.Initialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Npgsql;
using NUnit.Framework;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;

namespace Resgrid.Tests.Migrations
{
	/// <summary>
	/// M0504 against a real database: an index is built where no index leads with the parent key, and on SQL Server a
	/// parent key already indexed under an EF-era name (the hosted database's IX_CallId) is left as it is, so the hosted
	/// database builds only MessageRecipients. Down removes only what M0504 built.
	/// </summary>
	[TestFixture(true), TestFixture(false), NonParallelizable]
	public sealed class CascadeParentKeyIndexDatabaseTests(bool postgres)
	{
		[Test]
		public async Task Builds_missing_parent_key_indexes_keeps_existing_ones_and_rolls_back_only_its_own()
		{
			var server = Environment.GetEnvironmentVariable(postgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(server))
				Assert.Ignore("Set the isolated database test connection.");

			var database = "cascade_indexes_" + Guid.NewGuid().ToString("N");
			DbConnection Connect(string value) => postgres ? new NpgsqlConnection(value) : new SqlConnection(value);
			await using (var master = Connect(server))
				await master.ExecuteAsync("CREATE DATABASE " + database);
			var connection = postgres
				? new NpgsqlConnectionStringBuilder(server) { Database = database, Pooling = false }.ConnectionString
				: new SqlConnectionStringBuilder(server) { InitialCatalog = database, Pooling = false }.ConnectionString;

			try
			{
				var indexes = postgres ? M0504_AddCascadeParentKeyIndexesPg.Indexes : M0504_AddCascadeParentKeyIndexes.Indexes;
				await using (var db = Connect(connection))
				{
					foreach (var index in indexes)
					{
						var columns = string.Join(", ", index.Columns.Select(c => c.Equals("userid", StringComparison.OrdinalIgnoreCase)
							? $"{c} varchar(128) NOT NULL" : $"{c} int NOT NULL"));
						await db.ExecuteAsync(postgres
							? $"CREATE TABLE {index.Table} (id serial PRIMARY KEY, {columns});"
							: $"CREATE TABLE [{index.Table}] ([Id] int IDENTITY(1,1) PRIMARY KEY, {columns});");
					}

					if (!postgres)
						await db.ExecuteAsync("CREATE INDEX [IX_CallId] ON [CallDispatches] ([CallId]);");
				}

				var source = new Mock<IMigrationSource>();
				source.Setup(s => s.GetMigrations()).Returns(new IMigration[]
				{
					postgres ? new M0504_AddCascadeParentKeyIndexesPg() : new M0504_AddCascadeParentKeyIndexes()
				});
				using var provider = new ServiceCollection().AddFluentMigratorCore()
					.ConfigureRunner(r =>
					{
						if (postgres) r.AddPostgres();
						else r.AddSqlServer();
						r.WithGlobalConnectionString(connection);
					})
					.AddSingleton(source.Object)
					.BuildServiceProvider();
				using var scope = provider.CreateScope();
				var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();

				runner.MigrateUp();

				var built = await IndexesAsync(Connect(connection));
				foreach (var index in indexes)
				{
					built.Should().Contain(i => i.Table.Equals(index.Table, StringComparison.OrdinalIgnoreCase)
						&& i.LeadingColumn.Equals(index.Columns[0], StringComparison.OrdinalIgnoreCase),
						$"{index.Table} needs an index leading with {index.Columns[0]}");
				}

				var messageRecipients = built.Single(i => i.Table.Equals("MessageRecipients", StringComparison.OrdinalIgnoreCase));
				messageRecipients.KeyColumns.Should().Equal(postgres ? new[] { "messageid", "userid" } : new[] { "MessageId", "UserId" });

				if (!postgres)
				{
					built.Where(i => i.Table == "CallDispatches").Select(i => i.Name).Should().Equal(new[] { "IX_CallId" },
						"a parent key indexed under another name is not indexed twice");
				}

				runner.MigrateDown(0);

				var afterDown = await IndexesAsync(Connect(connection));
				if (postgres)
					afterDown.Should().BeEmpty();
				else
					afterDown.Select(i => i.Name).Should().Equal(new[] { "IX_CallId" }, "Down drops only the indexes M0504 built");
			}
			finally
			{
				NpgsqlConnection.ClearAllPools();
				SqlConnection.ClearAllPools();
				await using var master = Connect(server);
				await master.ExecuteAsync(postgres
					? $"DROP DATABASE IF EXISTS {database} WITH (FORCE)"
					: $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
			}
		}

		private sealed record IndexRow(string Table, string Name, string LeadingColumn, string[] KeyColumns);

		private async Task<List<IndexRow>> IndexesAsync(DbConnection db)
		{
			await using (db)
			{
				var rows = postgres
					? await db.QueryAsync<(string Table, string Name, string Column, int Ordinal)>(@"
						SELECT t.relname, i.relname, a.attname, k.ordinality::int
						FROM pg_index x
						JOIN pg_class i ON i.oid = x.indexrelid
						JOIN pg_class t ON t.oid = x.indrelid
						JOIN pg_namespace n ON n.oid = t.relnamespace
						CROSS JOIN LATERAL unnest(x.indkey::int2[]) WITH ORDINALITY AS k(attnum, ordinality)
						JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
						WHERE n.nspname = current_schema() AND NOT x.indisprimary AND t.relname <> 'VersionInfo'")
					: await db.QueryAsync<(string Table, string Name, string Column, int Ordinal)>(@"
						SELECT t.name, i.name, c.name, CAST(ic.key_ordinal AS int)
						FROM sys.indexes i
						JOIN sys.tables t ON t.object_id = i.object_id
						JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
						JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
						WHERE i.is_primary_key = 0 AND i.type > 0 AND t.name <> 'VersionInfo'");

				return rows.GroupBy(r => (r.Table, r.Name))
					.Select(g =>
					{
						var columns = g.OrderBy(r => r.Ordinal).Select(r => r.Column).ToArray();
						return new IndexRow(g.Key.Table, g.Key.Name, columns[0], columns);
					})
					.ToList();
			}
		}
	}
}
