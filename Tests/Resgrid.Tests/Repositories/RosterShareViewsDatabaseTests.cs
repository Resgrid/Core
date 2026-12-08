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
	/// Real-database proof for the roster share view counts (M0455 RosterShareViews; shifts plan §12.3, a count per day and never viewer data)
	/// and the Department Link roster share columns (M0456) on both engines: the first view of a day creates the row at 1, later views add one,
	/// many views at the same moment lose none and never create a second row (MERGE WITH (HOLDLOCK) / INSERT … ON CONFLICT on the unique
	/// (token, day) index), the day is a date, reads stay in the department, and M0456 adds both roster flags off by default and its Down
	/// removes exactly them. FeatureFlags, ShiftPersons and DepartmentLinks are stand-ins with only the columns the migrations touch. Set
	/// RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class RosterShareViewsDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "roster_share_views_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Day = new DateTime(2026, 12, 7);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private RosterShareViewsRepository Views()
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
			return new RosterShareViewsRepository(connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0455_AddShiftWorkspacePg(), new M0456_AddDepartmentLinkRosterSharePg() }
			: new IMigration[] { new M0455_AddShiftWorkspace(), new M0456_AddDepartmentLinkRosterShare() };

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

				// Stand-ins for the tables M0455 and M0456 touch (only the columns they use).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(512)" : "nvarchar(512)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Q("FeatureFlagId")} {identity}, {Q("FlagKey")} {text} NOT NULL, {Q("Name")} {text} NULL, " +
					$"{Q("Description")} {text} NULL, {Q("Category")} {text} NULL, {Q("IsEnabledGlobally")} {flag} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftPersons")} ({Q("ShiftPersonId")} {identity}, {Q("ShiftId")} int NOT NULL, {Q("UserId")} {text} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("DepartmentLinks")} ({Q("DepartmentLinkId")} {identity}, {Q("DepartmentId")} int NOT NULL, " +
					$"{Q("LinkedDepartmentId")} int NOT NULL, {Q("DepartmentShareTraining")} {flag} NOT NULL DEFAULT {(IsPostgres ? "false" : "0")})");
			}

			_runner = BuildRunner();
			_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		private ServiceProvider BuildRunner()
		{
			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(Migrations);
			return new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer();
				r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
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
			await using var db = Connect(_connection);
			await db.ExecuteAsync("DELETE FROM " + Table("RosterShareViews"));
			await db.ExecuteAsync("DELETE FROM " + Table("DepartmentLinks"));
		}

		[Test]
		public async Task The_first_view_of_a_day_creates_the_row_and_later_views_add_one()
		{
			var views = Views();

			(await views.IncrementAsync(1, DepartmentId, Day)).Should().Be(1);
			(await views.IncrementAsync(1, DepartmentId, Day.AddHours(23).AddMinutes(30))).Should().Be(2, "the day is a date: a late view is the same day");
			(await views.IncrementAsync(1, DepartmentId, Day.AddDays(1))).Should().Be(1);
			(await views.IncrementAsync(2, DepartmentId, Day)).Should().Be(1);

			var rows = await views.GetForDepartmentAsync(DepartmentId, Day);
			rows.Select(r => (r.RosterShareTokenId, r.Day, r.Views)).Should().Equal((1, Day, 2), (2, Day, 1), (1, Day.AddDays(1), 1));
			(await views.GetForDepartmentAsync(DepartmentId, Day.AddDays(1))).Should().ContainSingle();
			(await views.GetForTokenAsync(DepartmentId, 1, Day)).Select(r => r.Views).Should().Equal(2, 1);
		}

		[Test]
		public async Task Reads_stay_in_the_department()
		{
			var views = Views();
			await views.IncrementAsync(5, OtherDepartmentId, Day);
			await views.IncrementAsync(6, DepartmentId, Day);

			(await views.GetForDepartmentAsync(DepartmentId, Day)).Select(r => r.RosterShareTokenId).Should().Equal(6);
			(await views.GetForTokenAsync(DepartmentId, 5, Day)).Should().BeEmpty("token 5 is another department's");
			(await views.GetForTokenAsync(OtherDepartmentId, 5, Day)).Should().ContainSingle();
		}

		[Test]
		public async Task Views_at_the_same_moment_lose_none_and_never_make_a_second_row()
		{
			const int count = 40;
			await Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(() => Views().IncrementAsync(9, DepartmentId, Day))));

			var rows = await Views().GetForTokenAsync(DepartmentId, 9, Day);
			rows.Should().ContainSingle().Which.Views.Should().Be(count);
		}

		[Test]
		public async Task M0456_adds_both_roster_flags_off_by_default_and_its_rollback_removes_exactly_them()
		{
			await using (var db = Connect(_connection))
			{
				await db.ExecuteAsync($"INSERT INTO {Table("DepartmentLinks")} ({Q("DepartmentId")}, {Q("LinkedDepartmentId")}) VALUES (7, 8)");
				var flags = (await db.QueryAsync($"SELECT {Q("DepartmentShareRoster")} AS a, {Q("LinkedDepartmentShareRoster")} AS b FROM {Table("DepartmentLinks")}")).Single();
				((bool)flags.a).Should().BeFalse();
				((bool)flags.b).Should().BeFalse();
			}

			_runner.GetRequiredService<IMigrationRunner>().Rollback(1);
			try
			{
				await using var db = Connect(_connection);
				var columns = (await db.QueryAsync<string>(IsPostgres
					? "SELECT column_name FROM information_schema.columns WHERE table_name = 'departmentlinks'"
					: "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID('dbo.DepartmentLinks')")).Select(c => c.ToLowerInvariant()).ToList();
				columns.Should().NotContain("departmentshareroster").And.NotContain("linkeddepartmentshareroster");
				columns.Should().Contain("departmentsharetraining", "only the roster columns go");
				(await db.ExecuteScalarAsync<int>("SELECT COUNT(1) FROM " + Table("DepartmentLinks"))).Should().Be(1, "the rows stay");
			}
			finally
			{
				_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
			}
		}
	}
}
