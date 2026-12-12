using System;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Twilio.TwiML;
using Twilio.TwiML.Voice;

namespace Resgrid.Web.Services.Twilio
{
	public static class PrivateDeskVoiceTwiml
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

		internal static VoiceResponse DialFallback(string destination, string inboundNumber, string itemId = null, string recovery = null,
			bool tryCentralOnFailure = false)
		{
			var response = new VoiceResponse();
			var dial = new Dial(
				action: CallbackUrl(DispatcherVoiceRoutes.PrivateFallbackComplete, itemId, recovery, tryCentralOnFailure),
				method: "POST", callerId: inboundNumber, timeout: 25, answerOnBridge: true);
			dial.Number(destination);
			response.Append(dial);
			return response;
		}

		/// <summary>
		/// Self-contained dial for independent ingress fallback: avoids posting Dial action callbacks back to the
		/// failed primary API origin, and plays the reviewed unavailable audio before hanging up if unanswered.
		/// </summary>
		public static VoiceResponse DialIngressFallback(string destination, string inboundNumber)
		{
			var response = new VoiceResponse();
			var dial = new Dial(callerId: inboundNumber, timeout: 25, answerOnBridge: true);
			dial.Number(destination);
			response.Append(dial);
			if (ReviewedAudio(IntakeConfig.PrivateDeskUnavailableAudioUrl) is { } audio)
				response.Play(audio);
			response.Hangup();
			return response;
		}

		internal static async Task<VoiceResponse> DialSiteOrCentralAsync(PrivateDispatchSiteRoute site, string central, string inbound,
			IDepartmentPhoneNumbersService privateNumbers, string itemId = null, string recovery = null)
		{
			var alternate = site?.StaffedNumber;
			if (alternate != central && await CanDialStaffedNumberAsync(alternate, inbound, privateNumbers))
				return DialFallback(alternate, inbound, itemId, recovery, tryCentralOnFailure: true);

			return DialFallback(central, inbound, itemId, recovery);
		}

		internal static async Task<bool> CanDialStaffedNumberAsync(string destination, string inbound, IDepartmentPhoneNumbersService privateNumbers)
		{
			if (string.IsNullOrEmpty(destination) || IntakeChannelAddresses.PhoneNumber(destination) != destination ||
				destination == inbound || destination == IntakeChannelAddresses.PhoneNumber(NumberProviderConfig.TwilioResgridNumber) || privateNumbers == null)
				return false;
			try
			{
				return await privateNumbers.GetByNumberAsync(destination) == null;
			}
			catch (Exception error)
			{
				Logging.LogException(error, "The staffed private voice alternate could not be verified.");
				return false;
			}
		}

		internal static Uri CallbackUrl(string action, string itemId, string recovery, bool tryCentralOnFailure = false) =>
			new(DispatcherVoiceRoutes.Url(action, itemId) + (recovery == null ? string.Empty : "&recovery=" + Uri.EscapeDataString(recovery)) +
				(tryCentralOnFailure ? "&tryCentral=true" : string.Empty));
	}
}
