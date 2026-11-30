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
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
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
	/// PR #596 fork A: real-database checks of M0433 (DepartmentTasks.RequestId) and M0434 (RequestSourceRef, RequestId's binary collation) on
	/// SQL Server and PostgreSQL (disposable databases; skipped unless RESGRID_CHECKLIST_SQLSERVER/POSTGRES_TEST_CONNECTION, or
	/// RESGRID_ADP_SQLSERVER/POSTGRES_TEST_CONNECTION, is set to a server-level connection): one request id per creator in a department, compared
	/// case-sensitively, the manual tasks' "req:{id}" SourceRef moved into the column and back, a database at M0433 upgraded by M0434, and the
	/// rollbacks that would lose data refused.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class Pr596ForkADepartmentTaskRequestIdsDatabaseTests
	{
		private const string DatabasePrefix = "task_request_ids_";
		private const string UserA = "7a1c8b52-6f3e-4d5b-9c1a-1b2c3d4e5f60";
		private const string UserB = "8b2d9c63-7e4f-4e6c-8d2b-2c3d4e5f6a71";
		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;
		private ServiceProvider _runner;
		private int _sequence;

		public Pr596ForkADepartmentTaskRequestIdsDatabaseTests(DatabaseTypes type) { _type = type; }
		private bool IsPostgres => _type == DatabaseTypes.Postgres;
		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";
		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private SqlConfiguration Configuration() => IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}
		private WorkforceRowRepository Repository(IUnitOfWork uow) => new(Connections(), Configuration(), uow, Mock.Of<IQueryFactory>());
		private IMigration Tasks() => IsPostgres ? new M0428_AddDepartmentTasksPg() : new M0428_AddDepartmentTasks();
		private IMigration RequestIds() => IsPostgres ? new M0433_AddDepartmentTaskRequestIdsPg() : new M0433_AddDepartmentTaskRequestIds();
		private IMigration RequestSourceRefs() => IsPostgres ? new M0434_AddDepartmentTaskRequestSourceRefsPg() : new M0434_AddDepartmentTaskRequestSourceRefs();

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured))
				configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist or ADP test connection for " + _type + " to enable disposable task request id database tests.");
			if (IsPostgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("Task request id tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Task request id tests require a SQL Server master connection.");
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
				// The department lock reads Departments and M0428 seeds a feature flag: minimal stand-ins so the pair applies on its own.
				await db.ExecuteAsync($@"CREATE TABLE {Q("Departments")} ({Q("DepartmentId")} int PRIMARY KEY);
INSERT INTO {Q("Departments")} VALUES(77),(88);
CREATE TABLE {Q("FeatureFlags")} ({Q("FeatureFlagId")} int {(IsPostgres ? "GENERATED BY DEFAULT AS IDENTITY" : "IDENTITY(1,1)")} PRIMARY KEY, {Q("FlagKey")} {text}(256) NOT NULL, {Q("Name")} {text}(256), {Q("Description")} {text}(1000), {Q("Category")} {text}(128), {Q("IsEnabledGlobally")} {boolean} NOT NULL);");
			}
			var source = new Mock<IMigrationSource>(); source.Setup(s => s.GetMigrations()).Returns(new IMigration[] { Tasks(), RequestIds(), RequestSourceRefs() });
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer(); r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		[SetUp]
		public async Task ClearRows()
		{
			if (_connection == null) return;
			await using var db = Connect(_connection);
			await db.ExecuteAsync("DELETE FROM " + Q("DepartmentTasks"));
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			_runner?.Dispose(); if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected task request id fixture database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private async Task WriteAsync(Func<WorkforceRowRepository, Task> work, int department = 77)
		{
			using var uow = new UnitOfWork(Connections()); var repository = Repository(uow);
			await uow.CreateOrGetConnectionAsync(); await repository.LockDepartmentAsync(department);
			try { await work(repository); uow.CommitChanges(); } catch { uow.DiscardChanges(); throw; }
		}

		private DepartmentTask NewTask(int department, string createdBy, string requestId, DepartmentTaskSourceKinds source = DepartmentTaskSourceKinds.Manual, string sourceRef = null)
		{
			var number = ++_sequence;
			var at = new DateTime(2026, 11, 28, 8, 0, 0, DateTimeKind.Utc).AddMinutes(number);
			return new DepartmentTask
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = at, CreatedBy = createdBy, NumberYear = 2026, NumberSequence = number,
				DisplayNumber = "TSK-2026-" + number.ToString("000000"), Title = "Task " + number, State = (int)DepartmentTaskStates.Open, AudienceKind = (int)DepartmentTaskAudienceKinds.Person,
				AudienceId = createdBy, SourceKind = (int)source, SourceRef = sourceRef, RequestId = requestId, UpdatedOn = at
			};
		}

		[Test]
		public async Task A_request_id_is_unique_per_creator_in_a_department_and_found_by_its_creator()
		{
			var first = NewTask(77, UserA, "omni-1");
			await WriteAsync(r => r.InsertAsync(first));

			Func<Task> duplicate = () => WriteAsync(r => r.InsertAsync(NewTask(77, UserA, "omni-1", DepartmentTaskSourceKinds.Call, "12")));
			await duplicate.Should().ThrowAsync<DbException>("one request id names one create, whatever its source");

			await WriteAsync(r => r.InsertAsync(NewTask(77, UserB, "omni-1")));
			await WriteAsync(r => r.InsertAsync(NewTask(88, UserA, "omni-1")), 88);
			await WriteAsync(async r => { await r.InsertAsync(NewTask(77, UserA, null)); await r.InsertAsync(NewTask(77, UserA, null)); });

			await WriteAsync(async r =>
			{
				var found = await r.ListAsync<DepartmentTask>(77, new { CreatedBy = UserA.ToUpperInvariant(), RequestId = "omni-1" }, 0, 1);
				found.Should().ContainSingle().Which.Id.Should().Be(first.Id, "the creator matches case-insensitively, as everywhere on these tables");
			});
		}

		[Test]
		public async Task Manual_request_refs_move_into_the_column_and_back()
		{
			var legacy = NewTask(77, UserA, null, DepartmentTaskSourceKinds.Manual, "req:legacy-1");
			var call = NewTask(77, UserA, null, DepartmentTaskSourceKinds.Call, "req:not-a-request");
			await WriteAsync(async r => { await r.InsertAsync(legacy); await r.InsertAsync(call); });

			var runner = _runner.GetRequiredService<IMigrationRunner>();
			runner.Up(RequestIds()); // re-run: the backfill moves what the code before M0433 wrote
			await using (var db = Connect(_connection))
			{
				var moved = await db.QuerySingleAsync<(string SourceRef, string RequestId)>(
					$"SELECT {Q("SourceRef")}, {Q("RequestId")} FROM {Q("DepartmentTasks")} WHERE {Q("Id")} = @Id", new { legacy.Id });
				moved.SourceRef.Should().BeNull(); moved.RequestId.Should().Be("legacy-1");
				var untouched = await db.QuerySingleAsync<(string SourceRef, string RequestId)>(
					$"SELECT {Q("SourceRef")}, {Q("RequestId")} FROM {Q("DepartmentTasks")} WHERE {Q("Id")} = @Id", new { call.Id });
				untouched.SourceRef.Should().Be("req:not-a-request", "only manual tasks carried the request in SourceRef"); untouched.RequestId.Should().BeNull();
			}

			runner.Down(RequestSourceRefs());
			runner.Down(RequestIds());
			await using (var db = Connect(_connection))
			{
				(await db.ExecuteScalarAsync<string>($"SELECT {Q("SourceRef")} FROM {Q("DepartmentTasks")} WHERE {Q("Id")} = @Id", new { legacy.Id })).Should().Be("req:legacy-1");
				(await ColumnCountAsync(db, "RequestId")).Should().Be(0);
			}

			runner.Up(RequestIds());
			runner.Up(RequestSourceRefs());
			await using (var db = Connect(_connection))
				(await db.ExecuteScalarAsync<string>($"SELECT {Q("RequestId")} FROM {Q("DepartmentTasks")} WHERE {Q("Id")} = @Id", new { legacy.Id })).Should().Be("legacy-1");
		}

		// ---------------------------------------------------------------- PR #596 round 2 (M0434)

		private async Task<int> ColumnCountAsync(DbConnection db, string column) => await db.ExecuteScalarAsync<int>(IsPostgres
			? "SELECT COUNT(1) FROM information_schema.columns WHERE table_name = 'departmenttasks' AND column_name = @Name"
			: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'DepartmentTasks' AND COLUMN_NAME = @Name", new { Name = IsPostgres ? column.ToLowerInvariant() : column });

		/// <summary>SQL Server: RequestId's collation, the database's default one, and whether M0433's unique index is there.</summary>
		private static async Task<(string Column, string Database, int Index)> CollationAsync(DbConnection db) => (
			await db.ExecuteScalarAsync<string>("SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID('dbo.DepartmentTasks') AND name = 'RequestId'"),
			await db.ExecuteScalarAsync<string>("SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))"),
			await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM sys.indexes WHERE name = '{M0433_AddDepartmentTaskRequestIds.IndexName}' AND object_id = OBJECT_ID('dbo.DepartmentTasks')"));

		/// <summary>A row as the code of M0433 wrote it (no RequestSourceRef column yet, so not through the repository).</summary>
		private async Task InsertAtM0433Async(DepartmentTask t)
		{
			await using var db = Connect(_connection);
			var columns = new[] { "Id", "DepartmentId", "CreatedOn", "CreatedBy", "DisplayNumber", "NumberYear", "NumberSequence", "Title", "State", "AudienceKind", "AudienceId", "SourceKind", "SourceRef", "RequestId", "UpdatedOn" };
			await db.ExecuteAsync($"INSERT INTO {Q("DepartmentTasks")} ({string.Join(", ", columns.Select(Q))}) VALUES ({string.Join(", ", columns.Select(c => "@" + c))})", new
			{
				t.Id, t.DepartmentId, t.CreatedOn, t.CreatedBy, t.DisplayNumber, t.NumberYear, t.NumberSequence, t.Title, t.State, t.AudienceKind, t.AudienceId, t.SourceKind, t.SourceRef, t.RequestId, t.UpdatedOn
			});
		}

		private async Task<int> CountRequestAsync(string requestId)
		{
			await using var db = Connect(_connection);
			return await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("DepartmentTasks")} WHERE {Q("RequestId")} = @R", new { R = requestId });
		}

		[Test]
		public async Task Request_ids_that_differ_only_in_case_are_two_requests()
		{
			var upper = NewTask(77, UserA, "JobA", DepartmentTaskSourceKinds.Call, "12");
			var lower = NewTask(77, UserA, "joba", DepartmentTaskSourceKinds.Call, "12");
			await WriteAsync(async r => { await r.InsertAsync(upper); await r.InsertAsync(lower); });

			await WriteAsync(async r =>
			{
				(await r.ListAsync<DepartmentTask>(77, new { CreatedBy = UserA, RequestId = "joba" }, 0, 5)).Select(t => t.Id).Should().Equal(lower.Id);
				(await r.ListAsync<DepartmentTask>(77, new { CreatedBy = UserA, RequestId = "JobA" }, 0, 5)).Select(t => t.Id).Should().Equal(upper.Id);
				(await r.ListAsync<DepartmentTask>(77, new { CreatedBy = UserA, RequestId = "JOBA" }, 0, 5)).Should().BeEmpty();
			});
			Func<Task> exact = () => WriteAsync(r => r.InsertAsync(NewTask(77, UserA, "JobA")));
			await exact.Should().ThrowAsync<DbException>("the same request id is still one create");
		}

		[Test]
		public async Task A_database_at_round_one_M0433_upgrades_cleanly_through_M0434_and_rolls_back_to_it()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			runner.Down(RequestSourceRefs()); // the state of a database that took M0433 alone
			await using (var db = Connect(_connection))
			{
				(await ColumnCountAsync(db, "RequestSourceRef")).Should().Be(0);
				if (!IsPostgres)
				{
					var (column, database, index) = await CollationAsync(db);
					column.Should().Be(database, "M0433 created the column on the database's default collation");
					index.Should().Be(1);
				}
			}
			var manual = NewTask(77, UserA, "JobA");
			var call = NewTask(77, UserA, "r1", DepartmentTaskSourceKinds.Call, "12");
			await InsertAtM0433Async(manual); await InsertAtM0433Async(call);
			if (!IsPostgres)
			{
				Func<Task> caseOnly = () => InsertAtM0433Async(NewTask(77, UserA, "joba"));
				await caseOnly.Should().ThrowAsync<DbException>("before M0434 SQL Server compares request ids case-insensitively");
			}

			runner.Up(RequestSourceRefs());
			runner.Up(RequestSourceRefs()); // re-run: a no-op

			await WriteAsync(async r =>
			{
				var stored = await r.GetAsync<DepartmentTask>(77, call.Id);
				stored.RequestId.Should().Be("r1"); stored.SourceRef.Should().Be("12"); stored.RequestSourceRef.Should().BeNull("the new column starts empty");
				(await r.ListAsync<DepartmentTask>(77, new { CreatedBy = UserA, RequestId = "JobA" }, 0, 5)).Select(t => t.Id).Should().Equal(manual.Id);
			});
			if (!IsPostgres)
				await using (var db = Connect(_connection))
				{
					var (column, _, index) = await CollationAsync(db);
					column.Should().Be(M0434_AddDepartmentTaskRequestSourceRefs.RequestIdCollation);
					index.Should().Be(1, "the unique index is rebuilt around the change");
				}
			var lower = NewTask(77, UserA, "joba");
			await WriteAsync(r => r.InsertAsync(lower)); // now a second request
			(await CountRequestAsync("joba")).Should().Be(1);

			if (!IsPostgres)
			{
				FluentActions.Invoking(() => runner.Down(RequestSourceRefs())).Should().Throw<Exception>("M0433's case-insensitive index cannot hold JobA and joba");
				await using var db = Connect(_connection);
				(await CollationAsync(db)).Column.Should().Be(M0434_AddDepartmentTaskRequestSourceRefs.RequestIdCollation, "nothing was rolled back");
			}
			await WriteAsync(r => r.DeleteAsync<DepartmentTask>(77, lower.Id));
			runner.Down(RequestSourceRefs());
			await using (var db = Connect(_connection))
			{
				(await ColumnCountAsync(db, "RequestSourceRef")).Should().Be(0);
				if (!IsPostgres)
				{
					var (column, database, index) = await CollationAsync(db);
					column.Should().Be(database); index.Should().Be(1);
				}
			}
			runner.Up(RequestSourceRefs());
		}

		[Test]
		public async Task Rollback_is_refused_while_a_sourced_task_holds_a_request_id_and_the_request_spelling_round_trips()
		{
			var sourced = NewTask(77, UserA, "r1", DepartmentTaskSourceKinds.RecordRow, "rec-1:actions:row-1");
			sourced.RequestSourceRef = "rec-1:actions:g-1";
			var manual = NewTask(77, UserA, "m1");
			await WriteAsync(async r => { await r.InsertAsync(sourced); await r.InsertAsync(manual); });
			await WriteAsync(async r => (await r.GetAsync<DepartmentTask>(77, sourced.Id)).RequestSourceRef.Should().Be("rec-1:actions:g-1"));

			var runner = _runner.GetRequiredService<IMigrationRunner>();
			runner.Down(RequestSourceRefs()); // drops the request spelling (a replay spelled that way then gets 409, never a second task)
			FluentActions.Invoking(() => runner.Down(RequestIds())).Should().Throw<Exception>("the sourced task's request id has no place before M0433");
			await using (var db = Connect(_connection))
			{
				(await db.ExecuteScalarAsync<string>($"SELECT {Q("RequestId")} FROM {Q("DepartmentTasks")} WHERE {Q("Id")} = @Id", new { sourced.Id })).Should().Be("r1", "nothing was rolled back");
				(await db.ExecuteScalarAsync<string>($"SELECT {Q("SourceRef")} FROM {Q("DepartmentTasks")} WHERE {Q("Id")} = @Id", new { manual.Id })).Should().BeNull();
				// The explicit way to accept losing that replay protection.
				await db.ExecuteAsync($"UPDATE {Q("DepartmentTasks")} SET {Q("RequestId")} = NULL WHERE {Q("SourceKind")} <> 0");
			}

			runner.Down(RequestIds());
			await using (var db = Connect(_connection))
			{
				(await db.ExecuteScalarAsync<string>($"SELECT {Q("SourceRef")} FROM {Q("DepartmentTasks")} WHERE {Q("Id")} = @Id", new { manual.Id })).Should().Be("req:m1", "the manual round trip is kept");
				(await ColumnCountAsync(db, "RequestId")).Should().Be(0);
				(await ColumnCountAsync(db, "RequestSourceRef")).Should().Be(0);
			}

			runner.Up(RequestIds());
			runner.Up(RequestSourceRefs());
			await using (var db = Connect(_connection))
				(await db.ExecuteScalarAsync<string>($"SELECT {Q("RequestId")} FROM {Q("DepartmentTasks")} WHERE {Q("Id")} = @Id", new { manual.Id })).Should().Be("m1");
			await WriteAsync(async r => (await r.GetAsync<DepartmentTask>(77, sourced.Id)).RequestSourceRef.Should().BeNull("the column is back, empty"));
		}
	}

	/// <summary>The M0428 + M0433 + M0434 pairs agree with the task model without a database: every mapped property is a column in both dialects.</summary>
	[TestFixture]
	public class Pr596ForkADepartmentTaskRequestIdsMigrationContractTests
	{
		private static string Read(params string[] path)
		{
			var root = new System.IO.DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !System.IO.File.Exists(System.IO.Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			root.Should().NotBeNull();
			return System.IO.File.ReadAllText(System.IO.Path.Combine(new[] { root!.FullName }.Concat(path).ToArray()));
		}

		[Test]
		public void Every_mapped_task_property_is_a_column_in_both_dialects()
		{
			var sql = Read("Providers", "Resgrid.Providers.Migrations", "Migrations", "M0428_AddDepartmentTasks.cs")
				+ Read("Providers", "Resgrid.Providers.Migrations", "Migrations", "M0433_AddDepartmentTaskRequestIds.cs")
				+ Read("Providers", "Resgrid.Providers.Migrations", "Migrations", "M0434_AddDepartmentTaskRequestSourceRefs.cs");
			var pg = Read("Providers", "Resgrid.Providers.MigrationsPg", "Migrations", "M0428_AddDepartmentTasksPg.cs")
				+ Read("Providers", "Resgrid.Providers.MigrationsPg", "Migrations", "M0433_AddDepartmentTaskRequestIdsPg.cs")
				+ Read("Providers", "Resgrid.Providers.MigrationsPg", "Migrations", "M0434_AddDepartmentTaskRequestSourceRefsPg.cs");
			var columns = typeof(DepartmentTask).GetProperties()
				.Where(p => p.CanWrite && !Attribute.IsDefined(p, typeof(System.ComponentModel.DataAnnotations.Schema.NotMappedAttribute))).Select(p => p.Name).ToList();
			columns.Should().Contain(nameof(DepartmentTask.RequestId)).And.Contain(nameof(DepartmentTask.RequestSourceRef));
			foreach (var column in columns)
			{
				(sql.Contains("WithColumn(\"" + column + "\")") || sql.Contains("AddColumn(\"" + column + "\")")).Should().BeTrue(column);
				(pg.Contains("WithColumn(\"" + column.ToLowerInvariant() + "\")") || pg.Contains("ADD COLUMN IF NOT EXISTS " + column.ToLowerInvariant() + " ")).Should().BeTrue(column);
			}
		}

		[Test]
		public void Both_dialects_take_the_same_number_after_the_task_tables()
		{
			var sql = ((MigrationAttribute)Attribute.GetCustomAttribute(typeof(M0433_AddDepartmentTaskRequestIds), typeof(MigrationAttribute))).Version;
			var pg = ((MigrationAttribute)Attribute.GetCustomAttribute(typeof(M0433_AddDepartmentTaskRequestIdsPg), typeof(MigrationAttribute))).Version;
			pg.Should().Be(sql);
			sql.Should().BeGreaterThan(431, "the request id column follows the SM10 task tables");
			var next = ((MigrationAttribute)Attribute.GetCustomAttribute(typeof(M0434_AddDepartmentTaskRequestSourceRefs), typeof(MigrationAttribute))).Version;
			((MigrationAttribute)Attribute.GetCustomAttribute(typeof(M0434_AddDepartmentTaskRequestSourceRefsPg), typeof(MigrationAttribute))).Version.Should().Be(next);
			next.Should().Be(sql + 1, "a database that took M0433 gets the request spelling and the collation from the next migration, never from an edited M0433");
		}

		[Test]
		public void M0433_up_stays_as_round_one_shipped_it()
		{
			// Databases that ran round 1's M0433 never run it again: what came later is in M0434, so M0433 must not grow those changes.
			var sql = Read("Providers", "Resgrid.Providers.Migrations", "Migrations", "M0433_AddDepartmentTaskRequestIds.cs");
			var pg = Read("Providers", "Resgrid.Providers.MigrationsPg", "Migrations", "M0433_AddDepartmentTaskRequestIdsPg.cs");
			(sql + pg).Should().NotContainEquivalentOf("RequestSourceRef").And.NotContain("COLLATE");
		}
	}
}
