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
using Resgrid.Model;
using Resgrid.Model.Approvals;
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
	/// Real-database proof for the Shifts SM4 time-off repositories (PR #599 review fixes) on both engines: the sweep pages by id and only
	/// selects pending rows it can act on (an escalating policy, or a chain request the chain already decided); end early only shortens;
	/// the document flag follows the files in one statement; per-shift-day places are released by shift day; a request holds at most one
	/// place a date; default types seed once under the department lock; and the M0442 rollback removes the time-off leave periods and the
	/// flag's dependent rows while keeping manual leave. The tables M0442 reads but does not own are stand-ins. Set
	/// RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class TimeOffRepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "time_off_repos_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 7, 4, 14, 0, 0, DateTimeKind.Utc);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private (IConnectionProvider Connections, SqlConfiguration Configuration, IUnitOfWork UnitOfWork, QueryFactory Queries) Parts()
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
			return (connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private TimeOffRequestsRepository Requests()
		{
			var p = Parts();
			return new TimeOffRequestsRepository(p.Connections, p.Configuration, p.UnitOfWork, p.Queries);
		}

		private TimeOffSlotClaimsRepository Slots()
		{
			var p = Parts();
			return new TimeOffSlotClaimsRepository(p.Connections, p.Configuration, p.UnitOfWork, p.Queries);
		}

		private TimeOffTypesRepository Types()
		{
			var p = Parts();
			return new TimeOffTypesRepository(p.Connections, p.Configuration, p.UnitOfWork, p.Queries);
		}

		private TimeOffRequestFilesRepository Files()
		{
			var p = Parts();
			return new TimeOffRequestFilesRepository(p.Connections, p.Configuration, p.UnitOfWork, p.Queries);
		}

		// M0459 (SM3 leftovers) adds TimeOffRequests.Source and M0460 (SM8 bids) TimeOffRequests.SourceKey, which the request entity writes.
		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0442_AddTimeOffPg(), new M0459_AddSeatOverridesAndReliefTimeOffPg(), new M0460_AddShiftBidsPg() }
			: new IMigration[] { new M0442_AddTimeOff(), new M0459_AddSeatOverridesAndReliefTimeOff(), new M0460_AddShiftBids() };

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

				// Stand-ins for the tables M0442 and the time-off queries read but do not own (only the columns they use).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Table("Departments")} ({Table("DepartmentId")} int PRIMARY KEY)");
				await setup.ExecuteAsync($"INSERT INTO {Table("Departments")} ({Table("DepartmentId")}) VALUES ({DepartmentId}), ({OtherDepartmentId})");
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Table("FeatureFlagId")} {identity}, {Table("FlagKey")} {text} NOT NULL, {Table("Name")} {text} NOT NULL, " +
					$"{Table("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Table("Category")} {text} NULL, {Table("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Table(dependent)} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlagPrerequisites")} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL, {Table("RequiredFeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("MemberLeavePeriods")} ({Table("MemberLeavePeriodId")} {identity}, {Table("DepartmentId")} int NOT NULL, " +
					$"{Table("Source")} int NOT NULL, {Table("TimeOffRequestId")} int NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ApprovalRequests")} ({Table("ApprovalRequestId")} int PRIMARY KEY, {Table("DepartmentId")} int NOT NULL, {Table("Status")} int NOT NULL)");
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

		[SetUp]
		public async Task Empty_the_tables()
		{
			await using var database = Connect(_connection);
			foreach (var table in new[] { "TimeOffSlotClaims", "TimeOffRequestFiles", "TimeOffRequests", "TimeOffPolicies", "TimeOffTypes", "ApprovalRequests", "MemberLeavePeriods" })
				await database.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private async Task<TimeOffRequest> RequestAsync(int state, int mode = (int)TimeOffApprovalModes.Supervisors, int departmentId = DepartmentId, DateTime? starts = null,
			int? approvalRequestId = null, DateTime? leaveApplied = null, DateTime? submitted = null)
		{
			var start = starts ?? Now.AddDays(3);
			return await Requests().InsertAsync(new TimeOffRequest
			{
				DepartmentId = departmentId, UserId = "member-1", TimeOffTypeId = 1, StartsOnUtc = start, EndsOnUtc = start.AddDays(2), Hours = 48m, ShiftDays = 2,
				State = state, ApprovalMode = mode, ApprovalRequestId = approvalRequestId, LeaveStaffingAppliedOn = leaveApplied, SubmittedOn = submitted ?? Now.AddDays(-1),
				SubmittedByUserId = "member-1", UpdatedOn = Now.AddDays(-1)
			}, CancellationToken.None);
		}

		private async Task PolicyAsync(int departmentId, int? escalateAfterHours, int? departmentGroupId = null)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(
				$"INSERT INTO {Table("TimeOffPolicies")} ({Table("DepartmentId")}, {Table("DepartmentGroupId")}, {Table("ApprovalMode")}, {Table("GroupAdminsApprove")}, {Table("EscalateAfterHours")}, {Table("CreatedOn")}) " +
				"VALUES (@DepartmentId, @GroupId, 0, @Yes, @Hours, @Now)", new { DepartmentId = departmentId, GroupId = departmentGroupId, Yes = true, Hours = escalateAfterHours, Now });
		}

		private async Task ApprovalAsync(int approvalRequestId, ApprovalRequestStatuses status)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync($"INSERT INTO {Table("ApprovalRequests")} ({Table("ApprovalRequestId")}, {Table("DepartmentId")}, {Table("Status")}) VALUES (@Id, @DepartmentId, @Status)",
				new { Id = approvalRequestId, DepartmentId, Status = (int)status });
		}

		[Test]
		public async Task The_sweep_selects_only_pending_rows_it_can_act_on_and_pages_by_id()
		{
			await PolicyAsync(DepartmentId, 4);
			await PolicyAsync(OtherDepartmentId, null);
			var escalates = await RequestAsync((int)TimeOffRequestStates.Pending);
			await RequestAsync((int)TimeOffRequestStates.Pending, submitted: Now.AddHours(-2)); // the 4-hour policy has not come due
			await RequestAsync((int)TimeOffRequestStates.Pending, departmentId: OtherDepartmentId); // no escalating policy: never acted on
			await ApprovalAsync(500, ApprovalRequestStatuses.Approved);
			await ApprovalAsync(501, ApprovalRequestStatuses.Pending);
			var chainDecided = await RequestAsync((int)TimeOffRequestStates.Pending, (int)TimeOffApprovalModes.ApprovalChain, approvalRequestId: 500);
			await RequestAsync((int)TimeOffRequestStates.Pending, (int)TimeOffApprovalModes.ApprovalChain, approvalRequestId: 501); // the chain is still deciding
			var started = await RequestAsync((int)TimeOffRequestStates.Approved, starts: Now.AddHours(-2));

			var all = await Requests().GetSweepCandidatesAsync(Now, TimeSpan.FromDays(14), 50);
			all.Select(r => r.TimeOffRequestId).Should().Equal(escalates.TimeOffRequestId, chainDecided.TimeOffRequestId, started.TimeOffRequestId);

			var first = await Requests().GetSweepCandidatesAsync(Now, TimeSpan.FromDays(14), 2);
			first.Select(r => r.TimeOffRequestId).Should().Equal(escalates.TimeOffRequestId, chainDecided.TimeOffRequestId);
			var next = await Requests().GetSweepCandidatesAsync(Now, TimeSpan.FromDays(14), 2, first.Max(r => r.TimeOffRequestId));
			next.Select(r => r.TimeOffRequestId).Should().Equal(started.TimeOffRequestId);
		}

		[Test]
		public async Task A_department_without_a_default_policy_escalates_on_the_built_in_hours()
		{
			// Department 9 saved a policy for one group only (one that never escalates): every other member falls back to TimeOffPolicy.BuiltIn
			// (48 hours), so the group policy must not hide them. Department 10 saved no policy at all. Department 8's default never escalates.
			await PolicyAsync(9, null, departmentGroupId: 30);
			await PolicyAsync(OtherDepartmentId, null);
			var due = await RequestAsync((int)TimeOffRequestStates.Pending, departmentId: 9, submitted: Now.AddDays(-3));
			await RequestAsync((int)TimeOffRequestStates.Pending, departmentId: 9, submitted: Now.AddDays(-1)); // 24 hours: the built-in 48 have not passed
			var noPolicy = await RequestAsync((int)TimeOffRequestStates.Pending, departmentId: 10, submitted: Now.AddDays(-3));
			await RequestAsync((int)TimeOffRequestStates.Pending, departmentId: OtherDepartmentId, submitted: Now.AddDays(-3)); // its default governs: never escalates

			var all = await Requests().GetSweepCandidatesAsync(Now, TimeSpan.FromDays(14), 50);
			all.Select(r => r.TimeOffRequestId).Should().Equal(due.TimeOffRequestId, noPolicy.TimeOffRequestId);
		}

		[Test]
		public async Task End_early_only_shortens_and_an_escalation_is_taken_back_only_as_stamped()
		{
			var request = await RequestAsync((int)TimeOffRequestStates.Approved, starts: Now.AddHours(-2));
			var repository = Requests();

			(await repository.SetApprovedEndAsync(DepartmentId, request.TimeOffRequestId, Now.AddHours(1), 3m, 1, Now)).Should().BeTrue();
			(await repository.SetApprovedEndAsync(DepartmentId, request.TimeOffRequestId, Now.AddHours(5), 7m, 1, Now)).Should().BeFalse("a stale end early cannot lengthen it again");
			(await repository.GetForDepartmentAsync(DepartmentId, request.TimeOffRequestId)).EndsOnUtc.Should().Be(Now.AddHours(1));

			var pending = await RequestAsync((int)TimeOffRequestStates.Pending);
			(await repository.MarkEscalatedAsync(DepartmentId, pending.TimeOffRequestId, Now)).Should().BeTrue();
			(await repository.ClearEscalatedAsync(DepartmentId, pending.TimeOffRequestId, Now.AddMinutes(1))).Should().BeFalse("another pass's stamp is not taken back");
			(await repository.ClearEscalatedAsync(DepartmentId, pending.TimeOffRequestId, Now)).Should().BeTrue();
			(await repository.GetForDepartmentAsync(DepartmentId, pending.TimeOffRequestId)).EscalatedOn.Should().BeNull();
		}

		[Test]
		public async Task A_request_keeps_its_source_and_a_member_request_defaults_to_member()
		{
			var member = await RequestAsync((int)TimeOffRequestStates.Pending);
			var relief = await Requests().InsertAsync(new TimeOffRequest
			{
				DepartmentId = DepartmentId, UserId = "member-1", TimeOffTypeId = 1, StartsOnUtc = Now.AddDays(5), EndsOnUtc = Now.AddDays(6), Hours = 24m, ShiftDays = 1,
				State = (int)TimeOffRequestStates.Approved, Source = (int)TimeOffRequestSources.Relief, ApprovalMode = (int)TimeOffApprovalModes.Supervisors,
				SubmittedOn = Now, SubmittedByUserId = "admin", DecidedOn = Now, DecidedByUserId = "admin", UpdatedOn = Now
			}, CancellationToken.None);

			(await Requests().GetForDepartmentAsync(DepartmentId, member.TimeOffRequestId)).Source.Should().Be((int)TimeOffRequestSources.Member);
			var read = await Requests().GetForDepartmentAsync(DepartmentId, relief.TimeOffRequestId);
			read.Source.Should().Be((int)TimeOffRequestSources.Relief);
			read.IsRelief.Should().BeTrue();

			// A row written without the column (an older writer) reads as a member request.
			await using var database = Connect(_connection);
			var id = await database.ExecuteScalarAsync<int>(
				$"INSERT INTO {Table("TimeOffRequests")} ({Table("DepartmentId")}, {Table("UserId")}, {Table("TimeOffTypeId")}, {Table("StartsOnUtc")}, {Table("EndsOnUtc")}, " +
				$"{Table("IsPartial")}, {Table("Hours")}, {Table("ShiftDays")}, {Table("State")}, {Table("ApprovalMode")}, {Table("SubmittedOn")}, {Table("SubmittedByUserId")}, " +
				$"{Table("UpdatedOn")}, {Table("HasDocument")}) VALUES (@DepartmentId, 'member-2', 1, @Now, @Now, @No, 0, 0, 0, 0, @Now, 'member-2', @Now, @No)" +
				(IsPostgres ? $" RETURNING {Table("TimeOffRequestId")}" : "; SELECT CAST(SCOPE_IDENTITY() AS int)"), new { DepartmentId, Now, No = false });
			(await Requests().GetForDepartmentAsync(DepartmentId, id)).Source.Should().Be((int)TimeOffRequestSources.Member);
		}

		private async Task FileAsync(int timeOffRequestId, string content)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(
				$"INSERT INTO {Table("TimeOffRequestFiles")} ({Table("DepartmentId")}, {Table("TimeOffRequestId")}, {Table("FileName")}, {Table("ContentType")}, {Table("Size")}, " +
				$"{Table("Content")}, {Table("IsProtected")}, {Table("ProtectedCatalogVersion")}, {Table("UploadedByUserId")}, {Table("UploadedOn")}) " +
				"VALUES (@DepartmentId, @Id, 'a.pdf', 'application/pdf', 3, @Content, @No, 0, 'member-1', @Now)",
				new { DepartmentId, Id = timeOffRequestId, Content = content, No = false, Now });
		}

		[Test]
		public async Task The_document_flag_follows_the_files_the_request_has()
		{
			var request = await RequestAsync((int)TimeOffRequestStates.Pending);
			var repository = Requests();

			// An upload in flight (its row before its content is stored) is not a document yet.
			await FileAsync(request.TimeOffRequestId, null);
			await repository.RefreshHasDocumentAsync(DepartmentId, request.TimeOffRequestId, Now);
			(await repository.GetForDepartmentAsync(DepartmentId, request.TimeOffRequestId)).HasDocument.Should().BeFalse();
			(await Files().HasCompletedFileAsync(DepartmentId, request.TimeOffRequestId)).Should().BeFalse();

			await FileAsync(request.TimeOffRequestId, "AAEC");
			(await repository.RefreshHasDocumentAsync(DepartmentId, request.TimeOffRequestId, Now)).Should().BeTrue();
			(await repository.GetForDepartmentAsync(DepartmentId, request.TimeOffRequestId)).HasDocument.Should().BeTrue();
			(await Files().HasCompletedFileAsync(DepartmentId, request.TimeOffRequestId)).Should().BeTrue();

			await using (var database = Connect(_connection))
				await database.ExecuteAsync($"DELETE FROM {Table("TimeOffRequestFiles")}");
			await repository.RefreshHasDocumentAsync(DepartmentId, request.TimeOffRequestId, Now);
			(await repository.GetForDepartmentAsync(DepartmentId, request.TimeOffRequestId)).HasDocument.Should().BeFalse();
		}

		[Test]
		public async Task Places_are_held_once_a_date_and_released_by_shift_day()
		{
			var slots = Slots();
			var day = new DateTime(2026, 7, 6);
			(await slots.TryClaimAsync(DepartmentId, 1, TimeOffRules.ShiftDayScope(40, 5), day, 1, Now)).Should().BeTrue();
			(await slots.TryClaimAsync(DepartmentId, 1, TimeOffRules.ShiftDayScope(40, 5), day, 1, Now)).Should().BeTrue("the request already holds the place");
			(await slots.TryClaimAsync(DepartmentId, 2, TimeOffRules.ShiftDayScope(40, 5), day, 1, Now)).Should().BeFalse("the only place is taken");
			(await slots.TryClaimAsync(DepartmentId, 1, TimeOffRules.ShiftDayScope(41, 5), day, 1, Now)).Should().BeTrue();
			(await slots.TryClaimAsync(DepartmentId, 1, TimeOffRules.ShiftDayScope(400, 0), day, 1, Now)).Should().BeTrue();
			(await slots.TryClaimAsync(DepartmentId, 1, TimeOffRules.DayScope(5), day, 2, Now)).Should().BeTrue();

			(await slots.ReleaseShiftDaysAsync(DepartmentId, 1, new[] { 40 })).Should().Be(1, "only shift day 40, not 400 nor the day's place");
			(await slots.CountAsync(DepartmentId, TimeOffRules.ShiftDayScope(40, 5), day, day)).Should().BeEmpty();
			(await slots.CountAsync(DepartmentId, TimeOffRules.ShiftDayScope(400, 0), day, day)).Should().ContainKey(day);
			(await slots.CountAsync(DepartmentId, TimeOffRules.DayScope(5), day, day)).Should().ContainKey(day);
			(await slots.GetForRequestAsync(DepartmentId, 1)).Select(c => c.ScopeKey).Should().BeEquivalentTo(
				new[] { TimeOffRules.ShiftDayScope(41, 5), TimeOffRules.ShiftDayScope(400, 0), TimeOffRules.DayScope(5) });
		}

		[Test]
		public async Task Only_a_pending_request_is_locked_for_a_document_change()
		{
			var pending = await RequestAsync((int)TimeOffRequestStates.Pending);
			var approved = await RequestAsync((int)TimeOffRequestStates.Approved);

			(await Requests().LockPendingAsync(DepartmentId, pending.TimeOffRequestId, Now)).Should().BeTrue();
			(await Requests().LockPendingAsync(DepartmentId, approved.TimeOffRequestId, Now)).Should().BeFalse("an approval already took it");
		}

		[Test]
		public async Task A_type_edit_and_an_archive_write_only_their_own_columns()
		{
			var type = await Types().InsertAsync(new TimeOffType
			{
				DepartmentId = DepartmentId, Name = "Vacation", Code = "VAC", RequiresApproval = true, PayCodeId = "pc-1", AccrualBankTypeId = "bank-1", CreatedOn = Now, CreatedByUserId = "admin"
			}, CancellationToken.None);

			// An archive saved after an edit read the type: the edit does not restore it, and neither writes the pay code or the bank.
			(await Types().SetArchivedAsync(DepartmentId, type.TimeOffTypeId, true, "admin", Now)).Should().BeTrue();
			var edit = new TimeOffType
			{
				TimeOffTypeId = type.TimeOffTypeId, DepartmentId = DepartmentId, Name = "Annual leave", Code = "AL", RequiresApproval = false, StaffingLevel = 3,
				IsArchived = false, PayCodeId = null, AccrualBankTypeId = null, UpdatedOn = Now, UpdatedByUserId = "editor"
			};
			(await Types().UpdateEditableAsync(edit)).Should().BeTrue();

			var stored = (await Types().GetForDepartmentAsync(DepartmentId)).Single(t => t.TimeOffTypeId == type.TimeOffTypeId);
			stored.Name.Should().Be("Annual leave");
			stored.StaffingLevel.Should().Be(3);
			stored.IsArchived.Should().BeTrue();
			stored.PayCodeId.Should().Be("pc-1");
			stored.AccrualBankTypeId.Should().Be("bank-1");
			stored.UpdatedByUserId.Should().Be("editor");
		}

		[Test]
		public async Task Default_types_are_seeded_once()
		{
			List<TimeOffType> Seeds() => new[] { "Vacation", "Sick", "Personal" }.Select((name, i) => new TimeOffType
			{
				Name = name, Code = name.Substring(0, 3).ToUpperInvariant(), Category = i, RequiresApproval = true, SortOrder = i, CreatedOn = Now, CreatedByUserId = "admin"
			}).ToList();

			var seeded = await Task.WhenAll(Types().InsertDefaultsIfEmptyAsync(DepartmentId, Seeds()), Types().InsertDefaultsIfEmptyAsync(DepartmentId, Seeds()));

			seeded.Sum(s => s.Count).Should().Be(3, "two first visits at once seed one set");
			(await Types().GetForDepartmentAsync(DepartmentId)).Should().HaveCount(3);
			(await Types().InsertDefaultsIfEmptyAsync(DepartmentId, Seeds())).Should().BeEmpty();
		}

		[Test]
		public async Task Rolling_back_M0442_removes_the_time_off_leave_and_the_flags_dependents_but_keeps_manual_leave()
		{
			await using (var database = Connect(_connection))
			{
				var flagId = await database.ExecuteScalarAsync<int>($"SELECT {Table("FeatureFlagId")} FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.TimeOff'");
				var otherFlag = await database.ExecuteScalarAsync<int>(
					$"INSERT INTO {Table("FeatureFlags")} ({Table("FlagKey")}, {Table("Name")}, {Table("IsEnabledGlobally")}) VALUES ('Other.Flag', 'Other', @Yes)" +
					(IsPostgres ? $" RETURNING {Table("FeatureFlagId")}" : "; SELECT CAST(SCOPE_IDENTITY() AS int)"), new { Yes = true });
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await database.ExecuteAsync($"INSERT INTO {Table(dependent)} ({Table("FeatureFlagId")}) VALUES (@A), (@B)", new { A = flagId, B = otherFlag });
				await database.ExecuteAsync($"INSERT INTO {Table("FeatureFlagPrerequisites")} ({Table("FeatureFlagId")}, {Table("RequiredFeatureFlagId")}) VALUES (@A, @B), (@B, @A), (@B, @B)",
					new { A = flagId, B = otherFlag });
				await database.ExecuteAsync($"INSERT INTO {Table("MemberLeavePeriods")} ({Table("DepartmentId")}, {Table("Source")}, {Table("TimeOffRequestId")}) VALUES (7, 0, NULL), (7, 1, 55)");
			}

			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(0);

				await using var database = Connect(_connection);
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.TimeOff'")).Should().Be(0);
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table(dependent)}")).Should().Be(1, dependent + " keeps the other flag's row");
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlagPrerequisites")}")).Should().Be(1, "only the edge between other flags stays");
				(await database.QueryAsync<int>($"SELECT {Table("Source")} FROM {Table("MemberLeavePeriods")}")).Should().Equal(new[] { 0 }, "manual leave stays");
			}
			finally
			{
				runner.MigrateUp();
			}
		}
	}
}
