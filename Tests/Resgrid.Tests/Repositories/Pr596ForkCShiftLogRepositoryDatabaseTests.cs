using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Moq;
using Npgsql;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.WorkOrders;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// PR #596 review round 2 (fork C, R2-1/R2-2): ShiftLogRepository.ClosedWorkOrdersAsync on SQL Server and PostgreSQL (disposable databases;
	/// skipped unless RESGRID_CHECKLIST_SQLSERVER/POSTGRES_TEST_CONNECTION, or RESGRID_ADP_SQLSERVER/POSTGRES_TEST_CONNECTION, is set to a
	/// server-level connection): one statement reads one row past the page, so a page of exactly the cap is complete and one more is truncated;
	/// live closed orders of the group or its units in [from, until) only, earliest closed first; the caller's token reaches the read.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class Pr596ForkCShiftLogRepositoryDatabaseTests
	{
		private const string DatabasePrefix = "shift_log_orders_";
		private const int Dept = 77;
		private const int GroupId = 4;
		private static readonly DateTime From = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
		private static readonly DateTime Until = From.AddHours(24);

		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;

		public Pr596ForkCShiftLogRepositoryDatabaseTests(DatabaseTypes type) { _type = type; }
		private bool IsPostgres => _type == DatabaseTypes.Postgres;
		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";
		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private object Ts(DateTime value) => IsPostgres ? DateTime.SpecifyKind(value, DateTimeKind.Unspecified) : value;

		private ShiftLogRepository Repository()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection));
			return new ShiftLogRepository(provider.Object, IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
		}

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured))
				configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist or ADP test connection for " + _type + " to enable disposable shift log repository tests.");
			if (IsPostgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("These tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("These tests require a SQL Server master connection.");
				builder.InitialCatalog = "master"; _master = builder.ConnectionString;
			}
			_previous = DataConfig.DatabaseType; _configured = true; DataConfig.DatabaseType = _type;
			_database = DatabasePrefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master)) { await master.ExecuteAsync("CREATE DATABASE " + _database); _created = true; }
			_connection = IsPostgres ? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;
			// The columns the closed-in-window read touches, typed as the WorkOrders migration types them.
			await using var db = Connect(_connection);
			var text = IsPostgres ? "varchar" : "nvarchar";
			await db.ExecuteAsync($@"CREATE TABLE {Q("WorkOrders")} ({Q("Id")} {text}(36) PRIMARY KEY, {Q("DepartmentId")} int NOT NULL, {Q("IsDeleted")} {(IsPostgres ? "boolean" : "bit")} NOT NULL,
{Q("Status")} int NOT NULL, {Q("ClosedOn")} {(IsPostgres ? "timestamp" : "datetime2")} NULL, {Q("TargetGroupId")} int NULL, {Q("TargetUnitId")} int NULL)");
		}

		[SetUp]
		public async Task ClearRows()
		{
			if (_connection == null) return;
			await using var db = Connect(_connection);
			await db.ExecuteAsync("DELETE FROM " + Q("WorkOrders"));
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected fixture database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private async Task InsertAsync(string id, DateTime? closedOn, int status = (int)WorkOrderStatus.Closed, int? group = GroupId, int? unit = null, bool deleted = false, int department = Dept)
		{
			await using var db = Connect(_connection);
			await db.ExecuteAsync($"INSERT INTO {Q("WorkOrders")} ({Q("Id")}, {Q("DepartmentId")}, {Q("IsDeleted")}, {Q("Status")}, {Q("ClosedOn")}, {Q("TargetGroupId")}, {Q("TargetUnitId")}) " +
				"VALUES (@Id, @Department, @Deleted, @Status, @ClosedOn, @Group, @Unit)",
				new { Id = id, Department = department, Deleted = deleted, Status = status, ClosedOn = closedOn.HasValue ? Ts(closedOn.Value) : null, Group = group, Unit = unit });
		}

		[Test]
		public async Task A_page_of_exactly_the_cap_is_complete_and_one_more_matching_order_truncates_it()
		{
			await InsertAsync("a1", From.AddHours(3));
			await InsertAsync("a2", From.AddHours(1), group: null, unit: 12);
			await InsertAsync("a3", From.AddHours(2));
			// Not matched: another group, before the window, at its end, deleted, still open, another department.
			await InsertAsync("x1", From.AddHours(1), group: 9);
			await InsertAsync("x2", From.AddMinutes(-1));
			await InsertAsync("x3", Until);
			await InsertAsync("x4", From.AddHours(1), deleted: true);
			await InsertAsync("x5", From.AddHours(1), status: (int)WorkOrderStatus.InProgress);
			await InsertAsync("x6", From.AddHours(1), department: 88);
			var repository = Repository();

			var (all, more) = await repository.ClosedWorkOrdersAsync(Dept, GroupId, new[] { 12 }, From, Until, 3);
			all.Select(o => o.Id).Should().Equal("a2", "a3", "a1");
			more.Should().BeFalse("exactly the cap's orders match");

			var (page, truncated) = await repository.ClosedWorkOrdersAsync(Dept, GroupId, new[] { 12 }, From, Until, 2);
			page.Select(o => o.Id).Should().Equal("a2", "a3");
			truncated.Should().BeTrue("a third order matches beyond the page");

			(await repository.ClosedWorkOrdersAsync(Dept, GroupId, Array.Empty<int>(), From, Until, 5)).Items.Select(o => o.Id).Should().Equal("a3", "a1");
			(await repository.ClosedWorkOrdersAsync(Dept, GroupId, new[] { 12 }, Until, From, 5)).Items.Should().BeEmpty();
		}

		[Test]
		public async Task A_cancelled_read_never_runs()
		{
			await InsertAsync("a1", From.AddHours(3));
			using var cancellation = new CancellationTokenSource();
			cancellation.Cancel();
			await FluentActions.Awaiting(() => Repository().ClosedWorkOrdersAsync(Dept, GroupId, new[] { 12 }, From, Until, 3, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
		}
	}
}
