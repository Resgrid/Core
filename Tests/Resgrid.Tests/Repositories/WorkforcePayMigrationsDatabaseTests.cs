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
	/// Real-database proof for the Workforce Pro SM7 time and pay schema on both engines: M0443 creates the pay tables and seeds the four
	/// Workforce flags off; M0458 adds the facts the SM7 gap pass needs (timecard line and shift day on the Business Ops copy and on time entries,
	/// the approval chain link, the export profile's egress acknowledgement, the time clock geofence and kiosk) with their defaults, and its
	/// rollback removes exactly those, leaving M0443's tables; rolling M0443 back removes the pay tables and the compensation UserId column.
	/// Tables the migrations touch but do not own are stand-ins. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION
	/// (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class WorkforcePayMigrationsDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "workforce_pay_migrations_";

		private static readonly string[] PayTables =
		{
			"WorkforcePayCodes", "WorkforcePayCalendars", "WorkforcePayRuleSets", "WorkforcePayMembers", "WorkforceTimecards", "WorkforceTimeEntries",
			"WorkforceTimecardEvents", "WorkforceTimePunches", "WorkforceAccrualBanks", "WorkforceAccrualRules", "WorkforceAccrualEntries",
			"WorkforcePayrollExportProfiles", "WorkforcePayrollExportBatches"
		};

		private static readonly (string Table, string Column)[] FactColumns =
		{
			("WorkforceWorkEntries", "TimecardLineId"), ("WorkforceWorkEntries", "ShiftDayId"), ("WorkforceTimeEntries", "ShiftDayId"),
			("WorkforceTimecards", "ApprovalRequestId"), ("WorkforcePayrollExportProfiles", "EgressAcknowledgedOn"),
			("WorkforcePayrollExportProfiles", "EgressAcknowledgedByUserId"), ("WorkforcePayRuleSets", "GeofenceMode"), ("WorkforcePayRuleSets", "GeofenceRadiusMeters"),
			("WorkforceTimePunches", "GeofenceResult"), ("WorkforceTimePunches", "DistanceMeters"), ("WorkforceTimePunches", "KioskId")
		};

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Name(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0443_AddWorkforcePayPg(), new M0458_AddWorkforcePayFactsPg(), new M0465_IndexPunchCorrectionsPg() }
			: new IMigration[] { new M0443_AddWorkforcePay(), new M0458_AddWorkforcePayFacts(), new M0465_IndexPunchCorrections() };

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

				// Stand-ins for the tables the migrations touch but do not own (only the columns they use).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlags")} ({Name("FeatureFlagId")} {identity}, {Name("FlagKey")} {text} NOT NULL, {Name("Name")} {text} NOT NULL, " +
					$"{Name("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Name("Category")} {text} NULL, {Name("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Name(dependent)} ({Name("Id")} {identity}, {Name("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlagPrerequisites")} ({Name("Id")} {identity}, {Name("FeatureFlagId")} int NOT NULL, {Name("RequiredFeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Name("EmployeeCompensationProfiles")} ({Name("EmployeeCompensationProfileId")} {text} PRIMARY KEY, {Name("DepartmentId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Name("WorkforceWorkEntries")} ({Name("WorkforceWorkEntryId")} {text} PRIMARY KEY, {Name("DepartmentId")} int NOT NULL)");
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

		[Test]
		public async Task M0443_creates_the_pay_tables_and_seeds_the_flags_off()
		{
			await using var database = Connect(_connection);
			foreach (var table in PayTables)
				(await TableExistsAsync(database, table)).Should().BeTrue(table + " exists");
			(await ColumnExistsAsync(database, "EmployeeCompensationProfiles", "UserId")).Should().BeTrue("the member rate key is added to the shared compensation store");

			var flags = (await database.QueryAsync<(string Key, bool On)>(
				$"SELECT {Name("FlagKey")}, {Name("IsEnabledGlobally")} FROM {Name("FeatureFlags")} WHERE {Name("FlagKey")} LIKE 'Workforce.%'")).ToList();
			flags.Select(f => f.Key).Should().BeEquivalentTo("Workforce.Timecards", "Workforce.TimeClock", "Workforce.Accruals", "Workforce.PayrollExport");
			flags.Should().OnlyContain(f => !f.On, "no Workforce flag is turned on by a migration");
		}

		[Test]
		public async Task M0458_adds_the_gap_facts_with_their_defaults()
		{
			await using var database = Connect(_connection);
			foreach (var (table, column) in FactColumns)
				(await ColumnExistsAsync(database, table, column)).Should().BeTrue($"{table}.{column} exists");
			(await TableExistsAsync(database, "WorkforceTimeClockKiosks")).Should().BeTrue();

			// The kiosk row's defaults, and a rule set written before the gap pass reads the geofence as off.
			await database.ExecuteAsync($"INSERT INTO {Name("WorkforceTimeClockKiosks")} ({Name("Id")}, {Name("DepartmentId")}, {Name("CreatedOn")}, {Name("Name")}, " +
				$"{Name("CodeSecret")}, {Name("UpdatedOn")}) VALUES ('kiosk-1', 7, @On, 'Station 1', 'secret', @On)", new { On = new DateTime(2026, 12, 7, 12, 0, 0) });
			var kiosk = await database.QuerySingleAsync<(bool Archived, int Revision)>(
				$"SELECT {Name("IsArchived")}, {Name("Revision")} FROM {Name("WorkforceTimeClockKiosks")} WHERE {Name("Id")} = 'kiosk-1'");
			kiosk.Archived.Should().BeFalse();
			kiosk.Revision.Should().Be(1);
			await database.ExecuteAsync($"DELETE FROM {Name("WorkforceTimeClockKiosks")}");

			var geofenceDefault = await database.ExecuteScalarAsync<string>(IsPostgres
				? "SELECT column_default FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'workforcepayrulesets' AND column_name = 'geofencemode'"
				: "SELECT COLUMN_DEFAULT FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'WorkforcePayRuleSets' AND COLUMN_NAME = 'GeofenceMode'");
			geofenceDefault.Should().Contain("0", "a rule set from before the gap pass keeps the time clock geofence off");
		}

		[Test]
		public async Task M0465_indexes_corrections_and_can_be_rolled_back_independently()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			await using var database = Connect(_connection);
			Task<int> IndexCount() => database.ExecuteScalarAsync<int>(IsPostgres
				? "SELECT COUNT(*) FROM pg_indexes WHERE tablename = 'workforcetimepunches' AND indexname = @Name"
				: "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.WorkforceTimePunches') AND name = @Name",
				new { Name = Name("IX_WorkforceTimePunches_Dept_ReplacesPunchId") });
			try
			{
				(await IndexCount()).Should().Be(1);
				runner.MigrateDown(458);
				(await IndexCount()).Should().Be(0);
				(await TableExistsAsync(database, "WorkforceTimePunches")).Should().BeTrue();
			}
			finally
			{
				runner.MigrateUp();
			}
		}

		[Test]
		public async Task Rolling_back_M0458_removes_only_its_facts_and_M0443_then_removes_the_pay_tables()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(443);
				await using (var database = Connect(_connection))
				{
					foreach (var (table, column) in FactColumns)
						(await ColumnExistsAsync(database, table, column)).Should().BeFalse($"{table}.{column} is removed");
					(await TableExistsAsync(database, "WorkforceTimeClockKiosks")).Should().BeFalse();
					foreach (var table in PayTables)
						(await TableExistsAsync(database, table)).Should().BeTrue(table + " stays with M0443");
					(await TableExistsAsync(database, "WorkforceWorkEntries")).Should().BeTrue("the Business Ops table is not M0458's");
				}

				runner.MigrateDown(0);
				await using (var database = Connect(_connection))
				{
					foreach (var table in PayTables)
						(await TableExistsAsync(database, table)).Should().BeFalse(table + " is dropped");
					(await ColumnExistsAsync(database, "EmployeeCompensationProfiles", "UserId")).Should().BeFalse();
					(await TableExistsAsync(database, "EmployeeCompensationProfiles")).Should().BeTrue("the shared compensation store is not M0443's");
				}
			}
			finally
			{
				runner.MigrateUp();
			}
		}
	}
}
