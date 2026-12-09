using System;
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
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for the Workforce Pro SM8 bids and seniority schema on both engines: M0460 creates the seniority, policy, round,
	/// option, bidder, pick-ledger and seat-holder tables, seeds Workforce.Bids off and adds the time-off source key; the database itself keeps
	/// a pick request id and a time-off source key unique (the idempotency the service relies on) while letting rows without one repeat; and
	/// rolling back removes exactly what M0460 added. Tables the migration touches but does not own are stand-ins. Set
	/// RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftBidsMigrationsDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "shift_bids_migrations_";

		private static readonly string[] BidTables =
		{
			"WorkforceMemberSeniorities", "WorkforceSeniorityPolicies", "WorkforceBidRounds", "WorkforceBidOptions", "WorkforceBidders", "WorkforceBidPicks",
			"WorkforcePositionHolders"
		};

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Name(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private IMigration[] Migrations() => IsPostgres ? new IMigration[] { new M0460_AddShiftBidsPg() } : new IMigration[] { new M0460_AddShiftBids() };

		[OneTimeSetUp]
		public async Task Create_isolated_database()
		{
			_master = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(_master)) Assert.Ignore("Set a test connection to run real database checks.");

			if (IsPostgres) AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

			_previous = DataConfig.DatabaseType;
			DataConfig.DatabaseType = type;
			_configured = true;
			var database = Prefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master))
				await master.ExecuteAsync("CREATE DATABASE " + database);
			_database = database;
			_connection = IsPostgres
				? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;

			await using (var setup = Connect(_connection))
			{
				await setup.OpenAsync();
				if (IsPostgres)
				{
					await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)setup).ReloadTypesAsync();
				}

				// Stand-ins for the tables the migration touches but does not own (only the columns it uses).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlags")} ({Name("FeatureFlagId")} {identity}, {Name("FlagKey")} {text} NOT NULL, {Name("Name")} {text} NOT NULL, " +
					$"{Name("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Name("Category")} {text} NULL, {Name("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Name(dependent)} ({Name("Id")} {identity}, {Name("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlagPrerequisites")} ({Name("Id")} {identity}, {Name("FeatureFlagId")} int NOT NULL, {Name("RequiredFeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Name("TimeOffRequests")} ({Name("TimeOffRequestId")} {identity}, {Name("DepartmentId")} int NOT NULL)");
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(Migrations);
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer();
				r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		[OneTimeTearDown]
		public async Task Remove_only_this_fixture_database()
		{
			_runner?.Dispose();
			if (_configured) DataConfig.DatabaseType = _previous;
			// Only a database this fixture created is ever dropped.
			if (_database == null) return;
			if (!_database.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(Prefix.Length), "N", out _))
				throw new InvalidOperationException("Unexpected test database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private async Task<bool> TableExistsAsync(DbConnection database, string table) =>
			await database.ExecuteScalarAsync<int>(IsPostgres
				? "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = @Name"
				: "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = @Name", new { Name = Name(table) }) > 0;

		private async Task<bool> ColumnExistsAsync(DbConnection database, string table, string column) =>
			await database.ExecuteScalarAsync<int>(IsPostgres
				? "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = @Table AND column_name = @Column"
				: "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @Table AND COLUMN_NAME = @Column", new { Table = Name(table), Column = Name(column) }) > 0;

		private static async Task<bool> RejectedAsync(Func<Task> insert)
		{
			try { await insert(); return false; }
			catch (DbException) { return true; }
		}

		private Task InsertPickAsync(DbConnection database, string id, int sequence, string requestId, int departmentId = 7, string roundId = "round-1") =>
			database.ExecuteAsync($"INSERT INTO {Name("WorkforceBidPicks")} ({Name("Id")}, {Name("DepartmentId")}, {Name("CreatedOn")}, {Name("RoundId")}, {Name("BidderId")}, " +
				$"{Name("UserId")}, {Name("Sequence")}, {Name("RequestId")}) VALUES (@Id, @Dept, @On, @Round, 'bidder-1', 'user-1', @Sequence, @RequestId)",
				new { Id = id, Dept = departmentId, On = new DateTime(2027, 1, 5, 12, 0, 0), Round = roundId, Sequence = sequence, RequestId = requestId });

		[Test]
		public async Task M0460_creates_the_bid_tables_and_seeds_the_flag_off()
		{
			await using var database = Connect(_connection);
			foreach (var table in BidTables)
				(await TableExistsAsync(database, table)).Should().BeTrue(table + " exists");
			(await ColumnExistsAsync(database, "TimeOffRequests", "SourceKey")).Should().BeTrue("bid picks key the time off they book");

			var flags = (await database.QueryAsync<(string Key, bool On)>(
				$"SELECT {Name("FlagKey")}, {Name("IsEnabledGlobally")} FROM {Name("FeatureFlags")} WHERE {Name("FlagKey")} = 'Workforce.Bids'")).ToList();
			flags.Should().ContainSingle().Which.On.Should().BeFalse("no Workforce flag is turned on by a migration");
		}

		[Test]
		public async Task The_pick_ledger_keeps_a_request_id_and_a_sequence_unique_per_round_but_lets_picks_without_one_repeat()
		{
			await using var database = Connect(_connection);
			try
			{
				await InsertPickAsync(database, "p1", 1, "req-1");
				(await RejectedAsync(() => InsertPickAsync(database, "p2", 2, "req-1"))).Should().BeTrue("a retried pick cannot record twice");
				(await RejectedAsync(() => InsertPickAsync(database, "p3", 1, null))).Should().BeTrue("ledger sequences do not repeat in a round");
				await InsertPickAsync(database, "p4", 2, null);
				await InsertPickAsync(database, "p5", 3, null);
				await InsertPickAsync(database, "p6", 1, "req-1", roundId: "round-2");

				var stored = await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Name("WorkforceBidPicks")}");
				stored.Should().Be(4);

				var defaults = await database.QuerySingleAsync<(int Kind, int Reason, bool OnBehalf, int AppliedKind)>(
					$"SELECT {Name("Kind")}, {Name("Reason")}, {Name("OnBehalf")}, {Name("AppliedKind")} FROM {Name("WorkforceBidPicks")} WHERE {Name("Id")} = 'p1'");
				defaults.Should().Be((0, 0, false, 0));
			}
			finally
			{
				await database.ExecuteAsync($"DELETE FROM {Name("WorkforceBidPicks")}");
			}
		}

		[Test]
		public async Task A_time_off_source_key_is_unique_per_department_and_requests_without_one_repeat()
		{
			await using var database = Connect(_connection);
			var insert = $"INSERT INTO {Name("TimeOffRequests")} ({Name("DepartmentId")}, {Name("SourceKey")}) VALUES (@Dept, @Key)";
			try
			{
				await database.ExecuteAsync(insert, new { Dept = 7, Key = "bid:p1" });
				(await RejectedAsync(() => database.ExecuteAsync(insert, new { Dept = 7, Key = "bid:p1" }))).Should().BeTrue("one pick books one request");
				await database.ExecuteAsync(insert, new { Dept = 8, Key = "bid:p1" });
				await database.ExecuteAsync(insert, new { Dept = 7, Key = (string)null });
				await database.ExecuteAsync(insert, new { Dept = 7, Key = (string)null });

				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Name("TimeOffRequests")}")).Should().Be(4);
			}
			finally
			{
				await database.ExecuteAsync($"DELETE FROM {Name("TimeOffRequests")}");
			}
		}

		[Test]
		public async Task Rolling_back_M0460_removes_only_what_it_added()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(0);
				await using var database = Connect(_connection);
				foreach (var table in BidTables)
					(await TableExistsAsync(database, table)).Should().BeFalse(table + " is dropped");
				(await ColumnExistsAsync(database, "TimeOffRequests", "SourceKey")).Should().BeFalse();
				(await TableExistsAsync(database, "TimeOffRequests")).Should().BeTrue("the time-off table is not M0460's");
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Name("FeatureFlags")} WHERE {Name("FlagKey")} = 'Workforce.Bids'")).Should().Be(0);
			}
			finally
			{
				runner.MigrateUp();
			}
		}
	}
}
