using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Chatbot.Interfaces;
using Resgrid.Chatbot.Models;
using Resgrid.Chatbot.Services;
using Resgrid.Model;
using Resgrid.Model.Messages;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Chatbot
{
	/// <summary>
	/// Shifts SM5 answers by text (shifts plan §4.10): a VERIFIED member's YES/NO to an open shift offer or recall is applied through the
	/// vacancy or recall service (only the outcome), several open items ask which one, STOP still opts out first, and an unverified number
	/// never acts.
	/// </summary>
	[TestFixture]
	public class OutreachReplyChatbotTests
	{
		private const string UserId = "user-1";
		private const int DepartmentId = 10;
		private const string Phone = "+15555550100";

		private Mock<IShiftOutreachService> _outreach;
		private Mock<IVacancyService> _vacancies;
		private Mock<IRecallService> _recalls;
		private Mock<IMessageService> _messages;
		private List<OutreachReplyTarget> _targets;
		private TextResponseResolver _resolver;

		[SetUp]
		public void SetUp()
		{
			_targets = new List<OutreachReplyTarget>();
			_outreach = new Mock<IShiftOutreachService>();
			_outreach.Setup(o => o.GetReplyTargetsAsync(DepartmentId, UserId, It.IsAny<DateTime>())).ReturnsAsync(() => _targets.ToList());
			_vacancies = new Mock<IVacancyService>();
			_vacancies.Setup(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((string _, bool accept, OutreachResponseChannels __, CancellationToken ___) =>
					new OfferResponseResult { Outcome = accept ? OfferResponseOutcomes.Filled : OfferResponseOutcomes.Declined });
			_recalls = new Mock<IRecallService>();
			_recalls.Setup(r => r.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int?>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RecallResponseResult { Outcome = RecallResponseOutcomes.Recorded, Kind = (int)RecallKinds.Emergency, ReportTo = "Station 1" });
			_messages = new Mock<IMessageService>();
			_messages.Setup(m => m.GetInboxMessagesByUserIdAsync(UserId)).ReturnsAsync(new List<Message>());
			_resolver = new TextResponseResolver(_messages.Object, Mock.Of<ICalendarService>(), Mock.Of<IAuthorizationService>(), _outreach.Object,
				_vacancies.Object, _recalls.Object, Mock.Of<Resgrid.Model.Repositories.Queries.IUnitOfWork>());
		}

		private void OpenOffer(int id = 11, string token = "offer-token") =>
			_targets.Add(new OutreachReplyTarget { Kind = OutreachReplyTargetKinds.VacancyOffer, Id = id, Token = token, Label = "Open shift A Shift Tue Dec 8 7:00 AM" });

		private void OpenRecall(int id = 21, string token = "recall-token") =>
			_targets.Add(new OutreachReplyTarget { Kind = OutreachReplyTargetKinds.Recall, Id = id, Token = token, Label = "Emergency recall Tue Dec 8 6:55 AM" });

		private static ChatbotSession Session() => new()
		{
			UserId = UserId, DepartmentId = DepartmentId, Culture = "en", Platform = ChatbotPlatform.SmsTwilio, State = ChatbotDialogState.Idle
		};

		// ---- resolver ----

		[Test]
		public async Task Resolver_ListsOpenOutreachFirst_WithoutAMessage()
		{
			OpenOffer();
			OpenRecall();

			var pending = await _resolver.GetPendingResponsesAsync(UserId, DepartmentId, DateTime.UtcNow.AddDays(-1));

			pending.Select(p => p.Type).Should().Equal(PendingTextResponseType.VacancyOffer, PendingTextResponseType.Recall);
			pending.Should().OnlyContain(p => p.MessageId == 0);
			pending[0].SourceId.Should().Be(11);
		}

		[Test]
		public async Task Resolver_Yes_TakesTheOfferBySms()
		{
			OpenOffer();

			var response = await _resolver.RecordResponseAsync(
				new PendingTextResponse { Type = PendingTextResponseType.VacancyOffer, SourceId = 11, Label = "Open shift A" }, "Yes", Session());

			_vacancies.Verify(v => v.RespondByTokenAsync("offer-token", true, OutreachResponseChannels.Sms, It.IsAny<CancellationToken>()), Times.Once);
			response.Text.Should().StartWith("The shift is yours");
		}

		[Test]
		public async Task Resolver_YesWithMinutes_RecordsComingWithTheEta()
		{
			OpenRecall();

			var response = await _resolver.RecordResponseAsync(
				new PendingTextResponse { Type = PendingTextResponseType.Recall, SourceId = 21 }, "Yes:15", Session());

			_recalls.Verify(r => r.RespondByTokenAsync("recall-token", true, 15, OutreachResponseChannels.Sms, It.IsAny<CancellationToken>()), Times.Once);
			response.Text.Should().Contain("15 minutes").And.Contain("Report to Station 1.");
		}

		[Test]
		public async Task Resolver_ClosedRecall_SaysSo()
		{
			OpenRecall();
			_recalls.Setup(r => r.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int?>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RecallResponseResult { Outcome = RecallResponseOutcomes.Closed });

			var response = await _resolver.RecordResponseAsync(new PendingTextResponse { Type = PendingTextResponseType.Recall, SourceId = 21 }, "No", Session());

			response.Text.Should().Contain("closed");
		}

		[Test]
		public async Task Resolver_TargetNoLongerOpen_DoesNothing()
		{
			var response = await _resolver.RecordResponseAsync(
				new PendingTextResponse { Type = PendingTextResponseType.VacancyOffer, SourceId = 11 }, "Yes", Session());

			response.Should().BeNull();
			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---- ingress (SMS) ----

		[Test]
		public async Task Sms_VerifiedYes_TakesTheOffer()
		{
			OpenOffer();
			var harness = new SmsHarness(_resolver);

			var response = await harness.Send("YES");

			_vacancies.Verify(v => v.RespondByTokenAsync("offer-token", true, OutreachResponseChannels.Sms, It.IsAny<CancellationToken>()), Times.Once);
			response.Text.Should().StartWith("The shift is yours");
		}

		[Test]
		public async Task Sms_MemberLanguage_IsUnderstood()
		{
			OpenOffer();
			var harness = new SmsHarness(_resolver, "de");

			await harness.Send("Nein");

			_vacancies.Verify(v => v.RespondByTokenAsync("offer-token", false, OutreachResponseChannels.Sms, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Sms_YesWithMinutes_GoesToTheRecall_NotThePoll()
		{
			OpenRecall();
			_messages.Setup(m => m.GetInboxMessagesByUserIdAsync(UserId)).ReturnsAsync(new List<Message>
			{
				new() { MessageId = 4, Type = (int)MessageTypes.Poll, Subject = "Poll: Staffing", SentOn = DateTime.UtcNow.AddHours(-1) }
			});
			_messages.Setup(m => m.GetMessageRecipientByMessageAndUserAsync(4, UserId))
				.ReturnsAsync(new MessageRecipient { MessageId = 4, UserId = UserId, PromptMetadata = TextResponsePromptMetadata.ForPoll(DepartmentId) });
			var harness = new SmsHarness(_resolver);

			await harness.Send("yes 15");

			_recalls.Verify(r => r.RespondByTokenAsync("recall-token", true, 15, OutreachResponseChannels.Sms, It.IsAny<CancellationToken>()), Times.Once);
			_messages.Verify(m => m.SaveMessageRecipientAsync(It.IsAny<MessageRecipient>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Sms_SeveralOpenItems_AsksWhichOne_ThenAppliesTheChoice()
		{
			OpenOffer();
			OpenRecall();
			var harness = new SmsHarness(_resolver);

			var first = await harness.Send("YES");

			first.Text.Should().Contain("1. Open shift A Shift").And.Contain("2. Emergency recall");
			harness.Session.State.Should().Be(ChatbotDialogState.AwaitingResponseTarget);
			harness.Session.Context.Values.Should().NotContain(v => v.Contains("token"), "tokens are never parked in the session");
			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);

			var second = await harness.Send("2");

			_recalls.Verify(r => r.RespondByTokenAsync("recall-token", true, null, OutreachResponseChannels.Sms, It.IsAny<CancellationToken>()), Times.Once);
			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
			second.Text.Should().StartWith("Thank you. You are marked as coming.");
			harness.Session.State.Should().Be(ChatbotDialogState.Idle);
		}

		[TestCase("STOP")]
		[TestCase("unsubscribe")]
		public async Task Sms_Stop_WithAnOpenOffer_OptsOutAndDoesNotAnswer(string text)
		{
			OpenOffer();
			var harness = new SmsHarness(_resolver);

			var response = await harness.Send(text);

			harness.Profiles.Verify(p => p.DisableTextMessagesForUserAsync(UserId, It.IsAny<CancellationToken>()), Times.Once);
			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
			response.Text.Should().Contain("turned off");
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task Sms_UnverifiedNumber_WithAnOpenOffer_TakesNoAction(bool linked)
		{
			OpenOffer();
			var harness = new SmsHarness(_resolver, verified: false, linked: linked);

			var response = await harness.Send("YES");

			response.Text.Should().Contain("hasn't been verified");
			_outreach.Verify(o => o.GetReplyTargetsAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task WebChat_WithMinutes_IsNotReadAsAnOutreachAnswer()
		{
			OpenOffer();
			var harness = new SmsHarness(_resolver, platform: ChatbotPlatform.WebChat);

			await harness.Send("yes 15");

			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		private sealed class SmsHarness
		{
			public readonly Mock<IUserProfileService> Profiles = new();
			public readonly ChatbotSession Session;
			private readonly ChatbotIngressService _ingress;
			private readonly ChatbotPlatform _platform;
			private readonly string _from;

			public SmsHarness(ITextResponseResolver resolver, string culture = "en", bool verified = true, bool linked = true,
				ChatbotPlatform platform = ChatbotPlatform.SmsTwilio)
			{
				_platform = platform;
				_from = platform == ChatbotPlatform.WebChat ? UserId : Phone;
				var identity = new ChatbotUserIdentity
				{
					Id = "identity-1", IsActive = true, UserId = UserId, Platform = platform, PlatformUserId = _from, LinkingMethod = "test"
				};
				var profile = new UserProfile { UserId = UserId, MobileNumber = "15555550100", MobileNumberVerified = verified, Language = culture };

				var identities = new Mock<IChatbotUserIdentityService>();
				identities.Setup(i => i.GetIdentityAsync(platform, _from)).ReturnsAsync(linked ? identity : null);
				identities.Setup(i => i.LinkUserAsync(UserId, platform, _from, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(identity);
				Profiles.Setup(p => p.GetProfileByUserIdAsync(UserId, It.IsAny<bool>())).ReturnsAsync(profile);
				Profiles.Setup(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>())).ReturnsAsync(profile);
				Profiles.Setup(p => p.DisableTextMessagesForUserAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(profile);

				Session = new ChatbotSession
				{
					SessionId = "session-1", UserId = UserId, DepartmentId = DepartmentId, Platform = platform, Culture = culture,
					State = ChatbotDialogState.Idle, CreatedAt = DateTime.UtcNow, LastActivity = DateTime.UtcNow
				};
				var sessions = new Mock<IChatbotSessionManager>();
				sessions.Setup(s => s.GetOrCreateSessionAsync(UserId, DepartmentId, platform, _from, It.IsAny<int>())).ReturnsAsync(Session);

				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetActiveSmsDepartmentForUserAsync(UserId, It.IsAny<bool>()))
					.ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Test Department" });
				var limits = new Mock<ILimitsService>();
				limits.Setup(l => l.CanDepartmentProvisionNumberAsync(DepartmentId)).ReturnsAsync(true);
				var authorization = new Mock<IAuthorizationService>();
				authorization.Setup(a => a.IsUserValidWithinLimitsAsync(UserId, DepartmentId)).ReturnsAsync(true);
				var rateLimiter = new Mock<IChatbotRateLimiter>();
				rateLimiter.Setup(r => r.TryAcquireAsync(UserId, DepartmentId, It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(true);
				var departmentConfig = new Mock<IChatbotDepartmentConfigService>();
				departmentConfig.Setup(c => c.GetConfigAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new ChatbotDepartmentConfig
				{
					DepartmentId = DepartmentId, IsEnabled = true, AllowedPlatforms = "*", SessionTtlMinutes = 12
				});

				_ingress = new ChatbotIngressService(identities.Object, sessions.Object, Mock.Of<IChatbotIntentRouter>(),
					Array.Empty<IChatbotActionHandler>(), new ConversationEngine(), Mock.Of<IChatbotTemplateRenderer>(), Profiles.Object,
					departments.Object, Mock.Of<IDepartmentSettingsService>(), limits.Object, authorization.Object, departmentConfig.Object,
					rateLimiter.Object, Mock.Of<ISecurityPinService>(), resolver, Mock.Of<IChatbotConversationalFallback>(),
					Mock.Of<IChatbotMessageLogRepository>());
			}

			public Task<ChatbotResponse> Send(string text) =>
				_ingress.ProcessMessageAsync(new ChatbotMessage { From = _from, Text = text, Platform = _platform });
		}
	}
}
