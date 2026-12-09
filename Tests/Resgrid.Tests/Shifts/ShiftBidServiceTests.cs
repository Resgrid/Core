using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Services;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Workforce Pro SM8 bid rounds through ShiftBidService over an in-memory row store: opening places members most senior first and starts one
	/// turn; a vacation pick books SM4 time off once (a repeated request returns the first pick); full days refuse a pick and keep the turn;
	/// the sweep skips or moves a timed-out bidder with a recorded reason; closing skips everyone left with a reason (fairness); only the bidder
	/// on turn picks; a lapsed add-on is read-only; running rounds needs a seat and the permission while bidding needs neither; voiding undoes
	/// the time off and gives the member another turn; and the seniority order other modules read (SM6).
	/// </summary>
	[TestFixture]
	public class ShiftBidServiceTests
	{
		private const int Dept = 7;
		private const string Admin = "admin";
		private const string Ann = "ann";
		private const string Ben = "ben";
		private const string Cal = "cal";

		private sealed class Clock : TimeProvider
		{
			public DateTime Now;
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Now);
		}

		private ShiftLogRows _rows;
		private Clock _clock;
		private WorkforceProAccess _access;
		private Mock<ITimeOffService> _timeOff;
		private Mock<IRanksRepository> _ranks;
		private List<AuditLog> _audits;
		private List<DepartmentMember> _members;
		private ShiftBidService _sut;
		private int _requests;

		private static ShiftBidActor As(string user) => new ShiftBidActor { DepartmentId = Dept, UserId = user };

		private static WorkforceProAccess Access(WorkforceProSubscriptionStates state, params string[] seats) => new WorkforceProAccess
		{
			DepartmentId = Dept, Offered = true, State = state, Packs = 1, PackSize = 25, SeatHolderUserIds = new HashSet<string>(seats, StringComparer.OrdinalIgnoreCase)
		};

		[SetUp]
		public void SetUp()
		{
			_rows = new ShiftLogRows();
			_clock = new Clock { Now = new DateTime(2027, 1, 5, 17, 0, 0, DateTimeKind.Utc) };
			_access = Access(WorkforceProSubscriptionStates.Active, Admin);
			_audits = new List<AuditLog>();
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

			_ranks = new Mock<IRanksRepository>();
			_ranks.Setup(r => r.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<Rank>());

			var audit = new Mock<IAuditLogsRepository>();
			audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => _audits.Add(log))
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			var businessOps = new Mock<IBusinessOperationsAccessService>();

			_sut = new ShiftBidService(_rows, workforcePro.Object, flags.Object, new Mock<IPermissionsService>().Object, departments.Object, new Mock<IDepartmentGroupsService>().Object,
				new Mock<IPersonnelRolesService>().Object, _ranks.Object, new Mock<IUnitOfWork>().Object, audit.Object, new Mock<IEventAggregator>().Object,
				new Lazy<ITimeOffService>(() => _timeOff.Object), new Lazy<IShiftsService>(() => new Mock<IShiftsService>().Object),
				new Lazy<IShiftRotationService>(() => new Mock<IShiftRotationService>().Object), new Lazy<IShiftPositionsService>(() => new Mock<IShiftPositionsService>().Object),
				new Lazy<ILaborRulesService>(() => new Mock<ILaborRulesService>().Object), new Lazy<IBusinessOperationsAccessService>(() => businessOps.Object),
				new Mock<IWorkforceWorkerRepository>().Object, new Mock<IWorkforceEmploymentRepository>().Object, new Lazy<ICommunicationService>(() => new Mock<ICommunicationService>().Object),
				new Mock<IDepartmentSettingsService>().Object, new Mock<IUserProfileService>().Object, _clock);

			// Seniority dates: Ann most senior, then Ben, then Cal; the admin has none and bids last.
			Seniority(Ann, 2008);
			Seniority(Ben, 2012);
			Seniority(Cal, 2015);
		}

		private void Seniority(string user, int year) =>
			_rows.All.Add(new WorkforceMemberSeniority { Id = "sen-" + user, DepartmentId = Dept, UserId = user, SeniorityDate = new DateTime(year, 4, 1), CreatedOn = _clock.Now, UpdatedOn = _clock.Now });

		private WorkforceBidRound Draft(Action<WorkforceBidRound> change = null)
		{
			var round = new WorkforceBidRound
			{
				Id = "round-1", DepartmentId = Dept, Name = "Summer vacation", Kind = (int)ShiftBidRoundKinds.Vacation, Status = (int)ShiftBidRoundStatuses.Draft,
				OrderMode = (int)ShiftBidOrderModes.Seniority, LaneMode = (int)ShiftBidLaneModes.None, AudienceKind = (int)ShiftBidAudienceKinds.Department, TurnMinutes = 60,
				TimeoutBehavior = (int)ShiftBidTimeoutBehaviors.Skip, PicksPerMember = 1, PeriodStart = new DateTime(2027, 2, 1), PeriodEnd = new DateTime(2027, 2, 28), TimeOffTypeId = 3,
				MinDaysPerPick = 1, MaxDaysPerPick = 7, SlotScope = (int)ShiftBidSlotScopes.Department, SlotLimitPerDay = 1, CountExistingTimeOff = false, Notify = false,
				CreatedOn = _clock.Now, CreatedBy = Admin, UpdatedOn = _clock.Now
			};
			change?.Invoke(round);
			_rows.All.Add(round);
			return round;
		}

		private List<WorkforceBidder> Bidders() => _rows.Of<WorkforceBidder>().OrderBy(b => b.Position).ToList();
		private WorkforceBidder BidderOf(string user) => _rows.Of<WorkforceBidder>().Single(b => b.UserId == user);
		private List<WorkforceBidPick> Ledger() => _rows.Of<WorkforceBidPick>().OrderBy(p => p.Sequence).ToList();
		private WorkforceBidRound Stored() => _rows.Of<WorkforceBidRound>().Single();

		private Task<BidPickResult> Pick(string user, int firstDay, int lastDay, string requestId = null) => _sut.PickAsync(As(user), new BidPickInput
		{
			RoundId = "round-1", StartDate = new DateTime(2027, 2, firstDay), EndDate = new DateTime(2027, 2, lastDay), RequestId = requestId ?? Guid.NewGuid().ToString("N")
		});

		private static async Task<ShiftBidException> Refused(Func<Task> action)
		{
			try { await action(); }
			catch (ShiftBidException ex) { return ex; }
			throw new AssertionException("expected a ShiftBidException");
		}

		// ---------------------------------------------------------------- opening

		[Test]
		public async Task Opening_places_members_most_senior_first_and_starts_one_turn()
		{
			Draft();

			var round = await _sut.OpenRoundAsync(As(Admin), "round-1");

			round.Status.Should().Be((int)ShiftBidRoundStatuses.Running);
			Bidders().Select(b => (b.UserId, b.Position)).Should().Equal((Ann, 1), (Ben, 2), (Cal, 3), (Admin, 4));
			BidderOf(Ann).State.Should().Be((int)ShiftBidderStates.OnTurn);
			BidderOf(Ann).TurnDueOn.Should().Be(_clock.Now.AddMinutes(60));
			Bidders().Count(b => b.IsOnTurn).Should().Be(1, "one order for everyone means one turn at a time");
			_audits.Select(a => a.LogType).Should().Contain((int)AuditLogTypes.WorkforceBidRoundOpened);
		}

		// ---------------------------------------------------------------- picks

		[Test]
		public async Task A_vacation_pick_books_time_off_once_and_a_repeated_request_returns_the_first_pick()
		{
			Draft();
			await _sut.OpenRoundAsync(As(Admin), "round-1");

			var first = await Pick(Ann, 1, 3, "req-1");
			var again = await Pick(Ann, 1, 3, "req-1");

			_timeOff.Verify(t => t.GrantBidAsync(Dept, Ann, 3, new DateTime(2027, 2, 1), new DateTime(2027, 2, 3), WorkforceBidPick.ApplyKey(first.Pick.PickId), Ann, It.IsAny<CancellationToken>()),
				Times.Once);
			again.Pick.PickId.Should().Be(first.Pick.PickId, "the same request id returns the pick it recorded");
			Ledger().Where(p => p.Kind == (int)ShiftBidPickKinds.Pick).Should().ContainSingle()
				.Which.AppliedKind.Should().Be((int)ShiftBidApplyKinds.TimeOff);
			BidderOf(Ann).State.Should().Be((int)ShiftBidderStates.Done, "her one pick is used");
			BidderOf(Ann).LastReason.Should().Be((int)ShiftBidReasons.PicksUsed);
			BidderOf(Ben).State.Should().Be((int)ShiftBidderStates.OnTurn, "the next most senior member's turn starts");
		}

		[Test]
		public async Task A_full_day_refuses_the_pick_with_its_days_and_the_turn_stays()
		{
			Draft();
			await _sut.OpenRoundAsync(As(Admin), "round-1");
			await Pick(Ann, 1, 3);

			var refused = await Refused(() => Pick(Ben, 3, 4));

			refused.Code.Should().Be(ShiftBidCodes.SlotsFull);
			refused.StatusCode.Should().Be(409);
			refused.FullDays.Should().Equal(new DateTime(2027, 2, 3));
			BidderOf(Ben).State.Should().Be((int)ShiftBidderStates.OnTurn, "a refused pick does not use the turn");
			_timeOff.Verify(t => t.GrantBidAsync(Dept, Ben, It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

			await Pick(Ben, 4, 5);
			BidderOf(Ben).State.Should().Be((int)ShiftBidderStates.Done);
		}

		[Test]
		public async Task Only_the_bidder_on_turn_can_pick()
		{
			Draft();
			await _sut.OpenRoundAsync(As(Admin), "round-1");

			var refused = await Refused(() => Pick(Ben, 10, 12));

			refused.Code.Should().Be(ShiftBidCodes.NotYourTurn);
			Ledger().Should().BeEmpty();
		}

		// ---------------------------------------------------------------- timeouts and fairness

		[Test]
		public async Task A_timed_out_turn_is_skipped_with_a_reason_and_the_next_bidder_starts()
		{
			Draft();
			await _sut.OpenRoundAsync(As(Admin), "round-1");
			_clock.Now = _clock.Now.AddMinutes(61);

			var sweep = await _sut.SweepAsync(Dept, _clock.Now);

			sweep.TimedOut.Should().Be(1);
			sweep.TurnsStarted.Should().Be(1);
			BidderOf(Ann).State.Should().Be((int)ShiftBidderStates.Skipped);
			BidderOf(Ann).LastReason.Should().Be((int)ShiftBidReasons.TimedOut);
			Ledger().Should().ContainSingle(p => p.Kind == (int)ShiftBidPickKinds.Skip && p.UserId == Ann && p.Reason == (int)ShiftBidReasons.TimedOut);
			BidderOf(Ben).State.Should().Be((int)ShiftBidderStates.OnTurn);
			ShiftBidRules.SkippedWithoutReason(Bidders(), Ledger()).Should().BeEmpty();

			(await _sut.SweepAsync(Dept, _clock.Now)).TimedOut.Should().Be(0, "a second sweep in the same minute finds nothing due");
		}

		[Test]
		public async Task Move_to_end_gives_a_timed_out_bidder_one_more_turn_after_everyone_else()
		{
			Draft(r => r.TimeoutBehavior = (int)ShiftBidTimeoutBehaviors.MoveToEnd);
			await _sut.OpenRoundAsync(As(Admin), "round-1");
			_clock.Now = _clock.Now.AddMinutes(61);

			await _sut.SweepAsync(Dept, _clock.Now);

			BidderOf(Ann).State.Should().Be((int)ShiftBidderStates.Waiting);
			BidderOf(Ann).MovedToEnd.Should().BeTrue();
			BidderOf(Ann).Position.Should().Be(5, "after the last bidder");
			Ledger().Should().ContainSingle(p => p.UserId == Ann && p.Kind == (int)ShiftBidPickKinds.Skip && p.Reason == (int)ShiftBidReasons.MovedToEnd);

			await _sut.FinishTurnAsync(As(Ben), "round-1");
			await _sut.FinishTurnAsync(As(Cal), "round-1");
			await _sut.FinishTurnAsync(As(Admin), "round-1");
			BidderOf(Ann).State.Should().Be((int)ShiftBidderStates.OnTurn, "her second turn comes after everyone else");

			_clock.Now = _clock.Now.AddMinutes(61);
			await _sut.SweepAsync(Dept, _clock.Now);

			BidderOf(Ann).State.Should().Be((int)ShiftBidderStates.Skipped, "a bidder moves to the end only once");
			BidderOf(Ann).LastReason.Should().Be((int)ShiftBidReasons.TimedOut);
			Stored().Status.Should().Be((int)ShiftBidRoundStatuses.Closed, "everyone is finished");
			ShiftBidRules.SkippedWithoutReason(Bidders(), Ledger()).Should().BeEmpty();
		}

		[Test]
		public async Task Closing_skips_everyone_left_with_a_recorded_reason()
		{
			Draft();
			await _sut.OpenRoundAsync(As(Admin), "round-1");
			await Pick(Ann, 1, 2);

			await _sut.CloseRoundAsync(As(Admin), "round-1");

			Stored().Status.Should().Be((int)ShiftBidRoundStatuses.Closed);
			Bidders().Where(b => b.UserId != Ann).Should().OnlyContain(b => b.State == (int)ShiftBidderStates.Skipped && b.LastReason == (int)ShiftBidReasons.RoundClosed);
			ShiftBidRules.SkippedWithoutReason(Bidders(), Ledger()).Should().BeEmpty("nobody is passed over without a ledger row saying why");
			_audits.Select(a => a.LogType).Should().Contain((int)AuditLogTypes.WorkforceBidRoundClosed);
		}

		// ---------------------------------------------------------------- gate

		[Test]
		public async Task After_a_lapse_the_round_reads_but_takes_no_picks()
		{
			Draft();
			await _sut.OpenRoundAsync(As(Admin), "round-1");
			_access = Access(WorkforceProSubscriptionStates.None, Admin);

			var turn = await _sut.GetTurnAsync(As(Ann), "round-1");
			var refused = await Refused(() => Pick(Ann, 1, 2));

			turn.MyTurn.Should().BeTrue();
			turn.Access.Writable.Should().BeFalse();
			refused.StatusCode.Should().Be(402);
			refused.Code.Should().Be(ShiftBidCodes.WorkforceProRequired);
			(await _sut.SweepAsync(Dept, _clock.Now.AddDays(2))).TimedOut.Should().Be(0, "timers stop while the add-on is not licensed");
		}

		[Test]
		public async Task Running_a_round_needs_a_seat_and_the_permission_while_bidding_needs_neither()
		{
			Draft();
			_access = Access(WorkforceProSubscriptionStates.Active);

			(await Refused(() => _sut.OpenRoundAsync(As(Admin), "round-1"))).Code.Should().Be(ShiftBidCodes.SeatRequired);

			_access = Access(WorkforceProSubscriptionStates.Active, Admin, Ben);
			(await Refused(() => _sut.OpenRoundAsync(As(Ben), "round-1"))).Code.Should().Be(ShiftBidCodes.PermissionRequired, "a seat alone does not run rounds");

			await _sut.OpenRoundAsync(As(Admin), "round-1");
			var picked = await Pick(Ann, 1, 2);
			picked.Pick.Should().NotBeNull("members bid without a seat");
		}

		// ---------------------------------------------------------------- void

		[Test]
		public async Task Voiding_a_pick_cancels_its_time_off_and_gives_the_member_another_turn()
		{
			Draft();
			await _sut.OpenRoundAsync(As(Admin), "round-1");
			var picked = await Pick(Ann, 1, 3);

			await _sut.VoidPickAsync(As(Admin), "round-1", picked.Pick.PickId);

			_timeOff.Verify(t => t.RevokeBidAsync(Dept, WorkforceBidPick.ApplyKey(picked.Pick.PickId), Admin, It.IsAny<CancellationToken>()), Times.Once);
			ShiftBidRules.LivePicks(Ledger()).Should().BeEmpty();
			Ledger().Should().ContainSingle(p => p.Kind == (int)ShiftBidPickKinds.Void && p.VoidsPickId == picked.Pick.PickId && p.Reason == (int)ShiftBidReasons.VoidedByManager);
			BidderOf(Ann).State.Should().Be((int)ShiftBidderStates.Waiting);
			BidderOf(Ann).PicksMade.Should().Be(0);
			BidderOf(Ann).Position.Should().Be(5, "she bids again at the end of the order");
			_audits.Select(a => a.LogType).Should().Contain((int)AuditLogTypes.WorkforceBidPickOverridden);
		}

		// ---------------------------------------------------------------- seniority order (SM6 reads it)

		[Test]
		public async Task The_seniority_order_puts_rank_first_when_asked_and_leaves_out_members_not_requested()
		{
			_ranks.Setup(r => r.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<Rank>
			{
				new Rank { RankId = 1, DepartmentId = Dept, Name = "Captain", SortWeight = 1 }, new Rank { RankId = 2, DepartmentId = Dept, Name = "Firefighter", SortWeight = 2 }
			});
			_members.Single(m => m.UserId == Cal).RankId = 1;
			_members.Single(m => m.UserId == Ann).RankId = 2;

			var bySeniority = await _sut.GetSeniorityOrderAsync(Dept, new[] { Cal, Ann, Ben });
			var rankFirst = await _sut.GetSeniorityOrderAsync(Dept, new[] { Cal, Ann, Ben, "former-member" }, rankFirst: true);

			bySeniority.Select(s => (s.UserId, s.Position)).Should().Equal((Ann, 1), (Ben, 2), (Cal, 3));
			rankFirst.Select(s => s.UserId).Should().Equal(Cal, Ann, Ben, "former-member");
			rankFirst[0].RankName.Should().Be("Captain");
			rankFirst[0].RankOrder.Should().Be(1);
			rankFirst[0].DateSource.Should().Be(SeniorityDateSources.Manual);
			rankFirst[3].SeniorityDate.Should().BeNull("someone who is not an active member has no date and sorts last");
		}
	}
}
