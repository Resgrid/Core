using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review, the pieces joined at integration (forks B1 and BC2 each wrote half): the first-come start's Starting → Running handoff
	/// (CR019), the accept path's held-seat guard (CR022) and the posting award's batch seat claim (CR031).
	/// </summary>
	public partial class VacancyServiceTests
	{
		private static string ClaimKey(string batchKey, string userId) =>
			(string)typeof(VacancyService).GetMethod("BatchClaimKey", BindingFlags.NonPublic | BindingFlags.Static)
				.Invoke(null, new object[] { batchKey, userId });

		// ---------------------------------------------------------------- CR019: first-come starts

		[Test]
		public async Task Pr602_a_first_come_start_stays_out_of_the_worker_until_its_offers_are_written()
		{
			Member("u-amy", "Amy Able", Station1);
			Member("u-bob", "Bob Baker", Station1);
			var vacancy = Vacancy();
			var seen = new System.Collections.Generic.List<(int Status, bool Running, bool Due)>();
			_offerRows.InsertFault = offer =>
			{
				var campaign = _campaignRows.Get(offer.VacancyCampaignId);
				seen.Add((campaign.Status, _campaignRows.GetRunningAsync().Result.Any(c => c.VacancyCampaignId == campaign.VacancyCampaignId),
					_campaignRows.GetDueAsync(DateTime.UtcNow.AddDays(30)).Result.Any(c => c.VacancyCampaignId == campaign.VacancyCampaignId)));
				return null;
			};

			var started = await StartAsync(vacancy);

			seen.Should().NotBeEmpty().And.OnlyContain(s => s.Status == (int)VacancyCampaignStatuses.Starting && !s.Running && !s.Due,
				"the sweep and the due-wave pass read running campaigns only");
			CampaignOf(started).Status.Should().Be((int)VacancyCampaignStatuses.Running);
			_offerRows.All.Where(o => o.UserId == "u-amy" || o.UserId == "u-bob").Should().HaveCount(2)
				.And.OnlyContain(o => o.Status == (int)VacancyOfferStatuses.Sent, "wave 1 goes once the campaign is ready");
		}

		[Test]
		public async Task Pr602_a_first_come_start_that_fails_part_way_is_stopped_and_the_seat_reopened()
		{
			Member("u-amy", "Amy Able", Station1);
			Member("u-bob", "Bob Baker", Station1);
			var vacancy = Vacancy();
			var inserts = 0;
			_offerRows.InsertFault = _ => ++inserts == 2 ? new InvalidOperationException("The offer insert failed.") : null;

			Func<Task> start = () => _service.StartCampaignAsync(Dept, vacancy.StaffingVacancyId, new CampaignOptions { WaveSize = 0 }, As(Admin));

			await start.Should().ThrowAsync<InvalidOperationException>();
			var campaign = _campaignRows.All.Single();
			campaign.Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			Fresh(vacancy).Status.Should().Be((int)VacancyStatuses.Open);
			_offerRows.All.Where(o => o.Status != (int)VacancyOfferStatuses.Skipped).Should().NotBeEmpty()
				.And.OnlyContain(o => o.Status == (int)VacancyOfferStatuses.Withdrawn, "the queued offers go with the stopped start");
			_sent.Should().BeEmpty();

			_offerRows.InsertFault = null;
			(await StartAsync(vacancy)).Status.Should().Be((int)VacancyCampaignStatuses.Running, "the seat can be started again");
		}

		// ---------------------------------------------------------------- CR022: an accept while the member holds another seat

		[Test]
		public async Task Pr602_an_accept_of_a_second_batch_seat_after_a_missed_cleanup_is_withdrawn_not_filled()
		{
			Ranked("r1", 2001);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 12);
			await StartRankedAsync(Request(first, second));
			var campaigns = _offerRows.Campaigns;
			_offerRows.Campaigns = null; // the sibling cleanup's batch read throws
			(await AnswerAsync("r1", true, first)).Should().Be(OfferResponseOutcomes.Filled);
			_offerRows.Campaigns = campaigns;
			OfferOf("r1", second).Status.Should().Be((int)VacancyOfferStatuses.Sent, "the cleanup did not run");

			(await AnswerAsync("r1", true, second)).Should().Be(OfferResponseOutcomes.Expired);

			OfferOf("r1", second).Status.Should().Be((int)VacancyOfferStatuses.Withdrawn, "the stale offer is closed, not left open");
			Fresh(second).IsOpen.Should().BeTrue("the seat stays open for the next member");
			_log.Snapshot().Should().Contain(r => r.Action == (int)VacancyOfferActions.Withdrawn && r.VacancyOfferId == OfferOf("r1", second).VacancyOfferId);
		}

		// ---------------------------------------------------------------- CR031: the posting award takes the batch claim

		[Test]
		public async Task Pr602_a_posting_award_passes_over_a_bidder_who_already_claimed_another_seat_of_the_batch()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 12);
			var request = Request(first, second);
			request.Mode = (int)VacancyCampaignModes.Posting;
			request.PostingMinutes = 60;
			var campaigns = await StartRankedAsync(request);
			var batchKey = campaigns[0].BatchKey;
			(await AnswerAsync("r1", true, second)).Should().Be(OfferResponseOutcomes.BidRecorded);
			(await AnswerAsync("r2", true, second)).Should().Be(OfferResponseOutcomes.BidRecorded);
			// r1's claim on the first seat landed (an accept or award racing this one) and its sibling cleanup has not withdrawn this bid yet.
			_offerRows.Claims[OfferOf("r1", first).VacancyOfferId] = ClaimKey(batchKey, "r1");

			await _service.RunAsync(campaigns[0].PostingClosesOnUtc.Value.AddMinutes(1));

			Fresh(second).FilledByUserId.Should().Be("r2", "list order would pick r1, who already holds a seat of the batch");
			OfferOf("r2", second).Status.Should().Be((int)VacancyOfferStatuses.Accepted);
			_offerRows.Claims.Should().ContainKey(OfferOf("r2", second).VacancyOfferId);
			AssignedOnce("r2");
		}
	}
}
