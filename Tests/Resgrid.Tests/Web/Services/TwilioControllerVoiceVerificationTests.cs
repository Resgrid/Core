using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Chatbot.Interfaces;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers;
using Resgrid.Web.Services.Twilio;
using Twilio.AspNet.Common;
using Twilio.TwiML;
using Twilio.TwiML.Voice;

namespace Resgrid.Tests.Web.Services
{
	[TestFixture]
	[Resgrid.Tests.Helpers.ApiBaseUrl("https://resgridapi.local")]
	public class TwilioControllerVoiceVerificationTests : TestBase
	{
		private Mock<IDepartmentSettingsService> _departmentSettingsServiceMock;
		private Mock<INumbersService> _numbersServiceMock;
		private Mock<ILimitsService> _limitsServiceMock;
		private Mock<ICallsService> _callsServiceMock;
		private Mock<IQueueService> _queueServiceMock;
		private Mock<IDepartmentsService> _departmentsServiceMock;
		private Mock<IUserProfileService> _userProfileServiceMock;
		private Mock<ITextCommandService> _textCommandServiceMock;
		private Mock<IActionLogsService> _actionLogsServiceMock;
		private Mock<IUserStateService> _userStateServiceMock;
		private Mock<ICommunicationService> _communicationServiceMock;
		private Mock<IGeoLocationProvider> _geoLocationProviderMock;
		private Mock<IDepartmentGroupsService> _departmentGroupsServiceMock;
		private Mock<ICustomStateService> _customStateServiceMock;
		private Mock<IUnitsService> _unitsServiceMock;
		private Mock<IUsersService> _usersServiceMock;
		private Mock<ICalendarService> _calendarServiceMock;
		private Mock<ICommunicationTestService> _communicationTestServiceMock;
		private Mock<IEncryptionService> _encryptionServiceMock;
		private Mock<ITwilioVoiceResponseService> _twilioVoiceResponseServiceMock;
		private Mock<IFeatureToggleService> _featureToggleServiceMock;
		private Mock<IDispatchScopeService> _dispatchScopeServiceMock;
		private Mock<IAuthorizationService> _authorizationServiceMock;
		private Mock<IAdpReleaseService> _adpReleaseMock;

