using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review (fork B1): the Workforce Pro SM6 ranked, posting, batch, forced hire and escalation fixes over the in-memory repositories
	/// and the real ranking-list service. Each test names the finding it pins.
	/// </summary>
	public partial class VacancyServiceTests
	{
		private static readonly int[] RefusalKinds =
			{ (int)CallbackChargeKinds.Declined, (int)CallbackChargeKinds.NoAnswer, (int)CallbackChargeKinds.ContactError };

		private static CallbackListPolicy MandatoryFor(int groupId)
		{
			var policy = Mandatory();
			policy.GroupIds.Add(groupId);
			return policy;
		}

		private ForcedHireRequest ForcedFor(StaffingVacancy vacancy, int? listId = null) =>
			new ForcedHireRequest { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId, CallbackListId = listId };

		private void Away(string userId, DateTime from, DateTime to) =>
			_leaves.Add(new MemberLeavePeriod { DepartmentId = Dept, UserId = userId, StartsOn = from, EndsOn = to });

		private async Task<VacancyCampaign> PostingAsync(params StaffingVacancy[] vacancies)
		{
			var request = Request(vacancies);
			request.Mode = (int)VacancyCampaignModes.Posting;
			request.PostingMinutes = 60;
			return (await StartRankedAsync(request)).First();
		}

		private void AssignedOnce(string userId) =>
			_shifts.Verify(s => s.AssignUserToShiftDayAsync(It.IsAny<int>(), userId, It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);

		private void NeverAssigned() =>
			_shifts.Verify(s => s.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()),
				Times.Never);

		// ---------------------------------------------------------------- CR014 / CR020: which mandatory list

		[Test]
		public async Task B1_CR014_an_explicit_mandatory_list_must_cover_the_seat_as_the_default_one_does()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var otherStation = await ListAsync(MandatoryFor(Station2), "Station 2 mandatory");
			var own = await ListAsync(Mandatory(), "Mandatory", 5);
			var vacancy = Vacancy();

			(await _service.PreviewForcedHireAsync(ForcedFor(vacancy, otherStation.CallbackListId), Admin)).Error.Should()
				.Be(HiringErrors.ListMismatch, "a list scoped to another station does not rank this seat, chosen or not");
			(await _service.ForceHireAsync(ForcedFor(vacancy, otherStation.CallbackListId), As(Admin))).Error.Should().Be(HiringErrors.ListMismatch);
			Fresh(vacancy).IsOpen.Should().BeTrue();
			Charges(otherStation.CallbackListId).Should().BeEmpty();

			(await _service.PreviewForcedHireAsync(ForcedFor(vacancy, own.CallbackListId), Admin)).Value.CallbackListId.Should().Be(own.CallbackListId);
			(await _service.PreviewForcedHireAsync(ForcedFor(vacancy), Admin)).Value.CallbackListId.Should()
				.Be(own.CallbackListId, "the default is the first list that covers the seat");
		}

		[Test]
		public async Task B1_CR020_escalation_with_no_mandatory_override_forces_from_the_source_list_when_it_ranks_mandatory_fills()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			Ranked("r3", 2010);
			// A higher-priority mandatory list whose next member would be r3.
			var other = await ListAsync(Mandatory(), "A mandatory", 0);
			(await _hiring.SetMemberAsync(Dept, other.CallbackListId, "r1", 1, true, (int)CallbackExemptReasons.Training, As(Admin))).Error.Should().Be(HiringErrors.None);
			(await _hiring.SetMemberAsync(Dept, other.CallbackListId, "r2", 1, true, (int)CallbackExemptReasons.Training, As(Admin))).Error.Should().Be(HiringErrors.None);
			var source = await ListAsync(Rotation(p =>
			{
				p.FillKinds = (int)(CallbackFillKinds.Voluntary | CallbackFillKinds.Mandatory);
				p.EscalationMode = (int)CallbackEscalationModes.Automatic;
			}), "Both", 5);
			var vacancy = Vacancy(starts: DateTime.UtcNow.AddHours(3));
			var request = Request(vacancy);
			request.CallbackListId = source.CallbackListId;
			(await StartRankedAsync(request)).Should().ContainSingle();

			await _service.RunAsync(NextMinuteWhere(m => m % 5 == VacancyService.EscalationMinute));

			Fresh(vacancy).FilledVia.Should().Be((int)VacancyFillMethods.ForcedHire);
			Fresh(vacancy).FilledByUserId.Should().NotBe("r3", "the other list's order does not decide this seat");
			Charges(source.CallbackListId).Should().ContainSingle(r => r.Kind == (int)CallbackChargeKinds.ForcedHire,
				"MandatoryListId null means this list when it ranks mandatory fills");
			Charges(other.CallbackListId).Should().BeEmpty();
		}

		// ---------------------------------------------------------------- CR017 / CR188: batches and their preview

		[Test]
		public async Task B1_CR017_a_batch_takes_only_a_list_that_covers_every_seat()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var stationOne = await ListAsync(Rotation(p => p.GroupIds.Add(Station1)), "Station 1 only");
			var first = Vacancy();
			var second = Vacancy(group: Station2, starts: _start.AddDays(1));

			var chosen = Request(first, second);
			chosen.CallbackListId = stationOne.CallbackListId;
			(await _service.PreviewRankedCampaignAsync(chosen, Admin)).Error.Should().Be(HiringErrors.ListMismatch, "the list does not rank the Station 2 seat");
			(await _service.StartRankedCampaignAsync(chosen, As(Admin))).Error.Should().Be(HiringErrors.ListMismatch);
			(await _service.PreviewRankedCampaignAsync(Request(first, second), Admin)).Error.Should()
				.Be(HiringErrors.ListMismatch, "the first seat has a list, but no list covers both seats");
			_campaignRows.All.Should().BeEmpty();
			Fresh(first).Status.Should().Be((int)VacancyStatuses.Open);

			var everywhere = await ListAsync(Rotation(), "Everywhere", 5);
			var preview = await _service.PreviewRankedCampaignAsync(Request(first, second), Admin);
			preview.Error.Should().Be(HiringErrors.None);
			preview.Value.List.CallbackListId.Should().Be(everywhere.CallbackListId, "the default is the first list covering every seat");
			(await _service.PreviewRankedCampaignAsync(Request(first), Admin)).Value.List.CallbackListId.Should()
				.Be(stationOne.CallbackListId, "a single seat keeps its first matching list");
		}

		[Test]
		public async Task B1_CR188_a_batch_whose_first_seat_has_nobody_can_still_start_the_others_and_each_seat_previews_on_its_own()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(3), 12);
			// The repository returns only the periods overlapping the window asked for.
			_leave.Setup(l => l.GetOffDutyOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync((int _, DateTime from, DateTime to) =>
				_leaves.Where(p => p.StartsOn < to && p.EndsOn > from).ToList());
			Away("r1", _start.AddDays(-1), _start.AddHours(25));
			Away("r2", _start.AddDays(-1), _start.AddHours(25));

			var preview = (await _service.PreviewRankedCampaignAsync(Request(first, second), Admin)).Value;

			preview.CanStart.Should().BeTrue("the second seat has members to offer");
			preview.Seats.Select(s => s.StaffingVacancyId).Should().Equal(first.StaffingVacancyId, second.StaffingVacancyId);
			preview.Seats[0].Candidates.Should().BeEmpty();
			preview.Seats[0].Skipped.Should().OnlyContain(c => c.SkipReason == VacancySkipReasons.OnLeave);
			preview.Seats[1].Candidates.Select(c => c.UserId).Should().Equal("r1", "r2");
			preview.Candidates.Select(c => c.UserId).Should().Equal("r1", "r2");
			preview.Delivery.StaffingVacancyId.Should().Be(second.StaffingVacancyId, "the summary shows the first seat with someone to offer");
			(await _service.PreviewRankedCampaignAsync(Request(first), Admin)).Value.CanStart.Should().BeFalse();

			var started = await StartRankedAsync(Request(first, second));
			started.Should().ContainSingle().Which.StaffingVacancyId.Should().Be(second.StaffingVacancyId);
			Fresh(first).Status.Should().Be((int)VacancyStatuses.Open);
		}

		// ---------------------------------------------------------------- CR019: a start the worker never sees half-written

		[Test]
		public async Task B1_CR019_a_ranked_start_stays_out_of_the_worker_until_its_offers_are_written()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			await ListAsync(Rotation());
			var vacancy = Vacancy();
			var seen = new List<(int Status, bool Running, bool Due)>();
			_offerRows.InsertFault = offer =>
			{
				var campaign = _campaignRows.Get(offer.VacancyCampaignId);
				seen.Add((campaign.Status, _campaignRows.GetRunningAsync().Result.Any(c => c.VacancyCampaignId == campaign.VacancyCampaignId),
					_campaignRows.GetDueAsync(DateTime.UtcNow.AddDays(30)).Result.Any(c => c.VacancyCampaignId == campaign.VacancyCampaignId)));
				return null;
			};

			var started = (await StartRankedAsync(Request(vacancy))).Single();

			seen.Should().HaveCount(2).And.OnlyContain(s => s.Status == (int)VacancyCampaignStatuses.Starting && !s.Running && !s.Due,
				"the sweep and the due-wave pass read running campaigns only");
			var campaign = CampaignOf(started);
			campaign.Status.Should().Be((int)VacancyCampaignStatuses.Running);
			campaign.CallbackListSnapshotId.Should().NotBeNull();
			OfferOf("r1", vacancy).Status.Should().Be((int)VacancyOfferStatuses.Sent, "wave 1 goes once the campaign is ready");
		}

		[Test]
		public async Task B1_CR019_a_start_that_fails_part_way_is_stopped_and_the_seat_reopened()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			await ListAsync(Rotation());
			var vacancy = Vacancy();
			var inserts = 0;
			_offerRows.InsertFault = _ => ++inserts == 2 ? new InvalidOperationException("The offer insert failed.") : null;

			Func<Task> start = () => _service.StartRankedCampaignAsync(Request(vacancy), As(Admin));

			await start.Should().ThrowAsync<InvalidOperationException>();
			var campaign = _campaignRows.All.Single();
			campaign.Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			Fresh(vacancy).Status.Should().Be((int)VacancyStatuses.Open);
			_offerRows.All.Should().OnlyContain(o => o.Status == (int)VacancyOfferStatuses.Withdrawn);
			_log.Snapshot().Should().Contain(r => r.Action == (int)VacancyOfferActions.CampaignStopped && r.VacancyCampaignId == campaign.VacancyCampaignId);
			_sent.Should().BeEmpty();

			_offerRows.InsertFault = null;
			(await StartRankedAsync(Request(vacancy))).Should().ContainSingle("the seat can be started again");
		}

		[Test]
		public async Task B1_CR019_the_stalled_start_pass_stops_a_start_that_never_finished_and_leaves_a_fresh_one_alone()
		{
			var now = DateTime.UtcNow;
			VacancyCampaign Starting(StaffingVacancy vacancy, DateTime startedOn)
			{
				var campaign = _campaignRows.InsertAsync(new VacancyCampaign
				{
					DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId, Mode = (int)VacancyCampaignModes.Ranked,
					Status = (int)VacancyCampaignStatuses.Starting, StartedOn = startedOn, StartedByUserId = Admin
				}, CancellationToken.None, true).Result;
				_vacancyRows.Change(vacancy.StaffingVacancyId, v =>
				{
					v.Status = (int)VacancyStatuses.Offering;
					v.VacancyCampaignId = campaign.VacancyCampaignId;
				});
				_offerRows.InsertAsync(new VacancyOffer
				{
					DepartmentId = Dept, VacancyCampaignId = campaign.VacancyCampaignId, StaffingVacancyId = vacancy.StaffingVacancyId, UserId = Plain, Wave = 1,
					ListPosition = 1, Status = (int)VacancyOfferStatuses.Queued, Token = Guid.NewGuid().ToString("N")
				}, CancellationToken.None, true).Wait();
				return campaign;
			}
			var dead = Vacancy();
			var stalled = Starting(dead, now.AddMinutes(-(VacancyService.StalledStartMinutes + 5)));
			var busy = Vacancy(starts: _start.AddDays(1));
			var fresh = Starting(busy, now.AddMinutes(-1));

			(await _service.RecoverStalledStartsAsync(now)).Should().Be(1);

			CampaignOf(stalled).Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			Fresh(dead).Status.Should().Be((int)VacancyStatuses.Open);
			_offerRows.All.Single(o => o.VacancyCampaignId == stalled.VacancyCampaignId).Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			_log.Snapshot().Should().Contain(r => r.Action == (int)VacancyOfferActions.CampaignStopped && r.VacancyCampaignId == stalled.VacancyCampaignId);
			CampaignOf(fresh).Status.Should().Be((int)VacancyCampaignStatuses.Starting, "a start still in its first minutes is left to finish");
			Fresh(busy).Status.Should().Be((int)VacancyStatuses.Offering);
			_sent.Should().BeEmpty();
			(await _service.RecoverStalledStartsAsync(now)).Should().Be(0);
		}

		[Test]
		public async Task B1_CR019_the_worker_runs_the_stalled_start_pass_and_its_campaign_passes_leave_a_start_in_progress_alone()
		{
			var now = DateTime.UtcNow;
			VacancyCampaign Starting(StaffingVacancy vacancy, DateTime startedOn)
			{
				var campaign = _campaignRows.InsertAsync(new VacancyCampaign
				{
					DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId, Mode = (int)VacancyCampaignModes.Ranked,
					Status = (int)VacancyCampaignStatuses.Starting, StartedOn = startedOn, StartedByUserId = Admin
				}, CancellationToken.None, true).Result;
				_vacancyRows.Change(vacancy.StaffingVacancyId, v =>
				{
					v.Status = (int)VacancyStatuses.Offering;
					v.VacancyCampaignId = campaign.VacancyCampaignId;
				});
				_offerRows.InsertAsync(new VacancyOffer
				{
					DepartmentId = Dept, VacancyCampaignId = campaign.VacancyCampaignId, StaffingVacancyId = vacancy.StaffingVacancyId, UserId = Plain, Wave = 1,
					ListPosition = 1, Status = (int)VacancyOfferStatuses.Queued, Token = Guid.NewGuid().ToString("N")
				}, CancellationToken.None, true).Wait();
				return campaign;
			}
			var dead = Vacancy();
			var stalled = Starting(dead, now.AddMinutes(-(VacancyService.StalledStartMinutes + 5)));
			var busy = Vacancy(starts: _start.AddDays(1));
			var fresh = Starting(busy, now.AddMinutes(-1));

			await _service.RunAsync(now);

			CampaignOf(stalled).Status.Should().Be((int)VacancyCampaignStatuses.Stopped, "the worker's stalled-start step stops a start that never finished");
			Fresh(dead).Status.Should().Be((int)VacancyStatuses.Open, "the dead start's seat is reopened");
			_offerRows.All.Single(o => o.VacancyCampaignId == stalled.VacancyCampaignId).Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			CampaignOf(fresh).Status.Should().Be((int)VacancyCampaignStatuses.Starting, "the worker's campaign passes never touch a start in progress");
			Fresh(busy).Status.Should().Be((int)VacancyStatuses.Offering);
			_offerRows.All.Single(o => o.VacancyCampaignId == fresh.VacancyCampaignId).Status.Should().Be((int)VacancyOfferStatuses.Queued);
		}

		// ---------------------------------------------------------------- CR015 / CR021: posting awards

		[Test]
		public async Task B1_CR015_an_award_never_fills_a_seat_whose_posting_was_stopped_after_the_bids_were_read()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var list = await ListAsync(Rotation());
			var vacancy = Vacancy();
			var campaign = await PostingAsync(vacancy);
			(await AnswerAsync("r1", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			(await AnswerAsync("r2", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			var stopped = false;
			_vacancyRows.BeforeFill = () =>
			{
				if (stopped)
					return;
				stopped = true;
				// A manager stops the posting between the award pass reading the bids and its fill: the stop withdraws the bids and reopens the seat.
				_service.StopCampaignAsync(Dept, vacancy.StaffingVacancyId, VacancyReasonCodes.NoLongerNeeded, As(Admin)).GetAwaiter().GetResult()
					.Error.Should().Be(VacancyErrors.None);
			};

			await _service.RunAsync(campaign.PostingClosesOnUtc.Value.AddMinutes(1));

			Fresh(vacancy).Status.Should().Be((int)VacancyStatuses.Open);
			Fresh(vacancy).FilledByUserId.Should().BeNull();
			CampaignOf(campaign).Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			_log.Snapshot().Should().NotContain(r => r.Action == (int)VacancyOfferActions.Awarded);
			Charges(list.CallbackListId).Should().NotContain(r => r.Kind == (int)CallbackChargeKinds.Accepted);
			NeverAssigned();
		}

		[Test]
		public async Task B1_CR015_a_bid_withdrawn_after_it_was_read_passes_the_seat_to_the_next_bidder()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			await ListAsync(Rotation());
			var vacancy = Vacancy();
			var campaign = await PostingAsync(vacancy);
			(await AnswerAsync("r1", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			(await AnswerAsync("r2", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			var first = true;
			_vacancyRows.BeforeFill = () =>
			{
				if (!first)
					return;
				first = false;
				// r1 took another seat meanwhile: their bid here was withdrawn after the award pass read it.
				_offerRows.Change(OfferOf("r1").VacancyOfferId, o => o.Status = (int)VacancyOfferStatuses.Withdrawn);
			};

			await _service.RunAsync(campaign.PostingClosesOnUtc.Value.AddMinutes(1));

			Fresh(vacancy).FilledByUserId.Should().Be("r2");
			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			OfferOf("r2").Status.Should().Be((int)VacancyOfferStatuses.Accepted);
			CampaignOf(campaign).Status.Should().Be((int)VacancyCampaignStatuses.Filled);
			AssignedOnce("r2");
		}

		[Test]
		public async Task B1_CR021_a_bidder_who_left_the_department_is_not_awarded_and_the_next_bidder_is()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var list = await ListAsync(Rotation());
			var vacancy = Vacancy();
			var campaign = await PostingAsync(vacancy);
			(await AnswerAsync("r1", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			(await AnswerAsync("r2", true)).Should().Be(OfferResponseOutcomes.BidRecorded);
			_active.Remove("r1");

			await _service.RunAsync(campaign.PostingClosesOnUtc.Value.AddMinutes(1));

			Fresh(vacancy).FilledByUserId.Should().Be("r2");
			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.NotAwarded);
			_log.Snapshot().Single(r => r.Action == (int)VacancyOfferActions.NotAwarded && r.UserId == "r1").ReasonCode.Should()
				.Be((int)VacancySkipReasons.Excluded);
			Charges(list.CallbackListId, "r1").Should().ContainSingle(r => r.Kind == (int)CallbackChargeKinds.Skipped)
				.Which.ReasonCode.Should().Be((int)VacancySkipReasons.Excluded);
			AssignedOnce("r2");
		}

		// ---------------------------------------------------------------- CR016 / CR022 / CR115 / CR116: batches

		[Test]
		public async Task B1_CR016_a_batch_refusal_is_charged_once_when_two_seats_resolve_together()
		{
			Ranked("r1", 2001);
			var list = await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 12);
			var campaigns = await StartRankedAsync(Request(first, second));
			var timedOut = OfferOf("r1", first);
			// Seat one timed out (its write committed) and its charge hook has not run yet when the member declines seat two.
			_offerRows.Change(timedOut.VacancyOfferId, o => o.Status = (int)VacancyOfferStatuses.NoAnswer);

			(await AnswerAsync("r1", false, second)).Should().Be(OfferResponseOutcomes.Declined);
			var charge = typeof(VacancyService).GetMethod("ChargeAsync", BindingFlags.Instance | BindingFlags.NonPublic);
			await (Task)charge.Invoke(_service, new object[]
			{
				campaigns.Single(c => c.StaffingVacancyId == first.StaffingVacancyId), first, OfferOf("r1", first), CallbackChargeKinds.NoAnswer, null,
				CancellationToken.None, null
			});

			Charges(list.CallbackListId, "r1").Count(r => RefusalKinds.Contains(r.Kind)).Should().Be(1, "one refusal per batch and member");
			OfferOf("r1", first).RefusalChargedOn.Should().NotBeNull("the member's first offer of the batch carries the claim");
		}

		[Test]
		public async Task B1_CR022_a_failed_sibling_read_after_an_accept_never_strands_the_assignment()
		{
			Ranked("r1", 2001);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 12);
			var batchKey = (await StartRankedAsync(Request(first, second)))[0].BatchKey;
			var campaigns = _offerRows.Campaigns;
			_offerRows.Campaigns = null; // the batch read now throws

			(await AnswerAsync("r1", true, first)).Should().Be(OfferResponseOutcomes.Filled);

			Fresh(first).FilledByUserId.Should().Be("r1");
			AssignedOnce("r1");
			_offerRows.Campaigns = campaigns;
			OfferOf("r1", second).Status.Should().Be((int)VacancyOfferStatuses.Sent, "the cleanup did not run");
			(await _service.GetBatchOffersAsync(Dept, batchKey, "r1")).Should().BeEmpty("a member who holds a seat of the batch is offered no other");
		}

		[Test]
		public async Task B1_CR115_CR116_a_decline_in_a_posting_batch_leaves_a_standing_bid_which_stays_listed_until_the_award()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var list = await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 12);
			var campaign = await PostingAsync(first, second);
			var batchKey = campaign.BatchKey;
			batchKey.Should().NotBeNullOrWhiteSpace();

			(await AnswerAsync("r1", true, first)).Should().Be(OfferResponseOutcomes.BidRecorded);
			(await AnswerAsync("r1", false, second)).Should().Be(OfferResponseOutcomes.Declined);

			OfferOf("r1", first).Status.Should().Be((int)VacancyOfferStatuses.Bid, "a decline answers the unanswered seats and never withdraws a bid");
			OfferOf("r1", second).Status.Should().Be((int)VacancyOfferStatuses.Declined);
			Charges(list.CallbackListId, "r1").Should().NotContain(r => RefusalKinds.Contains(r.Kind), "the member bid on the batch");

			// Past the bid's original expiry and before the award: the bid is still the member's; an unanswered offer past its expiry is not.
			_offerRows.Change(OfferOf("r1", first).VacancyOfferId, o => o.ExpiresOn = DateTime.UtcNow.AddMinutes(-1));
			_offerRows.Change(OfferOf("r2", second).VacancyOfferId, o => o.ExpiresOn = DateTime.UtcNow.AddMinutes(-1));
			(await _service.GetBatchOffersAsync(Dept, batchKey, "r1")).Select(m => m.Offer.VacancyOfferId).Should()
				.Equal(OfferOf("r1", first).VacancyOfferId);
			(await _service.GetBatchOffersAsync(Dept, batchKey, "r2")).Select(m => m.Vacancy.StaffingVacancyId).Should().Equal(first.StaffingVacancyId);

			await _service.RunAsync(campaign.PostingClosesOnUtc.Value.AddMinutes(1));

			Fresh(first).FilledByUserId.Should().Be("r1");
			Charges(list.CallbackListId, "r1").Should().NotContain(r => RefusalKinds.Contains(r.Kind));
			Charges(list.CallbackListId, "r2").Count(r => RefusalKinds.Contains(r.Kind)).Should().Be(1, "r2's two timeouts are one refusal of the batch");
		}

		// ---------------------------------------------------------------- CR189 / CR026 / CR018: forced hire

		[Test]
		public async Task B1_CR189_the_forced_hire_preview_selects_as_the_manager_s_hire_does()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			await ListAsync(Mandatory(), "Mandatory");
			var vacancy = Vacancy();
			var tired = new LaborRuleCheckResult { NeedsReason = true, Findings = { new LaborRuleFinding { Severity = 1 } } };
			_laborResults["r1"] = tired;
			_labor.Setup(l => l.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), Admin, It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((IEnumerable<LaborRuleCheckInput> inputs, string _, string reason, CancellationToken _) => new LaborRuleGate
				{
					Reason = reason,
					Items = inputs.Select(i => new LaborRuleGateItem { Input = i, Result = tired, CanOverride = true, Outcome = LaborRuleGateOutcomes.Proceed }).ToList()
				});
			var request = ForcedFor(vacancy);

			var preview = await _service.PreviewForcedHireAsync(request, Admin);

			preview.Value.UserId.Should().Be("r1", "the manager's hire keeps a member a rule only asks a reason for, so the confirmation shows them");
			request.ExpectedUserId = preview.Value.UserId;
			request.LaborRuleReason = "Agreed with the member";
			(await _service.ForceHireAsync(request, As(Admin))).Value.UserId.Should().Be("r1");
			Fresh(vacancy).FilledByUserId.Should().Be("r1");
		}

		[Test]
		public async Task B1_CR026_a_forced_hire_refuses_when_the_list_now_picks_someone_other_than_the_member_confirmed()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var mandatory = await ListAsync(Mandatory(), "Mandatory");
			var vacancy = Vacancy();
			var request = ForcedFor(vacancy);
			(await _service.PreviewForcedHireAsync(request, Admin)).Value.UserId.Should().Be("r1");
			// r1 goes on leave after the confirmation was shown.
			Away("r1", _start.AddDays(-1), _start.AddDays(3));
			request.ExpectedUserId = "r1";

			var refused = await _service.ForceHireAsync(request, As(Admin));

			refused.Error.Should().Be(HiringErrors.Conflict);
			Fresh(vacancy).IsOpen.Should().BeTrue();
			Charges(mandatory.CallbackListId).Should().BeEmpty();
			_snapshots.All.Should().BeEmpty();
			NeverAssigned();

			request.ExpectedUserId = (await _service.PreviewForcedHireAsync(request, Admin)).Value.UserId;
			request.ExpectedUserId.Should().Be("r2");
			(await _service.ForceHireAsync(request, As(Admin))).Value.UserId.Should().Be("r2");
		}

		[Test]
		public async Task B1_CR018_a_ledger_failure_after_the_fill_never_keeps_the_member_off_the_roster()
		{
			Ranked("r1", 2001);
			await ListAsync(Mandatory(), "Mandatory");
			var vacancy = Vacancy();
			_vacancyRows.BeforeFill = () => _hiringLists.ReadFault = () => new InvalidOperationException("The list could not be read.");

			var outcome = await _service.ForceHireAsync(ForcedFor(vacancy), As(Admin));
			_hiringLists.ReadFault = null;

			outcome.Error.Should().Be(HiringErrors.None);
			Fresh(vacancy).FilledByUserId.Should().Be("r1");
			AssignedOnce("r1");
			_log.Snapshot().Should().Contain(r => r.Action == (int)VacancyOfferActions.ForcedHire && r.UserId == "r1");
			_ledger.All.Should().NotContain(r => r.Kind == (int)CallbackChargeKinds.ForcedHire, "the charge failed and was logged");
		}

		// ---------------------------------------------------------------- CR023: escalation completes after its work

		[Test]
		public async Task B1_CR023_an_escalation_cut_off_before_its_forced_hire_is_resumed_on_the_next_pass()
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
			var tick = NextMinuteWhere(m => m % 5 == VacancyService.EscalationMinute);
			// The pass dies after the campaign stops and before the forced hire.
			_hiringLists.ReadFault = () => CampaignOf(campaign).Status == (int)VacancyCampaignStatuses.Stopped ? new InvalidOperationException("Cut off.") : null;

			await _service.RunAsync(tick);
			_hiringLists.ReadFault = null;

			CampaignOf(campaign).Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			Fresh(vacancy).IsOpen.Should().BeTrue();
			_log.Snapshot().Should().NotContain(r => r.Action == (int)VacancyOfferActions.Escalated, "the escalation is still pending");

			await _service.RunAsync(tick.AddMinutes(5));

			Fresh(vacancy).FilledVia.Should().Be((int)VacancyFillMethods.ForcedHire);
			_log.Snapshot().Should().ContainSingle(r => r.Action == (int)VacancyOfferActions.Escalated);
			await _service.RunAsync(tick.AddMinutes(10));
			_log.Snapshot().Should().ContainSingle(r => r.Action == (int)VacancyOfferActions.Escalated);
		}

		// ---------------------------------------------------------------- CR028: holdover after the start-time sweep

		[Test]
		public async Task B1_CR028_a_holdover_can_still_take_a_started_seat_the_sweep_expired_until_it_ends()
		{
			Ranked("r1", 2001);
			await ListAsync(Mandatory(), "Mandatory");
			var started = Vacancy(starts: DateTime.UtcNow.AddHours(-2));
			var ended = Vacancy(starts: DateTime.UtcNow.AddHours(-30));
			var cancelled = Vacancy(starts: DateTime.UtcNow.AddHours(-1));
			_vacancyRows.Change(cancelled.StaffingVacancyId, v => v.Status = (int)VacancyStatuses.Cancelled);

			await _service.RunAsync(DateTime.UtcNow);

			Fresh(started).Status.Should().Be((int)VacancyStatuses.Expired, "the ordinary sweep expires an unfilled seat at its start");
			var request = ForcedFor(started);
			(await _service.ForceHireAsync(request, As(Admin))).VacancyError.Should().Be(VacancyErrors.NotOpen, "an ordinary forced hire needs an open seat");

			request.IsHoldover = true;
			(await _service.PreviewForcedHireAsync(request, Admin)).Value.UserId.Should().Be("r1");
			var outcome = await _service.ForceHireAsync(request, As(Admin));

			outcome.Error.Should().Be(HiringErrors.None);
			Fresh(started).Status.Should().Be((int)VacancyStatuses.Filled);
			Fresh(started).FilledByUserId.Should().Be("r1");
			Fresh(started).FilledVia.Should().Be((int)VacancyFillMethods.ForcedHire);
			AssignedOnce("r1");

			var late = ForcedFor(ended);
			late.IsHoldover = true;
			(await _service.ForceHireAsync(late, As(Admin))).VacancyError.Should().Be(VacancyErrors.AlreadyStarted, "a seat that has ended is over");
			var off = ForcedFor(cancelled);
			off.IsHoldover = true;
			(await _service.ForceHireAsync(off, As(Admin))).VacancyError.Should().Be(VacancyErrors.NotOpen, "a cancelled seat never qualifies");
		}
	}
}
