using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Providers;
using Twilio.Clients;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace Resgrid.Providers.NumberProvider
{
	/// <summary>
	/// Twilio REST calls for the dispatcher desk voice flow (M0324, plan D8): ringing a dispatcher's phone to connect them to a held
	/// caller (or to call one back), redirecting a held caller, and ending a call. The TwiML for every leg is served by
	/// Web.Services <c>DispatcherVoiceController</c> (<see cref="Resgrid.Model.DispatcherVoiceRoutes"/>).
	/// </summary>
	public class DispatcherVoiceProvider : IDispatcherVoiceProvider
	{
		private static ITwilioRestClient CreateClient()
		{
			var accountSid = Config.NumberProviderConfig.TwilioAccountSid;
			var authToken = Config.NumberProviderConfig.TwilioAuthToken;
			if (string.IsNullOrWhiteSpace(accountSid) || string.IsNullOrWhiteSpace(authToken))
				return null;
			return new TwilioRestClient(accountSid, authToken);
		}

		public async Task<string> PlaceCallAsync(string to, string from, string twimlUrl, string statusCallbackUrl, int timeoutSeconds,
			CancellationToken cancellationToken = default)
		{
			var toNumber = ToE164(to);
			var fromNumber = ToE164(string.IsNullOrWhiteSpace(from) ? Config.NumberProviderConfig.TwilioResgridNumber : from);

			if (string.IsNullOrWhiteSpace(toNumber) || string.IsNullOrWhiteSpace(fromNumber) || !Uri.TryCreate(twimlUrl, UriKind.Absolute, out var twiml))
				return null;

			if (cancellationToken.IsCancellationRequested)
				return null;

			try
			{
				var client = CreateClient();
				if (client == null)
					return null;

				var options = new CreateCallOptions(new PhoneNumber(toNumber), new PhoneNumber(fromNumber))
				{
					Url = twiml,
					Method = "POST",
					Timeout = timeoutSeconds > 0 ? Math.Min(timeoutSeconds, 600) : (int?)null
				};

				// Status callbacks fire on completion (busy, no-answer, failed, canceled, completed), which is all the desk needs.
				if (Uri.TryCreate(statusCallbackUrl, UriKind.Absolute, out var statusCallback))
				{
					options.StatusCallback = statusCallback;
					options.StatusCallbackMethod = "POST";
				}

				var call = await CallResource.CreateAsync(options, client);
				return call?.Sid;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Dispatcher desk: the dispatcher's phone could not be called.");
				return null;
			}
		}

		public async Task<bool> RedirectCallAsync(string callSid, string twimlUrl, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(callSid) || !Uri.TryCreate(twimlUrl, UriKind.Absolute, out var twiml) || cancellationToken.IsCancellationRequested)
				return false;

			try
			{
				var client = CreateClient();
				if (client == null)
					return false;

				var call = await CallResource.UpdateAsync(new UpdateCallOptions(callSid) { Url = twiml, Method = "POST" }, client);
				return call != null;
			}
			catch (Exception ex)
			{
				// Most often the caller hung up a moment before: the call is no longer live.
				Resgrid.Framework.Logging.LogException(ex, $"Dispatcher desk: call {callSid} could not be redirected.");
				return false;
			}
		}

		public async Task<bool> EndCallAsync(string callSid, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(callSid) || cancellationToken.IsCancellationRequested)
				return false;

			try
			{
				var client = CreateClient();
				if (client == null)
					return false;

				var call = await CallResource.UpdateAsync(new UpdateCallOptions(callSid) { Status = CallResource.UpdateStatusEnum.Completed }, client);
				return call != null;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, $"Dispatcher desk: call {callSid} could not be ended.");
				return false;
			}
		}

		public async Task<bool> IsCallTerminalAsync(string callSid, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(callSid))
				return true;

			try
			{
				var client = CreateClient();
				if (client == null)
					return false;
				var call = await CallResource.FetchAsync(callSid, client: client).WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
				return call?.Status?.ToString() is "completed" or "busy" or "failed" or "no-answer" or "canceled";
			}
			catch (Twilio.Exceptions.ApiException error) when (error.Code == 20404)
			{
				return true;
			}
			catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				return false;
			}
		}

		public async Task<bool> IsConferenceParticipantAsync(string conferenceSid, string callSid, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(conferenceSid) || string.IsNullOrWhiteSpace(callSid) || cancellationToken.IsCancellationRequested)
				return false;

			try
			{
				var client = CreateClient();
				if (client == null)
					return false;
				var participant = await Twilio.Rest.Api.V2010.Account.Conference.ParticipantResource.FetchAsync(conferenceSid, callSid, client: client)
					.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
				return participant?.CallSid == callSid && participant.ConferenceSid == conferenceSid && participant.Hold != true && participant.Muted != true;
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				return false;
			}
		}

		public async Task<DispatcherAnnouncementSubmission> AnnounceToParticipantAsync(string conferenceSid, string callSid, string audioUrl, CancellationToken cancellationToken = default)
		{
			if (!Uri.TryCreate(audioUrl, UriKind.Absolute, out var audio) || audio.Scheme != Uri.UriSchemeHttps ||
				string.IsNullOrWhiteSpace(conferenceSid) || string.IsNullOrWhiteSpace(callSid) || cancellationToken.IsCancellationRequested)
				return DispatcherAnnouncementSubmission.NotSent;

			var possibleSubmission = false;
			try
			{
				var client = CreateClient();
				if (client == null)
					return DispatcherAnnouncementSubmission.NotSent;
				var request = new Twilio.Rest.Api.V2010.Account.Conference.UpdateParticipantOptions(conferenceSid, callSid)
				{
					AnnounceUrl = audio, AnnounceMethod = "POST"
				};
				if (cancellationToken.IsCancellationRequested)
					return DispatcherAnnouncementSubmission.NotSent;
				possibleSubmission = true;
				var participant = await Twilio.Rest.Api.V2010.Account.Conference.ParticipantResource.UpdateAsync(request, client)
					.WaitAsync(TimeSpan.FromSeconds(4), cancellationToken);
				return participant?.CallSid == callSid
					? DispatcherAnnouncementSubmission.Accepted : DispatcherAnnouncementSubmission.Unconfirmed;
			}
			catch (Twilio.Exceptions.ApiException error) when (error.Status is >= 400 and < 500 and not 408)
			{
				return DispatcherAnnouncementSubmission.NotSent;
			}
			catch (Exception error)
			{
				Resgrid.Framework.Logging.LogStructuredError(error, "{Operation} could not confirm the announcement for conference {ConferenceSid} and call {CallSid}.",
					nameof(AnnounceToParticipantAsync), conferenceSid, callSid);
				return possibleSubmission ? DispatcherAnnouncementSubmission.Unconfirmed : DispatcherAnnouncementSubmission.NotSent;
			}
		}

		public async Task<bool> StartInboundStreamAsync(string callSid, string url, int departmentId, string itemId, string challenge,
			CancellationToken cancellationToken = default)
		{
			if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "wss" || cancellationToken.IsCancellationRequested)
				return false;
			try
			{
				var client = CreateClient();
				if (client == null)
					return false;
				var request = new Twilio.Rest.Api.V2010.Account.Call.CreateStreamOptions(callSid, endpoint)
				{
					Parameter1Name = "department", Parameter1Value = departmentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
					Parameter2Name = "item", Parameter2Value = itemId,
					Parameter3Name = "challenge", Parameter3Value = challenge
				};
				var stream = await Twilio.Rest.Api.V2010.Account.Call.StreamResource.CreateAsync(request, client)
					.WaitAsync(TimeSpan.FromSeconds(4), cancellationToken);
				return stream?.CallSid == callSid;
			}
			catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				return false;
			}
		}

		public async Task<bool> DeleteQueueAsync(string queueSid, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(queueSid) || !queueSid.StartsWith("QU", StringComparison.Ordinal) || cancellationToken.IsCancellationRequested)
				return false;

			try
			{
				var client = CreateClient();
				if (client == null)
					return false;

				return await QueueResource.DeleteAsync(queueSid, client: client);
			}
			catch (Exception ex)
			{
				// A queue that still holds a caller (or is already gone) cannot be deleted; nothing to do.
				Resgrid.Framework.Logging.LogException(ex, $"Dispatcher desk: hold queue {queueSid} could not be deleted.");
				return false;
			}
		}

		/// <summary>Twilio wants E.164: "+15551234567" from digits with or without the plus.</summary>
		public static string ToE164(string number)
		{
			if (string.IsNullOrWhiteSpace(number))
				return null;

			var digits = new string(number.Where(char.IsDigit).ToArray());
			return digits.Length == 0 ? null : "+" + digits;
		}
	}
}
