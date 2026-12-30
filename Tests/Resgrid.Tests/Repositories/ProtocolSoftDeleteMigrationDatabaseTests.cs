using System;
using System.Data.Common;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Protocols plan D14 (§25.5): M0333 makes dispatch protocols soft deleted and takes ON DELETE CASCADE off the CallProtocols →
	/// DispatchProtocols foreign key, so deleting a protocol can never rewrite the calls that cited it; M0334 marks old trainings notified.
	/// Runs every migration on a fresh database of each engine (the PostgreSQL twins had only been read, never run), then rolls back to
	/// M0332 (the cascade returns, the columns go) and applies again. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION /
	/// RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ProtocolSoftDeleteMigrationDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "protocols_d14_";

		private string _master, _connection, _database;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private ServiceProvider Runner() => new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
		{
			if (IsPostgres) r.AddPostgres11_0().WithGlobalConnectionString(_connection).ScanIn(typeof(M0001_InitialMigrationPg).Assembly).For.All();
			else r.AddSqlServer().WithGlobalConnectionString(_connection).ScanIn(typeof(M0001_InitialMigration).Assembly).For.All();
		}).BuildServiceProvider(false);

		[OneTimeSetUp]
		public async Task Migrate_an_isolated_database()
		{
			_master = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(_master)) Assert.Ignore("Set a test connection to run real database checks.");
			if (IsPostgres) AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

			_database = Prefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master))
				await master.ExecuteAsync("CREATE DATABASE " + _database);
			_connection = IsPostgres
				? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;

			using var runner = Runner();
			using var scope = runner.CreateScope();
			scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		[OneTimeTearDown]
		public async Task Remove_only_this_fixture_database()
		{
			if (_database == null) return;
			if (!_database.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(Prefix.Length), "N", out _))
				throw new InvalidOperationException("Unexpected test database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? $"DROP DATABASE IF EXISTS {_database} WITH (FORCE)" : $"ALTER DATABASE {_database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {_database}");
		}

		/// <summary>The CallProtocols → DispatchProtocols foreign keys' delete actions ("cascade" or "none").</summary>
		private async Task<string[]> DeleteActionsAsync()
		{
			await using var database = Connect(_connection);
			var actions = IsPostgres
				? await database.QueryAsync<string>(@"SELECT CASE c.confdeltype WHEN 'c' THEN 'cascade' WHEN 'a' THEN 'none' ELSE c.confdeltype::text END
					FROM pg_constraint c WHERE c.contype = 'f' AND c.conrelid = 'public.callprotocols'::regclass AND c.confrelid = 'public.dispatchprotocols'::regclass")
				: await database.QueryAsync<string>(@"SELECT CASE fk.delete_referential_action WHEN 1 THEN 'cascade' WHEN 0 THEN 'none' ELSE fk.delete_referential_action_desc END
					FROM sys.foreign_keys fk WHERE fk.parent_object_id = OBJECT_ID('dbo.CallProtocols') AND fk.referenced_object_id = OBJECT_ID('dbo.DispatchProtocols')");
			return actions.AsList().ToArray();
		}

		private async Task<int> SoftDeleteColumnsAsync()
		{
			await using var database = Connect(_connection);
			return IsPostgres
				? await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM information_schema.columns WHERE table_name = 'dispatchprotocols' AND column_name IN ('isdeleted', 'deletedon')")
				: await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.DispatchProtocols') AND name IN ('IsDeleted', 'DeletedOn')");
		}

		[Test]
		public async Task After_every_migration_the_call_key_has_no_cascade_and_protocols_soft_delete()
		{
			(await DeleteActionsAsync()).Should().Equal(new[] { "none" }, "deleting a protocol must never delete it from the calls that cited it");
			(await SoftDeleteColumnsAsync()).Should().Be(2);
		}

		[Test]
		public async Task M0333_and_M0334_roll_back_and_apply_again()
		{
			using var runner = Runner();
			using var scope = runner.CreateScope();
			var migrations = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();

			migrations.MigrateDown(332);
			(await DeleteActionsAsync()).Should().Equal(new[] { "cascade" }, "M0333's down restores the key as M0001 made it");
			(await SoftDeleteColumnsAsync()).Should().Be(0);

			migrations.MigrateUp();
			(await DeleteActionsAsync()).Should().Equal("none");
			(await SoftDeleteColumnsAsync()).Should().Be(2);
		}
	}
}
