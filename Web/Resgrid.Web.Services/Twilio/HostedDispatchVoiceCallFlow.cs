using System;
using System.Collections.Generic;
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
	IDispatcherInboundVoiceHandler dispatcher, IVoiceIntakeService voiceEntry, IIntakeService intake)
{
	internal const string ConsentRoute = "PrivateVoiceAssistanceConsent";
	internal const string ContinueRoute = "PrivateVoiceAssistanceContinue";
	internal const string MediaRoute = "PrivateVoiceAssistanceMedia";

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
		string language, CancellationToken token)
	{
		if (!HostedDispatchLanguageConfig.Enabled || !HostedDispatchAiLanguages.Allows(language) || MediaUrl == null)
			return null;

		try
		{
			var offer = await voice.OfferAsync(Leg(number, account, callSid, from), language, token,
				guidedMediaAvailable: !string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.DeepgramKey));
			return offer == null ? null : Render(offer);
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogException(error, "Hosted voice assistance could not be offered. Continue to the dispatcher.");
			return null;
		}
	}

	internal async Task<string> NextAsync(string to, string from, string account, string callSid, string challenge, string digit,
		bool consent, CancellationToken token)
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
					if (saved.Step == HostedVoiceStep.Ready && saved.Question?.UsesKeypad == true && digit != "0")
					{
						var answered = await voice.ChooseAsync(leg, challenge, digit, token);
						if (answered != null)
							saved = answered;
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

		return await HumanRouteAsync(number, leg, saved);
	}

	private async Task<string> HumanRouteAsync(DepartmentPhoneNumber number, HostedVoiceLeg leg, HostedVoiceIntakeReceipt saved)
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
				callId = await SubmitAsync(stopped, reconcile.Token);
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

		return config.RoutePrivateNumberVoice && IntakeConfig.PrivateDeskVoiceEnabled
			? await dispatcher.HandlePrivateReportAsync(number, leg.From, leg.CallSid, fallback, saved?.Profile.Language, callId)
			: PrivateDeskVoiceTwiml.DialFallback(fallback, leg.To).ToString();
	}

	internal async Task<int?> SubmitAsync(HostedVoiceIntakeReceipt saved, CancellationToken token)
	{
		if (saved.Answers is not { Length: > 0 } && !saved.HasCapturedAudio)
			return null;

		var report = await intake.ReceiveAsync(new IntakeEnvelope
		{
			ChannelType = IntakeChannelTypes.Voice,
			HostedVoiceDepartmentId = saved.Leg.DepartmentId,
			ChannelAddress = saved.Leg.To,
			Sender = saved.Leg.From,
			ProviderMessageId = saved.Leg.CallSid,
			Subject = "Private voice report",
			Body = "Private guided intake evidence is available to the assigned dispatcher.",
			ReceivedOnUtc = DateTime.UtcNow
		}, token);
		if (report?.DepartmentId != saved.Leg.DepartmentId || !report.CallId.HasValue)
			return null;
		try
		{
			await voice.LinkCallAsync(saved, report.CallId.Value, token);
		}
		catch (Exception error)
		{
			Logging.LogError(error, $"Guided evidence could not be linked to the saved call {report.CallId.Value}.");
		}
		return report.CallId;
	}

	private static VoiceResponse Render(HostedVoiceIntakeReceipt receipt)
	{
		var response = new VoiceResponse();
		var consent = receipt.Step is HostedVoiceStep.ProcessingNotice or HostedVoiceStep.RecordingNotice or HostedVoiceStep.SpokenReplyNotice or HostedVoiceStep.CaptionsNotice;
		var action = new Uri($"{DispatcherVoiceRoutes.BaseUrl}/api/Twilio/{(consent ? ConsentRoute : ContinueRoute)}?challenge={receipt.Challenge}");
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
		else if (receipt.Question?.UsesKeypad == true)
		{
			var gather = new Gather(input: new List<Gather.InputEnum> { Gather.InputEnum.Dtmf }, action: action, method: "POST",
				timeout: 7, numDigits: 1) { ActionOnEmptyResult = true };
			gather.Play(new Uri(receipt.Question.AudioUrl));
			response.Append(gather);
		}
		else if (MediaUrl is { } media && receipt.Question != null)
		{
			response.Play(new Uri(receipt.Question.AudioUrl));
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

	private static HostedVoiceLeg Leg(DepartmentPhoneNumber number, string account, string callSid, string from) =>
		new(number.DepartmentId, number.DepartmentPhoneNumberId, account, callSid, IntakeChannelAddresses.PhoneNumber(from), number.PhoneNumber);
}
