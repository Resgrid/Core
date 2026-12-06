using System;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// The Dispatch app registers on its own Novu subscriber, {code}_Dispatch_User_{userId}, never on {code}_User_{userId},
	/// which is the Responder app's. Registrations with Source "Dispatch" land there and take their token off the Responder
	/// subscriber, where older builds put it; registrations with no source keep going to the Responder subscriber. Messages
	/// and chat also reach the Dispatch subscriber of people who run the Dispatch app; call dispatches never do (the Dispatch
	/// app is where calls are made).
	/// </summary>
	[TestFixture]
	public class PushServiceDispatchAppTests
	{
		private const string UserId = "user-1";
		private const int DepartmentId = 7;
		private const string Code = "DEPT";
		private const string Token = "dispatch-device-token";

		private Mock<INovuProvider> _novu;
		private Mock<ICacheProvider> _cache;
		private UserProfile _profile;
		private PushService _pushService;

		[SetUp]
		public void SetUp()
		{
			_novu = new Mock<INovuProvider>();
			_novu.Setup(x => x.UpdateDispatchUserSubscriberApns(UserId, Code, Token)).ReturnsAsync(true);
			_novu.Setup(x => x.UpdateDispatchUserSubscriberFcm(UserId, Code, Token)).ReturnsAsync(true);
			_novu.Setup(x => x.AddDispatchUserSubscriberWebPushToken(UserId, Code, Token)).ReturnsAsync(true);
			_novu.Setup(x => x.RemoveUserSubscriberNativeToken(UserId, Code, Token)).ReturnsAsync(true);
			_novu.Setup(x => x.RemoveUserSubscriberWebPushToken(UserId, Code, Token)).ReturnsAsync(true);
			_novu.Setup(x => x.RemoveDispatchUserSubscriberNativeToken(UserId, Code, Token)).ReturnsAsync(true);
			_novu.Setup(x => x.RemoveDispatchUserSubscriberWebPushToken(UserId, Code, Token)).ReturnsAsync(true);

			_profile = new UserProfile
			{
				UserId = UserId,
				FirstName = "Dana",
				LastName = "Desk",
				MembershipEmail = "dana@example.com",
				SendPush = true,
				SendMessagePush = true
			};

			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetProfileByUserIdAsync(UserId, It.IsAny<bool>())).ReturnsAsync(_profile);

			_cache = new Mock<ICacheProvider>();
			_cache.Setup(x => x.TryGetStringAsync(It.IsAny<string>())).ReturnsAsync((true, (string)null));
			_cache.Setup(x => x.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
			_cache.Setup(x => x.GetOrAddStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, string valueIfAbsent, TimeSpan length) => valueIfAbsent);

			_pushService = new PushService(Mock.Of<IPushLogsService>(), profiles.Object, _novu.Object, Mock.Of<IUnitsService>(), _cache.Object);
		}

		private static string MarkerKey => PushService.DispatchAppCacheKey(Code, UserId);

		private void GivenMarker(string value) =>
			_cache.Setup(x => x.TryGetStringAsync(MarkerKey)).ReturnsAsync((true, value));

		[Test]
		public async Task Register_from_dispatch_should_mark_the_user_as_running_the_dispatch_app()
		{
			await _pushService.Register(PushUri(Platforms.iOS, "Dispatch"));

			_cache.Verify(x => x.SetStringAsync(MarkerKey, "1", PushService.DispatchAppMarkerLength), Times.Once);
		}

		[TestCase(null)]
		[TestCase("IC")]
		public async Task Register_from_another_app_should_not_mark_the_user(string source)
		{
			_novu.Setup(x => x.UpdateUserSubscriberApns(UserId, Code, Token)).ReturnsAsync(true);
			_novu.Setup(x => x.UpdateICUserSubscriberApns(UserId, Code, Token)).ReturnsAsync(true);

			await _pushService.Register(PushUri(Platforms.iOS, source));

			_cache.Verify(x => x.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
		}

		[Test]
		public async Task PushMessage_should_also_reach_the_dispatch_app_of_a_marked_user()
		{
			GivenMarker("1");

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendUserMessage("Title", "Body", UserId, Code, "M42", It.IsAny<string>()), Times.Once);
			_novu.Verify(x => x.SendDispatchUserMessage("Title", "Body", UserId, Code, "M42", It.IsAny<string>()), Times.Once);
			_novu.Verify(x => x.DispatchUserSubscriberExists(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task PushMessage_should_not_reach_the_dispatch_subscriber_of_someone_known_to_have_no_dispatch_app()
		{
			GivenMarker("0");

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendUserMessage("Title", "Body", UserId, Code, "M42", It.IsAny<string>()), Times.Once);
			_novu.Verify(x => x.SendDispatchUserMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.DispatchUserSubscriberExists(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task PushMessage_without_a_marker_should_ask_novu_and_remember_an_existing_dispatch_subscriber()
		{
			_novu.Setup(x => x.DispatchUserSubscriberExists(UserId, Code)).ReturnsAsync(true);

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendDispatchUserMessage("Title", "Body", UserId, Code, "M42", It.IsAny<string>()), Times.Once);
			_cache.Verify(x => x.SetStringAsync(MarkerKey, "1", PushService.DispatchAppMarkerLength), Times.Once);
		}

		[Test]
		public async Task PushMessage_without_a_marker_should_never_create_a_dispatch_subscriber_novu_does_not_have()
		{
			_novu.Setup(x => x.DispatchUserSubscriberExists(UserId, Code)).ReturnsAsync(false);

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendDispatchUserMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_cache.Verify(x => x.GetOrAddStringAsync(MarkerKey, "0", PushService.NoDispatchAppMarkerLength), Times.Once);
			_cache.Verify(x => x.SetStringAsync(MarkerKey, "0", It.IsAny<TimeSpan>()), Times.Never);
		}

		[Test]
		public async Task PushMessage_should_keep_a_marker_a_registration_wrote_while_novu_was_being_asked()
		{
			// Novu answered "no Dispatch subscriber" from before the registration; the registration's "1" is already stored.
			_novu.Setup(x => x.DispatchUserSubscriberExists(UserId, Code)).ReturnsAsync(false);
			_cache.Setup(x => x.GetOrAddStringAsync(MarkerKey, "0", PushService.NoDispatchAppMarkerLength)).ReturnsAsync("1");

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendDispatchUserMessage("Title", "Body", UserId, Code, "M42", It.IsAny<string>()), Times.Once);
			_cache.Verify(x => x.SetStringAsync(MarkerKey, "0", It.IsAny<TimeSpan>()), Times.Never);
		}

		[Test]
		public async Task PushMessage_should_give_a_registrations_marker_back_its_own_length_after_the_negative_lookup_slid_it()
		{
			// PR #598 (M4): GetOrAdd slides an existing key to the length it is given, so finding the registration's "1" cut it from
			// 30 days to the hour a "no Dispatch app" answer lasts. The marker is written again with its own length.
			_novu.Setup(x => x.DispatchUserSubscriberExists(UserId, Code)).ReturnsAsync(false);
			_cache.Setup(x => x.GetOrAddStringAsync(MarkerKey, "0", PushService.NoDispatchAppMarkerLength)).ReturnsAsync("1");

			await _pushService.PushMessage(Message(), UserId);

			_cache.Verify(x => x.SetStringAsync(MarkerKey, "1", PushService.DispatchAppMarkerLength), Times.Once);
		}

		[Test]
		public async Task PushMessage_should_not_rewrite_a_marker_when_the_negative_lookup_stored_no()
		{
			_novu.Setup(x => x.DispatchUserSubscriberExists(UserId, Code)).ReturnsAsync(false);

			await _pushService.PushMessage(Message(), UserId);

			_cache.Verify(x => x.SetStringAsync(MarkerKey, It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
		}

		[Test]
		public async Task PushMessage_should_take_novus_no_when_the_cache_cannot_store_it()
		{
			_novu.Setup(x => x.DispatchUserSubscriberExists(UserId, Code)).ReturnsAsync(false);
			_cache.Setup(x => x.GetOrAddStringAsync(MarkerKey, "0", PushService.NoDispatchAppMarkerLength)).ReturnsAsync((string)null);

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendDispatchUserMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task PushMessage_should_skip_the_dispatch_app_when_neither_the_cache_nor_novu_can_be_read()
		{
			_cache.Setup(x => x.TryGetStringAsync(MarkerKey)).ReturnsAsync((false, (string)null));
			_novu.Setup(x => x.DispatchUserSubscriberExists(UserId, Code)).ReturnsAsync((bool?)null);

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendDispatchUserMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_cache.Verify(x => x.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
		}

		[Test]
		public async Task PushMessage_should_still_reach_the_dispatch_app_when_the_responder_send_throws()
		{
			GivenMarker("1");
			_novu.Setup(x => x.SendUserMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
				.ThrowsAsync(new InvalidOperationException("Novu unavailable"));

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendDispatchUserMessage("Title", "Body", UserId, Code, "M42", It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task PushMessage_should_reach_neither_app_when_message_pushes_are_off()
		{
			GivenMarker("1");
			_profile.SendMessagePush = false;

			await _pushService.PushMessage(Message(), UserId);

			_novu.Verify(x => x.SendUserMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.SendDispatchUserMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[TestCase(false)]
		[TestCase(true)]
		public async Task PushChatMessage_should_also_reach_the_dispatch_app_of_a_marked_user(bool includeIncidentCommandApp)
		{
			GivenMarker("1");

			await _pushService.PushChatMessage(Message(), UserId, "t:channel-1", 3, includeIncidentCommandApp);

			_novu.Verify(x => x.SendUserChatMessage("Title", "Body", UserId, Code, "t:channel-1", It.IsAny<string>(), 3), Times.Once);
			_novu.Verify(x => x.SendDispatchUserChatMessage("Title", "Body", UserId, Code, "t:channel-1", It.IsAny<string>(), 3), Times.Once);
		}

		[Test]
		public async Task PushChatMessage_should_not_reach_the_dispatch_subscriber_of_someone_without_the_dispatch_app()
		{
			GivenMarker("0");

			await _pushService.PushChatMessage(Message(), UserId, "g:channel-2", 1, false);

			_novu.Verify(x => x.SendDispatchUserChatMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		[NonParallelizable]
		public async Task PushCall_should_never_reach_the_dispatch_app_which_is_where_calls_are_made()
		{
			GivenMarker("1");
			var doNotBroadcast = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;

			try
			{
				await _pushService.PushCall(new StandardPushCall { CallId = 7, Title = "Fire", SubTitle = "Main St", DepartmentCode = Code, DepartmentId = DepartmentId }, UserId);
			}
			finally
			{
				Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = doNotBroadcast;
			}

			_novu.Verify(x => x.SendUserDispatch(It.IsAny<string>(), It.IsAny<string>(), UserId, Code, "C7", It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<string>()), Times.Once);
			_novu.Verify(x => x.SendDispatchUserMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.SendDispatchUserChatMessage(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
			_novu.Verify(x => x.SendDispatchUserDeskPush(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.DispatchUserSubscriberExists(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[TestCase("RCA:15")]
		[TestCase("PQ:9")]
		public async Task PushNotification_should_also_reach_the_dispatch_app_with_a_dispatcher_notice(string eventCode)
		{
			GivenMarker("1");
			_profile.SendNotificationPush = true;

			var delivered = await _pushService.PushNotification(Notice(eventCode), UserId);

			delivered.Should().BeFalse("neither the Responder nor the Dispatch send was accepted by the mock");
			_novu.Verify(x => x.SendUserNotification("Title", "Body", UserId, Code, eventCode, It.IsAny<string>()), Times.Once);
			_novu.Verify(x => x.SendDispatchUserNotification("Title", "Body", UserId, Code, eventCode, It.IsAny<string>()), Times.Once);
		}

		[TestCase("RCA:15")]
		[TestCase("PQ:9")]
		public async Task PushNotification_should_report_a_dispatcher_notice_delivered_when_only_the_dispatch_app_accepted_it(string eventCode)
		{
			// A recurring-call alert gives its claim back on false, so a later pass would send the Dispatch app the same notice again.
			GivenMarker("1");
			_profile.SendNotificationPush = true;
			_novu.Setup(x => x.SendUserNotification("Title", "Body", UserId, Code, eventCode, It.IsAny<string>())).ReturnsAsync(false);
			_novu.Setup(x => x.SendDispatchUserNotification("Title", "Body", UserId, Code, eventCode, It.IsAny<string>())).ReturnsAsync(true);

			(await _pushService.PushNotification(Notice(eventCode), UserId)).Should().BeTrue();
		}

		[Test]
		public async Task PushNotification_should_report_a_dispatcher_notice_delivered_when_only_the_responder_app_accepted_it()
		{
			GivenMarker("0");
			_profile.SendNotificationPush = true;
			_novu.Setup(x => x.SendUserNotification("Title", "Body", UserId, Code, "RCA:15", It.IsAny<string>())).ReturnsAsync(true);

			(await _pushService.PushNotification(Notice("RCA:15"), UserId)).Should().BeTrue();
		}

		[Test]
		public async Task PushNotification_should_report_a_dispatcher_notice_undelivered_when_the_dispatch_send_throws_and_the_responder_send_failed()
		{
			GivenMarker("1");
			_profile.SendNotificationPush = true;
			_novu.Setup(x => x.SendUserNotification("Title", "Body", UserId, Code, "RCA:15", It.IsAny<string>())).ReturnsAsync(false);
			_novu.Setup(x => x.SendDispatchUserNotification("Title", "Body", UserId, Code, "RCA:15", It.IsAny<string>()))
				.ThrowsAsync(new InvalidOperationException("Novu unavailable"));

			(await _pushService.PushNotification(Notice("RCA:15"), UserId)).Should().BeFalse();
		}

		[Test]
		public async Task PushNotification_should_keep_an_ordinary_notification_to_the_responder_result()
		{
			GivenMarker("1");
			_profile.SendNotificationPush = true;
			_novu.Setup(x => x.SendUserNotification("Title", "Body", UserId, Code, "CT:token", It.IsAny<string>())).ReturnsAsync(false);
			_novu.Setup(x => x.SendDispatchUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
				.ReturnsAsync(true);

			(await _pushService.PushNotification(Notice("CT:token"), UserId)).Should().BeFalse();
		}

		[Test]
		public async Task PushNotification_should_reach_the_dispatch_app_with_a_message_its_sender_marked_for_it()
		{
			GivenMarker("1");
			_profile.SendNotificationPush = true;
			var advice = Notice("NC:77");
			advice.ToDispatchApp = true;

			await _pushService.PushNotification(advice, UserId);

			_novu.Verify(x => x.SendDispatchUserNotification("Title", "Body", UserId, Code, "NC:77", It.IsAny<string>()), Times.Once);
		}

		// A call-closed notice shares "NC:" with the AI destination advice but is a responder notice; so are ordinary
		// notifications and the communication test.
		[TestCase("NC:77")]
		[TestCase("N42")]
		[TestCase("CT:token")]
		[TestCase("NA:5")]
		public async Task PushNotification_should_keep_other_notifications_to_the_responder_app(string eventCode)
		{
			GivenMarker("1");
			_profile.SendNotificationPush = true;

			await _pushService.PushNotification(Notice(eventCode), UserId);

			_novu.Verify(x => x.SendUserNotification("Title", "Body", UserId, Code, eventCode, It.IsAny<string>()), Times.Once);
			_novu.Verify(x => x.SendDispatchUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task PushNotification_should_not_send_a_dispatcher_notice_to_someone_without_the_dispatch_app()
		{
			GivenMarker("0");
			_profile.SendNotificationPush = true;

			await _pushService.PushNotification(Notice("RCA:15"), UserId);

			_novu.Verify(x => x.SendDispatchUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task PushNotification_should_send_a_dispatcher_notice_to_neither_app_when_notification_pushes_are_off()
		{
			GivenMarker("1");
			_profile.SendNotificationPush = false;

			await _pushService.PushNotification(Notice("RCA:15"), UserId);

			_novu.Verify(x => x.SendUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.SendDispatchUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public void Dispatcher_notice_codes_should_be_the_ones_their_senders_use()
		{
			RecurringCallsService.AlertEventCodePrefix.Should().Be("RCA:");
			DispatchCaseReviewNotifier.EventCode(9).Should().Be("PQ:9");
			PushService.IsDispatcherNotice(new StandardPushMessage(), DispatchCaseReviewNotifier.EventCode(9)).Should().BeTrue();
			PushService.IsDispatcherNotice(new StandardPushMessage(), RecurringCallsService.AlertEventCodePrefix + "15").Should().BeTrue();
			PushService.IsDispatcherNotice(new StandardPushMessage(), CommunicationService.CallClosedEventCode(77)).Should().BeFalse();
		}

		private static StandardPushMessage Notice(string eventCode) =>
			new StandardPushMessage { Title = "Title", SubTitle = "Body", DepartmentCode = Code, DepartmentId = DepartmentId, Id = eventCode };

		private static StandardPushMessage Message() =>
			new StandardPushMessage { Title = "Title", SubTitle = "Body", DepartmentCode = Code, DepartmentId = DepartmentId, MessageId = 42 };

		[TestCase("Dispatch", PushService.UserPushApp.Dispatch)]
		[TestCase("dispatch", PushService.UserPushApp.Dispatch)]
		[TestCase("IC", PushService.UserPushApp.IncidentCommand)]
		[TestCase("ic", PushService.UserPushApp.IncidentCommand)]
		[TestCase(null, PushService.UserPushApp.Responder)]
		[TestCase("", PushService.UserPushApp.Responder)]
		[TestCase("Responder", PushService.UserPushApp.Responder)]
		[TestCase("Unknown", PushService.UserPushApp.Responder)]
		public void AppFor_should_read_the_source_case_insensitively(string source, PushService.UserPushApp expected)
		{
			PushService.AppFor(source).Should().Be(expected);
		}

		[Test]
		public async Task Register_ios_from_dispatch_should_write_the_dispatch_subscriber_and_never_the_user_one()
		{
			var result = await _pushService.Register(PushUri(Platforms.iOS, "Dispatch"));

			result.Should().BeTrue();
			_novu.Verify(x => x.CreateDispatchUserSubscriber(UserId, Code, DepartmentId, "dana@example.com", "Dana", "Desk"), Times.Once);
			_novu.Verify(x => x.UpdateDispatchUserSubscriberApns(UserId, Code, Token), Times.Once);
			VerifyNothingWrittenToTheUserSubscriber();
		}

		[Test]
		public async Task Register_android_from_dispatch_should_write_the_dispatch_subscriber_and_never_the_user_one()
		{
			var result = await _pushService.Register(PushUri(Platforms.Android, "Dispatch"));

			result.Should().BeTrue();
			_novu.Verify(x => x.UpdateDispatchUserSubscriberFcm(UserId, Code, Token), Times.Once);
			_novu.Verify(x => x.UpdateDispatchUserSubscriberApns(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			VerifyNothingWrittenToTheUserSubscriber();
		}

		[Test]
		public async Task Register_web_from_dispatch_should_add_the_token_to_the_dispatch_subscriber_and_never_the_user_one()
		{
			var result = await _pushService.Register(PushUri(Platforms.Web, "Dispatch"));

			result.Should().BeTrue();
			_novu.Verify(x => x.AddDispatchUserSubscriberWebPushToken(UserId, Code, Token), Times.Once);
			VerifyNothingWrittenToTheUserSubscriber();
		}

		[TestCase(Platforms.iOS)]
		[TestCase(Platforms.Android)]
		public async Task Register_native_from_dispatch_should_take_the_same_token_off_the_user_subscriber(Platforms platform)
		{
			await _pushService.Register(PushUri(platform, "Dispatch"));

			_novu.Verify(x => x.RemoveUserSubscriberNativeToken(UserId, Code, Token), Times.Once);
			_novu.Verify(x => x.RemoveUserSubscriberWebPushToken(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task Register_web_from_dispatch_should_take_the_same_token_off_the_user_web_channel()
		{
			await _pushService.Register(PushUri(Platforms.Web, "Dispatch"));

			_novu.Verify(x => x.RemoveUserSubscriberWebPushToken(UserId, Code, Token), Times.Once);
			_novu.Verify(x => x.RemoveUserSubscriberNativeToken(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task Register_from_dispatch_should_take_the_token_off_the_user_subscriber_even_when_the_dispatch_write_fails()
		{
			_novu.Setup(x => x.UpdateDispatchUserSubscriberApns(UserId, Code, Token)).ReturnsAsync(false);

			var result = await _pushService.Register(PushUri(Platforms.iOS, "Dispatch"));

			result.Should().BeFalse();
			_novu.Verify(x => x.RemoveUserSubscriberNativeToken(UserId, Code, Token), Times.Once);
		}

		[Test]
		public async Task Register_from_dispatch_should_stand_when_the_user_subscriber_cleanup_fails()
		{
			_novu.Setup(x => x.RemoveUserSubscriberNativeToken(UserId, Code, Token)).ReturnsAsync(false);

			(await _pushService.Register(PushUri(Platforms.Android, "Dispatch"))).Should().BeTrue();
		}

		[Test]
		public async Task Register_from_dispatch_should_stand_when_the_user_subscriber_cleanup_throws()
		{
			_novu.Setup(x => x.RemoveUserSubscriberNativeToken(UserId, Code, Token)).ThrowsAsync(new InvalidOperationException("Novu unavailable"));

			(await _pushService.Register(PushUri(Platforms.iOS, "Dispatch"))).Should().BeTrue();
		}

		[Test]
		public async Task Register_without_a_source_should_keep_using_the_user_subscriber_for_older_dispatch_builds()
		{
			_novu.Setup(x => x.UpdateUserSubscriberApns(UserId, Code, Token)).ReturnsAsync(true);

			var result = await _pushService.Register(PushUri(Platforms.iOS, null));

			result.Should().BeTrue();
			_novu.Verify(x => x.UpdateUserSubscriberApns(UserId, Code, Token), Times.Once);
			_novu.Verify(x => x.CreateDispatchUserSubscriber(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.UpdateDispatchUserSubscriberApns(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.RemoveUserSubscriberNativeToken(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task Register_from_dispatch_should_refuse_an_unsupported_platform_without_touching_novu()
		{
			var result = await _pushService.Register(PushUri(Platforms.Windows8, "Dispatch"));

			result.Should().BeFalse();
			_novu.Verify(x => x.UpdateDispatchUserSubscriberApns(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.UpdateDispatchUserSubscriberFcm(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.RemoveUserSubscriberNativeToken(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task UnRegisterNativePush_from_dispatch_should_remove_the_token_from_the_dispatch_and_user_subscribers()
		{
			var result = await _pushService.UnRegisterNativePush(PushUri(Platforms.None, "Dispatch"));

			result.Should().BeTrue();
			_novu.Verify(x => x.RemoveDispatchUserSubscriberNativeToken(UserId, Code, Token), Times.Once);
			_novu.Verify(x => x.RemoveUserSubscriberNativeToken(UserId, Code, Token), Times.Once);
			_novu.Verify(x => x.RemoveICUserSubscriberNativeToken(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task UnRegisterNativePush_from_dispatch_should_fail_when_the_token_is_left_on_either_subscriber()
		{
			_novu.Setup(x => x.RemoveUserSubscriberNativeToken(UserId, Code, Token)).ReturnsAsync(false);

			(await _pushService.UnRegisterNativePush(PushUri(Platforms.None, "Dispatch"))).Should().BeFalse();
		}

		[Test]
		public async Task UnRegisterWebPush_from_dispatch_should_remove_the_token_from_the_dispatch_and_user_web_channels()
		{
			var result = await _pushService.UnRegisterWebPush(PushUri(Platforms.Web, "Dispatch"));

			result.Should().BeTrue();
			_novu.Verify(x => x.RemoveDispatchUserSubscriberWebPushToken(UserId, Code, Token), Times.Once);
			_novu.Verify(x => x.RemoveUserSubscriberWebPushToken(UserId, Code, Token), Times.Once);
		}

		[Test]
		public async Task UnRegisterWebPush_from_dispatch_should_fail_when_the_dispatch_channel_keeps_the_token()
		{
			_novu.Setup(x => x.RemoveDispatchUserSubscriberWebPushToken(UserId, Code, Token)).ReturnsAsync(false);

			(await _pushService.UnRegisterWebPush(PushUri(Platforms.Web, "Dispatch"))).Should().BeFalse();
		}

		private void VerifyNothingWrittenToTheUserSubscriber()
		{
			_novu.Verify(x => x.CreateUserSubscriber(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.UpdateUserSubscriberApns(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.UpdateUserSubscriberFcm(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_novu.Verify(x => x.AddUserSubscriberWebPushToken(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		private static PushUri PushUri(Platforms platform, string source)
		{
			return new PushUri
			{
				UserId = UserId,
				DepartmentId = DepartmentId,
				PlatformType = (int)platform,
				PushLocation = Code,
				DeviceId = Token,
				Source = source
			};
		}
	}
}