		protected override void Before_all_tests()
		{
			_departmentSettingsServiceMock = new Mock<IDepartmentSettingsService>();
			_adpReleaseMock = new Mock<IAdpReleaseService>();
			_numbersServiceMock = new Mock<INumbersService>();
			_limitsServiceMock = new Mock<ILimitsService>();
			_callsServiceMock = new Mock<ICallsService>();
			_queueServiceMock = new Mock<IQueueService>();
			_departmentsServiceMock = new Mock<IDepartmentsService>();
			_userProfileServiceMock = new Mock<IUserProfileService>();
			_textCommandServiceMock = new Mock<ITextCommandService>();
			_actionLogsServiceMock = new Mock<IActionLogsService>();
			_userStateServiceMock = new Mock<IUserStateService>();
			_communicationServiceMock = new Mock<ICommunicationService>();
			_geoLocationProviderMock = new Mock<IGeoLocationProvider>();
			_departmentGroupsServiceMock = new Mock<IDepartmentGroupsService>();
			_customStateServiceMock = new Mock<ICustomStateService>();
			_unitsServiceMock = new Mock<IUnitsService>();
			_usersServiceMock = new Mock<IUsersService>();
			_calendarServiceMock = new Mock<ICalendarService>();
			_communicationTestServiceMock = new Mock<ICommunicationTestService>();
			_encryptionServiceMock = new Mock<IEncryptionService>();
			_featureToggleServiceMock = new Mock<IFeatureToggleService>();
			// Group-scoped dispatch off unless a test narrows it: every call is in scope.
			// Every unit viewable unless a test narrows it.
			_authorizationServiceMock = new Mock<IAuthorizationService>();
			_authorizationServiceMock.Setup(x => x.CanUserViewUnitViaMatrixAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(true);

			_dispatchScopeServiceMock = new Mock<IDispatchScopeService>();
			_dispatchScopeServiceMock.Setup(x => x.CanUserAccessCallAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<Call>())).ReturnsAsync(true);
			_dispatchScopeServiceMock.Setup(x => x.FilterCallsForUserAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<List<Call>>()))
				.ReturnsAsync((int departmentId, string userId, List<Call> calls) => calls);
			_twilioVoiceResponseServiceMock = new Mock<ITwilioVoiceResponseService>();
			_departmentSettingsServiceMock.Setup(x => x.GetTtsLanguageForDepartmentAsync(It.IsAny<int>())).ReturnsAsync((string)null);
			_twilioVoiceResponseServiceMock
				.Setup(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns<VoiceResponse, string, CancellationToken, string>((response, text, _, __) =>
				{
					response.Append(new Play
					{
						Url = new Uri($"https://tts.example/{Uri.EscapeDataString(text)}.wav")
					});
					return System.Threading.Tasks.Task.CompletedTask;
				});
			_twilioVoiceResponseServiceMock
				.Setup(x => x.AppendPromptAsync(It.IsAny<Gather>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns<Gather, string, CancellationToken, string>((gather, text, _, __) =>
				{
					gather.Append(new Play
					{
						Url = new Uri($"https://tts.example/{Uri.EscapeDataString(text)}.wav")
					});
					return System.Threading.Tasks.Task.CompletedTask;
				});
			_twilioVoiceResponseServiceMock
				.Setup(x => x.AppendPromptsAsync(It.IsAny<VoiceResponse>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns<VoiceResponse, IEnumerable<string>, CancellationToken, string>((response, prompts, _, __) =>
				{
					foreach (var prompt in prompts)
					{
						response.Append(new Play
						{
							Url = new Uri($"https://tts.example/{Uri.EscapeDataString(prompt)}.wav")
						});
					}
					return System.Threading.Tasks.Task.CompletedTask;
				});
			_twilioVoiceResponseServiceMock
				.Setup(x => x.AppendPromptsAsync(It.IsAny<Gather>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns<Gather, IEnumerable<string>, CancellationToken, string>((gather, prompts, _, __) =>
				{
					foreach (var prompt in prompts)
					{
						gather.Append(new Play
						{
							Url = new Uri($"https://tts.example/{Uri.EscapeDataString(prompt)}.wav")
						});
					}
					return System.Threading.Tasks.Task.CompletedTask;
				});
			_twilioVoiceResponseServiceMock
				.Setup(x => x.GetPromptUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Returns<string, string, CancellationToken>((text, _, __) =>
					System.Threading.Tasks.Task.FromResult(new Uri($"https://tts.example/{Uri.EscapeDataString(text)}.wav")));
			_twilioVoiceResponseServiceMock
				.Setup(x => x.PreWarmPromptAsync(It.IsAny<string>(), It.IsAny<string>()))
				.Returns(System.Threading.Tasks.Task.CompletedTask);
			_twilioVoiceResponseServiceMock
				.Setup(x => x.AppendDispatchPromptAsync(It.IsAny<VoiceResponse>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns<VoiceResponse, string, CancellationToken, string>((response, text, _, __) =>
				{
					response.Append(new Play
					{
						Url = new Uri($"https://tts.example/{Uri.EscapeDataString(text)}.wav")
					});
					return System.Threading.Tasks.Task.CompletedTask;
				});
			_twilioVoiceResponseServiceMock
				.Setup(x => x.PreWarmDispatchPromptAsync(It.IsAny<string>(), It.IsAny<string>()))
				.Returns(System.Threading.Tasks.Task.CompletedTask);
		}

		private TestableTwilioController BuildController()
		{
			return new TestableTwilioController(
				_departmentSettingsServiceMock.Object,
				_numbersServiceMock.Object,
				_limitsServiceMock.Object,
				_callsServiceMock.Object,
				_queueServiceMock.Object,
				_departmentsServiceMock.Object,
				_userProfileServiceMock.Object,
				_textCommandServiceMock.Object,
				_actionLogsServiceMock.Object,
				_userStateServiceMock.Object,
				_communicationServiceMock.Object,
				_geoLocationProviderMock.Object,
				_departmentGroupsServiceMock.Object,
				_customStateServiceMock.Object,
				_unitsServiceMock.Object,
				_usersServiceMock.Object,
				_calendarServiceMock.Object,
				_communicationTestServiceMock.Object,
				_encryptionServiceMock.Object,
				_twilioVoiceResponseServiceMock.Object,
				_featureToggleServiceMock.Object,
				Mock.Of<ITextDepartmentSwitchService>(),
				_dispatchScopeServiceMock.Object,
				_authorizationServiceMock.Object, _adpReleaseMock.Object);
		}

		private static string InvokeBuildDispatchPrompt(Type controllerType, Call call, string address)
		{
			var buildDispatchPrompt = controllerType.GetMethod("BuildDispatchPrompt", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
			var prompt = buildDispatchPrompt?.Invoke(null, new object[] { call, address }) as string;

			prompt.Should().NotBeNull();
			return prompt!;
		}

		[Test]
		public async System.Threading.Tasks.Task should_mark_home_code_consumed_after_successful_voice_generation()
		{
			var profile = new UserProfile
			{
				UserId = "user1",
				HomeVerificationCode = "ENC:123456",
				HomeVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(10)
			};
			var department = new Department { DepartmentId = 7 };
			UserProfile savedProfile = null;

			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", true)).ReturnsAsync(profile);
			_encryptionServiceMock.Setup(x => x.Decrypt("ENC:123456")).Returns("123456");
			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_departmentSettingsServiceMock.Setup(x => x.GetTtsLanguageForDepartmentAsync(7)).ReturnsAsync("es");
			_userProfileServiceMock
				.Setup(x => x.SaveProfileAsync(7, It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()))
				.Callback<int, UserProfile, CancellationToken>((_, p, _) => savedProfile = p)
				.ReturnsAsync(profile);

			var result = await BuildController().VoiceVerification("user1", (int)ContactVerificationType.HomeNumber);

			var content = ((ContentResult)result).Content;
			content.Should().Contain("<Play>");
			content.Should().Contain(Uri.EscapeDataString("Your verification code is: 1, 2, 3, 4, 5, 6."));
			savedProfile.Should().NotBeNull();
			savedProfile!.HomeVerificationVoiceCodeConsumed.Should().BeTrue();
			savedProfile.HomeVerificationCode.Should().Be("ENC:123456");
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), "Hello, this is Resgrid calling with your verification code.", It.IsAny<CancellationToken>(), "es"), Times.Once);
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), "Your verification code is: 1, 2, 3, 4, 5, 6.", It.IsAny<CancellationToken>(), "es"), Times.Exactly(3));
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), "That was your Resgrid verification code. Goodbye.", It.IsAny<CancellationToken>(), "es"), Times.Once);
		}

		[Test]
		public async System.Threading.Tasks.Task should_return_generic_message_when_home_code_already_consumed()
		{
			var profile = new UserProfile
			{
				UserId = "user1",
				HomeVerificationCode = "ENC:123456",
				HomeVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(10),
				HomeVerificationVoiceCodeConsumed = true
			};

			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", true)).ReturnsAsync(profile);

			var result = await BuildController().VoiceVerification("user1", (int)ContactVerificationType.HomeNumber);

			var content = ((ContentResult)result).Content;
			content.Should().Contain("<Play>");
			content.Should().Contain(Uri.EscapeDataString("We couldn't complete your verification call. Please request a new code and try again. Goodbye."));
			content.Should().NotContain("123456");
			_userProfileServiceMock.Verify(x => x.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()), Times.Never);
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), "We couldn't complete your verification call. Please request a new code and try again. Goodbye.", It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async System.Threading.Tasks.Task should_return_generic_message_when_decryption_fails()
		{
			// Arrange
			var profile = new UserProfile
			{
				UserId = "user1",
				HomeVerificationCode = "ENC:broken",
				HomeVerificationCodeExpiry = DateTime.UtcNow.AddMinutes(10)
			};
			var failure = new CryptographicException("bad");

			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", true)).ReturnsAsync(profile);
			_encryptionServiceMock.Setup(x => x.Decrypt("ENC:broken")).Throws(failure);
			var controller = BuildController();

			// Act
			var result = await controller.VoiceVerification("user1", (int)ContactVerificationType.HomeNumber);

			// Assert
			var content = ((ContentResult)result).Content;
			content.Should().Contain("<Play>");
			content.Should().Contain(Uri.EscapeDataString("We couldn't complete your verification call. Please request a new code and try again. Goodbye."));
			content.Should().NotContain("broken");
			controller.ReportedDecryptionFailures.Should().ContainSingle().Which.Should().BeSameAs(failure);
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), "We couldn't complete your verification call. Please request a new code and try again. Goodbye.", It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public void voice_call_callback_actions_should_require_validate_request()
		{
			var callbackActions = new[]
			{
				nameof(TwilioController.VoiceCallAction),
				nameof(TwilioController.VoiceCallResponseOptions),
				nameof(TwilioController.VoiceCallRespond)
			};

			foreach (var actionName in callbackActions)
			{
				typeof(TwilioController)
					.GetMethod(actionName)!
					.CustomAttributes
					.Should()
					.Contain(attribute => attribute.AttributeType.Name == "ValidateRequestAttribute");
			}
		}

