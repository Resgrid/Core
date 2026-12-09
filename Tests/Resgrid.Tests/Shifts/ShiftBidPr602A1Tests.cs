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
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Services;
using Resgrid.Tests.Services;
using Newtonsoft.Json;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review pass (fork A1) on the bid round engine: whole-round reads walk every page under the store's 5000-row cap; the sweep reads
	/// its clock per round, counts a round it could not move on and goes on with the others; a lane walks past former members in one pass; a
	/// turn that ran out or a passed deadline is no longer "your turn" anywhere; a scheduled open and a resume are saved; live edits respect a
	/// round that finished meanwhile and the stored opening time; a replay shows its void; relief voids only undo their own change and leave
	/// a pending relief-day rewrite the sweep retries; a seat award of a closed round is final; a shift pick's void restores exactly what the
	/// pick changed and nothing else.
	/// </summary>
	[TestFixture]
	public class ShiftBidPr602A1Tests
	{
		private const int Dept = 7;
		private const string RoundId = "round-1";
		private const string Admin = "admin";
		private const string Ann = "ann";
		private const string Ben = "ben";
		private const string Cal = "cal";

		private sealed class Clock : TimeProvider
		{
			public DateTime Now;
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Now);
		}

		/// <summary>
		/// The in-memory store with WorkforceRowRepository's page cap (a read of more than 5000 rows, or a negative skip, throws as the real
		/// repository does), a count of the pages read per row type, and a hook to fail a read.
		/// </summary>
		private sealed class CappedRows : IWorkforceRowRepository
		{
			public const int MaxPage = 5000;
			public readonly ShiftLogRows Inner = new ShiftLogRows();
			public bool Enforce = true;
			public Func<Type, object, bool> FailRead;
			public readonly Dictionary<Type, int> Pages = new Dictionary<Type, int>();

			public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow => Inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow => Inner.GetManyAsync<T>(departmentId, ids);

			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow
			{
				if (Enforce && (take > MaxPage || take <= 0 || skip < 0)) throw new ArgumentException("take must be between 1 and " + MaxPage + " and skip not negative");
				if (FailRead?.Invoke(typeof(T), filter) == true) throw new InvalidOperationException("The read failed.");
				Pages[typeof(T)] = Pages.TryGetValue(typeof(T), out var pages) ? pages + 1 : 1;
				return Inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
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

		private CappedRows _rows;
		private Clock _clock;
		private WorkforceProAccess _access;
		private Mock<ITimeOffService> _timeOff;
		private Mock<IShiftRotationService> _rotations;
		private Mock<IShiftsService> _shifts;
		private Dictionary<int, Shift> _shiftRows;
		private List<DepartmentMember> _members;
		private ShiftBidService _sut;
		private int _requests;

		private static ShiftBidActor As(string user) => new ShiftBidActor { DepartmentId = Dept, UserId = user };

		[SetUp]
		public void SetUp()
		{
			_rows = new CappedRows();
			_clock = new Clock { Now = new DateTime(2027, 1, 5, 17, 0, 0, DateTimeKind.Utc) };
			_access = new WorkforceProAccess
			{
				DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 1, PackSize = 25,
				SeatHolderUserIds = new HashSet<string>(new[] { Admin }, StringComparer.OrdinalIgnoreCase)
			};
			_requests = 500;
			_members = new[] { Admin, Ann, Ben, Cal }.Select(u => new DepartmentMember { UserId = u, DepartmentId = Dept, IsAdmin = u == Admin }).ToList();

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "Eastern Standard Time" });
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>()))
				.ReturnsAsync((string user, int _, bool _) => _members.FirstOrDefault(m => m.UserId == user));
			departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(() => _members.ToList());
			departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept))
				.ReturnsAsync(() => _members.Select(m => new PersonName { UserId = m.UserId, FirstName = "First", LastName = m.UserId }).ToList());

			var workforcePro = new Mock<IWorkforceProAccessService>();
			workforcePro.Setup(w => w.GetAccessAsync(Dept)).ReturnsAsync(() => _access);
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceBids, Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });

			_timeOff = new Mock<ITimeOffService>();
			_timeOff.Setup(t => t.GrantBidAsync(Dept, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new TimeOffResult { Request = new TimeOffRequest { TimeOffRequestId = ++_requests } });
			_timeOff.Setup(t => t.RevokeBidAsync(Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			_rotations = new Mock<IShiftRotationService>();

			// The standing roster: a shift's rows change through StandingRoster.Plan, as ShiftsService.ChangeStandingRosterAsync does.
			_shiftRows = new Dictionary<int, Shift>();
			_shifts = new Mock<IShiftsService>();
			_shifts.Setup(s => s.GetShiftByIdAsync(It.IsAny<int>())).ReturnsAsync((int id) => _shiftRows.TryGetValue(id, out var shift) ? shift : null);
			_shifts.Setup(s => s.ChangeStandingRosterAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyList<RosterChange>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int shiftId, DateTime from, IReadOnlyList<RosterChange> changes, string _, CancellationToken _) =>
				{
					var shift = _shiftRows[shiftId];
					var edit = StandingRoster.Plan(shiftId, shift.Personnel, from, changes);
					shift.Personnel = edit.Result;
					return ShiftActionResult<StandingRosterEdit>.Ok(edit);
				});

			var ranks = new Mock<IRanksRepository>();
			ranks.Setup(r => r.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<Rank>());
			var audit = new Mock<IAuditLogsRepository>();
			audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			var labor = new Mock<ILaborRulesService>();
			labor.Setup(l => l.IsEnabledAsync(Dept)).ReturnsAsync(false);

			_sut = new ShiftBidService(_rows, workforcePro.Object, flags.Object, new Mock<IPermissionsService>().Object, departments.Object, new Mock<IDepartmentGroupsService>().Object,
				new Mock<IPersonnelRolesService>().Object, ranks.Object, new Mock<IUnitOfWork>().Object, audit.Object, new Mock<IEventAggregator>().Object,
				new Lazy<ITimeOffService>(() => _timeOff.Object), new Lazy<IShiftsService>(() => _shifts.Object),
				new Lazy<IShiftRotationService>(() => _rotations.Object), new Lazy<IShiftPositionsService>(() => new Mock<IShiftPositionsService>().Object),
				new Lazy<ILaborRulesService>(() => labor.Object), new Lazy<IBusinessOperationsAccessService>(() => new Mock<IBusinessOperationsAccessService>().Object),
				new Mock<IWorkforceWorkerRepository>().Object, new Mock<IWorkforceEmploymentRepository>().Object, new Lazy<ICommunicationService>(() => new Mock<ICommunicationService>().Object),
				new Mock<IDepartmentSettingsService>().Object, new Mock<IUserProfileService>().Object, _clock);
		}

		// ---------------------------------------------------------------- seeds

		private WorkforceBidRound Round(string id = RoundId, ShiftBidRoundStatuses status = ShiftBidRoundStatuses.Running, Action<WorkforceBidRound> change = null)
		{
			var round = new WorkforceBidRound
			{
				Id = id, DepartmentId = Dept, Name = "Summer vacation", Kind = (int)ShiftBidRoundKinds.Vacation, Status = (int)status,
				OrderMode = (int)ShiftBidOrderModes.Seniority, LaneMode = (int)ShiftBidLaneModes.None, AudienceKind = (int)ShiftBidAudienceKinds.Department, TurnMinutes = 60,
				TimeoutBehavior = (int)ShiftBidTimeoutBehaviors.Skip, PicksPerMember = 1, PeriodStart = new DateTime(2027, 2, 1), PeriodEnd = new DateTime(2027, 2, 28), TimeOffTypeId = 3,
				MinDaysPerPick = 1, MaxDaysPerPick = 7, SlotScope = (int)ShiftBidSlotScopes.Department, SlotLimitPerDay = 1, CountExistingTimeOff = false, Notify = false,
				CreatedOn = _clock.Now.AddDays(-1), CreatedBy = Admin, UpdatedOn = _clock.Now.AddDays(-1)
			};
			if (status != ShiftBidRoundStatuses.Draft && status != ShiftBidRoundStatuses.Scheduled)
			{
				round.OpensOn = _clock.Now.AddHours(-2);
				round.OpenedOn = _clock.Now.AddHours(-2);
				round.OpenedBy = Admin;
			}
			change?.Invoke(round);
			_rows.Inner.All.Add(round);
			return round;
		}

		private WorkforceBidder Bidder(string user, int position, ShiftBidderStates state, DateTime? dueOn = null, string roundId = RoundId, DateTime? createdOn = null)
		{
			var onTurn = state == ShiftBidderStates.OnTurn;
			var bidder = new WorkforceBidder
			{
				Id = roundId + "-" + user, DepartmentId = Dept, RoundId = roundId, UserId = user, Lane = ShiftBidRules.AllLane, Position = position, State = (int)state,
				TurnStartedOn = onTurn ? dueOn?.AddMinutes(-60) : null, TurnDueOn = onTurn ? dueOn : null, TurnsTaken = onTurn ? 1 : 0,
				CreatedOn = createdOn ?? _clock.Now.AddHours(-2), UpdatedOn = _clock.Now.AddHours(-2)
			};
			_rows.Inner.All.Add(bidder);
			return bidder;
		}

		private WorkforceBidPick LedgerPick(string id, string user, ShiftBidApplyKinds kind, Action<WorkforceBidPick> change = null)
		{
			var pick = new WorkforceBidPick
			{
				Id = id, DepartmentId = Dept, RoundId = RoundId, BidderId = RoundId + "-" + user, UserId = user, Sequence = 1, Kind = (int)ShiftBidPickKinds.Pick,
				AppliedKind = (int)kind, ActorUserId = user, CreatedOn = _clock.Now.AddHours(-1), CreatedBy = user
			};
			change?.Invoke(pick);
			_rows.Inner.All.Add(pick);
			return pick;
		}

		private WorkforceBidder BidderOf(string user, string roundId = RoundId) => _rows.Inner.Of<WorkforceBidder>().Single(b => b.UserId == user && b.RoundId == roundId);
		private WorkforceBidRound Stored(string roundId = RoundId) => _rows.Inner.Of<WorkforceBidRound>().Single(r => r.Id == roundId);
		private List<WorkforceBidPick> Ledger() => _rows.Inner.Of<WorkforceBidPick>().OrderBy(p => p.Sequence).ToList();

		private Task<BidPickResult> PickDays(string user, int firstDay, int lastDay, string requestId = null) => _sut.PickAsync(As(user), new BidPickInput
		{
			RoundId = RoundId, StartDate = new DateTime(2027, 2, firstDay), EndDate = new DateTime(2027, 2, lastDay), RequestId = requestId ?? Guid.NewGuid().ToString("N")
		});

		private static async Task<ShiftBidException> Refused(Func<Task> action)
		{
			try { await action(); }
			catch (ShiftBidException ex) { return ex; }
			throw new AssertionException("expected a ShiftBidException");
		}

		// ---------------------------------------------------------------- CR187: whole-round reads under the page cap

		[Test]
		public async Task A_round_of_more_than_one_page_of_bidders_is_read_whole_under_the_store_cap()
		{
			// 5002 bidders: the next in order (Ben) was created last, so he is on the second page of a CreatedOn-ordered read.
			Round();
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(-1), createdOn: _clock.Now.AddHours(-3));
			for (var i = 3; i <= 5002; i++)
			{
				var user = "u" + i.ToString("D4");
				_members.Add(new DepartmentMember { UserId = user, DepartmentId = Dept });
				Bidder(user, i, ShiftBidderStates.Waiting, createdOn: _clock.Now.AddHours(-3).AddSeconds(i));
			}
			Bidder(Ben, 2, ShiftBidderStates.Waiting, createdOn: _clock.Now.AddHours(-1));

			var swept = await _sut.SweepAsync(Dept, _clock.Now);

			swept.Failed.Should().Be(0);
			swept.TimedOut.Should().Be(1);
			swept.TurnsStarted.Should().Be(1);
			BidderOf(Ben).State.Should().Be((int)ShiftBidderStates.OnTurn, "the next bidder in order is found on the second page");
			_rows.Inner.Of<WorkforceBidder>().Count(b => b.IsOnTurn).Should().Be(1);
			_rows.Pages[typeof(WorkforceBidder)].Should().BeGreaterThan(1, "the bidders are read page by page");
		}

		// ---------------------------------------------------------------- CR004 / CR098 / CR174 / CR184: the sweep

		[Test]
		public async Task The_sweep_starts_a_turn_from_its_own_clock_not_the_ticks()
		{
			var tick = _clock.Now;
			Round();
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, tick.AddMinutes(-1));
			Bidder(Ben, 2, ShiftBidderStates.Waiting);
			_clock.Now = tick.AddMinutes(10);

			await _sut.SweepAsync(Dept, tick);

			BidderOf(Ben).TurnStartedOn.Should().Be(_clock.Now);
			BidderOf(Ben).TurnDueOn.Should().Be(_clock.Now.AddMinutes(60), "a turn reached late in the run still gets its full length");
		}

		[Test]
		public async Task A_round_the_sweep_cannot_read_is_counted_and_the_others_still_move_on()
		{
			Round("round-1");
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(-1), "round-1");
			Round("round-2", change: r => r.CreatedOn = _clock.Now.AddHours(-20));
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(-1), "round-2");
			Bidder(Ben, 2, ShiftBidderStates.Waiting, roundId: "round-2");
			// The due check's own read of round-1 fails (before it, it stopped the whole department's pass).
			_rows.FailRead = (type, filter) => type == typeof(WorkforceBidder) && (string)filter?.GetType().GetProperty("RoundId")?.GetValue(filter) == "round-1";

			var swept = await _sut.SweepAsync(Dept, _clock.Now);

			swept.Failed.Should().Be(1);
			swept.TimedOut.Should().Be(1);
			BidderOf(Ben, "round-2").State.Should().Be((int)ShiftBidderStates.OnTurn);
		}

		[Test]
		public async Task Former_members_waiting_in_a_lane_are_skipped_in_one_pass_and_the_next_member_starts()
		{
			Round();
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(-1));
			Bidder(Ben, 2, ShiftBidderStates.Waiting);
			Bidder("gone", 3, ShiftBidderStates.Waiting);
			Bidder(Cal, 4, ShiftBidderStates.Waiting);
			_members.RemoveAll(m => m.UserId == Ben);

			var swept = await _sut.SweepAsync(Dept, _clock.Now);

			swept.TurnsStarted.Should().Be(1);
			BidderOf(Ben).State.Should().Be((int)ShiftBidderStates.Skipped);
			BidderOf(Ben).LastReason.Should().Be((int)ShiftBidReasons.NotAMember);
			BidderOf("gone").LastReason.Should().Be((int)ShiftBidReasons.NotAMember);
			BidderOf(Cal).State.Should().Be((int)ShiftBidderStates.OnTurn);
			Ledger().Count(p => p.Kind == (int)ShiftBidPickKinds.Skip && p.Reason == (int)ShiftBidReasons.NotAMember).Should().Be(2, "every skip has a ledger row");
		}

		// ---------------------------------------------------------------- CR092 / CR093 / CR173: a turn that is no longer open

		[Test]
		public async Task A_turn_that_ran_out_is_not_my_turn_and_cannot_be_finished_or_picked()
		{
			Round();
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(-1));

			var mine = await _sut.GetMyRoundsAsync(As(Ann));
			var finish = await Refused(() => _sut.FinishTurnAsync(As(Ann), RoundId));
			var pick = await Refused(() => PickDays(Ann, 1, 2));

			mine.Single().MyTurn.Should().BeFalse("the sweep passes a turn that ran out on");
			finish.Code.Should().Be(ShiftBidCodes.NotYourTurn, "a turn that ran out is the sweep's timeout, never a voluntary pass");
			pick.Code.Should().Be(ShiftBidCodes.NotYourTurn);
			BidderOf(Ann).State.Should().Be((int)ShiftBidderStates.OnTurn);
			Ledger().Should().BeEmpty();
		}

		[Test]
		public async Task After_the_deadline_nothing_is_picked_or_passed_while_the_turn_has_time_left()
		{
			Round(change: r => r.ClosesOn = _clock.Now.AddMinutes(-1));
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(30));

			var mine = await _sut.GetMyRoundsAsync(As(Ann));
			var pick = await Refused(() => PickDays(Ann, 1, 2));
			var finish = await Refused(() => _sut.FinishTurnAsync(As(Ann), RoundId));

			mine.Single().MyTurn.Should().BeFalse();
			pick.Code.Should().Be(ShiftBidCodes.NotRunning);
			finish.Code.Should().Be(ShiftBidCodes.NotRunning);
			_timeOff.Verify(t => t.GrantBidAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_turn_with_time_left_is_my_turn()
		{
			Round();
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(30));

			(await _sut.GetMyRoundsAsync(As(Ann))).Single().MyTurn.Should().BeTrue();
		}

		// ---------------------------------------------------------------- CR180 / CR181: round state saved

		[Test]
		public async Task Opening_a_round_with_a_future_start_saves_it_as_scheduled_and_the_sweep_opens_it()
		{
			// The draft's seniority read belongs to ShiftBidService.Seniority.cs (fork A2): this test is about the scheduled save only.
			_rows.Enforce = false;
			Round(status: ShiftBidRoundStatuses.Draft, change: r => r.OpensOn = _clock.Now.AddHours(1));

			await _sut.OpenRoundAsync(As(Admin), RoundId);

			Stored().Status.Should().Be((int)ShiftBidRoundStatuses.Scheduled);
			Stored().OpenedBy.Should().Be(Admin);

			_clock.Now = _clock.Now.AddHours(2);
			var swept = await _sut.SweepAsync(Dept, _clock.Now);

			swept.RoundsOpened.Should().Be(1);
			Stored().Status.Should().Be((int)ShiftBidRoundStatuses.Running);
			_rows.Inner.Of<WorkforceBidder>().Count(b => b.IsOnTurn).Should().Be(1);
		}

		[Test]
		public async Task Resuming_saves_the_round_as_running_when_no_turn_starts_or_ends()
		{
			Round();
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(30));
			Bidder(Ben, 2, ShiftBidderStates.Waiting);

			await _sut.PauseRoundAsync(As(Admin), RoundId);
			_clock.Now = _clock.Now.AddMinutes(10);
			await _sut.ResumeRoundAsync(As(Admin), RoundId);

			Stored().Status.Should().Be((int)ShiftBidRoundStatuses.Running);
			Stored().PausedOn.Should().BeNull();
			BidderOf(Ann).TurnDueOn.Should().Be(_clock.Now.AddMinutes(30), "the paused time is given back");
		}

		// ---------------------------------------------------------------- CR091 / CR182 / CR002: round edits

		[Test]
		public async Task A_live_edit_of_a_round_that_finished_meanwhile_is_refused()
		{
			Round();
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(30));
			// The round closes between the edit's first read and its lock.
			_rows.Inner.OnLock = () =>
			{
				_rows.Inner.OnLock = null;
				Stored().Status = (int)ShiftBidRoundStatuses.Closed;
				return Task.CompletedTask;
			};

			var refused = await Refused(() => _sut.SaveRoundAsync(As(Admin), new BidRoundInput { RoundId = RoundId, Revision = 0, Name = "Renamed", TurnMinutes = 60 }));

			refused.Code.Should().Be(ShiftBidCodes.NotDraft);
			Stored().Name.Should().Be("Summer vacation");
		}

		[Test]
		public async Task A_scheduled_rounds_new_deadline_must_fall_after_its_stored_opening_time()
		{
			Round(status: ShiftBidRoundStatuses.Scheduled, change: r => r.OpensOn = _clock.Now.AddDays(2));

			var refused = await Refused(() => _sut.SaveRoundAsync(As(Admin),
				new BidRoundInput { RoundId = RoundId, Name = "Summer vacation", TurnMinutes = 60, ClosesOn = _clock.Now.AddDays(1) }));

			refused.Code.Should().Be(ShiftBidCodes.InvalidInput);
			Stored().ClosesOn.Should().BeNull();
		}

		[Test]
		public async Task A_vacation_round_cannot_use_a_time_off_type_that_needs_a_document()
		{
			_timeOff.Setup(t => t.GetTypeAsync(Dept, 9)).ReturnsAsync(new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Medical", RequiresDocumentation = true });

			var refused = await Refused(() => _sut.SaveRoundAsync(As(Admin), new BidRoundInput
			{
				Name = "Leave bid", Kind = ShiftBidRoundKinds.Vacation, OrderMode = ShiftBidOrderModes.Seniority, AudienceKind = ShiftBidAudienceKinds.Department, TurnMinutes = 60,
				PeriodStart = new DateTime(2027, 3, 1), PeriodEnd = new DateTime(2027, 3, 31), TimeOffTypeId = 9, MinDaysPerPick = 1, MaxDaysPerPick = 7
			}));

			refused.Code.Should().Be(ShiftBidCodes.InvalidInput);
			_rows.Inner.Of<WorkforceBidRound>().Should().BeEmpty();
		}

		// ---------------------------------------------------------------- CR094: a replay shows its void

		[Test]
		public async Task A_repeated_request_after_a_void_returns_the_pick_as_voided_and_does_not_apply_it_again()
		{
			Round();
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(30));
			Bidder(Ben, 2, ShiftBidderStates.Waiting);
			var first = await PickDays(Ann, 1, 3, "req-1");
			await _sut.VoidPickAsync(As(Admin), RoundId, first.Pick.PickId);

			var again = await PickDays(Ann, 1, 3, "req-1");

			again.Pick.PickId.Should().Be(first.Pick.PickId);
			again.Pick.Voided.Should().BeTrue();
			_timeOff.Verify(t => t.GrantBidAsync(Dept, Ann, It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
				Times.Once);
		}

		// ---------------------------------------------------------------- CR179 / CR168: relief voids and the pending relief-day rewrite

		private void ReliefRound()
		{
			Round(change: r =>
			{
				r.Kind = (int)ShiftBidRoundKinds.ReliefDay;
				r.ReliefRuleId = 9;
				r.TimeOffTypeId = null;
			});
			Bidder(Ann, 1, ShiftBidderStates.Done);
			Bidder(Ben, 2, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(30));
			LedgerPick("pick-1", Ann, ShiftBidApplyKinds.ReliefGroup, p =>
			{
				p.ReliefRuleId = 9;
				p.ReliefGroup = 3;
				p.PreviousReliefGroup = 1;
			});
		}

		[Test]
		public async Task Voiding_a_relief_pick_after_the_members_group_changed_again_is_refused()
		{
			ReliefRound();
			_rotations.Setup(r => r.RestoreReliefGroupAsync(Dept, 9, Ann, 3, 1, Admin, It.IsAny<CancellationToken>()))
				.ReturnsAsync(RotationOutcome<int?>.Fail(RotationErrors.Superseded));

			var refused = await Refused(() => _sut.VoidPickAsync(As(Admin), RoundId, "pick-1"));

			refused.Code.Should().Be(ShiftBidCodes.CannotVoid);
			refused.StatusCode.Should().Be(409);
			Ledger().Should().NotContain(p => p.Kind == (int)ShiftBidPickKinds.Void);
			_rotations.Verify(r => r.ReapplyReliefFromAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_relief_day_rewrite_that_fails_after_a_void_stays_pending_and_the_sweep_completes_it()
		{
			ReliefRound();
			var tomorrow = new DateTime(2027, 1, 6);
			_rotations.Setup(r => r.RestoreReliefGroupAsync(Dept, 9, Ann, 3, 1, Admin, It.IsAny<CancellationToken>())).ReturnsAsync(RotationOutcome<int?>.Ok(3));
			_rotations.SetupSequence(r => r.ReapplyReliefFromAsync(Dept, 9, It.IsAny<string>(), tomorrow, It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("relief days could not be written"))
				.ReturnsAsync(4);

			await _sut.VoidPickAsync(As(Admin), RoundId, "pick-1");

			Ledger().Should().ContainSingle(p => p.Kind == (int)ShiftBidPickKinds.Void && p.VoidsPickId == "pick-1");
			Stored().ReliefRefreshFrom.Should().Be(tomorrow, "the rewrite failed after the void committed");

			var swept = await _sut.SweepAsync(Dept, _clock.Now);

			swept.ReliefRefreshed.Should().Be(1);
			swept.Failed.Should().Be(0);
			Stored().ReliefRefreshFrom.Should().BeNull();
			_rotations.Verify(r => r.ReapplyReliefFromAsync(Dept, 9, It.IsAny<string>(), tomorrow, It.IsAny<CancellationToken>()), Times.Exactly(2));
		}

		// ---------------------------------------------------------------- CR169: a closed round's seat awards are final

		[Test]
		public async Task A_seat_award_of_a_closed_round_cannot_be_voided()
		{
			Round(status: ShiftBidRoundStatuses.Closed, change: r =>
			{
				r.Kind = (int)ShiftBidRoundKinds.Position;
				r.TimeOffTypeId = null;
			});
			Bidder(Ann, 1, ShiftBidderStates.Done);
			_rows.Inner.All.Add(new WorkforcePositionHolder { Id = "hold-1", DepartmentId = Dept, UserId = Ann, CreatedOn = _clock.Now.AddHours(-1) });
			LedgerPick("pick-1", Ann, ShiftBidApplyKinds.PositionHolder, p => p.AppliedRef = "hold-1");

			var refused = await Refused(() => _sut.VoidPickAsync(As(Admin), RoundId, "pick-1"));

			refused.Code.Should().Be(ShiftBidCodes.CannotVoid);
			_rows.Inner.Of<WorkforcePositionHolder>().Should().ContainSingle(h => h.Id == "hold-1");
		}

		// ---------------------------------------------------------------- CR170: an earlier-effective close keeps later awards

		private WorkforcePositionHolder Hold(string id, string user, DateTime from, string sourcePickId = null)
		{
			var hold = new WorkforcePositionHolder
			{
				Id = id, DepartmentId = Dept, ShiftId = 40, ShiftPositionId = 7, UserId = user, EffectiveFrom = from, SourcePickId = sourcePickId,
				CreatedOn = _clock.Now.AddDays(-2), UpdatedOn = _clock.Now.AddDays(-2)
			};
			_rows.Inner.All.Add(hold);
			return hold;
		}

		[Test]
		public async Task Closing_an_earlier_effective_seat_round_keeps_a_later_award_and_ends_its_own_award_the_day_before()
		{
			var applyFrom = new DateTime(2027, 2, 1);
			Round(change: r =>
			{
				r.Kind = (int)ShiftBidRoundKinds.Position;
				r.TimeOffTypeId = null;
				r.ApplyFrom = applyFrom;
			});
			_rows.Inner.All.Add(new WorkforceBidOption { Id = "o-seat", DepartmentId = Dept, RoundId = RoundId, ShiftId = 40, ShiftPositionId = 7, Capacity = 1, CreatedOn = _clock.Now.AddDays(-1) });
			Bidder(Ann, 1, ShiftBidderStates.Done);
			LedgerPick("pick-1", Ann, ShiftBidApplyKinds.PositionHolder, p =>
			{
				p.OptionId = "o-seat";
				p.ShiftId = 40;
				p.ShiftPositionId = 7;
				p.AppliedRef = "h-ann";
			});
			// A later round (effective March) already closed and seated Ben.
			Round("round-2", ShiftBidRoundStatuses.Closed, r =>
			{
				r.Kind = (int)ShiftBidRoundKinds.Position;
				r.TimeOffTypeId = null;
				r.ApplyFrom = new DateTime(2027, 3, 1);
			});
			LedgerPick("pick-2", Ben, ShiftBidApplyKinds.PositionHolder, p =>
			{
				p.RoundId = "round-2";
				p.BidderId = "round-2-" + Ben;
				p.ShiftId = 40;
				p.ShiftPositionId = 7;
				p.AppliedRef = "h-ben";
			});
			Hold("h-old", Cal, new DateTime(2026, 1, 1));
			Hold("h-ann", Ann, applyFrom, "pick-1");
			Hold("h-ben", Ben, new DateTime(2027, 3, 1), "pick-2");

			await _sut.CloseRoundAsync(As(Admin), RoundId);

			var holds = _rows.Inner.Of<WorkforcePositionHolder>().ToDictionary(h => h.Id);
			holds.Should().ContainKey("h-ben", "a later award is never removed by an earlier-effective close");
			holds["h-ben"].EffectiveTo.Should().BeNull();
			holds["h-ann"].EffectiveTo.Should().Be(new DateTime(2027, 2, 28), "the closed later round's award takes the seat from March");
			holds["h-old"].EffectiveTo.Should().Be(new DateTime(2027, 1, 31), "the seat's earlier holder ends the day before this round's award");
		}

		// ---------------------------------------------------------------- CR171 / CR175: shift picks and their voids

		private static readonly DateTime ApplyFrom = new DateTime(2027, 2, 1);

		private void ShiftRound()
		{
			_shiftRows[40] = new Shift { ShiftId = 40, DepartmentId = Dept, Name = "A shift", Personnel = new List<ShiftPerson>
			{
				new ShiftPerson { ShiftId = 40, UserId = Ann, GroupId = 1, EffectiveFrom = new DateTime(2026, 1, 1) }
			} };
			_shiftRows[41] = new Shift { ShiftId = 41, DepartmentId = Dept, Name = "B shift", Personnel = new List<ShiftPerson>() };
			Round(change: r =>
			{
				r.Kind = (int)ShiftBidRoundKinds.ShiftAssignment;
				r.TimeOffTypeId = null;
				r.ApplyFrom = ApplyFrom;
			});
			_rows.Inner.All.Add(new WorkforceBidOption { Id = "o-40", DepartmentId = Dept, RoundId = RoundId, ShiftId = 40, GroupId = 1, SortOrder = 1, CreatedOn = _clock.Now.AddDays(-1) });
			_rows.Inner.All.Add(new WorkforceBidOption { Id = "o-41", DepartmentId = Dept, RoundId = RoundId, ShiftId = 41, GroupId = 2, SortOrder = 2, CreatedOn = _clock.Now.AddDays(-1) });
			Bidder(Ann, 1, ShiftBidderStates.OnTurn, _clock.Now.AddMinutes(30));
			Bidder(Ben, 2, ShiftBidderStates.Waiting);
		}

		private Task<BidPickResult> PickShift(string user, string optionId) =>
			_sut.PickAsync(As(user), new BidPickInput { RoundId = RoundId, OptionId = optionId, RequestId = Guid.NewGuid().ToString("N") });

		private List<ShiftPerson> On(int shiftId, DateTime day) => StandingRoster.On(_shiftRows[shiftId].Personnel, day).Where(p => p.UserId == Ann).ToList();

		[Test]
		public async Task Voiding_a_pick_of_the_shift_and_group_the_member_already_held_leaves_their_assignment()
		{
			ShiftRound();

			var picked = await PickShift(Ann, "o-40");
			await _sut.VoidPickAsync(As(Admin), RoundId, picked.Pick.PickId);

			_shifts.Verify(s => s.ChangeStandingRosterAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyList<RosterChange>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
				Times.Never, "the pick changed nothing, so its void changes nothing");
			On(40, ApplyFrom).Should().ContainSingle(p => p.GroupId == 1);
			JsonConvert.DeserializeObject<ShiftBidRosterUndo>(Ledger().First(p => p.Kind == (int)ShiftBidPickKinds.Pick).RosterUndo).Shifts.Should().BeEmpty();
		}

		[Test]
		public async Task Voiding_a_shift_pick_restores_the_rows_it_replaced()
		{
			ShiftRound();

			var picked = await PickShift(Ann, "o-41");

			On(40, ApplyFrom).Should().BeEmpty();
			On(41, ApplyFrom).Should().ContainSingle(p => p.GroupId == 2);
			On(40, ApplyFrom.AddDays(-1)).Should().ContainSingle("days before the pick's day keep the old assignment");

			await _sut.VoidPickAsync(As(Admin), RoundId, picked.Pick.PickId);

			On(40, ApplyFrom).Should().ContainSingle(p => p.GroupId == 1);
			On(40, ApplyFrom.AddDays(400)).Should().ContainSingle("the restored row is open-ended again, as it was");
			On(41, ApplyFrom).Should().BeEmpty();
		}

		[Test]
		public async Task A_shift_pick_whose_rows_a_manager_changed_since_cannot_be_voided()
		{
			ShiftRound();
			var picked = await PickShift(Ann, "o-41");
			// A manager moves the member to another group of the picked shift.
			var shift = _shiftRows[41];
			shift.Personnel = StandingRoster.Plan(41, shift.Personnel, ApplyFrom.AddDays(7), new[] { RosterChange.Move(Ann, 2, 5) }).Result;

			var refused = await Refused(() => _sut.VoidPickAsync(As(Admin), RoundId, picked.Pick.PickId));

			refused.Code.Should().Be(ShiftBidCodes.CannotVoid);
			On(41, ApplyFrom.AddDays(7)).Should().ContainSingle(p => p.GroupId == 5, "the later edit stands");
			On(40, ApplyFrom).Should().BeEmpty();
		}

		// ---------------------------------------------------------------- the undo record's segments

		[Test]
		public void Roster_segments_clip_to_the_day_drop_ended_rows_and_join_back_to_back_rows_of_one_group()
		{
			var day = new DateTime(2027, 2, 1);
			var rows = new List<ShiftBidRosterRow>
			{
				new ShiftBidRosterRow { ShiftId = 40, GroupId = 1, EffectiveFrom = new DateTime(2026, 1, 1), EffectiveTo = new DateTime(2027, 1, 31) },
				new ShiftBidRosterRow { ShiftId = 40, GroupId = 2, EffectiveFrom = new DateTime(2026, 1, 1), EffectiveTo = new DateTime(2027, 2, 10) },
				new ShiftBidRosterRow { ShiftId = 40, GroupId = 2, EffectiveFrom = new DateTime(2027, 2, 11) },
				new ShiftBidRosterRow { ShiftId = 41, GroupId = 3, EffectiveFrom = new DateTime(2027, 3, 1) }
			};

			var segments = ShiftBidRosterUndo.Segments(rows, 40, day);

			segments.Should().ContainSingle();
			segments[0].GroupId.Should().Be(2);
			segments[0].EffectiveFrom.Should().Be(day);
			segments[0].EffectiveTo.Should().BeNull();
			ShiftBidRosterUndo.SameSegments(segments, ShiftBidRosterUndo.Segments(new[] { new ShiftBidRosterRow { ShiftId = 40, GroupId = 2, EffectiveFrom = day } }, 40, day))
				.Should().BeTrue();
			ShiftBidRosterUndo.SameSegments(segments, ShiftBidRosterUndo.Segments(rows, 41, day)).Should().BeFalse();
		}
	}
}
