using System;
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
	/// Real-database checks of M0428 (Workforce Pro SM10 tasks), WorkforceRowRepository and the add-on state's LastNotifiedState
	/// compare-and-set on SQL Server and PostgreSQL (disposable databases; skipped unless RESGRID_CHECKLIST_SQLSERVER/POSTGRES_TEST_CONNECTION,
	/// or RESGRID_ADP_SQLSERVER/POSTGRES_TEST_CONNECTION, is set to a server-level connection): generic filters with the citext member ids,
	/// optimistic revisions, append-only events, department isolation, the task list's order and total, the sweep's lists, task numbering,
	/// the one-task-per-occurrence index, sent reminder steps and department cleanup.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class DepartmentTasksDatabaseTests
	{
		private const string DatabasePrefix = "department_tasks_";
		private const string UserA = "7a1c8b52-6f3e-4d5b-9c1a-1b2c3d4e5f60";
		private const string UserB = "8b2d9c63-7e4f-4e6c-8d2b-2c3d4e5f6a71";
		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;
		private ServiceProvider _runner;
		private int _sequence;

		public DepartmentTasksDatabaseTests(DatabaseTypes type) { _type = type; }
		private bool IsPostgres => _type == DatabaseTypes.Postgres;
		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";
		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private SqlConfiguration Configuration() => IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}
		private WorkforceRowRepository Repository(IUnitOfWork uow) => new(Connections(), Configuration(), uow, Mock.Of<IQueryFactory>());
		private WorkforceProAddonStatesRepository States() => new(Connections(), Configuration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
		private IMigration Tasks() => IsPostgres ? new M0428_AddDepartmentTasksPg() : new M0428_AddDepartmentTasks();
		private IMigration RequestIds() => IsPostgres ? new M0433_AddDepartmentTaskRequestIdsPg() : new M0433_AddDepartmentTaskRequestIds();
		private IMigration RequestSourceRefs() => IsPostgres ? new M0434_AddDepartmentTaskRequestSourceRefsPg() : new M0434_AddDepartmentTaskRequestSourceRefs();

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured))
				configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist or ADP test connection for " + _type + " to enable disposable department task database tests.");
			if (IsPostgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("Department task tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Department task tests require a SQL Server master connection.");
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
INSERT INTO {Q("Departments")} VALUES(77),(88),(99);
CREATE TABLE {Q("FeatureFlags")} ({Q("FeatureFlagId")} int {(IsPostgres ? "GENERATED BY DEFAULT AS IDENTITY" : "IDENTITY(1,1)")} PRIMARY KEY, {Q("FlagKey")} {text}(256) NOT NULL, {Q("Name")} {text}(256), {Q("Description")} {text}(1000), {Q("Category")} {text}(128), {Q("IsEnabledGlobally")} {boolean} NOT NULL);");
			}
			var source = new Mock<IMigrationSource>(); source.Setup(s => s.GetMigrations()).Returns(new IMigration[]
			{
				IsPostgres ? new M0423_AddWorkforceProAddonStatesPg() : new M0423_AddWorkforceProAddonStates(),
				Tasks(),
				RequestIds(),
				RequestSourceRefs()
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
			// Only this fixture's tables (M0423, M0428): later slices add WorkforceTables entries whose tables their own fixtures create.
			foreach (var table in new[] { "DepartmentTaskCategories", "DepartmentTasks", "DepartmentTaskEvents", "WorkforceProAddonStates" })
				await db.ExecuteAsync("DELETE FROM " + Q(table));
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			_runner?.Dispose(); if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected department task fixture database name.");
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

		private async Task<int> CountAsync(string table, int department)
		{
			await using var db = Connect(_connection);
			return await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q(table)} WHERE {Q("DepartmentId")} = @D", new { D = department });
		}

		private static DateTime At(int minutes) => new DateTime(2026, 11, 28, 8, 0, 0, DateTimeKind.Utc).AddMinutes(minutes);

		private DepartmentTask NewTask(int department, DepartmentTaskStates state, int? dueMinute, int createdMinute,
			DepartmentTaskAudienceKinds audience = DepartmentTaskAudienceKinds.Role, string audienceId = "5", string claimedBy = null, int year = 2026, int? sequence = null)
		{
			var number = sequence ?? Interlocked.Increment(ref _sequence);
			return new DepartmentTask
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(createdMinute), CreatedBy = UserA, NumberYear = year, NumberSequence = number,
				DisplayNumber = "TK-" + year + "-" + number.ToString("0000"), Title = "Task " + createdMinute, State = (int)state, DueOn = dueMinute.HasValue ? At(dueMinute.Value) : null,
				AudienceKind = (int)audience, AudienceId = audienceId, ClaimedByUserId = claimedBy, UpdatedOn = At(createdMinute)
			};
		}

		private static DepartmentTaskEvent NewEvent(int department, string taskId, DepartmentTaskEventKinds kind, int step, int minute, string note = null) => new DepartmentTaskEvent
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(minute), CreatedBy = UserA, TaskId = taskId, Kind = (int)kind, Step = step,
			Content = note == null ? null : "{\"Note\":\"" + note + "\"}"
		};

		[Test]
		public async Task The_flag_is_seeded_off_and_the_add_on_state_gains_its_notified_column()
		{
			await using var db = Connect(_connection);
			(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Workforce.Tasks' AND {Q("Category")} = 'Workforce' AND {Q("IsEnabledGlobally")} = {(IsPostgres ? "false" : "0")}"))
				.Should().Be(1);
			var column = IsPostgres
				? "SELECT COUNT(1) FROM information_schema.columns WHERE table_name = 'workforceproaddonstates' AND column_name = 'lastnotifiedstate' AND is_nullable = 'YES'"
				: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'WorkforceProAddonStates' AND COLUMN_NAME = 'LastNotifiedState' AND IS_NULLABLE = 'YES'";
			(await db.ExecuteScalarAsync<int>(column)).Should().Be(1);
		}

		[Test]
		public async Task Rows_round_trip_with_equality_null_in_and_case_insensitive_member_filters_inside_one_department()
		{
			var category = new DepartmentTaskCategory
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(0), CreatedBy = UserA, Name = "Corrective action", Color = "#ed5565", SortOrder = 1,
				RequiresVerification = true, CompletionNoteRequired = true, EscalationJson = "[{\"AfterMinutes\":60,\"TargetKind\":0}]", UpdatedOn = At(0)
			};
			var task = NewTask(77, DepartmentTaskStates.InProgress, 30, 1, DepartmentTaskAudienceKinds.Person, UserA, UserA);
			task.CategoryId = category.Id; task.StartedOn = At(2); task.SourceKind = (int)DepartmentTaskSourceKinds.Call; task.SourceRef = "12"; task.SourceLabel = "Call 26-0012";
			task.CallId = 12; task.Content = "{\"Description\":\"Replace the hose\"}"; task.Priority = (int)DepartmentTaskPriorities.Urgent;
			var open = NewTask(77, DepartmentTaskStates.Open, null, 2);
			var other = NewTask(88, DepartmentTaskStates.InProgress, 30, 3, DepartmentTaskAudienceKinds.Person, UserA, UserA);
			await WriteAsync(async r => { await r.InsertAsync(category); await r.InsertAsync(task); await r.InsertAsync(open); });
			await WriteAsync(r => r.InsertAsync(other), 88);
			await WriteAsync(async r =>
			{
				var storedCategory = await r.GetAsync<DepartmentTaskCategory>(77, category.Id);
				storedCategory.VerifierMustDiffer.Should().BeTrue(); storedCategory.RequiresVerification.Should().BeTrue(); storedCategory.DueSoonMinutes.Should().Be(60);
				storedCategory.CompletionSignatureLevel.Should().BeNull(); storedCategory.EscalationJson.Should().Be(category.EscalationJson); storedCategory.Revision.Should().Be(1);
				var stored = await r.GetAsync<DepartmentTask>(77, task.Id);
				stored.Should().BeEquivalentTo(task, o => o.Excluding(t => t.IdValue));
				(await r.GetAsync<DepartmentTask>(77, other.Id)).Should().BeNull("another department's row never reads");
				(await r.GetAsync<DepartmentTask>(77, null)).Should().BeNull();
				(await r.GetManyAsync<DepartmentTask>(77, new[] { task.Id, open.Id, other.Id, "missing", null })).Select(t => t.Id).Should().BeEquivalentTo(new[] { task.Id, open.Id });
				(await r.GetManyAsync<DepartmentTask>(77, Array.Empty<string>())).Should().BeEmpty();
				(await r.ListAsync<DepartmentTask>(77, new { State = new[] { DepartmentTaskStates.Open, DepartmentTaskStates.Blocked } })).Select(t => t.Id).Should().Equal(open.Id);
				(await r.ListAsync<DepartmentTask>(77, new { StartedOn = (DateTime?)null })).Select(t => t.Id).Should().Equal(open.Id);
				(await r.ListAsync<DepartmentTask>(77, new { ClaimedByUserId = UserA.ToUpperInvariant() })).Select(t => t.Id).Should().Equal(new[] { task.Id }, "member ids compare case-insensitively on both engines");
				(await r.ListAsync<DepartmentTask>(77, new { AudienceId = new[] { UserA.ToUpperInvariant(), "5" } })).Should().HaveCount(2);
				(await r.ListAsync<DepartmentTask>(77, null, 0, 500, newestFirst: true)).First().Id.Should().Be(open.Id);
				(await r.CountAsync<DepartmentTask>(77, new { CategoryId = category.Id })).Should().Be(1);
				(await r.ListAsync<DepartmentTask>(77, new { State = Array.Empty<int>() })).Should().BeEmpty();
				await FluentActions.Awaiting(() => r.ListAsync<DepartmentTask>(77, new { DropTable = 1 })).Should().ThrowAsync<ArgumentException>();
				await FluentActions.Awaiting(() => r.ListAsync<DepartmentTask>(77, new { DepartmentId = 88 })).Should().ThrowAsync<ArgumentException>();
			});
		}

		[Test]
		public async Task Revisions_guard_updates_and_timeline_events_refuse_update_and_delete()
		{
			var task = NewTask(77, DepartmentTaskStates.Open, 30, 1);
			await WriteAsync(r => r.InsertAsync(task));
			task.Revision = 2; task.State = (int)DepartmentTaskStates.InProgress; task.ClaimedByUserId = UserB;
			await WriteAsync(async r => (await r.UpdateAsync(task, 1)).Should().BeTrue());
			task.Revision = 3; task.State = (int)DepartmentTaskStates.Done;
			await WriteAsync(async r => (await r.UpdateAsync(task, 1)).Should().BeFalse("the stored revision is 2: the other claimant won"));
			await WriteAsync(async r =>
			{
				var stored = await r.GetAsync<DepartmentTask>(77, task.Id);
				stored.Revision.Should().Be(2); stored.State.Should().Be((int)DepartmentTaskStates.InProgress); stored.ClaimedByUserId.Should().Be(UserB);
			});
			var created = NewEvent(77, task.Id, DepartmentTaskEventKinds.Claimed, 0, 2, "on it");
			await WriteAsync(r => r.InsertAsync(created));
			await WriteAsync(async r =>
			{
				var stored = await r.GetAsync<DepartmentTaskEvent>(77, created.Id);
				stored.Content.Should().Be(created.Content); stored.CreatedOn.Should().Be(At(2));
				await FluentActions.Awaiting(() => r.UpdateAsync(stored)).Should().ThrowAsync<InvalidOperationException>();
				await FluentActions.Awaiting(() => r.DeleteAsync<DepartmentTaskEvent>(77, created.Id)).Should().ThrowAsync<InvalidOperationException>();
				(await r.DeleteAsync<DepartmentTask>(88, task.Id)).Should().Be(0, "another department cannot delete the row");
				(await r.DeleteAsync<DepartmentTask>(77, task.Id)).Should().Be(1);
			});
		}

		[Test]
		public async Task The_task_list_orders_soonest_due_first_with_undated_last_and_counts_the_whole_match()
		{
			var a = NewTask(77, DepartmentTaskStates.Open, 60, 1);
			a.CategoryId = "cat-1";
			var b = NewTask(77, DepartmentTaskStates.InProgress, 30, 2, DepartmentTaskAudienceKinds.Person, UserA, UserA);
			var c = NewTask(77, DepartmentTaskStates.Blocked, null, 3, DepartmentTaskAudienceKinds.Group, "9");
			c.CreatedBy = UserB;
			var d = NewTask(77, DepartmentTaskStates.Done, null, 4, claimedBy: UserB);
			var e = NewTask(77, DepartmentTaskStates.Verified, 10, 5);
			var f = NewTask(77, DepartmentTaskStates.Cancelled, 5, 6);
			var g = NewTask(77, DepartmentTaskStates.Open, 30, 7);
			var elsewhere = NewTask(88, DepartmentTaskStates.Open, 1, 8);
			await WriteAsync(async r => { foreach (var t in new[] { a, b, c, d, e, f, g }) await r.InsertAsync(t); });
			await WriteAsync(r => r.InsertAsync(elsewhere), 88);

			await WriteAsync(async r =>
			{
				async Task Expect(Task<(System.Collections.Generic.List<DepartmentTask> Items, int Total)> query, int total, params DepartmentTask[] expected)
				{
					var (items, count) = await query;
					count.Should().Be(total);
					items.Select(t => t.Title).Should().Equal(expected.Select(t => t.Title));
				}

				// Open work and Done by default: due 30 (newest created first), due 60, then undated newest created first.
				await Expect(r.QueryTasksAsync(77, null, null, null, null, false, null, null, 0, 50), 5, g, b, a, d, c);
				await Expect(r.QueryTasksAsync(77, null, null, null, null, false, null, null, 1, 2), 5, b, a);
				await Expect(r.QueryTasksAsync(77, null, null, null, null, false, null, null, 10, 2), 5);
				await Expect(r.QueryTasksAsync(77, new[] { (int)DepartmentTaskStates.Verified, (int)DepartmentTaskStates.Cancelled }, null, null, null, false, null, null, 0, 50), 2, f, e);
				await Expect(r.QueryTasksAsync(77, Array.Empty<int>(), null, null, null, false, null, null, 0, 50), 0);
				await Expect(r.QueryTasksAsync(77, null, new[] { ((int)DepartmentTaskAudienceKinds.Role, "5") }, null, null, false, null, null, 0, 50), 3, g, a, d);
				await Expect(r.QueryTasksAsync(77, null, new[] { ((int)DepartmentTaskAudienceKinds.Role, "5"), ((int)DepartmentTaskAudienceKinds.Person, UserA.ToUpperInvariant()) },
					null, null, false, null, null, 0, 50), 4, g, b, a, d);
				await Expect(r.QueryTasksAsync(77, null, Array.Empty<(int, string)>(), null, null, false, null, null, 0, 50), 0);
				await Expect(r.QueryTasksAsync(77, null, null, UserA.ToUpperInvariant(), null, false, null, null, 0, 50), 1, b);
				await Expect(r.QueryTasksAsync(77, null, null, null, UserB.ToUpperInvariant(), false, null, null, 0, 50), 1, c);
				await Expect(r.QueryTasksAsync(77, null, null, null, null, true, null, null, 0, 50), 3, g, a, c);
				await Expect(r.QueryTasksAsync(77, null, null, null, null, false, "cat-1", null, 0, 50), 1, a);
				await Expect(r.QueryTasksAsync(77, null, null, null, null, false, null, At(30), 0, 50), 2, g, b);
				await FluentActions.Awaiting(() => r.QueryTasksAsync(77, null, null, null, null, false, null, null, -1, 50)).Should().ThrowAsync<ArgumentException>();
			});
		}

		[Test]
		public async Task The_sweep_lists_open_tasks_due_by_the_horizon_and_their_departments()
		{
			var soon = NewTask(77, DepartmentTaskStates.Open, 10, 1);
			var later = NewTask(77, DepartmentTaskStates.Blocked, 100, 2);
			await WriteAsync(async r =>
			{
				await r.InsertAsync(soon); await r.InsertAsync(later);
				await r.InsertAsync(NewTask(77, DepartmentTaskStates.Done, 5, 3));
				await r.InsertAsync(NewTask(77, DepartmentTaskStates.Open, null, 4));
			});
			await WriteAsync(r => r.InsertAsync(NewTask(88, DepartmentTaskStates.InProgress, 20, 5)), 88);
			await WriteAsync(r => r.InsertAsync(NewTask(99, DepartmentTaskStates.Verified, 1, 6)), 99);
			await WriteAsync(async r =>
			{
				(await r.DueTasksAsync(77, At(50))).Select(t => t.Id).Should().Equal(soon.Id);
				(await r.DueTasksAsync(77, At(200))).Select(t => t.Id).Should().Equal(soon.Id, later.Id);
				(await r.DueTasksAsync(77, At(200), 1)).Select(t => t.Id).Should().Equal(soon.Id);
				(await r.DepartmentsWithDueTasksAsync(At(50), 0)).Should().Equal(77, 88);
				(await r.DepartmentsWithDueTasksAsync(At(50), 77)).Should().Equal(88);
				(await r.DepartmentsWithDueTasksAsync(At(50), 0, 1)).Should().Equal(77);
				(await r.DepartmentsWithDueTasksAsync(At(6), 0)).Should().BeEmpty("Done and Verified tasks are not open work");
			});
		}

		[Test]
		public async Task Pr596_extended_task_filters_apply_before_the_count_and_the_page()
		{
			var verifying = new DepartmentTaskCategory { Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(0), CreatedBy = UserA, Name = "Verified", RequiresVerification = true, UpdatedOn = At(0) };
			var plain = new DepartmentTaskCategory { Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(0), CreatedBy = UserA, Name = "Plain", UpdatedOn = At(0) };
			var awaiting = NewTask(77, DepartmentTaskStates.Done, 10, 1); awaiting.CategoryId = verifying.Id; awaiting.SourceKind = (int)DepartmentTaskSourceKinds.ChecklistItem; awaiting.SourceRef = "c:1";
			var final = NewTask(77, DepartmentTaskStates.Done, 5, 2); final.CategoryId = plain.Id; final.SourceKind = (int)DepartmentTaskSourceKinds.InspectionViolation; final.SourceRef = "v-1";
			var self = NewTask(77, DepartmentTaskStates.Open, 20, 3, DepartmentTaskAudienceKinds.Person, UserA);
			var forB = NewTask(77, DepartmentTaskStates.Open, 30, 4, DepartmentTaskAudienceKinds.Person, UserB);
			var claimed = NewTask(77, DepartmentTaskStates.InProgress, 40, 5, claimedBy: UserA);
			var shared = NewTask(77, DepartmentTaskStates.Open, 50, 6);
			await WriteAsync(async r =>
			{
				await r.InsertAsync(verifying); await r.InsertAsync(plain);
				foreach (var t in new[] { awaiting, final, self, forB, claimed, shared }) await r.InsertAsync(t);
			});

			await WriteAsync(async r =>
			{
				async Task Expect(DepartmentTaskRowQuery query, params DepartmentTask[] expected)
				{
					var (items, total) = await r.QueryTasksAsync(77, query, 0, 50);
					total.Should().Be(expected.Length);
					items.Select(t => t.Title).Should().Equal(expected.Select(t => t.Title));
				}

				// Done only while its category requires verification; an explicit state list without the flag still names final Done work.
				await Expect(new DepartmentTaskRowQuery { DoneAwaitingVerificationOnly = true }, awaiting, self, forB, claimed, shared);
				await Expect(new DepartmentTaskRowQuery { States = new[] { (int)DepartmentTaskStates.Done }, DoneAwaitingVerificationOnly = true }, awaiting);
				await Expect(new DepartmentTaskRowQuery { States = new[] { (int)DepartmentTaskStates.Done } }, final, awaiting);
				// Created by the member for others (self tasks left out, ids in any case), the member's own work, and both due bounds.
				await Expect(new DepartmentTaskRowQuery { States = new[] { 1, 2, 3 }, CreatedBy = UserA.ToUpperInvariant(), ExcludeSelfTasks = true }, forB, claimed, shared);
				await Expect(new DepartmentTaskRowQuery { MineOf = UserA.ToUpperInvariant() }, self, claimed);
				await Expect(new DepartmentTaskRowQuery { MineOf = UserA, Audiences = new[] { ((int)DepartmentTaskAudienceKinds.Role, "5") } }, claimed);
				await Expect(new DepartmentTaskRowQuery { DueFrom = At(20), DueBefore = At(40) }, self, forB, claimed);
				(await r.QueryTasksAsync(77, new DepartmentTaskRowQuery { DueFrom = At(20) }, 1, 2)).Items.Select(t => t.Title).Should().Equal(forB.Title, claimed.Title);

				// Owners over the whole set: the claimer, else the Person audience; an unclaimed shared task has none.
				var owners = await r.TaskOwnerCountsAsync(77, new DepartmentTaskRowQuery { States = new[] { 1, 2, 3 } });
				owners.Should().BeEquivalentTo(new[]
				{
					new DepartmentTaskOwnerCount { OwnerUserId = UserA, Shared = false, Count = 1 }, new DepartmentTaskOwnerCount { OwnerUserId = UserB, Shared = false, Count = 1 },
					new DepartmentTaskOwnerCount { OwnerUserId = UserA, Shared = true, Count = 1 }, new DepartmentTaskOwnerCount { OwnerUserId = null, Shared = true, Count = 1 }
				});
				(await r.TaskCategoryIdsAsync(77, new[] { (int)DepartmentTaskSourceKinds.ChecklistItem, (int)DepartmentTaskSourceKinds.InspectionViolation }))
					.Should().BeEquivalentTo(new[] { verifying.Id, plain.Id });
				(await r.TaskCategoryIdsAsync(88, new[] { (int)DepartmentTaskSourceKinds.ChecklistItem })).Should().BeEmpty();
			});
		}

		[Test]
		public async Task Pr596_an_audience_list_longer_than_the_sql_server_parameter_limit_still_reads()
		{
			var mine = NewTask(77, DepartmentTaskStates.Open, 10, 1, DepartmentTaskAudienceKinds.Person, UserA);
			var other = NewTask(77, DepartmentTaskStates.Open, 10, 2, DepartmentTaskAudienceKinds.Person, UserB);
			await WriteAsync(async r => { await r.InsertAsync(mine); await r.InsertAsync(other); });
			// A locked manager's group with thousands of members: more ids than SQL Server's 2,100 parameters per command.
			var audiences = Enumerable.Range(0, 2500).Select(_ => ((int)DepartmentTaskAudienceKinds.Person, Guid.NewGuid().ToString("D")))
				.Append(((int)DepartmentTaskAudienceKinds.Person, UserA.ToUpperInvariant())).Append(((int)DepartmentTaskAudienceKinds.Group, "5")).ToList();
			await WriteAsync(async r =>
			{
				var (items, total) = await r.QueryTasksAsync(77, new DepartmentTaskRowQuery { Audiences = audiences }, 0, 50);
				total.Should().Be(1); items.Single().Id.Should().Be(mine.Id);
				(await r.TaskOwnerCountsAsync(77, new DepartmentTaskRowQuery { Audiences = audiences })).Sum(o => o.Count).Should().Be(1);
				(await r.TasksForReportAsync(77, At(-60), At(120), audiences, 100)).Select(t => t.Id).Should().Equal(mine.Id);
				(await r.TasksForReportAsync(77, At(-60), At(120), null, 100)).Should().HaveCount(2);
			});
		}

		[Test]
		public async Task Pr596Round2_the_owner_filter_keeps_the_given_owners_tasks_before_the_count_and_the_page()
		{
			var forA = NewTask(77, DepartmentTaskStates.Open, 10, 1, DepartmentTaskAudienceKinds.Person, UserA);
			var claimedByA = NewTask(77, DepartmentTaskStates.InProgress, 20, 2, claimedBy: UserA);
			var forBClaimedByA = NewTask(77, DepartmentTaskStates.InProgress, 30, 3, DepartmentTaskAudienceKinds.Person, UserB, claimedBy: UserA);
			var forB = NewTask(77, DepartmentTaskStates.Open, 40, 4, DepartmentTaskAudienceKinds.Person, UserB);
			var shared = NewTask(77, DepartmentTaskStates.Open, 50, 5);
			var blankClaim = NewTask(77, DepartmentTaskStates.Open, 60, 6, DepartmentTaskAudienceKinds.Person, UserA, claimedBy: "");
			await WriteAsync(async r => { foreach (var t in new[] { forA, claimedByA, forBClaimedByA, forB, shared, blankClaim }) await r.InsertAsync(t); });

			await WriteAsync(async r =>
			{
				async Task Expect(DepartmentTaskRowQuery query, params DepartmentTask[] expected)
				{
					var (items, total) = await r.QueryTasksAsync(77, query, 0, 50);
					total.Should().Be(expected.Length);
					items.Select(t => t.Title).Should().Equal(expected.Select(t => t.Title));
				}

				// The owner as the tile counts it: the claimer, else the Person audience (a blank claim is none), ids in any case.
				await Expect(new DepartmentTaskRowQuery { OwnerIn = new[] { UserA.ToUpperInvariant() } }, forA, claimedByA, forBClaimedByA, blankClaim);
				await Expect(new DepartmentTaskRowQuery { OwnerIn = new[] { UserB } }, forB);
				await Expect(new DepartmentTaskRowQuery { OwnerIn = new string[0] });
				(await r.QueryTasksAsync(77, new DepartmentTaskRowQuery { OwnerIn = new[] { UserA } }, 1, 2)).Items.Select(t => t.Title).Should().Equal(claimedByA.Title, forBClaimedByA.Title);
				// More owners than SQL Server binds as separate parameters.
				var many = Enumerable.Range(0, 2500).Select(_ => Guid.NewGuid().ToString("D")).Append(UserB.ToUpperInvariant()).ToList();
				await Expect(new DepartmentTaskRowQuery { OwnerIn = many }, forB);
				(await r.TaskOwnerCountsAsync(77, new DepartmentTaskRowQuery { OwnerIn = many })).Sum(o => o.Count).Should().Be(1);
			});
		}

		[Test]
		public async Task Pr596Round2_the_completion_window_applies_before_the_count_and_the_page()
		{
			DepartmentTask Done(int created, int? completedMinute)
			{
				var task = NewTask(77, DepartmentTaskStates.Done, created, created);
				task.CompletedOn = completedMinute.HasValue ? At(completedMinute.Value) : null;
				return task;
			}
			var early = Done(1, 5); var start = Done(2, 10); var inside = Done(3, 20); var end = Done(4, 30); var never = Done(5, null);
			await WriteAsync(async r => { foreach (var t in new[] { early, start, inside, end, never }) await r.InsertAsync(t); });

			await WriteAsync(async r =>
			{
				async Task Expect(DepartmentTaskRowQuery query, params DepartmentTask[] expected)
				{
					query.States = new[] { (int)DepartmentTaskStates.Done };
					var (items, total) = await r.QueryTasksAsync(77, query, 0, 50);
					total.Should().Be(expected.Length);
					items.Select(t => t.Title).Should().BeEquivalentTo(expected.Select(t => t.Title));
				}

				// [From, Before): the start is in, the end is out, and a task never completed matches neither bound.
				await Expect(new DepartmentTaskRowQuery { CompletedFrom = At(10), CompletedBefore = At(30) }, start, inside);
				await Expect(new DepartmentTaskRowQuery { CompletedFrom = At(20) }, inside, end);
				await Expect(new DepartmentTaskRowQuery { CompletedBefore = At(10) }, early);
				(await r.QueryTasksAsync(77, new DepartmentTaskRowQuery { States = new[] { (int)DepartmentTaskStates.Done }, CompletedFrom = At(0) }, 0, 2)).Total.Should().Be(4);
			});
		}

		[Test]
		public async Task Pr596Round2_a_list_read_takes_the_callers_cancellation()
		{
			await WriteAsync(r => r.InsertAsync(NewTask(77, DepartmentTaskStates.Open, 10, 1)));
			await WriteAsync(async r =>
			{
				Resgrid.Model.Repositories.IWorkforceRowRepository store = r;
				(await store.ListAsync<DepartmentTask>(77, null, 0, 10, false, CancellationToken.None)).Should().ContainSingle();
				using var cancelled = new CancellationTokenSource();
				cancelled.Cancel();
				await FluentActions.Awaiting(() => store.ListAsync<DepartmentTask>(77, null, 0, 10, false, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
			});
		}

		[Test]
		public async Task Pr596_due_tasks_page_by_their_key_and_the_timeline_reads_its_newest_page()
		{
			var first = NewTask(77, DepartmentTaskStates.Open, 10, 1);
			var tie = NewTask(77, DepartmentTaskStates.Blocked, 10, 2);
			var later = NewTask(77, DepartmentTaskStates.InProgress, 20, 3);
			await WriteAsync(async r =>
			{
				foreach (var t in new[] { first, tie, later }) await r.InsertAsync(t);
				for (var minute = 0; minute < 5; minute++) await r.InsertAsync(NewEvent(77, first.Id, DepartmentTaskEventKinds.Commented, 0, minute, "note " + minute));
			});
			await WriteAsync(async r =>
			{
				var all = await r.DueTasksPageAsync(77, At(100), null, null, 10);
				all.Should().HaveCount(3);
				var pages = new System.Collections.Generic.List<string>();
				DateTime? afterDueOn = null; string afterId = null;
				for (var guard = 0; guard < 5; guard++)
				{
					var page = await r.DueTasksPageAsync(77, At(100), afterDueOn, afterId, 1);
					if (page.Count == 0) break;
					pages.Add(page[0].Id); afterDueOn = page[0].DueOn; afterId = page[0].Id;
				}
				pages.Should().Equal(all.Select(t => t.Id), "keyset pages walk the same (DueOn, Id) order without a gap or a repeat");

				var newest = await r.EventsForTaskAsync(77, first.Id, 2);
				newest.Select(e => e.Content).Should().Equal("{\"Note\":\"note 3\"}", "{\"Note\":\"note 4\"}");
			});
		}

		[Test]
		public async Task Task_numbers_continue_per_department_and_year_and_never_repeat()
		{
			await WriteAsync(async r => (await r.NextTaskNumberAsync(77, 2026)).Should().Be(1));
			await WriteAsync(async r =>
			{
				foreach (var sequence in new[] { 1, 2, 7 })
					await r.InsertAsync(NewTask(77, DepartmentTaskStates.Open, null, sequence, sequence: sequence));
				await r.InsertAsync(NewTask(77, DepartmentTaskStates.Open, null, 9, year: 2025, sequence: 40));
			});
			await WriteAsync(r => r.InsertAsync(NewTask(88, DepartmentTaskStates.Open, null, 10, sequence: 100)), 88);
			await WriteAsync(async r =>
			{
				(await r.NextTaskNumberAsync(77, 2026)).Should().Be(8);
				(await r.NextTaskNumberAsync(77, 2025)).Should().Be(41);
				(await r.NextTaskNumberAsync(77, 2027)).Should().Be(1);
				(await r.NextTaskNumberAsync(88, 2026)).Should().Be(101);
			});
			await FluentActions.Awaiting(() => WriteAsync(r => r.InsertAsync(NewTask(77, DepartmentTaskStates.Open, null, 11, sequence: 7))))
				.Should().ThrowAsync<DbException>("a task number is unique in the department's year");
		}

		[Test]
		public async Task A_recurrence_occurrence_makes_one_task_and_unrecurring_tasks_are_unconstrained()
		{
			var recurrence = Guid.NewGuid().ToString("D");
			DepartmentTask Occurrence(string key, int minute)
			{
				var task = NewTask(77, DepartmentTaskStates.Open, minute, minute);
				task.SourceKind = (int)DepartmentTaskSourceKinds.Recurrence; task.RecurrenceId = recurrence; task.OccurrenceKey = key;
				return task;
			}
			await WriteAsync(async r =>
			{
				await r.InsertAsync(Occurrence("2026-11-28", 1));
				await r.InsertAsync(Occurrence("2026-11-29", 2));
				await r.InsertAsync(NewTask(77, DepartmentTaskStates.Open, null, 3));
				await r.InsertAsync(NewTask(77, DepartmentTaskStates.Open, null, 4));
			});
			await FluentActions.Awaiting(() => WriteAsync(r => r.InsertAsync(Occurrence("2026-11-28", 5)))).Should().ThrowAsync<DbException>();
			(await CountAsync("DepartmentTasks", 77)).Should().Be(4);
		}

		[Test]
		public async Task The_timeline_reads_oldest_first_and_sent_steps_list_each_reminder_and_rung_once()
		{
			var first = NewTask(77, DepartmentTaskStates.Open, 10, 1);
			var second = NewTask(77, DepartmentTaskStates.Open, 10, 2);
			var elsewhere = NewTask(88, DepartmentTaskStates.Open, 10, 3);
			await WriteAsync(async r =>
			{
				await r.InsertAsync(first); await r.InsertAsync(second);
				await r.InsertAsync(NewEvent(77, first.Id, DepartmentTaskEventKinds.Commented, 0, 5, "check the coupling"));
				await r.InsertAsync(NewEvent(77, first.Id, DepartmentTaskEventKinds.Created, 0, 1));
				await r.InsertAsync(NewEvent(77, first.Id, DepartmentTaskEventKinds.ReminderSent, (int)DepartmentTaskReminderSteps.DueSoon, 2));
				await r.InsertAsync(NewEvent(77, first.Id, DepartmentTaskEventKinds.ReminderSent, (int)DepartmentTaskReminderSteps.Due, 3));
				await r.InsertAsync(NewEvent(77, first.Id, DepartmentTaskEventKinds.Escalated, 1, 4));
				await r.InsertAsync(NewEvent(77, second.Id, DepartmentTaskEventKinds.ReminderSent, (int)DepartmentTaskReminderSteps.DueSoon, 6));
				await r.InsertAsync(NewEvent(77, second.Id, DepartmentTaskEventKinds.ReminderSent, (int)DepartmentTaskReminderSteps.DueSoon, 7));
			});
			await WriteAsync(async r =>
			{
				await r.InsertAsync(elsewhere);
				await r.InsertAsync(NewEvent(88, elsewhere.Id, DepartmentTaskEventKinds.ReminderSent, (int)DepartmentTaskReminderSteps.Overdue, 8));
			}, 88);
			await WriteAsync(async r =>
			{
				var timeline = await r.EventsForTaskAsync(77, first.Id);
				timeline.Select(x => (DepartmentTaskEventKinds)x.Kind).Should().Equal(DepartmentTaskEventKinds.Created, DepartmentTaskEventKinds.ReminderSent,
					DepartmentTaskEventKinds.ReminderSent, DepartmentTaskEventKinds.Escalated, DepartmentTaskEventKinds.Commented);
				timeline.Last().Content.Should().Contain("check the coupling");
				(await r.EventsForTaskAsync(77, first.Id, 2)).Should().HaveCount(2);
				(await r.EventsForTaskAsync(88, first.Id)).Should().BeEmpty("another department never reads the timeline");
				(await r.SentStepsAsync(77, new[] { first.Id, second.Id, elsewhere.Id })).Should().BeEquivalentTo(new[]
				{
					(first.Id, (int)DepartmentTaskEventKinds.ReminderSent, 1), (first.Id, (int)DepartmentTaskEventKinds.ReminderSent, 2),
					(first.Id, (int)DepartmentTaskEventKinds.Escalated, 1), (second.Id, (int)DepartmentTaskEventKinds.ReminderSent, 1)
				});
				(await r.SentStepsAsync(77, Array.Empty<string>())).Should().BeEmpty();
			});
		}

		[Test]
		public async Task The_last_notified_state_is_set_once_per_transition_and_the_gate_save_never_clears_it()
		{
			var states = States();
			(await states.TrySetLastNotifiedStateAsync(4201, null, 1)).Should().BeFalse("no state row yet");
			await states.SaveForDepartmentAsync(new WorkforceProAddonState { DepartmentId = 4201, Packs = 2, UpdatedOn = At(0) });
			await states.SaveForDepartmentAsync(new WorkforceProAddonState { DepartmentId = 4202, Packs = 1, UpdatedOn = At(0) });
			(await states.GetForDepartmentAsync(4201)).LastNotifiedState.Should().BeNull();

			(await states.TrySetLastNotifiedStateAsync(4201, null, 1)).Should().BeTrue("the first sweep records the state");
			(await states.TrySetLastNotifiedStateAsync(4201, null, 2)).Should().BeFalse("another sweep already recorded it");
			(await states.TrySetLastNotifiedStateAsync(4201, 2, 3)).Should().BeFalse("the stored state is 1");
			(await states.TrySetLastNotifiedStateAsync(4201, 1, 2)).Should().BeTrue();
			(await states.GetForDepartmentAsync(4201)).LastNotifiedState.Should().Be(2);
			(await states.GetForDepartmentAsync(4202)).LastNotifiedState.Should().BeNull("only that department's row changed");

			var row = await states.GetForDepartmentAsync(4201);
			row.Packs = 3; row.LastNotifiedState = null; row.UpdatedOn = At(10);
			await states.SaveForDepartmentAsync(row);
			var saved = await states.GetForDepartmentAsync(4201);
			saved.Packs.Should().Be(3); saved.LastNotifiedState.Should().Be(2, "only the compare-and-set writes it");

			(await states.DepartmentIdsAsync(0)).Should().Equal(4201, 4202);
			(await states.DepartmentIdsAsync(4201)).Should().Equal(4202);
			(await states.DepartmentIdsAsync(0, 1)).Should().Equal(4201);
		}

		[Test]
		public async Task Department_cleanup_removes_the_task_tables_for_that_department_only()
		{
			foreach (var department in new[] { 77, 88 })
			{
				var task = NewTask(department, DepartmentTaskStates.Open, 10, 1);
				await WriteAsync(async r =>
				{
					await r.InsertAsync(new DepartmentTaskCategory { Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(0), Name = "Maintenance", UpdatedOn = At(0) });
					await r.InsertAsync(task);
					await r.InsertAsync(NewEvent(department, task.Id, DepartmentTaskEventKinds.Created, 0, 1));
				}, department);
			}
			await using (var db = Connect(_connection))
			{
				await db.OpenAsync();
				await using var transaction = await db.BeginTransactionAsync();
				await UnlinkedDepartmentCleanup.DeleteWithinTransactionAsync(db, transaction, 77, _type);
				await transaction.CommitAsync();
			}
			// The task tables (M0428); the review tables of M0429 are checked by ChecklistReviewsDatabaseTests.
			foreach (var table in new[] { "DepartmentTaskCategories", "DepartmentTasks", "DepartmentTaskEvents" })
			{
				(await CountAsync(table, 77)).Should().Be(0, table);
				(await CountAsync(table, 88)).Should().Be(1, table);
			}
		}

		[Test]
		public async Task The_migration_reruns_as_a_no_op_rolls_back_and_applies_again()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			runner.Up(Tasks());
			await using (var db = Connect(_connection))
				(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Workforce.Tasks'")).Should().Be(1);

			runner.Down(Tasks());
			await using (var db = Connect(_connection))
			{
				var tables = IsPostgres
					? "SELECT COUNT(1) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('departmenttaskcategories', 'departmenttasks', 'departmenttaskevents')"
					: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME IN ('DepartmentTaskCategories', 'DepartmentTasks', 'DepartmentTaskEvents')";
				(await db.ExecuteScalarAsync<int>(tables)).Should().Be(0);
				var column = IsPostgres
					? "SELECT COUNT(1) FROM information_schema.columns WHERE table_name = 'workforceproaddonstates' AND column_name = 'lastnotifiedstate'"
					: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'WorkforceProAddonStates' AND COLUMN_NAME = 'LastNotifiedState'";
				(await db.ExecuteScalarAsync<int>(column)).Should().Be(0);
				(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Workforce.Tasks'")).Should().Be(0);
			}

			runner.Up(Tasks());
			runner.Up(RequestIds()); // DepartmentTask.RequestId (M0433) is a column the repository writes
			runner.Up(RequestSourceRefs()); // and DepartmentTask.RequestSourceRef (M0434)
			await WriteAsync(r => r.InsertAsync(NewTask(77, DepartmentTaskStates.Open, 10, 1)));
			(await CountAsync("DepartmentTasks", 77)).Should().Be(1);
		}
	}

	/// <summary>The M0428 pair agrees with the model without a database.</summary>
	[TestFixture]
	public class DepartmentTasksMigrationContractTests
	{
		[Test]
		public void Both_dialects_take_the_same_number_and_seed_the_tasks_flag()
		{
			M0428_AddDepartmentTasks.FlagKey.Should().Be(FeatureFlagKeys.WorkforceTasks).And.Be(M0428_AddDepartmentTasksPg.FlagKey);
			((MigrationAttribute)Attribute.GetCustomAttribute(typeof(M0428_AddDepartmentTasks), typeof(MigrationAttribute))).Version.Should().Be(428);
			((MigrationAttribute)Attribute.GetCustomAttribute(typeof(M0428_AddDepartmentTasksPg), typeof(MigrationAttribute))).Version.Should().Be(428);
		}
	}
}
