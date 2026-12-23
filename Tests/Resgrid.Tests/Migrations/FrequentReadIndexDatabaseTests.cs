using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;

namespace Resgrid.Tests.Migrations
{
	/// <summary>
	/// M0508 on a database built by the whole migration chain: every listed index ends up in place, one already there under
	/// another name is kept and not doubled, Down removes only what M0508 built and Up builds it again.
	/// </summary>
	[TestFixture(true), TestFixture(false), NonParallelizable]
	public sealed class FrequentReadIndexDatabaseTests(bool postgres)
	{
		/// <summary>The migration before M0508 (MigrateDown keeps it and everything earlier).</summary>
		private const long Before = 507;

		[Test]
		public async Task Builds_the_listed_indexes_keeps_an_existing_one_and_rolls_back_only_its_own()
		{
			var server = Environment.GetEnvironmentVariable(postgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(server))
				Assert.Ignore("Set the isolated database test connection.");
			if (postgres)
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

			var database = "frequent_read_" + Guid.NewGuid().ToString("N");
			DbConnection Connect(string value) => postgres ? new NpgsqlConnection(value) : new SqlConnection(value);
			await using (var master = Connect(server))
				await master.ExecuteAsync("CREATE DATABASE " + database);
			var connection = postgres
				? new NpgsqlConnectionStringBuilder(server) { Database = database, Pooling = false }.ConnectionString
				: new SqlConnectionStringBuilder(server) { InitialCatalog = database, Pooling = false }.ConnectionString;

			try
			{
				if (postgres)
				{
					await using var db = Connect(connection);
					await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext");
				}

				using var provider = new ServiceCollection().AddFluentMigratorCore()
					.ConfigureRunner(r =>
					{
						if (postgres) r.AddPostgres11_0().WithGlobalConnectionString(connection).ScanIn(typeof(M0001_InitialMigrationPg).Assembly).For.All();
						else r.AddSqlServer().WithGlobalConnectionString(connection).ScanIn(typeof(M0001_InitialMigration).Assembly).For.All();
					})
					.BuildServiceProvider(false);
				using var scope = provider.CreateScope();
				var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();

				var indexes = postgres ? M0508_AddFrequentReadIndexesPg.Indexes : M0508_AddFrequentReadIndexes.Indexes;
				var names = indexes.Select(i => postgres ? M0506_AddHostedParityIndexesPg.IndexName(i) : M0506_AddHostedParityIndexes.IndexName(i)).ToList();

				runner.MigrateUp(Before);

				(await IndexesAsync(Connect(connection))).Select(i => i.Name).Should().NotIntersectWith(names, "no earlier migration builds an M0508 name");
				// What automatic tuning leaves on the hosted database: the same key under a name no migration knows.
				await using (var db = Connect(connection))
					await db.ExecuteAsync(postgres
						? "CREATE INDEX nci_auto_actionlogs ON actionlogs (departmentid, timestamp)"
						: "CREATE INDEX [nci_auto_ActionLogs] ON [ActionLogs] ([DepartmentId], [Timestamp])");
				var before = await IndexesAsync(Connect(connection));

				runner.MigrateUp(508);

				var built = await IndexesAsync(Connect(connection));
				foreach (var index in indexes)
				{
					built.Should().Contain(i => i.Table.Equals(index.Table, StringComparison.OrdinalIgnoreCase) && !i.Filtered
						&& i.KeyColumns.Take(index.Columns.Length).SequenceEqual(index.Columns, StringComparer.OrdinalIgnoreCase),
						$"{index.Table} needs an index leading with {string.Join(", ", index.Columns)}");
				}
				if (!postgres)
				{
					built.Where(i => i.Table == "ActionLogs" && i.KeyColumns.Length >= 2 && i.KeyColumns[0] == "DepartmentId" && i.KeyColumns[1] == "Timestamp")
						.Select(i => i.Name).Should().Equal(new[] { "nci_auto_ActionLogs" }, "a key already indexed under another name is not indexed twice");
				}
				built.Select(i => i.Name).Should().Contain(names.Skip(postgres ? 0 : 1));

				runner.MigrateDown(Before);

				(await IndexesAsync(Connect(connection))).Select(i => (i.Table, i.Name)).Should().BeEquivalentTo(before.Select(i => (i.Table, i.Name)),
					"Down removes what M0508 built and nothing else");

				runner.MigrateUp(508);

				(await IndexesAsync(Connect(connection))).Select(i => (i.Table, i.Name)).Should().BeEquivalentTo(built.Select(i => (i.Table, i.Name)));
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

		private sealed record IndexRow(string Table, string Name, string[] KeyColumns, bool Filtered);

		private async Task<List<IndexRow>> IndexesAsync(DbConnection db)
		{
			await using (db)
			{
				var rows = postgres
					? await db.QueryAsync<(string Table, string Name, string Column, int Ordinal, bool Filtered)>(@"
						SELECT t.relname, i.relname, a.attname, k.ordinality::int, x.indpred IS NOT NULL
						FROM pg_index x
						JOIN pg_class i ON i.oid = x.indexrelid
						JOIN pg_class t ON t.oid = x.indrelid
						JOIN pg_namespace n ON n.oid = t.relnamespace
						CROSS JOIN LATERAL unnest(x.indkey::int2[]) WITH ORDINALITY AS k(attnum, ordinality)
						JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
						WHERE n.nspname = current_schema() AND NOT x.indisprimary AND k.ordinality <= x.indnkeyatts")
					: await db.QueryAsync<(string Table, string Name, string Column, int Ordinal, bool Filtered)>(@"
						SELECT t.name, i.name, c.name, CAST(ic.key_ordinal AS int), i.has_filter
						FROM sys.indexes i
						JOIN sys.tables t ON t.object_id = i.object_id
						JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
						JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
						WHERE i.is_primary_key = 0 AND i.type IN (1, 2)");

				return rows.GroupBy(r => (r.Table, r.Name))
					.Select(g => new IndexRow(g.Key.Table, g.Key.Name, g.OrderBy(r => r.Ordinal).Select(r => r.Column).ToArray(), g.First().Filtered))
					.ToList();
			}
		}
	}
}
