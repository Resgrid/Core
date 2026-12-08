using System;
using System.Collections.Concurrent;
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
	/// Real-database proof for the Shifts SM1 roster reads and the M0445 time columns (shifts plan §4.2, §4.3, SF-08, SF-13) on both engines:
	/// shift definitions come back with their standing roster, admins, groups, group roles and department groups, and never another
	/// department's; shift days are read by local date inclusive of both ends and only for the department; the stored instants and the start
	/// minute and length round-trip; a missing table throws (never an empty roster); and the M0445 rollback removes the four columns. The
	/// shift tables are stand-ins with only the columns the reads use. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION /
	/// RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class RosterReadRepositoryDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "roster_reads_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private RosterReadRepository Reads()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));

			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(SelectByIdQuery)] = new SelectByIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return new RosterReadRepository(connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private IMigration[] Migrations() => IsPostgres ? new IMigration[] { new M0445_AddShiftTimeModelPg() } : new IMigration[] { new M0445_AddShiftTimeModel() };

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
				// Stand-ins for the shift tables M0445 alters and the roster reads use (only the columns they read).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				var timestamp = IsPostgres ? "timestamp" : "datetime2";
				await setup.ExecuteAsync($"CREATE TABLE {Table("Shifts")} ({Table("ShiftId")} int PRIMARY KEY, {Table("DepartmentId")} int NOT NULL, " +
					$"{Table("Name")} {text} NULL, {Table("StartTime")} {text} NULL, {Table("EndTime")} {text} NULL, {Table("AssignmentType")} int NOT NULL DEFAULT 0)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftDays")} ({Table("ShiftDayId")} {identity}, {Table("ShiftId")} int NOT NULL, " +
					$"{Table("Day")} {timestamp} NOT NULL, {Table("Processed")} {flag} NULL)");
				// EffectiveFrom / EffectiveTo: M0455 (SM2 VS9) effective-dated standing roster, department-local dates.
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftPersons")} ({Table("ShiftPersonId")} {identity}, {Table("ShiftId")} int NOT NULL, " +
					$"{Table("UserId")} {text} NOT NULL, {Table("GroupId")} int NULL, {Table("EffectiveFrom")} date NULL, {Table("EffectiveTo")} date NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftAdmins")} ({Table("ShiftAdminId")} {identity}, {Table("ShiftId")} int NOT NULL, {Table("UserId")} {text} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftGroups")} ({Table("ShiftGroupId")} int PRIMARY KEY, {Table("ShiftId")} int NOT NULL, {Table("DepartmentGroupId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftGroupRoles")} ({Table("ShiftGroupRoleId")} {identity}, {Table("ShiftGroupId")} int NOT NULL, " +
					$"{Table("PersonnelRoleId")} int NOT NULL, {Table("Required")} int NOT NULL, {Table("Optional")} int NOT NULL DEFAULT 0)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("DepartmentGroups")} ({Table("DepartmentGroupId")} int PRIMARY KEY, {Table("DepartmentId")} int NOT NULL, {Table("Name")} {text} NULL)");
			}

			MigrateUp();
		}

		private void MigrateUp()
		{
			_runner?.Dispose();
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
		public async Task Seed()
		{
			await using var db = Connect(_connection);
			foreach (var table in new[] { "ShiftGroupRoles", "ShiftGroups", "ShiftAdmins", "ShiftPersons", "ShiftDays", "Shifts", "DepartmentGroups" })
				await db.ExecuteAsync("DELETE FROM " + Table(table));

			string Insert(string table, params string[] columns) =>
				$"INSERT INTO {Table(table)} ({string.Join(", ", columns.Select(Table))}) VALUES ({string.Join(", ", columns.Select(c => "@" + c))})";

			await db.ExecuteAsync(Insert("Shifts", "ShiftId", "DepartmentId", "Name", "StartTime", "EndTime"), new[]
			{
				new { ShiftId = 1, DepartmentId, Name = "A Platoon", StartTime = "07:00", EndTime = "07:00" },
				new { ShiftId = 2, DepartmentId, Name = "Days", StartTime = "07:00", EndTime = "19:00" },
				new { ShiftId = 3, DepartmentId = OtherDepartmentId, Name = "Elsewhere", StartTime = "08:00", EndTime = "20:00" }
			});
			await db.ExecuteAsync(Insert("DepartmentGroups", "DepartmentGroupId", "DepartmentId", "Name"), new[]
			{
				new { DepartmentGroupId = 10, DepartmentId, Name = "Station 1" },
				new { DepartmentGroupId = 30, DepartmentId = OtherDepartmentId, Name = "Other station" }
			});
			await db.ExecuteAsync(Insert("ShiftGroups", "ShiftGroupId", "ShiftId", "DepartmentGroupId"), new[]
			{
				new { ShiftGroupId = 100, ShiftId = 1, DepartmentGroupId = 10 },
				new { ShiftGroupId = 300, ShiftId = 3, DepartmentGroupId = 30 }
			});
			await db.ExecuteAsync(Insert("ShiftGroupRoles", "ShiftGroupId", "PersonnelRoleId", "Required"), new[]
			{
				new { ShiftGroupId = 100, PersonnelRoleId = 5, Required = 2 },
				new { ShiftGroupId = 300, PersonnelRoleId = 6, Required = 1 }
			});
			await db.ExecuteAsync(Insert("ShiftPersons", "ShiftId", "UserId", "GroupId"), new[]
			{
				new { ShiftId = 1, UserId = "alice", GroupId = (int?)10 },
				new { ShiftId = 1, UserId = "bob", GroupId = (int?)null },
				new { ShiftId = 3, UserId = "outsider", GroupId = (int?)30 }
			});
			await db.ExecuteAsync(Insert("ShiftAdmins", "ShiftId", "UserId"), new[] { new { ShiftId = 1, UserId = "boss" }, new { ShiftId = 3, UserId = "other-boss" } });
			await db.ExecuteAsync(Insert("ShiftDays", "ShiftId", "Day"), new[]
			{
				new { ShiftId = 1, Day = new DateTime(2026, 3, 6) },
				new { ShiftId = 1, Day = new DateTime(2026, 3, 7) },
				new { ShiftId = 2, Day = new DateTime(2026, 3, 8) },
				new { ShiftId = 1, Day = new DateTime(2026, 3, 9) },
				new { ShiftId = 3, Day = new DateTime(2026, 3, 7) }
			});
		}

		[Test, Order(1)]
		public async Task Definitions_carry_their_roster_groups_and_roles_and_stay_in_the_department()
		{
			var shifts = await Reads().GetShiftDefinitionsAsync(DepartmentId);

			shifts.Select(s => s.ShiftId).Should().Equal(1, 2);
			var platoon = shifts[0];
			platoon.Name.Should().Be("A Platoon");
			platoon.Personnel.Select(p => p.UserId).Should().BeEquivalentTo("alice", "bob");
			platoon.Personnel.Single(p => p.UserId == "alice").GroupId.Should().Be(10);
			platoon.Admins.Select(a => a.UserId).Should().Equal("boss");
			var group = platoon.Groups.Should().ContainSingle().Subject;
			group.DepartmentGroupId.Should().Be(10);
			group.DepartmentGroup.Name.Should().Be("Station 1");
			group.Roles.Should().ContainSingle().Which.Required.Should().Be(2);
			platoon.Days.Should().BeEmpty("days are read by date range, never all of them (SF-08)");
			shifts[1].Groups.Should().BeEmpty();
			shifts[1].Personnel.Should().BeEmpty();

			(await Reads().GetShiftDefinitionsAsync(99)).Should().BeEmpty();
		}

		[Test, Order(2)]
		public async Task Days_are_read_by_local_date_inclusive_and_only_for_the_department()
		{
			var days = await Reads().GetShiftDaysInRangeAsync(DepartmentId, new DateTime(2026, 3, 7), new DateTime(2026, 3, 8));

			days.Select(d => (d.ShiftId, d.Day)).Should().Equal((1, new DateTime(2026, 3, 7)), (2, new DateTime(2026, 3, 8)));
			(await Reads().GetShiftDaysInRangeAsync(DepartmentId, new DateTime(2026, 3, 9), new DateTime(2026, 3, 6))).Should().HaveCount(4, "a reversed range is read the right way round");
			(await Reads().GetShiftDaysForShiftAsync(1)).Select(d => d.Day.Day).Should().Equal(6, 7, 9);
		}

		[Test, Order(3)]
		public async Task Instants_and_shift_times_round_trip()
		{
			var day = (await Reads().GetShiftDaysForShiftAsync(1)).First();
			day.StartsOnUtc.Should().BeNull();

			(await Reads().UpdateShiftDayInstantsAsync(day.ShiftDayId, new DateTime(2026, 3, 6, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 7, 12, 0, 0, DateTimeKind.Utc)))
				.Should().Be(1);
			(await Reads().UpdateShiftTimesAsync(1, 420, 2880, "07:00", "07:00")).Should().Be(1);

			var stored = (await Reads().GetShiftDaysForShiftAsync(1)).First();
			stored.StartsOnUtc.Should().Be(new DateTime(2026, 3, 6, 12, 0, 0));
			stored.EndsOnUtc.Should().Be(new DateTime(2026, 3, 7, 12, 0, 0));
			var shift = (await Reads().GetShiftDefinitionsAsync(DepartmentId)).Single(s => s.ShiftId == 1);
			shift.StartMinuteOfDay.Should().Be(420);
			shift.DurationMinutes.Should().Be(2880);

			(await Reads().UpdateShiftDayInstantsAsync(day.ShiftDayId, null, null)).Should().Be(1);
			(await Reads().GetShiftDaysForShiftAsync(1)).First().StartsOnUtc.Should().BeNull();
		}

		[Test, Order(4)]
		public async Task Stored_days_still_running_are_found_by_their_end_and_only_for_the_department()
		{
			// 2026-03-06 was stamped four days long (its shift since shortened); 2026-03-07 has no instants and follows its shift.
			var sixth = (await Reads().GetShiftDaysForShiftAsync(1)).First();
			await Reads().UpdateShiftDayInstantsAsync(sixth.ShiftDayId, new DateTime(2026, 3, 6, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc));
			var other = (await Reads().GetShiftDaysForShiftAsync(3)).Single();
			await Reads().UpdateShiftDayInstantsAsync(other.ShiftDayId, new DateTime(2026, 3, 7, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 11, 12, 0, 0, DateTimeKind.Utc));

			var running = await Reads().GetShiftDaysEndingAfterAsync(DepartmentId, new DateTime(2026, 2, 20), new DateTime(2026, 3, 8), new DateTime(2026, 3, 9, 8, 0, 0, DateTimeKind.Utc));

			running.Select(d => d.ShiftDayId).Should().Equal(sixth.ShiftDayId);
			(await Reads().GetShiftDaysEndingAfterAsync(DepartmentId, new DateTime(2026, 2, 20), new DateTime(2026, 3, 8), new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc)))
				.Should().BeEmpty("the end is exclusive");
		}

		[Test, Order(5)]
		public async Task A_missing_table_throws_instead_of_returning_an_empty_roster()
		{
			await using (var db = Connect(_connection))
				await db.ExecuteAsync(IsPostgres ? "ALTER TABLE shiftadmins RENAME TO shiftadmins_gone" : "EXEC sp_rename 'ShiftAdmins', 'ShiftAdmins_Gone'");
			try
			{
				Func<Task> read = () => Reads().GetShiftDefinitionsAsync(DepartmentId);
				await read.Should().ThrowAsync<Exception>();
			}
			finally
			{
				await using var db = Connect(_connection);
				await db.ExecuteAsync(IsPostgres ? "ALTER TABLE shiftadmins_gone RENAME TO shiftadmins" : "EXEC sp_rename 'ShiftAdmins_Gone', 'ShiftAdmins'");
			}
		}

		[Test, Order(100)]
		public async Task The_M0445_rollback_removes_the_time_columns()
		{
			try
			{
				_runner.GetRequiredService<IMigrationRunner>().MigrateDown(0);

				await using var db = Connect(_connection);
				var columns = (await db.QueryAsync<string>(IsPostgres
					? "SELECT column_name FROM information_schema.columns WHERE table_name IN ('shifts', 'shiftdays')"
					: "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME IN ('Shifts', 'ShiftDays')")).Select(c => c.ToLowerInvariant()).ToList();
				columns.Should().NotContain(new[] { "startminuteofday", "durationminutes", "startsonutc", "endsonutc" });
				columns.Should().Contain("day", "only the M0445 columns go");
			}
			finally
			{
				MigrateUp();
			}
		}
	}
}