		[Test]
		public async System.Threading.Tasks.Task should_play_dispatch_before_outbound_response_menu()
		{
			var call = new Call
			{
				CallId = 42,
				DepartmentId = 7,
				Number = "42",
				Name = "Call 42",
				Priority = (int)CallPriority.High,
				Address = "123 Main St",
				NatureOfCall = "Structure fire"
			};

			_callsServiceMock.Setup(x => x.GetCallByIdAsync(42, true)).ReturnsAsync(call);
			_callsServiceMock
				.Setup(x => x.PopulateCallData(It.Is<Call>(c => c.CallId == 42), true, true, false, false, false, false, false, false, false, false))
				.ReturnsAsync(call);

			var result = await BuildController().VoiceCall("user1", 42);

			var content = ((ContentResult)result).Content;
			var dispatchPrompt = Uri.EscapeDataString("New call, Call 42. Nature, Structure fire. Address, 123 Main St. Priority, High.");
			var menuPrompt = Uri.EscapeDataString(TwilioVoicePromptCatalog.OutboundDispatchMenu);

			content.Should().Contain(dispatchPrompt);
			content.Should().Contain("https://resgridapi.local/api/Twilio/VoiceCallAction?userId=user1&amp;callId=42");
			content.IndexOf(dispatchPrompt, StringComparison.Ordinal).Should().BeLessThan(content.IndexOf(menuPrompt, StringComparison.Ordinal));
			// Dispatch text goes through the dispatch-rate path the broadcast worker pre-warms, never the menu-rate one.
			const string dispatchText = "New call, Call 42. Nature, Structure fire. Address, 123 Main St. Priority, High.";
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendDispatchPromptAsync(It.IsAny<VoiceResponse>(), dispatchText, It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), dispatchText, It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async System.Threading.Tasks.Task should_replay_dispatch_when_no_key_is_pressed_then_hang_up_after_the_last_replay()
		{
			var call = new Call
			{
				CallId = 42,
				DepartmentId = 7,
				Number = "42",
				Name = "Call 42",
				Priority = (int)CallPriority.High,
				Address = "123 Main St",
				NatureOfCall = "Structure fire"
			};

			_callsServiceMock.Setup(x => x.GetCallByIdAsync(42, true)).ReturnsAsync(call);
			_callsServiceMock
				.Setup(x => x.PopulateCallData(It.Is<Call>(c => c.CallId == 42), true, true, false, false, false, false, false, false, false, false))
				.ReturnsAsync(call);

			var dispatchPrompt = Uri.EscapeDataString("New call, Call 42. Nature, Structure fire. Address, 123 Main St. Priority, High.");

			var first = ((ContentResult)await BuildController().VoiceCall("user1", 42)).Content;
			first.Should().Contain(dispatchPrompt);
			first.Should().Contain("https://resgridapi.local/api/Twilio/VoiceCall?userId=user1&amp;callId=42&amp;replay=1");
			first.Should().NotContain("<Hangup");
			first.IndexOf("VoiceCallAction", StringComparison.Ordinal).Should().BeLessThan(first.IndexOf("replay=1", StringComparison.Ordinal));

			var last = ((ContentResult)await BuildController().VoiceCall("user1", 42, replay: "2")).Content;
			last.Should().Contain(dispatchPrompt);
			last.Should().Contain("<Hangup");
			last.Should().NotContain("replay=3");
		}

		[Test]
		public void dispatch_prompt_helpers_should_end_with_sentence_punctuation()
		{
			var call = new Call
			{
				Name = "Call 42",
				Priority = (int)CallPriority.High,
				Address = "123 Main St",
				NatureOfCall = "Structure fire"
			};

			InvokeBuildDispatchPrompt(typeof(TwilioController), call, "123 Main St")
				.Should().Be("New call, Call 42. Nature, Structure fire. Address, 123 Main St. Priority, High.");
			InvokeBuildDispatchPrompt(typeof(TwilioController), call, null)
				.Should().Be("New call, Call 42. Nature, Structure fire. Priority, High.");
		}

		[TestCase("1", "https://resgridapi.local/api/Twilio/VoiceCall?userId=user1&amp;callId=42")]
		[TestCase("2", "https://resgridapi.local/api/Twilio/VoiceCallResponseOptions?userId=user1&amp;callId=42")]
		public async System.Threading.Tasks.Task should_route_outbound_menu_selection_to_expected_step(string digits, string expectedUrl)
		{
			var result = await BuildController().VoiceCallAction("user1", 42, new VoiceRequest { Digits = digits });

			var content = ((ContentResult)result).Content;
			content.Should().Contain(expectedUrl);
		}

		[Test]
		public async System.Threading.Tasks.Task should_present_multi_digit_station_response_options()
		{
			var call = new Call { CallId = 42, DepartmentId = 7, Number = "42" };
			var stations = Enumerable.Range(1, 12)
				.Select(i => new DepartmentGroup { DepartmentGroupId = 200 + i, Name = $"Station {i}" })
				.ToList();

			_callsServiceMock.Setup(x => x.GetCallByIdAsync(42, true)).ReturnsAsync(call);
			_departmentGroupsServiceMock.Setup(x => x.GetAllStationGroupsForDepartmentAsync(7)).ReturnsAsync(stations);

			var result = await BuildController().VoiceCallResponseOptions("user1", 42);

			var content = ((ContentResult)result).Content;
			content.Should().Contain("finishOnKey=\"#\"");
			content.Should().Contain(Uri.EscapeDataString(TwilioVoicePromptCatalog.OutboundResponseSelectionIntro));
			content.Should().Contain(Uri.EscapeDataString("To respond to Station 12, enter 13 and press pound."));
			content.Should().Contain(Uri.EscapeDataString(TwilioVoicePromptCatalog.RepeatDispatchWithPound));
		}

		[Test]
		public async System.Threading.Tasks.Task should_refuse_to_record_a_response_to_a_call_outside_the_users_area()
		{
			var call = new Call { CallId = 43, DepartmentId = 7, Number = "43" };

			_callsServiceMock.Setup(x => x.GetCallByIdAsync(43, true)).ReturnsAsync(call);
			_dispatchScopeServiceMock.Setup(x => x.CanUserAccessCallAsync(7, "user2", call)).ReturnsAsync(false);

			var result = await BuildController().VoiceCallRespond("user2", 43, new VoiceRequest { Digits = "1" });

			((ContentResult)result).Content.Should().Contain(Uri.EscapeDataString(TwilioVoicePromptCatalog.InvalidSelection));
			_actionLogsServiceMock.Verify(x => x.SetUserActionAsync("user2", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async System.Threading.Tasks.Task should_mark_station_response_from_multi_digit_selection()
		{
			var call = new Call { CallId = 42, DepartmentId = 7, Number = "42" };
			var stations = Enumerable.Range(1, 12)
				.Select(i => new DepartmentGroup { DepartmentGroupId = 300 + i, Name = $"Station {i}" })
				.ToList();
			var selectedStation = stations.Last();

			_callsServiceMock.Setup(x => x.GetCallByIdAsync(42, true)).ReturnsAsync(call);
			_departmentGroupsServiceMock.Setup(x => x.GetAllStationGroupsForDepartmentAsync(7)).ReturnsAsync(stations);
			_actionLogsServiceMock
				.Setup(x => x.SetUserActionAsync("user1", 7, (int)ActionTypes.RespondingToStation, null, selectedStation.DepartmentGroupId, (int)DestinationEntityTypes.Station, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ActionLog());

			var result = await BuildController().VoiceCallRespond("user1", 42, new VoiceRequest { Digits = "13" });

			var content = ((ContentResult)result).Content;
			content.Should().Contain(Uri.EscapeDataString(TwilioVoicePromptCatalog.RespondingToStation(selectedStation.Name)));
			_actionLogsServiceMock.Verify(x => x.SetUserActionAsync("user1", 7, (int)ActionTypes.RespondingToStation, null, selectedStation.DepartmentGroupId, (int)DestinationEntityTypes.Station, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async System.Threading.Tasks.Task should_present_multi_digit_status_options()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user1", FirstName = "Pat" };
			var options = Enumerable.Range(1, 12)
				.Select(i => new CustomStateDetail { CustomStateDetailId = 400 + i, ButtonText = $"Status {i}" })
				.ToList();

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(profile);
			_customStateServiceMock.Setup(x => x.GetCustomPersonnelStatusesOrDefaultsAsync(7)).ReturnsAsync(options);

			CallsFrom(verified: true);

			var result = await BuildController().InboundVoiceAction("user1", new VoiceRequest { Digits = "6", From = "+15305550100" });

			var content = ((ContentResult)result).Content;
			content.Should().Contain("finishOnKey=\"#\"");
			content.Should().NotContain("numDigits=\"1\"");
			content.Should().Contain(Uri.EscapeDataString(TwilioVoicePromptCatalog.StatusSelectionIntro));
			content.Should().Contain(Uri.EscapeDataString("For Status 12, enter 12 and press pound."));
			content.Should().Contain(Uri.EscapeDataString(TwilioVoicePromptCatalog.GoBackToMainMenuWithPound));
		}

		[Test]
		public async System.Threading.Tasks.Task should_play_please_wait_and_redirect_when_listing_audio_is_not_ready()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user1", FirstName = "Pat" };
			var listingPrompt = "There are no units for department Dept 1.";

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(profile);
			_unitsServiceMock.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(7)).ReturnsAsync(new List<Unit>());
			_unitsServiceMock.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(7)).ReturnsAsync(new List<UnitState>());
			// Cold TTS generation: the readiness probe's append only completes when its
			// timeout token fires, mirroring audio that isn't cached yet.
			_twilioVoiceResponseServiceMock
				.Setup(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), listingPrompt, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns<VoiceResponse, string, CancellationToken, string>((_, _, token, _) => System.Threading.Tasks.Task.Delay(Timeout.Infinite, token));

			var result = await BuildController().InboundVoiceAction("user1", new VoiceRequest { Digits = "3" });

			var content = ((ContentResult)result).Content;
			content.Should().Contain(Uri.EscapeDataString(TwilioVoicePromptCatalog.PleaseWaitForInformation));
			content.Should().Contain("https://resgridapi.local/api/Twilio/InboundVoiceAction?userId=user1&amp;Digits=3&amp;retry=1");
			content.Should().NotContain("<Gather");
		}

		[Test]
		public async System.Threading.Tasks.Task should_stop_redirecting_listings_after_the_retry_budget_is_spent()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user1", FirstName = "Pat" };
			var listingPrompt = "There are no units for department Dept 1.";

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(profile);
			_unitsServiceMock.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(7)).ReturnsAsync(new List<Unit>());
			_unitsServiceMock.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(7)).ReturnsAsync(new List<UnitState>());
			_twilioVoiceResponseServiceMock
				.Setup(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), listingPrompt, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.Returns<VoiceResponse, string, CancellationToken, string>((_, _, token, _) => System.Threading.Tasks.Task.Delay(Timeout.Infinite, token));

			var result = await BuildController().InboundVoiceAction("user1", new VoiceRequest { Digits = "3" }, retry: "3");

			var content = ((ContentResult)result).Content;
			content.Should().NotContain("Redirect");
			content.Should().Contain("<Gather");
			content.Should().Contain("<Hangup");
		}

		[Test]
		public async System.Threading.Tasks.Task should_not_redirect_the_listing_when_tts_fails_outright()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user1", FirstName = "Pat" };
			var listingPrompt = "There are no units for department Dept 1.";

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(profile);
			_unitsServiceMock.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(7)).ReturnsAsync(new List<Unit>());
			_unitsServiceMock.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(7)).ReturnsAsync(new List<UnitState>());
			// A hard TTS fault must not fail the webhook or start a redirect loop —
			// the readiness probe reports ready and the normal append path degrades.
			_twilioVoiceResponseServiceMock
				.Setup(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), listingPrompt, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ThrowsAsync(new InvalidOperationException("tts service unavailable"));

