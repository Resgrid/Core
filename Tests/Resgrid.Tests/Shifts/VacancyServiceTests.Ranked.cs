using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ShiftCallbacks;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Hiring;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Workforce Pro SM6 on SM5 campaigns: the vacancy service over the real ranking-list service (in-memory repositories). Ranked starts (list
	/// order, one member a wave, exempt and skipped members charged with the reason, a sealed snapshot), decline / no answer / accept charges,
	/// overtime postings (bids, the award at close in list order after checking again), multi-vacancy batches (one message, an accept withdraws
	/// the other seats, a refusal charged once at the most hours), forced hire (the next member, a chosen member with an override reason, the
	/// labor gate), escalation, auto-start, and a lapse (ranked refused, first-come still free).
	/// </summary>
	public partial class VacancyServiceTests
	{
		private FakeCallbackLists _hiringLists;
		private FakeCallbackListMembers _hiringConfig;
		private FakeCallbackLedger _ledger;
		private FakeCallbackSnapshots _snapshots;
		private Mock<IWorkforceProAccessService> _access;
		private Mock<ICallbackSenioritySource> _seniority;
		private CallbackListService _hiring;
		private WorkforceProSubscriptionStates _proState;
		private bool _proOffered;
		private HashSet<string> _seats;
		private Dictionary<string, DateTime?> _seniorityDates;

		/// <summary>Called from SetUp before the vacancy service is built: the ranking-list service shares the vacancy fakes and mocks.</summary>
		private void SetUpHiring()
		{
			_hiringLists = new FakeCallbackLists();
			_hiringConfig = new FakeCallbackListMembers();
			_ledger = new FakeCallbackLedger();
			_snapshots = new FakeCallbackSnapshots();
			_proState = WorkforceProSubscriptionStates.Active;
			_proOffered = true;
			_seats = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Admin };
			_seniorityDates = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);

			_access = new Mock<IWorkforceProAccessService>();
			_access.Setup(a => a.GetAccessAsync(It.IsAny<int>())).ReturnsAsync((int departmentId) => new WorkforceProAccess
			{
				DepartmentId = departmentId, Offered = _proOffered, State = _proState, Packs = 1, PackSize = 10,
				SeatHolderUserIds = new HashSet<string>(_seats, StringComparer.OrdinalIgnoreCase)
			});
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceHiringAssistant, It.IsAny<int>()))
				.ReturnsAsync(new FeatureFlagEvaluation { Key = FeatureFlagKeys.WorkforceHiringAssistant, IsEnabled = true });
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(() => _active.Concat(new[] { Admin })
				.Distinct(StringComparer.OrdinalIgnoreCase).Select(u => new DepartmentMember { DepartmentId = Dept, UserId = u, IsAdmin = u == Admin }).ToList());

			// By seniority date (none last), then user id.
			_seniority = new Mock<ICallbackSenioritySource>();
			_seniority.Setup(s => s.GetSeniorityOrderAsync(Dept, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, IReadOnlyCollection<string> userIds, bool _, CancellationToken _) =>
				{
					var ordered = userIds.Select(u => new CallbackSeniorityStanding
						{
							UserId = u, SeniorityDate = _seniorityDates.TryGetValue(u, out var date) ? date : null, DateSource = "profile"
						})
						.OrderBy(s => s.SeniorityDate ?? DateTime.MaxValue).ThenBy(s => s.UserId, StringComparer.OrdinalIgnoreCase).ToList();
					for (var i = 0; i < ordered.Count; i++)
						ordered[i].Position = i + 1;
					return ordered;
				});

			_hiring = new CallbackListService(_hiringLists, _hiringConfig, _ledger, new FakeCallbackCheckpoints(), _snapshots, _vacancyRows, _offerRows, _campaignRows,
				_access.Object, _flags.Object, _departments.Object, _groups.Object, _roles.Object, _permissions.Object, _shifts.Object, _events.Object, _seniority.Object,
				new Mock<ICallbackHoursSource>().Object, new Lazy<IShiftPositionsService>(() => _positions.Object),
				new Lazy<IMemberAvailabilityService>(() => _availability.Object));
		}

		// ---------------------------------------------------------------- SM6 helpers

		private void Ranked(string userId, int year)
		{
			Member(userId, "Ff " + userId, Station1);
			_seniorityDates[userId] = new DateTime(year, 1, 1);
		}

		private static CallbackListPolicy Rotation(Action<CallbackListPolicy> change = null)
		{
			var policy = new CallbackListPolicy { Style = (int)CallbackListStyles.Rotating, RoleIds = { Firefighter } };
			change?.Invoke(policy);
			return policy;
		}

		private static CallbackListPolicy Mandatory() => new CallbackListPolicy
		{
			Style = (int)CallbackListStyles.Seniority,
			FillKinds = (int)CallbackFillKinds.Mandatory,
			RoleIds = { Firefighter }
		};

		private async Task<CallbackList> ListAsync(CallbackListPolicy policy, string name = "Overtime", int priority = 0)
		{
			var outcome = await _hiring.SaveListAsync(Dept, new CallbackListInput { Name = name, Priority = priority, Policy = policy }, As(Admin));
			outcome.Error.Should().Be(HiringErrors.None, string.Join(",", outcome.PolicyErrors));
			return outcome.Value;
		}

		private static RankedCampaignRequest Request(params StaffingVacancy[] vacancies) => new RankedCampaignRequest
		{
			DepartmentId = Dept,
			StaffingVacancyIds = vacancies.Select(v => v.StaffingVacancyId).ToList()
		};

		private async Task<List<VacancyCampaign>> StartRankedAsync(RankedCampaignRequest request)
		{
			var outcome = await _service.StartRankedCampaignAsync(request, As(Admin));
			outcome.Error.Should().Be(HiringErrors.None, outcome.VacancyError.ToString());
			return outcome.Value;
		}

		private StaffingVacancy Seat(DateTime starts, int hours) => _vacancyRows.InsertAsync(new StaffingVacancy
		{
			DepartmentId = Dept,
			ShiftId = ShiftId,
			ShiftDayId = DayId,
			RoleId = Firefighter,
			DepartmentGroupId = Station1,
			StartsOnUtc = starts,
			EndsOnUtc = starts.AddHours(hours),
			Cause = (int)VacancyCauses.Absence,
			Source = (int)VacancySources.Manual,
			Status = (int)VacancyStatuses.Open,
			CreatedOn = DateTime.UtcNow.AddHours(-1)
		}, CancellationToken.None, true).Result;

		private VacancyOffer OfferOf(string userId, StaffingVacancy vacancy) =>
			_offerRows.All.Single(o => o.UserId == userId && o.StaffingVacancyId == vacancy.StaffingVacancyId);

		private VacancyCampaign CampaignOf(VacancyCampaign campaign) => _campaignRows.All.Single(c => c.VacancyCampaignId == campaign.VacancyCampaignId);

		private StaffingVacancy Fresh(StaffingVacancy vacancy) => _vacancyRows.All.Single(v => v.StaffingVacancyId == vacancy.StaffingVacancyId);

		private async Task<OfferResponseOutcomes> AnswerAsync(string userId, bool accept, StaffingVacancy vacancy = null)
		{
			var offer = vacancy == null ? OfferOf(userId) : OfferOf(userId, vacancy);
			return (await _service.RespondAsync(Dept, offer.VacancyOfferId, userId, accept, OutreachResponseChannels.Web)).Outcome;
		}

		/// <summary>Runs the worker when the campaign's next wave is due.</summary>
		private async Task NextWaveAsync(VacancyCampaign campaign)
		{
			var due = CampaignOf(campaign).NextWaveOnUtc;
			due.Should().NotBeNull("the campaign has another wave");
			await _service.RunAsync(due.Value.AddSeconds(1));
		}

		/// <summary>The ledger's outcome rows (membership placements and removals left out).</summary>
		private List<CallbackListCharge> Charges(int callbackListId, string userId = null) => _ledger.All
			.Where(r => r.CallbackListId == callbackListId && r.Kind != (int)CallbackChargeKinds.Placed && r.Kind != (int)CallbackChargeKinds.Removed &&
			            (userId == null || r.UserId == userId))
			.ToList();

		private static DateTime NextMinuteWhere(Func<int, bool> minute)
		{
			var tick = DateTime.UtcNow.AddMinutes(1);
			while (!minute(tick.Minute))
				tick = tick.AddMinutes(1);
			return tick;
		}

		/// <summary>The escalation notice (SM5's own unfilled alert goes to the same managers with another title).</summary>
		private static bool IsEscalationNotice(string title) => title == ShiftCallbacksText.Get("Notice.Escalation.Title", CultureInfo.GetCultureInfo("en"));

		// ---------------------------------------------------------------- ranked starts and outcomes

		[Test]
		public async Task Ranked_start_offers_the_list_in_order_one_member_a_wave_and_charges_every_skip_with_its_reason()
		{
			Ranked("r5", 1999);
			Ranked("r1", 2001);
			Ranked("r6", 2003);
			Ranked("r2", 2005);
			Ranked("r3", 2010);
			var list = await ListAsync(Rotation());
			(await _hiring.SetMemberAsync(Dept, list.CallbackListId, "r5", 1, true, (int)CallbackExemptReasons.Training, As(Admin))).Error.Should().Be(HiringErrors.None);
			var vacancy = Vacancy();
			_leaves.Add(new MemberLeavePeriod { DepartmentId = Dept, UserId = "r6", StartsOn = _start.AddDays(-1), EndsOn = _start.AddDays(3) });

			var preview = await _service.PreviewRankedCampaignAsync(Request(vacancy), Admin);

			preview.Error.Should().Be(HiringErrors.None);
			preview.Value.List.CallbackListId.Should().Be(list.CallbackListId);
			preview.Value.Mode.Should().Be((int)VacancyCampaignModes.Ranked);
			preview.Value.Candidates.Select(c => c.UserId).Should().Equal("r1", "r2", "r3");
			preview.Value.Candidates.Select(c => c.Wave).Should().Equal(1, 2, 3);
			preview.Value.Skipped.ToDictionary(c => c.UserId, c => c.SkipReason).Should().BeEquivalentTo(new Dictionary<string, VacancySkipReasons>
			{
				["r5"] = VacancySkipReasons.Exempt,
				["r6"] = VacancySkipReasons.OnLeave
			});
			_campaignRows.All.Should().BeEmpty("a preview writes nothing");
			_snapshots.All.Should().BeEmpty();

			var campaign = (await StartRankedAsync(Request(vacancy))).Single();

			campaign.Mode.Should().Be((int)VacancyCampaignModes.Ranked);
			campaign.CallbackListId.Should().Be(list.CallbackListId);
			campaign.FillKind.Should().Be((int)CallbackFillKinds.Voluntary);
			campaign.WaveSize.Should().Be(VacancyService.RankedWaveSize);
			campaign.BatchKey.Should().BeNull();
			var snapshot = _snapshots.All.Should().ContainSingle().Subject;
			snapshot.Purpose.Should().Be((int)CallbackSnapshotPurposes.CampaignStart);
			snapshot.VacancyCampaignId.Should().Be(campaign.VacancyCampaignId);
			snapshot.StaffingVacancyId.Should().Be(vacancy.StaffingVacancyId);
			campaign.CallbackListSnapshotId.Should().Be(snapshot.CallbackListSnapshotId);

			var offers = _offerRows.All.OrderBy(o => o.ListRank).ToList();
			offers.Select(o => o.UserId).Should().Equal("r5", "r1", "r6", "r2", "r3");
			offers.Select(o => o.ListRank).Should().Equal(1, 2, 3, 4, 5);
			offers.Select(o => (VacancyOfferStatuses)o.Status).Should().Equal(VacancyOfferStatuses.Skipped, VacancyOfferStatuses.Sent, VacancyOfferStatuses.Skipped,
				VacancyOfferStatuses.Queued, VacancyOfferStatuses.Queued);
			offers.Select(o => o.Wave).Should().Equal(0, 1, 0, 2, 3);
			offers.Should().OnlyContain(o => o.CallbackListId == list.CallbackListId && o.CallbackListSnapshotId == snapshot.CallbackListSnapshotId);
			_sent.Select(s => s.UserId).Should().Equal("r1");

			var skips = Charges(list.CallbackListId).Where(r => r.Kind == (int)CallbackChargeKinds.Skipped).ToList();
			skips.ToDictionary(r => r.UserId, r => r.ReasonCode).Should().BeEquivalentTo(new Dictionary<string, int?>
			{
				["r5"] = (int)VacancySkipReasons.Exempt,
				["r6"] = (int)VacancySkipReasons.OnLeave
			});
			skips.Should().OnlyContain(r => r.Hours == 0m && !r.Moves && r.VacancyCampaignId == campaign.VacancyCampaignId &&
			                                r.CallbackListSnapshotId == snapshot.CallbackListSnapshotId && r.ActorUserId == Admin);
			var offered = Charges(list.CallbackListId).Should().ContainSingle(r => r.Kind == (int)CallbackChargeKinds.Offered).Subject;
			offered.UserId.Should().Be("r1");
			offered.VacancyOfferId.Should().Be(OfferOf("r1").VacancyOfferId);
			offered.Moves.Should().BeFalse("an offer alone does not move a member under the default policy");

			// One member a wave, in list order.
			await NextWaveAsync(campaign);
			_sent.Select(s => s.UserId).Should().Equal("r1", "r2");
			await NextWaveAsync(campaign);
			_sent.Select(s => s.UserId).Should().Equal("r1", "r2", "r3");
		}

		[Test]
		public async Task Decline_no_answer_and_accept_are_charged_on_the_list_and_move_the_rotation()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			Ranked("r3", 2010);
			var list = await ListAsync(Rotation());
			var vacancy = Vacancy();
			var campaign = (await StartRankedAsync(Request(vacancy))).Single();

			(await AnswerAsync("r1", false)).Should().Be(OfferResponseOutcomes.Declined);
			await NextWaveAsync(campaign);
			var second = OfferOf("r2");
			second.Status.Should().Be((int)VacancyOfferStatuses.Sent);
			await _service.RunAsync(second.ExpiresOn.Value.AddMinutes(1));
			OfferOf("r2").Status.Should().Be((int)VacancyOfferStatuses.NoAnswer);
			if (OfferOf("r3").Status == (int)VacancyOfferStatuses.Queued)
				await NextWaveAsync(campaign);
			(await AnswerAsync("r3", true)).Should().Be(OfferResponseOutcomes.Filled);

			var rows = Charges(list.CallbackListId).Where(r => r.Kind != (int)CallbackChargeKinds.Offered).ToList();
			rows.Select(r => (r.UserId, (CallbackChargeKinds)r.Kind)).Should().Equal(("r1", CallbackChargeKinds.Declined), ("r2", CallbackChargeKinds.NoAnswer),
				("r3", CallbackChargeKinds.Accepted));
			rows[0].Moves.Should().BeTrue();
			rows[0].Hours.Should().Be(0m, "refusals carry no hours under the default policy");
			rows[0].ActorUserId.Should().Be("r1");
			rows[1].Moves.Should().BeFalse("no answer does not move the member under the default policy");
			rows[1].ActorUserId.Should().BeNull("the worker timed the offer out");
			rows[2].Moves.Should().BeTrue();
			rows[2].Hours.Should().Be(24m, "an accept is charged the seat's actual hours");
			rows.Should().OnlyContain(r => r.VacancyCampaignId == campaign.VacancyCampaignId && r.StaffingVacancyId == vacancy.StaffingVacancyId && r.Flags == 0 &&
			                               r.CallbackListSnapshotId == campaign.CallbackListSnapshotId && r.VacancyOfferId == OfferOf(r.UserId).VacancyOfferId);
			Charges(list.CallbackListId).Where(r => r.Kind == (int)CallbackChargeKinds.Offered).Select(r => r.UserId).Should().Equal("r1", "r2", "r3");

			var detail = await _hiring.GetListAsync(Dept, list.CallbackListId, Admin);
			detail.Value.Ranking.Select(l => l.UserId).Should().Equal(new[] { "r2", "r1", "r3" }, "a decline and an accept rotate the member to the bottom");
			Fresh(vacancy).FilledByUserId.Should().Be("r3");
			CampaignOf(campaign).Status.Should().Be((int)VacancyCampaignStatuses.Filled);
		}

		// ---------------------------------------------------------------- postings

		[Test]
		public async Task A_posting_takes_bids_until_it_closes_then_list_order_awards_the_seat_after_checking_again()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			Ranked("r3", 2010);
			Ranked("r4", 2015);
			var list = await ListAsync(Rotation());
			var vacancy = Vacancy();
			var request = Request(vacancy);
			request.Mode = (int)VacancyCampaignModes.Posting;
			request.PostingMinutes = 60;

			var campaign = (await StartRankedAsync(request)).Single();

			campaign.Mode.Should().Be((int)VacancyCampaignModes.Posting);
			campaign.PostingClosesOnUtc.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(60), TimeSpan.FromMinutes(1));
			_offerRows.All.Should().OnlyContain(o => o.Wave == 1 && o.Status == (int)VacancyOfferStatuses.Sent, "a posting offers everyone at once");
			_sent.Select(s => s.UserId).Should().BeEquivalentTo("r1", "r2", "r3", "r4");

			(await AnswerAsync("r4", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			(await AnswerAsync("r2", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			(await AnswerAsync("r1", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			(await AnswerAsync("r3", false)).Should().Be(OfferResponseOutcomes.Declined);
			(await AnswerAsync("r2", true)).Should().Be(OfferResponseOutcomes.BidRecorded, "a standing bid answers the same again");
			(await AnswerAsync("r2", false)).Should().Be(OfferResponseOutcomes.AlreadyAnswered, "a decline does not withdraw a bid");
			OfferOf("r2").Status.Should().Be((int)VacancyOfferStatuses.Bid);
			_log.Snapshot().Count(r => r.Action == (int)VacancyOfferActions.Bid).Should().Be(3);
			Fresh(vacancy).Status.Should().Be((int)VacancyStatuses.Offering, "nobody is awarded before bidding closes");

			await _service.RunAsync(campaign.PostingClosesOnUtc.Value.AddMinutes(-5));
			CampaignOf(campaign).IsRunning.Should().BeTrue("a posting stays open until bidding closes");

			// r1 is rostered over the seat after bidding: the award checks again and passes them over with the reason.
			_segments.Add(new RosterSegment
			{
				DepartmentId = Dept, UserId = "r1", StartsOnUtc = _start.AddHours(-2), EndsOnUtc = _start.AddHours(2), State = RosterSegmentStates.Confirmed
			});
			await _service.RunAsync(campaign.PostingClosesOnUtc.Value.AddMinutes(1));

			Fresh(vacancy).FilledByUserId.Should().Be("r2");
			CampaignOf(campaign).Status.Should().Be((int)VacancyCampaignStatuses.Filled);
			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.NotAwarded);
			OfferOf("r2").Status.Should().Be((int)VacancyOfferStatuses.Accepted);
			OfferOf("r4").Status.Should().Be((int)VacancyOfferStatuses.NotAwarded);
			var log = _log.Snapshot();
			log.Should().Contain(r => r.Action == (int)VacancyOfferActions.Awarded && r.UserId == "r2");
			log.Single(r => r.Action == (int)VacancyOfferActions.NotAwarded && r.UserId == "r1").ReasonCode.Should().Be((int)VacancySkipReasons.Conflict);
			log.Single(r => r.Action == (int)VacancyOfferActions.NotAwarded && r.UserId == "r4").ReasonCode.Should().Be((int)VacancySkipReasons.OutrankedBid);

			var rows = Charges(list.CallbackListId).Where(r => r.Kind != (int)CallbackChargeKinds.Offered).ToList();
			rows.Select(r => (r.UserId, (CallbackChargeKinds)r.Kind)).Should().Equal(("r3", CallbackChargeKinds.Declined), ("r1", CallbackChargeKinds.Skipped),
				("r2", CallbackChargeKinds.Accepted));
			rows.Should().OnlyContain(r => (r.Flags & (int)CallbackChargeFlags.Posting) != 0);
			rows.Single(r => r.UserId == "r1").ReasonCode.Should().Be((int)VacancySkipReasons.Conflict);
			rows.Single(r => r.UserId == "r2").Hours.Should().Be(24m);
			Charges(list.CallbackListId, "r4").Should().OnlyContain(r => r.Kind == (int)CallbackChargeKinds.Offered, "an outranked bid is not a refusal");
		}

		// ---------------------------------------------------------------- batches

		[Test]
		public async Task A_batch_messages_each_member_once_an_accept_withdraws_their_other_seats_and_a_refusal_is_charged_once_at_the_most_hours()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			Ranked("r3", 2010);
			var list = await ListAsync(Rotation(p => p.DeclinedHours = (int)CallbackHoursCharges.HighestOffered));
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 36);

			var campaigns = await StartRankedAsync(Request(first, second));

			campaigns.Should().HaveCount(2);
			var batchKey = campaigns[0].BatchKey;
			batchKey.Should().NotBeNullOrWhiteSpace();
			campaigns.Should().OnlyContain(c => c.BatchKey == batchKey && c.CallbackListId == list.CallbackListId);
			_snapshots.All.Select(s => s.VacancyCampaignId).Should().BeEquivalentTo(campaigns.Select(c => (int?)c.VacancyCampaignId), "a sealed ranking per campaign");
			_sent.Select(s => s.UserId).Should().Equal(new[] { "r1" }, "the member hears once about the whole batch");
			OfferOf("r1", second).Status.Should().Be((int)VacancyOfferStatuses.Sent);
			OfferOf("r1", second).ChannelsSent.Should().Be(0, "the second seat opens without a message");
			(await _service.GetBatchOffersAsync(Dept, batchKey, "R1")).Select(m => m.Vacancy.StaffingVacancyId).Should()
				.Equal(first.StaffingVacancyId, second.StaffingVacancyId);
			(await _service.GetBatchOffersAsync(Dept, batchKey, "r2")).Should().BeEmpty("r2's wave has not come");

			// r1 declines one seat: every seat of the batch is declined, charged once at the longest seat's hours.
			(await AnswerAsync("r1", false, first)).Should().Be(OfferResponseOutcomes.Declined);
			OfferOf("r1", second).Status.Should().Be((int)VacancyOfferStatuses.Declined);
			var refusal = Charges(list.CallbackListId, "r1").Where(r => r.Kind == (int)CallbackChargeKinds.Declined).Should().ContainSingle().Subject;
			refusal.Hours.Should().Be(36m);
			Charges(list.CallbackListId, "r1").Count(r => r.Kind == (int)CallbackChargeKinds.Offered).Should().Be(1, "the silent seat is not a second offer");

			// r2's wave: told once about both seats; accepting the second withdraws the first.
			await NextWaveAsync(campaigns[0]);
			_sent.Select(s => s.UserId).Should().Equal(new[] { "r1", "r2" }, "r2 hears once about both seats");
			(await AnswerAsync("r2", true, second)).Should().Be(OfferResponseOutcomes.Filled);

			OfferOf("r2", first).Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			Fresh(second).FilledByUserId.Should().Be("r2");
			Fresh(first).IsOpen.Should().BeTrue("the other seat is still offered");
			Charges(list.CallbackListId, "r2").Where(r => r.Kind != (int)CallbackChargeKinds.Offered).Select(r => (CallbackChargeKinds)r.Kind).Should()
				.Equal(CallbackChargeKinds.Accepted);
			Charges(list.CallbackListId, "r2").Single(r => r.Kind == (int)CallbackChargeKinds.Accepted).Hours.Should().Be(36m);
			(await _service.GetBatchOffersAsync(Dept, batchKey, "r2")).Should().BeEmpty("a member holds one seat of a batch");
		}

		// ---------------------------------------------------------------- forced hire

		[Test]
		public async Task Forced_hire_takes_the_next_member_passing_over_who_cannot_sit_with_the_reason_and_charges_no_hours()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			Ranked("r3", 2010);
			var mandatory = await ListAsync(Mandatory(), "Mandatory");
			var vacancy = Vacancy();
			_leaves.Add(new MemberLeavePeriod { DepartmentId = Dept, UserId = "r1", StartsOn = _start.AddDays(-1), EndsOn = _start.AddDays(3) });
			var request = new ForcedHireRequest { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId };

			var preview = await _service.PreviewForcedHireAsync(request, Admin);

			preview.Error.Should().Be(HiringErrors.None);
			preview.Value.UserId.Should().Be("r2");
			preview.Value.ListPosition.Should().Be(2);
			preview.Value.PassedOver.Should().ContainSingle(p => p.UserId == "r1" && p.SkipReason == VacancySkipReasons.OnLeave && !p.Bypassed);
			Charges(mandatory.CallbackListId).Should().BeEmpty("a preview writes nothing");
			_snapshots.All.Should().BeEmpty();

			var outcome = await _service.ForceHireAsync(request, As(Admin));

			outcome.Error.Should().Be(HiringErrors.None);
			outcome.Value.UserId.Should().Be("r2");
			Fresh(vacancy).FilledByUserId.Should().Be("r2");
			Fresh(vacancy).FilledVia.Should().Be((int)VacancyFillMethods.ForcedHire);
			outcome.Value.Snapshot.Purpose.Should().Be((int)CallbackSnapshotPurposes.ForcedHire);
			outcome.Value.Snapshot.StaffingVacancyId.Should().Be(vacancy.StaffingVacancyId);
			var rows = Charges(mandatory.CallbackListId);
			rows.Select(r => (r.UserId, (CallbackChargeKinds)r.Kind, r.ReasonCode)).Should().Equal(("r1", CallbackChargeKinds.Skipped, (int?)VacancySkipReasons.OnLeave),
				("r2", CallbackChargeKinds.ForcedHire, (int?)null));
			rows.Should().OnlyContain(r => r.Hours == 0m && (r.Flags & (int)CallbackChargeFlags.Mandatory) != 0 && r.ActorUserId == Admin &&
			                               r.CallbackListSnapshotId == outcome.Value.Snapshot.CallbackListSnapshotId && r.StaffingVacancyId == vacancy.StaffingVacancyId);
			_log.Snapshot().Should().Contain(r => r.Action == (int)VacancyOfferActions.ForcedHire && r.UserId == "r2" && r.ActorUserId == Admin);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.ForcedHireAssigned);
			_audits.Should().NotContain(a => a.Type == AuditLogTypes.CallbackOrderOverridden);
			_shifts.Verify(s => s.AssignUserToShiftDayAsync(It.IsAny<int>(), "r2", It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
			_workflow.Should().Contain(w => w.Change == VacancyWorkflowChanges.VacancyFilled);

			(await _service.ForceHireAsync(request, As(Admin))).VacancyError.Should().Be(VacancyErrors.NotOpen);
		}

		[Test]
		public async Task Forced_hire_of_a_chosen_member_needs_an_override_reason_and_records_every_member_bypassed()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			Ranked("r3", 2010);
			Ranked("r4", 2015);
			var mandatory = await ListAsync(Mandatory(), "Mandatory");
			(await _hiring.SetMemberAsync(Dept, mandatory.CallbackListId, "r2", 1, true, (int)CallbackExemptReasons.Training, As(Admin))).Error.Should()
				.Be(HiringErrors.None);
			var vacancy = Vacancy();
			var request = new ForcedHireRequest { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId, ChosenUserId = "r4" };

			(await _service.ForceHireAsync(request, As(Admin))).Error.Should().Be(HiringErrors.InvalidReason, "passing eligible members over needs a reason");
			request.OverrideReason = 12345;
			(await _service.ForceHireAsync(request, As(Admin))).Error.Should().Be(HiringErrors.InvalidReason, "an unknown reason is no reason");
			request.OverrideReason = (int)CallbackOverrideReasons.QualificationNeed;
			request.ChosenUserId = "stranger";
			(await _service.ForceHireAsync(request, As(Admin))).Error.Should().Be(HiringErrors.InvalidMember);
			Fresh(vacancy).IsOpen.Should().BeTrue();
			Charges(mandatory.CallbackListId).Should().BeEmpty();

			request.ChosenUserId = "R4";
			var outcome = await _service.ForceHireAsync(request, As(Admin));

			outcome.Error.Should().Be(HiringErrors.None);
			outcome.Value.UserId.Should().Be("r4");
			outcome.Value.PassedOver.Select(p => (p.UserId, p.Bypassed, p.SkipReason)).Should().Equal(("r1", true, VacancySkipReasons.None),
				("r2", false, VacancySkipReasons.Exempt), ("r3", true, VacancySkipReasons.None));
			var reason = (int?)CallbackOverrideReasons.QualificationNeed;
			Charges(mandatory.CallbackListId).Select(r => (r.UserId, (CallbackChargeKinds)r.Kind, r.ReasonCode)).Should().Equal(
				("r1", CallbackChargeKinds.Bypassed, reason), ("r2", CallbackChargeKinds.Skipped, (int?)VacancySkipReasons.Exempt),
				("r3", CallbackChargeKinds.Bypassed, reason), ("r4", CallbackChargeKinds.ForcedHire, reason));
			Charges(mandatory.CallbackListId).Should().OnlyContain(r => r.Hours == 0m && !r.Moves);
			var overridden = _audits.Should().ContainSingle(a => a.Type == AuditLogTypes.CallbackOrderOverridden).Subject;
			overridden.After.Should().Contain("\"r1\"").And.Contain("\"r3\"").And.NotContain("\"r2\"");
			_log.Snapshot().Single(r => r.Action == (int)VacancyOfferActions.ForcedHire).ReasonCode.Should().Be(reason);
		}

		[Test]
		public async Task Forced_hire_needs_manage_callback_lists_which_is_checked_after_the_licence_and_before_the_seat()
		{
			// The fixtures' manager is a department admin, who always holds Manage Callback Lists; a group admin and a plain member do not
			// (no permission row: department admins only).
			Ranked("r1", 2001);
			var mandatory = await ListAsync(Mandatory(), "Mandatory");
			var vacancy = Vacancy();
			var request = new ForcedHireRequest { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId };
			_seats.Add(GroupAdmin);

			(await _service.ForceHireAsync(request, As(GroupAdmin))).Error.Should().Be(HiringErrors.NotAllowed, "a seat without the permission is not enough");
			(await _service.PreviewForcedHireAsync(request, GroupAdmin)).Error.Should().Be(HiringErrors.NotAllowed);
			(await _service.ForceHireAsync(request, As(Plain))).Error.Should().Be(HiringErrors.NotAllowed, "no permission is refused before no seat");
			_seats.Remove(Admin);
			(await _service.ForceHireAsync(request, As(Admin))).Error.Should().Be(HiringErrors.SeatRequired, "a department admin has the permission but no seat");
			_proState = WorkforceProSubscriptionStates.None;
			(await _service.ForceHireAsync(request, As(Plain))).Error.Should().Be(HiringErrors.WorkforceProRequired, "a lapse is refused before the permission");
			_proOffered = false;
			(await _service.ForceHireAsync(request, As(Plain))).Error.Should().Be(HiringErrors.Unavailable);

			Fresh(vacancy).IsOpen.Should().BeTrue();
			Charges(mandatory.CallbackListId).Should().BeEmpty();
			_snapshots.All.Should().BeEmpty();
		}

		[Test]
		public async Task A_manager_forced_hire_goes_through_the_labor_gate_with_its_reason()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var mandatory = await ListAsync(Mandatory(), "Mandatory");
			var vacancy = Vacancy();
			var tired = new LaborRuleCheckResult { NeedsReason = true, Findings = { new LaborRuleFinding { Severity = 1 } } };
			_laborResults["r1"] = tired;
			_labor.Setup(l => l.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), Admin, It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((IEnumerable<LaborRuleCheckInput> inputs, string _, string reason, CancellationToken _) => new LaborRuleGate
				{
					Reason = reason,
					Items = inputs.Select(i => new LaborRuleGateItem
					{
						Input = i, Result = tired, CanOverride = true,
						Outcome = string.IsNullOrWhiteSpace(reason) ? LaborRuleGateOutcomes.ReasonRequired : LaborRuleGateOutcomes.Proceed
					}).ToList()
				});
			var request = new ForcedHireRequest { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId };

			var refused = await _service.ForceHireAsync(request, As(Admin));

			refused.Error.Should().Be(HiringErrors.Vacancy);
			refused.VacancyError.Should().Be(VacancyErrors.LaborRuleReasonRequired);
			refused.LaborGate.Should().NotBeNull();
			Fresh(vacancy).IsOpen.Should().BeTrue();
			Charges(mandatory.CallbackListId).Should().BeEmpty("nothing is charged until the forced hire goes ahead");
			_snapshots.All.Should().BeEmpty();

			request.LaborRuleReason = "Agreed with the member";
			var outcome = await _service.ForceHireAsync(request, As(Admin));

			outcome.Error.Should().Be(HiringErrors.None);
			outcome.Value.UserId.Should().Be("r1", "a manager is not moved past a member whom a rule only asks a reason for");
			_labor.Verify(l => l.CompleteGateAsync(It.Is<LaborRuleGate>(g => g.Reason == "Agreed with the member"), Admin, It.IsAny<CancellationToken>()), Times.Once);
			_audits.Single(a => a.Type == AuditLogTypes.ForcedHireAssigned).After.Should().Contain("\"LaborRuleOverride\":true");
			Charges(mandatory.CallbackListId).Should().ContainSingle(r => r.Kind == (int)CallbackChargeKinds.ForcedHire && r.UserId == "r1" && r.Hours == 0m);
		}

		// ---------------------------------------------------------------- escalation and auto-start

		[Test]
		public async Task Escalation_notify_logs_once_and_tells_managers_while_the_campaign_runs_on()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var mandatory = await ListAsync(Mandatory(), "Mandatory");
			var notify = await ListAsync(Rotation(p =>
			{
				p.EscalationMode = (int)CallbackEscalationModes.Notify;
				p.MandatoryListId = mandatory.CallbackListId;
			}), "Notify");
			var vacancy = Vacancy(starts: DateTime.UtcNow.AddHours(3));
			var request = Request(vacancy);
			request.CallbackListId = notify.CallbackListId;
			var campaign = (await StartRankedAsync(request)).Single();
			var tick = NextMinuteWhere(m => m % 5 == VacancyService.EscalationMinute);

			await _service.RunAsync(tick);
			await _service.RunAsync(tick.AddMinutes(5));

			_log.Snapshot().Where(r => r.Action == (int)VacancyOfferActions.Escalated).Should().ContainSingle()
				.Which.ReasonCode.Should().Be((int)CallbackEscalationModes.Notify);
			CampaignOf(campaign).IsRunning.Should().BeTrue("notify only tells the managers");
			Fresh(vacancy).FilledByUserId.Should().BeNull();
			Charges(mandatory.CallbackListId).Should().BeEmpty();
			if (ConfigHelper.CanTransmit(Dept))
				_communication.Verify(c => c.SendNotificationAsync(Admin, Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(),
					It.Is<string>(title => IsEscalationNotice(title)), It.IsAny<UserProfile>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task Escalation_automatic_stops_the_campaign_and_forces_the_seat_passing_over_whom_a_labor_rule_stops()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var mandatory = await ListAsync(Mandatory(), "Mandatory");
			var automatic = await ListAsync(Rotation(p =>
			{
				p.EscalationMode = (int)CallbackEscalationModes.Automatic;
				p.MandatoryListId = mandatory.CallbackListId;
			}), "Automatic");
			var vacancy = Vacancy(starts: DateTime.UtcNow.AddHours(3));
			var request = Request(vacancy);
			request.CallbackListId = automatic.CallbackListId;
			var campaign = (await StartRankedAsync(request)).Single();
			_laborResults["r1"] = new LaborRuleCheckResult { NeedsReason = true, Findings = { new LaborRuleFinding { Severity = 1 } } };

			await _service.RunAsync(NextMinuteWhere(m => m % 5 == VacancyService.EscalationMinute));

			_log.Snapshot().Single(r => r.Action == (int)VacancyOfferActions.Escalated).ReasonCode.Should().Be((int)CallbackEscalationModes.Automatic);
			CampaignOf(campaign).Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			CampaignOf(campaign).ReasonCode.Should().Be((int)VacancyReasonCodes.Escalated);
			Fresh(vacancy).FilledByUserId.Should().Be("r2");
			Fresh(vacancy).FilledVia.Should().Be((int)VacancyFillMethods.ForcedHire);
			Charges(mandatory.CallbackListId).Select(r => (r.UserId, (CallbackChargeKinds)r.Kind, r.ReasonCode)).Should().Equal(
				("r1", CallbackChargeKinds.Skipped, (int?)VacancySkipReasons.NotRested), ("r2", CallbackChargeKinds.ForcedHire, (int?)null));
			Charges(mandatory.CallbackListId).Should().OnlyContain(r => r.ActorUserId == null, "the system forced the seat");
			_snapshots.All.Should().Contain(s => s.CallbackListId == mandatory.CallbackListId && s.Purpose == (int)CallbackSnapshotPurposes.ForcedHire);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.ForcedHireAssigned);
			if (ConfigHelper.CanTransmit(Dept))
				_communication.Verify(c => c.SendNotificationAsync(Admin, Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(),
					It.Is<string>(title => IsEscalationNotice(title)), It.IsAny<UserProfile>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never, "managers are told only when the forced hire fails");
		}

		[Test]
		public async Task Auto_start_starts_a_ranked_campaign_for_the_sources_the_list_names_and_never_restarts_one()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var list = await ListAsync(Rotation(p => p.AutoStart = (int)CallbackAutoStartSources.Analyzer));
			var analyzer = Vacancy(source: (int)VacancySources.Analyzer);
			var timeOff = Vacancy(starts: _start.AddDays(1), source: (int)VacancySources.TimeOff);
			var manual = Vacancy(starts: _start.AddDays(2));
			var tick = NextMinuteWhere(m => m % 10 == VacancyService.AutoStartMinute);

			await _service.RunAsync(tick);

			var started = _campaignRows.All.Should().ContainSingle().Subject;
			started.StaffingVacancyId.Should().Be(analyzer.StaffingVacancyId);
			started.Mode.Should().Be((int)VacancyCampaignModes.Ranked);
			started.CallbackListId.Should().Be(list.CallbackListId);
			started.StartedByUserId.Should().BeNull();
			_snapshots.All.Should().ContainSingle(s => s.VacancyCampaignId == started.VacancyCampaignId);
			_sent.Select(s => s.UserId).Should().Equal("r1");
			Fresh(timeOff).VacancyCampaignId.Should().BeNull("the list auto-starts analyzer vacancies only");
			Fresh(manual).VacancyCampaignId.Should().BeNull();

			// A manager stops it: never started again by itself.
			(await _service.StopCampaignAsync(Dept, analyzer.StaffingVacancyId, VacancyReasonCodes.CoveredAnotherWay, As(Admin))).Error.Should().Be(VacancyErrors.None);
			await _service.RunAsync(tick.AddMinutes(10));
			_campaignRows.All.Should().ContainSingle();
		}

		// ---------------------------------------------------------------- licensing

		[Test]
		public async Task A_lapse_refuses_ranked_starts_and_forced_hire_while_a_running_campaign_keeps_charging_and_first_come_stays_free()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var list = await ListAsync(Rotation());
			await ListAsync(Mandatory(), "Mandatory");
			var vacancy = Vacancy();
			(await StartRankedAsync(Request(vacancy))).Should().ContainSingle();
			var rowsBefore = _ledger.All.Count;

			_proState = WorkforceProSubscriptionStates.None;

			(await AnswerAsync("r1", false)).Should().Be(OfferResponseOutcomes.Declined, "a running campaign still takes answers");
			_ledger.All.Count.Should().Be(rowsBefore + 1, "the running campaign's decline is still charged, so the ledger matches the offers");
			var other = Vacancy(starts: _start.AddDays(1));
			(await _service.StartRankedCampaignAsync(Request(other), As(Admin))).Error.Should().Be(HiringErrors.WorkforceProRequired);
			(await _service.PreviewRankedCampaignAsync(Request(other), Admin)).Error.Should().Be(HiringErrors.WorkforceProRequired);
			(await _service.ForceHireAsync(new ForcedHireRequest { DepartmentId = Dept, StaffingVacancyId = other.StaffingVacancyId }, As(Admin))).Error.Should()
				.Be(HiringErrors.WorkforceProRequired);
			(await _hiring.GetListAsync(Dept, list.CallbackListId, Admin)).Error.Should().Be(HiringErrors.None, "lists stay readable");

			var firstCome = await StartAsync(other);
			firstCome.Mode.Should().Be((int)VacancyCampaignModes.FirstValidAccept);
			firstCome.CallbackListId.Should().BeNull();

			_proState = WorkforceProSubscriptionStates.Active;
			_seats.Remove(Admin);
			var third = Vacancy(starts: _start.AddDays(2));
			(await _service.StartRankedCampaignAsync(Request(third), As(Admin))).Error.Should().Be(HiringErrors.SeatRequired);
			_proOffered = false;
			(await _service.StartRankedCampaignAsync(Request(third), As(Admin))).Error.Should().Be(HiringErrors.Unavailable);
			_ledger.All.Count.Should().Be(rowsBefore + 1, "refused starts and first-come callbacks write nothing");
		}
	}
}
