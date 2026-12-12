using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Twilio.Clients;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace Resgrid.Providers.NumberProvider
{
	/// <summary>
	/// Intake SMS conversations (plan §8 D14/D15): texts the member of the public from the region's master Resgrid number
	/// (NumberProviderConfig.TwilioResgridNumber, already registered for A2P), never from the department's dedicated number (inbound-only,
	/// D5), and returns Twilio's MessageSid for the conversation's delivery log. The same outbound net as every other SMS path
	/// (<see cref="TextMessageProvider"/> + <see cref="ProtectedTextMessageProviderDecorator"/>): ADP envelopes scrubbed, non-allowlisted
	/// links stripped, GSM-normalized, length-capped.
	/// </summary>
	public class IntakeSmsProvider : IIntakeSmsProvider
	{
		private readonly Twilio.Http.SystemNetHttpClient _transport;
		private readonly IHostedDispatchUsage _usage;

		public IntakeSmsProvider(HttpClient client, IHostedDispatchUsage usage = null)
		{
			_transport = new Twilio.Http.SystemNetHttpClient(client);
			_usage = usage;
		}

		public async Task<int?> ReadCarrierSegmentsAsync(string accountSid, string messageSid, CancellationToken token)
		{
			if (string.IsNullOrWhiteSpace(accountSid) || accountSid != Config.NumberProviderConfig.TwilioAccountSid ||
				messageSid is not { Length: 34 } || !messageSid.StartsWith("SM", StringComparison.Ordinal))
				return null;
			try
			{
				var client = new TwilioRestClient(accountSid, Config.NumberProviderConfig.TwilioAuthToken, httpClient: _transport);
				var message = await MessageResource.FetchAsync(pathSid: messageSid, pathAccountSid: accountSid, client: client)
					.WaitAsync(TimeSpan.FromSeconds(2), token);
				return message?.Sid == messageSid && int.TryParse(message.NumSegments, out var units) && units > 0 ? units : null;
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
			{
				var reason = ex is Twilio.Exceptions.ApiException api ? $"Twilio error {api.Code}" : ex.GetType().Name;
				Logging.LogWarning($"{nameof(ReadCarrierSegmentsAsync)} failed ({reason}).");
				return null;
			}
		}

		public Task<IntakeSmsSendResult> SendAsync(string toNumber, string text, int departmentId, int maxLength, CancellationToken cancellationToken = default) =>
			SendCoreAsync(toNumber, text, departmentId, maxLength, false, null, cancellationToken);

		public Task<IntakeSmsSendResult> SendTrackedAsync(string toNumber, string text, int departmentId, int maxLength, Uri statusCallback, CancellationToken cancellationToken = default) =>
			SendCoreAsync(toNumber, text, departmentId, maxLength, false, statusCallback, cancellationToken);

		public Task<IntakeSmsSendResult> SendReviewedAsync(string toNumber, string expectedText, int departmentId, int maxLength, Uri statusCallback, CancellationToken cancellationToken = default) =>
			SendCoreAsync(toNumber, expectedText, departmentId, maxLength, true, statusCallback, cancellationToken);

		private async Task<IntakeSmsSendResult> SendCoreAsync(string toNumber, string text, int departmentId, int maxLength, bool reviewed, Uri statusCallback, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(toNumber) || string.IsNullOrWhiteSpace(text))
				return new IntakeSmsSendResult { Error = "NothingToSend" };
			if (string.IsNullOrWhiteSpace(Config.NumberProviderConfig.TwilioResgridNumber) || string.IsNullOrWhiteSpace(Config.NumberProviderConfig.TwilioAccountSid))
				return new IntakeSmsSendResult { Error = "MasterNumberNotConfigured" };

			var possibleSubmission = false;
			try
			{
				cancellationToken.ThrowIfCancellationRequested();
				var expected = text;
				if (ProtectedOutboundGuard.MightContainEnvelope(text))
				{
					text = ProtectedOutboundGuard.Scrub(text, out var scrubbed);
					if (scrubbed > 0)
						Logging.LogError($"ADP outbound net scrubbed {scrubbed} enveloped value(s) from an intake conversation SMS for department {departmentId}.");
				}

				text = SmsContentHelper.PrepareForSms(text, maxLength > 0 ? maxLength : Config.SystemBehaviorConfig.SmsMaxLength,
					(Config.SystemBehaviorConfig.SmsAllowedUrlDomains ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries));
				if (reviewed && !string.Equals(expected, text, StringComparison.Ordinal))
					return new IntakeSmsSendResult { Error = "ReviewedTextChanged" };
				if (string.IsNullOrWhiteSpace(text))
					return new IntakeSmsSendResult { Error = "NothingToSend" };

				var client = new TwilioRestClient(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken, httpClient: _transport);
				possibleSubmission = true;
				var message = await MessageResource.CreateAsync(
					from: new PhoneNumber(Config.NumberProviderConfig.TwilioResgridNumber),
					to: new PhoneNumber(toNumber),
					body: text, statusCallback: statusCallback, client: client);

				if (message == null)
					return new IntakeSmsSendResult { Error = "NoResponse", SubmissionUnconfirmed = true };
				if (_usage != null && !string.IsNullOrWhiteSpace(message.Sid))
				{
					try
					{
						await _usage.RecordAsync(departmentId, HostedDispatchUsageKind.OutboundSms, message.AccountSid + "/" + message.Sid,
							int.TryParse(message.NumSegments, out var segments) && segments > 0 ? segments : null);
					}
					catch (Exception ex)
					{
						Logging.LogWarning($"Private dispatch SMS usage could not be recorded ({ex.GetType().Name}).");
					}
				}

				var status = message.Status?.ToString();
				var failed = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "undelivered", StringComparison.OrdinalIgnoreCase);
				return new IntakeSmsSendResult
				{
					Success = !failed,
					WireText = text,
					ProviderMessageId = message.Sid,
					Error = failed ? $"Twilio {message.ErrorCode}" : null
				};
			}
			catch (Twilio.Exceptions.ApiException ex)
			{
				// 21610 = the texter replied STOP to the master number (carrier-level opt-out); 21211/21614 = not a textable number.
				// Input, not a system fault: logged quietly, recorded on the message row.
				Logging.LogInfo($"Twilio refused an intake conversation text for department {departmentId} (code {ex.Code}).");
				return new IntakeSmsSendResult { Error = $"Twilio {ex.Code}", SubmissionUnconfirmed = possibleSubmission && (ex.Status is < 400 or >= 500 or 408) };
			}
			catch (Exception ex)
			{
				if (reviewed)
					Logging.LogError($"Reviewed SMS submission for department {departmentId} could not be confirmed ({ex.GetType().Name}).");
				else
					Logging.LogException(ex, $"Intake conversation text for department {departmentId} failed.");
				return new IntakeSmsSendResult { Error = ex.GetType().Name, SubmissionUnconfirmed = possibleSubmission };
			}
		}
	}
}
