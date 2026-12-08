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
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for the Shifts SM9 schema on both engines: M0461 creates the segment pack tables (pack settings, activity credits and
	/// corrections, deployment rotation alerts) and seeds the six Shifts pack flags on; M0462 creates the Workforce Pro labor analytics tables
	/// (budgets, funding sources and tags, saved reports) and seeds Workforce.LaborAnalytics and Ai.ScheduleAssistant off under their parents.
	/// The generic Workforce store round-trips every new row type, the unique indexes hold, member columns are case-insensitive on Postgres, and
	/// each rollback removes exactly its own tables. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftPacksMigrationsDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "shift_packs_migrations_";
		private const int Dept = 91;
		private static readonly DateTime On = new DateTime(2026, 12, 8, 12, 0, 0);

		private static readonly string[] PackTables = { "ShiftPackSettings", "ActivityCreditEntries", "ActivityCreditCorrections", "DeploymentRotationAlerts" };
		private static readonly string[] LaborTables = { "WorkforceLaborBudgets", "WorkforceFundingSources", "WorkforceFundingTags", "WorkforceLaborSavedReports" };

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Name(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private SqlConfiguration Configuration() => IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();

		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}

		private WorkforceRowRepository Repository() => new WorkforceRowRepository(Connections(), Configuration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0461_AddShiftSegmentPacksPg(), new M0462_AddWorkforceLaborAnalyticsPg() }
			: new IMigration[] { new M0461_AddShiftSegmentPacks(), new M0462_AddWorkforceLaborAnalytics() };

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

				// Stand-ins for the flag tables the migrations seed (only the columns they use), with the two parent flags already there.
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlags")} ({Name("FeatureFlagId")} {identity}, {Name("FlagKey")} {text} NOT NULL, {Name("Name")} {text} NOT NULL, " +
					$"{Name("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Name("Category")} {text} NULL, {Name("IsEnabledGlobally")} {flag} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlagPrerequisites")} ({Name("Id")} {identity}, {Name("FeatureFlagId")} int NOT NULL, {Name("RequiredFeatureFlagId")} int NOT NULL, " +
					$"{Name("RequiredValue")} {text} NULL)");
				foreach (var parent in new[] { "Workforce.Timecards", "Ai.Enhanced" })
					await setup.ExecuteAsync($"INSERT INTO {Name("FeatureFlags")} ({Name("FlagKey")}, {Name("Name")}, {Name("IsEnabledGlobally")}) VALUES (@Key, @Key, @Off)",
						new { Key = parent, Off = false });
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

		[Test]
		public async Task M0461_and_M0462_create_their_tables_and_seed_the_flags()
		{
			await using var database = Connect(_connection);
			foreach (var table in PackTables.Concat(LaborTables))
				(await TableExistsAsync(database, table)).Should().BeTrue(table + " exists");

			var flags = (await database.QueryAsync<(string Key, bool On)>(
				$"SELECT {Name("FlagKey")}, {Name("IsEnabledGlobally")} FROM {Name("FeatureFlags")}")).ToDictionary(f => f.Key, f => f.On);
			foreach (var key in new[] { "Shifts.ActivityPoints", "Shifts.ResponseObjectives", "Shifts.EccPack", "Shifts.EmsDemand", "Shifts.EocPack", "Shifts.DeploymentAlerts" })
				flags.Should().ContainKey(key).WhoseValue.Should().BeTrue(key + " is a free pack, seeded on");
			flags.Should().ContainKey("Workforce.LaborAnalytics").WhoseValue.Should().BeFalse();
			flags.Should().ContainKey("Ai.ScheduleAssistant").WhoseValue.Should().BeFalse();

			var edges = (await database.QueryAsync<(string Child, string Parent)>(
				$"SELECT f.{Name("FlagKey")}, r.{Name("FlagKey")} FROM {Name("FeatureFlagPrerequisites")} p JOIN {Name("FeatureFlags")} f ON f.{Name("FeatureFlagId")} = p.{Name("FeatureFlagId")} " +
				$"JOIN {Name("FeatureFlags")} r ON r.{Name("FeatureFlagId")} = p.{Name("RequiredFeatureFlagId")}")).ToList();
			edges.Should().BeEquivalentTo(new[] { ("Workforce.LaborAnalytics", "Workforce.Timecards"), ("Ai.ScheduleAssistant", "Ai.Enhanced") });
		}

		[Test]
		public async Task The_pack_rows_round_trip_through_the_workforce_store_and_keep_their_unique_keys()
		{
			var repository = Repository();
			var setting = new ShiftPackSetting
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, CreatedBy = "UserA", PackKey = ShiftPackKeys.Eoc, Json = "{\"Levels\":[]}",
				Revision = 1, UpdatedOn = On, UpdatedBy = "UserA"
			};
			await repository.InsertAsync(setting);
			var read = (await repository.ListAsync<ShiftPackSetting>(Dept, new { PackKey = ShiftPackKeys.Eoc })).Single();
			read.Json.Should().Be(setting.Json);
			read.Revision = 2; read.Json = "{}";
			(await repository.UpdateAsync(read, 1)).Should().BeTrue();
			(await repository.UpdateAsync(read, 1)).Should().BeFalse("optimistic revision");
			Func<Task> duplicate = () => repository.InsertAsync(new ShiftPackSetting
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, PackKey = ShiftPackKeys.Eoc, Json = "{}", UpdatedOn = On
			});
			await duplicate.Should().ThrowAsync<Exception>("one settings row per department and pack");

			ActivityCreditEntry Credit(string userId, string sourceRef, decimal quantity = 1m) => new ActivityCreditEntry
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, UserId = userId, CategoryKey = "calls", OccurredOn = On, Quantity = quantity,
				SourceKind = (int)ActivityCreditSourceKinds.Call, SourceRef = sourceRef, Label = "Call 26-100"
			};
			await repository.InsertAsync(Credit("UserB", "call:100"));
			Func<Task> again = () => repository.InsertAsync(Credit(IsPostgres ? "userb" : "UserB", "call:100"));
			await again.Should().ThrowAsync<Exception>("a synced credit is written once per member, category and source (case-insensitive member on Postgres)");
			await repository.InsertAsync(Credit("UserB", null, 25m));
			await repository.InsertAsync(Credit("UserB", null, -25m));
			(await repository.ListAsync<ActivityCreditEntry>(Dept, new { UserId = "USERB" })).Should().HaveCount(3, "manual credits have no source and the member id matches case-insensitively");
			Func<Task> edit = () => repository.UpdateAsync(Credit("UserB", "call:101"));
			await edit.Should().ThrowAsync<InvalidOperationException>("credits are append-only");

			var correction = new ActivityCreditCorrection
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, CreatedBy = "UserB", UserId = "UserB", CategoryKey = "drills", OccurredOn = On,
				Quantity = 1m, Reason = "Drill on the 3rd is missing", State = (int)ActivityCorrectionStates.Pending, Revision = 1, UpdatedOn = On
			};
			await repository.InsertAsync(correction);
			correction.State = (int)ActivityCorrectionStates.Approved; correction.DecidedByUserId = "UserA"; correction.DecidedOn = On; correction.Revision = 2;
			(await repository.UpdateAsync(correction, 1)).Should().BeTrue();
			(await repository.GetAsync<ActivityCreditCorrection>(Dept, correction.Id)).DecidedByUserId.Should().Be("UserA");

			DeploymentRotationAlert Alert(int day) => new DeploymentRotationAlert
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, DeploymentId = "dep-1", UserId = "UserC", Day = day, AlertedOn = On
			};
			await repository.InsertAsync(Alert(14));
			Func<Task> twice = () => repository.InsertAsync(Alert(14));
			await twice.Should().ThrowAsync<Exception>("an alert day is recorded once per member and deployment");
			await repository.InsertAsync(Alert(21));
			(await repository.ListAsync<DeploymentRotationAlert>(Dept, new { DeploymentId = "dep-1" })).Select(a => a.Day).Should().BeEquivalentTo(new[] { 14, 21 });
		}

		[Test]
		public async Task The_labor_analytics_rows_round_trip_and_a_time_entry_has_one_funding_source()
		{
			var repository = Repository();
			var budget = new WorkforceLaborBudget
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, Name = "FY2027 overtime", StartDate = new DateTime(2026, 7, 1),
				EndDate = new DateTime(2027, 6, 30), GroupId = 4, Content = "sealed", IsProtected = true, Revision = 1, UpdatedOn = On
			};
			await repository.InsertAsync(budget);
			var readBudget = await repository.GetAsync<WorkforceLaborBudget>(Dept, budget.Id);
			readBudget.IsProtected.Should().BeTrue();
			readBudget.IsArchived.Should().BeFalse();
			readBudget.EndDate.Should().Be(new DateTime(2027, 6, 30));

			var source = new WorkforceFundingSource
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, Name = "Wildland assignment", Kind = (int)FundingSourceKinds.MutualAidClaim,
				Reference = "CLAIM-1", DeploymentId = "dep-1", Revision = 1, UpdatedOn = On
			};
			await repository.InsertAsync(source);
			WorkforceFundingTag Tag(string sourceId) => new WorkforceFundingTag
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, FundingSourceId = sourceId, TimeEntryId = "entry-1", TimecardId = "card-1",
				UserId = "UserB", WorkDate = new DateTime(2026, 8, 2)
			};
			await repository.InsertAsync(Tag(source.Id));
			Func<Task> second = () => repository.InsertAsync(Tag("another"));
			await second.Should().ThrowAsync<Exception>("one funding source per time entry");
			(await repository.ListAsync<WorkforceFundingTag>(Dept, new { FundingSourceId = source.Id })).Should().ContainSingle();

			var report = new WorkforceLaborSavedReport
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, CreatedBy = "UserA", Name = "OT by rank", ViewKey = LaborAnalyticsViews.OvertimeSpend,
				Filter = "{\"GroupBy\":\"rank\",\"RelativeDays\":90}", IsShared = true, Revision = 1, UpdatedOn = On
			};
			await repository.InsertAsync(report);
			(await repository.ListAsync<WorkforceLaborSavedReport>(Dept, new { IsShared = true })).Single().ViewKey.Should().Be(LaborAnalyticsViews.OvertimeSpend);
			(await repository.ListAsync<WorkforceLaborSavedReport>(Dept + 1)).Should().BeEmpty("department isolation");
		}

		[Test]
		public async Task Each_rollback_removes_only_its_own_tables()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(461);
				await using (var database = Connect(_connection))
				{
					foreach (var table in LaborTables)
						(await TableExistsAsync(database, table)).Should().BeFalse(table + " is removed with M0462");
					foreach (var table in PackTables)
						(await TableExistsAsync(database, table)).Should().BeTrue(table + " stays with M0461");
				}

				runner.MigrateDown(0);
				await using (var database = Connect(_connection))
				{
					foreach (var table in PackTables)
						(await TableExistsAsync(database, table)).Should().BeFalse(table + " is dropped");
					(await TableExistsAsync(database, "FeatureFlags")).Should().BeTrue("the flag store is not the migrations'");
				}
			}
			finally
			{
				runner.MigrateUp();
			}
		}
	}
}
