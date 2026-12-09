using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review (fork BC2) on Workforce Pro SM6 campaigns: bidding stops at the posting close (a late send, an answer after the close and a
	/// bid still in flight), a bid keeps its time and channel through the award, one claimed seat per member per batch (a concurrent accept of a
	/// second seat is refused; a fill that does not happen releases the claim), a send is not proof of delivery until it is delivered, silent
	/// batch seats are not offers sent, and a timeout whose charge cannot be read is retried rather than lost.
	/// </summary>
	public partial class VacancyServiceTests
	{
		private async Task<VacancyCampaign> StartPostingAsync(StaffingVacancy vacancy, int minutes = 60)
		{
			var request = Request(vacancy);
			request.Mode = (int)VacancyCampaignModes.Posting;
			request.PostingMinutes = minutes;
			return (await StartRankedAsync(request)).Single();
		}

		[Test]
		public async Task Pr602BC2_a_posting_offer_sent_late_expires_at_the_close_not_after_it()
		{
			Ranked("r1", 2001);
			_reachable["r1"] = (int)OutreachChannels.Sms;
			await ListAsync(Rotation());
			var vacancy = Vacancy();
			_quiet = true;

			var campaign = await StartPostingAsync(vacancy);

			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.Queued, "SMS waits for quiet hours to end");
			var closes = CampaignOf(campaign).PostingClosesOnUtc.Value;
			_quiet = false;
			await _service.RunAsync(closes.AddMinutes(-30));

			var offer = OfferOf("r1");
			offer.Status.Should().Be((int)VacancyOfferStatuses.Sent);
			offer.ExpiresOn.Should().Be(closes, "the offer time would run past the close, and bidding ends at the close");
		}

		[Test]
		public async Task Pr602BC2_an_answer_after_the_posting_close_is_expired_even_when_the_offer_expiry_is_later()
		{
			Ranked("r1", 2001);
			var list = await ListAsync(Rotation());
			var vacancy = Vacancy();
			var campaign = await StartPostingAsync(vacancy);
			// A late send gave the offer an expiry past the close; bidding has closed and the award pass has not run yet.
			_offerRows.Change(OfferOf("r1").VacancyOfferId, o => o.ExpiresOn = DateTime.UtcNow.AddMinutes(30));
			_campaignRows.Change(campaign.VacancyCampaignId, c => c.PostingClosesOnUtc = DateTime.UtcNow.AddMinutes(-1));

			(await AnswerAsync("r1", true)).Should().Be(OfferResponseOutcomes.Expired);

			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.NoAnswer);
			_log.Snapshot().Should().NotContain(r => r.Action == (int)VacancyOfferActions.Bid);
			Charges(list.CallbackListId, "r1").Select(r => (CallbackChargeKinds)r.Kind).Should().Contain(CallbackChargeKinds.NoAnswer);
		}

		[Test]
		public async Task Pr602BC2_a_bid_in_flight_when_bidding_closes_does_not_land()
		{
			Ranked("r1", 2001);
			await ListAsync(Rotation());
			var vacancy = Vacancy();
			var campaign = await StartPostingAsync(vacancy);
			_offerRows.Campaigns = _campaignRows;
			// The close passes after the answer was checked and before the bid is written.
			_offerRows.BeforeBid = () => _campaignRows.Change(campaign.VacancyCampaignId, c => c.PostingClosesOnUtc = DateTime.UtcNow.AddSeconds(-1));

			(await AnswerAsync("r1", true)).Should().Be(OfferResponseOutcomes.Expired);

			_offerRows.TryBidCalls.Should().Be(1);
			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.Sent, "the bid never landed; the award pass closes the offer");
			_log.Snapshot().Should().NotContain(r => r.Action == (int)VacancyOfferActions.Bid);
		}

		[Test]
		public async Task Pr602BC2_a_bid_keeps_its_time_and_channel_through_the_award()
		{
			Ranked("r1", 2001);
			await ListAsync(Rotation());
			var vacancy = Vacancy();
			var campaign = await StartPostingAsync(vacancy);
			_offerRows.Campaigns = _campaignRows;

			(await _service.RespondAsync(Dept, OfferOf("r1").VacancyOfferId, "r1", true, OutreachResponseChannels.Sms)).Outcome.Should()
				.Be(OfferResponseOutcomes.BidRecorded);
			var bid = OfferOf("r1");
			bid.Status.Should().Be((int)VacancyOfferStatuses.Bid);
			bid.RespondedOn.Should().NotBeNull();
			bid.ResponseChannel.Should().Be((int)OutreachResponseChannels.Sms);

			await _service.RunAsync(CampaignOf(campaign).PostingClosesOnUtc.Value.AddMinutes(1));

			var awarded = OfferOf("r1");
			awarded.Status.Should().Be((int)VacancyOfferStatuses.Accepted);
			Fresh(vacancy).FilledByUserId.Should().Be("r1");
			awarded.RespondedOn.Should().Be(bid.RespondedOn, "the response time is when the member bid, not when the award ran");
			awarded.ResponseChannel.Should().Be((int)OutreachResponseChannels.Sms, "the award has no channel of its own");
		}

		[Test]
		public async Task Pr602BC2_two_accepts_of_two_seats_of_a_batch_fill_one_seat_only()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 36);
			await StartRankedAsync(Request(first, second));
			OfferOf("r1", second).Status.Should().Be((int)VacancyOfferStatuses.Sent);

			// The second accept arrives while the first is filling: both pass the conflict checks; the batch claim lets one through.
			OfferResponseOutcomes? concurrent = null;
			var once = true;
			_vacancyRows.BeforeFill = () =>
			{
				if (!once)
					return;
				once = false;
				concurrent = AnswerAsync("r1", true, second).GetAwaiter().GetResult();
			};

			(await AnswerAsync("r1", true, first)).Should().Be(OfferResponseOutcomes.Filled);

			concurrent.Should().Be(OfferResponseOutcomes.Conflict, "the member already claimed a seat of the batch");
			Fresh(first).FilledByUserId.Should().Be("r1");
			Fresh(second).IsOpen.Should().BeTrue("the other seat stays open for the next member");
			OfferOf("r1", second).Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			_offerRows.Claims.Values.Should().ContainSingle();
		}

		[Test]
		public async Task Pr602BC2_a_fill_that_does_not_happen_releases_the_batch_claim()
		{
			Ranked("r1", 2001);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 36);
			await StartRankedAsync(Request(first, second));
			var once = true;
			// Someone fills the first seat by hand between the member's checks and the fill.
			_vacancyRows.BeforeFill = () =>
			{
				if (!once)
					return;
				once = false;
				_vacancyRows.Change(first.StaffingVacancyId, v =>
				{
					v.Status = (int)VacancyStatuses.Filled;
					v.FilledByUserId = Admin;
					v.FilledVia = (int)VacancyFillMethods.Manual;
				});
			};

			(await AnswerAsync("r1", true, first)).Should().Be(OfferResponseOutcomes.TooLate);
			_offerRows.Claims.Should().BeEmpty("the claim goes with the fill that did not happen");

			(await AnswerAsync("r1", true, second)).Should().Be(OfferResponseOutcomes.Filled, "the member's other seat is still theirs to take");
			Fresh(second).FilledByUserId.Should().Be("r1");
		}

		[Test]
		public async Task Pr602BC2_a_send_counts_as_heard_only_once_it_is_delivered()
		{
			Ranked("r1", 2001);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 36);
			var inFlight = new List<int>();
			_outreach.Setup(o => o.SendAsync(It.IsAny<OutreachRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync((OutreachRequest request, CancellationToken _) =>
			{
				lock (_gate)
				{
					_sent.Add(request);
					inFlight.AddRange(_offerRows.All.Where(o => o.Token == request.Token).Select(o => o.ChannelsSent));
				}
				return new OutreachResult { ChannelsDelivered = request.Channels, Pushes = 1 };
			});

			await StartRankedAsync(Request(first, second));

			_sent.Select(s => s.UserId).Should().Equal(new[] { "r1" }, "the member hears once about the batch");
			inFlight.Should().Equal(new[] { 0 }, "while the delivery is in flight no channel is recorded, so a sibling cannot go out silently on it");
			OfferOf("r1", first).ChannelsSent.Should().BeGreaterThan(0, "the delivered channels are recorded once delivered");
			OfferOf("r1", second).ChannelsSent.Should().Be(0, "the second seat opens silently after the confirmed delivery");
		}

		[Test]
		public async Task Pr602BC2_a_failed_first_delivery_lets_the_sibling_seat_send_the_invitation()
		{
			Ranked("r1", 2001);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 36);
			var calls = 0;
			_outreach.Setup(o => o.SendAsync(It.IsAny<OutreachRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync((OutreachRequest request, CancellationToken _) =>
			{
				lock (_gate)
					_sent.Add(request);
				return Interlocked.Increment(ref calls) == 1 ? new OutreachResult() : new OutreachResult { ChannelsDelivered = request.Channels, Pushes = 1 };
			});

			await StartRankedAsync(Request(first, second));

			OfferOf("r1", first).Status.Should().Be((int)VacancyOfferStatuses.Bounced);
			var sibling = OfferOf("r1", second);
			sibling.Status.Should().Be((int)VacancyOfferStatuses.Sent);
			sibling.ChannelsSent.Should().BeGreaterThan(0, "the member was told about the batch through the seat that reached them");
		}

		[Test]
		public async Task Pr602BC2_silent_batch_seats_are_not_counted_as_offers_sent()
		{
			Ranked("r1", 2001);
			await ListAsync(Rotation());
			var first = Vacancy();
			var second = Seat(_start.AddDays(1), 36);
			await StartRankedAsync(Request(first, second));
			_offerRows.All.Count(o => o.SentOn.HasValue).Should().Be(2, "both seats are open to the member");

			var metrics = await _service.GetMetricsAsync(Dept, Admin, 30, DateTime.UtcNow);

			metrics.OffersSent.Should().Be(1, "one message went out; the second seat opened silently");
		}

		[Test]
		public async Task Pr602BC2_a_timeout_whose_campaign_cannot_be_read_is_retried_and_charged_once()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var list = await ListAsync(Rotation());
			var vacancy = Vacancy();
			await StartRankedAsync(Request(vacancy));
			var expires = OfferOf("r1").ExpiresOn.Value;

			_campaignRows.ReadFault = _ => new TimeoutException("campaign read failed");
			await _service.RunAsync(expires.AddMinutes(1));

			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.Sent, "the timeout waits for a pass that can charge it");
			Charges(list.CallbackListId, "r1").Should().NotContain(r => r.Kind == (int)CallbackChargeKinds.NoAnswer);

			_campaignRows.ReadFault = null;
			await _service.RunAsync(expires.AddMinutes(2));
			await _service.RunAsync(expires.AddMinutes(3));

			OfferOf("r1").Status.Should().Be((int)VacancyOfferStatuses.NoAnswer);
			Charges(list.CallbackListId, "r1").Count(r => r.Kind == (int)CallbackChargeKinds.NoAnswer).Should().Be(1);
		}
	}
}
