using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Linq;
using System.Threading;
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
using Resgrid.Model.LaborRules;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for the Shifts SM4 labor rule repositories (M0450) on both engines: sets and rules round-trip from a pack and never
	/// cross departments, a retired set drops out of the list, overrides are append-only with the reason written once, the overrides log and
	/// count read a time window, opt-outs are found for a member whatever the case of the id, and rolling back M0450 removes the tables and
	/// the flag's dependent rows. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections)
	/// to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class LaborRulesRepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "labor_repos_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);
		private static readonly string[] OwnTables = { "LaborRuleSets", "LaborRules", "LaborRuleOverrides", "LaborRuleOptOuts" };

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private T Repo<T>(Func<IConnectionProvider, SqlConfiguration, IUnitOfWork, QueryFactory, T> create)
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));

			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			queries[typeof(SelectByIdQuery)] = new SelectByIdQuery(configuration);
			queries[typeof(DeleteQuery)] = new DeleteQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return create(connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private LaborRuleSetsRepository Sets() => Repo((a, b, c, d) => new LaborRuleSetsRepository(a, b, c, d));
		private LaborRulesRepository Rules() => Repo((a, b, c, d) => new LaborRulesRepository(a, b, c, d));
		private LaborRuleOverridesRepository Overrides() => Repo((a, b, c, d) => new LaborRuleOverridesRepository(a, b, c, d));
		private LaborRuleOptOutsRepository OptOuts() => Repo((a, b, c, d) => new LaborRuleOptOutsRepository(a, b, c, d));

		private IMigration[] Migrations() => IsPostgres ? new IMigration[] { new M0450_AddLaborRulesPg() } : new IMigration[] { new M0450_AddLaborRules() };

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

				// Stand-ins for the feature flag tables the migration seeds and cleans (only the columns it uses).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Table("FeatureFlagId")} {identity}, {Table("FlagKey")} {text} NOT NULL, {Table("Name")} {text} NOT NULL, " +
					$"{Table("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Table("Category")} {text} NULL, {Table("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Table(dependent)} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlagPrerequisites")} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL, {Table("RequiredFeatureFlagId")} int NOT NULL)");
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

		[SetUp]
		public async Task Empty_the_tables()
		{
			await using var database = Connect(_connection);
			foreach (var table in OwnTables)
				await database.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private static LaborRuleOverride Override(string subject, DateTime on, int departmentId = DepartmentId) => new LaborRuleOverride
		{
			DepartmentId = departmentId, LaborRuleSetId = 3, RuleSetVersion = 2, LaborRuleId = 9, Kind = (int)LaborRuleKinds.MaxContinuousHours,
			Severity = (int)LaborRuleSeverities.Block, Point = (int)LaborRulePoints.Assign, SubjectUserId = subject, SubjectKind = "ShiftDay", SubjectId = "41",
			Measure = "26/24", OverriddenByUserId = "chief", OverriddenOn = on
		};

		[Test]
		public async Task A_pack_round_trips_as_a_set_and_its_rules_per_department()
		{
			var (set, rules) = LaborRulePacks.Build(LaborRulePacks.EuWtd, DepartmentId, "Working time", new DateTime(2027, 1, 1), "manager", Now);
			set.AppliesToClasses = "0,1";
			var saved = await Sets().InsertAsync(set, CancellationToken.None);
			foreach (var rule in rules)
			{
				rule.LaborRuleSetId = saved.LaborRuleSetId;
				await Rules().InsertAsync(rule, CancellationToken.None);
			}
			var (retired, _) = LaborRulePacks.Build(LaborRulePacks.FatigueBasics, DepartmentId, "Old", new DateTime(2026, 1, 1), "manager", Now);
			retired.IsDeleted = true;
			await Sets().InsertAsync(retired, CancellationToken.None);
			var (theirs, _) = LaborRulePacks.Build(LaborRulePacks.UkWtr, OtherDepartmentId, "Theirs", new DateTime(2027, 1, 1), "manager", Now);
			await Sets().InsertAsync(theirs, CancellationToken.None);

			(await Sets().GetForDepartmentAsync(DepartmentId)).Select(s => s.Name).Should().Equal("Working time");
			var stored = await Sets().GetByIdForDepartmentAsync(DepartmentId, saved.LaborRuleSetId);
			stored.PackKey.Should().Be(LaborRulePackKeys.EuWtd);
			stored.Version.Should().Be(1);
			stored.IsActive.Should().BeFalse();
			stored.EffectiveFrom.Should().Be(new DateTime(2027, 1, 1));
			stored.AppliesToClasses.Should().Be("0,1");
			(await Sets().GetByIdForDepartmentAsync(OtherDepartmentId, saved.LaborRuleSetId)).Should().BeNull("a set is read in its department only");

			stored.Version = 2;
			stored.IsActive = true;
			stored.UpdatedOn = Now.AddHours(1);
			stored.UpdatedByUserId = "manager";
			await Sets().UpdateAsync(stored, CancellationToken.None);
			var updated = await Sets().GetByIdForDepartmentAsync(DepartmentId, saved.LaborRuleSetId);
			updated.Version.Should().Be(2);
			updated.IsActive.Should().BeTrue();

			var forSet = await Rules().GetForSetAsync(DepartmentId, saved.LaborRuleSetId);
			forSet.Select(r => r.Kind).Should().Equal(rules.Select(r => r.Kind));
			forSet.Select(r => r.SortOrder).Should().BeInAscendingOrder();
			var night = forSet.Single(r => r.Kind == (int)LaborRuleKinds.NightWorkAverage);
			LaborRuleParameters.Parse(LaborRuleKinds.NightWorkAverage, night.Parameters).NightStartMinute.Should().Be(23 * 60);
			night.Severity.Should().Be((int)LaborRuleSeverities.Warn);
			night.AppliesAt.Should().Be((int)LaborRulePacks.Scheduling);
			(await Rules().GetForDepartmentAsync(DepartmentId)).Should().HaveCount(rules.Count);
			(await Rules().GetForDepartmentAsync(OtherDepartmentId)).Should().BeEmpty();
			(await Rules().GetByIdForDepartmentAsync(OtherDepartmentId, night.LaborRuleId)).Should().BeNull();
		}

		[Test]
		public async Task Overrides_are_append_only_and_take_their_reason_once()
		{
			var row = await Overrides().InsertAsync(Override("Member-1", Now), CancellationToken.None);
			row.LaborRuleOverrideId.Should().BePositive();

			(await Overrides().SetReasonAsync(DepartmentId, row.LaborRuleOverrideId, "rgdp:sealed", true, LaborRuleProtectedFields.CatalogVersion)).Should().BeTrue();
			(await Overrides().SetReasonAsync(DepartmentId, row.LaborRuleOverrideId, "rgdp:again", true, LaborRuleProtectedFields.CatalogVersion)).Should().BeFalse("the reason is written once");
			(await Overrides().SetReasonAsync(OtherDepartmentId, row.LaborRuleOverrideId, "x", false, 0)).Should().BeFalse("never across departments");

			var stored = (await Overrides().GetForUserAsync(DepartmentId, "member-1")).Should().ContainSingle("the member is found whatever the case of the id").Subject;
			stored.Reason.Should().Be("rgdp:sealed");
			stored.IsProtected.Should().BeTrue();
			stored.ProtectedCatalogVersion.Should().Be(LaborRuleProtectedFields.CatalogVersion);
			stored.Measure.Should().Be("26/24");
			stored.RuleSetVersion.Should().Be(2);

			await FluentActions.Awaiting(() => Overrides().UpdateAsync(stored, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(() => Overrides().DeleteAsync(stored, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(() => Overrides().SaveOrUpdateAsync(stored, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			(await Overrides().GetForUserAsync(DepartmentId, "Member-1")).Should().ContainSingle();
		}

		[Test]
		public async Task The_overrides_log_and_count_read_a_window_of_the_department_newest_first()
		{
			await Overrides().InsertAsync(Override("a", Now.AddDays(-40)), CancellationToken.None);
			await Overrides().InsertAsync(Override("b", Now.AddDays(-10)), CancellationToken.None);
			await Overrides().InsertAsync(Override("c", Now.AddDays(-1)), CancellationToken.None);
			await Overrides().InsertAsync(Override("d", Now.AddDays(-2), OtherDepartmentId), CancellationToken.None);

			(await Overrides().GetForDepartmentAsync(DepartmentId, Now.AddDays(-30), Now)).Select(o => o.SubjectUserId).Should().Equal("c", "b");
			(await Overrides().CountForDepartmentAsync(DepartmentId, Now.AddDays(-30), Now)).Should().Be(2);
			(await Overrides().CountForDepartmentAsync(DepartmentId, Now.AddDays(-90), Now)).Should().Be(3);
			(await Overrides().CountForDepartmentAsync(OtherDepartmentId, Now.AddDays(-30), Now)).Should().Be(1);
		}

		[Test]
		public async Task Opt_outs_round_trip_and_are_withdrawn_in_place()
		{
			var saved = await OptOuts().InsertAsync(new LaborRuleOptOut
			{
				DepartmentId = DepartmentId, UserId = "Member-1", Kind = (int)LaborRuleKinds.RollingAverageHours, SignedOn = new DateTime(2026, 11, 1),
				RecordedByUserId = "manager", RecordedOn = Now
			}, CancellationToken.None);
			await OptOuts().InsertAsync(new LaborRuleOptOut
			{
				DepartmentId = OtherDepartmentId, UserId = "Member-1", Kind = (int)LaborRuleKinds.RollingAverageHours, SignedOn = new DateTime(2026, 11, 1),
				RecordedOn = Now
			}, CancellationToken.None);

			var mine = (await OptOuts().GetForUserAsync(DepartmentId, "MEMBER-1")).Should().ContainSingle().Subject;
			mine.SignedOn.Should().Be(new DateTime(2026, 11, 1));
			mine.WithdrawnOn.Should().BeNull();
			(await OptOuts().GetForDepartmentAsync(DepartmentId)).Should().ContainSingle();
			(await OptOuts().GetByIdForDepartmentAsync(OtherDepartmentId, saved.LaborRuleOptOutId)).Should().BeNull();

			mine.WithdrawnOn = new DateTime(2027, 2, 1);
			mine.WithdrawnByUserId = "manager";
			await OptOuts().UpdateAsync(mine, CancellationToken.None);
			var withdrawn = await OptOuts().GetByIdForDepartmentAsync(DepartmentId, saved.LaborRuleOptOutId);
			withdrawn.WithdrawnOn.Should().Be(new DateTime(2027, 2, 1));
			withdrawn.WithdrawnByUserId.Should().Be("manager");
		}

		[Test]
		public async Task Activation_takes_only_the_previewed_version_of_an_inactive_set_and_advances_it()
		{
			var (set, _) = LaborRulePacks.Build(LaborRulePacks.EuWtd, DepartmentId, "Working time", new DateTime(2027, 1, 1), "manager", Now);
			var saved = await Sets().InsertAsync(set, CancellationToken.None);

			(await Sets().TryActivateAsync(DepartmentId, saved.LaborRuleSetId, 2, "manager", Now)).Should().BeFalse("the set changed since the preview");
			(await Sets().TryActivateAsync(OtherDepartmentId, saved.LaborRuleSetId, 1, "manager", Now)).Should().BeFalse("never across departments");
			(await Sets().TryActivateAsync(DepartmentId, saved.LaborRuleSetId, 1, "manager", Now)).Should().BeTrue();
			(await Sets().TryActivateAsync(DepartmentId, saved.LaborRuleSetId, 2, "manager", Now)).Should().BeFalse("already active");

			var stored = await Sets().GetByIdForDepartmentAsync(DepartmentId, saved.LaborRuleSetId);
			stored.IsActive.Should().BeTrue();
			stored.Version.Should().Be(2);
			stored.UpdatedOn.Should().Be(Now);
			stored.UpdatedByUserId.Should().Be("manager");
		}

		[Test]
		public async Task A_member_holds_one_opt_out_of_a_kind_in_force()
		{
			LaborRuleOptOut OptOut(string user, int kind) => new LaborRuleOptOut
			{
				DepartmentId = DepartmentId, UserId = user, Kind = kind, SignedOn = new DateTime(2026, 11, 1), RecordedOn = Now
			};
			var first = await OptOuts().InsertAsync(OptOut("Member-1", (int)LaborRuleKinds.RollingAverageHours), CancellationToken.None);

			await FluentActions.Awaiting(() => OptOuts().InsertAsync(OptOut("MEMBER-1", (int)LaborRuleKinds.RollingAverageHours), CancellationToken.None))
				.Should().ThrowAsync<Exception>("a second in-force opt-out of the kind, whatever the case of the id");
			await OptOuts().InsertAsync(OptOut("Member-1", (int)LaborRuleKinds.NightWorkAverage), CancellationToken.None);

			first.WithdrawnOn = new DateTime(2027, 2, 1);
			await OptOuts().UpdateAsync(first, CancellationToken.None);
			await OptOuts().InsertAsync(OptOut("Member-1", (int)LaborRuleKinds.RollingAverageHours), CancellationToken.None);
			(await OptOuts().GetForUserAsync(DepartmentId, "member-1")).Should().HaveCount(3);
		}

		[Test]
		public async Task Rolling_back_M0450_removes_the_tables_and_the_flags_dependents()
		{
			await using (var database = Connect(_connection))
			{
				var flagId = await database.ExecuteScalarAsync<int>($"SELECT {Table("FeatureFlagId")} FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.LaborRules'");
				flagId.Should().BePositive("M0450 seeds the flag");
				(await database.ExecuteScalarAsync<bool>($"SELECT {Table("IsEnabledGlobally")} FROM {Table("FeatureFlags")} WHERE {Table("FeatureFlagId")} = @Id", new { Id = flagId }))
					.Should().BeTrue("the flag is seeded on");
				var otherFlag = await database.ExecuteScalarAsync<int>(
					$"INSERT INTO {Table("FeatureFlags")} ({Table("FlagKey")}, {Table("Name")}, {Table("IsEnabledGlobally")}) VALUES ('Other.Flag', 'Other', @Yes)" +
					(IsPostgres ? $" RETURNING {Table("FeatureFlagId")}" : "; SELECT CAST(SCOPE_IDENTITY() AS int)"), new { Yes = true });
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await database.ExecuteAsync($"INSERT INTO {Table(dependent)} ({Table("FeatureFlagId")}) VALUES (@A), (@B)", new { A = flagId, B = otherFlag });
				await database.ExecuteAsync($"INSERT INTO {Table("FeatureFlagPrerequisites")} ({Table("FeatureFlagId")}, {Table("RequiredFeatureFlagId")}) VALUES (@A, @B), (@B, @A), (@B, @B)",
					new { A = flagId, B = otherFlag });
			}

			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(0);

				await using var database = Connect(_connection);
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.LaborRules'")).Should().Be(0);
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table(dependent)}")).Should().Be(1, dependent + " keeps the other flag's row");
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlagPrerequisites")}")).Should().Be(1, "only the edge between other flags stays");
				foreach (var table in OwnTables)
					(await database.ExecuteScalarAsync<int>(IsPostgres
						? "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = @Name"
						: "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = @Name", new { Name = Table(table) })).Should().Be(0, table + " is dropped");
			}
			finally
			{
				runner.MigrateUp();
				await using var database = Connect(_connection);
				await database.ExecuteAsync($"DELETE FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Other.Flag'");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules", "FeatureFlagPrerequisites" })
					await database.ExecuteAsync("DELETE FROM " + Table(dependent));
			}
		}
	}
}
