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
	/// Real-database proof for the Shifts SM4 coverage alerts repository (M0451) on both engines: rows round-trip and never cross departments;
	/// one alert per department and fingerprint (the unique index the analyzer's insert race relies on); the day range is inclusive and the open
	/// read leaves resolved alerts out; the worker's starting set is every department with a shift day in the range or an open alert from a
	/// date on; and rolling M0451 back removes the table and the flag's dependent rows.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftCoverageRepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "coverage_repos_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);
		private static readonly DateTime Day = new DateTime(2026, 12, 9);
		private static readonly string[] OwnTables = { "ShiftCoverageAlerts" };
		private static readonly string[] StandInTables = { "ShiftDays", "Shifts" };

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private ShiftCoverageAlertsRepository Alerts()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));

			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			queries[typeof(SelectByIdQuery)] = new SelectByIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return new ShiftCoverageAlertsRepository(connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0451_AddShiftCoverageAlertsPg() }
			: new IMigration[] { new M0451_AddShiftCoverageAlerts() };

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

				// Stand-ins for the feature flag tables the migration seeds and cleans, and for the shift tables the worker's starting set reads
				// (only the columns they use).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				var timestamp = IsPostgres ? "timestamp without time zone" : "datetime2";
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Table("FeatureFlagId")} {identity}, {Table("FlagKey")} {text} NOT NULL, {Table("Name")} {text} NOT NULL, " +
					$"{Table("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Table("Category")} {text} NULL, {Table("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Table(dependent)} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlagPrerequisites")} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL, {Table("RequiredFeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("Shifts")} ({Table("ShiftId")} int PRIMARY KEY, {Table("DepartmentId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftDays")} ({Table("ShiftDayId")} {identity}, {Table("ShiftId")} int NOT NULL, {Table("Day")} {timestamp} NOT NULL)");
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
			foreach (var table in OwnTables.Concat(StandInTables))
				await database.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private static ShiftCoverageAlert Alert(int shiftDayId, DateTime day, int departmentId = DepartmentId, int kind = 0, int? groupId = 100, int? roleId = 4,
			int? positionId = null, DateTime? resolvedOn = null)
		{
			var starts = DateTime.SpecifyKind(day.AddHours(7), DateTimeKind.Utc);
			return new ShiftCoverageAlert
			{
				DepartmentId = departmentId, ShiftId = 10, ShiftDayId = shiftDayId, Day = day, StartsOnUtc = starts, EndsOnUtc = starts.AddDays(1), Kind = kind,
				DepartmentGroupId = groupId, RoleId = roleId, ShiftPositionId = positionId, Required = 2, Filled = 1,
				Fingerprint = $"{shiftDayId}:{kind}:{groupId ?? 0}:{roleId ?? 0}:{positionId ?? 0}", FirstSeenOn = Now, LastSeenOn = Now, ResolvedOn = resolvedOn
			};
		}

		[Test]
		public async Task Alerts_round_trip_per_department_with_one_alert_per_fingerprint()
		{
			var stored = await Alerts().InsertAsync(Alert(55, Day, kind: 1, groupId: null, roleId: 1, positionId: 31), CancellationToken.None);
			stored.ShiftCoverageAlertId.Should().BePositive();
			await Alerts().InsertAsync(Alert(55, Day, OtherDepartmentId, kind: 1, groupId: null, roleId: 1, positionId: 31), CancellationToken.None);

			var read = await Alerts().GetByFingerprintAsync(DepartmentId, "55:1:0:1:31");
			read.ShiftCoverageAlertId.Should().Be(stored.ShiftCoverageAlertId);
			read.ShiftId.Should().Be(10);
			read.ShiftDayId.Should().Be(55);
			read.Day.Should().Be(Day);
			read.StartsOnUtc.Should().Be(Day.AddHours(7));
			read.EndsOnUtc.Should().Be(Day.AddHours(31));
			read.Kind.Should().Be(1);
			read.DepartmentGroupId.Should().BeNull();
			read.RoleId.Should().Be(1);
			read.ShiftPositionId.Should().Be(31);
			read.Required.Should().Be(2);
			read.Filled.Should().Be(1);
			read.Shortfall.Should().Be(1);
			read.FirstSeenOn.Should().Be(Now);
			read.NotifiedOn.Should().BeNull();
			read.ResolvedOn.Should().BeNull();
			(await Alerts().GetByFingerprintAsync(OtherDepartmentId, "55:1:0:1:31")).ShiftCoverageAlertId.Should().NotBe(stored.ShiftCoverageAlertId,
				"the same need in another department is its own alert");

			await FluentActions.Awaiting(() => Alerts().InsertAsync(Alert(55, Day, kind: 1, groupId: null, roleId: 1, positionId: 31), CancellationToken.None))
				.Should().ThrowAsync<Exception>("one alert per department and fingerprint: a second host's insert of the same need fails");

			read.Filled = 0;
			read.LastSeenOn = Now.AddHours(1);
			read.NotifiedOn = Now.AddMinutes(5);
			read.ResolvedOn = Now.AddHours(2);
			await Alerts().UpdateAsync(read, CancellationToken.None);
			var updated = await Alerts().GetByFingerprintAsync(DepartmentId, "55:1:0:1:31");
			updated.Filled.Should().Be(0);
			updated.LastSeenOn.Should().Be(Now.AddHours(1));
			updated.NotifiedOn.Should().Be(Now.AddMinutes(5));
			updated.ResolvedOn.Should().Be(Now.AddHours(2));
		}

		[Test]
		public async Task Day_reads_are_inclusive_scoped_and_the_open_read_leaves_resolved_alerts_out()
		{
			await Alerts().InsertAsync(Alert(1, Day.AddDays(-1)), CancellationToken.None);
			await Alerts().InsertAsync(Alert(2, Day), CancellationToken.None);
			await Alerts().InsertAsync(Alert(3, Day.AddDays(3), resolvedOn: Now), CancellationToken.None);
			await Alerts().InsertAsync(Alert(4, Day.AddDays(7)), CancellationToken.None);
			await Alerts().InsertAsync(Alert(5, Day.AddDays(8)), CancellationToken.None);
			await Alerts().InsertAsync(Alert(6, Day, OtherDepartmentId), CancellationToken.None);

			(await Alerts().GetForDaysAsync(DepartmentId, Day, Day.AddDays(7))).Select(a => a.ShiftDayId).Should().Equal(2, 3, 4);
			(await Alerts().GetOpenAsync(DepartmentId, Day, Day.AddDays(7))).Select(a => a.ShiftDayId).Should().Equal(2, 4);
			(await Alerts().GetOpenAsync(OtherDepartmentId, Day, Day.AddDays(7))).Select(a => a.ShiftDayId).Should().Equal(6);
			(await Alerts().GetByFingerprintAsync(OtherDepartmentId, "2:0:100:4:0")).Should().BeNull("an alert is read in its department only");
		}

		[Test]
		public async Task The_starting_set_is_every_department_with_a_shift_day_ahead_or_an_open_alert()
		{
			await using (var database = Connect(_connection))
			{
				await database.ExecuteAsync($"INSERT INTO {Table("Shifts")} ({Table("ShiftId")}, {Table("DepartmentId")}) VALUES (10, 7), (11, 8), (12, 9), (13, 12)");
				await database.ExecuteAsync($"INSERT INTO {Table("ShiftDays")} ({Table("ShiftId")}, {Table("Day")}) VALUES (@A, @D1), (@A, @D2), (@B, @D3), (@C, @Before), (@E, @After)",
					new { A = 10, B = 11, C = 12, E = 13, D1 = Day, D2 = Day.AddDays(1), D3 = Day.AddDays(7).AddHours(23), Before = Day.AddDays(-1), After = Day.AddDays(8) });
			}

			(await Alerts().GetDepartmentIdsWithShiftDaysAsync(Day, Day.AddDays(7))).Should().Equal(new[] { 7, 8 },
				"the range is whole dates, both ends included, each department once");

			await Alerts().InsertAsync(Alert(1, Day.AddDays(-2), 20), CancellationToken.None);
			await Alerts().InsertAsync(Alert(2, Day, 21), CancellationToken.None);
			await Alerts().InsertAsync(Alert(3, Day.AddDays(2), 21), CancellationToken.None);
			await Alerts().InsertAsync(Alert(4, Day.AddDays(2), 22, resolvedOn: Now), CancellationToken.None);

			(await Alerts().GetDepartmentIdsWithOpenAlertsAsync(Day)).Should().Equal(new[] { 21 }, "only open alerts from the date on");
		}

		[Test]
		public async Task Rolling_back_M0451_removes_the_table_and_the_flags_dependents()
		{
			await using (var database = Connect(_connection))
			{
				var flagId = await database.ExecuteScalarAsync<int>($"SELECT {Table("FeatureFlagId")} FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.Coverage'");
				flagId.Should().BePositive("M0451 seeds the flag");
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
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.Coverage'")).Should().Be(0);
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
