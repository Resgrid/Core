using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Services.Controllers;
using Resgrid.Web.Services.Twilio;
using Twilio.AspNet.Common;
using Twilio.TwiML;
using Gather = Twilio.TwiML.Voice.Gather;
using Say = Twilio.TwiML.Voice.Say;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Shifts SM5 outreach calls (shifts plan §4.10): the offer call takes 1 / 2 / 9 and the recall call 1 (then the minutes and #) / 2 / 9,
	/// each answer goes through the vacancy or recall service on the Voice channel, and the member hears it in their own voice and language.
	/// </summary>
	[TestFixture]
	public class TwilioOutreachVoiceTests
	{
		private const string Token = "0123456789abcdef0123456789abcdef";

		private Mock<IShiftOutreachService> _outreach;
		private Mock<IVacancyService> _vacancies;
		private Mock<IRecallService> _recalls;
		private Mock<ITwilioVoiceResponseService> _prompts;
		private readonly List<(string Text, string Voice)> _spoken = new();
		private OutreachVoiceScript _script;

		[SetUp]
		public void SetUp()
		{
			_spoken.Clear();
			_script = new OutreachVoiceScript
			{
				Found = true, Open = true, Kind = OutreachKinds.VacancyOffer, DepartmentId = 7, UserId = "member-1", Culture = "de", Voice = "de",
				Prompt = "Offer prompt", Menu = ShiftOutreachText.VoiceMenu(OutreachKinds.VacancyOffer, "de")
			};
			_outreach = new Mock<IShiftOutreachService>();
			_outreach.Setup(o => o.GetVoiceScriptAsync(It.IsAny<OutreachKinds>(), Token, It.IsAny<DateTime>())).ReturnsAsync(() => _script);
			_vacancies = new Mock<IVacancyService>();
			_recalls = new Mock<IRecallService>();
			_prompts = new Mock<ITwilioVoiceResponseService>();
			_prompts.Setup(p => p.AppendPromptAsync(It.IsAny<VoiceResponse>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Callback((VoiceResponse r, string text, CancellationToken _, string voice) => { _spoken.Add((text, voice)); r.Append(new Say(text)); })
				.Returns(Task.CompletedTask);
			_prompts.Setup(p => p.AppendPromptAsync(It.IsAny<Gather>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Callback((Gather g, string text, CancellationToken _, string voice) => { _spoken.Add((text, voice)); g.Append(new Say(text)); })
				.Returns(Task.CompletedTask);
		}

		private TwilioController Controller()
		{
			return new TwilioController(Mock.Of<IDepartmentSettingsService>(), Mock.Of<INumbersService>(), Mock.Of<ILimitsService>(), Mock.Of<ICallsService>(),
				Mock.Of<IQueueService>(), Mock.Of<IDepartmentsService>(), Mock.Of<IUserProfileService>(), Mock.Of<ITextCommandService>(),
				Mock.Of<IActionLogsService>(), Mock.Of<IUserStateService>(), Mock.Of<ICommunicationService>(), Mock.Of<IGeoLocationProvider>(),
				Mock.Of<IDepartmentGroupsService>(), Mock.Of<ICustomStateService>(), Mock.Of<IUnitsService>(), Mock.Of<IUsersService>(),
				Mock.Of<ICalendarService>(), Mock.Of<ICommunicationTestService>(), Mock.Of<IEncryptionService>(), _prompts.Object,
				Mock.Of<IFeatureToggleService>(), Mock.Of<ITextDepartmentSwitchService>(), Mock.Of<IDispatchRecommendationService>(),
				Mock.Of<IDispatchScopeService>(), Mock.Of<IAuthorizationService>(), Mock.Of<IAdpReleaseService>(), Mock.Of<IProtectedProjectionService>(),
				Mock.Of<IDepartmentPhoneNumbersService>(), Mock.Of<IIntakeService>(), Mock.Of<IVoiceIntakeService>(), Mock.Of<ITextMessageProvider>(),
				Mock.Of<IIntakeConversationService>(), Mock.Of<IIntakeConversationOperations>(), Mock.Of<IIntakeScreeningService>(),
				Mock.Of<IDispatcherInboundTextHandler>(), Mock.Of<IDispatcherInboundVoiceHandler>(), Mock.Of<IVoiceIntakeRecordingService>(),
				_outreach.Object, _vacancies.Object, _recalls.Object, new HostedDispatchVoiceCallFlow(Mock.Of<IHostedDispatchVoiceIntakeService>(),
					Mock.Of<IDepartmentPhoneNumbersService>(), Mock.Of<IDispatcherInboundVoiceHandler>(), Mock.Of<IVoiceIntakeService>(), Mock.Of<IIntakeService>()))
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
			};
		}

		private static XElement TwiML(ActionResult result)
		{
			result.Should().BeOfType<ContentResult>();
			return XDocument.Parse(((ContentResult)result).Content).Root;
		}

		private static VoiceRequest Digits(string digits) => new() { Digits = digits };

		// ---- offer call ----

		[Test]
		public async Task OfferCall_ReadsTheOfferAndMenuTwice_InTheMembersVoice()
		{
			var xml = TwiML(await Controller().ShiftOfferCall(Token));

			var gathers = xml.Elements("Gather").ToList();
			gathers.Should().HaveCount(2);
			gathers.Should().OnlyContain(g => (string)g.Attribute("numDigits") == "1"
				&& ((string)g.Attribute("action")).EndsWith("/api/Twilio/ShiftOfferCallRespond?token=" + Token) && (string)g.Attribute("method") == "GET");
			_spoken.Select(s => s.Text).Should().Contain(new[] { "Offer prompt", _script.Menu, ShiftOutreachText.Text("VoiceNoAnswer", "de") });
			_spoken.Should().OnlyContain(s => s.Voice == "de");
			xml.Elements("Hangup").Should().ContainSingle();
		}

		[Test]
		public async Task OfferCall_NoLongerOpen_SaysSoAndHangsUp()
		{
			_script.Open = false;

			var xml = TwiML(await Controller().ShiftOfferCall(Token));

			xml.Elements("Gather").Should().BeEmpty();
			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("VoiceNotOpen", "de"));
			xml.Elements("Hangup").Should().ContainSingle();
		}

		[TestCase("1", true, OfferResponseOutcomes.Filled, "OfferFilled")]
		[TestCase("2", false, OfferResponseOutcomes.Declined, "OfferDeclined")]
		[TestCase("1", true, OfferResponseOutcomes.TooLate, "OfferTooLate")]
		public async Task OfferRespond_AnswersByVoice_AndSpeaksTheOutcome(string digits, bool accept, OfferResponseOutcomes outcome, string key)
		{
			_vacancies.Setup(v => v.RespondByTokenAsync(Token, accept, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new OfferResponseResult { Outcome = outcome });

			var xml = TwiML(await Controller().ShiftOfferCallRespond(Token, Digits(digits)));

			_vacancies.Verify(v => v.RespondByTokenAsync(Token, accept, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()), Times.Once);
			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text(key, "de"));
			xml.Elements("Hangup").Should().ContainSingle();
		}

		[Test]
		public async Task OfferRespond_Nine_RepeatsTheOffer()
		{
			var xml = TwiML(await Controller().ShiftOfferCallRespond(Token, Digits("9")));

			((string)xml.Element("Redirect")).Should().EndWith("/api/Twilio/ShiftOfferCall?token=" + Token);
			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task OfferRespond_OtherKey_IsInvalid_AndRepeats()
		{
			var xml = TwiML(await Controller().ShiftOfferCallRespond(Token, Digits("5")));

			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("VoiceInvalid", "de"));
			((string)xml.Element("Redirect")).Should().EndWith("/api/Twilio/ShiftOfferCall?token=" + Token);
			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task OfferRespond_ServiceFailure_SaysTheAnswerWasNotRecorded()
		{
			_vacancies.Setup(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("db down"));

			TwiML(await Controller().ShiftOfferCallRespond(Token, Digits("1")));

			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("VoiceError", "de"));
		}

		[Test]
		public async Task UnknownToken_IsNotOpen()
		{
			var xml = TwiML(await Controller().ShiftOfferCallRespond("other", Digits("1")));

			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("VoiceNotOpen", "en"));
			xml.Elements("Hangup").Should().ContainSingle();
			_vacancies.Verify(v => v.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---- recall call ----

		private void RecallScript(OutreachKinds kind = OutreachKinds.EmergencyRecall)
		{
			_script.Kind = kind;
			_script.Culture = "en";
			_script.Voice = "en-us";
			_script.Prompt = "Recall prompt";
			_script.Menu = ShiftOutreachText.VoiceMenu(kind, "en");
		}

		[Test]
		public async Task RecallCall_GathersOneKey()
		{
			RecallScript();

			var xml = TwiML(await Controller().RecallCall(Token));

			xml.Elements("Gather").Should().HaveCount(2).And
				.OnlyContain(g => ((string)g.Attribute("action")).EndsWith("/api/Twilio/RecallCallRespond?token=" + Token));
			_spoken.Select(s => s.Text).Should().Contain("Recall prompt");
		}

		[Test]
		public async Task RecallRespond_Coming_RecordsAtOnce_ThenAsksForTheMinutes()
		{
			RecallScript();
			_recalls.Setup(r => r.RespondByTokenAsync(Token, true, null, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RecallResponseResult { Outcome = RecallResponseOutcomes.Recorded, Kind = (int)RecallKinds.Emergency });

			var xml = TwiML(await Controller().RecallCallRespond(Token, Digits("1")));

			_recalls.Verify(r => r.RespondByTokenAsync(Token, true, null, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()), Times.Once);
			var gather = xml.Element("Gather");
			gather.Should().NotBeNull();
			((string)gather.Attribute("finishOnKey")).Should().Be("#");
			((string)gather.Attribute("action")).Should().EndWith("/api/Twilio/RecallCallEta?token=" + Token);
			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("VoiceEta", "en"), ShiftOutreachText.Text("RecallComing", "en"));
		}

		[Test]
		public async Task RecallEta_RecordsTheMinutes()
		{
			RecallScript();
			_recalls.Setup(r => r.RespondByTokenAsync(Token, true, 15, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RecallResponseResult { Outcome = RecallResponseOutcomes.Recorded, Kind = (int)RecallKinds.Emergency });

			TwiML(await Controller().RecallCallEta(Token, Digits("15")));

			_recalls.Verify(r => r.RespondByTokenAsync(Token, true, 15, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()), Times.Once);
			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("RecallComingEta", "en", "15"));
		}

		[Test]
		public async Task RecallEta_NoMinutes_KeepsTheComingAnswer()
		{
			RecallScript();

			TwiML(await Controller().RecallCallEta(Token, Digits("")));

			_recalls.Verify(r => r.RespondByTokenAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int?>(), It.IsAny<OutreachResponseChannels>(), It.IsAny<CancellationToken>()), Times.Never);
			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("RecallComing", "en"));
		}

		[Test]
		public async Task RecallRespond_Cant_IsRecorded_WithoutAskingForMinutes()
		{
			RecallScript();
			_recalls.Setup(r => r.RespondByTokenAsync(Token, false, null, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RecallResponseResult { Outcome = RecallResponseOutcomes.Recorded, Kind = (int)RecallKinds.Emergency });

			var xml = TwiML(await Controller().RecallCallRespond(Token, Digits("2")));

			xml.Elements("Gather").Should().BeEmpty();
			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("RecallCant", "en"));
		}

		[Test]
		public async Task PollRespond_Available_DoesNotAskForMinutes()
		{
			RecallScript(OutreachKinds.DeploymentPoll);
			_recalls.Setup(r => r.RespondByTokenAsync(Token, true, null, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RecallResponseResult { Outcome = RecallResponseOutcomes.Recorded, Kind = (int)RecallKinds.DeploymentPoll });

			var xml = TwiML(await Controller().RecallCallRespond(Token, Digits("1")));

			xml.Elements("Gather").Should().BeEmpty();
			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("PollAvailable", "en"));
		}

		[Test]
		public async Task RecallRespond_Closed_SaysSo()
		{
			RecallScript();
			_recalls.Setup(r => r.RespondByTokenAsync(Token, true, null, OutreachResponseChannels.Voice, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RecallResponseResult { Outcome = RecallResponseOutcomes.Closed });

			var xml = TwiML(await Controller().RecallCallRespond(Token, Digits("1")));

			xml.Elements("Gather").Should().BeEmpty();
			_spoken.Select(s => s.Text).Should().Equal(ShiftOutreachText.Text("RecallClosed", "en"));
		}
	}
}
