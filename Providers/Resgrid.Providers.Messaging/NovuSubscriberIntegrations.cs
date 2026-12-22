using System;
using Resgrid.Config;

namespace Resgrid.Providers.Messaging
{
	/// <summary>The Novu integration identifiers a subscriber's push channels are written on.</summary>
	/// <param name="Fcm">Android (native FCM) tokens.</param>
	/// <param name="Apns">iOS (raw APNs) tokens.</param>
	/// <param name="WebFcm">Browser and desktop (Electron) FCM tokens.</param>
	public sealed record NovuPushIntegrations(string Fcm, string Apns, string WebFcm);

	/// <summary>
	/// Which Novu integrations each subscriber kind's device tokens belong on. An integration is bound to one app (its APNs
	/// topic is the app's bundle id; its FCM service account is the app's Firebase project), so a token written on another
	/// app's integration is refused by APNs/FCM at send time. Read at call time, so configuration changes apply at once.
	/// </summary>
	public static class NovuSubscriberIntegrations
	{
		public static NovuPushIntegrations For(NovuSubscriberKind kind)
		{
			switch (kind)
			{
				case NovuSubscriberKind.ICUser:
					return new NovuPushIntegrations(ChatConfig.NovuICFcmProviderId, ChatConfig.NovuICApnsProviderId, ChatConfig.NovuICWebFcmProviderId);
				case NovuSubscriberKind.Unit:
					return new NovuPushIntegrations(ChatConfig.NovuUnitFcmProviderId, ChatConfig.NovuUnitApnsProviderId, ChatConfig.NovuUnitWebFcmProviderId);
				case NovuSubscriberKind.DispatchUser:
					// The Dispatch app's own integrations, never the Responder app's: see ChatConfig.NovuDispatchApnsProviderId.
					return new NovuPushIntegrations(ChatConfig.NovuDispatchFcmProviderId, ChatConfig.NovuDispatchApnsProviderId, ChatConfig.NovuDispatchWebFcmProviderId);
				default:
					return new NovuPushIntegrations(ChatConfig.NovuResponderFcmProviderId, ChatConfig.NovuResponderApnsProviderId, ChatConfig.NovuResponderWebFcmProviderId);
			}
		}

		/// <summary>
		/// Whether an iOS registration's token is a raw APNs device token (hex, 32 bytes today, longer allowed) rather than a
		/// Firebase registration token, which always carries a ':' and base64url characters. FCM refuses a raw APNs token, so
		/// it can only be delivered through an APNs integration.
		/// </summary>
		public static bool IsRawApnsDeviceToken(string token)
		{
			if (string.IsNullOrWhiteSpace(token))
				return false;

			if (token.Length < 64 || token.Length > 200 || token.Length % 2 != 0)
				return false;

			foreach (var c in token)
			{
				if (!Uri.IsHexDigit(c))
					return false;
			}

			return true;
		}
	}
}
