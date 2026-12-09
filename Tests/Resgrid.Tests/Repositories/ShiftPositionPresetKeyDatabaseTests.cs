using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Services;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// PR #602 review CR049, real-database proof for M0464 on both engines. Seats M0448 let in (same-name seats per unit, and the same console
	/// preset twice from the old race) survive the migration keyless. UX_ShiftPositions_Dept_Shift_PresetKey then refuses a second live seat with a
	/// preset key on a shift (a violation <see cref="ShiftPackStoreErrors.IsUniqueViolation"/> recognises) and allows one after a soft delete, on
	/// another shift or department, and any number of keyless seats of one name. Through the real positions service and repository, an ECC preset
	/// whose request read the shift before another request inserted it is reported as existing with that seat, and the shift keeps one. Down drops
	/// the index and the column; up again restores them. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION
	/// (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftPositionPresetKeyDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "shift_position_preset_";
		private const int Dept = 9649;
		private const int OtherDept = 9650;
		private const string Admin = "ADMIN-CR049";
		private static readonly DateTime On = new DateTime(2026, 12, 8, 12, 0, 0);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string T(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private ShiftPositionsRepository Repository()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return new ShiftPositionsRepository(connections.Object, configuration, Mock.Of<IUnitOfWork>(), new QueryFactory(list.Object));
		}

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

			if (IsPostgres)
			{
				await using var setup = Connect(_connection);
				await setup.OpenAsync();
				await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
				// The connection pool learned its types before the extension existed.
				await ((NpgsqlConnection)setup).ReloadTypesAsync();
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(() => IsPostgres
				? new IMigration[] { new M0448_AddShiftPositionsPg(), new M0464_AddShiftPositionPresetKeyPg() }
				: new IMigration[] { new M0448_AddShiftPositions(), new M0464_AddShiftPositionPresetKey() });
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer();
				r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			var migrations = _runner.GetRequiredService<IMigrationRunner>();
			migrations.MigrateUp(448);

			// What M0448 let in on shift 1: a "Driver" seat per unit (real seats), and the console preset twice (the race CR049 is about).
			await using (var seed = Connect(_connection))
			{
				var no = IsPostgres ? "false" : "0";
				var yes = IsPostgres ? "true" : "1";
				await seed.ExecuteAsync($@"INSERT INTO {T("ShiftPositions")} ({Cols("DepartmentId", "ShiftId", "Name", "UnitId", "MinimumCount", "IsRequired", "QualificationMode", "SortOrder", "IsDeleted", "CreatedOn")}) VALUES
					({Dept}, 1, 'Driver', 10, 1, {yes}, 0, 0, {no}, @On), ({Dept}, 1, 'Driver', 11, 1, {yes}, 0, 1, {no}, @On),
					({Dept}, 1, 'Call taker', NULL, 1, {yes}, 0, 2, {no}, @On), ({Dept}, 1, 'Call taker', NULL, 1, {yes}, 0, 3, {no}, @On)", new { On });
			}

			migrations.MigrateUp();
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

		private string Cols(params string[] names) => string.Join(", ", names.Select(T));

		private static ShiftPosition Seat(int departmentId, int shiftId, string name, string presetKey = null, int? unitId = null) => new ShiftPosition
		{
			DepartmentId = departmentId, ShiftId = shiftId, Name = name, PresetKey = presetKey, UnitId = unitId, MinimumCount = 1, IsRequired = true, CreatedOn = On
		};

		private async Task<long> ScalarAsync(string sql, object parameters = null)
		{
			await using var database = Connect(_connection);
			return Convert.ToInt64(await database.ExecuteScalarAsync(sql, parameters));
		}

		private Task<long> LiveWithKeyAsync(int departmentId, int shiftId, string presetKey) => ScalarAsync(
			$"SELECT COUNT(*) FROM {T("ShiftPositions")} WHERE {T("DepartmentId")} = @DepartmentId AND {T("ShiftId")} = @ShiftId AND {T("PresetKey")} = @PresetKey " +
			$"AND {T("IsDeleted")} = {(IsPostgres ? "false" : "0")}", new { DepartmentId = departmentId, ShiftId = shiftId, PresetKey = presetKey });

		private Task<long> ColumnCountAsync() => ScalarAsync(
			"SELECT COUNT(*) FROM information_schema.columns WHERE table_name = @Table AND column_name = @Column", new { Table = T("ShiftPositions"), Column = T("PresetKey") });

		private Task<long> IndexCountAsync() => ScalarAsync(IsPostgres
			? "SELECT COUNT(*) FROM pg_indexes WHERE indexname = 'ux_shiftpositions_dept_shift_presetkey'"
			: "SELECT COUNT(*) FROM sys.indexes WHERE name = 'UX_ShiftPositions_Dept_Shift_PresetKey' AND is_unique = 1 AND has_filter = 1");

		[Test]
		public async Task Seats_the_old_schema_let_in_survive_without_a_key()
		{
			var seats = await Repository().GetForShiftAsync(Dept, 1);

			seats.Select(s => (s.Name, s.UnitId)).Should().Equal(("Driver", (int?)10), ("Driver", (int?)11), ("Call taker", (int?)null), ("Call taker", (int?)null));
			seats.Should().OnlyContain(s => s.PresetKey == null);
		}

		[Test]
		public async Task A_second_live_seat_for_a_preset_is_refused_and_one_is_allowed_after_a_soft_delete()
		{
			var repository = Repository();
			var first = await repository.InsertAsync(Seat(Dept, 2, "Call taker", "call-taker"), CancellationToken.None);

			Func<Task> again = () => repository.InsertAsync(Seat(Dept, 2, "Call taker (2)", "call-taker"), CancellationToken.None);
			var thrown = (await again.Should().ThrowAsync<DbException>()).Which;
			ShiftPackStoreErrors.IsUniqueViolation(thrown).Should().BeTrue();
			if (IsPostgres)
				((PostgresException)thrown).SqlState.Should().Be("23505");
			else
				((SqlException)thrown).Number.Should().BeOneOf(2601, 2627);
			(await LiveWithKeyAsync(Dept, 2, "call-taker")).Should().Be(1);

			first.IsDeleted = true;
			await repository.UpdateAsync(first, CancellationToken.None);
			var replacement = await repository.InsertAsync(Seat(Dept, 2, "Call taker", "call-taker"), CancellationToken.None);

			replacement.ShiftPositionId.Should().NotBe(first.ShiftPositionId);
			(await LiveWithKeyAsync(Dept, 2, "call-taker")).Should().Be(1);
			(await repository.GetForShiftAsync(Dept, 2)).Should().ContainSingle().Which.ShiftPositionId.Should().Be(replacement.ShiftPositionId);
		}

		[Test]
		public async Task The_key_is_unique_per_department_and_shift_and_keyless_seats_are_not_constrained()
		{
			var repository = Repository();
			await repository.InsertAsync(Seat(Dept, 3, "Supervisor", "supervisor"), CancellationToken.None);
			await repository.InsertAsync(Seat(Dept, 4, "Supervisor", "supervisor"), CancellationToken.None);
			await repository.InsertAsync(Seat(OtherDept, 3, "Supervisor", "supervisor"), CancellationToken.None);
			await repository.InsertAsync(Seat(Dept, 3, "Supervisor"), CancellationToken.None);
			await repository.InsertAsync(Seat(Dept, 3, "Supervisor"), CancellationToken.None);
			await repository.InsertAsync(Seat(Dept, 3, "Driver", null, 10), CancellationToken.None);
			await repository.InsertAsync(Seat(Dept, 3, "Driver", null, 11), CancellationToken.None);

			(await repository.GetForShiftAsync(Dept, 3)).Select(s => s.Name).Should().Equal("Supervisor", "Supervisor", "Supervisor", "Driver", "Driver");
			(await LiveWithKeyAsync(Dept, 4, "supervisor")).Should().Be(1);
			(await LiveWithKeyAsync(OtherDept, 3, "supervisor")).Should().Be(1);
		}

		[Test]
		public async Task A_preset_another_request_inserted_after_this_ones_read_is_reported_as_existing_with_that_seat()
		{
			const int shiftId = 5;
			var rotations = new Mock<IShiftRotationService>();
			rotations.Setup(r => r.GetAccessAsync(Dept, Admin)).ReturnsAsync(new RotationAccess { Enabled = true, IsMember = true, IsDepartmentAdmin = true });
			var shifts = new Mock<IShiftsService>();
			shifts.Setup(s => s.GetShiftByIdAsync(shiftId)).ReturnsAsync(new Shift { ShiftId = shiftId, DepartmentId = Dept, Name = "Console", Groups = new List<ShiftGroup>() });
			var real = new ShiftPositionsService(Repository(), Mock.Of<IPersonnelRoleCoveragesRepository>(), Mock.Of<IShiftSeatOverridesRepository>(), rotations.Object,
				shifts.Object, Mock.Of<IPersonnelRolesService>(), Mock.Of<IUnitsService>(), new Lazy<IRosterService>(() => Mock.Of<IRosterService>()),
				new Lazy<ICertificationService>(() => Mock.Of<ICertificationService>()), Mock.Of<IEventAggregator>(), Mock.Of<IDepartmentsService>(),
				Mock.Of<IDepartmentGroupsService>(), Mock.Of<IMemberLeaveService>(), new Lazy<IMemberAvailabilityService>(() => Mock.Of<IMemberAvailabilityService>()));

			// The other request's seat, inserted after this request read the shift (its first read comes back empty).
			var winner = (await real.SavePositionAsync(Seat(Dept, shiftId, "Call taker", "call-taker"), Admin)).Value;
			var reads = 0;
			var positions = new Mock<IShiftPositionsService>();
			positions.Setup(p => p.GetPositionsAsync(Dept, shiftId))
				.Returns((int departmentId, int id) => Interlocked.Increment(ref reads) == 1 ? Task.FromResult(new List<ShiftPosition>()) : real.GetPositionsAsync(departmentId, id));
			positions.Setup(p => p.SavePositionAsync(It.IsAny<ShiftPosition>(), Admin, It.IsAny<CancellationToken>()))
				.Returns((ShiftPosition p, string userId, CancellationToken token) => real.SavePositionAsync(p, userId, token));
			var packs = new Mock<IShiftPacksService>();
			packs.Setup(p => p.GetAccessAsync(Dept, Admin)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = true, Ecc = true });
			packs.Setup(p => p.IsPackEnabledAsync(Dept, It.IsAny<string>())).ReturnsAsync(true);
			var ecc = new EccPackService(packs.Object, positions.Object, shifts.Object, Mock.Of<IPersonnelRolesService>(), Mock.Of<IRosterService>(),
				Mock.Of<IDepartmentsService>(), Mock.Of<IUserProfileService>());

			var result = await ecc.AddConsolePositionsAsync(Dept, Admin, shiftId, new[] { "call-taker", "supervisor" });

			result.Positions.Select(p => (p.Key, p.Outcome)).Should().Equal(("call-taker", EccPositionOutcomes.Exists), ("supervisor", EccPositionOutcomes.Added));
			result.Positions[0].ShiftPositionId.Should().Be(winner.ShiftPositionId);
			(await real.GetPositionsAsync(Dept, shiftId)).Select(p => (p.Name, p.PresetKey)).Should().Equal(("Call taker", "call-taker"), ("Communications supervisor", "supervisor"));
		}

		[Test]
		public async Task Down_drops_the_index_and_the_column_and_up_restores_them()
		{
			var migrations = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				migrations.MigrateDown(448);
				(await IndexCountAsync()).Should().Be(0);
				(await ColumnCountAsync()).Should().Be(0);
				(await ScalarAsync($"SELECT COUNT(*) FROM {T("ShiftPositions")} WHERE {T("DepartmentId")} = {Dept} AND {T("ShiftId")} = 1")).Should().Be(4, "down keeps the seats");
			}
			finally
			{
				migrations.MigrateUp();
			}

			(await IndexCountAsync()).Should().Be(1);
			(await ColumnCountAsync()).Should().Be(1);
		}
	}
}
