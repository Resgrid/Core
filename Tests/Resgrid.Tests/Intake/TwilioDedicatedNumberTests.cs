using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Moq.Protected;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers;
using Resgrid.Web.Services.Models;
using Resgrid.Web.Services.Twilio;
using Twilio.TwiML;
using IntakeConfig = Resgrid.Config.IntakeConfig;
using SystemBehaviorConfig = Resgrid.Config.SystemBehaviorConfig;
using Gather = Twilio.TwiML.Voice.Gather;
using Play = Twilio.TwiML.Voice.Play;
using Say = Twilio.TwiML.Voice.Say;

namespace Resgrid.Tests.Intake
{
	/// <summary>
	/// Twilio routing for a department's dedicated number: texts become intake (acks from the master number), a lapsed number
	/// refuses politely, the master number keeps every existing path; calls reach the member IVR, guided intake or the text-only
	/// message as VoiceIntakeService decides.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class TwilioDedicatedNumberTests
	{
		private const int DepartmentId = 55;
		private const string Dedicated = "+17755550100";
		private const string Caller = "+15305550199";
		private const string SmsId1 = "SM11111111111111111111111111111111";
		private const string SmsId2 = "SM22222222222222222222222222222222";
		private const string SmsId3 = "SM33333333333333333333333333333333";
		private string _previousAccountSid;

		private Mock<IDepartmentPhoneNumbersService> _numbers;
		private Mock<IIntakeService> _intake;
		private Mock<IVoiceIntakeService> _voice;
		private Mock<ITextMessageProvider> _text;
		private Mock<IUserProfileService> _profiles;
		private Mock<IDepartmentsService> _departments;
		private Mock<ITextCommandService> _commands;
		private Mock<INumbersService> _legacyNumbers;
		private Mock<ILimitsService> _limits;
		private Mock<ITwilioVoiceResponseService> _prompts;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IIntakeConversationService> _conversations;
		private Mock<IIntakeConversationOperations> _conversationOperations;
		private Mock<ICommunicationTestService> _communicationTests;
		private Mock<IIntakeScreeningService> _screening;
		private Mock<IVoiceIntakeRecordingService> _recording;
		private Mock<IDispatcherInboundVoiceHandler> _voiceDesk;
		private Mock<IHostedDispatchAmbiguousSmsService> _smsRecovery;
		private IntakeConversation _thread;
		private DepartmentPhoneNumber _number;
		private IntakeEnvelope _received;
		private readonly List<string> _spoken = new List<string>();

		[SetUp]
		public void SetUp()
		{
			_previousAccountSid = NumberProviderConfig.TwilioAccountSid;
			NumberProviderConfig.TwilioAccountSid = "AC11111111111111111111111111111111";
			_received = null;
			_spoken.Clear();
			_number = new DepartmentPhoneNumber { DepartmentPhoneNumberId = "private-number-1", DepartmentId = DepartmentId, PhoneNumber = Dedicated, Status = (int)DepartmentPhoneNumberStatuses.Active, SmsIntakeEnabled = true, VoiceIntakeEnabled = true, VoiceCapable = true };

			_numbers = new Mock<IDepartmentPhoneNumbersService>();
			_numbers.Setup(n => n.GetByNumberAsync(Dedicated)).ReturnsAsync(() => _number);
			_intake = new Mock<IIntakeService>();
			_intake.Setup(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
				.Callback((IntakeEnvelope e, CancellationToken _) => _received = e)
				.ReturnsAsync((IntakeEnvelope e, CancellationToken _) => e.RefusalReason != null
					? new IntakeResult { State = IntakeMessageStates.Refused, Reason = e.RefusalReason }
					: new IntakeResult { State = IntakeMessageStates.CallCreated, CallId = 900, Acknowledgement = "Received by Springfield Fire." });
			_voice = new Mock<IVoiceIntakeService>();
			_voiceDesk = new Mock<IDispatcherInboundVoiceHandler>();
			_text = new Mock<ITextMessageProvider>();
			_profiles = new Mock<IUserProfileService>();
			_departments = new Mock<IDepartmentsService>();
			_commands = new Mock<ITextCommandService>();
			_commands.Setup(c => c.DetermineType(It.IsAny<string>())).Returns(new TextCommandPayload { Type = TextCommandTypes.None });
			_legacyNumbers = new Mock<INumbersService>();
			_limits = new Mock<ILimitsService>();
			_flags = new Mock<IFeatureToggleService>();
			_thread = null;
			_conversations = new Mock<IIntakeConversationService>();
			_conversations.Setup(c => c.FindOpenForReplyAsync(IntakeChannelTypes.Sms, Caller, It.IsAny<DateTime>())).ReturnsAsync(() => _thread);
			_conversations.Setup(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_conversationOperations = new Mock<IIntakeConversationOperations>();
			_smsRecovery = new Mock<IHostedDispatchAmbiguousSmsService>();
			_screening = new Mock<IIntakeScreeningService>();
			_recording = new Mock<IVoiceIntakeRecordingService>();
			_communicationTests = new Mock<ICommunicationTestService>();
			_prompts = new Mock<ITwilioVoiceResponseService>();
			_prompts.Setup(p => p.AppendPromptAsync(It.IsAny<VoiceResponse>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Callback((VoiceResponse r, string text, CancellationToken _, string __) => { _spoken.Add(text); r.Append(new Play(new Uri("https://tts.example/p.wav"))); })
				.Returns(Task.CompletedTask);
			_prompts.Setup(p => p.AppendPromptAsync(It.IsAny<Gather>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Callback((Gather g, string text, CancellationToken _, string __) => { _spoken.Add(text); g.Append(new Play(new Uri("https://tts.example/p.wav"))); })
				.Returns(Task.CompletedTask);
		}

		[TearDown]
		public void RestoreAccountSid() => NumberProviderConfig.TwilioAccountSid = _previousAccountSid;

		private TwilioController SmsController()
		{
			var controller = Controller();
			controller.Request.Method = HttpMethods.Post;
			controller.Request.ContentType = "application/x-www-form-urlencoded";
			return controller;
		}

		private TwilioController Controller()
		{
			return new TwilioController(Mock.Of<IDepartmentSettingsService>(), _legacyNumbers.Object, _limits.Object, Mock.Of<ICallsService>(), Mock.Of<IQueueService>(),
				_departments.Object, _profiles.Object, _commands.Object, Mock.Of<IActionLogsService>(), Mock.Of<IUserStateService>(), Mock.Of<ICommunicationService>(),
				Mock.Of<IGeoLocationProvider>(), Mock.Of<IDepartmentGroupsService>(), Mock.Of<ICustomStateService>(), Mock.Of<IUnitsService>(), Mock.Of<IUsersService>(),
				Mock.Of<ICalendarService>(), _communicationTests.Object, Mock.Of<IEncryptionService>(), _prompts.Object, _flags.Object,
				Mock.Of<ITextDepartmentSwitchService>(), Mock.Of<IDispatchRecommendationService>(), Mock.Of<IDispatchScopeService>(),
				Mock.Of<Resgrid.Model.Services.IAuthorizationService>(), Mock.Of<IAdpReleaseService>(), Mock.Of<IProtectedProjectionService>(),
				_numbers.Object, _intake.Object, _voice.Object, _text.Object, _conversations.Object, _conversationOperations.Object, _screening.Object,
				Mock.Of<IDispatcherInboundTextHandler>(), _voiceDesk.Object,
				_recording.Object, Mock.Of<IShiftOutreachService>(), Mock.Of<IVacancyService>(), Mock.Of<IRecallService>(), new HostedDispatchVoiceCallFlow(Mock.Of<IHostedDispatchVoiceIntakeService>(),
					Mock.Of<IDepartmentPhoneNumbersService>(), Mock.Of<IDispatcherInboundVoiceHandler>(), Mock.Of<IVoiceIntakeService>(), null, null),
				ambiguousSms: _smsRecovery.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
			};
		}

		private static TwilioMessage Text(string to = Dedicated, string body = "Need a lift assist at 12 Oak St") =>
			new TwilioMessage { To = to, From = Caller, Body = body, MessageSid = SmsId1, AccountSid = NumberProviderConfig.TwilioAccountSid };

		private static string Content(ActionResult result) => ((ContentResult)result).Content;

		[Test]
		public async Task a_text_to_a_dedicated_number_is_intake_and_the_ack_goes_from_the_master_number()
		{
			var result = await SmsController().IncomingMessage(Text());

			_received.ChannelType.Should().Be(IntakeChannelTypes.Sms);
			_received.ChannelAddress.Should().Be(Dedicated);
			_received.Sender.Should().Be(Caller);
			_received.ProviderMessageId.Should().Be(SmsId1);
			_received.RefusalReason.Should().BeNull();
			_received.OpensConversation.Should().BeTrue("a text to a dedicated number continues as a conversation on the master number");
			Content(result).Should().NotContain("<Message>", "the dedicated number never sends; replies go from the master number");
			_text.Verify(t => t.SendTextMessage(Caller, "Received by Springfield Fire.", null, It.IsAny<MobileCarriers>(), DepartmentId, false, false, 0), Times.Once);
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never, "intake runs before profile routing");
			_legacyNumbers.Verify(n => n.SaveInboundMessageEventAsync(It.IsAny<InboundMessageEvent>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task a_lapsed_number_records_a_refusal_and_replies_politely()
		{
			_number.Status = (int)DepartmentPhoneNumberStatuses.Lapsed;

			await SmsController().IncomingMessage(Text());

			_received.RefusalReason.Should().Be("NumberLapsed");
			_received.OpensConversation.Should().BeFalse();
			_text.Verify(t => t.SendTextMessage(Caller, TwilioController.LapsedNumberReply, null, It.IsAny<MobileCarriers>(), DepartmentId, false, false, 0), Times.Once);
		}

		[TestCase("73822")]
		[TestCase("AMAZON")]
		[TestCase("+12345")]
		public async Task a_text_from_a_short_code_or_sender_id_is_refused_and_never_answered(string from)
		{
			var result = await SmsController().IncomingMessage(new TwilioMessage { To = Dedicated, From = from, Body = "Your code is 123456", MessageSid = SmsId1, AccountSid = NumberProviderConfig.TwilioAccountSid });

			_received.RefusalReason.Should().Be("SenderNotPhoneNumber");
			_received.OpensConversation.Should().BeFalse();
			((ContentResult)result).StatusCode.Should().Be(StatusCodes.Status200OK);
			_text.Verify(t => t.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never);
		}

		[TestCase(IntakeMessageStates.SenderBlocked)]
		[TestCase(IntakeMessageStates.AddedToCall)]
		public async Task a_blocked_or_repeat_sender_gets_nothing_back(IntakeMessageStates state)
		{
			_intake.Setup(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new IntakeResult { State = state, CallId = state == IntakeMessageStates.AddedToCall ? 900 : (int?)null, Acknowledgement = "Received by Springfield Fire." });

			((ContentResult)await SmsController().IncomingMessage(Text())).StatusCode.Should().Be(StatusCodes.Status200OK);

			_text.Verify(t => t.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task stop_to_a_dedicated_number_creates_nothing_and_sends_nothing()
		{
			_commands.Setup(c => c.DetermineType("STOP")).Returns(new TextCommandPayload { Type = TextCommandTypes.Stop });

			await SmsController().IncomingMessage(Text(body: "STOP"));

			_received.Should().BeNull();
			_text.Verify(t => t.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public void the_sms_webhook_accepts_signed_form_post_only()
		{
			var action = typeof(TwilioController).GetMethod(nameof(TwilioController.IncomingMessage));
			action.GetCustomAttributes(false).OfType<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>()
				.SelectMany(attribute => attribute.HttpMethods).Should().Equal(HttpMethods.Post);
			action.GetCustomAttributes(false).OfType<ConsumesAttribute>().Single().ContentTypes
				.Should().Equal("application/x-www-form-urlencoded");
			action.GetCustomAttributes(false).OfType<Twilio.AspNet.Core.ValidateRequestAttribute>().Should().ContainSingle();
			action.GetParameters()[0].GetCustomAttributes(false).OfType<FromFormAttribute>().Should().ContainSingle();
			Resgrid.Providers.NumberProvider.DedicatedNumberCarrierSettings.SmsMethod.Should().Be(HttpMethods.Post);
		}

		[TestCase("wrong-account")]
		[TestCase("invalid-destination")]
		[TestCase("invalid-message-id")]
		public async Task sms_with_invalid_carrier_identity_does_not_enter_intake(string invalidField)
		{
			var message = Text();
			switch (invalidField)
			{
				case "wrong-account":
					message.AccountSid = "AC99999999999999999999999999999999";
					break;
				case "invalid-destination":
					message.To = "not a number";
					break;
				case "invalid-message-id":
					message.MessageSid = "SM1";
					break;
			}

			(await SmsController().IncomingMessage(message)).Should().BeOfType<BadRequestResult>();
			_received.Should().BeNull();
			_legacyNumbers.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task media_only_form_post_receives_a_text_alternative()
		{
			var message = Text(body: null);
			message.MessageSid = "MM11111111111111111111111111111111";
			message.NumMedia = 1;

			var result = await SmsController().IncomingMessage(message);

			Content(result).Should().Contain("Please send the report as text or contact your dispatcher");
			_received.Should().BeNull();
			_legacyNumbers.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task carrier_stop_with_a_localized_keyword_closes_the_private_thread_without_importing_the_text()
		{
			var thread = new IntakeConversation { IntakeConversationId = "conv", DepartmentId = DepartmentId, State = (int)IntakeConversationStates.Open };
			_conversationOperations.Setup(operations => operations.GetPrivateLineStopTargetsAsync(DepartmentId, NumberProviderConfig.TwilioAccountSid,
				Caller, Dedicated, SmsId1, It.IsAny<CancellationToken>())).ReturnsAsync([thread]);
			var request = Text(body: "BAJA");
			request.OptOutType = "STOP";

			Content(await SmsController().IncomingMessage(request)).Should().NotContain("<Message>");

			_conversations.Verify(service => service.HandleParticipantMessageAsync(thread, SmsId1, "STOP", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_received.Should().BeNull();
			_legacyNumbers.Invocations.Should().BeEmpty();
		}

		[TestCase("START")]
		[TestCase("HELP")]
		public async Task carrier_control_metadata_without_a_body_never_creates_a_report_or_sends_a_second_reply(string action)
		{
			var request = Text(body: null);
			request.OptOutType = action;

			Content(await SmsController().IncomingMessage(request)).Should().NotContain("<Message>");

			_received.Should().BeNull();
			_legacyNumbers.Invocations.Should().BeEmpty();
			_conversationOperations.Invocations.Should().BeEmpty();
		}

		[TestCase("CT-AB23")]
		[TestCase("CT-AB23 smoke at the gate")]
		public async Task communication_test_like_content_to_a_private_number_remains_a_report(string body)
		{
			await SmsController().IncomingMessage(Text(body: body));

			_received.Body.Should().Be(body);
			_communicationTests.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task intake_that_failed_before_saving_answers_503_so_twilio_records_it()
		{
			_intake.Setup(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new IntakeResult { State = IntakeMessageStates.Failed, Reason = "Failed" });

			var result = (ContentResult)await SmsController().IncomingMessage(Text());

			result.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
			result.Content.Should().NotContain("<Message>");
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never, "a failed intake text never reaches member commands");
		}

		[Test]
		public async Task a_duplicate_whose_first_delivery_has_no_call_yet_answers_503_not_an_acknowledgement()
		{
			_intake.Setup(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new IntakeResult { State = IntakeMessageStates.Duplicate, Reason = IntakeResultReasons.DuplicateInProgress });

			((ContentResult)await SmsController().IncomingMessage(Text())).StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

			_intake.Setup(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new IntakeResult { State = IntakeMessageStates.Duplicate, Reason = IntakeResultReasons.Duplicate, CallId = 900 });

			((ContentResult)await SmsController().IncomingMessage(Text())).StatusCode.Should().Be(StatusCodes.Status200OK, "a handled duplicate is done");
			_text.Verify(t => t.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task intake_that_threw_answers_503()
		{
			_intake.Setup(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("db"));

			((ContentResult)await SmsController().IncomingMessage(Text())).StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
		}

		[Test]
		public async Task a_recorded_text_whose_acknowledgement_fails_is_still_200()
		{
			_text.Setup(t => t.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()))
				.ThrowsAsync(new InvalidOperationException("carrier"));

			((ContentResult)await SmsController().IncomingMessage(Text())).StatusCode.Should().Be(StatusCodes.Status200OK, "the call exists; a retry would only be a duplicate");
		}

		[Test]
		public async Task the_master_number_keeps_the_existing_paths()
		{
			await SmsController().IncomingMessage(Text(to: "+18885550000"));

			_received.Should().BeNull();
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync("15305550199"), Times.AtLeastOnce);
		}

		[Test]
		public async Task a_dedicated_number_with_sms_intake_off_keeps_the_existing_paths()
		{
			_number.SmsIntakeEnabled = false;

			await SmsController().IncomingMessage(Text());

			_received.Should().BeNull();
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync("15305550199"), Times.AtLeastOnce);
		}

		private static TwilioGatherRequest Call() => new TwilioGatherRequest { To = Dedicated, From = Caller, CallSid = "CA1" };

		[TestCase("2", "es")]
		[TestCase("1", "en")]
		[TestCase("0", null)]
		[TestCase("", null)]
		[TestCase("9", null)]
		public async Task Private_voice_routes_keypad_and_no_key_to_the_desk_without_guided_intake(string digit, string language)
		{
			const string fallback = "+17755550201";
			var wasEnabled = IntakeConfig.PrivateDeskVoiceEnabled;
			var previousUrl = IntakeConfig.PrivateDeskLanguageMenuAudioUrl;
			var previousBase = SystemBehaviorConfig.ResgridApiBaseUrl;
			try
			{
				IntakeConfig.PrivateDeskVoiceEnabled = true;
				IntakeConfig.PrivateDeskLanguageMenuAudioUrl = "https://audio.example/english-spanish.wav";
				SystemBehaviorConfig.ResgridApiBaseUrl = "https://app.example";
				_number.VoiceIntakeEnabled = false;
				_voiceDesk.Setup(d => d.GetPrivateRouteAsync(_number, It.IsAny<bool>())).ReturnsAsync(new DispatcherDeskConfig
				{
					Enabled = true, RoutePrivateNumberVoice = true, MatchPrivateNumberVoiceLanguage = true, PrivateNumberVoiceFallback = fallback
				});
				_voice.Setup(v => v.CheckVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice, DepartmentId = DepartmentId });
				_voice.Setup(v => v.CheckPublicVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice, DepartmentId = DepartmentId });
				_voiceDesk.Setup(d => d.HandlePrivateAsync(_number, Caller, "CA1", fallback, language))
					.ReturnsAsync("<Response><Enqueue>private-test-queue</Enqueue></Response>");

				var entry = Content(await Controller().InboundVoice(Call()));
				entry.Should().Contain("input=\"dtmf\"").And.Contain("actionOnEmptyResult=\"true\"").And.Contain("english-spanish.wav");
				_voiceDesk.Verify(d => d.HandlePrivateAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);

				var routed = Content(await RecordingCallbackController(new Dictionary<string, string>
				{
					["CallSid"] = "CA1", ["From"] = Caller, ["To"] = Dedicated, ["Digits"] = digit
				}).PrivateVoiceLanguage(_number.DepartmentPhoneNumberId, "CA1"));

				routed.Should().Contain("<Enqueue>");
				_voiceDesk.Verify(d => d.HandlePrivateAsync(_number, Caller, "CA1", fallback, language), Times.Once);
				_voice.Verify(v => v.RouteAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
				_voice.Verify(v => v.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
				_recording.Verify(r => r.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
				_spoken.Should().BeEmpty();
			}
			finally
			{
				IntakeConfig.PrivateDeskVoiceEnabled = wasEnabled;
				IntakeConfig.PrivateDeskLanguageMenuAudioUrl = previousUrl;
				SystemBehaviorConfig.ResgridApiBaseUrl = previousBase;
			}
		}

		[Test]
		public async Task The_reviewed_site_menu_hands_the_selected_site_to_the_language_menu_and_old_choices_go_to_dispatch()
		{
			const string account = "AC22222222222222222222222222222222";
			const string leg = "CA11111111111111111111111111111111";
			const string fallback = "+17755550201";
			const string prompt = "https://audio.example/site-menu.wav";
			var previous = (IntakeConfig.PrivateDeskVoiceEnabled, IntakeConfig.PrivateDeskLanguageMenuAudioUrl,
				SystemBehaviorConfig.ResgridApiBaseUrl, NumberProviderConfig.TwilioAccountSid);
			try
			{
				(IntakeConfig.PrivateDeskVoiceEnabled, IntakeConfig.PrivateDeskLanguageMenuAudioUrl, SystemBehaviorConfig.ResgridApiBaseUrl,
					NumberProviderConfig.TwilioAccountSid) = (true, "https://audio.example/language-menu.wav", "https://app.example", account);
				var site = new PrivateDispatchSiteRoute { Digit = 3, Name = "North", PrimaryGroupId = 17 };
				var config = new DispatcherDeskConfig
				{
					Enabled = true, RoutePrivateNumberVoice = true, MatchPrivateNumberVoiceLanguage = true,
					PrivateNumberVoiceFallback = fallback, PrivateNumberSiteRoutes = [site], PrivateNumberSiteMenuAudioUrl = prompt
				};
				_voiceDesk.Setup(d => d.GetPrivateRouteAsync(_number, It.IsAny<bool>())).ReturnsAsync(config);
				_voice.Setup(v => v.CheckVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });
				_voice.Setup(v => v.CheckPublicVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });
				_voiceDesk.Setup(d => d.HandlePrivateSiteAsync(_number, Caller, leg, fallback, "es", site, null))
					.ReturnsAsync("<Response><Enqueue>site</Enqueue></Response>");
				_voiceDesk.Setup(d => d.HandlePrivateAsync(_number, Caller, leg, fallback, null))
					.ReturnsAsync("<Response><Enqueue>department</Enqueue></Response>");
				var fields = new Dictionary<string, string> { ["AccountSid"] = account, ["CallSid"] = leg, ["From"] = Caller, ["To"] = Dedicated, ["Digits"] = "3" };
				var entry = Content(await Controller().InboundVoice(new TwilioGatherRequest { To = Dedicated, From = Caller, CallSid = leg }));
				entry.Should().Contain("PrivateVoiceSite").And.Contain(prompt).And.NotContain("language-menu.wav");

				var version = PrivateDispatchSiteRoute.MenuVersion(prompt, [site]);
				var picked = Content(await RecordingCallbackController(fields).PrivateVoiceSite(_number.DepartmentPhoneNumberId, leg, version));
				picked.Should().Contain("language-menu.wav").And.Contain("site=3");
				fields["Digits"] = "2";
				Content(await RecordingCallbackController(fields).PrivateVoiceLanguage(_number.DepartmentPhoneNumberId, leg, 3, version))
					.Should().Contain("<Enqueue>site");
				config.PrivateNumberSiteRoutes = [site with { PrimaryGroupId = 99 }];
				Content(await RecordingCallbackController(fields).PrivateVoiceLanguage(_number.DepartmentPhoneNumberId, leg, 3, version))
					.Should().Contain("<Enqueue>department");
			}
			finally
			{
				(IntakeConfig.PrivateDeskVoiceEnabled, IntakeConfig.PrivateDeskLanguageMenuAudioUrl,
					SystemBehaviorConfig.ResgridApiBaseUrl, NumberProviderConfig.TwilioAccountSid) = previous;
			}
		}

		[Test]
		public async Task The_guided_keypad_prompt_emits_the_designed_timeout_and_caller_options()
		{
			const string account = "AC22222222222222222222222222222222";
			const string sid = "CA11111111111111111111111111111111";
			var challenge = new string('a', 32);
			const string unknown = "https://audio.example/es/unknown.wav";
			const string skip = "https://audio.example/es/skip.wav";
			var previous = (NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl,
				HostedDispatchLanguageConfig.GuidedUnknownOptionEsAudioUrl, HostedDispatchLanguageConfig.GuidedSkipOptionEsAudioUrl);
			try
			{
				(NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl,
					HostedDispatchLanguageConfig.GuidedUnknownOptionEsAudioUrl, HostedDispatchLanguageConfig.GuidedSkipOptionEsAudioUrl) =
					(account, "https://app.example", unknown, skip);
				var leg = new HostedVoiceLeg(DepartmentId, _number.DepartmentPhoneNumberId, account, sid, Caller, Dedicated);
				var question = new HostedVoiceQuestion("entry", "Entrada", "https://audio.example/entry.wav",
					Choices: [new("1", "Entrada norte", "finish")],
					Settings: new("entry", HostedVoiceAnswerKind.Text, 5, 1, true, true, false, null));
				var profile = new HostedVoiceProfile(DepartmentId, leg.NumberId, "es", "en", null, null, [question], []);
				var now = DateTimeOffset.UtcNow;
				var waiting = new HostedVoiceIntakeReceipt(leg, 1, 1, "reviewed", profile, HostedVoiceStep.RecordingNotice, challenge,
					0, now.AddMinutes(2), now, Answers: []);
				var voice = new Mock<IHostedDispatchVoiceIntakeService>();
				voice.Setup(v => v.ReadAsync(leg, It.IsAny<CancellationToken>())).ReturnsAsync(waiting);
				voice.Setup(v => v.ConfirmAsync(leg, challenge, "1", It.IsAny<CancellationToken>()))
					.ReturnsAsync(waiting with { Step = HostedVoiceStep.Ready, Challenge = new string('b', 32) });
				var flow = new HostedDispatchVoiceCallFlow(voice.Object, _numbers.Object, _voiceDesk.Object, _voice.Object, null, null);
				var request = RecordingCallbackController(new Dictionary<string, string>
					{ ["AccountSid"] = account, ["CallSid"] = sid, ["From"] = Caller, ["To"] = Dedicated, ["Digits"] = "1" });
				var controller = new HostedDispatchVoiceController(flow) { ControllerContext = request.ControllerContext };

				var result = (ContentResult)await controller.Consent(challenge);
				var response = XDocument.Parse(result.Content);
				var gather = response.Root?.Element("Gather");

				gather.Should().NotBeNull();
				((string)gather.Attribute("input")).Should().Be("dtmf");
				((string)gather.Attribute("timeout")).Should().Be("5");
				((string)gather.Attribute("actionOnEmptyResult")).Should().Be("true");
				gather.Elements("Play").Select(play => play.Value).Should().Equal(question.AudioUrl, unknown, skip);
				response.Descendants("Say").Should().BeEmpty();
			}
			finally
			{
				(NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl,
					HostedDispatchLanguageConfig.GuidedUnknownOptionEsAudioUrl, HostedDispatchLanguageConfig.GuidedSkipOptionEsAudioUrl) = previous;
			}
		}

		[TestCase(HostedVoiceStep.ProcessingNotice)]
		[TestCase(HostedVoiceStep.RecordingNotice)]
		[TestCase(HostedVoiceStep.CaptionsNotice)]
		[TestCase(HostedVoiceStep.SpokenReplyNotice)]
		public async Task The_reviewed_notice_plays_before_the_consent_keypad_opens(HostedVoiceStep step)
		{
			var previous = (HostedDispatchLanguageConfig.Enabled, SystemBehaviorConfig.ResgridApiBaseUrl);
			try
			{
				(HostedDispatchLanguageConfig.Enabled, SystemBehaviorConfig.ResgridApiBaseUrl) = (true, "https://app.example");
				var leg = new HostedVoiceLeg(DepartmentId, _number.DepartmentPhoneNumberId,
					"AC22222222222222222222222222222222", "CA11111111111111111111111111111111", Caller, Dedicated);
				var profile = new HostedVoiceProfile(DepartmentId, leg.NumberId, "es", "en",
					new("Processing", "https://audio.example/processing.wav"), new("Recording", "https://audio.example/recording.wav"),
					[], [], new("Spoken replies", "https://audio.example/replies.wav"), new("Captions", "https://audio.example/captions.wav"));
				var notice = step switch
				{
					HostedVoiceStep.ProcessingNotice => profile.ProcessingNotice,
					HostedVoiceStep.RecordingNotice => profile.RecordingNotice,
					HostedVoiceStep.CaptionsNotice => profile.CaptionsNotice,
					_ => profile.SpokenReplyNotice
				};
				var now = DateTimeOffset.UtcNow;
				var receipt = new HostedVoiceIntakeReceipt(leg, 1, 1, "reviewed", profile, step, new string('a', 32),
					0, now.AddMinutes(2), now, Answers: []);
				var voice = new Mock<IHostedDispatchVoiceIntakeService>();
				voice.Setup(v => v.OfferAsync(leg, "es", It.IsAny<CancellationToken>(), It.IsAny<bool>(), null)).ReturnsAsync(receipt);
				var flow = new HostedDispatchVoiceCallFlow(voice.Object, _numbers.Object, _voiceDesk.Object, _voice.Object, null, null);

				var twiml = await flow.OfferAsync(_number, leg.AccountSid, leg.CallSid, Caller, "es", CancellationToken.None);
				var response = XDocument.Parse(twiml.ToString());

				response.Root.Elements().Select(element => element.Name.LocalName).Should().Equal("Play", "Gather", "Redirect");
				response.Root.Element("Play").Value.Should().Be(notice.AudioUrl);
				var gather = response.Root.Element("Gather");
				((string)gather.Attribute("input")).Should().Be("dtmf");
				((string)gather.Attribute("action")).Should().Contain("PrivateVoiceAssistanceConsent?challenge=" + receipt.Challenge);
				((string)gather.Attribute("actionOnEmptyResult")).Should().Be("true");
				response.Descendants("Say").Should().BeEmpty();
			}
			finally
			{
				(HostedDispatchLanguageConfig.Enabled, SystemBehaviorConfig.ResgridApiBaseUrl) = previous;
			}
		}

		[TestCase("")]
		[TestCase("http://audio.example/skip.wav")]
		public async Task Missing_or_invalid_audio_on_an_advanced_turn_routes_the_existing_report_to_dispatch(string clip)
		{
			const string fallback = "+17755550201";
			const int callId = 193;
			var previous = (NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl,
				IntakeConfig.PrivateDeskVoiceEnabled, HostedDispatchLanguageConfig.GuidedSkipOptionEsAudioUrl);
			try
			{
				var leg = new HostedVoiceLeg(DepartmentId, _number.DepartmentPhoneNumberId,
					"AC22222222222222222222222222222222", "CA11111111111111111111111111111111", Caller, Dedicated);
				(NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl,
					IntakeConfig.PrivateDeskVoiceEnabled, HostedDispatchLanguageConfig.GuidedSkipOptionEsAudioUrl) =
					(leg.AccountSid, "https://app.example", true, clip);
				_voiceDesk.Setup(d => d.GetPrivateRouteAsync(_number, true)).ReturnsAsync(new DispatcherDeskConfig
					{ RoutePrivateNumberVoice = true, PrivateNumberVoiceFallback = fallback });
				_voiceDesk.Setup(d => d.HandlePrivateReportAsync(_number, Caller, leg.CallSid, fallback, "es", callId))
					.ReturnsAsync("<Response><Enqueue>department</Enqueue></Response>");
				_voice.Setup(v => v.CheckVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });
				_voice.Setup(v => v.CheckPublicVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });
				var question = new HostedVoiceQuestion("entry", "Entrada", "https://audio.example/entry.wav");
				var nextQuestion = new HostedVoiceQuestion("incident", "Incidente", "https://audio.example/incident.wav",
					Settings: new("incident", HostedVoiceAnswerKind.Text, 5, 1, false, true, false, null));
				var profile = new HostedVoiceProfile(DepartmentId, leg.NumberId, "es", "en", null, null, [question, nextQuestion], []);
				var now = DateTimeOffset.UtcNow;
				var answered = new HostedVoiceIntakeReceipt(leg, 1, 1, "reviewed", profile, HostedVoiceStep.Answered,
					new string('a', 32), 0, now.AddMinutes(2), now, Answers: [new("entry", "Entrada", "Norte", "North")]);
				var next = answered with { Step = HostedVoiceStep.Ready, Turn = 1, Revision = 2, Challenge = new string('b', 32) };
				var stopped = next with { Step = HostedVoiceStep.OriginalOnly, Revision = 3 };
				var voice = new Mock<IHostedDispatchVoiceIntakeService>();
				voice.SetupSequence(v => v.ReadAsync(leg, It.IsAny<CancellationToken>())).ReturnsAsync(answered).ReturnsAsync(stopped);
				voice.Setup(v => v.AdvanceAsync(leg, answered.Challenge, It.IsAny<CancellationToken>())).ReturnsAsync(next);
				voice.Setup(v => v.StopAsync(next, It.IsAny<CancellationToken>())).ReturnsAsync(true);
				voice.Setup(v => v.EnsureGuidedReportAsync(stopped, It.IsAny<CancellationToken>())).ReturnsAsync(callId);
				var flow = new HostedDispatchVoiceCallFlow(voice.Object, _numbers.Object, _voiceDesk.Object, _voice.Object, null, null);
				var request = RecordingCallbackController(new Dictionary<string, string>
					{ ["AccountSid"] = leg.AccountSid, ["CallSid"] = leg.CallSid, ["From"] = Caller, ["To"] = Dedicated });
				var controller = new HostedDispatchVoiceController(flow) { ControllerContext = request.ControllerContext };

				var result = (ContentResult)await controller.Continue(answered.Challenge);

				result.Content.Should().Contain("<Enqueue>department</Enqueue>").And.NotContain("<Say");
				voice.Verify(v => v.StopAsync(next, It.IsAny<CancellationToken>()), Times.Once);
			}
			finally
			{
				(NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl,
					IntakeConfig.PrivateDeskVoiceEnabled, HostedDispatchLanguageConfig.GuidedSkipOptionEsAudioUrl) = previous;
			}
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task Guided_readback_plays_the_protected_answer_and_reviewed_controls_or_routes_to_dispatch(bool synthesisSucceeds)
		{
			const string controls = "https://audio.example/en/readback.wav";
			const string fallback = "+17755550201";
			var previous = (NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl, IntakeConfig.PrivateDeskVoiceEnabled,
				HostedDispatchLanguageConfig.AzureSpeechKey, HostedDispatchLanguageConfig.GuidedReadbackControlsEnAudioUrl);
			try
			{
				var leg = new HostedVoiceLeg(DepartmentId, _number.DepartmentPhoneNumberId,
					"AC22222222222222222222222222222222", "CA11111111111111111111111111111111", Caller, Dedicated);
				(NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl, IntakeConfig.PrivateDeskVoiceEnabled,
					HostedDispatchLanguageConfig.AzureSpeechKey, HostedDispatchLanguageConfig.GuidedReadbackControlsEnAudioUrl) =
					(leg.AccountSid, "https://app.example", true, "synthetic-key", controls);
				_voiceDesk.Setup(d => d.GetPrivateRouteAsync(_number, true)).ReturnsAsync(new DispatcherDeskConfig
					{ RoutePrivateNumberVoice = true, PrivateNumberVoiceFallback = fallback });
				_voiceDesk.Setup(d => d.HandlePrivateReportAsync(_number, Caller, leg.CallSid, fallback, "en", 193))
					.ReturnsAsync("<Response><Enqueue>department</Enqueue></Response>");
				_voice.Setup(v => v.CheckVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });
				_voice.Setup(v => v.CheckPublicVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });

				var question = new HostedVoiceQuestion("entry", "Entry", "https://audio.example/entry.wav",
					Settings: new("entry", HostedVoiceAnswerKind.Text, 6, 1, false, false, true, null));
				var profile = new HostedVoiceProfile(DepartmentId, leg.NumberId, "en", "es", null, null, [question], []);
				var now = DateTimeOffset.UtcNow;
				var pending = new HostedVoiceIntakeReceipt(leg, 1, 1, "reviewed", profile, HostedVoiceStep.ReadbackPending,
					new string('a', 32), 0, now.AddMinutes(2), now, Answers: []) { Candidate = new("entry", "Entry", "North", "Norte") };
				var preparing = pending with { Step = HostedVoiceStep.PreparingReadback, Revision = 2 };
				var confirmation = preparing with { Step = HostedVoiceStep.ConfirmingAnswer, Revision = 3, Challenge = new string('b', 32) };
				var stopped = preparing with { Step = HostedVoiceStep.OriginalOnly, Revision = 3 };
				var voice = new Mock<IHostedDispatchVoiceIntakeService>();
				voice.SetupSequence(v => v.ReadAsync(leg, It.IsAny<CancellationToken>())).ReturnsAsync(pending).ReturnsAsync(preparing).ReturnsAsync(stopped);
				voice.Setup(v => v.BeginReadbackAsync(pending, It.IsAny<CancellationToken>())).ReturnsAsync(new HostedVoiceReadbackPreparation(preparing, "eastus2", "North"));
				voice.Setup(v => v.SaveReadbackAsync(preparing, It.Is<byte[]>(audio => audio != null && audio.Length == 2), It.IsAny<CancellationToken>()))
					.ReturnsAsync(confirmation);
				voice.Setup(v => v.StopAsync(preparing, It.IsAny<CancellationToken>())).ReturnsAsync(true);
				voice.Setup(v => v.EnsureGuidedReportAsync(stopped, It.IsAny<CancellationToken>())).ReturnsAsync(193);
				var encryption = new Mock<IEncryptionService>();
				encryption.Setup(e => e.Encrypt(It.IsAny<string>())).Returns("enc2:protected-readback-ticket");
				var http = new Mock<HttpMessageHandler>();
				http.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
					.ReturnsAsync(new HttpResponseMessage(synthesisSucceeds ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
						{ Content = new ByteArrayContent([255, 127]) });
				using var client = new HttpClient(http.Object);
				var flow = new HostedDispatchVoiceCallFlow(voice.Object, _numbers.Object, _voiceDesk.Object, _voice.Object,
					new AzureDispatchSpeech(client), encryption.Object);
				var request = RecordingCallbackController(new Dictionary<string, string>
					{ ["AccountSid"] = leg.AccountSid, ["CallSid"] = leg.CallSid, ["From"] = Caller, ["To"] = Dedicated });
				var controller = new HostedDispatchVoiceController(flow) { ControllerContext = request.ControllerContext };

				var result = (ContentResult)await controller.Continue(pending.Challenge);
				var response = XDocument.Parse(result.Content);

				response.Descendants("Say").Should().BeEmpty();
				if (synthesisSucceeds)
				{
					var gather = response.Root.Element("Gather");
					gather.Elements("Play").Select(play => play.Value).Should()
						.Equal("https://app.example/api/Twilio/PrivateGuidedReadbackAudio?ticket=enc2%3Aprotected-readback-ticket", controls);
					((string)gather.Attribute("action")).Should().EndWith(confirmation.Challenge);
				}
				else
					response.Root.Element("Enqueue")?.Value.Should().Be("department");
			}
			finally
			{
				(NumberProviderConfig.TwilioAccountSid, SystemBehaviorConfig.ResgridApiBaseUrl, IntakeConfig.PrivateDeskVoiceEnabled,
					HostedDispatchLanguageConfig.AzureSpeechKey, HostedDispatchLanguageConfig.GuidedReadbackControlsEnAudioUrl) = previous;
			}
		}

		[Test]
		public async Task A_failed_assistance_read_can_still_route_to_the_signed_current_site()
		{
			const string account = "AC22222222222222222222222222222222";
			const string leg = "CA11111111111111111111111111111111";
			const string fallback = "+17755550201";
			var previous = (IntakeConfig.PrivateDeskVoiceEnabled, NumberProviderConfig.TwilioAccountSid);
			try
			{
				(IntakeConfig.PrivateDeskVoiceEnabled, NumberProviderConfig.TwilioAccountSid) = (true, account);
				var site = new PrivateDispatchSiteRoute { Digit = 3, Name = "North", PrimaryGroupId = 17 };
				_voiceDesk.Setup(d => d.GetPrivateRouteAsync(_number, true)).ReturnsAsync(new DispatcherDeskConfig
					{ RoutePrivateNumberVoice = true, PrivateNumberVoiceFallback = fallback, PrivateNumberSiteRoutes = [site] });
				_voiceDesk.Setup(d => d.HandlePrivateSiteAsync(_number, Caller, leg, fallback, null, site, null)).ReturnsAsync("<Response><Enqueue>site</Enqueue></Response>");
				_voice.Setup(v => v.CheckVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });
				_voice.Setup(v => v.CheckPublicVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });
				var evidence = new Mock<IHostedDispatchVoiceIntakeService>();
				evidence.Setup(v => v.ReadAsync(It.IsAny<HostedVoiceLeg>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
				var flow = new HostedDispatchVoiceCallFlow(evidence.Object, _numbers.Object, _voiceDesk.Object, _voice.Object, null, null);
				var request = RecordingCallbackController(new Dictionary<string, string>
					{ ["AccountSid"] = account, ["CallSid"] = leg, ["From"] = Caller, ["To"] = Dedicated, ["Digits"] = "0" });
				var controller = new HostedDispatchVoiceController(flow) { ControllerContext = request.ControllerContext };
				var result = await controller.Consent(new string('a', 32), site.Digit, PrivateDispatchSiteRoute.MenuVersion(null, [site]));
				((ContentResult)result).Content.Should().Contain("<Enqueue>site");
			}
			finally
			{
				(IntakeConfig.PrivateDeskVoiceEnabled, NumberProviderConfig.TwilioAccountSid) = previous;
			}
		}

		[Test]
		public async Task A_member_who_pressed_8_for_a_public_report_still_reaches_the_staffed_route()
		{
			// PR 606 review: the human route re-checked the caller with the member-menu check, so a member who chose the public report
			// (option 8) was sent to Unavailable instead of the department's staffed route.
			const string account = "AC22222222222222222222222222222222";
			const string leg = "CA11111111111111111111111111111111";
			const string fallback = "+17755550201";
			var previous = (IntakeConfig.PrivateDeskVoiceEnabled, NumberProviderConfig.TwilioAccountSid);
			try
			{
				(IntakeConfig.PrivateDeskVoiceEnabled, NumberProviderConfig.TwilioAccountSid) = (true, account);
				var site = new PrivateDispatchSiteRoute { Digit = 3, Name = "North", PrimaryGroupId = 17 };
				_voiceDesk.Setup(d => d.GetPrivateRouteAsync(_number, true)).ReturnsAsync(new DispatcherDeskConfig
					{ RoutePrivateNumberVoice = true, PrivateNumberVoiceFallback = fallback, PrivateNumberSiteRoutes = [site] });
				_voiceDesk.Setup(d => d.HandlePrivateSiteAsync(_number, Caller, leg, fallback, null, site, null)).ReturnsAsync("<Response><Enqueue>site</Enqueue></Response>");
				_voice.Setup(v => v.CheckVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.MemberMenu, MemberUserId = "member-1" });
				_voice.Setup(v => v.CheckPublicVoiceEntryAsync(_number, Caller, It.IsAny<DateTime>()))
					.ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.PublicVoice });
				var evidence = new Mock<IHostedDispatchVoiceIntakeService>();
				evidence.Setup(v => v.ReadAsync(It.IsAny<HostedVoiceLeg>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
				var flow = new HostedDispatchVoiceCallFlow(evidence.Object, _numbers.Object, _voiceDesk.Object, _voice.Object, null, null);
				var request = RecordingCallbackController(new Dictionary<string, string>
					{ ["AccountSid"] = account, ["CallSid"] = leg, ["From"] = Caller, ["To"] = Dedicated, ["Digits"] = "0" });
				var controller = new HostedDispatchVoiceController(flow) { ControllerContext = request.ControllerContext };
				var result = await controller.Consent(new string('a', 32), site.Digit, PrivateDispatchSiteRoute.MenuVersion(null, [site]));
				((ContentResult)result).Content.Should().Contain("<Enqueue>site");
			}
			finally
			{
				(IntakeConfig.PrivateDeskVoiceEnabled, NumberProviderConfig.TwilioAccountSid) = previous;
			}
		}

		[Test]
		public async Task Private_voice_overflow_dials_the_staffed_fallback_when_the_queue_store_fails()
		{
			const string fallback = "+17755550201";
			var previousBase = SystemBehaviorConfig.ResgridApiBaseUrl;
			try
			{
				SystemBehaviorConfig.ResgridApiBaseUrl = "https://app.example";
				var routing = new Mock<IDispatcherRoutingService>();
				routing.Setup(r => r.GetItemByExternalReferenceAsync("CA1")).ThrowsAsync(new TimeoutException());
				var handler = new DispatcherInboundVoiceHandler(Mock.Of<IDepartmentSettingsService>(), Mock.Of<IDispatcherDeskConfigService>(),
					routing.Object, Mock.Of<IDispatcherVoiceService>(), _limits.Object);

				var twiml = await handler.HandlePrivateAsync(_number, Caller, "CA1", fallback, "es");

				twiml.Should().Contain("<Dial").And.Contain(fallback).And.Contain(DispatcherVoiceRoutes.PrivateFallbackComplete);
				twiml.Should().NotContain("<Record").And.NotContain("<Gather").And.NotContain("<Say");
			}
			finally
			{
				SystemBehaviorConfig.ResgridApiBaseUrl = previousBase;
			}
		}

		private TwilioController GateController(string digits, bool heardRecordingNotice = false)
		{
			var controller = Controller();
			controller.ControllerContext.HttpContext.Request.QueryString =
				new QueryString("?CallSid=CA1&To=%2B17755550100&From=%2B15305550199" + (digits == null ? "" : "&Digits=" + Uri.EscapeDataString(digits)) +
					(heardRecordingNotice ? "&rec=1" : ""));
			return controller;
		}

		private void GuidedIntakeStarts()
		{
			_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.Intake, DepartmentId = DepartmentId });
			_voice.Setup(v => v.StartAsync(_number, "CA1", Caller, It.IsAny<CancellationToken>())).ReturnsAsync(new VoiceIntakeTurn
			{
				Step = VoiceIntakeSteps.Nature, Gather = true,
				Prompts = new List<string> { TwilioVoicePromptCatalog.VoiceIntakeGreeting, TwilioVoicePromptCatalog.VoiceIntakeAskNature }
			});
		}

		[Test]
		public async Task a_recording_number_always_plays_the_gate_and_says_the_call_is_recorded()
		{
			var saved = Resgrid.Config.IntakeConfig.VoiceGateEnabled;
			try
			{
				// The gate is off for the host, but a recorded call still needs the caller's 1.
				Resgrid.Config.IntakeConfig.VoiceGateEnabled = false;
				_number.VoiceRecordingEnabled = true;
				_departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Springfield Fire" });
				GuidedIntakeStarts();

				var twiml = Content(await Controller().InboundVoice(Call()));

				_spoken.Should().Equal(TwilioVoicePromptCatalog.VoiceIntakeRecordedGate("Springfield Fire"), TwilioVoicePromptCatalog.VoiceIntakeNothingHeard);
				_spoken[0].Should().Be("This is an emergency dispatch number for Springfield Fire, and this conversation will be recorded. To accept and proceed, press 1 now.");
				twiml.Should().Contain("input=\"dtmf\"").And.Contain("/api/Twilio/VoiceIntakeGate?rec=1");
				NoticePlaysBeforeASilentGate(twiml);
				_voice.Verify(v => v.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
				_recording.Verify(r => r.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
					"nothing is recorded before the caller accepts");
			}
			finally
			{
				Resgrid.Config.IntakeConfig.VoiceGateEnabled = saved;
			}
		}

		[Test]
		public async Task the_recorded_gate_names_the_department_generically_when_its_name_cannot_be_read()
		{
			_number.VoiceRecordingEnabled = true;
			_departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, false)).ThrowsAsync(new TimeoutException("db"));
			GuidedIntakeStarts();

			var twiml = Content(await Controller().InboundVoice(Call()));

			_spoken[0].Should().Be(TwilioVoicePromptCatalog.VoiceIntakeRecordedGate(null)).And.Contain("for the department, and this conversation will be recorded");
			twiml.Should().Contain("VoiceIntakeGate?rec=1");
		}

		[Test]
		public async Task without_the_recording_switch_the_gate_says_nothing_about_recording()
		{
			_number.VoiceRecordingEnabled = false;
			GuidedIntakeStarts();

			var twiml = Content(await Controller().InboundVoice(Call()));

			_spoken[0].Should().Be(TwilioVoicePromptCatalog.VoiceIntakeGate);
			twiml.Should().NotContain("rec=1");
		}

		/// <summary>
		/// The recorded-call notice is a verb of its own ahead of the gate, and the consent gate holds no audio: Twilio takes digits while
		/// a Gather's nested audio plays, so a 1 pressed during a nested notice would accept it before the caller heard it to the end.
		/// </summary>
		private static void NoticePlaysBeforeASilentGate(string twiml)
		{
			var root = System.Xml.Linq.XDocument.Parse(twiml).Root;
			var verbs = root.Elements().Select(e => e.Name.LocalName).ToList();
			var gate = root.Elements().Single(e => e.Name.LocalName == "Gather");
			verbs.IndexOf("Gather").Should().BeGreaterThan(0, "the notice plays before the gate");
			verbs.Take(verbs.IndexOf("Gather")).Should().Contain(v => v == "Play" || v == "Say");
			gate.Descendants().Should().NotContain(e => e.Name.LocalName == "Play" || e.Name.LocalName == "Say", "the consent gate listens only after the notice ended");
		}

		[Test]
		public async Task a_recording_notice_tts_could_not_make_offers_no_consent_so_the_caller_is_never_recorded()
		{
			// TTS failed and the <Say> fallback is off: the service appends nothing, so there is no notice.
			_number.VoiceRecordingEnabled = true;
			GuidedIntakeStarts();
			_prompts.Setup(p => p.AppendPromptAsync(It.IsAny<VoiceResponse>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Callback((VoiceResponse r, string text, CancellationToken _, string __) => _spoken.Add(text))
				.Returns(Task.CompletedTask);

			var twiml = Content(await Controller().InboundVoice(Call()));

			twiml.Should().Contain("input=\"dtmf\"").And.Contain("/api/Twilio/VoiceIntakeGate\"").And.NotContain("rec=1");
		}

		[Test]
		public async Task a_recording_notice_cut_off_by_the_tts_budget_with_no_say_fallback_offers_no_consent()
		{
			_number.VoiceRecordingEnabled = true;
			GuidedIntakeStarts();
			// The notice's audio is still being made when the 6 s TTS budget runs out; the <Say> fallback (mocked: off) adds nothing.
			_prompts.Setup(p => p.AppendPromptAsync(It.IsAny<VoiceResponse>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns((VoiceResponse r, string text, CancellationToken token, string voice) => Task.Delay(System.Threading.Timeout.Infinite, token));

			var twiml = Content(await Controller().InboundVoice(Call()));

			_prompts.Verify(p => p.AppendSayFallback(It.IsAny<VoiceResponse>(), TwilioVoicePromptCatalog.VoiceIntakeRecordedGate(null)), Times.Once);
			twiml.Should().Contain("input=\"dtmf\"").And.NotContain("rec=1");
		}

		[Test]
		public async Task a_recording_notice_spoken_by_the_say_fallback_still_offers_consent()
		{
			_number.VoiceRecordingEnabled = true;
			GuidedIntakeStarts();
			_prompts.Setup(p => p.AppendPromptAsync(It.IsAny<VoiceResponse>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns((VoiceResponse r, string text, CancellationToken token, string voice) => Task.Delay(System.Threading.Timeout.Infinite, token));
			_prompts.Setup(p => p.AppendSayFallback(It.IsAny<TwiML>(), It.IsAny<string>()))
				.Callback((TwiML parent, string text) => parent.Append(new Say(text)));

			var twiml = Content(await Controller().InboundVoice(Call()));

			twiml.Should().Contain("<Say").And.Contain("VoiceIntakeGate?rec=1");
			NoticePlaysBeforeASilentGate(twiml);
		}

		[Test]
		public async Task the_plain_gate_without_recording_keeps_its_prompt_inside_the_gather()
		{
			// No consent rides on the plain gate, so the caller may press 1 while it plays.
			_number.VoiceRecordingEnabled = false;
			GuidedIntakeStarts();

			var twiml = Content(await Controller().InboundVoice(Call()));

			var gate = System.Xml.Linq.XDocument.Parse(twiml).Root.Elements().Single(e => e.Name.LocalName == "Gather");
			gate.Descendants().Should().Contain(e => e.Name.LocalName == "Play");
		}

		[Test]
		public void speaks_anything_finds_play_or_say_inside_a_gather()
		{
			TwilioController.SpeaksAnything(new Gather()).Should().BeFalse();
			var play = new Gather();
			play.Append(new Play(new Uri("https://tts.example/p.wav")));
			TwilioController.SpeaksAnything(play).Should().BeTrue();
			var say = new Gather();
			say.Append(new Say("hello"));
			TwilioController.SpeaksAnything(say).Should().BeTrue();
		}

		[Test]
		public async Task a_caller_who_accepted_the_recording_is_recorded_once_the_questions_start()
		{
			_number.VoiceRecordingEnabled = true;
			GuidedIntakeStarts();

			var twiml = Content(await GateController("1", heardRecordingNotice: true).VoiceIntakeGate());

			twiml.Should().Contain("input=\"speech\"");
			_recording.Verify(r => r.StartAsync(_number, "CA1", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task a_caller_who_heard_the_plain_gate_is_never_recorded_even_if_recording_was_switched_on_meanwhile()
		{
			_number.VoiceRecordingEnabled = true;
			GuidedIntakeStarts();

			var twiml = Content(await GateController("1", heardRecordingNotice: false).VoiceIntakeGate());

			twiml.Should().Contain("input=\"speech\"", "the request goes ahead, unrecorded");
			_recording.Verify(r => r.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task a_caller_told_of_a_recording_switched_off_meanwhile_is_not_recorded()
		{
			_number.VoiceRecordingEnabled = false;
			GuidedIntakeStarts();

			var twiml = Content(await GateController("1", heardRecordingNotice: true).VoiceIntakeGate());

			twiml.Should().Contain("input=\"speech\"");
			_recording.Verify(r => r.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task a_recording_that_cannot_start_never_stops_the_request()
		{
			_number.VoiceRecordingEnabled = true;
			GuidedIntakeStarts();
			_recording.Setup(r => r.StartAsync(_number, "CA1", It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("twilio"));

			var twiml = Content(await GateController("1", heardRecordingNotice: true).VoiceIntakeGate());

			twiml.Should().Contain("<Gather").And.Contain("input=\"speech\"");
			_spoken.Should().Equal(TwilioVoicePromptCatalog.VoiceIntakeGreeting, TwilioVoicePromptCatalog.VoiceIntakeAskNature);
		}

		[Test]
		public async Task a_session_that_could_not_start_is_not_recorded()
		{
			_number.VoiceRecordingEnabled = true;
			_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.Intake, DepartmentId = DepartmentId });
			_voice.Setup(v => v.StartAsync(_number, "CA1", Caller, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("session store"));

			var twiml = Content(await GateController("1", heardRecordingNotice: true).VoiceIntakeGate());

			twiml.Should().Contain("<Hangup");
			_recording.Verify(r => r.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		private TwilioController RecordingCallbackController(Dictionary<string, string> fields)
		{
			var controller = Controller();
			var request = controller.ControllerContext.HttpContext.Request;
			request.Method = "POST";
			request.ContentType = "application/x-www-form-urlencoded";
			var form = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>();
			foreach (var field in fields)
				form[field.Key] = field.Value;
			request.Form = new FormCollection(form);
			return controller;
		}

		[Test]
		public async Task the_recording_status_callback_hands_the_recording_to_the_service()
		{
			VoiceRecordingStatus received = null;
			_recording.Setup(r => r.HandleStatusAsync(It.IsAny<VoiceRecordingStatus>(), It.IsAny<CancellationToken>()))
				.Callback((VoiceRecordingStatus s, CancellationToken _) => received = s)
				.ReturnsAsync(VoiceRecordingOutcomes.Attached);

			var result = await RecordingCallbackController(new Dictionary<string, string>
			{
				["AccountSid"] = "AC00000000000000000000000000000001",
				["CallSid"] = "CA1",
				["RecordingSid"] = "RE00000000000000000000000000000001",
				["RecordingStatus"] = "completed",
				["RecordingDuration"] = "161"
			}).VoiceIntakeRecordingCallback();

			result.Should().BeOfType<NoContentResult>();
			received.CallSid.Should().Be("CA1");
			received.RecordingSid.Should().Be("RE00000000000000000000000000000001");
			received.Status.Should().Be("completed");
			received.DurationSeconds.Should().Be(161);
			received.AccountSid.Should().Be("AC00000000000000000000000000000001");
		}

		[Test]
		public async Task a_recording_callback_that_fails_answers_503_so_twilio_sends_it_again()
		{
			// The session could not be read: its sid may be stored nowhere, and only Twilio's retry can bring it back.
			_recording.Setup(r => r.HandleStatusAsync(It.IsAny<VoiceRecordingStatus>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("db"));

			var result = await RecordingCallbackController(new Dictionary<string, string> { ["CallSid"] = "CA1", ["RecordingStatus"] = "completed" }).VoiceIntakeRecordingCallback();

			result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);
		}

		[Test]
		public async Task a_recording_nothing_durable_holds_yet_answers_503()
		{
			_recording.Setup(r => r.HandleStatusAsync(It.IsAny<VoiceRecordingStatus>(), It.IsAny<CancellationToken>())).ReturnsAsync(VoiceRecordingOutcomes.RetryLater);

			var result = await RecordingCallbackController(new Dictionary<string, string> { ["CallSid"] = "CA1", ["RecordingStatus"] = "completed" }).VoiceIntakeRecordingCallback();

			result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);
		}

		[TestCase(VoiceRecordingOutcomes.Waiting)]
		[TestCase(VoiceRecordingOutcomes.Duplicate)]
		[TestCase(VoiceRecordingOutcomes.Unknown)]
		[TestCase(VoiceRecordingOutcomes.Failed)]
		public async Task a_handled_or_stored_recording_callback_answers_204(VoiceRecordingOutcomes outcome)
		{
			_recording.Setup(r => r.HandleStatusAsync(It.IsAny<VoiceRecordingStatus>(), It.IsAny<CancellationToken>())).ReturnsAsync(outcome);

			var result = await RecordingCallbackController(new Dictionary<string, string> { ["CallSid"] = "CA1", ["RecordingStatus"] = "completed" }).VoiceIntakeRecordingCallback();

			result.Should().BeOfType<NoContentResult>();
		}

		[Test]
		public async Task a_recording_callback_without_a_call_is_refused()
		{
			var result = await RecordingCallbackController(new Dictionary<string, string> { ["RecordingStatus"] = "completed" }).VoiceIntakeRecordingCallback();

			result.Should().BeOfType<BadRequestResult>();
			_recording.Verify(r => r.HandleStatusAsync(It.IsAny<VoiceRecordingStatus>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task a_non_member_call_first_hears_the_press_1_gate_and_no_session_starts()
		{
			_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.Intake, DepartmentId = DepartmentId });

			var twiml = Content(await Controller().InboundVoice(Call()));

			twiml.Should().Contain("<Gather").And.Contain("input=\"dtmf\"").And.Contain("numDigits=\"1\"").And.Contain("/api/Twilio/VoiceIntakeGate");
			twiml.Should().Contain("<Hangup");
			_spoken.Should().Equal(TwilioVoicePromptCatalog.VoiceIntakeGate, TwilioVoicePromptCatalog.VoiceIntakeNothingHeard);
			_voice.Verify(v => v.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
				"a robocall that never presses 1 leaves no session and uses none of the monthly limit");
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("2")]
		[TestCase("#")]
		public async Task anything_but_1_at_the_gate_hangs_up_without_routing_again(string digits)
		{
			var twiml = Content(await GateController(digits).VoiceIntakeGate());

			_spoken.Should().Equal(TwilioVoicePromptCatalog.VoiceIntakeNothingHeard);
			twiml.Should().Contain("<Hangup").And.NotContain("<Gather");
			_voice.Verify(v => v.RouteAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_voice.Verify(v => v.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task a_caller_blocked_meanwhile_is_turned_away_after_pressing_1()
		{
			_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.Blocked, DepartmentId = DepartmentId });

			var twiml = Content(await GateController("1").VoiceIntakeGate());

			_spoken.Should().Equal(TwilioVoicePromptCatalog.VoiceIntakeUnavailable);
			twiml.Should().Contain("<Hangup").And.NotContain("<Gather");
			_voice.Verify(v => v.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task with_the_gate_off_guided_intake_starts_at_once()
		{
			var saved = Resgrid.Config.IntakeConfig.VoiceGateEnabled;
			try
			{
				Resgrid.Config.IntakeConfig.VoiceGateEnabled = false;
				_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.Intake, DepartmentId = DepartmentId });
				_voice.Setup(v => v.StartAsync(_number, "CA1", Caller, It.IsAny<CancellationToken>())).ReturnsAsync(new VoiceIntakeTurn
				{
					Step = VoiceIntakeSteps.Nature, Gather = true, Prompts = new List<string> { TwilioVoicePromptCatalog.VoiceIntakeGreeting, TwilioVoicePromptCatalog.VoiceIntakeAskNature }
				});

				var twiml = Content(await Controller().InboundVoice(Call()));

				twiml.Should().Contain("input=\"speech\"").And.NotContain("VoiceIntakeGate");
				_voice.Verify(v => v.StartAsync(_number, "CA1", Caller, It.IsAny<CancellationToken>()), Times.Once);
			}
			finally
			{
				Resgrid.Config.IntakeConfig.VoiceGateEnabled = saved;
			}
		}

		[Test]
		public async Task a_caller_who_pressed_1_starts_guided_speech_intake()
		{
			_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.Intake, DepartmentId = DepartmentId });
			_voice.Setup(v => v.StartAsync(_number, "CA1", Caller, It.IsAny<CancellationToken>())).ReturnsAsync(new VoiceIntakeTurn
			{
				Step = VoiceIntakeSteps.Nature, Gather = true,
				Prompts = new List<string> { TwilioVoicePromptCatalog.VoiceIntakeGreeting, TwilioVoicePromptCatalog.VoiceIntakeAskNature }
			});

			var twiml = Content(await GateController("1").VoiceIntakeGate());

			twiml.Should().Contain("<Gather").And.Contain("input=\"speech\"").And.Contain("/api/Twilio/VoiceIntakeAnswer?step=1");
			twiml.Should().Contain("speechModel=\"phone_call\"").And.Contain("speechTimeout=\"3\"", "Twilio refuses \"auto\" with a speech model (warning 13335)");
			twiml.Should().Contain("actionOnEmptyResult=\"true\"");
			_spoken.Should().Equal(TwilioVoicePromptCatalog.VoiceIntakeGreeting, TwilioVoicePromptCatalog.VoiceIntakeAskNature);
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task a_member_call_gets_the_member_menu_in_the_numbers_department()
		{
			_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.MemberMenu, DepartmentId = DepartmentId, MemberUserId = "member-1" });
			_profiles.Setup(p => p.GetProfileByUserIdAsync("member-1", It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = "member-1", FirstName = "Pat" });
			_departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Springfield Fire" });
			_limits.Setup(l => l.CanDepartmentProvisionNumberAsync(DepartmentId)).ReturnsAsync(true);

			var twiml = Content(await Controller().InboundVoice(Call()));

			twiml.Should().Contain("InboundVoiceAction?userId=member-1&amp;departmentId=55", "every menu action stays in the number's department");
			_spoken.Should().Contain(TwilioVoicePromptCatalog.MainMenuGreeting("Pat", "Springfield Fire"));
			_departments.Verify(d => d.GetDepartmentByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never, "the number's department, not the profile's default");
		}

		[Test]
		public async Task a_voice_intake_session_that_cannot_start_plays_the_failure_prompt()
		{
			_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = VoiceIntakeRoutes.Intake, DepartmentId = DepartmentId });
			_voice.Setup(v => v.StartAsync(_number, "CA1", Caller, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("session store"));

			var twiml = Content(await GateController("1").VoiceIntakeGate());

			_spoken.Should().Equal(TwilioVoicePromptCatalog.VoiceIntakeFailed);
			twiml.Should().Contain("<Hangup").And.NotContain("<Gather");
		}

		[Test]
		public async Task a_bound_menu_action_stays_in_its_department_even_when_the_number_cannot_be_read()
		{
			_numbers.Setup(n => n.GetByNumberAsync(Dedicated)).ThrowsAsync(new TimeoutException("db"));
			_departments.Setup(d => d.IsMemberOfDepartmentAsync(DepartmentId, "member-1")).ReturnsAsync(true);
			_departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Springfield Fire" });
			_profiles.Setup(p => p.GetProfileByUserIdAsync("member-1", It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = "member-1", FirstName = "Pat" });

			var twiml = Content(await Controller().InboundVoiceAction("member-1", new Twilio.AspNet.Common.VoiceRequest { To = Dedicated, Digits = "0" }, departmentId: DepartmentId));

			_spoken.Should().Contain(TwilioVoicePromptCatalog.MainMenuGreeting("Pat", "Springfield Fire"));
			twiml.Should().Contain("departmentId=55");
			_departments.Verify(d => d.GetDepartmentByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task a_bound_menu_action_for_someone_no_longer_in_the_department_writes_nothing()
		{
			// Not a member of the menu's department (any more): never the member's own department, where digit 1 is another department's option.
			_departments.Setup(d => d.IsMemberOfDepartmentAsync(DepartmentId, "member-1")).ReturnsAsync(false);
			_departments.Setup(d => d.GetDepartmentByUserIdAsync("member-1", It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = 77, Name = "Other" });

			var twiml = Content(await Controller().InboundVoiceActionStaffing("member-1", new Twilio.AspNet.Common.VoiceRequest { To = Dedicated, Digits = "1" }, departmentId: DepartmentId));

			_spoken.Should().Equal(TwilioVoicePromptCatalog.InboundVoiceUnavailable);
			twiml.Should().Contain("<Hangup");
			_departments.Verify(d => d.GetDepartmentByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
		}

		// The prompts name the configured emergency number, so they are read when the test runs rather than baked into attributes.
		[TestCase(VoiceIntakeRoutes.TextOnly)]
		[TestCase(VoiceIntakeRoutes.NumberInactive)]
		[TestCase(VoiceIntakeRoutes.Blocked)]
		public async Task other_routes_say_one_message_and_hang_up(VoiceIntakeRoutes route)
		{
			var prompt = route switch
			{
				VoiceIntakeRoutes.TextOnly => TwilioVoicePromptCatalog.VoiceIntakeTextOnly,
				VoiceIntakeRoutes.NumberInactive => TwilioVoicePromptCatalog.VoiceIntakeNumberInactive,
				_ => TwilioVoicePromptCatalog.VoiceIntakeUnavailable
			};
			_voice.Setup(v => v.RouteAsync(_number, Caller, It.IsAny<DateTime>())).ReturnsAsync(new VoiceIntakeRouting { Route = route, DepartmentId = DepartmentId });

			var twiml = Content(await Controller().InboundVoice(Call()));

			_spoken.Should().Equal(prompt);
			twiml.Should().Contain("<Hangup").And.NotContain("<Gather");
			_voice.Verify(v => v.StartAsync(It.IsAny<DepartmentPhoneNumber>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task the_callback_question_also_takes_digits()
		{
			var controller = Controller();
			controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?step=3&CallSid=CA1&To=%2B17755550100&From=%2B15305550199&SpeechResult=Pat%20Doe&Confidence=0.91");
			_voice.Setup(v => v.AnswerAsync(It.IsAny<VoiceIntakeAnswer>(), It.IsAny<CancellationToken>())).ReturnsAsync(new VoiceIntakeTurn
			{
				Step = VoiceIntakeSteps.Callback, Gather = true, AcceptDigits = true, Prompts = new List<string> { TwilioVoicePromptCatalog.VoiceIntakeAskCallback }
			});

			var twiml = Content(await controller.VoiceIntakeAnswer(3));

			twiml.Should().Contain("input=\"speech dtmf\"").And.Contain("finishOnKey=\"#\"").And.Contain("step=4");
			_voice.Verify(v => v.AnswerAsync(It.Is<VoiceIntakeAnswer>(a => a.ProviderCallId == "CA1" && a.Step == 3 && a.SpeechResult == "Pat Doe" && a.Confidence == 0.91),
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task the_closing_turn_hangs_up()
		{
			var controller = Controller();
			controller.ControllerContext.HttpContext.Request.QueryString = new QueryString("?step=4&CallSid=CA1&To=%2B17755550100&From=%2B15305550199&Digits=*");
			_voice.Setup(v => v.AnswerAsync(It.IsAny<VoiceIntakeAnswer>(), It.IsAny<CancellationToken>())).ReturnsAsync(new VoiceIntakeTurn
			{
				Step = VoiceIntakeSteps.Completed, HangUp = true, CallId = 900, Prompts = new List<string> { TwilioVoicePromptCatalog.VoiceIntakeCompleted }
			});

			var twiml = Content(await controller.VoiceIntakeAnswer(4));

			twiml.Should().Contain("<Hangup").And.NotContain("<Gather");
			_spoken.Should().Equal(TwilioVoicePromptCatalog.VoiceIntakeCompleted);
		}

		[Test]
		public async Task the_member_ivr_actions_use_the_dedicated_numbers_department_for_members()
		{
			_departments.Setup(d => d.IsMemberOfDepartmentAsync(DepartmentId, "member-1")).ReturnsAsync(true);
			_departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, false)).ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Springfield Fire" });
			_profiles.Setup(p => p.GetProfileByUserIdAsync("member-1", It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = "member-1", FirstName = "Pat" });

			await Controller().InboundVoiceAction("member-1", new Twilio.AspNet.Common.VoiceRequest { To = Dedicated, Digits = "0" });

			_departments.Verify(d => d.GetDepartmentByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
			_spoken.Should().Contain(TwilioVoicePromptCatalog.MainMenuGreeting("Pat", "Springfield Fire"));
		}

		#region SMS conversations (plan §8 D15)

		private const string Master = "+18885550000";

		private void OpenThread() => _thread = new IntakeConversation
		{
			IntakeConversationId = "conv-1", DepartmentId = DepartmentId, CallId = 900, ParticipantAddress = Caller, ReplyFromAddress = Master,
			State = (int)IntakeConversationStates.Open
		};

		[Test]
		public async Task a_text_to_another_number_is_not_a_reply_to_the_open_thread()
		{
			// A dedicated number with SMS intake off (or a legacy department number) is not the number the thread texts from.
			OpenThread();
			_number.SmsIntakeEnabled = false;

			await SmsController().IncomingMessage(Text(to: Dedicated, body: "Is anyone coming?"));

			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync("15305550199"), Times.AtLeastOnce, "that number's own handling runs");
		}

		[Test]
		public async Task a_reply_whose_recording_fails_never_becomes_a_member_command()
		{
			OpenThread();
			_conversations.Setup(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new TimeoutException("db"));

			var result = await SmsController().IncomingMessage(Text(to: Master, body: "available"));

			Content(result).Should().NotContain("<Message>");
			((ContentResult)result).StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable, "nothing holds the text yet: a retryable answer, not an acknowledgement");
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never, "the text stays the texter's");
		}

		[Test]
		public async Task a_reply_the_thread_could_not_record_answers_503_and_never_becomes_a_member_command()
		{
			OpenThread();
			_conversations.Setup(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(false);

			var result = (ContentResult)await SmsController().IncomingMessage(Text(to: Master, body: "available"));

			result.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
			result.Content.Should().NotContain("<Message>");
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task a_non_members_stop_to_the_master_number_after_its_thread_closed_reaches_neither_the_chatbot_nor_text_to_call()
		{
			// The first STOP closed the thread; Twilio did not get its 200 and delivers the STOP again: no open thread any more.
			var saved = Resgrid.Config.NumberProviderConfig.TwilioResgridNumber;
			try
			{
				Resgrid.Config.NumberProviderConfig.TwilioResgridNumber = Master;
				_commands.Setup(c => c.DetermineType("STOP")).Returns(new TextCommandPayload { Type = TextCommandTypes.Stop });
				_flags.Setup(f => f.IsEnabledAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);

				var result = (ContentResult)await SmsController().IncomingMessage(Text(to: Master, body: "STOP"));

				result.StatusCode.Should().Be(StatusCodes.Status200OK);
				result.Content.Should().NotContain("<Message>");
				_flags.Verify(f => f.IsEnabledAsync(FeatureFlagKeys.ChatbotTwilioTextIntegration, It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>()), Times.Never);
				_legacyNumbers.Verify(n => n.SaveInboundMessageEventAsync(It.Is<InboundMessageEvent>(e => e.Processed == true), It.IsAny<CancellationToken>()), Times.Once);
			}
			finally
			{
				Resgrid.Config.NumberProviderConfig.TwilioResgridNumber = saved;
			}
		}

		[Test]
		public async Task a_dedicated_number_stop_whose_close_did_not_take_answers_503()
		{
			OpenThread();
			_commands.Setup(c => c.DetermineType("STOP")).Returns(new TextCommandPayload { Type = TextCommandTypes.Stop });
			_conversationOperations.Setup(c => c.GetPrivateLineStopTargetsAsync(DepartmentId, It.IsAny<string>(), Caller, Dedicated, SmsId1, It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new[] { _thread });
			_conversations.Setup(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(false);

			((ContentResult)await SmsController().IncomingMessage(Text(body: "STOP"))).StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable,
				"the opt-out is not durable yet; the redelivered STOP closes the thread");

			_conversationOperations.Setup(c => c.GetPrivateLineStopTargetsAsync(DepartmentId, It.IsAny<string>(), Caller, Dedicated, SmsId1, It.IsAny<CancellationToken>()))
				.ThrowsAsync(new TimeoutException("db"));
			((ContentResult)await SmsController().IncomingMessage(Text(body: "STOP"))).StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
			_received.Should().BeNull("STOP never creates a call");
		}

		[Test]
		public async Task a_blocked_sender_on_a_lapsed_number_gets_no_lapsed_notice()
		{
			_number.Status = (int)DepartmentPhoneNumberStatuses.Lapsed;
			_screening.Setup(s => s.GetBlockAsync(DepartmentId, Caller)).ReturnsAsync(new IntakeBlockedSender { DepartmentId = DepartmentId, Sender = Caller });

			((ContentResult)await SmsController().IncomingMessage(Text())).StatusCode.Should().Be(StatusCodes.Status200OK);

			_text.Verify(t => t.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never);

			// A block list that cannot be read lets the notice through, as intake lets messages through.
			_screening.Setup(s => s.GetBlockAsync(DepartmentId, Caller)).ThrowsAsync(new TimeoutException("db"));
			await SmsController().IncomingMessage(Text());
			_text.Verify(t => t.SendTextMessage(Caller, TwilioController.LapsedNumberReply, null, It.IsAny<MobileCarriers>(), DepartmentId, false, false, 0), Times.Once);
		}

		[Test]
		public async Task a_text_to_a_number_that_cannot_be_looked_up_answers_503_not_member_commands()
		{
			_numbers.Setup(n => n.GetByNumberAsync(Dedicated)).ThrowsAsync(new TimeoutException("db"));

			var result = (ContentResult)await SmsController().IncomingMessage(Text(body: "1"));

			result.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable, "it may be a dedicated number: never the sender's own department's commands");
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task a_call_to_a_number_that_cannot_be_looked_up_never_gets_the_callers_own_department_menu()
		{
			_numbers.Setup(n => n.GetByNumberAsync(Dedicated)).ThrowsAsync(new TimeoutException("db"));
			_profiles.Setup(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>())).ReturnsAsync(new UserProfile { UserId = "member-1", FirstName = "Pat" });

			var twiml = Content(await Controller().InboundVoice(Call()));

			_spoken.Should().Equal(TwilioVoicePromptCatalog.InboundVoiceUnavailable);
			twiml.Should().Contain("<Hangup").And.NotContain("<Gather");
			_departments.Verify(d => d.GetDepartmentByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);

			// An action URL without the menu's department (from before the binding) is the same: nothing, never the member's own department.
			_spoken.Clear();
			await Controller().InboundVoiceAction("member-1", new Twilio.AspNet.Common.VoiceRequest { To = Dedicated, Digits = "0" });
			_spoken.Should().Equal(TwilioVoicePromptCatalog.InboundVoiceUnavailable);
			_departments.Verify(d => d.GetDepartmentByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task a_call_to_the_master_number_keeps_its_menu_while_the_number_table_is_down()
		{
			var saved = Resgrid.Config.NumberProviderConfig.TwilioResgridNumber;
			try
			{
				Resgrid.Config.NumberProviderConfig.TwilioResgridNumber = Master;
				_numbers.Setup(n => n.GetByNumberAsync(It.IsAny<string>())).ThrowsAsync(new TimeoutException("db"));

				await Controller().InboundVoice(new TwilioGatherRequest { To = Master, From = Caller, CallSid = "CA1" });

				_profiles.Verify(p => p.GetProfileByMobileNumberAsync("15305550199"), Times.Once, "the master number is never a dedicated number: its profile IVR runs");
			}
			finally
			{
				Resgrid.Config.NumberProviderConfig.TwilioResgridNumber = saved;
			}
		}

		[TestCase("phone_call", 0, "3")]
		[TestCase("phone_call", 5, "5")]
		[TestCase("", 0, "auto")]
		[TestCase(null, 0, "auto")]
		[TestCase(null, 2, "2")]
		public void the_speech_timeout_is_a_number_whenever_a_speech_model_is_set(string model, int seconds, string expected)
		{
			TwilioController.VoiceSpeechTimeout(model, seconds).Should().Be(expected);
		}

		[Test]
		public async Task stop_from_a_non_member_closes_the_thread_and_nothing_answers_them()
		{
			OpenThread();
			_commands.Setup(c => c.DetermineType("STOP")).Returns(new TextCommandPayload { Type = TextCommandTypes.Stop });

			var result = await SmsController().IncomingMessage(Text(to: Master, body: "STOP"));

			// No profile for the texter: the legacy department lookup and the chatbot (which answered "An error occurred...") never run.
			_conversations.Verify(c => c.HandleParticipantMessageAsync(_thread, SmsId1, "STOP", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			result.Should().BeOfType<ContentResult>().Which.Content.Should().NotContain("<Message>");
			_departments.Verify(d => d.GetActiveSmsDepartmentForUserAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
			_legacyNumbers.Verify(n => n.SaveInboundMessageEventAsync(It.Is<InboundMessageEvent>(e => e.Processed == true), It.IsAny<CancellationToken>()), Times.Once);
		}

		private IntakeConversation FirstThread(bool open) => new IntakeConversation
		{
			IntakeConversationId = "conv-first", DepartmentId = DepartmentId + 1, CallId = 901, ParticipantAddress = Caller, ReplyFromAddress = Master,
			State = (int)(open ? IntakeConversationStates.Open : IntakeConversationStates.Closed)
		};

		[Test]
		public async Task a_redelivered_reply_stays_with_the_thread_that_first_recorded_it()
		{
			// The first delivery was recorded on another department's thread and answered 503; that department's texter has since become the
			// most recently active thread of a different department.
			OpenThread();
			var first = FirstThread(open: true);
			_conversationOperations.Setup(o => o.FindThreadForProviderMessageAsync(IntakeChannelTypes.Sms, Caller, SmsId1)).ReturnsAsync((first, false));

			await SmsController().IncomingMessage(Text(to: Master, body: "It's at the Shell station"));

			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.Is<IntakeConversation>(t => t.IntakeConversationId == "conv-first"), SmsId1,
				It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.Is<IntakeConversation>(t => t.IntakeConversationId == "conv-1"), It.IsAny<string>(),
				It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never, "never another department's call");
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task a_redelivered_reply_whose_first_thread_closed_is_never_moved_to_another_thread(bool recorded)
		{
			OpenThread();
			_conversationOperations.Setup(o => o.FindThreadForProviderMessageAsync(IntakeChannelTypes.Sms, Caller, SmsId1)).ReturnsAsync((FirstThread(open: false), recorded));

			var result = (ContentResult)await SmsController().IncomingMessage(Text(to: Master, body: "It's at the Shell station"));

			result.StatusCode.Should().Be(StatusCodes.Status200OK);
			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never);
			if (recorded)
				_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never, "the text is on its first thread's call: done");
			else
				_profiles.Verify(p => p.GetProfileByMobileNumberAsync("15305550199"), Times.AtLeastOnce, "the master number's usual handling, as for a closed thread");
		}

		[Test]
		public async Task a_redelivered_reply_recorded_on_a_thread_that_closed_is_done_even_with_no_thread_open()
		{
			// The reply was recorded, its 200 was lost, and its thread closed: no thread of the texter is open any more.
			_conversationOperations.Setup(o => o.FindThreadForProviderMessageAsync(IntakeChannelTypes.Sms, Caller, SmsId1)).ReturnsAsync((FirstThread(open: false), true));

			var result = (ContentResult)await SmsController().IncomingMessage(Text(to: Master, body: "It's at the Shell station"));

			result.StatusCode.Should().Be(StatusCodes.Status200OK);
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never, "member commands and the chatbot never see a recorded reply");
			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task a_text_from_someone_with_no_thread_and_no_binding_keeps_the_master_numbers_usual_handling()
		{
			await SmsController().IncomingMessage(Text(to: Master, body: "It's at the Shell station"));

			_profiles.Verify(p => p.GetProfileByMobileNumberAsync("15305550199"), Times.AtLeastOnce);
		}

		[TestCase(true, StatusCodes.Status200OK)]
		[TestCase(false, StatusCodes.Status503ServiceUnavailable)]
		public async Task a_redelivered_stop_whose_opt_out_never_persisted_finishes_it_on_its_own_thread(bool persisted, int status)
		{
			// The STOP's note was linked, its close lost to a dispatcher's and both opt-out writes failed: the closed thread still reads opted in.
			var first = FirstThread(open: false);
			_conversationOperations.Setup(o => o.FindThreadForProviderMessageAsync(IntakeChannelTypes.Sms, Caller, SmsId1)).ReturnsAsync((first, true));
			_conversationOperations.Setup(o => o.CompleteOptOutAsync(first)).ReturnsAsync(persisted);
			_commands.Setup(c => c.DetermineType("STOP")).Returns(new TextCommandPayload { Type = TextCommandTypes.Stop });

			var result = (ContentResult)await SmsController().IncomingMessage(Text(to: Master, body: "STOP"));

			_conversationOperations.Verify(o => o.CompleteOptOutAsync(first), Times.Once);
			result.StatusCode.Should().Be(status, persisted ? "the opt-out is on its thread now" : "Twilio delivers the STOP again until it is");
			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never, "the closed thread is not reopened");
		}

		[Test]
		public async Task a_reply_whose_redelivery_lookup_fails_answers_503_and_is_not_put_on_the_latest_thread()
		{
			OpenThread();
			_conversationOperations.Setup(o => o.FindThreadForProviderMessageAsync(IntakeChannelTypes.Sms, Caller, SmsId1)).ThrowsAsync(new TimeoutException("database"));

			var result = (ContentResult)await SmsController().IncomingMessage(Text(to: Master, body: "It's at the Shell station"));

			result.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable, "Twilio delivers it again and the binding is read again");
			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never, "the most recently active thread may be another department's");
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task A_reference_routes_only_the_matching_conversation_and_missing_or_wrong_references_are_staged()
		{
			var previous = (NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber);
			const string account = "AC00000000000000000000000000000001";
			try
			{
				(NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber) = (account, Master);
				var standard = FirstThread(open: true);
				var separate = FirstThread(open: true);
				separate.IntakeConversationId = Guid.NewGuid().ToString("D");
				separate.ExplicitSmsReply = true;
				_conversationOperations.Setup(c => c.GetSmsReplyCandidatesAsync(Caller, Master, It.IsAny<DateTime>(), false))
					.ReturnsAsync(new[] { standard, separate });
				_smsRecovery.Setup(r => r.StageAsync(account, It.IsAny<string>(), Caller, Master, It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync(HostedDispatchSmsStagingResult.Staged);
				var selected = Text(Master, IntakeSmsThreadReference.For(separate.IntakeConversationId) + "  fuga  ");
				selected.AccountSid = account;
				((ContentResult)await SmsController().IncomingMessage(selected)).StatusCode.Should().Be(StatusCodes.Status200OK);
				var wrong = Text(Master, IntakeSmsThreadReference.For(Guid.NewGuid().ToString("D")) + " fuga");
				wrong.AccountSid = account;
				wrong.MessageSid = SmsId2;
				Content(await SmsController().IncomingMessage(wrong)).Should().Contain("We could not identify the conversation.");
				var absent = Text(Master, "Which gate?");
				absent.AccountSid = account;
				absent.MessageSid = SmsId3;
				Content(await SmsController().IncomingMessage(absent)).Should().Contain("We could not identify the conversation.");
				_conversations.Verify(c => c.HandleParticipantMessageAsync(separate, SmsId1, selected.Body, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
				_conversations.Verify(c => c.HandleParticipantMessageAsync(standard, It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
				_smsRecovery.Verify(r => r.StageAsync(account, SmsId2, Caller, Master, wrong.Body, It.IsAny<CancellationToken>()), Times.Once);
				_smsRecovery.Verify(r => r.StageAsync(account, SmsId3, Caller, Master, absent.Body, It.IsAny<CancellationToken>()), Times.Once);
				_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never);
			}
			finally
			{
				(NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber) = previous;
			}
		}

		[Test]
		public async Task a_reply_to_the_master_number_continues_the_open_thread_ahead_of_member_commands()
		{
			OpenThread();

			var result = await SmsController().IncomingMessage(Text(to: Master, body: "It's at the Shell station"));

			_conversations.Verify(c => c.HandleParticipantMessageAsync(_thread, SmsId1, "It's at the Shell station", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			Content(result).Should().NotContain("<Message>");
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync(It.IsAny<string>()), Times.Never, "member commands, text-to-call and the chatbot never see it");
			_legacyNumbers.Verify(n => n.SaveInboundMessageEventAsync(It.IsAny<InboundMessageEvent>(), It.IsAny<CancellationToken>()), Times.Never,
				"the texter's words live only in the call's notes");
			_received.Should().BeNull();
		}

		[Test]
		public async Task pin_and_communication_test_replies_are_answered_before_the_thread()
		{
			OpenThread();
			_communicationTests.Setup(c => c.RecordSmsResponseAsync("CT-AB23", "15305550199")).ReturnsAsync(true);

			var previousMaster = NumberProviderConfig.TwilioResgridNumber;
			try
			{
				NumberProviderConfig.TwilioResgridNumber = Master;
				await SmsController().IncomingMessage(Text(to: Master, body: "OPEN 123456"));
				await SmsController().IncomingMessage(Text(to: Master, body: "CT-AB23"));
			}
			finally
			{
				NumberProviderConfig.TwilioResgridNumber = previousMaster;
			}

			_communicationTests.Verify(c => c.RecordSmsResponseAsync("CT-AB23", "15305550199"), Times.Once);
			_conversations.Verify(c => c.FindOpenForReplyAsync(It.IsAny<IntakeChannelTypes>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task without_an_open_thread_the_master_number_is_unchanged()
		{
			await SmsController().IncomingMessage(Text(to: Master, body: "It's at the Shell station"));

			_conversations.Verify(c => c.FindOpenForReplyAsync(IntakeChannelTypes.Sms, Caller, It.IsAny<DateTime>()), Times.Once);
			_conversations.Verify(c => c.HandleParticipantMessageAsync(It.IsAny<IntakeConversation>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync("15305550199"), Times.AtLeastOnce);
		}

		[Test]
		public async Task stop_closes_the_thread_and_the_master_numbers_own_stop_handling_still_runs()
		{
			OpenThread();
			_commands.Setup(c => c.DetermineType("STOP")).Returns(new TextCommandPayload { Type = TextCommandTypes.Stop });

			await SmsController().IncomingMessage(Text(to: Master, body: "STOP"));

			_conversations.Verify(c => c.HandleParticipantMessageAsync(_thread, SmsId1, "STOP", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_profiles.Verify(p => p.GetProfileByMobileNumberAsync("15305550199"), Times.AtLeastOnce, "the profile opt-out path runs too");
		}

		[Test]
		public async Task a_dedicated_number_text_that_opened_a_conversation_gets_no_acknowledgement()
		{
			_intake.Setup(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
				.Callback((IntakeEnvelope e, CancellationToken _) => _received = e)
				.ReturnsAsync(new IntakeResult { State = IntakeMessageStates.CallCreated, CallId = 900, IntakeConversationId = "conv-1" });

			await SmsController().IncomingMessage(Text());

			_received.OpensConversation.Should().BeTrue();
			_text.Verify(t => t.SendTextMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MobileCarriers>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never,
				"the conversation's welcome (sent by the conversation service) is the only text");
		}

		[Test]
		public async Task stop_to_a_dedicated_number_closes_that_departments_open_thread()
		{
			OpenThread();
			_commands.Setup(c => c.DetermineType("STOP")).Returns(new TextCommandPayload { Type = TextCommandTypes.Stop });
			_conversationOperations.Setup(c => c.GetPrivateLineStopTargetsAsync(DepartmentId, It.IsAny<string>(), Caller, Dedicated, SmsId1, It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new[] { _thread });

			await SmsController().IncomingMessage(Text(body: "STOP"));

			_conversations.Verify(c => c.HandleParticipantMessageAsync(_thread, SmsId1, "STOP", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_received.Should().BeNull("STOP never creates a call");
		}

		#endregion SMS conversations (plan §8 D15)
	}
}
