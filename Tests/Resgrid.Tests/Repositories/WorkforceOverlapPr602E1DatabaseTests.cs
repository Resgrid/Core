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
using Resgrid.Model.WorkforcePay;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// PR #602 review fix CR063 (fork E1), on a real database: the generic Workforce Pro store's date-overlap read (the labor analytics facts feed's
	/// card read) keeps the rows whose [start, end] touches [from, until), in the department only, paged, and refuses an unknown or non-date
	/// column. Disposable databases over M0443 + M0458 (SQL Server and PostgreSQL); skipped unless RESGRID_CHECKLIST_SQLSERVER/POSTGRES_TEST_CONNECTION
	/// or RESGRID_ADP_SQLSERVER/POSTGRES_TEST_CONNECTION is set to a server-level connection.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class WorkforceOverlapPr602E1DatabaseTests
	{
		private const string DatabasePrefix = "wf_overlap_";
		private const int Dept = 77;
		private static readonly DateTime Mon = new DateTime(2026, 11, 2);
		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;
		private ServiceProvider _runner;

		public WorkforceOverlapPr602E1DatabaseTests(DatabaseTypes type) { _type = type; }
		private bool IsPostgres => _type == DatabaseTypes.Postgres;
		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";
		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private SqlConfiguration Configuration() => IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured))
				configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist or ADP test connection for " + _type + " to enable disposable workforce overlap database tests.");
			if (IsPostgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("Workforce overlap tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Workforce overlap tests require a SQL Server master connection.");
				builder.InitialCatalog = "master"; _master = builder.ConnectionString;
			}
			_previous = DataConfig.DatabaseType; _configured = true; DataConfig.DatabaseType = _type;
			_database = DatabasePrefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master)) { await master.ExecuteAsync("CREATE DATABASE " + _database); _created = true; }
			_connection = IsPostgres ? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;
			await using (var db = Connect(_connection))
			{
				var text = IsPostgres ? "varchar" : "nvarchar";
				var boolean = IsPostgres ? "boolean" : "bit";
				if (IsPostgres)
				{
					await db.OpenAsync(); await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)db).ReloadTypesAsync();
				}
				// The department lock reads Departments and M0443 seeds feature flags: minimal stand-ins so the migrations apply on their own.
				await db.ExecuteAsync($@"CREATE TABLE {Q("Departments")} ({Q("DepartmentId")} int PRIMARY KEY);
INSERT INTO {Q("Departments")} VALUES({Dept}),(88);
CREATE TABLE {Q("FeatureFlags")} ({Q("FeatureFlagId")} int {(IsPostgres ? "GENERATED BY DEFAULT AS IDENTITY" : "IDENTITY(1,1)")} PRIMARY KEY, {Q("FlagKey")} {text}(256) NOT NULL, {Q("Name")} {text}(256), {Q("Description")} {text}(1000), {Q("Category")} {text}(128), {Q("IsEnabledGlobally")} {boolean} NOT NULL);");
			}
			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(new IMigration[]
			{
				IsPostgres ? new M0443_AddWorkforcePayPg() : new M0443_AddWorkforcePay(),
				IsPostgres ? new M0458_AddWorkforcePayFactsPg() : new M0458_AddWorkforcePayFacts()
			});
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer(); r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			_runner?.Dispose(); if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected workforce overlap fixture database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private static WorkforceTimecard Card(int department, string calendar, DateTime start, int days, int second) => new WorkforceTimecard
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = new DateTime(2026, 11, 1, 0, 0, second, DateTimeKind.Utc), CreatedBy = "admin-user",
			UserId = "crew-1", PayCalendarId = calendar, PeriodStart = start, PeriodEnd = start.AddDays(days), RuleSetId = "rs", RuleSetVersion = 1, Revision = 1
		};

		[Test]
		public async Task E1_TheOverlapRead_KeepsTheCardsTouchingTheRange_InTheDepartment_Paged()
		{
			var before = Card(Dept, "before", Mon.AddDays(-14), 6, 1);          // ends before the range
			var endsOnFrom = Card(Dept, "ends-on-from", Mon.AddDays(-6), 6, 2);  // ends on its first day
			var inside = Card(Dept, "inside", Mon.AddDays(1), 2, 3);
			var spans = Card(Dept, "spans", Mon.AddDays(-30), 60, 4);
			var startsLastDay = Card(Dept, "starts-last-day", Mon.AddDays(6), 6, 5);
			var startsAtUntil = Card(Dept, "starts-at-until", Mon.AddDays(7), 6, 6); // [from, until) leaves it out
			var otherDepartment = Card(88, "other", Mon, 6, 7);
			using (var uow = new UnitOfWork(Connections()))
			{
				var writer = new WorkforceRowRepository(Connections(), Configuration(), uow, Mock.Of<IQueryFactory>());
				await uow.CreateOrGetConnectionAsync(); await writer.LockDepartmentAsync(Dept);
				foreach (var card in new[] { before, endsOnFrom, inside, spans, startsLastDay, startsAtUntil, otherDepartment }) await writer.InsertAsync(card);
				uow.CommitChanges();
			}
			var reader = new WorkforceRowRepository(Connections(), Configuration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());

			var found = await reader.ListOverlappingAsync<WorkforceTimecard>(Dept, nameof(WorkforceTimecard.PeriodStart), nameof(WorkforceTimecard.PeriodEnd), Mon, Mon.AddDays(7));

			found.Select(c => c.PayCalendarId).Should().Equal("ends-on-from", "inside", "spans", "starts-last-day");
			(await reader.ListOverlappingAsync<WorkforceTimecard>(Dept, nameof(WorkforceTimecard.PeriodStart), nameof(WorkforceTimecard.PeriodEnd), Mon, Mon.AddDays(7), 1, 2, newestFirst: true))
				.Select(c => c.PayCalendarId).Should().Equal("spans", "inside");
			await FluentActions.Awaiting(() => reader.ListOverlappingAsync<WorkforceTimecard>(Dept, nameof(WorkforceTimecard.UserId), nameof(WorkforceTimecard.PeriodEnd), Mon, Mon))
				.Should().ThrowAsync<ArgumentException>("only a date column is a range bound");
			await FluentActions.Awaiting(() => reader.ListOverlappingAsync<WorkforceTimecard>(Dept, "PeriodStart; DROP TABLE x", nameof(WorkforceTimecard.PeriodEnd), Mon, Mon))
				.Should().ThrowAsync<ArgumentException>();
		}
	}
}
