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
	/// Real-database proof for the Shifts SM4 availability, labor class and segment adjustment repositories (M0449) on both engines: rows
	/// round-trip and never cross departments; deleted windows and adjustments drop out; the department read keeps every weekly row and only
	/// the one-off rows overlapping the range; the staffing read finds rows with a level in every department; labor classes are hard
	/// deleted; adjustments are read for a set of shift days or a range; rolling back M0449 removes the tables and the flag's dependents.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftAvailabilityRepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "availability_repos_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);
		private static readonly string[] OwnTables = { "MemberAvailabilities", "MemberLaborClasses", "ShiftSegmentAdjustments" };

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
			queries[typeof(DeleteQuery)] = new DeleteQuery(configuration);
			queries[typeof(SelectByIdQuery)] = new SelectByIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return create(connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private MemberAvailabilitiesRepository Windows() => Repo((a, b, c, d) => new MemberAvailabilitiesRepository(a, b, c, d));
		private MemberLaborClassesRepository LaborClasses() => Repo((a, b, c, d) => new MemberLaborClassesRepository(a, b, c, d));
		private ShiftSegmentAdjustmentsRepository Adjustments() => Repo((a, b, c, d) => new ShiftSegmentAdjustmentsRepository(a, b, c, d));

		private IMigration[] Migrations() => IsPostgres ? new IMigration[] { new M0449_AddMemberAvailabilityPg() } : new IMigration[] { new M0449_AddMemberAvailability() };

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

		private static MemberAvailability Weekly(string user, int departmentId = DepartmentId, int? level = null) => new MemberAvailability
		{
			DepartmentId = departmentId, UserId = user, Kind = (int)MemberAvailabilityKinds.Standby, DaysOfWeek = 2 | 8, StartMinuteOfDay = 1080, DurationMinutes = 720,
			EffectiveFrom = new DateTime(2026, 12, 1), EffectiveTo = new DateTime(2027, 2, 28), ResponseMinutes = 15, StaffingLevel = level,
			Source = (int)MemberAvailabilitySources.Member, CreatedOn = Now, CreatedByUserId = user
		};

		private static MemberAvailability OneOff(string user, DateTime start, DateTime end, int departmentId = DepartmentId) => new MemberAvailability
		{
			DepartmentId = departmentId, UserId = user, Kind = (int)MemberAvailabilityKinds.Unavailable, DaysOfWeek = 0, StartsOnUtc = start, EndsOnUtc = end,
			Source = (int)MemberAvailabilitySources.Supervisor, CreatedOn = Now, CreatedByUserId = "admin"
		};

		[Test]
		public async Task Windows_round_trip_and_the_department_read_keeps_weekly_rows_and_overlapping_one_offs()
		{
			var weekly = await Windows().InsertAsync(Weekly("member", level: 3), CancellationToken.None);
			var inside = await Windows().InsertAsync(OneOff("member", Now.AddDays(1), Now.AddDays(2)), CancellationToken.None);
			await Windows().InsertAsync(OneOff("other", Now.AddDays(10), Now.AddDays(11)), CancellationToken.None);
			var deleted = OneOff("member", Now.AddDays(1), Now.AddDays(2));
			deleted.IsDeleted = true;
			await Windows().InsertAsync(deleted, CancellationToken.None);
			await Windows().InsertAsync(Weekly("theirs", OtherDepartmentId, 1), CancellationToken.None);

			var stored = await Windows().GetByIdForDepartmentAsync(DepartmentId, weekly.MemberAvailabilityId);
			stored.Kind.Should().Be((int)MemberAvailabilityKinds.Standby);
			stored.DaysOfWeek.Should().Be(10);
			stored.StartMinuteOfDay.Should().Be(1080);
			stored.DurationMinutes.Should().Be(720);
			stored.EffectiveFrom.Should().Be(new DateTime(2026, 12, 1));
			stored.ResponseMinutes.Should().Be(15);
			stored.StaffingLevel.Should().Be(3);
			stored.StartsOnUtc.Should().BeNull();
			(await Windows().GetByIdForDepartmentAsync(OtherDepartmentId, weekly.MemberAvailabilityId)).Should().BeNull("a window is read in its department only");

			(await Windows().GetForUserAsync(DepartmentId, "MEMBER")).Select(w => w.MemberAvailabilityId)
				.Should().Equal(new[] { weekly.MemberAvailabilityId, inside.MemberAvailabilityId }, "user ids compare without case; deleted rows drop out");

			var range = await Windows().GetForDepartmentAsync(DepartmentId, Now, Now.AddDays(3));
			range.Select(w => w.MemberAvailabilityId).Should().BeEquivalentTo(new[] { weekly.MemberAvailabilityId, inside.MemberAvailabilityId });
			var oneOff = range.Single(w => w.MemberAvailabilityId == inside.MemberAvailabilityId);
			oneOff.StartsOnUtc.Should().Be(Now.AddDays(1));
			oneOff.EndsOnUtc.Should().Be(Now.AddDays(2));

			var withLevel = await Windows().GetWithStaffingLevelAsync(CancellationToken.None);
			withLevel.Select(w => w.UserId).Should().Equal("member", "theirs");

			stored.IsDeleted = true;
			stored.UpdatedOn = Now;
			stored.UpdatedByUserId = "member";
			await Windows().UpdateAsync(stored, CancellationToken.None);
			(await Windows().GetForUserAsync(DepartmentId, "member")).Should().ContainSingle();
			(await Windows().GetWithStaffingLevelAsync(CancellationToken.None)).Select(w => w.UserId).Should().Equal("theirs");
		}

		[Test]
		public async Task Labor_classes_round_trip_per_department_and_are_hard_deleted()
		{
			var career = await LaborClasses().InsertAsync(new MemberLaborClass
			{
				DepartmentId = DepartmentId, UserId = "member", ClassKind = (int)MemberLaborClassKinds.Career, EffectiveFrom = new DateTime(2026, 1, 1), CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			await LaborClasses().InsertAsync(new MemberLaborClass
			{
				DepartmentId = DepartmentId, UserId = "other", ClassKind = (int)MemberLaborClassKinds.Custom, CustomName = "Reserve", CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);
			await LaborClasses().InsertAsync(new MemberLaborClass
			{
				DepartmentId = OtherDepartmentId, UserId = "member", ClassKind = (int)MemberLaborClassKinds.Volunteer, CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);

			(await LaborClasses().GetForDepartmentAsync(DepartmentId)).Select(c => c.UserId).Should().Equal("member", "other");
			(await LaborClasses().GetForUserAsync(DepartmentId, "Member")).Should().ContainSingle().Which.EffectiveFrom.Should().Be(new DateTime(2026, 1, 1));
			(await LaborClasses().GetForDepartmentAsync(DepartmentId)).Single(c => c.UserId == "other").CustomName.Should().Be("Reserve");
			(await LaborClasses().GetByIdForDepartmentAsync(OtherDepartmentId, career.MemberLaborClassId)).Should().BeNull();

			var stored = await LaborClasses().GetByIdForDepartmentAsync(DepartmentId, career.MemberLaborClassId);
			await LaborClasses().DeleteAsync(stored, CancellationToken.None);
			(await LaborClasses().GetByIdForDepartmentAsync(DepartmentId, career.MemberLaborClassId)).Should().BeNull();
			(await LaborClasses().GetForUserAsync(OtherDepartmentId, "member")).Should().ContainSingle();
		}

		[Test]
		public async Task Segment_adjustments_are_read_for_shift_days_and_ranges()
		{
			ShiftSegmentAdjustment Adjustment(int day, string user, int kind, DateTime start, DateTime end, int departmentId = DepartmentId) => new ShiftSegmentAdjustment
			{
				DepartmentId = departmentId, ShiftId = 40, ShiftDayId = day, UserId = user, Kind = kind, DepartmentGroupId = kind == 0 ? 5 : (int?)null,
				StartsOnUtc = start, EndsOnUtc = end, CreatedOn = Now, CreatedByUserId = "admin"
			};

			var partial = await Adjustments().InsertAsync(Adjustment(400, "member", (int)ShiftSegmentAdjustmentKinds.Partial, Now, Now.AddHours(6)), CancellationToken.None);
			var holdover = await Adjustments().InsertAsync(Adjustment(400, "other", (int)ShiftSegmentAdjustmentKinds.Holdover, Now.AddHours(24), Now.AddHours(26)), CancellationToken.None);
			await Adjustments().InsertAsync(Adjustment(401, "member", (int)ShiftSegmentAdjustmentKinds.EarlyRelief, Now.AddHours(46), Now.AddHours(48)), CancellationToken.None);
			await Adjustments().InsertAsync(Adjustment(400, "theirs", (int)ShiftSegmentAdjustmentKinds.Holdover, Now, Now.AddHours(1), OtherDepartmentId), CancellationToken.None);

			var forDay = await Adjustments().GetForShiftDaysAsync(DepartmentId, new[] { 400, 400 });
			forDay.Select(a => a.ShiftSegmentAdjustmentId).Should().Equal(partial.ShiftSegmentAdjustmentId, holdover.ShiftSegmentAdjustmentId);
			forDay[0].DepartmentGroupId.Should().Be(5);
			forDay[1].StartsOnUtc.Should().Be(Now.AddHours(24));
			(await Adjustments().GetForShiftDaysAsync(DepartmentId, new[] { 400, 401 })).Should().HaveCount(3);
			(await Adjustments().GetForShiftDaysAsync(DepartmentId, new int[0])).Should().BeEmpty();

			(await Adjustments().GetForDepartmentAsync(DepartmentId, Now.AddHours(20), Now.AddHours(47))).Should().HaveCount(2);

			var stored = await Adjustments().GetByIdForDepartmentAsync(DepartmentId, holdover.ShiftSegmentAdjustmentId);
			stored.IsDeleted = true;
			stored.UpdatedOn = Now;
			stored.UpdatedByUserId = "admin";
			await Adjustments().UpdateAsync(stored, CancellationToken.None);
			(await Adjustments().GetForShiftDaysAsync(DepartmentId, new[] { 400 })).Should().ContainSingle();
			(await Adjustments().GetByIdForDepartmentAsync(OtherDepartmentId, partial.ShiftSegmentAdjustmentId)).Should().BeNull();
		}

		[Test]
		public async Task Rolling_back_M0449_removes_the_tables_and_the_flags_dependents()
		{
			await using (var database = Connect(_connection))
			{
				var flagId = await database.ExecuteScalarAsync<int>($"SELECT {Table("FeatureFlagId")} FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.Availability'");
				flagId.Should().BePositive("M0449 seeds the flag");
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
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.Availability'")).Should().Be(0);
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
