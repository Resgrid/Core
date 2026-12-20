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
	/// M0506 on a database built by the whole migration chain, the way a self-hosted or PostgreSQL install is built: every
	/// listed index ends up in place. On SQL Server the hosted case is staged too: before M0506 runs, two EF-era names are
	/// put back (IX_UserId on UserStates, IX_Invites_Code), which the guard must keep rather than index twice, and a
	/// filtered index on PushUris(UserId), which must not count. Calls already has IX_Calls_DepartmentId_LoggedOn from the
	/// chain, so (DepartmentId, State, IsDeleted) is only satisfied by its whole key prefix. Down removes only what M0506
	/// built, and Up builds it all again.
	/// </summary>
	[TestFixture(true), TestFixture(false), NonParallelizable]
	public sealed class HostedParityIndexDatabaseTests(bool postgres)
	{
		/// <summary>The migration before M0506 (MigrateDown keeps it and everything earlier).</summary>
		private const long Before = 505;

		[Test]
		public async Task Builds_the_hosted_indexes_on_a_migrated_database_keeps_existing_ones_and_rolls_back_only_its_own()
		{
			var server = Environment.GetEnvironmentVariable(postgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(server))
				Assert.Ignore("Set the isolated database test connection.");
			if (postgres)
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

			var database = "hosted_parity_" + Guid.NewGuid().ToString("N");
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

				var indexes = postgres ? M0506_AddHostedParityIndexesPg.Indexes : M0506_AddHostedParityIndexes.Indexes;
				var names = indexes.Select(i => postgres ? M0506_AddHostedParityIndexesPg.IndexName(i) : M0506_AddHostedParityIndexes.IndexName(i)).ToList();

				runner.MigrateUp(Before);

				var beforeM0506 = await IndexesAsync(Connect(connection));
				beforeM0506.Select(i => i.Name).Should().NotIntersectWith(names, "no earlier migration builds an M0506 name");
				if (!postgres)
				{
					beforeM0506.Where(i => i.Table == "Calls" && i.KeyColumns[0] == "DepartmentId").Should().NotBeEmpty(
						"the chain indexes Calls by DepartmentId alone, which must not satisfy the three-column guard");

					await using var db = Connect(connection);
					await db.ExecuteAsync(@"
						CREATE INDEX [IX_UserId] ON [UserStates] ([UserId]);
						CREATE INDEX [IX_Invites_Code] ON [Invites] ([Code]);
						CREATE INDEX [IX_PushUris_UserId_Filtered] ON [PushUris] ([UserId]) WHERE [UserId] IS NOT NULL;");
				}

				runner.MigrateUp();

				var built = await IndexesAsync(Connect(connection));
				foreach (var index in indexes)
				{
					built.Should().Contain(i => i.Table.Equals(index.Table, StringComparison.OrdinalIgnoreCase) && !i.Filtered
						&& i.KeyColumns.Take(index.Columns.Length).SequenceEqual(index.Columns, StringComparer.OrdinalIgnoreCase),
						$"{index.Table} needs an index leading with {string.Join(", ", index.Columns)}");
				}

				if (postgres)
				{
					built.Select(i => i.Name).Should().Contain(names);
				}
				else
				{
					built.Where(i => i.Table == "UserStates" && i.KeyColumns[0] == "UserId").Select(i => i.Name)
						.Should().Equal(new[] { "IX_UserId" }, "a key prefix indexed under another name is not indexed twice");
					built.Where(i => i.Table == "Invites" && i.KeyColumns[0] == "Code").Select(i => i.Name)
						.Should().Equal(new[] { "IX_Invites_Code" });
					built.Where(i => i.Table == "PushUris" && i.KeyColumns[0] == "UserId").Select(i => i.Name)
						.Should().BeEquivalentTo(new[] { "IX_PushUris_UserId", "IX_PushUris_UserId_Filtered" }, "a filtered index does not count");
					built.Select(i => i.Name).Should().Contain("IX_Calls_DepartmentId_State_IsDeleted");
					built.Select(i => i.Name).Should().Contain(names.Except(new[] { "IX_UserStates_UserId", "IX_Invites_Code" }));
				}

				runner.MigrateDown(Before);

				var afterDown = await IndexesAsync(Connect(connection));
				afterDown.Select(i => i.Name).Should().NotIntersectWith(names.Except(postgres ? Array.Empty<string>() : M0506_AddHostedParityIndexes.SharedWithHosted),
					"Down drops what M0506 built");
				afterDown.Select(i => (i.Table, i.Name)).Should().BeEquivalentTo(beforeM0506.Select(i => (i.Table, i.Name))
					.Concat(postgres ? Array.Empty<(string, string)>() : new[] { ("UserStates", "IX_UserId"), ("Invites", "IX_Invites_Code"), ("PushUris", "IX_PushUris_UserId_Filtered") }),
					"Down leaves every index it did not build, including the EF-era names it found in place");

				runner.MigrateUp();

				var again = await IndexesAsync(Connect(connection));
				again.Select(i => (i.Table, i.Name)).Should().BeEquivalentTo(built.Select(i => (i.Table, i.Name)), "Up after Down builds the same set");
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
