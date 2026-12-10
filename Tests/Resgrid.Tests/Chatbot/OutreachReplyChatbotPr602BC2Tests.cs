using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Chatbot.Localization;
using Resgrid.Chatbot.Models;
using Resgrid.Chatbot.Services;
using Resgrid.Model;
using Resgrid.Model.Messages;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Chatbot
{
	/// <summary>
	/// PR #602 review (fork BC2): a Workforce Pro posting answered YES by text or by voice records a bid, and the member is told the bid is in
	/// and the seat is not yet theirs (not "that request no longer needs an answer" or "the offer is not open").
	/// </summary>
	[TestFixture]
	public class OutreachReplyChatbotPr602BC2Tests
	{
		private const string UserId = "user-1";
		private const int DepartmentId = 10;
		private static readonly string[] Cultures = { "en", "es", "sv", "de", "fr", "it", "pl", "uk", "ar" };

		[Test]
		public async Task A_text_yes_to_a_posting_confirms_the_bid()
		{
			var outreach = new Mock<IShiftOutreachService>();
			outreach.Setup(o => o.GetReplyTargetsAsync(DepartmentId, UserId, It.IsAny<DateTime>())).ReturnsAsync(new List<OutreachReplyTarget>
			{
				new OutreachReplyTarget { Kind = OutreachReplyTargetKinds.VacancyOffer, Id = 11, Token = "offer-token", Label = "Open shift A Shift Tue Dec 8 7:00 AM" }
			});
			var vacancies = new Mock<IVacancyService>();
			vacancies.Setup(v => v.RespondByTokenAsync("offer-token", true, OutreachResponseChannels.Sms, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new OfferResponseResult { Outcome = OfferResponseOutcomes.BidRecorded });
			var messages = new Mock<IMessageService>();
			messages.Setup(m => m.GetInboxMessagesByUserIdAsync(UserId)).ReturnsAsync(new List<Message>());
			var resolver = new TextResponseResolver(messages.Object, Mock.Of<ICalendarService>(), Mock.Of<IAuthorizationService>(), outreach.Object,
				vacancies.Object, Mock.Of<IRecallService>(), Mock.Of<Resgrid.Model.Repositories.Queries.IUnitOfWork>());
			var session = new ChatbotSession
			{
				UserId = UserId, DepartmentId = DepartmentId, Culture = "en", Platform = ChatbotPlatform.SmsTwilio, State = ChatbotDialogState.Idle
			};

			var response = await resolver.RecordResponseAsync(
				new PendingTextResponse { Type = PendingTextResponseType.VacancyOffer, SourceId = 11, Label = "Open shift A" }, "Yes", session);

			response.Text.Should().StartWith("Your bid for");
			response.Text.Should().Contain("not yours yet");
			response.Text.Should().NotBe(ChatbotResources.Get("Outreach_NotFound", "en"));
		}

		[Test]
		public void The_bid_confirmation_is_written_in_every_chatbot_language()
		{
			foreach (var culture in Cultures)
			{
				var text = ChatbotResources.Get("Outreach_OfferBidRecorded", culture, "A Shift");
				text.Should().Contain("A Shift", culture);
				text.Should().NotBe("Outreach_OfferBidRecorded", culture);
				if (culture != "en")
					text.Should().NotBe(ChatbotResources.Get("Outreach_OfferBidRecorded", "en", "A Shift"), culture + " is translated");
			}
		}

		[Test]
		public void A_voice_yes_to_a_posting_says_the_bid_is_recorded_in_every_outreach_language()
		{
			foreach (var culture in new[] { "en", "ar", "de", "el", "es", "fr", "it", "pl", "sv", "uk" })
			{
				var spoken = ShiftOutreachText.OfferOutcomeSpoken(OfferResponseOutcomes.BidRecorded, culture);
				spoken.Should().NotBeNullOrWhiteSpace(culture);
				spoken.Should().NotBe("OfferBidRecorded", culture);
				spoken.Should().NotBe(ShiftOutreachText.OfferOutcomeSpoken((OfferResponseOutcomes)int.MaxValue, culture), culture + ": not the not-open default");
			}
			ShiftOutreachText.OfferOutcomeSpoken(OfferResponseOutcomes.BidRecorded, "en").Should().Contain("bid is recorded");
		}
	}
}
