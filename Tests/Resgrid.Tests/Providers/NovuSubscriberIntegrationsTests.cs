using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Providers.Messaging;

namespace Resgrid.Tests.Providers
{
	/// <summary>
	/// A Novu integration sends for one app: its APNs topic is that app's bundle id, its FCM service account that app's
	/// Firebase project. The Dispatch app's tokens on the Responder integrations failed every iOS send with
	/// DeviceTokenNotForTopic, so the Dispatch subscriber must use its own integrations.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class NovuSubscriberIntegrationsTests
	{
		private string _dispatchFcm;
		private string _dispatchApns;
		private string _dispatchWebFcm;

		[SetUp]
		public void SetUp()
		{
			_dispatchFcm = ChatConfig.NovuDispatchFcmProviderId;
			_dispatchApns = ChatConfig.NovuDispatchApnsProviderId;
			_dispatchWebFcm = ChatConfig.NovuDispatchWebFcmProviderId;
		}

		[TearDown]
		public void TearDown()
		{
			ChatConfig.NovuDispatchFcmProviderId = _dispatchFcm;
			ChatConfig.NovuDispatchApnsProviderId = _dispatchApns;
			ChatConfig.NovuDispatchWebFcmProviderId = _dispatchWebFcm;
		}

		[Test]
		public void Dispatch_defaults_should_be_the_dispatch_apps_own_native_integrations()
		{
			ChatConfig.NovuDispatchApnsProviderId.Should().Be("dispatch-apns");
			ChatConfig.NovuDispatchFcmProviderId.Should().Be("dispatch-firebase-cloud-messaging");
			ChatConfig.NovuDispatchApnsProviderId.Should().NotBe(ChatConfig.NovuResponderApnsProviderId);
			ChatConfig.NovuDispatchFcmProviderId.Should().NotBe(ChatConfig.NovuResponderFcmProviderId);
		}

		[Test]
		public void DispatchUser_should_use_the_dispatch_integrations()
		{
			var integrations = NovuSubscriberIntegrations.For(NovuSubscriberKind.DispatchUser);

			integrations.Should().Be(new NovuPushIntegrations(ChatConfig.NovuDispatchFcmProviderId, ChatConfig.NovuDispatchApnsProviderId,
				ChatConfig.NovuDispatchWebFcmProviderId));
		}

		[Test]
		public void DispatchUser_should_follow_configuration_changes()
		{
			ChatConfig.NovuDispatchFcmProviderId = "fcm-x";
			ChatConfig.NovuDispatchApnsProviderId = "apns-x";
			ChatConfig.NovuDispatchWebFcmProviderId = "web-x";

			NovuSubscriberIntegrations.For(NovuSubscriberKind.DispatchUser).Should().Be(new NovuPushIntegrations("fcm-x", "apns-x", "web-x"));
		}

		[Test]
		public void Each_app_should_keep_its_own_integrations()
		{
			NovuSubscriberIntegrations.For(NovuSubscriberKind.User).Should().Be(new NovuPushIntegrations(
				ChatConfig.NovuResponderFcmProviderId, ChatConfig.NovuResponderApnsProviderId, ChatConfig.NovuResponderWebFcmProviderId));
			NovuSubscriberIntegrations.For(NovuSubscriberKind.ICUser).Should().Be(new NovuPushIntegrations(
				ChatConfig.NovuICFcmProviderId, ChatConfig.NovuICApnsProviderId, ChatConfig.NovuICWebFcmProviderId));
			NovuSubscriberIntegrations.For(NovuSubscriberKind.Unit).Should().Be(new NovuPushIntegrations(
				ChatConfig.NovuUnitFcmProviderId, ChatConfig.NovuUnitApnsProviderId, ChatConfig.NovuUnitWebFcmProviderId));
		}

		[Test]
		public void Dispatch_removal_should_cover_each_configured_channel_once()
		{
			var channels = NovuProvider.DispatchRemovalChannels(("fcm", "dispatch-fcm"), ("apns", "dispatch-apns"),
				("fcm", "responder-fcm"), ("apns", ""), ("fcm", "dispatch-fcm"), ("apns", null), ("apns", "  "));

			channels.Should().Equal(new[] { ("fcm", "dispatch-fcm"), ("apns", "dispatch-apns"), ("fcm", "responder-fcm") });
		}

		[Test]
		public void Dispatch_removal_should_keep_one_channel_when_dispatch_and_responder_share_an_integration()
		{
			NovuProvider.DispatchRemovalChannels(("fcm", "resgrid-web-fcm"), ("fcm", "resgrid-web-fcm"))
				.Should().Equal(new[] { ("fcm", "resgrid-web-fcm") });
		}
	}
}