			var result = await BuildController().InboundVoiceAction("user1", new VoiceRequest { Digits = "3" });

			var content = ((ContentResult)result).Content;
			content.Should().NotContain("Redirect");
			content.Should().Contain("<Gather");
		}

		[Test]
		public async System.Threading.Tasks.Task should_read_out_only_the_units_the_caller_may_view()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user3", FirstName = "Sam" };

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user3", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user3", false)).ReturnsAsync(profile);
			_unitsServiceMock.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(7)).ReturnsAsync(new List<Unit>
			{
				new Unit { UnitId = 71, DepartmentId = 7, Name = "PMRT A1" },
				new Unit { UnitId = 72, DepartmentId = 7, Name = "PMRT C1" }
			});
			_unitsServiceMock.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(7)).ReturnsAsync(new List<UnitState>());
			_customStateServiceMock.Setup(x => x.GetCustomUnitStateAsync(It.IsAny<UnitState>())).ReturnsAsync(new CustomStateDetail { ButtonText = "Available" });
			_authorizationServiceMock.Setup(x => x.CanUserViewUnitViaMatrixAsync(72, "user3", 7)).ReturnsAsync(false);

			await BuildController().InboundVoiceAction("user3", new VoiceRequest { Digits = "3" });

			_twilioVoiceResponseServiceMock.Verify(
				x => x.AppendPromptAsync(It.IsAny<Gather>(), "PMRT A1, Status Available.", It.IsAny<CancellationToken>(), It.IsAny<string>()),
				Times.AtLeastOnce);
			_twilioVoiceResponseServiceMock.Verify(
				x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), It.Is<string>(p => p.Contains("PMRT C1")), It.IsAny<CancellationToken>(), It.IsAny<string>()),
				Times.Never);
			_twilioVoiceResponseServiceMock.Verify(
				x => x.AppendPromptAsync(It.IsAny<Gather>(), It.Is<string>(p => p.Contains("PMRT C1")), It.IsAny<CancellationToken>(), It.IsAny<string>()),
				Times.Never);
		}

		[Test]
		public async System.Threading.Tasks.Task should_read_the_listing_without_redirecting_when_audio_is_ready()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user1", FirstName = "Pat" };

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(profile);
			_unitsServiceMock.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(7)).ReturnsAsync(new List<Unit>());
			_unitsServiceMock.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(7)).ReturnsAsync(new List<UnitState>());

			var result = await BuildController().InboundVoiceAction("user1", new VoiceRequest { Digits = "3" });

			var content = ((ContentResult)result).Content;
			content.Should().NotContain("Redirect");
			content.Should().Contain("<Gather");
			_twilioVoiceResponseServiceMock.Verify(
				x => x.AppendPromptAsync(It.IsAny<Gather>(), "There are no units for department Dept 1.", It.IsAny<CancellationToken>(), It.IsAny<string>()),
				Times.Exactly(2));
		}

		[Test]
		public async System.Threading.Tasks.Task should_mark_multi_digit_status_selection_by_menu_position()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user1", FirstName = "Pat" };
			var options = Enumerable.Range(1, 12)
				.Select(i => new CustomStateDetail { CustomStateDetailId = 500 + i, ButtonText = $"Status {i}" })
				.ToList();
			var selectedOption = options.Last();

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(profile);
			_customStateServiceMock.Setup(x => x.GetCustomPersonnelStatusesOrDefaultsAsync(7)).ReturnsAsync(options);
			_actionLogsServiceMock
				.Setup(x => x.SetUserActionAsync("user1", 7, selectedOption.CustomStateDetailId, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ActionLog());

			CallsFrom(verified: true);

			var result = await BuildController().InboundVoiceActionStatus("user1", new VoiceRequest { Digits = "12", From = "+15305550100" });

			var content = ((ContentResult)result).Content;
			content.Should().Contain(Uri.EscapeDataString(TwilioVoicePromptCatalog.StatusMarked(selectedOption.ButtonText)));
			_actionLogsServiceMock.Verify(x => x.SetUserActionAsync("user1", 7, selectedOption.CustomStateDetailId, It.IsAny<CancellationToken>()), Times.Once);
		}

		private void CallsFrom(bool? verified) => _userProfileServiceMock.Setup(x => x.GetProfileByMobileNumberAsync("15305550100"))
			.ReturnsAsync(new UserProfile { UserId = "user1", MobileNumber = "5305550100", MobileNumberVerified = verified });

		[TestCase(false)]
		[TestCase(null)]
		public async System.Threading.Tasks.Task an_unverified_number_can_listen_but_not_set_status_or_staffing(bool? verified)
		{
			var options = new List<CustomStateDetail> { new CustomStateDetail { CustomStateDetailId = 501, ButtonText = "Available" } };
			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(new Department { DepartmentId = 7, Name = "Dept 1" });
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(new UserProfile { UserId = "user1", FirstName = "Pat" });
			_customStateServiceMock.Setup(x => x.GetCustomPersonnelStatusesOrDefaultsAsync(7)).ReturnsAsync(options);
			_customStateServiceMock.Setup(x => x.GetCustomPersonnelStaffingsOrDefaultsAsync(7)).ReturnsAsync(options);
			CallsFrom(verified);
			var refusal = Uri.EscapeDataString(TwilioVoicePromptCatalog.UnverifiedNumberCannotSet);
			VoiceRequest Press(string digits) => new VoiceRequest { Digits = digits, From = "+15305550100" };

			((ContentResult)await BuildController().InboundVoiceAction("user1", Press("6"))).Content.Should().Contain(refusal);
			((ContentResult)await BuildController().InboundVoiceAction("user1", Press("7"))).Content.Should().Contain(refusal);
			((ContentResult)await BuildController().InboundVoiceActionStatus("user1", Press("1"))).Content.Should().Contain(refusal);
			((ContentResult)await BuildController().InboundVoiceActionStaffing("user1", Press("1"))).Content.Should().Contain(refusal);
			((ContentResult)await BuildController().InboundVoiceAction("user1", Press("0"))).Content.Should().NotContain(refusal, "the menu itself still plays");

			_actionLogsServiceMock.Invocations.Should().NotContain(i => i.Method.Name.StartsWith("SetUserAction"));
			_userStateServiceMock.Invocations.Should().NotContain(i => i.Method.Name.StartsWith("CreateUserState"));
		}

		[Test]
		public async System.Threading.Tasks.Task should_redirect_invalid_status_selection_back_to_user_scoped_menu()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user1", FirstName = "Pat" };

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(profile);
			_customStateServiceMock.Setup(x => x.GetCustomPersonnelStatusesOrDefaultsAsync(7)).ReturnsAsync(new List<CustomStateDetail>
			{
				new CustomStateDetail { CustomStateDetailId = 1, ButtonText = "Available" }
			});

			var controller = BuildController();
			var action = typeof(TwilioController).GetMethod(nameof(TwilioController.InboundVoiceActionStatus));
			dynamic request = Activator.CreateInstance(action!.GetParameters()[1].ParameterType);
			request.Digits = "9";
			// The trailing departmentId (a dedicated number's bound department) is null on the master number.
			var result = await (Task<ActionResult>)action.Invoke(controller, new object[] { "user1", request, null });

			var content = ((ContentResult)result).Content;
			content.Should().Contain("https://resgridapi.local/api/Twilio/InboundVoiceAction?userId=user1");
			content.Should().NotContain("https://resgridapi.local/api/Twilio/InboundVoice</Redirect>");
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), TwilioVoicePromptCatalog.InvalidStatusSelection, It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async System.Threading.Tasks.Task should_redirect_missing_status_selection_back_to_user_scoped_menu()
		{
			var department = new Department { DepartmentId = 7, Name = "Dept 1" };
			var profile = new UserProfile { UserId = "user1", FirstName = "Pat" };

			_departmentsServiceMock.Setup(x => x.GetDepartmentByUserIdAsync("user1", false)).ReturnsAsync(department);
			_userProfileServiceMock.Setup(x => x.GetProfileByUserIdAsync("user1", false)).ReturnsAsync(profile);
			_customStateServiceMock.Setup(x => x.GetCustomPersonnelStatusesOrDefaultsAsync(7)).ReturnsAsync(new List<CustomStateDetail>
			{
				new CustomStateDetail { CustomStateDetailId = 1, ButtonText = "Available" }
			});

			var controller = BuildController();
			var action = typeof(TwilioController).GetMethod(nameof(TwilioController.InboundVoiceActionStatus));
			var request = Activator.CreateInstance(action!.GetParameters()[1].ParameterType);
			// The trailing departmentId (a dedicated number's bound department) is null on the master number.
			var result = await (Task<ActionResult>)action.Invoke(controller, new object[] { "user1", request, null });

			var content = ((ContentResult)result).Content;
			content.Should().Contain("https://resgridapi.local/api/Twilio/InboundVoiceAction?userId=user1");
			content.Should().NotContain("https://resgridapi.local/api/Twilio/InboundVoice</Redirect>");
			_twilioVoiceResponseServiceMock.Verify(x => x.AppendPromptAsync(It.IsAny<VoiceResponse>(), TwilioVoicePromptCatalog.NoStatusSelection, It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public void voice_prompt_catalog_should_use_sentence_punctuation_for_tts_playback()
		{
			TwilioVoicePromptCatalog.GetStaticPrompts()
				.Should()
				.OnlyContain(prompt => prompt.EndsWith(".", StringComparison.Ordinal));

			TwilioVoicePromptCatalog.GetStaticPrompts()
				.Should()
				.NotContain(prompt => prompt.Contains(", goodbye.", StringComparison.OrdinalIgnoreCase));

			TwilioVoicePromptCatalog.RespondingToScene.Should().Be("You have been marked responding to the scene. Goodbye.");
			TwilioVoicePromptCatalog.InboundVoiceUnavailable.Should().Be("Thank you for calling the Resgrid automated personnel system. The number you called is not tied to an active department, or the department doesn't have this feature enabled. Goodbye.");
			TwilioVoicePromptCatalog.InvalidStatusSelection.Should().Be("Invalid status selection. Returning to the main menu.");
			TwilioVoicePromptCatalog.NoStatusSelection.Should().Be("No status selection made. Returning to the main menu.");
			TwilioVoicePromptCatalog.CallClosedByNumber("42").Should().Be("This call, ID 42, has been closed. Goodbye.");
			TwilioVoicePromptCatalog.RespondingToStation("Station 12").Should().Be("You have been marked responding to Station 12. Goodbye.");
			TwilioVoicePromptCatalog.MainMenuGreeting("Pat", "Dept 1").Should().Be("Hello Pat. This is the Resgrid automated voice system for Dept 1.");
			TwilioVoicePromptCatalog.StatusMarked("Available").Should().Be("You have been marked as Available. Goodbye.");
		}

		[TestCase("OPEN ABCDEF 123456")]
		[TestCase("OPEN\tABCDEF\n123456")]
		[TestCase("OPEN 123456 please")]
		[TestCase("open 123456 thank you")]
		public async System.Threading.Tasks.Task Pin_commands_over_get_are_refused_before_archiving_or_text_commands(string body)
		{
			var controller = BuildController();
			controller.Request.Method = "GET";
			var result = await controller.IncomingMessage(new TwilioMessage { From = "+15555550123", To = "+15555550456", Body = body });
			result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
			_queueServiceMock.Invocations.Should().BeEmpty();
			_textCommandServiceMock.Invocations.Should().BeEmpty();
			_adpReleaseMock.Invocations.Should().BeEmpty();
			// The PIN-bearing body is never archived as an inbound message or routed like ordinary text.
			_numbersServiceMock.Invocations.Should().BeEmpty();
			_departmentSettingsServiceMock.Verify(x => x.GetDepartmentIdByTextToCallNumberAsync(It.IsAny<string>()), Times.Never);
		}

		[TestCase("OPEN BURN AT 123 MAIN ST")]
		[TestCase("open door lockout")]
		[NonParallelizable]
		public async System.Threading.Tasks.Task Ordinary_text_starting_with_open_still_reaches_the_inbound_pipeline(string body)
		{
			await PostSmsAsync(body);
			_adpReleaseMock.Invocations.Should().BeEmpty();
			// Only the normal pipeline resolves an unknown sender's department from the texted number.
			_departmentSettingsServiceMock.Verify(x => x.GetDepartmentIdByTextToCallNumberAsync("15555550456"), Times.Once);
		}

		[TestCase("OPEN ABCDEF 123456")]
		[TestCase("OPEN 123456 please")]
		[NonParallelizable]
		public async System.Threading.Tasks.Task Pin_commands_over_post_are_intercepted_before_sms_archiving(string body)
		{
			var result = await PostSmsAsync(body);

			result.Should().BeOfType<ContentResult>().Which.Content.Should().NotContain("123456");
			_numbersServiceMock.Invocations.Should().BeEmpty();
			_textCommandServiceMock.Invocations.Should().BeEmpty();
		}

		private async Task<ActionResult> PostSmsAsync(string body)
		{
			var previousAccount = NumberProviderConfig.TwilioAccountSid;
			try
			{
				const string account = "AC11111111111111111111111111111111";
				NumberProviderConfig.TwilioAccountSid = account;
				var controller = BuildController();
				controller.Request.Method = HttpMethods.Post;
				controller.Request.ContentType = "application/x-www-form-urlencoded";
				return await controller.IncomingMessage(new TwilioMessage
				{
					From = "+15555550123", To = "+15555550456", Body = body,
					AccountSid = account, MessageSid = "SM11111111111111111111111111111111"
				});
			}
			finally
			{
				NumberProviderConfig.TwilioAccountSid = previousAccount;
			}
		}

		[Test]
		public async System.Threading.Tasks.Task Protected_voice_release_uses_inline_speech_without_the_audio_cache()
		{
			_adpReleaseMock.Setup(a => a.ReleaseAsync("challenge", "+15555550123", "123456", ProtectedDataEgressChannel.Voice, It.IsAny<CancellationToken>()))
				.ReturnsAsync("Protected dispatch address.");
			var result = await BuildController().AdpVoicePin("challenge", new VoiceRequest { To = "+15555550123", Digits = "123456" });
			((ContentResult)result).Content.Should().Contain("<Say>Protected dispatch address.</Say>").And.NotContain("<Play>");
			_twilioVoiceResponseServiceMock.Invocations.Should().BeEmpty();
		}

		private sealed class TestableTwilioController : TwilioController
		{
			public TestableTwilioController(
				IDepartmentSettingsService departmentSettingsService,
				INumbersService numbersService,
				ILimitsService limitsService,
				ICallsService callsService,
				IQueueService queueService,
				IDepartmentsService departmentsService,
				IUserProfileService userProfileService,
				ITextCommandService textCommandService,
				IActionLogsService actionLogsService,
				IUserStateService userStateService,
				ICommunicationService communicationService,
				IGeoLocationProvider geoLocationProvider,
				IDepartmentGroupsService departmentGroupsService,
				ICustomStateService customStateService,
				IUnitsService unitsService,
				IUsersService usersService,
				ICalendarService calendarService,
				ICommunicationTestService communicationTestService,
				IEncryptionService encryptionService,
				ITwilioVoiceResponseService twilioVoiceResponseService,
				IFeatureToggleService featureToggleService,
				ITextDepartmentSwitchService textDepartmentSwitchService,
				IDispatchScopeService dispatchScopeService,
				IAuthorizationService authorizationService, IAdpReleaseService adpRelease)
				: base(
					departmentSettingsService,
					numbersService,
					limitsService,
					callsService,
					queueService,
					departmentsService,
					userProfileService,
					textCommandService,
					actionLogsService,
					userStateService,
					communicationService,
					geoLocationProvider,
					departmentGroupsService,
					customStateService,
					unitsService,
					usersService,
					calendarService,
					communicationTestService,
					encryptionService,
					twilioVoiceResponseService,
					featureToggleService,
					textDepartmentSwitchService,
					Mock.Of<IDispatchRecommendationService>(),
					dispatchScopeService,
					authorizationService, adpRelease, Projection(),
					Mock.Of<IDepartmentPhoneNumbersService>(), Mock.Of<IIntakeService>(), Mock.Of<IVoiceIntakeService>(),
					Mock.Of<Resgrid.Model.Providers.ITextMessageProvider>(), Mock.Of<IIntakeConversationService>(),
					Mock.Of<IIntakeConversationOperations>(), Mock.Of<IIntakeScreeningService>(), Mock.Of<IDispatcherInboundTextHandler>(), NoDeskVoice(),
					Mock.Of<IVoiceIntakeRecordingService>(), Mock.Of<IShiftOutreachService>(), Mock.Of<IVacancyService>(), Mock.Of<IRecallService>(),
					new HostedDispatchVoiceCallFlow(Mock.Of<IHostedDispatchVoiceIntakeService>(), Mock.Of<IDepartmentPhoneNumbersService>(),
						Mock.Of<IDispatcherInboundVoiceHandler>(), Mock.Of<IVoiceIntakeService>(), null, null))
			{
				ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
			}

			/// <summary>The dispatcher desk takes no calls here (no TwiML), so the member voice flows run as before.</summary>
			private static IDispatcherInboundVoiceHandler NoDeskVoice()
			{
				var desk = new Mock<IDispatcherInboundVoiceHandler>();
				desk.Setup(x => x.HandleAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((string)null);
				return desk.Object;
			}

			private static IProtectedProjectionService Projection()
			{
				var projection = new Mock<IProtectedProjectionService>();
				projection.Setup(p => p.BuildNotificationSafeCallAsync(It.IsAny<int>(), It.IsAny<Call>(),
					It.IsAny<ProtectedDataEgressChannel>(), It.IsAny<string>()))
					.Returns<int, Call, ProtectedDataEgressChannel, string>((d, c, channel, culture) => System.Threading.Tasks.Task.FromResult(c));
				return projection.Object;
			}

			public List<CryptographicException> ReportedDecryptionFailures { get; } = new List<CryptographicException>();

			protected override void ReportVoiceVerificationDecryptionFailure(CryptographicException exception)
			{
				ReportedDecryptionFailures.Add(exception);
			}
		}

	}
}
