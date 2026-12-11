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
	IDispatcherQueueItemsRepository items, IDispatchAccessService dispatchAccess, IVoiceIntakeSessionsRepository voiceStarts)
	: IHostedDispatchVoiceIntakeService
{
	private const string EvidencePrefix = "resgrid-hosted-guided-voice-v1|";
	private const string LinkPrefix = "resgrid-guided-voice-call-link-v1|";
	private const string AccessPrefix = "resgrid-guided-voice-review-v1|";
	private static readonly JsonSerializerOptions ProfileJson = new(JsonSerializerDefaults.Web);

	public async Task<HostedVoiceIntakeReceipt> OfferAsync(HostedVoiceLeg leg, string language, CancellationToken cancellationToken,
		bool guidedMediaAvailable = true)
	{
		if (!Enabled || !ValidLeg(leg) || !HostedDispatchAiLanguages.Allows(language))
			return null;

		if (await ReadAsync(leg, cancellationToken) is { } previous)
		{
			var waiting = previous.Step is HostedVoiceStep.ProcessingNotice or HostedVoiceStep.RecordingNotice
				or HostedVoiceStep.CaptionsNotice or HostedVoiceStep.SpokenReplyNotice;
			return waiting && (!previous.Profile.HasGuidedQuestions || guidedMediaAvailable) &&
				await MayProcessAsync(previous, cancellationToken) ? previous : null;
		}

		var profiles = await profileService.ReadPublishedAsync(leg.DepartmentId, leg.NumberId, cancellationToken) ??
			JsonSerializer.Deserialize<HostedVoiceProfile[]>(HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson, ProfileJson);
		var package = profiles?.Where(candidate => candidate?.DepartmentId == leg.DepartmentId && candidate.NumberId == leg.NumberId)
			.OrderBy(candidate => candidate.Language, StringComparer.Ordinal).ToArray() ?? [];
		var profile = package.SingleOrDefault(candidate => candidate.Language == language);
		if (!ValidProfile(profile) || profile.HasGuidedQuestions && !guidedMediaAvailable)
			return null;

		var grant = await GrantAsync(leg, profile, cancellationToken);
		if (grant == null)
			return null;

		var digest = HostedDispatchLanguageApprovalChallenge.Digest(package);
		if (grant.Qualification.PublishedProfileReference != digest ||
			await DispatcherCanTakeAsync(leg, language) || await routing.GetItemByExternalReferenceAsync(leg.CallSid) != null)
			return null;

		var now = clock.GetUtcNow();
		var expires = now.AddMinutes(2);
		if (expires > grant.Qualification.ExpiresOnUtc)
			expires = grant.Qualification.ExpiresOnUtc;
		var step = profile.HasGuidedQuestions ? HostedVoiceStep.ProcessingNotice :
			LivePurposes(grant, profile).HasFlag(HostedDispatchLanguagePurposes.LiveCaptions) ? HostedVoiceStep.CaptionsNotice : HostedVoiceStep.SpokenReplyNotice;
		var offer = new HostedVoiceIntakeReceipt(leg, 1, grant.Revision, digest, profile,
			step, Token(), profile.HasGuidedQuestions ? 0 : -1, expires, now, Answers: []);
		return await AppendAsync(offer, true, cancellationToken) ? offer : null;
	}

	public async Task<HostedVoiceIntakeReceipt> ReadAsync(HostedVoiceLeg leg, CancellationToken cancellationToken)
	{
		if (!ValidLeg(leg))
			return null;
		var saved = await ReadAsync(leg.DepartmentId, leg.CallSid, cancellationToken);
		return saved?.Leg == leg ? saved : null;
	}

	public async Task<HostedVoiceIntakeReceipt> ConfirmAsync(HostedVoiceLeg leg, string challenge, string digit, CancellationToken cancellationToken)
	{
		var saved = await ReadAsync(leg, cancellationToken);
		if (saved?.Challenge != challenge || saved?.Step is not (HostedVoiceStep.ProcessingNotice or HostedVoiceStep.RecordingNotice or
			HostedVoiceStep.SpokenReplyNotice or HostedVoiceStep.CaptionsNotice))
			return null;

		var accepted = digit == "1" || digit == "2" && saved.Step is HostedVoiceStep.SpokenReplyNotice or HostedVoiceStep.CaptionsNotice;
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
			HostedVoiceStep.RecordingNotice when canOfferCaptions => HostedVoiceStep.CaptionsNotice,
			HostedVoiceStep.RecordingNotice when canOfferSpeech => HostedVoiceStep.SpokenReplyNotice,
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
			Choice = digit, SpokenRepliesAllowed = speechAllowed, LiveCaptionsAllowed = captionsAllowed
		};
		return await AppendAsync(next, true, cancellationToken) ? next : null;
	}

	public async Task<HostedVoiceIntakeReceipt> ChooseAsync(HostedVoiceLeg leg, string challenge, string digit, CancellationToken cancellationToken)
	{
		var saved = await ReadAsync(leg, cancellationToken);
		if (saved?.Challenge != challenge || saved?.Step != HostedVoiceStep.Ready || saved.Question?.UsesKeypad != true)
			return null;

		var choice = Array.Find(saved.Question.Choices, option => option.Digit == digit);
		if (choice == null || !await MayProcessAsync(saved, cancellationToken))
			return null;

		var answer = new HostedVoiceAnswer(saved.Question.Key, saved.Question.Label, choice.Digit, null, choice.Label);
		var answered = Next(saved, HostedVoiceStep.Answered) with { Answers = [.. saved.Answers, answer], Choice = "KeypadAnswer" };
		return await AppendAsync(answered, true, cancellationToken) ? answered : null;
	}

	public async Task<HostedVoiceIntakeReceipt> AdvanceAsync(HostedVoiceLeg leg, string challenge, CancellationToken cancellationToken)
	{
		var saved = await ReadAsync(leg, cancellationToken);
		if (saved?.Challenge != challenge || saved?.Step != HostedVoiceStep.Answered || !CanCompleteTurn(saved) ||
			!await MayProcessAsync(saved, cancellationToken))
			return null;

		var destination = HostedVoiceBranches.Next(saved.Profile, saved.Turn, saved.Answers[^1].Original);
		var turn = HostedVoiceBranches.Find(saved.Profile, destination);
		if (turn <= saved.Turn)
			return null;

		var next = Next(saved, HostedVoiceStep.Ready) with { Challenge = Token(), Turn = turn, Original = null, Audio = null, StreamSid = null };
		return await AppendAsync(next, true, cancellationToken) ? next : null;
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

		var claimed = Next(saved, HostedVoiceStep.Streaming) with { StreamSid = streamSid };
		return await AppendAsync(claimed, true, cancellationToken)
			? new(claimed, grant.Qualification.DeepgramRegion, grant.Qualification.AzureTranslatorRegion,
				grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.RecognitionKeywords)) : null;
	}

	public async Task<bool> MayProcessAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken)
	{
		var latest = await ReadAsync(receipt.Leg, cancellationToken);
		return latest?.Revision == receipt.Revision && await CheckAsync(latest, cancellationToken) != null;
	}

	public async Task<HostedVoiceIntakeReceipt> CaptureAsync(HostedVoiceIntakeReceipt receipt, string original, byte[] audio,
		CancellationToken cancellationToken)
	{
		if (receipt.Step != HostedVoiceStep.Streaming || audio is not { Length: > 0 and <= 128000 } ||
			original?.Length > 4096 || (await ReadAsync(receipt.Leg, cancellationToken))?.Revision != receipt.Revision)
			return null;

		var capture = Next(receipt, HostedVoiceStep.Captured) with { Original = original, Audio = audio, HasCapturedAudio = true };
		// Retain audio already accepted under the separate recording consent. Further provider use still requires a fresh grant.
		return await AppendAsync(capture, false, cancellationToken) ? capture : null;
	}

	public async Task<bool> SaveTranslationAsync(HostedVoiceIntakeReceipt capture, string translation, CancellationToken cancellationToken)
	{
		if (capture.Step != HostedVoiceStep.Captured || string.IsNullOrWhiteSpace(capture.Original) ||
			translation?.Length > 4096 || !await MayProcessAsync(capture, cancellationToken))
			return false;

		var question = capture.Question;
		var answer = new HostedVoiceAnswer(question.Key, question.Label, capture.Original, translation);
		var answered = Next(capture, HostedVoiceStep.Answered) with { Audio = null, Answers = [.. capture.Answers, answer] };
		return await AppendAsync(answered, true, cancellationToken);
	}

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
			if (current.Step == HostedVoiceStep.Captured && !string.IsNullOrWhiteSpace(current.Original))
				answers = [..current.Answers, new(current.Question.Key, current.Question.Label, current.Original, null)];
			var stopped = Next(current, HostedVoiceStep.OriginalOnly) with
			{
				Choice = receipt.Choice ?? "HumanRoute", Audio = null, Original = null, Answers = answers
			};
			if (await AppendAsync(stopped, false, cancellationToken))
				return true;
		}
		return false;
	}

	public async Task<bool> CompleteGuidedAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken) =>
		receipt.Step == HostedVoiceStep.Answered && CanCompleteTurn(receipt) &&
		HostedVoiceBranches.Next(receipt.Profile, receipt.Turn, receipt.Answers[^1].Original) == HostedVoiceBranches.Finish &&
		await MayProcessAsync(receipt, cancellationToken) &&
		await AppendAsync(Next(receipt, HostedVoiceStep.GuidedCompleted) with { Choice = "GuidedCompleted" }, true, cancellationToken);

	private static bool CanCompleteTurn(HostedVoiceIntakeReceipt receipt) =>
		receipt.Question != null && receipt.Answers is { Length: > 0 } && receipt.Answers[^1].Key == receipt.Question.Key &&
		receipt.Answers.All(answer => answer.Translation != null || answer.SelectedLabel != null);

	public async Task LinkCallAsync(HostedVoiceIntakeReceipt receipt, int callId, CancellationToken cancellationToken)
	{
		var call = await calls.Value.GetCallByIdAsync(callId, bypassCache: true);
		if (call?.DepartmentId != receipt.Leg.DepartmentId || call.IsDeleted)
			return;

		if (!await ledger.BindInteractionAsync(receipt.Leg.DepartmentId, Key(receipt.Leg.CallSid), callId, cancellationToken))
			return;

		var link = new VoiceCallLink(receipt.Leg.DepartmentId, callId, receipt.Leg.CallSid);
		var key = $"voiceCall/{callId}";
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var links = await ledger.ReadAsync(link.DepartmentId, key, 64, cancellationToken);
			if (links.Any(entry => Unseal<VoiceCallLink>(LinkPrefix, entry.Evidence) == link))
				return;

			var revision = (links.FirstOrDefault()?.Revision ?? 0) + 1;
			if (await ledger.TryAppendAsync(new(link.DepartmentId, key, revision, Seal(LinkPrefix, link))
			{
				CallId = callId, RecordedOnUtc = receipt.RecordedOnUtc.UtcDateTime
			}, null, cancellationToken))
				return;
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
			var history = await ledger.ReadAsync(actor.DepartmentId, Key(link.CallSid), 64, cancellationToken);
			result.AddRange(history.Reverse().Select(entry => ReadReceipt(entry, actor.DepartmentId, link.CallSid)));
		}
		return result;
	}

	public async Task<HostedDeskVoiceReport> ReadDeskReportAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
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
		if (receipt?.Profile.HasGuidedQuestions != true || !await AuditReadAsync(actor, call.CallId, "Dispatcher", token))
			return null;

		var current = await items.GetItemAsync(itemId);
		if (!OwnsReport(actor, current) || current.CallId != item.CallId || current.AcceptedOn != item.AcceptedOn)
			return null;
		return new(call.CallId, receipt.Profile.Language, receipt.Profile.DispatcherLanguage, receipt.Answers ?? [],
			receipt.Step != HostedVoiceStep.GuidedCompleted);
	}

	private static bool OwnsReport(HostedDispatchLanguageApprovalActor actor, DispatcherQueueItem item) =>
		item?.DepartmentId == actor.DepartmentId && item.CallId is > 0 && item.State == (int)DispatcherQueueItemStates.Accepted &&
		string.Equals(item.AssignedUserId, actor.UserId, StringComparison.OrdinalIgnoreCase);

	private Task<bool> AuditReadAsync(HostedDispatchLanguageApprovalActor actor, int callId, string access, CancellationToken token) =>
		ledger.TryAppendAuditAsync(new(actor.DepartmentId, $"voiceRead/{callId}", 0,
			Seal(AccessPrefix, new { Actor = actor.UserId, RecordedOnUtc = clock.GetUtcNow(), CallId = callId, Access = access })),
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
		if (!Enabled || receipt.Step == HostedVoiceStep.OriginalOnly || receipt.ExpiresOnUtc <= clock.GetUtcNow())
			return null;

		var grant = await GrantAsync(receipt.Leg, receipt.Profile, token);
		if (grant?.Revision != receipt.ApprovalRevision || grant.Qualification.PublishedProfileReference != receipt.ProfileDigest ||
			await DispatcherCanTakeAsync(receipt.Leg, receipt.Profile.Language) ||
			await routing.GetItemByExternalReferenceAsync(receipt.Leg.CallSid) != null)
			return null;
		return grant;
	}

	private async Task<HostedDispatchLanguageReceipt> GrantAsync(HostedVoiceLeg leg, HostedVoiceProfile profile, CancellationToken cancellationToken)
	{
		var grant = await approvals.GetCurrentGrantAsync(leg.DepartmentId, leg.NumberId, cancellationToken);
		if (grant?.Number != leg.To || (profile.HasGuidedQuestions
			? !HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled || !grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.GuidedVoice)
			: LivePurposes(grant, profile) == HostedDispatchLanguagePurposes.None))
			return null;

		var number = await numbers.GetByNumberAsync(leg.To);
		if (number?.DepartmentId != leg.DepartmentId || number.DepartmentPhoneNumberId != leg.NumberId ||
			number.Status != (int)DepartmentPhoneNumberStatuses.Active || !number.VoiceCapable)
			return null;

		var route = await existingVoiceIntake.CheckVoiceEntryAsync(number, leg.From, clock.GetUtcNow().UtcDateTime);
		if (route?.Route != VoiceIntakeRoutes.PublicVoice || !IntakeConfig.Enabled)
			return null;
		if (!profile.HasGuidedQuestions)
			return grant;
		var channel = await channels.GetLiveByAddressAsync((int)IntakeChannelTypes.Voice, leg.To);
		return channel?.DepartmentId == leg.DepartmentId && channel.IsEnabled ? grant : null;
	}

	private async Task<bool> DispatcherCanTakeAsync(HostedVoiceLeg leg, string language)
	{
		var members = await presence.GetRoutableAsync(leg.DepartmentId, clock.GetUtcNow().UtcDateTime);
		return members == null || members.Any(member => !member.LanguageCoverageKnown ||
			member.HasVoiceEndpoint && !member.HasActiveVoiceItem &&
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

	private Task<bool> AppendAsync(HostedVoiceIntakeReceipt receipt, bool requireGrant, CancellationToken token)
	{
		return ledger.TryAppendAsync(new(receipt.Leg.DepartmentId, Key(receipt.Leg.CallSid), receipt.Revision, Seal(EvidencePrefix, receipt))
		{
			InteractionKey = Key(receipt.Leg.CallSid), RecordedOnUtc = receipt.RecordedOnUtc.UtcDateTime
		}, requireGrant ? receipt.ApprovalRevision : null, token);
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
	private static string Key(string callSid) => "voice/" + callSid;
	private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
	public static bool Sid(string value, string prefix) => value is { Length: 34 } &&
		value.StartsWith(prefix, StringComparison.Ordinal) && value.Skip(2).All(char.IsAsciiHexDigit);

	private static bool ValidLeg(HostedVoiceLeg leg) => leg?.DepartmentId > 0 && !string.IsNullOrWhiteSpace(leg.NumberId) &&
		Sid(leg.AccountSid, "AC") && Sid(leg.CallSid, "CA") && leg.AccountSid == NumberProviderConfig.TwilioAccountSid &&
		!string.IsNullOrWhiteSpace(leg.From) && IntakeChannelAddresses.PhoneNumber(leg.From) == leg.From &&
		!string.IsNullOrWhiteSpace(leg.To) && IntakeChannelAddresses.PhoneNumber(leg.To) == leg.To;

	internal static bool ValidProfile(HostedVoiceProfile profile) => profile != null &&
		HostedDispatchAiLanguages.AllowsTranslation(profile.Language, profile.DispatcherLanguage) &&
		profile.Questions is { Length: <= HostedVoiceBranches.MaximumQuestions } &&
		(profile.HasGuidedQuestions
			? Notice(profile.ProcessingNotice, HostedVoiceConsentCopy.Processing(profile.Language)) &&
				Notice(profile.RecordingNotice, HostedVoiceConsentCopy.Recording(profile.Language))
			: profile.ProcessingNotice == null && profile.RecordingNotice == null &&
				(profile.CaptionsNotice != null || profile.SpokenReplyNotice != null)) &&
		(profile.SpokenReplyNotice == null || Notice(profile.SpokenReplyNotice, HostedVoiceConsentCopy.SpokenReplies(profile.Language, profile.HasGuidedQuestions))) &&
		(profile.CaptionsNotice == null || Notice(profile.CaptionsNotice, HostedVoiceConsentCopy.Captions(profile.Language, profile.HasGuidedQuestions))) &&
		profile.Questions.All(q => q?.Key is { Length: > 0 and <= 32 } && q.Key.All(char.IsAsciiLetterOrDigit) &&
			!q.Key.Equals(HostedVoiceBranches.Finish, StringComparison.OrdinalIgnoreCase) &&
			!q.Key.Equals(HostedVoiceBranches.Dispatcher, StringComparison.OrdinalIgnoreCase) && ValidLabel(q.Label) && Audio(q.AudioUrl)) &&
		profile.Questions.Select(q => q.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() == profile.Questions.Length &&
		ValidBranches(profile) && HostedDispatchAiLanguages.AllowsKeyterms(profile.Keyterms);

	private static bool ValidBranches(HostedVoiceProfile profile)
	{
		var reachable = new HashSet<int> { 0 };
		for (var index = 0; index < profile.Questions.Length; index++)
		{
			var question = profile.Questions[index];
			if (!reachable.Contains(index))
				return false;
			if (!question.UsesKeypad)
			{
				if (!ValidDestination(HostedVoiceBranches.Next(profile, index, null), index))
					return false;
				continue;
			}

			if (question.Destination != null || question.Choices.Length > HostedVoiceBranches.MaximumChoices ||
				question.Choices.Any(choice => choice?.Digit is not { Length: 1 } || choice.Digit[0] is < '1' or > '9' ||
					!ValidLabel(choice.Label) || !ValidDestination(choice.Destination, index)) ||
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

	private static bool ValidLabel(string label) => label is { Length: > 0 and <= 120 } &&
		!string.IsNullOrWhiteSpace(label) && !label.Any(char.IsControl);

	private static bool Notice(HostedVoiceNotice notice, string requiredText) =>
		requiredText != null && notice?.Text == requiredText && Audio(notice.AudioUrl);
	private static bool Audio(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
		string.IsNullOrEmpty(uri.UserInfo);
	private sealed record VoiceCallLink(int DepartmentId, int CallId, string CallSid);
}
