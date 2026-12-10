using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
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
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Tests.Services;
using Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// PR #602 review fixes (fork D2) for activity points: the GDPR archive pages to the last row, a shift day is credited once every on-duty
	/// segment has ended, a failed synced-credit write leaves the sync incomplete, calendar attendance is not dropped after the lookup cap, the
	/// ledger reads are narrowed to the program year in the store, a correction decision commits with its ledger rows, quantities that round to
	/// zero are refused, a failed reversal is not reported as "already reversed", one reversal per credit, the sync cooldown follows the program
	/// revision, a department lock keeps report reads read-only, disputes keep a disabled category, editable numbers are lossless, and the CSV
	/// says when the totals are incomplete.
	/// </summary>
	[TestFixture]
	public class ActivityPointsPr602D2Tests
	{
		private const int Dept = 41;
		private const string Manager = "MGR";
		private const string Member = "M1";

		private sealed class Clock : TimeProvider
		{
			public DateTime Utc = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Utc);
		}

		/// <summary>An IUnitOfWork over the in-memory store: Commit keeps the rows, Discard puts back the rows as they were when it began.</summary>
		private sealed class SnapshotUnitOfWork : IUnitOfWork
		{
			private sealed class FakeTransaction : DbTransaction
			{
				public override void Commit() { }
				public override void Rollback() { }
				protected override DbConnection DbConnection => null;
				public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
			}

			private readonly ShiftLogRows _rows;
			private List<WorkforceRow> _snapshot;
			public int Commits, Discards;

			public SnapshotUnitOfWork(ShiftLogRows rows) { _rows = rows; }

			public DbTransaction Transaction { get; private set; }
			public DbConnection Connection => null;
			public DbConnection CreateOrGetConnection() { Begin(); return null; }
			public Task<DbConnection> CreateOrGetConnectionAsync(CancellationToken cancellationToken = default) { Begin(); return Task.FromResult<DbConnection>(null); }

			private void Begin()
			{
				if (Transaction != null) return;
				_snapshot = _rows.All.ToList();
				Transaction = new FakeTransaction();
			}

			public Task CommitChangesAsync(CancellationToken cancellationToken = default)
			{
				cancellationToken.ThrowIfCancellationRequested();
				CommitChanges();
				return Task.CompletedTask;
			}

			public void CommitChanges() { Commits++; Transaction = null; _snapshot = null; }

			public void DiscardChanges()
			{
				Discards++;
				if (_snapshot != null) { _rows.All.Clear(); _rows.All.AddRange(_snapshot); }
				Transaction = null; _snapshot = null;
			}

			public void Dispose() { }
		}

		/// <summary>The ledger double with the store's ranged read recorded (and every unranged read of credits counted).</summary>
		private sealed class RangeAuditRows : IWorkforceRowRepository
		{
			public readonly ActivityLedgerRows Inner = new ActivityLedgerRows();
			public readonly List<(string Column, DateTime From, DateTime Until)> Ranged = new List<(string, DateTime, DateTime)>();
			public int UnrangedCreditReads;

			public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow => Inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow => Inner.GetManyAsync<T>(departmentId, ids);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow
			{
				if (typeof(T) == typeof(ActivityCreditEntry)) UnrangedCreditReads++;
				return Inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			}
			public async Task<List<T>> ListInRangeAsync<T>(int departmentId, object filter, string dateColumn, DateTime fromInclusive, DateTime untilExclusive, int skip, int take,
				CancellationToken cancellationToken = default) where T : WorkforceRow
			{
				Ranged.Add((dateColumn, fromInclusive, untilExclusive));
				var property = typeof(T).GetProperty(dateColumn);
				var rows = await Inner.ListAsync<T>(departmentId, filter, 0, int.MaxValue);
				return rows.Where(r => (DateTime)property.GetValue(r) >= fromInclusive && (DateTime)property.GetValue(r) < untilExclusive).Skip(skip).Take(take).ToList();
			}
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow => Inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : WorkforceRow => Inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow => Inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow => Inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) => Inner.LockDepartmentAsync(departmentId);
			public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states, IReadOnlyCollection<(int Kind, string Id)> audiences,
				string claimedBy, string createdBy, bool unclaimedOnly, string categoryId, DateTime? dueBefore, int skip, int take) =>
				Inner.QueryTasksAsync(departmentId, states, audiences, claimedBy, createdBy, unclaimedOnly, categoryId, dueBefore, skip, take);
			public Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000) => Inner.DueTasksAsync(departmentId, horizon, take);
			public Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Inner.DepartmentsWithDueTasksAsync(horizon, afterDepartmentId, take);
			public Task<int> NextTaskNumberAsync(int departmentId, int year) => Inner.NextTaskNumberAsync(departmentId, year);
			public Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000) => Inner.EventsForTaskAsync(departmentId, taskId, take);
			public Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds) => Inner.SentStepsAsync(departmentId, taskIds);
		}

		private Mock<IShiftPacksService> _packs;
		private Mock<IDepartmentsService> _departments;
		private Mock<ICalendarService> _calendar;
		private Mock<IRosterService> _roster;
		private Mock<IDepartmentLockService> _locks;
		private Mock<IWorkforcePaySources> _paySources;
		private readonly Dictionary<string, string> _cache = new Dictionary<string, string>();
		private Mock<ICacheProvider> _cacheProvider;
		private IWorkforceRowRepository _store;
		private ActivityLedgerRows _rows;
		private SnapshotUnitOfWork _uow;
		private Clock _clock;
		private ActivityPointsProgram _program;
		private int _revision;
		private readonly List<WorkforceCallActivity> _activity = new List<WorkforceCallActivity>();
		private readonly List<Call> _departmentCalls = new List<Call>();

		[SetUp]
		public void SetUp()
		{
			_cache.Clear(); _activity.Clear(); _departmentCalls.Clear();
			_clock = new Clock();
			_rows = new ActivityLedgerRows();
			_store = _rows;
			_uow = null;
			_program = ActivityPointsPresets.Build(ActivityPointsPresets.LosapStyle);
			_revision = 3;
			_packs = new Mock<IShiftPacksService>();
			_packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.ActivityPoints)).ReturnsAsync(true);
			_packs.Setup(p => p.GetAccessAsync(Dept, Manager)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, ActivityPoints = true, CanManageActivityPoints = true });
			_packs.Setup(p => p.GetAccessAsync(Dept, Member)).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, ActivityPoints = true });
			_packs.Setup(p => p.GetSettingsAsync<ActivityPointsProgram>(Dept, ShiftPackKeys.ActivityPoints)).ReturnsAsync(() => (_program, _revision));
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = Dept, UserId = Manager },
				new DepartmentMember { DepartmentId = Dept, UserId = Member }
			});
			_calendar = new Mock<ICalendarService>();
			_roster = new Mock<IRosterService>();
			_locks = new Mock<IDepartmentLockService>();
			_paySources = new Mock<IWorkforcePaySources>();
			_paySources.Setup(p => p.GetCallActivityAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime until) => _activity.Where(a => a.FirstOnUtc >= from && a.FirstOnUtc < until).ToList());
			_cacheProvider = new Mock<ICacheProvider>();
			_cacheProvider.Setup(c => c.GetStringAsync(It.IsAny<string>())).ReturnsAsync((string key) => _cache.TryGetValue(key, out var value) ? value : null);
			_cacheProvider.Setup(c => c.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
				.Callback<string, string, TimeSpan>((key, value, _) => _cache[key] = value).ReturnsAsync(true);
		}

		private ActivityPointsService Service()
		{
			var calls = new Mock<ICallsRepository>();
			calls.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime until) => (IEnumerable<Call>)_departmentCalls.Where(c => c.LoggedOn >= from && c.LoggedOn <= until).ToList());
			return new ActivityPointsService(_packs.Object, _store, _departments.Object, Mock.Of<IUserProfileService>(), Mock.Of<IAuditLogsRepository>(), _paySources.Object,
				Mock.Of<IActionLogsService>(), Mock.Of<ICustomStateService>(), calls.Object, Mock.Of<ILearningRecordService>(), _calendar.Object, _roster.Object,
				_cacheProvider.Object, _clock, _uow, _locks.Object);
		}

		private static async Task<ShiftPackException> Refusal(Func<Task> call)
		{
			try { await call(); }
			catch (ShiftPackException ex) { return ex; }
			Assert.Fail("Expected a ShiftPackException.");
			return null;
		}

		private static ActivityManualCreditInput Credit(string category = "drills", decimal quantity = 1m, int month = 3) =>
			new ActivityManualCreditInput { UserId = Member, CategoryKey = category, OccurredOn = new DateTime(2026, month, 2), Quantity = quantity, Label = "Pump drill" };

		private static ActivityPointsProgram Program(params ActivityPointsCategory[] categories) => new ActivityPointsProgram
		{
			Name = "Test", AnnualThreshold = 10m, PresetKey = ActivityPointsPresets.Custom, Categories = categories.ToList()
		};

		// ---------------------------------------------------------------- CR039 GDPR archive

		[Test]
		public async Task The_gdpr_archive_holds_every_credit_however_many_there_are()
		{
			const int total = 105_001;
			var page = Enumerable.Range(0, 5000).Select(i => new ActivityCreditEntry { Id = "e" + i, DepartmentId = Dept, UserId = Member, CategoryKey = "drills" }).ToList();
			var rows = new Mock<IWorkforceRowRepository>();
			rows.Setup(r => r.ListAsync<ActivityCreditEntry>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((int _, object _, int skip, int take, bool _) => page.Take(Math.Max(0, Math.Min(take, total - skip))).ToList());
			rows.Setup(r => r.ListAsync<ActivityCreditCorrection>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<ActivityCreditCorrection>());

			var archive = await new ActivityPointsGdprExportSection(rows.Object).BuildAsync(Member, Dept);

			((IList)archive.GetType().GetProperty("Credits").GetValue(archive)).Count.Should().Be(total, "the archive pages to the last row, with no cap");
		}

		// ---------------------------------------------------------------- CR040 shift days

		private static RosterSegment Segment(int day, DateTime start, DateTime end) => new RosterSegment
		{
			DepartmentId = Dept, UserId = Member, ShiftDayId = day, ShiftName = "A shift", StartsOnUtc = start, EndsOnUtc = end, State = RosterSegmentStates.Confirmed
		};

		[Test]
		public async Task A_shift_day_is_credited_once_all_its_on_duty_segments_have_ended()
		{
			_program = Program(new ActivityPointsCategory { Key = "duty", Name = "Duty", Kind = (int)ActivityKinds.DutyShift, Unit = (int)ActivityCreditUnits.Hour, PointsPerUnit = 1m });
			var segments = new List<RosterSegment>
			{
				Segment(6, new DateTime(2026, 6, 14, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 6, 14, 17, 0, 0, DateTimeKind.Utc)),
				// Early relief then the regular day: one shift day.
				Segment(7, new DateTime(2026, 6, 15, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Utc)),
				Segment(7, new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Utc), new DateTime(2026, 6, 15, 17, 0, 0, DateTimeKind.Utc))
			};
			_roster.Setup(r => r.GetLookBackDaysAsync(Dept)).ReturnsAsync(2);
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime until, RosterResolveOptions _, CancellationToken _) =>
					new RosterWindow { DepartmentId = Dept, FromUtc = from, ToUtc = until, Segments = segments.Where(s => s.Overlaps(from, until)).ToList() });
			var service = Service();

			var midShift = await service.SyncAsync(Dept, Manager, 2026);

			midShift.Complete.Should().BeTrue();
			_rows.Of<ActivityCreditEntry>().Should().ContainSingle().Which.Should().BeEquivalentTo(new { SourceRef = "shiftday:6", Quantity = 9m }, o => o.ExcludingMissingMembers());

			_clock.Utc = new DateTime(2026, 6, 15, 18, 0, 0, DateTimeKind.Utc);
			await service.SyncAsync(Dept, Manager, 2026);

			_rows.Of<ActivityCreditEntry>().Single(e => e.SourceRef == "shiftday:7").Quantity.Should().Be(9m, "the relief hour and the regular day, written once both ended");
			_rows.Of<ActivityCreditEntry>().Should().HaveCount(2);
		}

		// ---------------------------------------------------------------- CR041 failed writes

		private void CallProgramAndResponse()
		{
			_program = Program(new ActivityPointsCategory { Key = "calls", Name = "Calls", Kind = (int)ActivityKinds.CallResponse, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m });
			_departmentCalls.Add(new Call { CallId = 1, DepartmentId = Dept, Number = "26-1", LoggedOn = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc) });
			_activity.Add(new WorkforceCallActivity { CallId = 1, UserId = Member, Responded = true, FirstOnUtc = new DateTime(2026, 2, 1, 10, 5, 0, DateTimeKind.Utc) });
		}

		[Test]
		public async Task A_synced_credit_that_failed_to_write_leaves_the_sync_incomplete_and_the_next_run_writes_it()
		{
			CallProgramAndResponse();
			_rows.BeforeEntryInsert = _ => throw new FakeUniqueViolation();
			var service = Service();

			var failed = await service.SyncAsync(Dept, Manager, 2026);

			failed.Complete.Should().BeFalse("the credit is not in the ledger: a write failure is not a duplicate");
			failed.NotRead.Should().Contain("write");
			_rows.Of<ActivityCreditEntry>().Should().BeEmpty();
			_cache.Should().BeEmpty("an incomplete run never sets the cooldown marker");

			_rows.BeforeEntryInsert = null;
			var retried = await service.SyncAsync(Dept, Manager, 2026);

			retried.Complete.Should().BeTrue();
			_rows.Of<ActivityCreditEntry>().Should().ContainSingle(e => e.SourceRef == "call:1");
		}

		// ---------------------------------------------------------------- CR122 calendar

		private void DrillProgram() => _program = Program(new ActivityPointsCategory
		{
			Key = "drills", Name = "Drills", Kind = (int)ActivityKinds.Drill, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 1m, CalendarTypeIds = new List<int> { 5 }
		});

		private static CalendarItem Item(int id, DateTime start) => new CalendarItem
		{
			CalendarItemId = id, DepartmentId = Dept, ItemType = 5, Title = "Drill " + id, Start = start, End = start.AddHours(2), IsV2Schedule = true
		};

		[Test]
		public async Task An_edited_check_in_far_from_its_items_dates_is_credited_from_the_departments_items()
		{
			DrillProgram();
			_calendar.Setup(c => c.GetCheckInsByDepartmentDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<CalendarItemCheckIn>
			{
				new CalendarItemCheckIn { DepartmentId = Dept, CalendarItemId = 10, UserId = Member, CheckInTime = new DateTime(2026, 3, 3, 19, 0, 0, DateTimeKind.Utc) }
			});
			_calendar.Setup(c => c.GetAllCalendarItemsForDepartmentAsync(Dept)).ReturnsAsync(new List<CalendarItem> { Item(10, new DateTime(2024, 1, 5)) });

			var result = await Service().SyncAsync(Dept, Manager, 2026);

			result.Complete.Should().BeTrue();
			_rows.Of<ActivityCreditEntry>().Should().ContainSingle(e => e.SourceRef == "calendar:10" && e.OccurredOn == new DateTime(2026, 3, 3));
			_calendar.Verify(c => c.GetCalendarItemByIdAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task Past_the_lookup_cap_the_calendar_sync_is_incomplete_rather_than_silently_short()
		{
			DrillProgram();
			var checkIns = Enumerable.Range(1000, 201).Select(id => new CalendarItemCheckIn
			{
				DepartmentId = Dept, CalendarItemId = id, UserId = Member, CheckInTime = new DateTime(2026, 3, 3, 19, 0, 0, DateTimeKind.Utc)
			}).ToList();
			_calendar.Setup(c => c.GetCheckInsByDepartmentDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(checkIns);
			_calendar.Setup(c => c.GetAllCalendarItemsForDepartmentAsync(Dept)).ReturnsAsync(new List<CalendarItem>());
			_calendar.Setup(c => c.GetCalendarItemByIdAsync(It.IsAny<int>())).ReturnsAsync((int id) => Item(id, new DateTime(2026, 3, 3)));

			var result = await Service().SyncAsync(Dept, Manager, 2026);

			result.Complete.Should().BeFalse();
			result.NotRead.Should().Contain("calendar");
			_calendar.Verify(c => c.GetCalendarItemByIdAsync(It.IsAny<int>()), Times.Exactly(200));
			_rows.Of<ActivityCreditEntry>().Should().HaveCount(200);
			_cache.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- CR033 year in the store

		[Test]
		public async Task The_report_and_the_ledger_read_only_the_program_year_from_the_store()
		{
			var audit = new RangeAuditRows();
			_store = audit;
			_rows = audit.Inner;
			var service = Service();
			await service.AddManualCreditAsync(Dept, Manager, Credit(quantity: 4m));
			// An older year's credit, written before (the store reads oldest created first).
			await _rows.Rows.InsertAsync(new ActivityCreditEntry
			{
				Id = "old", DepartmentId = Dept, UserId = Member, CategoryKey = "drills", OccurredOn = new DateTime(2025, 5, 1), Quantity = 9m, CreatedOn = new DateTime(2025, 5, 1)
			});
			audit.UnrangedCreditReads = 0;

			var report = await service.GetReportAsync(Dept, Manager, 2026, sync: false);
			var page = await service.GetCreditsAsync(Dept, Manager, 2026, null, null, 0, 50);

			audit.UnrangedCreditReads.Should().Be(0, "no unranged credit read can be filled by other years");
			audit.Ranged.Should().NotBeEmpty().And.OnlyContain(r => r.Column == "OccurredOn" && r.From == new DateTime(2026, 1, 1) && r.Until == new DateTime(2027, 1, 1));
			report.Members.Single(m => m.UserId == Member).TotalPoints.Should().Be(4m);
			report.Truncated.Should().BeFalse();
			page.Items.Should().ContainSingle();
		}

		// ---------------------------------------------------------------- CR034 / CR054 corrections

		[Test]
		public async Task A_correction_whose_ledger_write_fails_leaves_the_request_pending_and_the_credit_unreversed()
		{
			_uow = new SnapshotUnitOfWork(_rows.Rows);
			var service = Service();
			var entry = await service.AddManualCreditAsync(Dept, Manager, Credit(quantity: 1m));
			var request = await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 3m, Reason = "Three drills" });
			// The reversal is written, then the corrected credit fails.
			_rows.BeforeEntryInsert = e => e.ReversesEntryId == null && e.SourceRef == "correction:" + request.Id ? throw new FakeUniqueViolation() : Task.CompletedTask;

			Func<Task> approve = () => service.DecideCorrectionAsync(Dept, Manager, request.Id, true, request.Revision);

			await approve.Should().ThrowAsync<DbException>();
			_rows.Of<ActivityCreditEntry>().Should().ContainSingle().Which.Id.Should().Be(entry.Id, "the reversal rolled back with the failed decision");
			var stored = _rows.Of<ActivityCreditCorrection>().Single();
			stored.State.Should().Be((int)ActivityCorrectionStates.Pending);
			stored.Revision.Should().Be(request.Revision);
			_uow.Discards.Should().Be(1);

			// A denial afterwards leaves the member's credit whole.
			_rows.BeforeEntryInsert = null;
			await service.DecideCorrectionAsync(Dept, Manager, request.Id, false, request.Revision);
			ActivityPointsEngine.NetQuantities(_rows.Of<ActivityCreditEntry>().ToList(), new DateTime(2026, 1, 1), new DateTime(2027, 1, 1))["drills"].Should().Be(1m);
		}

		[Test]
		public async Task A_correction_decision_commits_under_the_department_lock()
		{
			_uow = new SnapshotUnitOfWork(_rows.Rows);
			var service = Service();
			var entry = await service.AddManualCreditAsync(Dept, Manager, Credit(quantity: 1m));
			var request = await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 2m, Reason = "Two" });
			var locks = _rows.Rows.Locks;

			var decided = await service.DecideCorrectionAsync(Dept, Manager, request.Id, true, request.Revision);

			decided.State.Should().Be((int)ActivityCorrectionStates.Approved);
			_rows.Rows.Locks.Should().Be(locks + 1);
			_uow.Commits.Should().Be(1);
			_rows.Of<ActivityCreditCorrection>().Single().ResultEntryId.Should().Be(decided.ResultEntryId);
			ActivityPointsEngine.NetQuantities(_rows.Of<ActivityCreditEntry>().ToList(), new DateTime(2026, 1, 1), new DateTime(2027, 1, 1))["drills"].Should().Be(2m);
		}

		[Test]
		public async Task An_approval_racing_a_manual_reversal_keeps_the_one_reversal_and_finds_it_by_the_reversed_credit()
		{
			var service = Service();
			var entry = await service.AddManualCreditAsync(Dept, Manager, Credit(quantity: 10m));
			var request = await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 4m, Reason = "Four" });
			// A manager's manual reversal lands between the approval's check and its insert.
			_rows.BeforeEntryInsert = async e =>
			{
				if (e.ReversesEntryId == null) return;
				_rows.BeforeEntryInsert = null;
				await _rows.Rows.InsertAsync(new ActivityCreditEntry
				{
					Id = "manual-reversal", DepartmentId = Dept, UserId = Member, CategoryKey = "drills", OccurredOn = entry.OccurredOn, Quantity = -10m,
					SourceKind = (int)ActivityCreditSourceKinds.Manual, SourceRef = "reversal:" + entry.Id, ReversesEntryId = entry.Id
				});
			};

			await service.DecideCorrectionAsync(Dept, Manager, request.Id, true, request.Revision);

			_rows.Of<ActivityCreditEntry>().Count(e => e.ReversesEntryId == entry.Id).Should().Be(1, "one reversal per credit");
			ActivityPointsEngine.NetQuantities(_rows.Of<ActivityCreditEntry>().ToList(), new DateTime(2026, 1, 1), new DateTime(2027, 1, 1))["drills"].Should().Be(4m);
		}

		// ---------------------------------------------------------------- CR035 rounding

		[TestCase(0.001)]
		[TestCase(0.004)]
		public async Task Positive_quantities_that_round_to_zero_are_refused(double value)
		{
			var quantity = (decimal)value;
			var service = Service();
			var entry = await service.AddManualCreditAsync(Dept, Manager, Credit(quantity: 2m));

			(await Refusal(() => service.AddManualCreditAsync(Dept, Manager, Credit(quantity: quantity)))).Code.Should().Be("InvalidQuantity");
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = quantity, Reason = "x" })))
				.Code.Should().Be("InvalidQuantity");
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member,
				new ActivityCorrectionInput { CategoryKey = "meetings", OccurredOn = new DateTime(2026, 5, 4), Quantity = quantity, Reason = "x" }))).Code.Should().Be("InvalidQuantity");
			(await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, Quantity = 0m, Reason = "Not there" })).Quantity
				.Should().Be(0m, "only an explicit zero removes a credit");
		}

		// ---------------------------------------------------------------- CR119 reversal failures

		[Test]
		public async Task A_reversal_that_fails_without_a_reversal_in_the_ledger_is_an_error_not_already_reversed()
		{
			var service = Service();
			var entry = await service.AddManualCreditAsync(Dept, Manager, Credit());
			_rows.BeforeEntryInsert = _ => throw new FakeUniqueViolation();

			Func<Task> reverse = () => service.ReverseEntryAsync(Dept, Manager, entry.Id);

			await reverse.Should().ThrowAsync<DbException>();
			_rows.BeforeEntryInsert = null;
			(await service.ReverseEntryAsync(Dept, Manager, entry.Id)).ReversesEntryId.Should().Be(entry.Id, "the credit was never reversed");
		}

		// ---------------------------------------------------------------- CR120 cooldown per revision

		[Test]
		public async Task A_saved_program_syncs_again_before_the_cooldown_ends()
		{
			CallProgramAndResponse();
			var service = Service();
			(await service.GetReportAsync(Dept, Manager, 2026)).Sync.Skipped.Should().BeFalse();
			(await service.GetReportAsync(Dept, Manager, 2026)).Sync.Skipped.Should().BeTrue("the cooldown holds for the same program");

			_revision = 4;
			var report = await service.GetReportAsync(Dept, Manager, 2026);

			report.Sync.Skipped.Should().BeFalse("a new program revision is synced at once");
			_cache.Keys.Should().BeEquivalentTo(new[] { "ActivityPointsSync:41:2026:r3", "ActivityPointsSync:41:2026:r4" });
		}

		// ---------------------------------------------------------------- CR128 department lock

		[Test]
		public async Task A_locked_department_gets_its_report_without_any_write()
		{
			CallProgramAndResponse();
			_locks.Setup(l => l.IsDepartmentLockedAsync(Dept)).ReturnsAsync(true);
			var service = Service();

			var report = await service.GetReportAsync(Dept, Manager, 2026);
			var delivered = await service.GetReportForDeliveryAsync(Dept, 2026);

			report.Sync.Locked.Should().BeTrue();
			report.Sync.Complete.Should().BeFalse();
			delivered.Sync.Locked.Should().BeTrue();
			_rows.Of<ActivityCreditEntry>().Should().BeEmpty("nothing is written while data entry is paused");
			_cache.Should().BeEmpty();
			var csv = ShiftPackReportDocuments.ActivityPointsCsv(report, CultureInfo.GetCultureInfo("en"));
			csv.Split("\r\n")[1].Should().EndWith(",\"No\",\"The department is locked for maintenance, so credits were not brought up to date.\"");

			_locks.Setup(l => l.IsDepartmentLockedAsync(Dept)).ThrowsAsync(new InvalidOperationException("cache down"));
			(await service.GetReportAsync(Dept, Manager, 2026)).Sync.Locked.Should().BeFalse("a lock that cannot be read fails open, as the request filter does");
		}

		// ---------------------------------------------------------------- CR056 disputes and disabled categories

		[Test]
		public async Task A_dispute_keeps_its_disabled_category_and_a_missing_credit_needs_an_enabled_one()
		{
			var service = Service();
			var entry = await service.AddManualCreditAsync(Dept, Manager, Credit("drills", 2m));
			_program.Categories.Single(c => c.Key == "drills").Enabled = false;
			_program.Categories.Single(c => c.Key == "meetings").Enabled = false;

			(await service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = entry.Id, CategoryKey = "drills", Quantity = 3m, Reason = "Three" }))
				.CategoryKey.Should().Be("drills");
			var other = await service.AddManualCreditAsync(Dept, Manager, Credit("training", 2m));
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member, new ActivityCorrectionInput { EntryId = other.Id, CategoryKey = "meetings", Quantity = 1m, Reason = "x" })))
				.Code.Should().Be("CategoryNotFound", "a credit is never moved into a disabled category");
			(await Refusal(() => service.RequestCorrectionAsync(Dept, Member,
				new ActivityCorrectionInput { CategoryKey = "meetings", OccurredOn = new DateTime(2026, 5, 4), Quantity = 1m, Reason = "x" }))).Code.Should().Be("CategoryNotFound");
		}

		// ---------------------------------------------------------------- CR132 editable numbers

		[Test]
		public void Editable_program_numbers_keep_every_stored_decimal_place()
		{
			ActivityPointsController.EditNumber(0.124m).Should().Be("0.124");
			ActivityPointsController.EditNumber(2.50m).Should().Be("2.5");
			ActivityPointsController.EditNumber(12m).Should().Be("12");
			ActivityPointsController.EditNumber(0.0000000000000000000000000001m).Should().Be("0.0000000000000000000000000001");

			var program = Program(new ActivityPointsCategory
			{
				Key = "drills", Name = "Drills", Kind = (int)ActivityKinds.Drill, Unit = (int)ActivityCreditUnits.Occurrence, PointsPerUnit = 0.124m, AnnualCap = 7.125m
			});
			program.AnnualThreshold = 33.335m;
			var (saved, errors) = ActivityPointsController.ToProgram(ActivityPointsController.ToForm(program));

			errors.Should().BeEmpty();
			saved.AnnualThreshold.Should().Be(33.335m);
			saved.Categories.Single().PointsPerUnit.Should().Be(0.124m);
			saved.Categories.Single().AnnualCap.Should().Be(7.125m);
			var tiers = new List<ActivityPointsTier> { new ActivityPointsTier { MinDepartmentCalls = 0, MinPercent = 12.345m, Points = 0.005m } };
			ActivityPointsController.ParseTiers(ActivityPointsController.FormatTiers(tiers)).Tiers.Single().Should().BeEquivalentTo(tiers[0]);
		}

		// ---------------------------------------------------------------- CR051 the CSV says when totals are incomplete

		[Test]
		public void The_service_credit_csv_marks_complete_and_incomplete_totals_without_changing_the_numbers()
		{
			var program = ActivityPointsPresets.Build(ActivityPointsPresets.LosapStyle);
			ActivityPointsReport Report() => new ActivityPointsReport
			{
				Year = 2026, Start = new DateTime(2026, 1, 1), End = new DateTime(2027, 1, 1), Threshold = 50m, Categories = program.Categories,
				Members = { ActivityPointsEngine.Calculate(program, new Dictionary<string, decimal> { ["drills"] = 3m }, 0, "u", "Pat") }
			};
			var en = CultureInfo.GetCultureInfo("en");

			var complete = ShiftPackReportDocuments.ActivityPointsCsv(Report(), en).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
			var truncated = Report(); truncated.Truncated = true;
			var partial = ShiftPackReportDocuments.ActivityPointsCsv(truncated, en).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
			var unsynced = Report(); unsynced.Sync = new ActivityPointsSyncResult { Complete = false };
			var skipped = Report(); skipped.Sync = new ActivityPointsSyncResult { Skipped = true };

			complete[0].Should().EndWith(",\"Complete\",\"Completeness note\"");
			complete.Skip(1).Should().OnlyContain(l => l.EndsWith(",\"Yes\","));
			partial.Skip(1).Should().OnlyContain(l => l.EndsWith(",\"No\",\"The ledger is larger than one report reads; totals may be incomplete.\""));
			partial.Skip(1).Select(l => l.Substring(0, l.LastIndexOf(",\"No\",", StringComparison.Ordinal)))
				.Should().Equal(complete.Skip(1).Select(l => l.Substring(0, l.LastIndexOf(",\"Yes\",", StringComparison.Ordinal))), "the numeric columns keep their values");
			ShiftPackReportDocuments.ActivityPointsCsv(unsynced, en).Should().Contain(",\"No\",\"Not every credit could be brought up to date");
			ShiftPackReportDocuments.ActivityPointsCsv(skipped, en).Split("\r\n")[1].Should().EndWith(",\"Yes\",");
			ShiftPackReportDocuments.ActivityPointsCsv(truncated, CultureInfo.GetCultureInfo("de")).Split("\r\n")[0].Should().EndWith(",\"Vollständig\",\"Hinweis zur Vollständigkeit\"");
		}
	}
}
