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
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.WorkforcePay;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Services;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// PR #602 review fix (fork C1, CR012), real database on both engines: a <see cref="WorkforceRowRange"/> filter is applied in the query before
	/// the page (half-open, the end exclusive), so the timecard callback hours read the period's lines however many older lines the department
	/// has. Tables the migrations touch but do not own are stand-ins. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION
	/// (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class WorkforceRowRangePr602C1DatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "workforce_row_range_";
		private const int Dept = 7;

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Name(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private WorkforceRowRepository Rows()
		{
			var provider = new Mock<IConnectionProvider>();
			provider.Setup(p => p.Create()).Returns(() => Connect(_connection));
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			return new WorkforceRowRepository(provider.Object, configuration, Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
		}

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0443_AddWorkforcePayPg(), new M0458_AddWorkforcePayFactsPg() }
			: new IMigration[] { new M0443_AddWorkforcePay(), new M0458_AddWorkforcePayFacts() };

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

		private async Task AddLine(DbConnection database, string userId, DateTime workDate, decimal hours, TimeEntrySources source, DateTime createdOn,
			int departmentId = Dept, bool excluded = false) =>
			await database.ExecuteAsync(
				$"INSERT INTO {Name("WorkforceTimeEntries")} ({Name("Id")}, {Name("DepartmentId")}, {Name("CreatedOn")}, {Name("TimecardId")}, {Name("UserId")}, " +
				$"{Name("WorkDate")}, {Name("Hours")}, {Name("Source")}, {Name("IsExcluded")}, {Name("UpdatedOn")}) " +
				"VALUES (@Id, @DepartmentId, @CreatedOn, @TimecardId, @UserId, @WorkDate, @Hours, @Source, @IsExcluded, @CreatedOn)",
				new
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = departmentId, CreatedOn = createdOn, TimecardId = Guid.NewGuid().ToString("D"), UserId = userId,
					WorkDate = workDate, Hours = hours, Source = (int)source, IsExcluded = excluded
				});

		[Test]
		public async Task A_date_range_is_applied_before_the_page_and_its_end_is_exclusive()
		{
			var march = new DateTime(2030, 3, 1);
			var april = new DateTime(2030, 4, 1);
			await using (var database = Connect(_connection))
			{
				await database.OpenAsync();
				// Older history written first: a page read without the range would be filled by it.
				for (var i = 0; i < 30; i++)
					await AddLine(database, "member-a", march.AddDays(-40 + i), 1m, TimeEntrySources.Callback, march.AddDays(-40 + i));
				await AddLine(database, "member-a", march, 2m, TimeEntrySources.Callback, march.AddDays(1));
				await AddLine(database, "Member-B", march.AddDays(30), 3.25m, TimeEntrySources.Holdover, march.AddDays(31));
				await AddLine(database, "member-a", april, 50m, TimeEntrySources.Callback, april);
				await AddLine(database, "member-a", march.AddDays(3), 70m, TimeEntrySources.Manual, march.AddDays(4));
				await AddLine(database, "member-a", march.AddDays(4), 80m, TimeEntrySources.Callback, march.AddDays(5), excluded: true);
				await AddLine(database, "member-a", march.AddDays(5), 90m, TimeEntrySources.Callback, march.AddDays(6), departmentId: 8);
			}

			var lines = await Rows().ListAsync<WorkforceTimeEntry>(Dept, new { WorkDate = new WorkforceRowRange(march, april) }, 0, 10);
			lines.Select(l => l.WorkDate).Should().OnlyContain(d => d >= march && d < april);
			lines.Should().HaveCount(4, "the period's lines of every source, none from before or from the range's end");
			(await Rows().ListAsync<WorkforceTimeEntry>(Dept, new { WorkDate = new WorkforceRowRange(null, march) }, 0, 100)).Should().HaveCount(30);
			(await Rows().ListAsync<WorkforceTimeEntry>(Dept, new { WorkDate = new WorkforceRowRange(april, null) }, 0, 100)).Should().ContainSingle();
			await FluentActions.Awaiting(() => Rows().ListAsync<WorkforceTimeEntry>(Dept, new { UserId = new WorkforceRowRange(march, april) }))
				.Should().ThrowAsync<ArgumentException>("a range filters a date column only");

			var hours = await new TimecardCallbackHoursSource(Rows()).GetWorkedHoursAsync(Dept, march, april);

			hours.Should().HaveCount(2);
			hours["member-a"].Should().Be(2m);
			hours["member-b"].Should().Be(3.25m);
		}
	}
}
