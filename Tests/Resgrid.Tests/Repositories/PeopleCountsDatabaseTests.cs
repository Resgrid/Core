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
using Resgrid.Model.PeopleCounts;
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
	/// Real-database proof for the People Counts repository (M0437) on both engines: a settings save writes the settings only and takes
	/// its level from the count stored at the write; an hour is rebuilt from its stored readings under the area's lock, so concurrent
	/// recomputes never leave a row that misses a reading; a level moves only while its count is still the newest; an area goes with its
	/// readings and hours in one transaction. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION
	/// (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class PeopleCountsDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "people_counts_";
		private const int DepartmentId = 7;
		private static readonly DateTime Base = new DateTime(2026, 7, 4, 14, 0, 0, DateTimeKind.Utc);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		/// <summary>A repository with its own real unit of work, as one request has.</summary>
		private PeopleCountsRepository Repository()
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

			return new PeopleCountsRepository(connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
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

				// The data source loaded its types before citext existed; without a reload a citext column cannot be read back.
				await ((NpgsqlConnection)setup).ReloadTypesAsync();
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres
				? new IMigration[] { new M0437_AddPeopleCountsPg() }
				: new IMigration[] { new M0437_AddPeopleCounts() });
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
			foreach (var table in new[] { "PeopleCountHours", "PeopleCountReadings", "PeopleCountAreas" })
				await database.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private async Task<PeopleCountArea> AreaAsync(string code, int? capacity, int warning = 80, int departmentId = DepartmentId) =>
			await Repository().InsertAsync(new PeopleCountArea
			{
				DepartmentId = departmentId, Name = code.ToUpperInvariant(), Code = code, Capacity = capacity, WarningPercent = warning, IsActive = true,
				CreatedOn = Base, UpdatedOn = Base
			}, CancellationToken.None);

		private static Task<bool> CountAsync(PeopleCountsRepository repository, int areaId, DateTime at, int occupancy) =>
			repository.UpsertReadingAsync(new PeopleCountReading
			{
				PeopleCountAreaId = areaId, DepartmentId = DepartmentId, ObservedOn = at, Occupancy = occupancy, Source = (int)PeopleCountSources.Api, ReceivedOn = at
			});

		private static Func<List<PeopleCountReading>, PeopleCountHour> Build(int areaId, DateTime hourStart) =>
			readings => PeopleCountMath.Hour(DepartmentId, areaId, hourStart, readings, hourStart.AddHours(1));

		[Test]
		public async Task A_settings_save_keeps_the_count_stored_meanwhile_and_levels_from_it()
		{
			var repository = Repository();
			var area = await AreaAsync("north", 1000);
			await repository.UpdateLatestAsync(area.PeopleCountAreaId, Base, 100);
			var form = await repository.GetAreaAsync(DepartmentId, area.PeopleCountAreaId);
			// A count is stored while the edit screen is open.
			await repository.UpdateLatestAsync(area.PeopleCountAreaId, Base.AddMinutes(1), 950);

			form.Name = "North (renamed)";
			form.Code = "north-1";
			form.DepartmentGroupId = 12;
			form.Capacity = 1200;
			form.WarningPercent = 75;
			form.SortOrder = 3;
			form.IsActive = false;
			form.UpdatedOn = Base.AddMinutes(2);
			form.UpdatedByUserId = "admin";
			(await repository.UpdateAreaSettingsAsync(form)).Should().Be((int)PeopleCountLevels.NearlyFull, "950 of 1200 is past 75 % (900)");

			var stored = await repository.GetAreaAsync(DepartmentId, area.PeopleCountAreaId);
			stored.LastOccupancy.Should().Be(950, "the settings save never writes the count the form loaded");
			stored.LastOccupancyOn.Should().Be(Base.AddMinutes(1));
			stored.LastOccupancyOn!.Value.Kind.Should().Be(DateTimeKind.Utc);
			stored.Name.Should().Be("North (renamed)");
			stored.Code.Should().Be("north-1");
			stored.DepartmentGroupId.Should().Be(12);
			stored.Capacity.Should().Be(1200);
			stored.WarningPercent.Should().Be(75);
			stored.SortOrder.Should().Be(3);
			stored.IsActive.Should().BeFalse();
			stored.UpdatedByUserId.Should().Be("admin");
			stored.AlertLevel.Should().Be((int)PeopleCountLevels.NearlyFull);

			form.Capacity = 950;
			(await repository.UpdateAreaSettingsAsync(form)).Should().Be((int)PeopleCountLevels.Full);
			form.Capacity = null;
			form.DepartmentGroupId = null;
			(await repository.UpdateAreaSettingsAsync(form)).Should().Be((int)PeopleCountLevels.Normal, "no capacity, no levels");
			(await repository.GetAreaAsync(DepartmentId, area.PeopleCountAreaId)).DepartmentGroupId.Should().BeNull();

			var counted = await AreaAsync("south", 10);
			counted.Capacity = 5;
			counted.UpdatedOn = Base;
			(await repository.UpdateAreaSettingsAsync(counted)).Should().Be((int)PeopleCountLevels.Normal, "an area with no count yet is normal");

			form.DepartmentId = 8;
			(await repository.UpdateAreaSettingsAsync(form)).Should().BeNull("another department's area is not written");
			form.DepartmentId = DepartmentId;
			form.PeopleCountAreaId = int.MaxValue;
			(await repository.UpdateAreaSettingsAsync(form)).Should().BeNull("an area that is gone");
			(await repository.GetAreaAsync(8, area.PeopleCountAreaId)).Should().BeNull();
		}

		[Test]
		public async Task An_hour_is_rebuilt_from_its_stored_readings_and_concurrent_recomputes_lose_none()
		{
			var repository = Repository();
			var area = await AreaAsync("north", null);
			await CountAsync(repository, area.PeopleCountAreaId, Base.AddMinutes(5), 10);
			await CountAsync(repository, area.PeopleCountAreaId, Base.AddMinutes(10), 20);
			await CountAsync(repository, area.PeopleCountAreaId, Base.AddHours(1), 999);

			await repository.RecomputeHourAsync(DepartmentId, area.PeopleCountAreaId, Base, Build(area.PeopleCountAreaId, Base));

			var hour = (await repository.GetHoursAsync(DepartmentId, Base, Base.AddHours(2))).Should().ContainSingle().Which;
			hour.HourStart.Should().Be(Base);
			hour.Samples.Should().Be(2);
			hour.OccupancyPeak.Should().Be(20);
			hour.OccupancyAverage.Should().Be(15m);

			// Eight requests each store a count of the hour and rebuild it at once.
			await Task.WhenAll(Enumerable.Range(20, 8).Select(minute => Task.Run(async () =>
			{
				var own = Repository();
				await CountAsync(own, area.PeopleCountAreaId, Base.AddMinutes(minute), minute);
				await own.RecomputeHourAsync(DepartmentId, area.PeopleCountAreaId, Base, Build(area.PeopleCountAreaId, Base));
			})));

			hour = (await Repository().GetHoursAsync(DepartmentId, Base, Base.AddHours(1))).Single();
			hour.Samples.Should().Be(10, "the row written last was built from every reading stored before it");
			hour.OccupancyPeak.Should().Be(27);

			await repository.RecomputeHourAsync(DepartmentId, int.MaxValue, Base, Build(int.MaxValue, Base));
			await repository.RecomputeHourAsync(8, area.PeopleCountAreaId, Base.AddHours(1), Build(area.PeopleCountAreaId, Base.AddHours(1)));
			(await repository.GetHoursAsync(DepartmentId, Base, Base.AddHours(2))).Should().ContainSingle("nothing is written for an area that is gone or not the department's");
		}

		[Test]
		public async Task A_level_moves_only_while_its_count_is_still_the_newest()
		{
			var repository = Repository();
			var area = await AreaAsync("north", 100);
			var id = area.PeopleCountAreaId;
			await repository.UpdateLatestAsync(id, Base, 100);

			(await repository.TrySetAlertLevelAsync(id, 0, 2, Base, Base, 99, 100, 80)).Should().BeFalse("not the stored count");
			(await repository.TrySetAlertLevelAsync(id, 0, 2, Base, Base.AddMinutes(-1), 100, 100, 80)).Should().BeFalse("not the stored count's time");
			(await repository.TrySetAlertLevelAsync(id, 1, 2, Base, Base, 100, 100, 80)).Should().BeFalse("not the stored level");
			(await repository.TrySetAlertLevelAsync(id, 0, 2, Base, Base, 100, 200, 80)).Should().BeFalse("judged against a capacity that is not the stored one");
			(await repository.TrySetAlertLevelAsync(id, 0, 2, Base, Base, 100, 100, 90)).Should().BeFalse("judged against a threshold that is not the stored one");

			var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Repository().TrySetAlertLevelAsync(id, 0, 2, Base, Base, 100, 100, 80))));
			outcomes.Count(won => won).Should().Be(1, "one change per crossing");

			await repository.UpdateLatestAsync(id, Base.AddMinutes(1), 10);
			(await repository.TrySetAlertLevelAsync(id, 2, 1, Base.AddMinutes(1), Base, 100, 100, 80)).Should().BeFalse("a newer count was stored");
			(await repository.TrySetAlertLevelAsync(id, 2, 0, Base.AddMinutes(1), Base.AddMinutes(1), 10, 100, 80)).Should().BeTrue();

			var stored = await repository.GetAreaAsync(DepartmentId, id);
			stored.AlertLevel.Should().Be(0);
			stored.AlertLevelChangedOn.Should().Be(Base.AddMinutes(1));
		}

		[Test]
		public async Task An_area_goes_with_its_readings_and_hours_and_only_once()
		{
			var repository = Repository();
			var north = await AreaAsync("north", null);
			var south = await AreaAsync("south", null);
			var east = await AreaAsync("east", null);
			foreach (var area in new[] { north, south, east })
			{
				await CountAsync(repository, area.PeopleCountAreaId, Base.AddMinutes(5), 10);
				await repository.RecomputeHourAsync(DepartmentId, area.PeopleCountAreaId, Base, Build(area.PeopleCountAreaId, Base));
			}

			(await repository.DeleteAreaAsync(8, north.PeopleCountAreaId)).Should().BeFalse("another department's area");
			(await repository.DeleteAreaAsync(DepartmentId, north.PeopleCountAreaId)).Should().BeTrue();
			(await repository.DeleteAreaAsync(DepartmentId, north.PeopleCountAreaId)).Should().BeFalse("already gone");

			(await repository.GetAreaAsync(DepartmentId, north.PeopleCountAreaId)).Should().BeNull();
			(await repository.GetReadingsAsync(north.PeopleCountAreaId, Base, Base.AddHours(1))).Should().BeEmpty();
			(await repository.GetReadingsAsync(south.PeopleCountAreaId, Base, Base.AddHours(1))).Should().ContainSingle();

			// A delete and a recompute of the same area at once: whichever runs second sees the other's result, so no hour is left behind.
			await Task.WhenAll(
				Task.Run(() => Repository().DeleteAreaAsync(DepartmentId, east.PeopleCountAreaId)),
				Task.Run(() => Repository().RecomputeHourAsync(DepartmentId, east.PeopleCountAreaId, Base, Build(east.PeopleCountAreaId, Base))));

			(await repository.GetHoursAsync(DepartmentId, Base, Base.AddHours(1))).Select(h => h.PeopleCountAreaId).Should().Equal(south.PeopleCountAreaId);
			(await repository.GetAreasForDepartmentAsync(DepartmentId)).Select(a => a.Code).Should().Equal("south");
		}

		[Test]
		public async Task A_reading_never_outlives_its_area()
		{
			var repository = Repository();
			var north = await AreaAsync("north", null);
			await repository.DeleteAreaAsync(DepartmentId, north.PeopleCountAreaId);

			// A request that validated the area before the delete writes its reading after it.
			(await CountAsync(repository, north.PeopleCountAreaId, Base.AddMinutes(5), 10)).Should().BeFalse("the caller is told nothing was stored");
			(await repository.GetReadingsAsync(north.PeopleCountAreaId, Base, Base.AddHours(1))).Should().BeEmpty("the area is gone, so the reading is not stored");

			var other = await AreaAsync("other", null, departmentId: 8);
			(await CountAsync(repository, other.PeopleCountAreaId, Base.AddMinutes(5), 10)).Should().BeFalse();
			(await repository.GetReadingsAsync(other.PeopleCountAreaId, Base, Base.AddHours(1))).Should().BeEmpty("the reading's department does not own the area");

			// Readings and a delete of the same area at once: each reading is either removed by the delete or refused after it.
			var south = await AreaAsync("south", null);
			await Task.WhenAll(Enumerable.Range(0, 8).Select(minute => Task.Run(() => CountAsync(Repository(), south.PeopleCountAreaId, Base.AddMinutes(minute), minute)))
				.Append(Task.Run(() => Repository().DeleteAreaAsync(DepartmentId, south.PeopleCountAreaId))));
			(await repository.GetReadingsAsync(south.PeopleCountAreaId, Base, Base.AddHours(1))).Should().BeEmpty();

			var east = await AreaAsync("east", null);
			(await CountAsync(repository, east.PeopleCountAreaId, Base.AddMinutes(5), 10)).Should().BeTrue();
			(await repository.GetReadingsAsync(east.PeopleCountAreaId, Base, Base.AddHours(1))).Should().ContainSingle("an area that is there takes its reading");
		}
	}
}
