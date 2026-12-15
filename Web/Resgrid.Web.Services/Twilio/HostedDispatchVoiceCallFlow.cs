using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Twilio.TwiML;
using Twilio.TwiML.Voice;
using MediaStream = Twilio.TwiML.Voice.Stream;

namespace Resgrid.Web.Services.Twilio;

public sealed class HostedDispatchVoiceCallFlow(IHostedDispatchVoiceIntakeService voice, IDepartmentPhoneNumbersService numbers,
	IDispatcherInboundVoiceHandler dispatcher, IVoiceIntakeService voiceEntry, AzureDispatchSpeech speech, IEncryptionService encryption, IHostedCarrierRecordingService carrierRecording = null)
{
	internal const string ConsentRoute = "PrivateVoiceAssistanceConsent";
	internal const string ContinueRoute = "PrivateVoiceAssistanceContinue";
	internal const string MediaRoute = "PrivateVoiceAssistanceMedia";
	internal const string ReadbackRoute = "PrivateGuidedReadbackAudio";
	private const string ReadbackTicketPrefix = "resgrid-guided-readback-audio-v1|";

	internal static Uri MediaUrl => WebSocketUrl(MediaRoute);

	internal static Uri WebSocketUrl(string route)
	{
		if (!Uri.TryCreate(DispatcherVoiceRoutes.BaseUrl, UriKind.Absolute, out var endpoint) ||
			endpoint.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(endpoint.UserInfo) ||
			!string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
			return null;

		return new UriBuilder(endpoint) { Scheme = "wss", Path = endpoint.AbsolutePath.TrimEnd('/') + "/api/Twilio/" + route }.Uri;
	}

	public async Task<VoiceResponse> OfferAsync(DepartmentPhoneNumber number, string account, string callSid, string from,
		string language, CancellationToken token, PrivateDispatchSiteRoute site = null)
	{
		if (!HostedDispatchLanguageConfig.Enabled || !HostedDispatchAiLanguages.Allows(language) || MediaUrl == null)
			return null;

		try
		{
			var offer = await voice.OfferAsync(Leg(number, account, callSid, from), language, token,
				guidedMediaAvailable: !string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.DeepgramKey), site: site);
			if (offer == null || offer.Step == HostedVoiceStep.AwaitingLiveOverflow)
				return null;

			ValidateControls(offer.Profile);
			return Render(offer);
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogException(error, "Hosted voice assistance could not be offered. Continue to the dispatcher.");
			return null;
		}
	}

	internal async Task<VoiceResponse> OfferOverflowAsync(DispatcherQueueItem item, string to, string from, string account, CancellationToken token)
	{
		if (!HostedDispatchLanguageConfig.Enabled || account != NumberProviderConfig.TwilioAccountSid)
			return null;

		HostedVoiceIntakeReceipt offer = null;
		try
		{
			var number = await numbers.GetByNumberAsync(IntakeChannelAddresses.PhoneNumber(to));
			if (number?.DepartmentId != item.DepartmentId || number.PhoneNumber != item.TargetAddress ||
				number.Status != (int)DepartmentPhoneNumberStatuses.Active || !number.VoiceCapable)
				return null;
			var config = await dispatcher.GetPrivateRouteAsync(number, existingMenu: true);
			if (!IntakeConfig.PrivateDeskVoiceEnabled || config?.RoutePrivateNumberVoice != true || !config.Routes(DispatcherQueueItemKinds.Voice))
				return null;

			var mediaAvailable = HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled && MediaUrl != null &&
				!string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.DeepgramKey);
			offer = await voice.OfferOverflowAsync(Leg(number, account, item.ExternalReference, from), item.DispatcherQueueItemId, token,
				mediaAvailable);
			if (offer == null)
				return null;
			if (offer.Step != HostedVoiceStep.ProcessingNotice)
				return new VoiceResponse();
			ValidateControls(offer.Profile);
			return Render(offer);
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogException(error, "Guided overflow could not be offered. Continue to the staffed fallback.");
			if (offer != null)
			{
				try
				{
					using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
					await voice.StopAsync(offer with { Choice = "OverflowUnavailable" }, cleanup.Token);
				}
				catch (Exception stopError)
				{
					Logging.LogException(stopError, "Guided overflow could not record the staffed fallback.");
				}
			}
			return null;
		}
	}

	private static void ValidateControls(HostedVoiceProfile profile)
	{
		if (profile.UsesReadback)
			ReadbackControls(profile.Language);
		if (profile.Questions?.Any(question => question.Settings?.AllowUnknown == true) == true)
			UnknownOption(profile.Language);
		if (profile.Questions?.Any(question => question.Settings?.AllowSkip == true) == true)
			SkipOption(profile.Language);
	}

	internal async Task<string> NextAsync(string to, string from, string account, string callSid, string challenge, string digit,
		bool consent, CancellationToken token, int? siteDigit = null, string siteScope = null)
	{
		var number = await numbers.GetByNumberAsync(IntakeChannelAddresses.PhoneNumber(to));
		if (number?.Status != (int)DepartmentPhoneNumberStatuses.Active || !number.VoiceCapable ||
			account != NumberProviderConfig.TwilioAccountSid || number.PhoneNumber != IntakeChannelAddresses.PhoneNumber(to))
			return PrivateDeskVoiceTwiml.Unavailable().ToString();

		var leg = Leg(number, account, callSid, from);
		HostedVoiceIntakeReceipt saved = null;
		try
		{
			saved = await voice.ReadAsync(leg, token);
			if (saved != null && saved.Challenge == challenge)
			{
				if (consent)
				{
					var next = await voice.ConfirmAsync(leg, challenge, digit, token);
					if (next == null && (await voice.ReadAsync(leg, token)) is { } current && current.Challenge != challenge)
						return new VoiceResponse().ToString();
					if (next != null)
					{
						if (saved.Step == HostedVoiceStep.CarrierRecordingNotice && digit == "1" && carrierRecording != null)
							await carrierRecording.StartAsync(next, token);
						saved = next;
						if (saved.Step is not (HostedVoiceStep.LiveAssistanceReady or HostedVoiceStep.OriginalOnly))
							return Render(saved).ToString();
					}
				}
				else
				{
					if (saved.Step == HostedVoiceStep.PreparingReadback && digit != "0")
						return new VoiceResponse().ToString();
					if (saved.Step == HostedVoiceStep.ConfirmingAnswer && digit != "0")
						saved = await voice.ConfirmAnswerAsync(saved, digit, token) ?? saved;
					if (saved.Step == HostedVoiceStep.Ready && saved.Question?.UsesKeypad == true && digit != "0")
					{
						var answered = await voice.ChooseAsync(leg, challenge, digit, token);
						if (answered != null)
							saved = answered;
						else if (await voice.RetryKeypadAsync(leg, challenge, digit, token) is { } retry)
						{
							saved = retry;
							return Render(saved).ToString();
						}
					}
					else if (saved.Step == HostedVoiceStep.Ready && HostedVoiceOutcomes.ChoiceOutcome(saved.Question?.Settings, digit) is { } outcome &&
						await voice.ResolveQuestionAsync(saved, outcome, token))
						saved = await voice.ReadAsync(leg, token) ?? saved;
					if (saved.Step == HostedVoiceStep.ReadbackPending && digit != "0")
					{
						ReadbackControls(saved.Profile.Language);
						var prepared = await voice.BeginReadbackAsync(saved, token);
						if (prepared == null && (await voice.ReadAsync(leg, token))?.Step is HostedVoiceStep.PreparingReadback or HostedVoiceStep.ConfirmingAnswer)
							return new VoiceResponse().ToString();
						if (prepared != null)
						{
							saved = prepared.Receipt;
							var audio = await speech.SynthesizeAsync(prepared.Region, HostedDispatchLanguageConfig.AzureSpeechKey,
								saved.Profile.Language, prepared.Text, token, saved.Leg.DepartmentId, guidedReadback: true);
							var confirmation = await voice.SaveReadbackAsync(saved, audio, token);
							if (confirmation != null)
							{
								saved = confirmation;
								return Render(saved).ToString();
							}
						}
					}
					var next = digit == "0" ? null : await voice.AdvanceAsync(leg, challenge, token);
					if (next != null)
					{
						saved = next;
						return Render(saved).ToString();
					}
					if ((await voice.ReadAsync(leg, token)) is { } current && current.Challenge != challenge)
						return new VoiceResponse().ToString();
					if (digit == "0")
					{
						await voice.StopAsync(saved with { Choice = "OriginalOnly" }, token);
						saved = await voice.ReadAsync(leg, token) ?? saved;
					}
				}
			}
			else if (saved != null)
			{
				// An older carrier callback must not advance or interrupt a newer turn.
				return new VoiceResponse().ToString();
			}
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogException(error, "The hosted voice turn could not continue. Continue to the dispatcher.");
		}

		return await HumanRouteAsync(number, leg, saved, siteDigit, siteScope);
	}

	private async Task<string> HumanRouteAsync(DepartmentPhoneNumber number, HostedVoiceLeg leg, HostedVoiceIntakeReceipt saved, int? siteDigit, string siteScope)
	{
		int? callId = null;
		try
		{
			if (saved != null)
			{
				using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(4));
				if (!saved.IsLiveAssistanceReady && !await voice.CompleteGuidedAsync(saved, reconcile.Token) &&
					!await voice.StopAsync(saved, reconcile.Token) &&
					(await voice.ReadAsync(leg, reconcile.Token)) is { } current && current.Challenge != saved.Challenge)
					return new VoiceResponse().ToString();
				var stopped = await voice.ReadAsync(leg, reconcile.Token) ?? saved;
				callId = await voice.EnsureGuidedReportAsync(stopped, reconcile.Token);
			}
		}
		catch (Exception error)
		{
			Logging.LogException(error, "The original-only voice route could not reconcile the assisted intake evidence.");
		}

		var config = await dispatcher.GetPrivateRouteAsync(number, existingMenu: true);
		var fallback = config?.GetPrivateNumberVoiceFallback();
		if (fallback == null || fallback == leg.To || fallback == NumberProviderConfig.TwilioResgridNumber ||
			await numbers.GetByNumberAsync(fallback) != null)
			return PrivateDeskVoiceTwiml.Unavailable().ToString();

		// Public check: a member who pressed 8 on the member IVR to file a public report reached this flow through the public entry
		// check, and the member check would route them back to the member menu (Unavailable here). Number state, blocks and allowed
		// senders are still enforced.
		var screening = await voiceEntry.CheckPublicVoiceEntryAsync(number, leg.From, DateTime.UtcNow);
		if (screening?.Route != VoiceIntakeRoutes.PublicVoice)
			return PrivateDeskVoiceTwiml.Unavailable().ToString();

		if (!config.RoutePrivateNumberVoice || !IntakeConfig.PrivateDeskVoiceEnabled)
			return PrivateDeskVoiceTwiml.DialFallback(fallback, leg.To).ToString();
		// The carrier signs the action URL. If the evidence read failed, recover only the same still-configured site policy.
		var site = saved?.Site ?? (siteDigit.HasValue && siteScope is { Length: 64 }
			? config.GetPrivateNumberSiteRoutes().SingleOrDefault(route => route.Digit == siteDigit && SiteScope(route) == siteScope) : null);
		if (saved?.OverflowItemId is { } overflowItem)
			return (await PrivateDeskVoiceTwiml.DialSiteOrCentralAsync(site, fallback, leg.To, numbers, overflowItem)).ToString();

		return site == null
			? await dispatcher.HandlePrivateReportAsync(number, leg.From, leg.CallSid, fallback, saved?.Profile.Language, callId)
			: await dispatcher.HandlePrivateSiteAsync(number, leg.From, leg.CallSid, fallback, saved?.Profile.Language, site, callId);
	}

	private VoiceResponse Render(HostedVoiceIntakeReceipt receipt)
	{
		var response = new VoiceResponse();
		var consent = receipt.Step is HostedVoiceStep.ProcessingNotice or HostedVoiceStep.RecordingNotice or HostedVoiceStep.SpokenReplyNotice or HostedVoiceStep.CaptionsNotice or HostedVoiceStep.CarrierRecordingNotice;
		var siteQuery = receipt.Site == null ? string.Empty : $"&site={receipt.Site.Digit}&siteScope={SiteScope(receipt.Site)}";
		var action = new Uri($"{DispatcherVoiceRoutes.BaseUrl}/api/Twilio/{(consent ? ConsentRoute : ContinueRoute)}?challenge={receipt.Challenge}{siteQuery}");
		if (consent)
		{
			var notice = receipt.Step switch
			{
				HostedVoiceStep.ProcessingNotice => receipt.Profile.ProcessingNotice,
				HostedVoiceStep.RecordingNotice => receipt.Profile.RecordingNotice,
				HostedVoiceStep.CarrierRecordingNotice => receipt.CarrierRecordingNotice,
				HostedVoiceStep.CaptionsNotice => receipt.Profile.CaptionsNotice,
				_ => receipt.Profile.SpokenReplyNotice
			};
			// Play the whole reviewed disclosure before accepting a consent digit.
			response.Play(RequireAudio(notice?.AudioUrl, "consent notice"));
			response.Append(Prompt(action, 5, reportEmpty: true));
		}
		else if (receipt.Step == HostedVoiceStep.ConfirmingAnswer)
		{
			var ticket = new ReadbackTicket(receipt.Leg.DepartmentId, receipt.Leg.CallSid, receipt.Challenge);
			var sealedTicket = encryption.Encrypt(ReadbackTicketPrefix + JsonSerializer.Serialize(ticket));
			if (sealedTicket?.StartsWith("enc2:", StringComparison.Ordinal) != true)
				throw new InvalidOperationException("Guided read-back could not be protected.");
			var clip = new Uri($"{DispatcherVoiceRoutes.BaseUrl}/api/Twilio/{ReadbackRoute}?ticket={Uri.EscapeDataString(sealedTicket)}");
			var gather = Prompt(action, receipt.Question.ResponseSeconds, reportEmpty: true);
			gather.Play(clip);
			gather.Play(ReadbackControls(receipt.Profile.Language));
			AddGuidedOptions(gather, receipt);
			response.Append(gather);
		}
		else if (receipt.Question?.UsesKeypad == true)
		{
			var gather = Prompt(action, receipt.Question.ResponseSeconds, reportEmpty: true);
			gather.Play(RequireAudio(receipt.Question.AudioUrl, "question"));
			AddGuidedOptions(gather, receipt);
			response.Append(gather);
		}
		else if (receipt.Question != null)
		{
			var media = MediaUrl ?? throw new InvalidOperationException("The guided voice media endpoint is unavailable.");
			var audio = RequireAudio(receipt.Question.AudioUrl, "question");
			if (receipt.Question.Settings == null)
				response.Play(audio);
			else
			{
				// Let a caller use a control key while the speech question is playing. Silence starts the speech stream.
				var prompt = Prompt(action, 1, reportEmpty: false);
				AddGuidedOptions(prompt, receipt);
				prompt.Play(audio);
				response.Append(prompt);
			}
			var stream = new MediaStream(media.AbsoluteUri);
			stream.Parameter("department", receipt.Leg.DepartmentId.ToString(System.Globalization.CultureInfo.InvariantCulture));
			stream.Parameter("challenge", receipt.Challenge);
			var connect = new Connect(action, global::Twilio.Http.HttpMethod.Post);
			connect.Stream(stream);
			response.Append(connect);
		}

		response.Redirect(action, "POST");
		return response;
	}

	internal async Task<byte[]> ReadbackAudioAsync(string ticket, CancellationToken token)
	{
		if (ticket is not { Length: > 16 and <= 900 } || !ticket.StartsWith("enc2:", StringComparison.Ordinal))
			return null;
		ReadbackTicket request;
		try
		{
			var data = encryption.Decrypt(ticket);
			if (data?.StartsWith(ReadbackTicketPrefix, StringComparison.Ordinal) != true)
				return null;
			request = JsonSerializer.Deserialize<ReadbackTicket>(data[ReadbackTicketPrefix.Length..]);
		}
		catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or JsonException or FormatException)
		{
			return null;
		}
		if (request == null)
			return null;
		try
		{
			// The carrier continues to the signed confirmation callback even if the clip has become unavailable.
			return await voice.ReadReadbackAudioAsync(request.DepartmentId, request.CallSid, request.Challenge, token) ?? [255];
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogWarning("Guided read-back audio could not be served (" + error.GetType().Name + ").");
			return [255];
		}
	}

	private static Gather Prompt(Uri action, int seconds, bool reportEmpty) => new(input: [Gather.InputEnum.Dtmf],
		action: action, method: "POST", timeout: seconds, numDigits: 1) { ActionOnEmptyResult = reportEmpty };

	private static void AddGuidedOptions(Gather gather, HostedVoiceIntakeReceipt receipt)
	{
		var settings = receipt.Question.Settings;
		if (settings?.AllowUnknown == true)
			gather.Play(UnknownOption(receipt.Profile.Language));
		if (settings?.AllowSkip == true)
			gather.Play(SkipOption(receipt.Profile.Language));
	}

	private static Uri RequireAudio(string url, string prompt) => PrivateDeskVoiceTwiml.ReviewedAudio(url) ??
		throw new InvalidOperationException($"Reviewed audio for the guided voice {prompt} is unavailable.");

	private static Uri ReadbackControls(string language) => RequireAudio(language == "es"
		? HostedDispatchLanguageConfig.GuidedReadbackControlsEsAudioUrl : HostedDispatchLanguageConfig.GuidedReadbackControlsEnAudioUrl,
		"read-back controls");

	private static Uri UnknownOption(string language) => RequireAudio(language == "es"
		? HostedDispatchLanguageConfig.GuidedUnknownOptionEsAudioUrl : HostedDispatchLanguageConfig.GuidedUnknownOptionEnAudioUrl,
		"unknown option");

	private static Uri SkipOption(string language) => RequireAudio(language == "es"
		? HostedDispatchLanguageConfig.GuidedSkipOptionEsAudioUrl : HostedDispatchLanguageConfig.GuidedSkipOptionEnAudioUrl,
		"skip option");

	private sealed record ReadbackTicket(int DepartmentId, string CallSid, string Challenge);

	private static HostedVoiceLeg Leg(DepartmentPhoneNumber number, string account, string callSid, string from) =>
		new(number.DepartmentId, number.DepartmentPhoneNumberId, account, callSid, IntakeChannelAddresses.PhoneNumber(from), number.PhoneNumber);

	private static string SiteScope(PrivateDispatchSiteRoute site) => PrivateDispatchSiteRoute.MenuVersion(null, [site]);
}
