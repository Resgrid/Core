using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class HostedDispatchVoiceIntakeService(IHostedDispatchLanguageApprovalService approvals,
	IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption, IDispatcherPresenceService presence,
	IDispatcherRoutingService routing, IVoiceIntakeService existingVoiceIntake, IDepartmentPhoneNumbersService numbers,
	IHostedDispatchVoiceProfileService profileService, Lazy<ICallsService> calls, IIntakeChannelsRepository channels, TimeProvider clock,
	IDispatcherQueueItemsRepository items, IDispatchAccessService dispatchAccess, IVoiceIntakeSessionsRepository voiceStarts,
	Lazy<IIntakeService> intake, Lazy<IHostedCarrierRecordingService> carrierRecording = null)
	: IHostedDispatchVoiceIntakeService
{
	private const string EvidencePrefix = "resgrid-hosted-guided-voice-v1|";
	private const string LinkPrefix = "resgrid-guided-voice-call-link-v1|";
	private const string AccessPrefix = "resgrid-guided-voice-review-v1|";
	private const string VoiceKeyPrefix = "voice/";
	private static readonly JsonSerializerOptions ProfileJson = new(JsonSerializerDefaults.Web);

	public async Task<HostedVoiceIntakeReceipt> OfferAsync(HostedVoiceLeg leg, string language, CancellationToken cancellationToken,
		bool guidedMediaAvailable = true, PrivateDispatchSiteRoute site = null)
	{
		if (!Enabled || !ValidLeg(leg) || !HostedDispatchAiLanguages.Allows(language))
			return null;

		if (await ReadAsync(leg, cancellationToken) is { } previous)
		{
			if (previous.Step == HostedVoiceStep.AwaitingLiveOverflow)
				return previous;
			var waiting = previous.Step is HostedVoiceStep.ProcessingNotice or HostedVoiceStep.RecordingNotice
				or HostedVoiceStep.CaptionsNotice or HostedVoiceStep.SpokenReplyNotice or HostedVoiceStep.CarrierRecordingNotice;
			return waiting && previous.OverflowItemId == null && previous.Site == site && (!previous.Profile.HasGuidedQuestions || guidedMediaAvailable) &&
				await MayProcessAsync(previous, cancellationToken) ? previous : null;
		}
		if (HostedDispatchLanguageConfig.Draining)
			return null;

		var profiles = await profileService.ReadPublishedAsync(leg.DepartmentId, leg.NumberId, cancellationToken) ??
			JsonSerializer.Deserialize<HostedVoiceProfile[]>(HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson, ProfileJson);
		var package = HostedVoiceProfiles.Order((profiles ?? [])
			.Where(candidate => candidate?.DepartmentId == leg.DepartmentId && candidate.NumberId == leg.NumberId));
		if (!ValidPackage(package))
			return null;

		var now = clock.GetUtcNow();
		var profile = HostedVoiceProfiles.Select(package, language, site, now);
		if (!ValidProfile(profile) || profile.HasGuidedQuestions && !guidedMediaAvailable)
			return null;

		var grant = await GrantAsync(leg, profile, cancellationToken);
		if (grant == null)
			return null;

		var digest = HostedDispatchLanguageApprovalChallenge.Digest(package);
		var liveFirst = profile.Routing?.Mode == HostedVoiceRoutingMode.LiveFirst;
		if (grant.Qualification.PublishedProfileReference != digest ||
			!liveFirst && await DispatcherCanTakeAsync(leg, language, site) ||
			await routing.GetItemByExternalReferenceAsync(leg.CallSid) != null)
			return null;

		// The Desk can hold a live caller for up to ten minutes. Guided consent gets its own shorter deadline.
		var expires = now.AddMinutes(liveFirst ? 11 : 2);
		if (expires > grant.Qualification.ExpiresOnUtc)
			expires = grant.Qualification.ExpiresOnUtc;
		var carrierNotice = grant.Qualification.CarrierRecordingAllowed ? await CarrierNoticeAsync(leg, profile.Language) : null;
		var step = liveFirst ? HostedVoiceStep.AwaitingLiveOverflow : profile.HasGuidedQuestions ? HostedVoiceStep.ProcessingNotice :
			carrierNotice != null ? HostedVoiceStep.CarrierRecordingNotice : LivePurposes(grant, profile).HasFlag(HostedDispatchLanguagePurposes.LiveCaptions) ? HostedVoiceStep.CaptionsNotice : HostedVoiceStep.SpokenReplyNotice;
		var offer = new HostedVoiceIntakeReceipt(leg, 1, grant.Revision, digest, profile,
			step, Token(), profile.HasGuidedQuestions ? 0 : -1, expires, now, Answers: []) { Site = site, CarrierRecordingNotice = carrierNotice };
		return await AppendAsync(offer, true, cancellationToken) ? offer : null;
	}

	public async Task<HostedVoiceIntakeReceipt> OfferOverflowAsync(HostedVoiceLeg leg, string itemId, CancellationToken token,
		bool guidedMediaAvailable = true)
	{
		if (!HostedDispatchLanguageConfig.Enabled || string.IsNullOrWhiteSpace(itemId))
			return null;

		var saved = await ReadAsync(leg, token);
		var canStart = guidedMediaAvailable && !HostedDispatchLanguageConfig.Draining;
		if (saved?.OverflowItemId == itemId && saved.Step != HostedVoiceStep.OriginalOnly)
		{
			if (saved.Step != HostedVoiceStep.ProcessingNotice)
				return saved; // A delayed queue callback cannot interrupt the later guided turn.
			if (canStart && await MayProcessAsync(saved, token))
				return saved;

			await StopAsync(saved with { Choice = "OverflowUnavailable" }, token);
			return null;
		}
		if (saved?.Step != HostedVoiceStep.AwaitingLiveOverflow)
			return null;

		var released = saved with { OverflowItemId = itemId };
		if (!await DeskAllowsAssistanceAsync(released))
			return null;
		var grant = canStart ? await CheckAsync(released, token) : null;
		if (grant == null)
		{
			await StopAsync(saved with { Choice = "OverflowUnavailable" }, token);
			return null;
		}

		var expires = clock.GetUtcNow().AddMinutes(2);
		var notice = Next(released, HostedVoiceStep.ProcessingNotice) with
		{
			Challenge = Token(), ExpiresOnUtc = expires < grant.Qualification.ExpiresOnUtc ? expires : grant.Qualification.ExpiresOnUtc
		};
		if (await AppendAsync(notice, true, token))
			return notice;
		var latest = await ReadAsync(leg, token);
		if (latest?.OverflowItemId != itemId || latest.Step == HostedVoiceStep.OriginalOnly)
			return null;
		return latest.Step != HostedVoiceStep.ProcessingNotice || await MayProcessAsync(latest, token) ? latest : null;
	}

	public async Task<HostedVoiceIntakeReceipt> ReadAsync(HostedVoiceLeg leg, CancellationToken cancellationToken)
	{
		if (!ValidLeg(leg))
			return null;
		var saved = await ReadAsync(leg.DepartmentId, leg.CallSid, cancellationToken);
		if (saved?.Leg != leg)
			return null;
		return await ledger.ReadParticipantWithdrawalAsync(leg.DepartmentId, Key(leg.CallSid), cancellationToken) != null
			? saved with { Step = HostedVoiceStep.OriginalOnly, LiveCaptionsAllowed = false, SpokenRepliesAllowed = false }
			: saved;
	}

	public async Task<PrivateDispatchSiteRoute> ReadSiteAsync(int departmentId, string callSid, CancellationToken cancellationToken) =>
		departmentId > 0 && Sid(callSid, "CA") ? (await ReadAsync(departmentId, callSid, cancellationToken))?.Site : null;

	public async Task<HostedVoiceIntakeReceipt> ConfirmAsync(HostedVoiceLeg leg, string challenge, string digit, CancellationToken cancellationToken)
	{
		var saved = await ReadAsync(leg, cancellationToken);
		if (saved?.Challenge != challenge || saved?.Step is not (HostedVoiceStep.ProcessingNotice or HostedVoiceStep.RecordingNotice or
			HostedVoiceStep.SpokenReplyNotice or HostedVoiceStep.CaptionsNotice or HostedVoiceStep.CarrierRecordingNotice))
			return null;

		var accepted = digit == "1" || digit == "2" && saved.Step is HostedVoiceStep.SpokenReplyNotice or HostedVoiceStep.CaptionsNotice or HostedVoiceStep.CarrierRecordingNotice;
		var grant = accepted ? await CheckAsync(saved, cancellationToken) : null;
		if (grant == null)
		{
			await StopAsync(saved with { Choice = digit == "1" ? "Unavailable" : digit == "0" ? "OriginalOnly" : "NoConsent" }, cancellationToken);
			return null;
		}

		var live = LivePurposes(grant, saved.Profile);
		var canOfferSpeech = live.HasFlag(HostedDispatchLanguagePurposes.SpokenReplies);
		var canOfferCaptions = live.HasFlag(HostedDispatchLanguagePurposes.LiveCaptions);
		var speechAllowed = (saved.SpokenRepliesAllowed || saved.Step == HostedVoiceStep.SpokenReplyNotice && digit == "1") && canOfferSpeech;
		var captionsAllowed = (saved.LiveCaptionsAllowed || saved.Step == HostedVoiceStep.CaptionsNotice && digit == "1") && canOfferCaptions;
		var step = saved.Step switch
		{
			HostedVoiceStep.ProcessingNotice => HostedVoiceStep.RecordingNotice,
			HostedVoiceStep.RecordingNotice when saved.CarrierRecordingNotice != null => HostedVoiceStep.CarrierRecordingNotice,
			HostedVoiceStep.RecordingNotice or HostedVoiceStep.CarrierRecordingNotice when canOfferCaptions => HostedVoiceStep.CaptionsNotice,
			HostedVoiceStep.RecordingNotice or HostedVoiceStep.CarrierRecordingNotice when canOfferSpeech => HostedVoiceStep.SpokenReplyNotice,
			HostedVoiceStep.CaptionsNotice when canOfferSpeech => HostedVoiceStep.SpokenReplyNotice,
			_ when saved.Profile.HasGuidedQuestions => HostedVoiceStep.Ready,
			_ when speechAllowed || captionsAllowed => HostedVoiceStep.LiveAssistanceReady,
			_ => HostedVoiceStep.OriginalOnly
		};
		if (step == HostedVoiceStep.Ready && !await voiceStarts.TryReserveHostedStartAsync(leg.DepartmentId, leg.CallSid,
			clock.GetUtcNow().UtcDateTime, DedicatedNumberAddonConfig.MonthlyVoiceIntakeLimit, cancellationToken))
		{
			await StopAsync(saved with { Choice = "VoiceAllowanceUnavailable" }, cancellationToken);
			return null;
		}
		var next = Next(saved, step) with
		{
			Challenge = step is HostedVoiceStep.LiveAssistanceReady or HostedVoiceStep.OriginalOnly ? saved.Challenge : Token(),
			Choice = digit, SpokenRepliesAllowed = speechAllowed, LiveCaptionsAllowed = captionsAllowed,
			CarrierRecordingConsentRevision = saved.Step == HostedVoiceStep.CarrierRecordingNotice && digit == "1"
				? saved.Revision + 1 : saved.CarrierRecordingConsentRevision
		};
		return await AppendAsync(next, true, cancellationToken) ? next : null;
	}

	private async Task<HostedVoiceNotice> CarrierNoticeAsync(HostedVoiceLeg leg, string language)
	{
		if (!HostedDispatchLanguageConfig.CarrierRecordingEnabled || !HostedDispatchLanguageConfig.HasCarrierRecordingSchedule)
			return null;
		var asset = language == "es" ? HostedDispatchLanguageConfig.CarrierRecordingNoticeSpanishUrl :
			HostedDispatchLanguageConfig.CarrierRecordingNoticeEnglishUrl;
		if (!Uri.TryCreate(asset, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
			!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
			return null;
		var number = await numbers.GetByNumberAsync(leg.To);
		return number?.DepartmentId == leg.DepartmentId && number.DepartmentPhoneNumberId == leg.NumberId && VoiceIntakeRecording.IsEnabledFor(number)
			? new(HostedVoiceConsentCopy.CarrierRecording(language), asset) : null;
	}

	public async Task<HostedVoiceIntakeReceipt> ChooseAsync(HostedVoiceLeg leg, string challenge, string digit, CancellationToken cancellationToken)
	{
		var saved = await ReadAsync(leg, cancellationToken);
		if (saved?.Challenge != challenge || saved?.Step != HostedVoiceStep.Ready || saved.Question?.UsesKeypad != true)
			return null;

		var choice = Array.Find(saved.Question.Choices, option => option.Digit == digit);
		if (saved.Question.Settings is { } settings)
		{
			if (digit == "0")
				return null;
			var outcome = HostedVoiceOutcomes.ChoiceOutcome(settings, digit);
			if (outcome != null || choice == null)
				return await ResolveQuestionAsync(saved, outcome ?? (string.IsNullOrEmpty(digit) ? HostedVoiceOutcomes.TimedOut : HostedVoiceOutcomes.Invalid), cancellationToken)
					? await ReadAsync(leg, cancellationToken) : null;
			var grant = await CheckGrantIfLatestAsync(saved, cancellationToken);
			if (grant == null)
				return null;
			return await RecordAdvancedAnswerAsync(saved, digit, null, choice, cancellationToken, grant.Revision);
		}
		if (choice == null || await CheckGrantIfLatestAsync(saved, cancellationToken) is not { } keypadGrant)
			return null;

		var answer = new HostedVoiceAnswer(saved.Question.Key, saved.Question.Label, choice.Digit, null, choice.Label);
		var answered = Next(saved, HostedVoiceStep.Answered) with { Answers = [.. saved.Answers, answer], Choice = "KeypadAnswer" };
		return await SaveReportEvidenceAsync(saved, answered, true, cancellationToken, keypadGrant.Revision);
	}

	public async Task<HostedVoiceIntakeReceipt> AdvanceAsync(HostedVoiceLeg leg, string challenge, CancellationToken cancellationToken)
	{
		var saved = await ReadAsync(leg, cancellationToken);
		if (saved?.Challenge != challenge || saved?.Step is not (HostedVoiceStep.Answered or HostedVoiceStep.RetryQuestion) ||
			await CheckGrantIfLatestAsync(saved, cancellationToken) is not { } grant)
			return null;

		var retry = saved.Step == HostedVoiceStep.RetryQuestion;
		var turn = saved.Turn;
		if (!retry)
		{
			if (!CanCompleteTurn(saved))
				return null;
			turn = HostedVoiceBranches.Find(saved.Profile, HostedVoiceBranches.Destination(saved.Profile, saved.Turn, saved.Answers[^1]));
			if (turn <= saved.Turn)
				return null;
		}

		var next = Next(saved, HostedVoiceStep.Ready) with
		{
			Challenge = Token(), Turn = turn, Original = null, Audio = null, StreamSid = null, KeypadRetriesUsed = 0,
			RequestedKeyterms = null,
			QuestionRetriesUsed = retry ? saved.QuestionRetriesUsed : 0, Candidate = null, ReadbackAudio = null, ReadbackFetched = false
		};
		return await AppendAsync(next, true, cancellationToken, grantRevision: grant.Revision) ? next : null;
	}

	public async Task<HostedVoiceIntakeReceipt> RetryKeypadAsync(HostedVoiceLeg leg, string challenge, string digit, CancellationToken token)
	{
		var saved = await ReadAsync(leg, token);
		if (digit == "0" || saved?.Challenge != challenge || saved?.Step != HostedVoiceStep.Ready ||
			saved.Question is not { UsesKeypad: true, KeypadRetries: > 0 } question || saved.KeypadRetriesUsed >= question.KeypadRetries ||
			question.Choices.Any(choice => choice.Digit == digit) || await CheckGrantIfLatestAsync(saved, token) is not { } grant)
			return null;
		var next = Next(saved, HostedVoiceStep.Ready) with
		{
			Challenge = Token(), KeypadRetriesUsed = saved.KeypadRetriesUsed + 1, Choice = "KeypadRetry"
		};
		return await AppendAsync(next, true, token, grantRevision: grant.Revision) ? next : null;
	}

	public async Task<HostedVoiceStreamGrant> ClaimAsync(int departmentId, string accountSid, string callSid,
		string streamSid, string challenge, CancellationToken cancellationToken)
	{
		if (!HostedDispatchLanguageConfig.Enabled || !HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled ||
			departmentId <= 0 || !Sid(accountSid, "AC") || !Sid(callSid, "CA") ||
			!Sid(streamSid, "MZ") || challenge is not { Length: 32 })
			return null;

		var saved = await ReadAsync(departmentId, callSid, cancellationToken);
		if (saved?.Leg.AccountSid != accountSid || saved.Challenge != challenge || saved.Step != HostedVoiceStep.Ready || saved.Question?.UsesKeypad != false)
			return null;

		var grant = await CheckAsync(saved, cancellationToken);
		if (grant == null)
			return null;

		var sendKeyterms = grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.RecognitionKeywords);
		var claimed = Next(saved, HostedVoiceStep.Streaming) with
		{
			StreamSid = streamSid,
			RequestedKeyterms = sendKeyterms ? await profileService.EffectiveRecognitionTermsAsync(saved.Leg.DepartmentId, saved.Profile, saved.Site, saved.Question.Key, clock.GetUtcNow(), cancellationToken) ?? [] : []
		};
		return await AppendAsync(claimed, true, cancellationToken, grantRevision: grant.Revision)
			? new(claimed, grant.Qualification.DeepgramRegion, grant.Qualification.AzureTranslatorRegion, sendKeyterms, grant.Revision) : null;
	}

	public async Task<bool> MayProcessAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken) =>
		await CheckGrantIfLatestAsync(receipt, cancellationToken) != null;

	private async Task<HostedDispatchLanguageReceipt> CheckGrantIfLatestAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken)
	{
		var latest = await ReadAsync(receipt.Leg, cancellationToken);
		return latest?.Revision == receipt.Revision ? await CheckAsync(latest, cancellationToken) : null;
	}

	public async Task<HostedVoiceIntakeReceipt> CaptureAsync(HostedVoiceIntakeReceipt receipt, string original, byte[] audio,
		CancellationToken cancellationToken)
	{
		if (receipt.Step != HostedVoiceStep.Streaming || audio is not { Length: > 0 and <= 128000 } ||
			original?.Length > 4096 || (await ReadAsync(receipt.Leg, cancellationToken))?.Revision != receipt.Revision)
			return null;

		var capture = Next(receipt, HostedVoiceStep.Captured) with { Original = original, Audio = audio, HasCapturedAudio = true };
		// Retain audio already accepted under the separate recording consent. Further provider use still requires a fresh grant.
		return await SaveReportEvidenceAsync(receipt, capture, false, cancellationToken);
	}

	private async Task<HostedVoiceIntakeReceipt> SaveReportEvidenceAsync(HostedVoiceIntakeReceipt previous, HostedVoiceIntakeReceipt evidence,
		bool requireGrant, CancellationToken token, int? grantRevision = null)
	{
		var first = evidence.HasGuidedReport && !previous.HasGuidedReport;
		if (!await AppendAsync(evidence, requireGrant, token, queueReport: first, grantRevision: grantRevision))
			return null;
		if (first)
		{
			// A caller can leave as soon as the evidence commits. Give the Desk a bounded attempt independent of the request.
			try
			{
				using var report = new CancellationTokenSource(TimeSpan.FromSeconds(3));
				await EnsureGuidedReportAsync(evidence, report.Token);
			}
			catch (Exception error)
			{
				Framework.Logging.LogException(error, "First guided voice evidence is saved. Report recovery will retry.");
			}
		}
		return evidence;
	}

	public async Task<bool> SaveTranslationAsync(HostedVoiceIntakeReceipt capture, string translation, CancellationToken cancellationToken)
	{
		if (capture.Step != HostedVoiceStep.Captured || string.IsNullOrWhiteSpace(capture.Original) ||
			translation?.Length > 4096 || await CheckGrantIfLatestAsync(capture, cancellationToken) is not { } grant)
			return false;

		var question = capture.Question;
		if (question.Settings != null && translation != null)
			return await RecordAdvancedAnswerAsync(capture, capture.Original, translation, null, cancellationToken, grant.Revision) != null;
		var answer = new HostedVoiceAnswer(question.Key, question.Label, capture.Original, translation);
		var answered = Next(capture, HostedVoiceStep.Answered) with { Audio = null, Answers = [.. capture.Answers, answer] };
		return await AppendAsync(answered, true, cancellationToken, grantRevision: grant.Revision);
	}

	private async Task<HostedVoiceIntakeReceipt> RecordAdvancedAnswerAsync(HostedVoiceIntakeReceipt saved, string original,
		string translation, HostedVoiceKeypadChoice choice, CancellationToken token, int? grantRevision = null)
	{
		var question = saved.Question;
		var settings = question.Settings;
		var value = HostedVoiceValues.Normalize(choice == null ? original : choice.Value ?? choice.Digit, settings.AnswerKind, saved.Profile.Language);
		if (value == null || settings.ConfirmAnswer && settings.AnswerKind == HostedVoiceAnswerKind.Text && choice == null && value.Length > 120)
			return await ResolveQuestionAsync(saved, HostedVoiceOutcomes.Invalid, token) ? await ReadAsync(saved.Leg, token) : null;

		var answer = new HostedVoiceAnswer(question.Key, question.Label, original, translation, choice?.Label,
			settings.Field ?? question.Key, value, settings.ConfirmAnswer ? HostedVoiceOutcomes.Unconfirmed : HostedVoiceOutcomes.Answered);
		var next = settings.ConfirmAnswer
			? Next(saved, HostedVoiceStep.ReadbackPending) with { Candidate = answer, Audio = null, HasReadbackCandidate = true, Choice = "ReadbackPending" }
			: Answered(saved, answer);
		return await SaveReportEvidenceAsync(saved, next, true, token, grantRevision);
	}

	public Task<bool> ResolveQuestionAsync(HostedVoiceIntakeReceipt receipt, string outcome, CancellationToken token) =>
		ResolveQuestionAsync(receipt, outcome, outcome, token);

	private async Task<bool> ResolveQuestionAsync(HostedVoiceIntakeReceipt receipt, string outcome, string choice, CancellationToken token)
	{
		if (receipt.Question?.Settings == null ||
			receipt.Step is not (HostedVoiceStep.Ready or HostedVoiceStep.Streaming or HostedVoiceStep.Captured or HostedVoiceStep.ConfirmingAnswer) ||
			outcome is HostedVoiceOutcomes.Answered or HostedVoiceOutcomes.Confirmed || !HostedVoiceOutcomes.Available(receipt.Question).Contains(outcome) ||
			await CheckGrantIfLatestAsync(receipt, token) is not { } grant)
			return false;

		var isChoice = outcome is HostedVoiceOutcomes.Unknown or HostedVoiceOutcomes.Skipped;
		if (!isChoice && receipt.QuestionRetriesUsed < receipt.Question.ResponseRetries)
			return await AppendAsync(Next(receipt, HostedVoiceStep.RetryQuestion) with
			{
				QuestionRetriesUsed = receipt.QuestionRetriesUsed + 1, Choice = choice, Audio = null, ReadbackAudio = null
			}, true, token, grantRevision: grant.Revision);

		var answer = new HostedVoiceAnswer(receipt.Question.Key, receipt.Question.Label, null, null,
			Field: receipt.Question.Settings.Field ?? receipt.Question.Key, Outcome: outcome);
		return await SaveReportEvidenceAsync(receipt, Answered(receipt, answer) with { Choice = choice }, true, token, grant.Revision) != null;
	}

	public async Task<HostedVoiceReadbackPreparation> BeginReadbackAsync(HostedVoiceIntakeReceipt receipt, CancellationToken token)
	{
		if (receipt?.Step != HostedVoiceStep.ReadbackPending || receipt.Candidate == null ||
			(await ReadAsync(receipt.Leg, token))?.Revision != receipt.Revision)
			return null;
		var grant = await CheckAsync(receipt, token);
		var region = grant?.Qualification.AzureSpeechRegion;
		if (!HostedDispatchLanguageConfig.IsAzureSpeechConfigured(region))
			return null;
		var preparing = Next(receipt, HostedVoiceStep.PreparingReadback) with { Choice = "PreparingReadback" };
		return await AppendAsync(preparing, true, token, grantRevision: grant.Revision)
			? new(preparing, region, HostedVoiceValues.Readback(receipt.Question, receipt.Candidate, receipt.Profile.Language)) : null;
	}

	public async Task<HostedVoiceIntakeReceipt> SaveReadbackAsync(HostedVoiceIntakeReceipt receipt, byte[] audio, CancellationToken token)
	{
		if (receipt?.Step != HostedVoiceStep.PreparingReadback || audio is not { Length: > 0 and <= 240000 } ||
			await CheckGrantIfLatestAsync(receipt, token) is not { } grant)
			return null;
		var ready = Next(receipt, HostedVoiceStep.ConfirmingAnswer) with
		{
			Challenge = Token(), ReadbackAudio = audio, Choice = "ReadbackReady"
		};
		return await AppendAsync(ready, true, token, grantRevision: grant.Revision) ? ready : null;
	}

	public async Task<byte[]> ReadReadbackAudioAsync(int departmentId, string callSid, string challenge, CancellationToken token)
	{
		if (departmentId <= 0 || !Sid(callSid, "CA") || challenge is not { Length: 32 })
			return null;
		var receipt = await ReadAsync(departmentId, callSid, token);
		if (!Enabled || receipt?.Step != HostedVoiceStep.ConfirmingAnswer || !ValidLeg(receipt.Leg) || receipt.ExpiresOnUtc <= clock.GetUtcNow() ||
			!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(receipt.Challenge), System.Text.Encoding.ASCII.GetBytes(challenge)))
			return null;
		var grant = await GrantAsync(receipt.Leg, receipt.Profile, token);
		if (!await GrantPermitsReceiptAsync(receipt, grant, token) || !await DeskAllowsAssistanceAsync(receipt))
			return null;
		if (receipt.ReadbackFetched || await AppendAsync(Next(receipt, HostedVoiceStep.ConfirmingAnswer) with
			{ ReadbackFetched = true, Choice = "ReadbackFetched" }, true, token, grantRevision: grant.Revision))
			return receipt.ReadbackAudio;
		var latest = await ReadAsync(departmentId, callSid, token);
		return latest is { Step: HostedVoiceStep.ConfirmingAnswer, ReadbackFetched: true } && latest.Challenge == receipt.Challenge
			? latest.ReadbackAudio : null;
	}

	public async Task<HostedVoiceIntakeReceipt> ConfirmAnswerAsync(HostedVoiceIntakeReceipt receipt, string digit, CancellationToken token)
	{
		if (receipt?.Step != HostedVoiceStep.ConfirmingAnswer || receipt.Candidate == null || digit == "0")
			return null;
		if (digit != "1")
		{
			var outcome = HostedVoiceOutcomes.ChoiceOutcome(receipt.Question.Settings, digit) ?? HostedVoiceOutcomes.Unconfirmed;
			var choice = digit == "2" ? "CorrectionRequested" : string.IsNullOrEmpty(digit) ? "ConfirmationTimedOut" : outcome;
			return await ResolveQuestionAsync(receipt, outcome, choice, token) ? await ReadAsync(receipt.Leg, token) : null;
		}
		if (!receipt.ReadbackFetched || await CheckGrantIfLatestAsync(receipt, token) is not { } grant)
			return null;
		var answered = Answered(receipt, receipt.Candidate with { Outcome = HostedVoiceOutcomes.Confirmed });
		return await AppendAsync(answered, true, token, grantRevision: grant.Revision) ? answered : null;
	}

	private HostedVoiceIntakeReceipt Answered(HostedVoiceIntakeReceipt receipt, HostedVoiceAnswer answer) =>
		Next(receipt, HostedVoiceStep.Answered) with
		{
			Answers = [.. receipt.Answers, answer], Choice = answer.Outcome, Audio = null, Candidate = null, ReadbackAudio = null, ReadbackFetched = false
		};

	public async Task<bool> StopAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var current = await ReadAsync(receipt.Leg, cancellationToken);
			if (current == null || current.Step == HostedVoiceStep.OriginalOnly)
				return true;
			if (current.Challenge != receipt.Challenge)
				return false;
			var answers = current.Answers;
			if (current.Candidate != null)
				answers = [..answers, current.Candidate];
			if (current.Step == HostedVoiceStep.Captured && !string.IsNullOrWhiteSpace(current.Original))
				answers = [..current.Answers, new(current.Question.Key, current.Question.Label, current.Original, null)];
			var stopped = Next(current, HostedVoiceStep.OriginalOnly) with
			{
				Choice = receipt.Choice ?? "HumanRoute", Audio = null, Original = null, Answers = answers, Candidate = null, ReadbackAudio = null,
				CarrierWithdrawalRequestedOnUtc = current.CarrierRecordingConsentRevision.HasValue &&
					(receipt.Choice == "OriginalOnly" || receipt.Choice == "NoConsent") ? clock.GetUtcNow() : current.CarrierWithdrawalRequestedOnUtc
			};
			if (await AppendAsync(stopped, false, cancellationToken))
			{
				if (carrierRecording != null && stopped.CarrierWithdrawalRequestedOnUtc.HasValue)
				{
					try
					{
						await carrierRecording.Value.WithdrawAsync(stopped.Leg, "Reporter", cancellationToken);
					}
					catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
					{
						// OriginalOnly and CarrierWithdrawalRequestedOnUtc are already durable; worker 80 reconciles withdrawal.
						Framework.Logging.LogException(error, "Carrier recording withdrawal will retry.");
					}
				}
				return true;
			}
		}
		return false;
	}

	public async Task<bool> CompleteGuidedAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken) =>
		receipt.Step == HostedVoiceStep.Answered && CanCompleteTurn(receipt) &&
		HostedVoiceBranches.Destination(receipt.Profile, receipt.Turn, receipt.Answers[^1]) == HostedVoiceBranches.Finish &&
		await CheckGrantIfLatestAsync(receipt, cancellationToken) is { } grant &&
		await AppendAsync(Next(receipt, HostedVoiceStep.GuidedCompleted) with { Choice = "GuidedCompleted" }, true, cancellationToken, grantRevision: grant.Revision);

	private static bool CanCompleteTurn(HostedVoiceIntakeReceipt receipt) =>
		receipt.Question != null && receipt.Answers is { Length: > 0 } && receipt.Answers[^1].Key == receipt.Question.Key &&
		receipt.Answers.All(answer => answer.Outcome != null || answer.Translation != null || answer.SelectedLabel != null);

	public async Task<int?> EnsureGuidedReportAsync(HostedVoiceIntakeReceipt receipt, CancellationToken token)
	{
		if (receipt?.HasGuidedReport != true)
			return null;

		var leg = receipt.Leg;
		var key = Key(leg.CallSid);
		var callId = await ledger.GetBoundCallAsync(leg.DepartmentId, key, token);
		if (!callId.HasValue)
		{
			// Keep the same carrier reference as the live route and its previous versions. Intake owns the idempotent call claim.
			var report = await intake.Value.ReceiveAsync(new IntakeEnvelope
			{
				ChannelType = IntakeChannelTypes.Voice,
				HostedVoiceDepartmentId = leg.DepartmentId,
				IsGuidedVoiceReport = true,
				ChannelAddress = leg.To,
				Sender = leg.From,
				ProviderMessageId = ReportReference(receipt),
				Subject = "Private voice report",
				Body = "Review the guided intake evidence. Incident details and location require confirmation.",
				ReceivedOnUtc = receipt.RecordedOnUtc.UtcDateTime
			}, token);
			if (report?.DepartmentId != leg.DepartmentId || !report.CallId.HasValue)
				return null;
			callId = report.CallId;
		}

		var call = await calls.Value.GetCallByIdAsync(callId.Value, bypassCache: true);
		if (call?.DepartmentId != leg.DepartmentId || call.CallSource != (int)CallSources.VoiceIntake || call.SourceIdentifier != ReportReference(receipt))
			return null;
		if (call.IsDeleted)
		{
			await ledger.SetGuidedReportRetryAsync(leg.DepartmentId, key, null, token);
			return null;
		}
		if (!await TryLinkCallAsync(receipt, call, token))
			return null;
		if (call.State != (int)CallStates.Pending)
		{
			// A dispatcher may have advanced the call before recovery. Finish linking the evidence without offering it again.
			await ledger.SetGuidedReportRetryAsync(leg.DepartmentId, key, null, token);
			return callId;
		}

		try
		{
			var live = await routing.GetItemByExternalReferenceAsync(leg.CallSid);
			if (live?.IsPrivateVoice == true && live.DepartmentId == leg.DepartmentId && live.SourceAddress == leg.From && live.TargetAddress == leg.To &&
				(live.IsOpen() || live.CallId == callId))
			{
				if (await routing.LinkGuidedReportToLiveItemAsync(live, callId.Value, token))
					await ledger.SetGuidedReportRetryAsync(leg.DepartmentId, key, null, token);
				return callId;
			}

			var routed = await routing.EnqueueAsync(new DispatcherEnqueueRequest
				{ DepartmentId = leg.DepartmentId, Kind = DispatcherQueueItemKinds.PendingCall, CallId = callId }, token);
			if (routed?.Item?.CallId == callId && routed.Item.DepartmentId == leg.DepartmentId)
				await ledger.SetGuidedReportRetryAsync(leg.DepartmentId, key, null, token);
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Framework.Logging.LogException(error, "Guided voice report is saved. The Desk handoff will be retried.");
		}
		return callId;
	}

	public async Task<DateTime?> ReadCarrierWithdrawalAsync(int departmentId, string callSid, int consentRevision, CancellationToken token)
	{
		var receipt = await ReadAsync(departmentId, callSid, token);
		return await ledger.ReadParticipantWithdrawalAsync(departmentId, "carrier/" + callSid, token) ??
			(receipt?.CarrierRecordingConsentRevision == consentRevision ? receipt.CarrierWithdrawalRequestedOnUtc?.UtcDateTime : null);
	}

	public async Task<int?> RecoverCarrierReportAsync(int departmentId, string accountSid, string callSid, int consentRevision, CancellationToken token)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var receipt = await ReadAsync(departmentId, callSid, token);
			if (receipt?.Leg.AccountSid != accountSid || receipt.CarrierRecordingConsentRevision != consentRevision)
				return null;
			if (receipt.HasCarrierAudio)
				return await EnsureGuidedReportAsync(receipt, token);

			var recovered = Next(receipt, receipt.Step) with { HasCarrierAudio = true };
			if (await AppendAsync(recovered, false, token, queueReport: true))
				return await EnsureGuidedReportAsync(recovered, token);
		}
		return null;
	}

	public async Task<int> RecoverGuidedReportsAsync(DateTime nowUtc, CancellationToken token)
	{
		var recovered = 0;
		foreach (var due in await ledger.ListDueGuidedReportsAsync(nowUtc, 32, token))
		{
			token.ThrowIfCancellationRequested();
			try
			{
				// Move this attempt behind other work. Keep the marker until the case reaches the Desk or is no longer pending.
				await ledger.SetGuidedReportRetryAsync(due.DepartmentId, due.SubjectKey, nowUtc.AddMinutes(5), token);
				var callSid = due.SubjectKey.StartsWith(VoiceKeyPrefix, StringComparison.Ordinal) ? due.SubjectKey[VoiceKeyPrefix.Length..] : null;
				if (Sid(callSid, "CA") && await EnsureGuidedReportAsync(await ReadAsync(due.DepartmentId, callSid, token), token) != null)
					recovered++;
			}
			catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
			{
				Framework.Logging.LogException(error, "Guided voice report recovery will retry.");
			}
		}
		return recovered;
	}

	public async Task<HostedGuidedReportRoute> ReadGuidedReportRouteAsync(Call call, CancellationToken token)
	{
		if (call?.CallSource != (int)CallSources.VoiceIntake)
			return null;
		var callSid = PrivateDispatchSiteRoute.CallLegFromReport(call.SourceIdentifier) ?? call.SourceIdentifier;
		if (!Sid(callSid, "CA"))
			return null;
		var receipt = await ReadAsync(call.DepartmentId, callSid, token);
		return receipt?.HasGuidedReport == true && ReportReference(receipt) == call.SourceIdentifier &&
			await ledger.GetBoundCallAsync(call.DepartmentId, Key(callSid), token) == call.CallId
			? new(receipt.Leg, receipt.Profile.Language, receipt.Site) : null;
	}

	private static string ReportReference(HostedVoiceIntakeReceipt receipt) => receipt.Site == null
		? receipt.Leg.CallSid : PrivateDispatchSiteRoute.ReportReference(receipt.Leg.CallSid);

	public async Task<bool> RestoreReportLinkAsync(Call call, string sender, string channelAddress, CancellationToken token)
	{
		if (call?.CallSource != (int)CallSources.VoiceIntake || call.IsDeleted)
			return false;
		var callSid = PrivateDispatchSiteRoute.CallLegFromReport(call.SourceIdentifier) ?? call.SourceIdentifier;
		if (!Sid(callSid, "CA"))
			return false;
		var receipt = await ReadAsync(call.DepartmentId, callSid, token);
		return receipt?.HasGuidedReport == true && ReportReference(receipt) == call.SourceIdentifier &&
			receipt.Leg.From == sender && receipt.Leg.To == channelAddress && await TryLinkCallAsync(receipt, call, token);
	}

	public async Task LinkCallAsync(HostedVoiceIntakeReceipt receipt, int callId, CancellationToken cancellationToken)
	{
		var call = await calls.Value.GetCallByIdAsync(callId, bypassCache: true);
		if (call?.DepartmentId == receipt.Leg.DepartmentId && !call.IsDeleted)
			await TryLinkCallAsync(receipt, call, cancellationToken);
	}

	private async Task<bool> TryLinkCallAsync(HostedVoiceIntakeReceipt receipt, Call call, CancellationToken cancellationToken)
	{
		var callId = call.CallId;
		if (!await ledger.BindInteractionAsync(receipt.Leg.DepartmentId, Key(receipt.Leg.CallSid), callId, cancellationToken))
			return false;

		var link = new VoiceCallLink(receipt.Leg.DepartmentId, callId, receipt.Leg.CallSid);
		var key = $"voiceCall/{callId}";
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var links = await ledger.ReadAsync(link.DepartmentId, key, 64, cancellationToken);
			if (links.Any(entry => Unseal<VoiceCallLink>(LinkPrefix, entry.Evidence) == link))
				return true;

			var revision = (links.FirstOrDefault()?.Revision ?? 0) + 1;
			if (await ledger.TryAppendAsync(new(link.DepartmentId, key, revision, Seal(LinkPrefix, link))
			{
				CallId = callId, RecordedOnUtc = receipt.RecordedOnUtc.UtcDateTime
			}, null, cancellationToken))
				return true;
		}
		throw new InvalidOperationException("The guided voice evidence changed before it could be indexed for review.");
	}

	public async Task LinkDeskCallAsync(DispatcherQueueItem item, CancellationToken cancellationToken)
	{
		if (item?.IsPrivateVoice != true || item.CallId is not > 0 || !Sid(item.ExternalReference, "CA") ||
			string.IsNullOrEmpty(item.TargetAddress))
			return;

		var receipt = await ReadAsync(item.DepartmentId, item.ExternalReference, cancellationToken);
		if (receipt == null || receipt.Leg.To != item.TargetAddress || receipt.Leg.From != item.SourceAddress)
			return;

		await LinkCallAsync(receipt, item.CallId.Value, cancellationToken);
	}

	public async Task<IReadOnlyList<HostedVoiceIntakeReceipt>> ReviewCallAsync(HostedDispatchLanguageApprovalActor actor, int callId,
		CancellationToken cancellationToken)
	{
		if (!await MayReviewAsync(actor, callId, cancellationToken) ||
			(await ledger.ReadCaseControlAsync(actor.DepartmentId, callId, cancellationToken))?.State == HostedDispatchEvidenceCaseState.Expired)
			return null;

		var entries = await ledger.ReadAsync(actor.DepartmentId, $"voiceCall/{callId}", 64, cancellationToken);
		if (entries.Count == 0)
			return null;

		if (!await AuditReadAsync(actor, callId, "ArchivedReview", cancellationToken))
			return null;

		var result = new List<HostedVoiceIntakeReceipt>();
		foreach (var row in entries)
		{
			var link = Unseal<VoiceCallLink>(LinkPrefix, row.Evidence);
			if (link?.DepartmentId != actor.DepartmentId || link.CallId != callId || !Sid(link.CallSid, "CA"))
				throw new CryptographicException("Invalid saved voice report link.");
			var history = (await ledger.ReadAsync(actor.DepartmentId, Key(link.CallSid), 64, cancellationToken)).ToList();
			while (history.Count > 0 && history[^1].Revision > 1)
			{
				var earlier = await ledger.ReadBeforeAsync(actor.DepartmentId, Key(link.CallSid), history[^1].Revision, 64, cancellationToken);
				if (earlier.Count == 0)
					break;
				history.AddRange(earlier);
			}
			result.AddRange(history.AsEnumerable().Reverse().Select(entry => ReadReceipt(entry, actor.DepartmentId, link.CallSid)));
		}
		return result;
	}

	public Task<HostedDeskVoiceReport> ReadDeskReportAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token) =>
		ReadDeskReportAsync(actor, itemId, acknowledgedNotice: false, token);

	public async Task<HostedDeskVoiceReport> ReadDeskReportAsync(HostedDispatchLanguageApprovalActor actor, string itemId, bool acknowledgedNotice, CancellationToken token)
	{
		if (actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId) || !Guid.TryParse(itemId, out _) ||
			!await dispatchAccess.CanUseDispatchAsync(actor.DepartmentId, actor.UserId))
			return null;
		var item = await items.GetItemAsync(itemId);
		if (!OwnsReport(actor, item))
			return null;

		var call = await calls.Value.GetCallByIdAsync(item.CallId.Value, bypassCache: true);
		if (call?.DepartmentId != actor.DepartmentId || call.IsDeleted ||
			(await ledger.ReadCaseControlAsync(actor.DepartmentId, call.CallId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return null;
		var key = $"voiceCall/{call.CallId}";
		var links = await ledger.ReadAsync(actor.DepartmentId, key, 2, token);
		if (links.Count == 0)
		{
			await LinkDeskCallAsync(item, token);
			links = await ledger.ReadAsync(actor.DepartmentId, key, 2, token);
		}
		// A live case with more than one linked recording is reviewed through the archived case history.
		if (links.Count != 1)
			return null;

		var link = Unseal<VoiceCallLink>(LinkPrefix, links[0].Evidence);
		if (link?.DepartmentId != actor.DepartmentId || link.CallId != call.CallId || !Sid(link.CallSid, "CA"))
			return null;
		var receipt = await ReadAsync(actor.DepartmentId, link.CallSid, token);
		if (receipt?.HasGuidedReport != true || !await AuditReadAsync(actor, call.CallId, "Dispatcher", token, acknowledgedNotice))
			return null;

		var current = await items.GetItemAsync(itemId);
		if (!OwnsReport(actor, current) || current.CallId != item.CallId || current.AcceptedOn != item.AcceptedOn)
			return null;
		var answers = receipt.Answers ?? [];
		if (receipt.Candidate != null && receipt.Step is HostedVoiceStep.ReadbackPending or HostedVoiceStep.PreparingReadback or HostedVoiceStep.ConfirmingAnswer)
			answers = [..answers, receipt.Candidate];
		else if (receipt.Step == HostedVoiceStep.Captured && receipt.Question is { } question && !string.IsNullOrWhiteSpace(receipt.Original))
			answers = [.. answers, new(question.Key, question.Label, receipt.Original, null)];
		return new(call.CallId, receipt.Profile.Language, receipt.Profile.DispatcherLanguage, answers,
			receipt.Step != HostedVoiceStep.GuidedCompleted);
	}

	private static bool OwnsReport(HostedDispatchLanguageApprovalActor actor, DispatcherQueueItem item) =>
		item?.DepartmentId == actor.DepartmentId && item.CallId is > 0 && item.State == (int)DispatcherQueueItemStates.Accepted &&
		string.Equals(item.AssignedUserId, actor.UserId, StringComparison.OrdinalIgnoreCase);

	private Task<bool> AuditReadAsync(HostedDispatchLanguageApprovalActor actor, int callId, string access, CancellationToken token,
		bool acknowledgedNotice = false) =>
		ledger.TryAppendAuditAsync(new(actor.DepartmentId, $"voiceRead/{callId}", 0,
			Seal(AccessPrefix, new
			{
				Actor = actor.UserId,
				RecordedOnUtc = clock.GetUtcNow(),
				CallId = callId,
				Access = access,
				AcknowledgedNotice = acknowledgedNotice,
				DisclosureVersion = HostedDispatchLanguageDisclosure.Version
			})),
			token);

	public async Task<bool> HasCallEvidenceAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken cancellationToken) =>
		await MayReviewAsync(actor, callId, cancellationToken) &&
		await ledger.LatestAsync(actor.DepartmentId, $"voiceCall/{callId}", cancellationToken) != null;

	private async Task<bool> MayReviewAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken cancellationToken)
	{
		if (actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId) || callId <= 0)
			return false;

		var access = await approvals.HistoryAsync(actor, null, cancellationToken);
		if (access.Error != HostedDispatchLanguageApprovalError.None)
			return false;
		var call = await calls.Value.GetCallByIdAsync(callId, bypassCache: true);
		return call?.DepartmentId == actor.DepartmentId && !call.IsDeleted;
	}

	private async Task<HostedDispatchLanguageReceipt> CheckAsync(HostedVoiceIntakeReceipt receipt, CancellationToken token)
	{
		if (!Enabled || receipt.Step == HostedVoiceStep.OriginalOnly || receipt.ExpiresOnUtc <= clock.GetUtcNow() ||
			await ledger.ReadParticipantWithdrawalAsync(receipt.Leg.DepartmentId, Key(receipt.Leg.CallSid), token) != null)
			return null;

		var grant = await GrantAsync(receipt.Leg, receipt.Profile, token);
		if (!await GrantPermitsReceiptAsync(receipt, grant, token) ||
			receipt.RequestedKeyterms is { Length: > 0 } && !grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.RecognitionKeywords) ||
			await DispatcherCanTakeAsync(receipt.Leg, receipt.Profile.Language, receipt.Site) ||
			!await DeskAllowsAssistanceAsync(receipt))
			return null;
		return grant;
	}

	/// <summary>
	/// Pre-consent steps require exact grant revision and profile digest. Once a caller has consented and entered
	/// an active pinned session, profile publication or rollback lets the active session finish on its pinned script
	/// so long as department approval remains continuous (no withdrawal) and covers the required purposes.
	/// </summary>
	private async Task<bool> GrantPermitsReceiptAsync(HostedVoiceIntakeReceipt receipt, HostedDispatchLanguageReceipt grant, CancellationToken token)
	{
		if (grant == null)
			return false;
		if (grant.Revision == receipt.ApprovalRevision && grant.Qualification?.PublishedProfileReference == receipt.ProfileDigest)
			return true;
		if (!IsPinnedActiveStep(receipt.Step) || grant.Revision < receipt.ApprovalRevision)
			return false;
		return !await approvals.HasWithdrawalSinceAsync(receipt.Leg.DepartmentId, receipt.ApprovalRevision, grant.Revision, token);
	}

	private static bool IsPinnedActiveStep(HostedVoiceStep step) =>
		step is HostedVoiceStep.Ready or HostedVoiceStep.Streaming or HostedVoiceStep.Captured or HostedVoiceStep.Answered or
			HostedVoiceStep.RetryQuestion or HostedVoiceStep.ReadbackPending or HostedVoiceStep.PreparingReadback or
			HostedVoiceStep.ConfirmingAnswer or HostedVoiceStep.LiveAssistanceReady or HostedVoiceStep.GuidedCompleted;

	private async Task<bool> DeskAllowsAssistanceAsync(HostedVoiceIntakeReceipt receipt)
	{
		var item = await routing.GetItemByExternalReferenceAsync(receipt.Leg.CallSid);
		if (receipt.OverflowItemId == null)
			return item == null;

		return item?.IsPrivateVoice == true && item.DispatcherQueueItemId == receipt.OverflowItemId &&
			item.DepartmentId == receipt.Leg.DepartmentId && item.TargetAddress == receipt.Leg.To && item.SourceAddress == receipt.Leg.From &&
			item.ReporterLanguage == receipt.Profile.Language && item.ReadPrivateVoiceSite() == receipt.Site &&
			item.State == (int)DispatcherQueueItemStates.Overflowed && item.OverflowedOn.HasValue &&
			item.AssignedUserId == null && !item.AcceptedOn.HasValue && !item.CallId.HasValue && !item.PrivateVoiceCallbackRequestedOn.HasValue;
	}

	private async Task<HostedDispatchLanguageReceipt> GrantAsync(HostedVoiceLeg leg, HostedVoiceProfile profile, CancellationToken cancellationToken)
	{
		if (await ledger.ReadParticipantWithdrawalAsync(leg.DepartmentId, Key(leg.CallSid), cancellationToken) != null)
			return null;
		var grant = await approvals.GetCurrentGrantAsync(leg.DepartmentId, leg.NumberId, cancellationToken);
		if (grant?.Number != leg.To || (profile.HasGuidedQuestions
			? !HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled || !grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.GuidedVoice)
			: LivePurposes(grant, profile) == HostedDispatchLanguagePurposes.None))
			return null;

		var number = await numbers.GetByNumberAsync(leg.To);
		if (number?.DepartmentId != leg.DepartmentId || number.DepartmentPhoneNumberId != leg.NumberId ||
			number.Status != (int)DepartmentPhoneNumberStatuses.Active || !number.VoiceCapable)
			return null;

		// Public check: a member reaches hosted voice intake only by pressing 8 on the member IVR for a public report.
		var route = await existingVoiceIntake.CheckPublicVoiceEntryAsync(number, leg.From, clock.GetUtcNow().UtcDateTime);
		if (route?.Route != VoiceIntakeRoutes.PublicVoice || !IntakeConfig.Enabled)
			return null;
		if (!profile.HasGuidedQuestions)
			return grant;
		var channel = await channels.GetLiveByAddressAsync((int)IntakeChannelTypes.Voice, leg.To);
		return channel?.DepartmentId == leg.DepartmentId && channel.IsEnabled ? grant : null;
	}

	private async Task<bool> DispatcherCanTakeAsync(HostedVoiceLeg leg, string language, PrivateDispatchSiteRoute site = null)
	{
		var members = await presence.GetRoutableAsync(leg.DepartmentId, clock.GetUtcNow().UtcDateTime);
		return members == null || site != null && members.Any(member => !member.DispatchTeamsKnown) ||
			members.Where(member => PrivateDispatchSiteRoute.TeamPriority(site, member) > 0)
			.Any(member => !member.LanguageCoverageKnown ||
			member.HasVoiceEndpoint && !member.IsVoiceOccupied &&
			DispatcherLanguageRules.Weight(member.LanguageProfile, DispatcherQueueItemKinds.Voice, language) > 0);
	}

	private async Task<HostedVoiceIntakeReceipt> ReadAsync(int departmentId, string callSid, CancellationToken token)
	{
		var row = await ledger.LatestAsync(departmentId, Key(callSid), token);
		if (row == null)
			return null;
		return ReadReceipt(row, departmentId, callSid);
	}

	private HostedVoiceIntakeReceipt ReadReceipt(HostedDispatchLanguageEvidenceRow row, int departmentId, string callSid)
	{
		var saved = Unseal<HostedVoiceIntakeReceipt>(EvidencePrefix, row.Evidence);
		if (saved?.Leg.DepartmentId != departmentId || saved.Leg.CallSid != callSid || saved.Revision != row.Revision)
			throw new CryptographicException("Invalid voice intake evidence binding.");
		return saved;
	}

	private Task<bool> AppendAsync(HostedVoiceIntakeReceipt receipt, bool requireGrant, CancellationToken token, bool queueReport = false, int? grantRevision = null)
	{
		return ledger.TryAppendAsync(new(receipt.Leg.DepartmentId, Key(receipt.Leg.CallSid), receipt.Revision, Seal(EvidencePrefix, receipt))
		{
			InteractionKey = Key(receipt.Leg.CallSid), RecordedOnUtc = receipt.RecordedOnUtc.UtcDateTime,
			NextGuidedReportAttemptOnUtc = queueReport ? receipt.RecordedOnUtc.UtcDateTime : null,
			RevokesParticipantAssistance = receipt.Step == HostedVoiceStep.OriginalOnly,
			RecordingWithdrawalOnUtc = receipt.Step == HostedVoiceStep.OriginalOnly ? receipt.CarrierWithdrawalRequestedOnUtc?.UtcDateTime : null
		}, requireGrant ? (grantRevision ?? receipt.ApprovalRevision) : null, token);
	}

	private string Seal<T>(string prefix, T data)
	{
		var value = encryption.Encrypt(prefix + JsonSerializer.Serialize(data));
		if (value?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Voice intake evidence could not be protected.");
		return value;
	}

	private T Unseal<T>(string prefix, string value)
	{
		if (value?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid voice intake evidence envelope.");
		var plaintext = encryption.Decrypt(value);
		if (plaintext?.StartsWith(prefix, StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid voice intake evidence purpose.");
		return JsonSerializer.Deserialize<T>(plaintext[prefix.Length..]);
	}

	private HostedVoiceIntakeReceipt Next(HostedVoiceIntakeReceipt current, HostedVoiceStep step) =>
		current with { Revision = current.Revision + 1, Step = step, RecordedOnUtc = clock.GetUtcNow() };

	private static bool Enabled => HostedDispatchLanguageConfig.Enabled && (HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled ||
		IntakeConfig.PrivateDeskConferenceEnabled && (HostedDispatchLanguageConfig.LiveCaptionsEnabled || HostedDispatchLanguageConfig.SpokenRepliesEnabled));

	private static HostedDispatchLanguagePurposes LivePurposes(HostedDispatchLanguageReceipt grant, HostedVoiceProfile profile)
	{
		var purposes = HostedDispatchLanguagePurposes.None;
		if (!IntakeConfig.PrivateDeskConferenceEnabled)
			return purposes;
		if (HostedDispatchLanguageConfig.LiveCaptionsEnabled && profile.CaptionsNotice != null &&
			grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.LiveCaptions))
			purposes |= HostedDispatchLanguagePurposes.LiveCaptions;
		if (HostedDispatchLanguageConfig.SpokenRepliesEnabled && profile.SpokenReplyNotice != null &&
			grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.SpokenReplies))
			purposes |= HostedDispatchLanguagePurposes.SpokenReplies;
		return purposes;
	}
	private static string Key(string callSid) => VoiceKeyPrefix + callSid;
	private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
	public static bool Sid(string value, string prefix) => value is { Length: 34 } &&
		value.StartsWith(prefix, StringComparison.Ordinal) && value.Skip(2).All(char.IsAsciiHexDigit);

	private static bool ValidLeg(HostedVoiceLeg leg) => leg?.DepartmentId > 0 && !string.IsNullOrWhiteSpace(leg.NumberId) &&
		Sid(leg.AccountSid, "AC") && Sid(leg.CallSid, "CA") && leg.AccountSid == NumberProviderConfig.TwilioAccountSid &&
		!string.IsNullOrWhiteSpace(leg.From) && IntakeChannelAddresses.PhoneNumber(leg.From) == leg.From &&
		!string.IsNullOrWhiteSpace(leg.To) && IntakeChannelAddresses.PhoneNumber(leg.To) == leg.To;

	internal static bool ValidPackage(HostedVoiceProfile[] package) =>
		package is { Length: <= HostedVoiceProfiles.MaximumProfiles } && package.All(ValidProfile) &&
		package.Select(HostedVoiceProfiles.EditorId).Distinct(StringComparer.Ordinal).Count() == package.Length &&
		package.Where(profile => profile.Routing?.Schedule == null)
			.Select(profile => (profile.Language, profile.Routing?.Site?.Digit)).Distinct().Count() ==
		package.Count(profile => profile.Routing?.Schedule == null);

	internal static bool ValidProfile(HostedVoiceProfile profile) => profile != null &&
		(profile.Id == null || Guid.TryParseExact(profile.Id, "N", out _)) &&
		(profile.Routing == null || profile.Routing.IsValid() &&
			(profile.HasGuidedQuestions || profile.Routing.Mode != HostedVoiceRoutingMode.LiveFirst)) &&
		HostedDispatchAiLanguages.AllowsTranslation(profile.Language, profile.DispatcherLanguage) &&
		profile.Questions is { Length: <= HostedVoiceBranches.MaximumQuestions } &&
		(profile.HasGuidedQuestions
			? Notice(profile.ProcessingNotice, HostedVoiceConsentCopy.Processing(profile.Language, profile.UsesReadback)) &&
				Notice(profile.RecordingNotice, HostedVoiceConsentCopy.Recording(profile.Language))
			: profile.ProcessingNotice == null && profile.RecordingNotice == null &&
				(profile.CaptionsNotice != null || profile.SpokenReplyNotice != null)) &&
		(profile.SpokenReplyNotice == null || Notice(profile.SpokenReplyNotice, HostedVoiceConsentCopy.SpokenReplies(profile.Language, profile.HasGuidedQuestions))) &&
		(profile.CaptionsNotice == null || Notice(profile.CaptionsNotice, HostedVoiceConsentCopy.Captions(profile.Language, profile.HasGuidedQuestions))) &&
		profile.Questions.All(q => q?.Key is { Length: > 0 and <= 32 } && q.Key.All(char.IsAsciiLetterOrDigit) &&
			!q.Key.Equals(HostedVoiceBranches.Finish, StringComparison.OrdinalIgnoreCase) &&
			!q.Key.Equals(HostedVoiceBranches.Dispatcher, StringComparison.OrdinalIgnoreCase) && ValidLabel(q.Label) && Audio(q.AudioUrl)) &&
		profile.Questions.Select(q => q.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() == profile.Questions.Length &&
		ValidBranches(profile) && HostedVoiceProfiles.ValidKeyterms(profile);

	private static bool ValidBranches(HostedVoiceProfile profile)
	{
		var reachable = new HashSet<int> { 0 };
		for (var index = 0; index < profile.Questions.Length; index++)
		{
			var question = profile.Questions[index];
			if (!reachable.Contains(index) || question.KeypadRetries is < 0 or > HostedVoiceBranches.MaximumKeypadRetries)
				return false;
			if (question.Settings != null)
			{
				if (question.KeypadRetries is > 0 || !ValidDesignedQuestion(question, profile.Language,
					key => key == null || key is HostedVoiceBranches.Finish or HostedVoiceBranches.Dispatcher || HostedVoiceBranches.Find(profile, key) > index,
					key => ValidDestination(key, index),
					answer => HostedVoiceBranches.Destination(profile, index, answer)))
					return false;
				continue;
			}
			if (!question.UsesKeypad)
			{
				if (question.KeypadRetries is > 0 || !ValidDestination(HostedVoiceBranches.Next(profile, index, null), index))
					return false;
				continue;
			}

			if (question.Destination != null || question.Choices.Length > HostedVoiceBranches.MaximumChoices ||
				question.Choices.Any(choice => choice?.Digit is not { Length: 1 } || choice.Digit[0] is < '1' or > '9' ||
					!ValidLabel(choice.Label) || choice.Value != null || !ValidDestination(choice.Destination, index)) ||
				question.Choices.Select(choice => choice.Digit).Distinct().Count() != question.Choices.Length)
				return false;
		}
		return true;

		bool ValidDestination(string key, int from)
		{
			if (key is HostedVoiceBranches.Finish or HostedVoiceBranches.Dispatcher)
				return true;
			var next = HostedVoiceBranches.Find(profile, key);
			if (next <= from)
				return false;
			reachable.Add(next);
			return true;
		}
	}

	private static bool ValidDesignedQuestion(HostedVoiceQuestion question, string language, Func<string, bool> validConfiguredDestination,
		Func<string, bool> validDestination,
		Func<HostedVoiceAnswer, string> selectDestination)
	{
		var settings = question.Settings;
		if (!Enum.IsDefined(settings.AnswerKind) || settings.TimeoutSeconds is < 3 or > 16 ||
			settings.Retries is < 0 or > HostedVoiceBranches.MaximumKeypadRetries ||
			settings.Field != null && (settings.Field.Length is < 1 or > 32 ||
				!settings.Field.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')) ||
			settings.Branches?.Length > HostedVoiceBranches.MaximumRules || question.Choices?.Length > HostedVoiceBranches.MaximumChoices ||
			!validConfiguredDestination(question.Destination))
			return false;

		var rules = settings.Branches ?? [];
		var choices = question.Choices ?? [];
		var outcomes = HostedVoiceOutcomes.Available(question);
		if (choices.Any(choice => choice?.Digit is not { Length: 1 } || choice.Digit[0] is < '1' or > '9' || !ValidLabel(choice.Label) ||
			HostedVoiceOutcomes.ChoiceOutcome(settings, choice.Digit) != null || !validConfiguredDestination(choice.Destination) ||
			HostedVoiceValues.Normalize(choice.Value ?? choice.Digit, settings.AnswerKind, language) == null || choice.Value?.Length > 120) ||
			choices.Select(choice => choice.Digit).Distinct().Count() != choices.Length ||
			rules.Any(rule => rule == null || (rule.Outcome == null) == (rule.Value == null) || string.IsNullOrWhiteSpace(rule.Destination) || !validConfiguredDestination(rule.Destination) ||
				(rule.Outcome != null ? !outcomes.Contains(rule.Outcome) : (!question.UsesKeypad && !settings.ConfirmAnswer) ||
					rule.Value.Length > 120 || !string.Equals(rule.Value, HostedVoiceValues.Normalize(rule.Value, settings.AnswerKind, language), StringComparison.OrdinalIgnoreCase))) ||
			rules.Select(rule => rule.Value ?? "@" + rule.Outcome).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rules.Length)
			return false;

		var successful = settings.ConfirmAnswer ? HostedVoiceOutcomes.Confirmed : HostedVoiceOutcomes.Answered;
		var values = choices.Select(choice => (choice.Digit, Value: HostedVoiceValues.Normalize(choice.Value ?? choice.Digit, settings.AnswerKind, language))).ToArray();
		if (question.UsesKeypad && rules.Any(rule => rule.Value != null && !values.Any(value => string.Equals(value.Value, rule.Value, StringComparison.OrdinalIgnoreCase))))
			return false;
		// Traverse the actual choices and terminal outcomes to reject prompts that callers cannot reach.
		var responses = outcomes.Where(outcome => outcome != successful).Select(outcome => new HostedVoiceAnswer(question.Key, question.Label, null, null, Outcome: outcome));
		var accepted = question.UsesKeypad
			? values.Select(choice => new HostedVoiceAnswer(question.Key, question.Label, choice.Digit, null, Value: choice.Value, Outcome: successful))
			: rules.Where(rule => rule.Value != null).Select(rule => new HostedVoiceAnswer(question.Key, question.Label, null, null, Value: rule.Value, Outcome: successful))
				.Append(new(question.Key, question.Label, null, null, Outcome: successful));
		return responses.Concat(accepted).Select(selectDestination).All(validDestination);
	}

	private static bool ValidLabel(string label) => label is { Length: > 0 and <= 120 } &&
		!string.IsNullOrWhiteSpace(label) && !label.Any(char.IsControl);

	private static bool Notice(HostedVoiceNotice notice, string requiredText) =>
		requiredText != null && notice?.Text == requiredText && Audio(notice.AudioUrl);
	private static bool Audio(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
		string.IsNullOrEmpty(uri.UserInfo);
	private sealed record VoiceCallLink(int DepartmentId, int CallId, string CallSid);
}
