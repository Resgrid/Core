using System;
using Resgrid.Config;
using Resgrid.Model;
using Twilio.TwiML;
using Twilio.TwiML.Voice;

namespace Resgrid.Web.Services.Twilio
{
	internal static class PrivateDeskVoiceTwiml
	{
		internal static Uri ReviewedAudio(string configuredUrl) =>
			Uri.TryCreate(configuredUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
			string.IsNullOrEmpty(uri.UserInfo) ? uri : null;

		internal static VoiceResponse Unavailable()
		{
			var response = new VoiceResponse();
			if (ReviewedAudio(IntakeConfig.PrivateDeskUnavailableAudioUrl) is { } audio)
				response.Play(audio);
			response.Hangup();
			return response;
		}

		internal static VoiceResponse CallbackSaved()
		{
			var response = new VoiceResponse();
			if (ReviewedAudio(IntakeConfig.PrivateDeskCallbackSavedAudioUrl) is { } audio)
				response.Play(audio);
			response.Hangup();
			return response;
		}

		internal static VoiceResponse DialFallback(string destination, string inboundNumber, string itemId = null)
		{
			var response = new VoiceResponse();
			var dial = new Dial(
				action: new Uri(DispatcherVoiceRoutes.Url(DispatcherVoiceRoutes.PrivateFallbackComplete, itemId)),
				method: "POST", callerId: inboundNumber, timeout: 25, answerOnBridge: true);
			dial.Number(destination);
			response.Append(dial);
			return response;
		}
	}
}
