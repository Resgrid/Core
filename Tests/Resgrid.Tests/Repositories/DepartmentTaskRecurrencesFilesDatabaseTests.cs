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
	/// Real-database checks of M0431 (Workforce Pro SM10b recurrences and task files) on SQL Server and PostgreSQL (disposable databases; skipped
	/// unless RESGRID_CHECKLIST_SQLSERVER/POSTGRES_TEST_CONNECTION, or RESGRID_ADP_SQLSERVER/POSTGRES_TEST_CONNECTION, is set to a server-level
	/// connection): recurrence round trip with revisions and the active-department list, file bytes stored and the metadata list without them, the
	/// report read without Content, the workshift and shift-day anchor reads, department cleanup and the migration's rerun and rollback.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class DepartmentTaskRecurrencesFilesDatabaseTests
	{
		private const string DatabasePrefix = "department_task_sm10b_";
		private const string UserA = "7a1c8b52-6f3e-4d5b-9c1a-1b2c3d4e5f60";
		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;
		private ServiceProvider _runner;

		public DepartmentTaskRecurrencesFilesDatabaseTests(DatabaseTypes type) { _type = type; }
		private bool IsPostgres => _type == DatabaseTypes.Postgres;
		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";
		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private SqlConfiguration Configuration() => IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}
		private WorkforceRowRepository Repository(IUnitOfWork uow) => new(Connections(), Configuration(), uow, Mock.Of<IQueryFactory>());
		private IMigration Sm10b() => IsPostgres ? new M0431_AddDepartmentTaskRecurrencesAndFilesPg() : new M0431_AddDepartmentTaskRecurrencesAndFiles();
		private IMigration CrewAnchors() => IsPostgres ? new M0457_AddWorkforceCrewAnchorsPg() : new M0457_AddWorkforceCrewAnchors();

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured))
				configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist or ADP test connection for " + _type + " to enable disposable SM10b database tests.");
			if (IsPostgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("SM10b tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("SM10b tests require a SQL Server master connection.");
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
				var stamp = IsPostgres ? "timestamp" : "datetime2";
				var identity = IsPostgres ? "GENERATED BY DEFAULT AS IDENTITY" : "IDENTITY(1,1)";
				if (IsPostgres)
				{
					await db.OpenAsync(); await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)db).ReloadTypesAsync();
				}
				// The department lock reads Departments, M0428 seeds a flag, and the anchors read static workshifts and shift days: minimal stand-ins.
				await db.ExecuteAsync($@"CREATE TABLE {Q("Departments")} ({Q("DepartmentId")} int PRIMARY KEY);
INSERT INTO {Q("Departments")} VALUES(77),(88);
CREATE TABLE {Q("FeatureFlags")} ({Q("FeatureFlagId")} int {identity} PRIMARY KEY, {Q("FlagKey")} {text}(256) NOT NULL, {Q("Name")} {text}(256), {Q("Description")} {text}(1000), {Q("Category")} {text}(128), {Q("IsEnabledGlobally")} {boolean} NOT NULL);
CREATE TABLE {Q("Workshifts")} ({Q("WorkshiftId")} {text}(64) PRIMARY KEY, {Q("DepartmentId")} int NOT NULL, {Q("DeletedOn")} {stamp} NULL);
CREATE TABLE {Q("WorkshiftDays")} ({Q("WorkshiftDayId")} int {identity} PRIMARY KEY, {Q("WorkshiftId")} {text}(64) NOT NULL, {Q("Day")} {stamp} NOT NULL);
CREATE TABLE {Q("Shifts")} ({Q("ShiftId")} int PRIMARY KEY, {Q("DepartmentId")} int NOT NULL, {Q("StartTime")} {text}(10) NULL, {Q("EndTime")} {text}(10) NULL, {Q("Hours")} int NULL, {Q("StartMinuteOfDay")} int NULL, {Q("DurationMinutes")} int NULL);
CREATE TABLE {Q("ShiftDays")} ({Q("ShiftDayId")} int {identity} PRIMARY KEY, {Q("ShiftId")} int NOT NULL, {Q("Day")} {stamp} NOT NULL, {Q("StartsOnUtc")} {stamp} NULL, {Q("EndsOnUtc")} {stamp} NULL);");
			}
			var source = new Mock<IMigrationSource>(); source.Setup(s => s.GetMigrations()).Returns(new IMigration[]
			{
				IsPostgres ? new M0423_AddWorkforceProAddonStatesPg() : new M0423_AddWorkforceProAddonStates(),
				IsPostgres ? new M0428_AddDepartmentTasksPg() : new M0428_AddDepartmentTasks(),
				IsPostgres ? new M0433_AddDepartmentTaskRequestIdsPg() : new M0433_AddDepartmentTaskRequestIds(),
				IsPostgres ? new M0434_AddDepartmentTaskRequestSourceRefsPg() : new M0434_AddDepartmentTaskRequestSourceRefs(),
				Sm10b(),
				CrewAnchors()
			});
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
			foreach (var table in new[] { "DepartmentTaskFiles", "DepartmentTaskRecurrences", "DepartmentTaskEvents", "DepartmentTasks", "DepartmentTaskCategories", "WorkshiftDays", "Workshifts", "ShiftDays", "Shifts" })
				await db.ExecuteAsync("DELETE FROM " + Q(table));
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			_runner?.Dispose(); if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected SM10b fixture database name.");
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

		private async Task<T> ReadAsync<T>(Func<WorkforceRowRepository, Task<T>> read)
		{
			using var uow = new UnitOfWork(Connections());
			return await read(Repository(uow));
		}

		private async Task<int> CountAsync(string table, int department)
		{
			await using var db = Connect(_connection);
			return await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q(table)} WHERE {Q("DepartmentId")} = @D", new { D = department });
		}

		private static DateTime At(int minutes) => new DateTime(2026, 11, 28, 8, 0, 0, DateTimeKind.Utc).AddMinutes(minutes);

		private static DepartmentTaskRecurrence NewRecurrence(int department, bool active = true) => new DepartmentTaskRecurrence
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(0), CreatedBy = UserA, Title = "Weekly hose test", Priority = 2,
			AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = UserA, Frequency = 3, TimeZoneId = "UTC", StartDate = new DateTime(2026, 11, 1), ClockMinutes = "480",
			Weekdays = 2, DayOfMonth = 1, MonthOfYear = 1, DueAfterMinutes = 60, IsActive = active, ActiveFromUtc = At(0), GeneratedThroughUtc = At(0),
			Content = "{\"Description\":\"Charge every line\"}", UpdatedOn = At(0), Revision = 1
		};

		private static DepartmentTask NewTask(int department, int sequence, string content = null) => new DepartmentTask
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(sequence), CreatedBy = UserA, NumberYear = 2026, NumberSequence = sequence,
			DisplayNumber = "TSK-2026-" + sequence.ToString("000000"), Title = "Task " + sequence, State = (int)DepartmentTaskStates.Open, DueOn = At(60),
			AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = UserA, Content = content, UpdatedOn = At(sequence)
		};

		[Test]
		public async Task Recurrences_round_trip_with_revisions_and_list_their_departments()
		{
			var active = NewRecurrence(77);
			await WriteAsync(async r => { await r.InsertAsync(active); await r.InsertAsync(NewRecurrence(77, false)); });
			await WriteAsync(r => r.InsertAsync(NewRecurrence(88, false)), 88);

			var stored = await ReadAsync(r => r.GetAsync<DepartmentTaskRecurrence>(77, active.Id));
			stored.Title.Should().Be("Weekly hose test");
			stored.Content.Should().Contain("Charge every line");
			stored.StartDate.Should().Be(new DateTime(2026, 11, 1));
			(await ReadAsync(r => r.ListAsync<DepartmentTaskRecurrence>(77, new { IsActive = true }))).Should().ContainSingle(x => x.Id == active.Id);
			(await ReadAsync(r => r.ListAsync<DepartmentTaskRecurrence>(77, new { AudienceId = UserA.ToUpperInvariant() }))).Should().HaveCount(2, "the member id matches case-insensitively");
			(await ReadAsync(r => r.DepartmentsWithActiveRecurrencesAsync(0))).Should().Equal(77);
			(await ReadAsync(r => r.DepartmentsWithActiveRecurrencesAsync(77))).Should().BeEmpty();

			stored.Title = "Monthly hose test"; stored.Revision = 2;
			var updated = false;
			await WriteAsync(async r => updated = await r.UpdateAsync(stored, 1));
			updated.Should().BeTrue();
			stored.Revision = 3;
			await WriteAsync(async r => updated = await r.UpdateAsync(stored, 1));
			updated.Should().BeFalse("a stale revision writes nothing");
			(await ReadAsync(r => r.GetAsync<DepartmentTaskRecurrence>(77, active.Id))).Title.Should().Be("Monthly hose test");
		}

		[Test]
		public async Task File_bytes_are_stored_and_the_metadata_list_never_loads_them()
		{
			var task = NewTask(77, 1);
			var data = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
			var file = new DepartmentTaskFile
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(2), CreatedBy = UserA, TaskId = task.Id, EventId = Guid.NewGuid().ToString("D"),
				Purpose = (int)DepartmentTaskFilePurposes.Completion, ContentType = "image/png", Size = data.Length, Sha256 = new string('a', 64), Data = data,
				ScanState = (int)RmsAttachmentScanState.Skipped, Content = "{\"FileName\":\"after.png\"}"
			};
			await WriteAsync(async r => { await r.InsertAsync(task); await r.InsertAsync(file); });

			var listed = await ReadAsync(r => r.FileMetadataForTaskAsync(77, task.Id));
			listed.Should().ContainSingle();
			listed[0].Data.Should().BeNull("the list never loads a blob");
			listed[0].ScanState.Should().Be((int)RmsAttachmentScanState.Skipped);
			(await ReadAsync(r => r.GetAsync<DepartmentTaskFile>(77, file.Id))).Data.Should().Equal(data);
			(await ReadAsync(r => r.FileMetadataForTaskAsync(88, task.Id))).Should().BeEmpty("department isolation");
			(await ReadAsync(r => r.CountAsync<DepartmentTaskFile>(77, new { TaskId = task.Id }))).Should().Be(1);
		}

		[Test]
		public async Task The_report_read_never_selects_content()
		{
			await WriteAsync(async r => { await r.InsertAsync(NewTask(77, 1, "{\"Description\":\"SECRET\"}")); await r.InsertAsync(NewTask(77, 2)); });

			var rows = await ReadAsync(r => r.TasksForReportAsync(77, At(-60), At(120), 100));

			rows.Should().HaveCount(2);
			rows.Should().OnlyContain(t => t.Content == null);
			(await ReadAsync(r => r.TasksForReportAsync(77, At(200), At(300), 100))).Should().BeEmpty();
		}

		[Test]
		public async Task Workshift_and_shift_day_anchors_read_their_days()
		{
			await using (var db = Connect(_connection))
			{
				await db.ExecuteAsync($"INSERT INTO {Q("Workshifts")} ({Q("WorkshiftId")}, {Q("DepartmentId")}) VALUES ('ws-1', 77), ('ws-gone', 77)");
				await db.ExecuteAsync($"UPDATE {Q("Workshifts")} SET {Q("DeletedOn")} = @D WHERE {Q("WorkshiftId")} = 'ws-gone'", new { D = At(0) });
				await db.ExecuteAsync($"INSERT INTO {Q("WorkshiftDays")} ({Q("WorkshiftId")}, {Q("Day")}) VALUES ('ws-1', @A), ('ws-1', @B), ('ws-gone', @A)", new { A = At(60 * 24), B = At(60 * 24 * 10) });
				await db.ExecuteAsync($"INSERT INTO {Q("Shifts")} ({Q("ShiftId")}, {Q("DepartmentId")}, {Q("StartTime")}, {Q("EndTime")}, {Q("StartMinuteOfDay")}, {Q("DurationMinutes")}) VALUES (12, 77, '07:00', '19:00', 420, 720)");
				await db.ExecuteAsync($"INSERT INTO {Q("ShiftDays")} ({Q("ShiftId")}, {Q("Day")}, {Q("StartsOnUtc")}, {Q("EndsOnUtc")}) VALUES (12, @A, @S, @E), (12, @B, NULL, NULL), (12, @C, NULL, NULL)",
					new { A = new DateTime(2026, 11, 30), B = new DateTime(2026, 12, 20), C = new DateTime(2026, 12, 1), S = new DateTime(2026, 11, 30, 12, 0, 0), E = new DateTime(2026, 12, 1, 0, 0, 0) });
			}

			(await ReadAsync(r => r.WorkshiftExistsAsync(77, "ws-1"))).Should().BeTrue();
			(await ReadAsync(r => r.WorkshiftExistsAsync(77, "ws-gone"))).Should().BeFalse();
			(await ReadAsync(r => r.WorkshiftExistsAsync(88, "ws-1"))).Should().BeFalse();
			(await ReadAsync(r => r.WorkshiftStartsAsync(77, "ws-1", At(0), At(60 * 24 * 7)))).Should().Equal(At(60 * 24));
			(await ReadAsync(r => r.WorkshiftStartsAsync(77, "ws-gone", At(0), At(60 * 24 * 7)))).Should().BeEmpty();
			(await ReadAsync(r => r.ShiftExistsAsync(77, 12))).Should().BeTrue();
			(await ReadAsync(r => r.ShiftExistsAsync(88, 12))).Should().BeFalse();
			var days = await ReadAsync(r => r.ShiftDaysAsync(77, 12, new DateTime(2026, 11, 27), new DateTime(2026, 12, 6)));
			days.Select(d => d.Day).Should().Equal(new DateTime(2026, 11, 30), new DateTime(2026, 12, 1));
			days[0].Shift.StartTime.Should().Be("07:00");
			days[0].Shift.StartMinuteOfDay.Should().Be(420, "SM1 reads the time model");
			days[0].Shift.DurationMinutes.Should().Be(720);
			days[0].StartsOnUtc.Should().Be(new DateTime(2026, 11, 30, 12, 0, 0));
			days[0].StartsOnUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
			days[0].EndsOnUtc.Should().Be(new DateTime(2026, 12, 1, 0, 0, 0));
			days[1].StartsOnUtc.Should().BeNull("a day without stored instants falls back to the shift's times");
			days[0].ShiftDayId.Should().BePositive();
			(await ReadAsync(r => r.ShiftDaysAsync(88, 12, new DateTime(2026, 11, 27), new DateTime(2026, 12, 6)))).Should().BeEmpty();
		}

		[Test]
		public async Task Department_cleanup_removes_recurrences_and_files_for_that_department_only()
		{
			foreach (var department in new[] { 77, 88 })
			{
				var task = NewTask(department, department);
				await WriteAsync(async r =>
				{
					await r.InsertAsync(task);
					await r.InsertAsync(NewRecurrence(department));
					await r.InsertAsync(new DepartmentTaskFile
					{
						Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(1), TaskId = task.Id, ContentType = "application/pdf", Size = 3, Sha256 = new string('b', 64), Data = new byte[] { 1, 2, 3 }
					});
				}, department);
			}
			await using (var db = Connect(_connection))
			{
				await db.OpenAsync();
				await using var transaction = await db.BeginTransactionAsync();
				await UnlinkedDepartmentCleanup.DeleteWithinTransactionAsync(db, transaction, 77, _type);
				await transaction.CommitAsync();
			}
			foreach (var table in new[] { "DepartmentTaskFiles", "DepartmentTaskRecurrences", "DepartmentTasks" })
			{
				(await CountAsync(table, 77)).Should().Be(0, table);
				(await CountAsync(table, 88)).Should().Be(1, table);
			}
		}

		[Test]
		public async Task The_migration_reruns_as_a_no_op_rolls_back_and_applies_again()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			runner.Up(Sm10b());
			runner.Down(Sm10b());
			await using (var db = Connect(_connection))
			{
				var tables = IsPostgres
					? "SELECT COUNT(1) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('departmenttaskrecurrences', 'departmenttaskfiles')"
					: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME IN ('DepartmentTaskRecurrences', 'DepartmentTaskFiles')";
				(await db.ExecuteScalarAsync<int>(tables)).Should().Be(0);
				(await db.ExecuteScalarAsync<int>(IsPostgres
					? "SELECT COUNT(1) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'departmenttasks'"
					: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'DepartmentTasks'")).Should().Be(1, "M0428's tasks table stays");
			}
			runner.Up(Sm10b());
			runner.Up(CrewAnchors());
			await WriteAsync(r => r.InsertAsync(NewRecurrence(77)));
			(await CountAsync("DepartmentTaskRecurrences", 77)).Should().Be(1);
		}

		private async Task<int> CrewColumnsAsync()
		{
			await using var db = Connect(_connection);
			return await db.ExecuteScalarAsync<int>(IsPostgres
				? "SELECT COUNT(1) FROM information_schema.columns WHERE table_schema = 'public' AND column_name = 'crew' AND table_name = 'departmenttaskrecurrences'"
				: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.COLUMNS WHERE COLUMN_NAME = 'Crew' AND TABLE_NAME = 'DepartmentTaskRecurrences'");
		}

		[Test]
		public async Task A_per_crew_recurrence_keeps_its_crew_label_and_matches_it_case_insensitively()
		{
			var crew = NewRecurrence(77);
			crew.Frequency = 1; crew.Crew = "B";
			await WriteAsync(async r => { await r.InsertAsync(crew); await r.InsertAsync(NewRecurrence(77)); });

			(await ReadAsync(r => r.GetAsync<DepartmentTaskRecurrence>(77, crew.Id))).Crew.Should().Be("B");
			(await ReadAsync(r => r.ListAsync<DepartmentTaskRecurrence>(77, new { Crew = "b" }))).Should().ContainSingle(x => x.Id == crew.Id, "a crew label compares like the rotation's");
			(await ReadAsync(r => r.ListAsync<DepartmentTaskRecurrence>(77, new { Crew = (string)null }))).Should().ContainSingle(x => x.Crew == null);
		}

		[Test]
		public async Task The_crew_migration_reruns_as_a_no_op_and_rolls_back_only_its_column()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			runner.Up(CrewAnchors());
			(await CrewColumnsAsync()).Should().Be(1);
			runner.Down(CrewAnchors());
			(await CrewColumnsAsync()).Should().Be(0);
			(await CountAsync("DepartmentTaskRecurrences", 77)).Should().Be(0, "the table stays");
			runner.Up(CrewAnchors());
			(await CrewColumnsAsync()).Should().Be(1);
			await WriteAsync(r => r.InsertAsync(NewRecurrence(77)));
			(await CountAsync("DepartmentTaskRecurrences", 77)).Should().Be(1);
		}
	}

	/// <summary>The M0431 pair agrees with the model without a database: every mapped property is a column in both dialects.</summary>
	[TestFixture]
	public class DepartmentTaskRecurrencesFilesMigrationContractTests
	{
		[TestCase(typeof(DepartmentTaskRecurrence), "DepartmentTaskRecurrences")]
		[TestCase(typeof(DepartmentTaskFile), "DepartmentTaskFiles")]
		public void Every_mapped_property_is_a_migration_column(Type type, string table)
		{
			WorkforceTables.All[type].Should().Be(table);
			var columns = type.GetProperties().Where(p => p.CanWrite && !Attribute.IsDefined(p, typeof(System.ComponentModel.DataAnnotations.Schema.NotMappedAttribute))).Select(p => p.Name).ToList();
			var root = new System.IO.DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !System.IO.File.Exists(System.IO.Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			root.Should().NotBeNull();
			// M0431 creates the tables; M0457 adds the SM3 crew anchor column to the recurrences.
			var sql = System.IO.File.ReadAllText(System.IO.Path.Combine(root!.FullName, "Providers", "Resgrid.Providers.Migrations", "Migrations", "M0431_AddDepartmentTaskRecurrencesAndFiles.cs"))
				+ System.IO.File.ReadAllText(System.IO.Path.Combine(root.FullName, "Providers", "Resgrid.Providers.Migrations", "Migrations", "M0457_AddWorkforceCrewAnchors.cs"));
			var pg = System.IO.File.ReadAllText(System.IO.Path.Combine(root.FullName, "Providers", "Resgrid.Providers.MigrationsPg", "Migrations", "M0431_AddDepartmentTaskRecurrencesAndFilesPg.cs"))
				+ System.IO.File.ReadAllText(System.IO.Path.Combine(root.FullName, "Providers", "Resgrid.Providers.MigrationsPg", "Migrations", "M0457_AddWorkforceCrewAnchorsPg.cs"));
			foreach (var column in columns)
			{
				(sql.Contains("WithColumn(\"" + column + "\")") || sql.Contains("AddColumn(\"" + column + "\")")).Should().BeTrue(column);
				(pg.Contains("WithColumn(\"" + column.ToLowerInvariant() + "\")") || pg.Contains("ADD COLUMN IF NOT EXISTS " + column.ToLowerInvariant() + " ")).Should().BeTrue(column);
			}
			WorkforceTables.ProtectedContent.Should().Contain(table, "Content is wholly private (§12.5)");
		}
	}
}
