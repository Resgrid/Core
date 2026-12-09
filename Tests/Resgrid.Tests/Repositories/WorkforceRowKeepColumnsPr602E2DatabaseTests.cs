using System;
using System.Data.Common;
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
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// PR #602 (fork E2, CR058) real-database proof of the Workforce store's keep-columns update on both engines: a labor budget edit that
	/// carries no new figures writes every column but Content and IsProtected, so an ADP sweep that sealed the row after the edit read it (the
	/// sweep takes no department lock and leaves Revision alone) keeps its envelope; the revision check still holds and Revision cannot be
	/// kept. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class WorkforceRowKeepColumnsPr602E2DatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "wf_keep_columns_";
		private const int Dept = 92;
		private static readonly DateTime On = new DateTime(2026, 12, 8, 12, 0, 0);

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

		private static readonly string[] Sealed = { nameof(WorkforceLaborBudget.Content), nameof(WorkforceLaborBudget.IsProtected) };

		private async Task<WorkforceLaborBudget> BudgetAsync(WorkforceRowRepository repository)
		{
			var budget = new WorkforceLaborBudget
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, CreatedBy = "admin", Name = "FY2027 overtime", StartDate = new DateTime(2026, 7, 1),
				EndDate = new DateTime(2027, 6, 30), Content = "{\"OvertimeAmount\":5000}", IsProtected = false, Revision = 1, UpdatedOn = On, UpdatedBy = "admin"
			};
			await repository.InsertAsync(budget);
			return await repository.GetAsync<WorkforceLaborBudget>(Dept, budget.Id);
		}

		/// <summary>What the ADP sweep does to a row: Content and IsProtected on its own connection, no lock, no Revision bump.</summary>
		private async Task SweepAsync(string id, string envelope)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync($"UPDATE {Name("WorkforceLaborBudgets")} SET {Name("Content")} = @Envelope, {Name("IsProtected")} = @On WHERE {Name("Id")} = @Id",
				new { Envelope = envelope, On = true, Id = id });
		}

		[Test]
		public async Task A_metadata_edit_keeps_the_envelope_a_sweep_wrote_after_the_read()
		{
			var repository = Repository();
			var read = await BudgetAsync(repository);
			await SweepAsync(read.Id, "rgdp:sealed-by-sweep");

			read.Name = "FY2027 overtime (revised)";
			read.IsArchived = true;
			read.Revision = 2;
			read.UpdatedOn = On.AddHours(1);
			(await repository.UpdateKeepingColumnsAsync(read, 1, Sealed)).Should().BeTrue();

			var stored = await repository.GetAsync<WorkforceLaborBudget>(Dept, read.Id);
			stored.Name.Should().Be("FY2027 overtime (revised)");
			stored.IsArchived.Should().BeTrue();
			stored.Revision.Should().Be(2);
			stored.Content.Should().Be("rgdp:sealed-by-sweep", "the edit read the plain figures but never writes them back");
			stored.IsProtected.Should().BeTrue();
			stored.CreatedBy.Should().Be("admin");
		}

		[Test]
		public async Task The_keep_columns_update_still_checks_the_revision_and_never_keeps_Revision()
		{
			var repository = Repository();
			var read = await BudgetAsync(repository);
			read.Name = "stale";
			read.Revision = 2;
			(await repository.UpdateKeepingColumnsAsync(read, 7, Sealed)).Should().BeFalse("optimistic revision");
			(await repository.GetAsync<WorkforceLaborBudget>(Dept, read.Id)).Name.Should().Be("FY2027 overtime");

			Func<Task> revision = () => repository.UpdateKeepingColumnsAsync(read, 1, new[] { "Revision" });
			await revision.Should().ThrowAsync<ArgumentException>();
			Func<Task> unknown = () => repository.UpdateKeepingColumnsAsync(read, 1, new[] { "NoSuchColumn" });
			await unknown.Should().ThrowAsync<ArgumentException>();
		}

		[Test]
		public async Task A_plain_update_still_writes_every_column()
		{
			var repository = Repository();
			var read = await BudgetAsync(repository);
			read.Content = "rgdp:new-figures";
			read.IsProtected = true;
			read.Revision = 2;
			(await repository.UpdateAsync(read, 1)).Should().BeTrue();

			var stored = await repository.GetAsync<WorkforceLaborBudget>(Dept, read.Id);
			stored.Content.Should().Be("rgdp:new-figures");
			stored.IsProtected.Should().BeTrue();
		}
	}
}
