using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// The Workforce store double (<see cref="ShiftLogRows"/>) plus the M0461 unique index on ActivityCreditEntries (department, member, category,
	/// source reference). <see cref="BeforeEntryInsert"/> runs before an entry is stored, so a test can land a concurrent writer's copy first.
	/// </summary>
	public sealed class ActivityLedgerRows : IWorkforceRowRepository
	{
		public readonly ShiftLogRows Rows = new ShiftLogRows();
		public Func<ActivityCreditEntry, Task> BeforeEntryInsert;
		public int EntryInserts;

		public IEnumerable<T> Of<T>() where T : WorkforceRow => Rows.Of<T>();

		public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow => Rows.GetAsync<T>(departmentId, id);
		public Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow => Rows.GetManyAsync<T>(departmentId, ids);
		public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow =>
			Rows.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
		public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow => Rows.CountAsync<T>(departmentId, filter);

		public async Task InsertAsync<T>(T row) where T : WorkforceRow
		{
			if (row is ActivityCreditEntry entry)
			{
				if (BeforeEntryInsert != null) await BeforeEntryInsert(entry);
				if (entry.SourceRef != null && Rows.Of<ActivityCreditEntry>().Any(e => e.DepartmentId == entry.DepartmentId && Same(e.UserId, entry.UserId)
					    && Same(e.CategoryKey, entry.CategoryKey) && e.SourceRef == entry.SourceRef))
					throw new FakeUniqueViolation();
				// M0461's filtered unique index: one reversal per credit, whoever writes it.
				if (entry.ReversesEntryId != null && Rows.Of<ActivityCreditEntry>().Any(e => e.DepartmentId == entry.DepartmentId && e.ReversesEntryId == entry.ReversesEntryId))
					throw new FakeUniqueViolation();
				EntryInserts++;
			}
			await Rows.InsertAsync(row);
		}

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow => Rows.UpdateAsync(row, expectedRevision);
		public Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow => Rows.DeleteAsync<T>(departmentId, id);
		public Task LockDepartmentAsync(int departmentId) => Rows.LockDepartmentAsync(departmentId);

		public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states, IReadOnlyCollection<(int Kind, string Id)> audiences,
			string claimedBy, string createdBy, bool unclaimedOnly, string categoryId, DateTime? dueBefore, int skip, int take) =>
			Rows.QueryTasksAsync(departmentId, states, audiences, claimedBy, createdBy, unclaimedOnly, categoryId, dueBefore, skip, take);
		public Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000) => Rows.DueTasksAsync(departmentId, horizon, take);
		public Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Rows.DepartmentsWithDueTasksAsync(horizon, afterDepartmentId, take);
		public Task<int> NextTaskNumberAsync(int departmentId, int year) => Rows.NextTaskNumberAsync(departmentId, year);
		public Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000) => Rows.EventsForTaskAsync(departmentId, taskId, take);
		public Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds) => Rows.SentStepsAsync(departmentId, taskIds);
	}

	/// <summary>
	/// Shifts SM9 activity points service: the gate (pack off 404, not a member 403, members without Manage Activity Points see only their own
	/// points), manual credits and append-only reversals audited with ids only, the correction flow (request, approve, deny, withdraw), the
	/// idempotent call-response sync over the SM7 per-call activity, and the annual report.
	/// </summary>
	[TestFixture]
	public class ActivityPointsServiceTests
	{
		private const int Dept = 41;
		private const string Manager = "MGR";
		private const string Member = "M1";
		private const string Member2 = "M2";
		private const string Outsider = "OUT";

		private sealed class Clock : TimeProvider
		{
			public DateTime Utc = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Utc);
		}

		private Mock<IShiftPacksService> _packs;
		private Mock<IDepartmentsService> _departments;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IWorkforcePaySources> _paySources;
		private Mock<ICallsRepository> _calls;
		private ActivityLedgerRows _rows;
		private Clock _clock;
		private ActivityPointsProgram _program;
		private readonly List<AuditLog> _audits = new List<AuditLog>();
		private readonly List<Call> _departmentCalls = new List<Call>();
		private readonly List<WorkforceCallActivity> _activity = new List<WorkforceCallActivity>();

		[SetUp]
		public void SetUp()
		{
			_audits.Clear(); _departmentCalls.Clear(); _activity.Clear();
			_clock = new Clock();
			_rows = new ActivityLedgerRows();
			_program = ActivityPointsPresets.Build(ActivityPointsPresets.LosapStyle);
			_packs = new Mock<IShiftPacksService>();
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.ActivityPoints)).ReturnsAsync(true);
			_packs.Setup(p => p.GetAccessAsync(Dept, Manager)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, ActivityPoints = true, CanManageActivityPoints = true });
			foreach (var member in new[] { Member, Member2 })
				_packs.Setup(p => p.GetAccessAsync(Dept, member)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, ActivityPoints = true });
			_packs.Setup(p => p.GetAccessAsync(Dept, Outsider)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = false });
			_packs.Setup(p => p.GetSettingsAsync<ActivityPointsProgram>(Dept, ShiftPackKeys.ActivityPoints)).ReturnsAsync(() => (_program, _program == null ? 0 : 3));
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = Dept, UserId = Manager },
				new DepartmentMember { DepartmentId = Dept, UserId = Member },
				new DepartmentMember { DepartmentId = Dept, UserId = Member2 },
				new DepartmentMember { DepartmentId = Dept, UserId = "GONE", IsDeleted = true }
			});
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback<AuditLog, CancellationToken, bool>((log, _, _) => _audits.Add(log)).ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			_paySources = new Mock<IWorkforcePaySources>();
			_paySources.Setup(p => p.GetCallActivityAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime until) => _activity.Where(a => a.FirstOnUtc >= from && a.FirstOnUtc < until).ToList());
			_calls = new Mock<ICallsRepository>();
			_calls.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime until) => (IEnumerable<Call>)_departmentCalls.Where(c => c.LoggedOn >= from && c.LoggedOn <= until).ToList());
		}

		private ActivityPointsService Service() => new ActivityPointsService(_packs.Object, _rows, _departments.Object, Mock.Of<IUserProfileService>(), _audit.Object,
			_paySources.Object, Mock.Of<IActionLogsService>(), Mock.Of<ICustomStateService>(), _calls.Object, Mock.Of<ILearningRecordService>(), Mock.Of<ICalendarService>(),
			Mock.Of<IRosterService>(), Mock.Of<ICacheProvider>(), _clock);

		private static async Task<ShiftPackException> Refusal(Func<Task> call)
		{
			try { await call(); }
			catch (ShiftPackException ex) { return ex; }
			Assert.Fail("Expected a ShiftPackException.");
			return null;
		}

		private static ActivityManualCreditInput Credit(string user, string category = "drills", decimal quantity = 1m, int month = 3, string label = "Pump drill") =>
			new ActivityManualCreditInput { UserId = user, CategoryKey = category, OccurredOn = new DateTime(2026, month, 2), Quantity = quantity, Label = label };

		// ---------------------------------------------------------------- gate

		[Test]
		public async Task Everything_is_404_while_the_pack_is_off()
		{
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.ActivityPoints)).ReturnsAsync(false);
			var service = Service();

			(await service.GetContextAsync(Dept, Manager)).Enabled.Should().BeFalse();
			foreach (var call in new Func<Task>[]
			         {
				         () => service.GetReportAsync(Dept, Manager, 2026, false), () => service.GetCreditsAsync(Dept, Manager, 2026, null, null, 0, 50),
				         () => service.AddManualCreditAsync(Dept, Manager, Credit(Member)), () => service.SyncAsync(Dept, Manager, 2026),
				         () => service.SaveProgramAsync(Dept, Manager, _program, 3)
			         })
			{
				var refusal = await Refusal(call);
				refusal.StatusCode.Should().Be(404);
				refusal.Code.Should().Be("PackDisabled");
			}
			_rows.Rows.All.Should().BeEmpty();
		}

		[Test]
		public async Task A_caller_who_is_not_a_member_is_refused()
		{
			var refusal = await Refusal(() => Service().GetCreditsAsync(Dept, Outsider, 2026, null, null, 0, 50));

			refusal.StatusCode.Should().Be(403);
			refusal.Code.Should().Be("MembershipRequired");
			(await Service().GetContextAsync(Dept, Outsider)).Enabled.Should().BeFalse();
		}

		[Test]
		public async Task A_member_without_the_right_cannot_manage()
		{
			var service = Service();
			foreach (var call in new Func<Task>[]
			         {
				         () => service.AddManualCreditAsync(Dept, Member, Credit(Member)), () => service.SyncAsync(Dept, Member, 2026),
				         () => service.SaveProgramAsync(Dept, Member, _program, 3), () => service.ReverseEntryAsync(Dept, Member, "x"),
				         () => service.DecideCorrectionAsync(Dept, Member, "x", true, 1)
			         })
				(await Refusal(call)).Code.Should().Be("PermissionRequired");

			var context = await service.GetContextAsync(Dept, Member);
			context.Enabled.Should().BeTrue();
			context.CanManage.Should().BeFalse();
			context.CanSeeOwn.Should().BeTrue();
			context.CurrentYear.Should().Be(2026);
		}

		[Test]
		public async Task A_member_sees_only_their_own_credits_and_points()
		{
			var service = Service();
			await service.AddManualCreditAsync(Dept, Manager, Credit(Member, quantity: 2m));
			await service.AddManualCreditAsync(Dept, Manager, Credit(Member2, quantity: 5m));

			var page = await service.GetCreditsAsync(Dept, Member, 2026, Member2, null, 0, 50);
			page.Items.Should().ContainSingle().Which.Entry.UserId.Should().Be(Member);

			var report = await service.GetReportAsync(Dept, Member, 2026, sync: true);
			report.OwnOnly.Should().BeTrue();
			report.Members.Should().ContainSingle().Which.TotalPoints.Should().Be(2m);
			report.Sync.Should().BeNull("only a manager's report syncs");
		}

		[Test]
		public async Task Members_see_nothing_when_the_program_keeps_points_to_managers()
		{
			_program.MembersSeeOwnPoints = false;
			var service = Service();

			(await Refusal(() => service.GetReportAsync(Dept, Member, 2026, false))).Code.Should().Be("PermissionRequired");
			(await Refusal(() => service.GetCreditsAsync(Dept, Member, 2026, null, null, 0, 50))).Code.Should().Be("PermissionRequired");
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { CategoryKey = "drills", OccurredOn = new DateTime(2026, 3, 1), Quantity = 1, Reason = "r" })))
				.Code.Should().Be("PermissionRequired");
			(await service.GetContextAsync(Dept, Member)).CanSeeOwn.Should().BeFalse();
		}

		[Test]
		public async Task Saving_the_program_validates_it_first()
		{
			_packs.Setup(p => p.SaveSettingsAsync(Dept, Manager, ShiftPackKeys.ActivityPoints, It.IsAny<ActivityPointsProgram>(), 3, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(4);
			var service = Service();

			(await service.SaveProgramAsync(Dept, Manager, ActivityPointsPresets.Build(ActivityPointsPresets.LosapStyle), 3)).Should().Be(4);

			var bad = ActivityPointsPresets.Build(ActivityPointsPresets.Custom);
			bad.Categories[0].Unit = (int)ActivityCreditUnits.Hour;
			var refusal = await Refusal(() => service.SaveProgramAsync(Dept, Manager, bad, 3));
			refusal.Code.Should().Be("InvalidSettings");
			refusal.Errors.Should().Contain("CategoryUnitKind:calls");
		}

		// ---------------------------------------------------------------- manual credits and reversals

		[Test]
		public async Task A_manual_credit_is_written_and_audited_with_ids_only()
		{
			var entry = await Service().AddManualCreditAsync(Dept, Manager, Credit(Member, quantity: 1.234m, label: "Secretary at the annual meeting"), "10.0.0.1", "UA");

			entry.Quantity.Should().Be(1.23m);
			entry.SourceKind.Should().Be((int)ActivityCreditSourceKinds.Manual);
			entry.CreatedBy.Should().Be(Manager);
			_rows.Of<ActivityCreditEntry>().Should().ContainSingle();
			var audit = _audits.Should().ContainSingle().Which;
			audit.LogType.Should().Be((int)AuditLogTypes.ActivityPointsManualCredit);
			audit.ObjectId.Should().Be(entry.Id);
			audit.IpAddress.Should().Be("10.0.0.1");
			audit.Data.Should().Contain(entry.Id).And.Contain(Member).And.NotContain("Secretary", "the audit carries ids, never the label");
		}

		[Test]
		public async Task Manual_credits_are_refused_for_bad_input()
		{
			var service = Service();

			(await Refusal(() => service.AddManualCreditAsync(Dept, Manager, Credit(Outsider)))).Code.Should().Be("MemberNotFound");
			(await Refusal(() => service.AddManualCreditAsync(Dept, Manager, Credit("GONE")))).Code.Should().Be("MemberNotFound");
			(await Refusal(() => service.AddManualCreditAsync(Dept, Manager, Credit(Member, category: "nope")))).Code.Should().Be("CategoryNotFound");
			(await Refusal(() => service.AddManualCreditAsync(Dept, Manager, Credit(Member, quantity: 0m)))).Code.Should().Be("InvalidQuantity");
			(await Refusal(() => service.AddManualCreditAsync(Dept, Manager, Credit(Member, month: 7)))).Code.Should().Be("InvalidDate", "the credit would be in the future");
			_rows.Of<ActivityCreditEntry>().Should().BeEmpty();
			_audits.Should().BeEmpty();
		}

		[Test]
		public async Task A_reversal_is_appended_once_and_nets_the_credit_out()
		{
			var service = Service();
			var entry = await service.AddManualCreditAsync(Dept, Manager, Credit(Member, quantity: 3m));

			var reversal = await service.ReverseEntryAsync(Dept, Manager, entry.Id);

			reversal.Quantity.Should().Be(-3m);
			reversal.ReversesEntryId.Should().Be(entry.Id);
			reversal.OccurredOn.Should().Be(entry.OccurredOn);
			(await Refusal(() => service.ReverseEntryAsync(Dept, Manager, entry.Id))).StatusCode.Should().Be(409);
			(await Refusal(() => service.ReverseEntryAsync(Dept, Manager, reversal.Id))).Code.Should().Be("CannotReverseReversal");
			_rows.Of<ActivityCreditEntry>().Should().HaveCount(2, "nothing is edited or deleted");
			(await service.GetReportAsync(Dept, Manager, 2026, false)).Members.Single(m => m.UserId == Member).TotalPoints.Should().Be(0m);
			var page = await service.GetCreditsAsync(Dept, Manager, 2026, Member, null, 0, 50);
			page.Items.Single(i => i.Entry.Id == entry.Id).IsReversed.Should().BeTrue();
		}

		[Test]
		public async Task A_concurrent_second_reversal_loses_to_the_unique_index()
		{
			var service = Service();
			var entry = await service.AddManualCreditAsync(Dept, Manager, Credit(Member));
			_rows.BeforeEntryInsert = async e =>
			{
				_rows.BeforeEntryInsert = null;
				await _rows.Rows.InsertAsync(new ActivityCreditEntry
				{
					Id = "other", DepartmentId = Dept, UserId = e.UserId, CategoryKey = e.CategoryKey, SourceRef = e.SourceRef, Quantity = e.Quantity, ReversesEntryId = entry.Id,
					OccurredOn = e.OccurredOn
				});
			};

			var refusal = await Refusal(() => service.ReverseEntryAsync(Dept, Manager, entry.Id));

			refusal.Code.Should().Be("AlreadyReversed");
			_rows.Of<ActivityCreditEntry>().Count(e => e.ReversesEntryId == entry.Id).Should().Be(1);
		}

		// ---------------------------------------------------------------- corrections

		private async Task<ActivityCreditEntry> MemberDrill(decimal quantity = 1m) => await Service().AddManualCreditAsync(Dept, Manager, Credit(Member, quantity: quantity));

		[Test]
		public async Task An_approved_dispute_reverses_the_credit_and_writes_the_corrected_one()
		{
			var service = Service();
			var entry = await MemberDrill(1m);
			var request = await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 3m, Reason = "Three drills that day" });
			request.State.Should().Be((int)ActivityCorrectionStates.Pending);
			request.CategoryKey.Should().Be("drills");
			request.OccurredOn.Should().Be(entry.OccurredOn, "an empty date keeps the disputed credit's");
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 2m, Reason = "again" })))
				.Code.Should().Be("CorrectionPending");
			(await service.GetCreditsAsync(Dept, Member, 2026, null, null, 0, 50)).Items.Single().HasPendingCorrection.Should().BeTrue();

			var decided = await service.DecideCorrectionAsync(Dept, Manager, request.Id, true, request.Revision);

			decided.State.Should().Be((int)ActivityCorrectionStates.Approved);
			decided.DecidedByUserId.Should().Be(Manager);
			var ledger = _rows.Of<ActivityCreditEntry>().ToList();
			ledger.Should().HaveCount(3);
			ledger.Should().ContainSingle(e => e.ReversesEntryId == entry.Id && e.Quantity == -1m && e.SourceRef == "correction:" + request.Id + ":r");
			var corrected = ledger.Single(e => e.SourceRef == "correction:" + request.Id);
			corrected.Quantity.Should().Be(3m);
			corrected.SourceKind.Should().Be((int)ActivityCreditSourceKinds.Correction);
			decided.ResultEntryId.Should().Be(corrected.Id);
			ActivityPointsEngine.NetQuantities(ledger, new DateTime(2026, 1, 1), new DateTime(2027, 1, 1))["drills"].Should().Be(3m);
			_audits.Should().Contain(a => a.LogType == (int)AuditLogTypes.ActivityPointsCorrectionDecided && !a.Data.Contains("Three drills"));
			(await Refusal(() => service.DecideCorrectionAsync(Dept, Manager, request.Id, true, decided.Revision))).Code.Should().Be("NotPending");
		}

		[Test]
		public async Task A_dispute_to_zero_only_reverses()
		{
			var service = Service();
			var entry = await MemberDrill(2m);
			var request = await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 0m, Reason = "I was not there" });

			var decided = await service.DecideCorrectionAsync(Dept, Manager, request.Id, true, request.Revision);

			_rows.Of<ActivityCreditEntry>().Should().HaveCount(2);
			decided.ResultEntryId.Should().Be(_rows.Of<ActivityCreditEntry>().Single(e => e.ReversesEntryId == entry.Id).Id);
		}

		[Test]
		public async Task A_missing_credit_request_writes_one_credit_when_approved()
		{
			var service = Service();
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member,
				new ActivityCorrectionInput { CategoryKey = "meetings", OccurredOn = new DateTime(2026, 5, 4), Quantity = 0m, Reason = "Board meeting" }))).Code.Should().Be("InvalidQuantity");
			var request = await service.RequestCorrectionAsync(Dept, Member,
				new ActivityCorrectionInput { CategoryKey = "meetings", OccurredOn = new DateTime(2026, 5, 4), Quantity = 1m, Reason = "Board meeting" });

			await service.DecideCorrectionAsync(Dept, Manager, request.Id, true, request.Revision);

			_rows.Of<ActivityCreditEntry>().Should().ContainSingle().Which.Should().BeEquivalentTo(new { UserId = Member, CategoryKey = "meetings", Quantity = 1m, OccurredOn = new DateTime(2026, 5, 4) },
				o => o.ExcludingMissingMembers());
		}

		[Test]
		public async Task A_denied_request_writes_nothing()
		{
			var service = Service();
			var entry = await MemberDrill();
			var request = await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 4m, Reason = "More" });

			(await service.DecideCorrectionAsync(Dept, Manager, request.Id, false, request.Revision)).State.Should().Be((int)ActivityCorrectionStates.Denied);

			_rows.Of<ActivityCreditEntry>().Should().ContainSingle();
		}

		[Test]
		public async Task A_member_can_withdraw_their_pending_request_and_a_manager_cannot_decide_it_after()
		{
			var service = Service();
			var entry = await MemberDrill();
			var request = await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 2m, Reason = "Two" });

			(await Refusal(() => service.WithdrawCorrectionAsync(Dept, Member2, request.Id, request.Revision))).Code.Should().Be("CorrectionNotFound");
			(await Refusal(() => service.WithdrawCorrectionAsync(Dept, Member, request.Id, request.Revision + 5))).Code.Should().Be("Conflict");
			var withdrawn = await service.WithdrawCorrectionAsync(Dept, Member, request.Id, request.Revision);

			withdrawn.State.Should().Be((int)ActivityCorrectionStates.Withdrawn);
			(await Refusal(() => service.DecideCorrectionAsync(Dept, Manager, request.Id, true, withdrawn.Revision))).Code.Should().Be("NotPending");
			_rows.Of<ActivityCreditEntry>().Should().ContainSingle();
		}

		[Test]
		public async Task A_member_cannot_dispute_someone_elses_credit_or_a_reversal()
		{
			var service = Service();
			var entry = await MemberDrill();
			var reversal = await service.ReverseEntryAsync(Dept, Manager, (await MemberDrill()).Id);

			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member2, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 2m, Reason = "mine" })))
				.Code.Should().Be("EntryNotFound");
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = reversal.Id, Quantity = 2m, Reason = "x" })))
				.Code.Should().Be("CannotCorrectReversal");
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 2m, Reason = " " })))
				.Code.Should().Be("ReasonRequired");
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 2m, Reason = new string('x', 501) })))
				.Code.Should().Be("ReasonTooLong");
		}

		[Test]
		public async Task A_member_lists_only_their_own_requests()
		{
			var service = Service();
			await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { CategoryKey = "meetings", OccurredOn = new DateTime(2026, 5, 4), Quantity = 1m, Reason = "a" });
			await service.RequestCorrectionAsync(Dept, Member2, new ActivityCorrectionInput { CategoryKey = "meetings", OccurredOn = new DateTime(2026, 5, 4), Quantity = 1m, Reason = "b" });

			(await service.GetCorrectionsAsync(Dept, Member, false, Member2)).Should().ContainSingle().Which.Correction.UserId.Should().Be(Member);
			(await service.GetCorrectionsAsync(Dept, Manager, true)).Should().HaveCount(2);
		}

		// ---------------------------------------------------------------- sync

		private void UseCallProgram() => _program = new ActivityPointsProgram
		{
			Name = "Calls", AnnualThreshold = 10m, PresetKey = ActivityPointsPresets.Custom,
			Categories = new List<ActivityPointsCategory>
			{
				new ActivityPointsCategory { Key = "calls", Name = "Calls", Kind = (int)ActivityKinds.CallResponse, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m }
			}
		};

		private void CallsAndActivity()
		{
			_departmentCalls.AddRange(new[]
			{
				new Call { CallId = 1, DepartmentId = Dept, Number = "26-1", LoggedOn = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc) },
				new Call { CallId = 2, DepartmentId = Dept, Number = "26-2", LoggedOn = new DateTime(2026, 2, 2, 10, 0, 0, DateTimeKind.Utc), IsDeleted = true },
				new Call { CallId = 3, DepartmentId = Dept, Number = "25-9", LoggedOn = new DateTime(2025, 12, 31, 23, 50, 0, DateTimeKind.Utc) },
				new Call { CallId = 4, DepartmentId = Dept, Number = "26-4", LoggedOn = new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc) }
			});
			_activity.AddRange(new[]
			{
				new WorkforceCallActivity { CallId = 1, UserId = Member, Responded = true, FirstOnUtc = new DateTime(2026, 2, 1, 10, 5, 0, DateTimeKind.Utc) },
				new WorkforceCallActivity { CallId = 1, UserId = "m1", CheckedIn = true, FirstOnUtc = new DateTime(2026, 2, 1, 10, 9, 0, DateTimeKind.Utc) },
				new WorkforceCallActivity { CallId = 1, UserId = Member2, CheckedIn = true, FirstOnUtc = new DateTime(2026, 2, 1, 10, 7, 0, DateTimeKind.Utc) },
				new WorkforceCallActivity { CallId = 1, UserId = Outsider, Responded = true, FirstOnUtc = new DateTime(2026, 2, 1, 10, 6, 0, DateTimeKind.Utc) },
				new WorkforceCallActivity { CallId = 2, UserId = Member, Responded = true, FirstOnUtc = new DateTime(2026, 2, 2, 10, 5, 0, DateTimeKind.Utc) },
				new WorkforceCallActivity { CallId = 3, UserId = Member, Responded = true, FirstOnUtc = new DateTime(2026, 1, 1, 0, 5, 0, DateTimeKind.Utc) },
				new WorkforceCallActivity { CallId = 4, UserId = Member, Responded = false, CheckedIn = false, FirstOnUtc = new DateTime(2026, 5, 1, 9, 5, 0, DateTimeKind.Utc) }
			});
		}

		[Test]
		public async Task Sync_credits_each_members_call_response_once()
		{
			UseCallProgram();
			CallsAndActivity();
			var service = Service();

			var first = await service.SyncAsync(Dept, Manager, 2026);

			first.Added.Should().Be(2);
			first.Complete.Should().BeTrue();
			var ledger = _rows.Of<ActivityCreditEntry>().ToList();
			ledger.Select(e => (e.UserId, e.SourceRef)).Should().BeEquivalentTo(new[] { (Member, "call:1"), (Member2, "call:1") },
				"a deleted call, a call logged in the year before, a non-member and activity without a response are not credited");
			ledger.Should().OnlyContain(e => e.OccurredOn == new DateTime(2026, 2, 1) && e.Label == "26-1" && e.SourceKind == (int)ActivityCreditSourceKinds.Call && e.CreatedBy == Manager);

			var second = await service.SyncAsync(Dept, Manager, 2026);

			second.Added.Should().Be(0);
			_rows.Of<ActivityCreditEntry>().Should().HaveCount(2);
		}

		[Test]
		public async Task A_credit_another_sync_wrote_first_is_skipped_without_a_duplicate()
		{
			UseCallProgram();
			CallsAndActivity();
			_rows.BeforeEntryInsert = async e =>
			{
				_rows.BeforeEntryInsert = null;
				await _rows.Rows.InsertAsync(new ActivityCreditEntry
				{
					Id = "concurrent", DepartmentId = Dept, UserId = e.UserId, CategoryKey = e.CategoryKey, SourceRef = e.SourceRef, Quantity = 1m, OccurredOn = e.OccurredOn
				});
			};

			var result = await Service().SyncAsync(Dept, Manager, 2026);

			result.Added.Should().Be(1);
			result.Complete.Should().BeTrue();
			_rows.Of<ActivityCreditEntry>().Should().HaveCount(2);
			_rows.Of<ActivityCreditEntry>().GroupBy(e => (e.UserId, e.SourceRef)).Should().OnlyContain(g => g.Count() == 1);
		}

		[Test]
		public async Task A_source_that_cannot_be_read_leaves_the_sync_incomplete()
		{
			UseCallProgram();
			CallsAndActivity();
			_paySources.Setup(p => p.GetCallActivityAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ThrowsAsync(new InvalidOperationException("db down"));

			var result = await Service().SyncAsync(Dept, Manager, 2026);

			result.Complete.Should().BeFalse();
			result.NotRead.Should().Contain("calls");
			_rows.Of<ActivityCreditEntry>().Should().BeEmpty();
		}

		[Test]
		public async Task A_reversed_synced_credit_is_not_written_again()
		{
			UseCallProgram();
			CallsAndActivity();
			var service = Service();
			await service.SyncAsync(Dept, Manager, 2026);
			var credit = _rows.Of<ActivityCreditEntry>().First(e => e.UserId == Member);

			await service.ReverseEntryAsync(Dept, Manager, credit.Id);
			(await service.SyncAsync(Dept, Manager, 2026)).Added.Should().Be(0);

			(await service.GetReportAsync(Dept, Manager, 2026, false)).Members.Single(m => m.UserId == Member).TotalPoints.Should().Be(0m);
		}

		// ---------------------------------------------------------------- report

		[Test]
		public async Task The_report_prices_the_year_with_the_departments_call_volume()
		{
			for (var i = 0; i < 600; i++)
				_departmentCalls.Add(new Call { CallId = 1000 + i, DepartmentId = Dept, LoggedOn = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc).AddHours(i * 4) });
			_departmentCalls.Add(new Call { CallId = 9999, DepartmentId = Dept, LoggedOn = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), IsDeleted = true });
			var service = Service();
			await service.AddManualCreditAsync(Dept, Manager, Credit(Member, "calls", 45m));
			await service.AddManualCreditAsync(Dept, Manager, Credit(Member, "drills", 25m));
			await service.AddManualCreditAsync(Dept, Manager, Credit(Member, "meetings", 5m));
			await service.AddManualCreditAsync(Dept, Manager, Credit(Member2, "calls", 44m));

			var report = await service.GetReportAsync(Dept, Manager, 2026, sync: false);

			report.DepartmentCalls.Should().Be(600);
			report.YearInProgress.Should().BeTrue();
			report.Members.Select(m => m.UserId).Should().BeEquivalentTo(new[] { Manager, Member, Member2 }, "every current member is listed, with or without credits");
			var member = report.Members.Single(m => m.UserId == Member);
			member.TotalPoints.Should().Be(50m);
			member.MeetsThreshold.Should().BeTrue();
			report.Members.Single(m => m.UserId == Member2).TotalPoints.Should().Be(0m, "44 of 600 is under the 7.5% tier");
			report.MetCount.Should().Be(1);
		}

		[Test]
		public async Task Years_outside_the_supported_range_are_refused()
		{
			(await Refusal(() => Service().GetReportAsync(Dept, Manager, 1999, false))).Code.Should().Be("InvalidYear");
		}

		[Test]
		public async Task Without_a_program_credits_cannot_be_added()
		{
			_program = null;

			(await Refusal(() => Service().AddManualCreditAsync(Dept, Manager, Credit(Member)))).Code.Should().Be("NoProgram");
			(await Service().GetReportAsync(Dept, Manager, 2026, false)).Members.Should().BeEmpty();
		}
	}
}
