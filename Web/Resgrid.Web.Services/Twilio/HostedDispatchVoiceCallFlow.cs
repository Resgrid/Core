using System;
using System.Collections.Generic;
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
	IDispatcherInboundVoiceHandler dispatcher, IVoiceIntakeService voiceEntry, AzureDispatchSpeech speech, IEncryptionService encryption)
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
			return offer == null ? null : Render(offer);
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogException(error, "Hosted voice assistance could not be offered. Continue to the dispatcher.");
			return null;
		}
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
						if (next.Step is HostedVoiceStep.LiveAssistanceReady or HostedVoiceStep.OriginalOnly)
							saved = next;
						else
							return Render(next).ToString();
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
							return Render(retry).ToString();
					}
					else if (saved.Step == HostedVoiceStep.Ready && HostedVoiceOutcomes.ChoiceOutcome(saved.Question?.Settings, digit) is { } outcome &&
						await voice.ResolveQuestionAsync(saved, outcome, token))
						saved = await voice.ReadAsync(leg, token) ?? saved;
					if (saved.Step == HostedVoiceStep.ReadbackPending && digit != "0")
					{
						var prepared = await voice.BeginReadbackAsync(saved, token);
						if (prepared == null && (await voice.ReadAsync(leg, token))?.Step is HostedVoiceStep.PreparingReadback or HostedVoiceStep.ConfirmingAnswer)
							return new VoiceResponse().ToString();
						if (prepared != null)
						{
							var audio = await speech.SynthesizeAsync(prepared.Region, HostedDispatchLanguageConfig.AzureSpeechKey,
								saved.Profile.Language, prepared.Text, token, saved.Leg.DepartmentId);
							var confirmation = await voice.SaveReadbackAsync(prepared.Receipt, audio, token);
							if (confirmation != null)
								return Render(confirmation).ToString();
						}
					}
					var next = digit == "0" ? null : await voice.AdvanceAsync(leg, challenge, token);
					if (next != null)
						return Render(next).ToString();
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

		var screening = await voiceEntry.CheckVoiceEntryAsync(number, leg.From, DateTime.UtcNow);
		if (screening?.Route != VoiceIntakeRoutes.PublicVoice)
			return PrivateDeskVoiceTwiml.Unavailable().ToString();

		if (!config.RoutePrivateNumberVoice || !IntakeConfig.PrivateDeskVoiceEnabled)
			return PrivateDeskVoiceTwiml.DialFallback(fallback, leg.To).ToString();
		// The carrier signs the action URL. If the evidence read failed, recover only the same still-configured site policy.
		var site = saved?.Site ?? (siteDigit.HasValue && siteScope is { Length: 64 }
			? config.GetPrivateNumberSiteRoutes().SingleOrDefault(route => route.Digit == siteDigit && SiteScope(route) == siteScope) : null);
		return site == null
			? await dispatcher.HandlePrivateReportAsync(number, leg.From, leg.CallSid, fallback, saved?.Profile.Language, callId)
			: await dispatcher.HandlePrivateSiteAsync(number, leg.From, leg.CallSid, fallback, saved?.Profile.Language, site, callId);
	}

	private VoiceResponse Render(HostedVoiceIntakeReceipt receipt)
	{
		var response = new VoiceResponse();
		var consent = receipt.Step is HostedVoiceStep.ProcessingNotice or HostedVoiceStep.RecordingNotice or HostedVoiceStep.SpokenReplyNotice or HostedVoiceStep.CaptionsNotice;
		var siteQuery = receipt.Site == null ? string.Empty : $"&site={receipt.Site.Digit}&siteScope={SiteScope(receipt.Site)}";
		var action = new Uri($"{DispatcherVoiceRoutes.BaseUrl}/api/Twilio/{(consent ? ConsentRoute : ContinueRoute)}?challenge={receipt.Challenge}{siteQuery}");
		if (consent)
		{
			var notice = receipt.Step switch
			{
				HostedVoiceStep.ProcessingNotice => receipt.Profile.ProcessingNotice,
				HostedVoiceStep.RecordingNotice => receipt.Profile.RecordingNotice,
				HostedVoiceStep.CaptionsNotice => receipt.Profile.CaptionsNotice,
				_ => receipt.Profile.SpokenReplyNotice
			};
			var gather = new Gather(input: new List<Gather.InputEnum> { Gather.InputEnum.Dtmf }, action: action, method: "POST",
				timeout: 5, numDigits: 1) { ActionOnEmptyResult = true };
			var language = receipt.Profile.Language == "es" ? Say.LanguageEnum.EsUs : Say.LanguageEnum.EnUs;
			response.Say(notice.Text, language: language);
			gather.Say(receipt.Profile.Language == "es" ? "Marque su opción ahora." : "Make your selection now.",
				language: language);
			response.Append(gather);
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
			var spanish = receipt.Profile.Language == "es";
			gather.Say(spanish ? "Marca 1 para confirmar, 2 para corregir o 0 para hablar con un operador." :
				"Press 1 to confirm, 2 to correct, or 0 for a dispatcher.", language: Locale(receipt));
			AddGuidedOptions(gather, receipt);
			response.Append(gather);
		}
		else if (receipt.Question?.UsesKeypad == true)
		{
			var gather = Prompt(action, receipt.Question.ResponseSeconds, reportEmpty: true);
			gather.Play(new Uri(receipt.Question.AudioUrl));
			AddGuidedOptions(gather, receipt);
			response.Append(gather);
		}
		else if (MediaUrl is { } media && receipt.Question != null)
		{
			if (receipt.Question.Settings == null)
				response.Play(new Uri(receipt.Question.AudioUrl));
			else
			{
				// Let a caller use a control key while the speech question is playing. Silence starts the speech stream.
				var prompt = Prompt(action, 1, reportEmpty: false);
				AddGuidedOptions(prompt, receipt);
				prompt.Play(new Uri(receipt.Question.AudioUrl));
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

	private static Say.LanguageEnum Locale(HostedVoiceIntakeReceipt receipt) => receipt.Profile.Language == "es" ? Say.LanguageEnum.EsUs : Say.LanguageEnum.EnUs;

	private static void AddGuidedOptions(Gather gather, HostedVoiceIntakeReceipt receipt)
	{
		var settings = receipt.Question.Settings;
		var spanish = receipt.Profile.Language == "es";
		if (settings?.AllowUnknown == true)
			gather.Say(spanish ? "Si no sabes la respuesta, marca 8." : "If you don't know the answer, press 8.", language: Locale(receipt));
		if (settings?.AllowSkip == true)
			gather.Say(spanish ? "Para omitir esta pregunta, marca 9." : "To skip this question, press 9.", language: Locale(receipt));
	}

	private sealed record ReadbackTicket(int DepartmentId, string CallSid, string Challenge);

	private static HostedVoiceLeg Leg(DepartmentPhoneNumber number, string account, string callSid, string from) =>
		new(number.DepartmentId, number.DepartmentPhoneNumberId, account, callSid, IntakeChannelAddresses.PhoneNumber(from), number.PhoneNumber);

	private static string SiteScope(PrivateDispatchSiteRoute site) => PrivateDispatchSiteRoute.MenuVersion(null, [site]);
}
