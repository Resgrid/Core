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
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Model.Rotations;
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
	/// Real-database proof for the Shifts SM3 rotation and position repositories (M0447, M0448, M0459) on both engines: rows round-trip and never
	/// cross departments; deleted patterns and positions drop out of the lists; one binding per shift, one exception per shift and date, one
	/// relief row per rule, member and date, one coverage row per role pair; exceptions are found by their date or the date they move to;
	/// removing a rule's members touches only that rule; one seat override per day, position and member; a relief day keeps the time-off
	/// request it was granted as; and rolling back the migrations removes every table and the flag's dependent rows.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftRotationsRepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "rotation_repos_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);
		private static readonly string[] OwnTables =
			{ "RotationPatterns", "ShiftRotations", "ShiftDayExceptions", "ReliefRules", "ReliefRuleMembers", "ShiftReliefDays", "ShiftPositions", "PersonnelRoleCoverages", "ShiftSeatOverrides" };

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private (IConnectionProvider Connections, SqlConfiguration Configuration, IUnitOfWork UnitOfWork, QueryFactory Queries) Parts()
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
			return (connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private T Repo<T>(Func<IConnectionProvider, SqlConfiguration, IUnitOfWork, QueryFactory, T> create)
		{
			var p = Parts();
			return create(p.Connections, p.Configuration, p.UnitOfWork, p.Queries);
		}

		private RotationPatternsRepository Patterns() => Repo((a, b, c, d) => new RotationPatternsRepository(a, b, c, d));
		private ShiftRotationsRepository Rotations() => Repo((a, b, c, d) => new ShiftRotationsRepository(a, b, c, d));
		private ShiftDayExceptionsRepository Exceptions() => Repo((a, b, c, d) => new ShiftDayExceptionsRepository(a, b, c, d));
		private ReliefRulesRepository Rules() => Repo((a, b, c, d) => new ReliefRulesRepository(a, b, c, d));
		private ReliefRuleMembersRepository Members() => Repo((a, b, c, d) => new ReliefRuleMembersRepository(a, b, c, d));
		private ShiftReliefDaysRepository ReliefDays() => Repo((a, b, c, d) => new ShiftReliefDaysRepository(a, b, c, d));
		private ShiftPositionsRepository Positions() => Repo((a, b, c, d) => new ShiftPositionsRepository(a, b, c, d));
		private PersonnelRoleCoveragesRepository Coverages() => Repo((a, b, c, d) => new PersonnelRoleCoveragesRepository(a, b, c, d));
		private ShiftSeatOverridesRepository SeatOverrides() => Repo((a, b, c, d) => new ShiftSeatOverridesRepository(a, b, c, d));

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0447_AddRotationsPg(), new M0448_AddShiftPositionsPg(), new M0459_AddSeatOverridesAndReliefTimeOffPg(), new M0464_AddShiftPositionPresetKeyPg() }
			: new IMigration[] { new M0447_AddRotations(), new M0448_AddShiftPositions(), new M0459_AddSeatOverridesAndReliefTimeOff(), new M0464_AddShiftPositionPresetKey() };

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

				// Stand-ins for the feature flag tables the migrations seed and clean (only the columns they use).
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

		private static RotationPattern Pattern(string name, int departmentId = DepartmentId, bool deleted = false)
		{
			var pattern = RotationPresets.Find(RotationPresets.TwentyFourFortyEight).ToPattern(departmentId, name);
			pattern.CreatedOn = Now;
			pattern.CreatedByUserId = "admin";
			pattern.IsDeleted = deleted;
			return pattern;
		}

		[Test]
		public async Task Patterns_and_bindings_round_trip_per_department_with_one_binding_per_shift()
		{
			var kept = await Patterns().InsertAsync(Pattern("Fire"), CancellationToken.None);
			await Patterns().InsertAsync(Pattern("Gone", deleted: true), CancellationToken.None);
			await Patterns().InsertAsync(Pattern("Theirs", OtherDepartmentId), CancellationToken.None);

			var listed = await Patterns().GetForDepartmentAsync(DepartmentId);
			listed.Select(p => p.Name).Should().Equal("Fire");
			var stored = await Patterns().GetByIdForDepartmentAsync(DepartmentId, kept.RotationPatternId);
			stored.Grid.Should().Be(kept.Grid);
			stored.Crews.Should().Be("A,B,C");
			stored.PresetKey.Should().Be(RotationPresets.TwentyFourFortyEight);
			(await Patterns().GetByIdForDepartmentAsync(OtherDepartmentId, kept.RotationPatternId)).Should().BeNull("a pattern is read in its department only");

			var binding = new ShiftRotation
			{
				DepartmentId = DepartmentId, ShiftId = 30, RotationPatternId = kept.RotationPatternId, Crew = "B", ShiftCode = null, AnchorDate = new DateTime(2026, 1, 1),
				GenerateDaysAhead = 400, GeneratedThrough = new DateTime(2028, 1, 5), PatternVersion = 1, IsActive = true, CreatedOn = Now, CreatedByUserId = "admin"
			};
			await Rotations().InsertAsync(binding, CancellationToken.None);
			await Rotations().InsertAsync(new ShiftRotation
			{
				DepartmentId = DepartmentId, ShiftId = 31, RotationPatternId = kept.RotationPatternId, Crew = "C", AnchorDate = new DateTime(2026, 1, 1), IsActive = false,
				CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);

			var read = await Rotations().GetForShiftAsync(DepartmentId, 30);
			read.Crew.Should().Be("B");
			read.AnchorDate.Should().Be(new DateTime(2026, 1, 1));
			read.GeneratedThrough.Should().Be(new DateTime(2028, 1, 5));
			(await Rotations().GetForShiftAsync(OtherDepartmentId, 30)).Should().BeNull();
			(await Rotations().GetForPatternAsync(DepartmentId, kept.RotationPatternId)).Should().HaveCount(2);
			(await Rotations().GetActiveAsync()).Select(r => r.ShiftId).Should().Equal(30);

			await FluentActions.Awaiting(() => Rotations().InsertAsync(new ShiftRotation
			{
				DepartmentId = DepartmentId, ShiftId = 30, RotationPatternId = kept.RotationPatternId, Crew = "A", AnchorDate = Now.Date, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None)).Should().ThrowAsync<Exception>("a shift follows one crew (D8)");
		}

		[Test]
		public async Task Exceptions_are_found_by_their_date_or_the_date_they_move_to_and_are_one_per_shift_and_date()
		{
			await Exceptions().InsertAsync(new ShiftDayException
			{
				DepartmentId = DepartmentId, ShiftId = 30, Day = new DateTime(2026, 12, 25), Kind = (int)ShiftDayExceptionKinds.Holiday, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			await Exceptions().InsertAsync(new ShiftDayException
			{
				DepartmentId = DepartmentId, ShiftId = 30, Day = new DateTime(2026, 11, 30), Kind = (int)ShiftDayExceptionKinds.Moved, MovedToDay = new DateTime(2026, 12, 2),
				Note = "Station move", CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);

			var december = await Exceptions().GetForShiftAsync(DepartmentId, 30, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31));
			december.Should().HaveCount(2, "the move lands in December even though its day is in November");
			december.Single(e => e.Kind == (int)ShiftDayExceptionKinds.Moved).Note.Should().Be("Station move");
			(await Exceptions().GetForShiftAsync(DepartmentId, 31, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31))).Should().BeEmpty();
			(await Exceptions().GetForShiftAsync(OtherDepartmentId, 30, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31))).Should().BeEmpty();

			await FluentActions.Awaiting(() => Exceptions().InsertAsync(new ShiftDayException
			{
				DepartmentId = DepartmentId, ShiftId = 30, Day = new DateTime(2026, 12, 25), Kind = (int)ShiftDayExceptionKinds.Skip, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None)).Should().ThrowAsync<Exception>("one exception per shift and date");
		}

		[Test]
		public async Task Relief_rules_members_and_days_stay_in_their_rule_and_department()
		{
			var rule = await Rules().InsertAsync(new ReliefRule
			{
				DepartmentId = DepartmentId, ShiftId = 30, Name = "Kelly days", EveryNthTour = 7, IsActive = true, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			var other = await Rules().InsertAsync(new ReliefRule
			{
				DepartmentId = DepartmentId, ShiftId = 31, Name = "Other", EveryNthTour = 5, IsActive = false, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);

			foreach (var (ruleId, user, group) in new[] { (rule.ReliefRuleId, "a", 1), (rule.ReliefRuleId, "b", 2), (other.ReliefRuleId, "a", 1) })
				await Members().InsertAsync(new ReliefRuleMember { DepartmentId = DepartmentId, ReliefRuleId = ruleId, UserId = user, ReliefGroup = group }, CancellationToken.None);
			await FluentActions.Awaiting(() => Members().InsertAsync(new ReliefRuleMember { DepartmentId = DepartmentId, ReliefRuleId = rule.ReliefRuleId, UserId = "a", ReliefGroup = 3 },
				CancellationToken.None)).Should().ThrowAsync<Exception>("a member is in a rule once");

			(await Rules().GetForShiftAsync(DepartmentId, 30)).Select(r => r.Name).Should().Equal("Kelly days");
			(await Rules().GetActiveAsync()).Select(r => r.ReliefRuleId).Should().Equal(rule.ReliefRuleId);
			(await Members().GetForRuleAsync(DepartmentId, rule.ReliefRuleId)).Select(m => m.UserId).Should().BeEquivalentTo("a", "b");
			(await Members().DeleteForRuleAsync(OtherDepartmentId, rule.ReliefRuleId)).Should().Be(0, "another department cannot clear the rule");
			(await Members().DeleteForRuleAsync(DepartmentId, rule.ReliefRuleId)).Should().Be(2);
			(await Members().GetForRuleAsync(DepartmentId, other.ReliefRuleId)).Should().ContainSingle("the other rule keeps its member");

			var day = await ReliefDays().InsertAsync(new ShiftReliefDay
			{
				DepartmentId = DepartmentId, ReliefRuleId = rule.ReliefRuleId, ShiftId = 30, UserId = "a", Day = new DateTime(2026, 12, 20), MemberLeavePeriodId = 55, CreatedOn = Now
			}, CancellationToken.None);
			await ReliefDays().InsertAsync(new ShiftReliefDay
			{
				DepartmentId = DepartmentId, ReliefRuleId = rule.ReliefRuleId, ShiftId = 30, UserId = "b", Day = new DateTime(2027, 2, 1), CreatedOn = Now
			}, CancellationToken.None);
			await FluentActions.Awaiting(() => ReliefDays().InsertAsync(new ShiftReliefDay
			{
				DepartmentId = DepartmentId, ReliefRuleId = rule.ReliefRuleId, ShiftId = 30, UserId = "a", Day = new DateTime(2026, 12, 20), CreatedOn = Now
			}, CancellationToken.None)).Should().ThrowAsync<Exception>("one relief row per rule, member and date");

			(await ReliefDays().GetForRuleAsync(DepartmentId, rule.ReliefRuleId, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31))).Select(d => d.UserId).Should().Equal("a");
			(await ReliefDays().GetForDepartmentAsync(DepartmentId, new DateTime(2026, 12, 1), new DateTime(2027, 3, 1))).Should().HaveCount(2);
			(await ReliefDays().GetForDepartmentAsync(OtherDepartmentId, new DateTime(2026, 12, 1), new DateTime(2027, 3, 1))).Should().BeEmpty();

			day.CancelledOn = Now;
			day.CancelledByUserId = "admin";
			await ReliefDays().UpdateAsync(day, CancellationToken.None);
			var cancelled = await ReliefDays().GetByIdForDepartmentAsync(DepartmentId, day.ShiftReliefDayId);
			cancelled.IsCancelled.Should().BeTrue();
			cancelled.MemberLeavePeriodId.Should().Be(55);
			cancelled.TimeOffRequestId.Should().BeNull("plain relief leave");

			// M0459: a relief day granted as time off keeps its request id.
			cancelled.TimeOffRequestId = 901;
			await ReliefDays().UpdateAsync(cancelled, CancellationToken.None);
			(await ReliefDays().GetByIdForDepartmentAsync(DepartmentId, day.ShiftReliefDayId)).TimeOffRequestId.Should().Be(901);
			(await ReliefDays().GetByIdForDepartmentAsync(OtherDepartmentId, day.ShiftReliefDayId)).Should().BeNull();
		}

		[Test]
		public async Task Progress_writes_land_only_on_the_binding_and_rule_as_they_were_applied()
		{
			// A binding as the generation run read it (no shift code), then edited under it by a manager.
			var applied = await Rotations().InsertAsync(new ShiftRotation
			{
				DepartmentId = DepartmentId, ShiftId = 61, RotationPatternId = 1, Crew = "A", AnchorDate = new DateTime(2026, 12, 1), GenerateDaysAhead = 400,
				IsActive = true, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			(await Rotations().UpdateGenerationProgressAsync(applied, new DateTime(2028, 1, 5), 3)).Should().BeTrue();
			var stored = await Rotations().GetForShiftAsync(DepartmentId, 61);
			stored.GeneratedThrough.Should().Be(new DateTime(2028, 1, 5));
			stored.PatternVersion.Should().Be(3);
			stored.Crew.Should().Be("A");

			var other = new ShiftRotation
			{
				ShiftRotationId = applied.ShiftRotationId, DepartmentId = OtherDepartmentId, RotationPatternId = 1, Crew = "A", AnchorDate = applied.AnchorDate,
				GenerateDaysAhead = 400
			};
			(await Rotations().UpdateGenerationProgressAsync(other, new DateTime(2029, 1, 1), 9)).Should().BeFalse("another department cannot write the row");

			stored.ShiftCode = "D";
			await Rotations().UpdateAsync(stored, CancellationToken.None);
			(await Rotations().UpdateGenerationProgressAsync(applied, new DateTime(2028, 2, 1), 4)).Should().BeFalse("the code changed under the run");
			applied.ShiftCode = "D";
			(await Rotations().UpdateGenerationProgressAsync(applied, new DateTime(2028, 2, 1), 4)).Should().BeTrue();

			var current = await Rotations().GetForShiftAsync(DepartmentId, 61);
			current.IsActive = false;
			await Rotations().UpdateAsync(current, CancellationToken.None);
			(await Rotations().UpdateGenerationProgressAsync(applied, new DateTime(2028, 3, 1), 5)).Should().BeFalse("a removed binding stays removed");
			var removed = await Rotations().GetForShiftAsync(DepartmentId, 61);
			removed.IsActive.Should().BeFalse();
			removed.GeneratedThrough.Should().Be(new DateTime(2028, 2, 1));
			removed.PatternVersion.Should().Be(4);

			var rule = await Rules().InsertAsync(new ReliefRule
			{
				DepartmentId = DepartmentId, ShiftId = 61, Name = "Kelly 61", EveryNthTour = 7, IsActive = true, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			(await Rules().UpdateAppliedThroughAsync(DepartmentId, rule.ReliefRuleId, new DateTime(2027, 4, 1))).Should().BeTrue();
			(await Rules().UpdateAppliedThroughAsync(OtherDepartmentId, rule.ReliefRuleId, new DateTime(2027, 6, 1))).Should().BeFalse();
			(await Rules().GetByIdForDepartmentAsync(DepartmentId, rule.ReliefRuleId)).AppliedThrough.Should().Be(new DateTime(2027, 4, 1));

			var turnedOff = await Rules().GetByIdForDepartmentAsync(DepartmentId, rule.ReliefRuleId);
			turnedOff.IsActive = false;
			await Rules().UpdateAsync(turnedOff, CancellationToken.None);
			(await Rules().UpdateAppliedThroughAsync(DepartmentId, rule.ReliefRuleId, new DateTime(2027, 5, 1))).Should().BeFalse("a rule turned off stays off");
			var off = await Rules().GetByIdForDepartmentAsync(DepartmentId, rule.ReliefRuleId);
			off.IsActive.Should().BeFalse();
			off.AppliedThrough.Should().Be(new DateTime(2027, 4, 1));
		}

		[Test]
		public async Task Positions_hide_deleted_rows_and_coverage_is_one_row_per_role_pair()
		{
			await Positions().InsertAsync(new ShiftPosition
			{
				DepartmentId = DepartmentId, ShiftId = 30, Name = "Captain", RequiredRoleId = 1, MinimumCount = 1, IsRequired = true, SortOrder = 0,
				QualificationMode = (int)SeatQualificationModes.Block, ActiveFromMinute = 1140, ActiveToMinute = 420, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			await Positions().InsertAsync(new ShiftPosition
			{
				DepartmentId = DepartmentId, ShiftId = 30, Name = "Removed", MinimumCount = 1, IsDeleted = true, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);

			var positions = await Positions().GetForShiftAsync(DepartmentId, 30);
			var captain = positions.Should().ContainSingle().Subject;
			captain.QualificationMode.Should().Be((int)SeatQualificationModes.Block);
			captain.ActiveFromMinute.Should().Be(1140);
			captain.ActiveToMinute.Should().Be(420);
			(await Positions().GetForDepartmentAsync(DepartmentId)).Should().ContainSingle();
			(await Positions().GetForShiftAsync(OtherDepartmentId, 30)).Should().BeEmpty();

			var coverage = await Coverages().InsertAsync(new PersonnelRoleCoverage
			{
				DepartmentId = DepartmentId, RoleId = 2, CoversRoleId = 1, IsActing = true, PayCode = "ACT-CPT", CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			var read = await Coverages().GetByIdForDepartmentAsync(DepartmentId, coverage.PersonnelRoleCoverageId);
			read.IsActing.Should().BeTrue();
			read.PayCode.Should().Be("ACT-CPT");
			(await Coverages().GetForDepartmentAsync(OtherDepartmentId)).Should().BeEmpty();
			await FluentActions.Awaiting(() => Coverages().InsertAsync(new PersonnelRoleCoverage
			{
				DepartmentId = DepartmentId, RoleId = 2, CoversRoleId = 1, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None)).Should().ThrowAsync<Exception>("one coverage row per role pair");
		}

		[Test]
		public async Task Seat_overrides_are_one_per_day_position_and_member_and_stay_in_their_department()
		{
			var first = await SeatOverrides().InsertAsync(new ShiftSeatOverride
			{
				DepartmentId = DepartmentId, ShiftDayId = 500, ShiftPositionId = 31, UserId = "member-a", CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			first.ShiftSeatOverrideId.Should().BePositive();
			await SeatOverrides().InsertAsync(new ShiftSeatOverride { DepartmentId = DepartmentId, ShiftDayId = 500, ShiftPositionId = 32, UserId = "member-a", CreatedOn = Now },
				CancellationToken.None);
			await SeatOverrides().InsertAsync(new ShiftSeatOverride { DepartmentId = DepartmentId, ShiftDayId = 501, ShiftPositionId = 31, UserId = "member-a", CreatedOn = Now },
				CancellationToken.None);
			await SeatOverrides().InsertAsync(new ShiftSeatOverride { DepartmentId = OtherDepartmentId, ShiftDayId = 500, ShiftPositionId = 31, UserId = "member-a", CreatedOn = Now },
				CancellationToken.None);
			await FluentActions.Awaiting(() => SeatOverrides().InsertAsync(new ShiftSeatOverride
			{
				DepartmentId = DepartmentId, ShiftDayId = 500, ShiftPositionId = 31, UserId = IsPostgres ? "MEMBER-A" : "member-a", CreatedOn = Now
			}, CancellationToken.None)).Should().ThrowAsync<Exception>("one override per day, position and member (user ids case-insensitive on Postgres)");

			(await SeatOverrides().GetForDayAsync(DepartmentId, 500)).Select(o => o.ShiftPositionId).Should().BeEquivalentTo(new[] { 31, 32 });
			(await SeatOverrides().GetForDayAsync(OtherDepartmentId, 500)).Should().ContainSingle();
			var read = await SeatOverrides().GetByIdForDepartmentAsync(DepartmentId, first.ShiftSeatOverrideId);
			read.UserId.Should().Be("member-a");
			read.CreatedByUserId.Should().Be("admin");
			read.CreatedOn.Should().Be(Now);
			(await SeatOverrides().GetByIdForDepartmentAsync(OtherDepartmentId, first.ShiftSeatOverrideId)).Should().BeNull();

			(await SeatOverrides().DeleteAsync(read, CancellationToken.None)).Should().BeTrue();
			(await SeatOverrides().GetForDayAsync(DepartmentId, 500)).Select(o => o.ShiftPositionId).Should().Equal(32);
		}

		[Test]
		public async Task Rolling_back_M0447_M0448_and_M0459_removes_the_tables_and_the_flags_dependents()
		{
			await using (var database = Connect(_connection))
			{
				var flagId = await database.ExecuteScalarAsync<int>($"SELECT {Table("FeatureFlagId")} FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.Rotations'");
				flagId.Should().BePositive("M0447 seeds the flag");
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
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.Rotations'")).Should().Be(0);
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
