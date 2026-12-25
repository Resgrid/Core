using System;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Twilio;
using Twilio.Clients;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;
using Call = Resgrid.Model.Call;

namespace Resgrid.Providers.NumberProvider
{
	public class OutboundVoiceProvider : IOutboundVoiceProvider
	{
		/// <summary>
		/// False when Twilio refused the call for good (a bad number, say). Anything that may pass, no answer or a full queue,
		/// throws so that the caller can try again.
		/// </summary>
		private static async Task<bool> PlaceDispatchCallAsync(CreateCallOptions options)
		{
			try
			{
				var phoneCall = await CallResource.CreateAsync(options, TwilioClients.Paging());
				Resgrid.Model.AdminAssist.DispatchTraceTelemetry.ProviderResult(
					Resgrid.Model.AdminAssist.DispatchTraceProvider.Twilio, Resgrid.Model.AdminAssist.DispatchTraceChannel.Voice,
					phoneCall?.Sid, Resgrid.Model.AdminAssist.DispatchProviderOutcome.CreationStatus(phoneCall?.Status?.ToString()));
				return true;
			}
			catch (Twilio.Exceptions.ApiException ex) when (ex.Status >= 400 && ex.Status < 500 && ex.Status != 408 && ex.Status != 429)
			{
				Resgrid.Framework.Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> CommunicateCallAsync(string phoneNumber, UserProfile profile, Call call)
		{
			if (profile == null)
				return false;

			if (!profile.VoiceForCall)
				return false;

			string number = phoneNumber;

			if (String.IsNullOrWhiteSpace(number) || NumberHelper.IsNexmoNumber(number))
				number = Config.NumberProviderConfig.TwilioResgridNumber;

			if (number.Length == 11 && number[0] != Char.Parse("1"))
				number = "+" + number;

			// Each number is dialled only once its owner has verified it, whatever the caller checked: when the mobile number
			// cannot be used the home branch below may still dial, and it must not reach a number nobody has verified.
			if (profile.VoiceCallMobile && profile.MobileNumberVerified.IsPhoneNumberAllowedForSending())
			{
				if (!String.IsNullOrWhiteSpace(profile.GetPhoneNumber()))
				{
					var options = new CreateCallOptions(new PhoneNumber(profile.GetPhoneNumber()), new PhoneNumber(number));
					options.Url = new Uri(string.Format(Config.NumberProviderConfig.TwilioVoiceCallApiUrl, profile.UserId, call.CallId));
					options.Method = "GET";
					// No machine detection: nothing consumes AnsweredBy (no AMD status
					// callback endpoint exists, IfMachine handling was never enabled), so
					// AMD would only add Twilio's per-call detection fee — and, in its
					// synchronous form, a multi-second answer delay. The webhook fires the
					// moment the call is answered and dispatch playback starts immediately;
					// a voicemail simply records the dispatch prompt.

					return await PlaceDispatchCallAsync(options);
				}
			}

			if (profile.VoiceCallHome && profile.HomeNumberVerified.IsPhoneNumberAllowedForSending())
			{
				if (!String.IsNullOrWhiteSpace(profile.GetHomePhoneNumber()))
				{
					var options = new CreateCallOptions(new PhoneNumber(profile.GetHomePhoneNumber()), new PhoneNumber(number));
					options.Url = new Uri(string.Format(Config.NumberProviderConfig.TwilioVoiceCallApiUrl, profile.UserId, call.CallId));
					options.Method = "GET";
					// No machine detection — see the mobile branch above.

					return await PlaceDispatchCallAsync(options);
				}
			}

			return false;
		}

		public async Task<bool> SendVoiceVerificationCallAsync(string phoneNumber, string userId, int contactType)
		{
			if (string.IsNullOrWhiteSpace(phoneNumber) || string.IsNullOrWhiteSpace(userId))
				return false;

			try
			{
				TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);

				string fromNumber = Config.NumberProviderConfig.TwilioResgridNumber;
				if (string.IsNullOrWhiteSpace(fromNumber))
					return false;

				var options = new CreateCallOptions(new PhoneNumber(phoneNumber), new PhoneNumber(fromNumber));
				options.Url = new Uri(string.Format(Config.NumberProviderConfig.TwilioVoiceVerificationApiUrl, userId, contactType));
				options.Method = "GET";

				var phoneCall = await CallResource.CreateAsync(options);
				return phoneCall != null;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> SendCommunicationTestCallAsync(string phoneNumber, string responseToken)
		{
			if (string.IsNullOrWhiteSpace(phoneNumber) || string.IsNullOrWhiteSpace(responseToken))
				return false;

			try
			{
				TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);

				string fromNumber = Config.NumberProviderConfig.TwilioResgridNumber;
				if (string.IsNullOrWhiteSpace(fromNumber))
					return false;

				var options = new CreateCallOptions(new PhoneNumber(phoneNumber), new PhoneNumber(fromNumber));
				options.Url = new Uri(string.Format(Config.NumberProviderConfig.TwilioCommunicationTestApiUrl, responseToken));
				options.Method = "GET";

				var phoneCall = await CallResource.CreateAsync(options);
				return phoneCall != null;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
				return false;
			}
		}

		public Task<bool> SendShiftOfferCallAsync(string phoneNumber, string token) =>
			SendTokenCallAsync(phoneNumber, token, Config.NumberProviderConfig.TwilioShiftOfferCallApiUrl);

		public Task<bool> SendRecallCallAsync(string phoneNumber, string token) =>
			SendTokenCallAsync(phoneNumber, token, Config.NumberProviderConfig.TwilioRecallCallApiUrl);

		/// <summary>Places a call whose TwiML comes from <paramref name="urlFormat"/> with the (URL-escaped) token as its only argument.</summary>
		private static async Task<bool> SendTokenCallAsync(string phoneNumber, string token, string urlFormat)
		{
			if (string.IsNullOrWhiteSpace(phoneNumber) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(urlFormat))
				return false;

			try
			{
				TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);

				string fromNumber = Config.NumberProviderConfig.TwilioResgridNumber;
				if (string.IsNullOrWhiteSpace(fromNumber))
					return false;

				var options = new CreateCallOptions(new PhoneNumber(phoneNumber), new PhoneNumber(fromNumber));
				options.Url = new Uri(string.Format(urlFormat, Uri.EscapeDataString(token)));
				options.Method = "GET";

				var phoneCall = await CallResource.CreateAsync(options);
				return phoneCall != null;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
				return false;
			}
		}
	}
}
