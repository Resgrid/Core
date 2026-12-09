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
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.ShiftPacks;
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
	/// PR #602 review fixes (fork D3), real-database proof on both engines: a deployment rotation alert claim records its handoff (M0461's
	/// DeliveredOn and Revision; the row is no longer append-only) with a conditional update, and the duplicate claim the unique index refuses is
	/// told apart from other store errors by <see cref="ShiftPackStoreErrors.IsUniqueViolation"/> (the provider's own exception). Set
	/// RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftPacksPr602D3DatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "shift_packs_d3_";
		private const int Dept = 92;
		private static readonly DateTime On = new DateTime(2026, 12, 8, 12, 0, 0);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Name(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private WorkforceRowRepository Repository()
		{
			var provider = new Mock<IConnectionProvider>();
			provider.Setup(p => p.Create()).Returns(() => Connect(_connection));
			return new WorkforceRowRepository(provider.Object, IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(), Mock.Of<IUnitOfWork>(),
				Mock.Of<IQueryFactory>());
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

			await using (var setup = Connect(_connection))
			{
				await setup.OpenAsync();
				if (IsPostgres)
				{
					await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)setup).ReloadTypesAsync();
				}

				// Stand-ins for the flag tables M0461 seeds (only the columns it uses).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlags")} ({Name("FeatureFlagId")} {identity}, {Name("FlagKey")} {text} NOT NULL, {Name("Name")} {text} NOT NULL, " +
					$"{Name("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Name("Category")} {text} NULL, {Name("IsEnabledGlobally")} {flag} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlagPrerequisites")} ({Name("Id")} {identity}, {Name("FeatureFlagId")} int NOT NULL, {Name("RequiredFeatureFlagId")} int NOT NULL, " +
					$"{Name("RequiredValue")} {text} NULL)");
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(() => IsPostgres ? new IMigration[] { new M0461_AddShiftSegmentPacksPg() } : new IMigration[] { new M0461_AddShiftSegmentPacks() });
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

		[Test]
		public async Task An_alert_claim_records_its_handoff_with_a_conditional_update()
		{
			var repository = Repository();
			var claim = new DeploymentRotationAlert
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, DeploymentId = "dep-d3", UserId = "UserD", Day = 21, AlertedOn = On
			};
			await repository.InsertAsync(claim);

			var read = (await repository.ListAsync<DeploymentRotationAlert>(Dept, new { DeploymentId = "dep-d3" })).Single();
			read.DeliveredOn.Should().BeNull("a fresh claim is pending");
			read.Revision.Should().Be(1);

			read.DeliveredOn = On.AddMinutes(1);
			read.Revision = 2;
			(await repository.UpdateAsync(read, 1)).Should().BeTrue();
			(await repository.UpdateAsync(read, 1)).Should().BeFalse("another pass already moved the claim on");
			var delivered = await repository.GetAsync<DeploymentRotationAlert>(Dept, claim.Id);
			delivered.DeliveredOn.Should().Be(On.AddMinutes(1));
			delivered.Revision.Should().Be(2);
		}

		[Test]
		public async Task A_duplicate_claim_is_a_unique_violation_and_nothing_else_is()
		{
			var repository = Repository();
			DeploymentRotationAlert Alert() => new DeploymentRotationAlert
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = On, DeploymentId = "dep-dup", UserId = "UserE", Day = 14, AlertedOn = On
			};
			await repository.InsertAsync(Alert());

			Exception duplicate = null;
			try { await repository.InsertAsync(Alert()); }
			catch (Exception ex) { duplicate = ex; }

			duplicate.Should().NotBeNull();
			ShiftPackStoreErrors.IsUniqueViolation(duplicate).Should().BeTrue(duplicate?.GetType().FullName + ": " + duplicate?.Message);

			Exception other = null;
			await using (var database = Connect(_connection))
			{
				try { await database.ExecuteAsync($"SELECT * FROM {Name("NoSuchTable")}"); }
				catch (Exception ex) { other = ex; }
			}
			other.Should().NotBeNull();
			ShiftPackStoreErrors.IsUniqueViolation(other).Should().BeFalse();
		}
	}
}
