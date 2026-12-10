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
	IHostedDispatchVoiceProfileService profileService, Lazy<ICallsService> calls, IIntakeChannelsRepository channels, TimeProvider clock)
	: IHostedDispatchVoiceIntakeService
{
	private const string EvidencePrefix = "resgrid-hosted-guided-voice-v1|";
	private const string LinkPrefix = "resgrid-guided-voice-call-link-v1|";
	private const string AccessPrefix = "resgrid-guided-voice-review-v1|";
	private static readonly JsonSerializerOptions ProfileJson = new(JsonSerializerDefaults.Web);

	public async Task<HostedVoiceIntakeReceipt> OfferAsync(HostedVoiceLeg leg, string language, CancellationToken cancellationToken)
	{
		if (!Enabled || !ValidLeg(leg) || !HostedDispatchAiLanguages.Allows(language))
			return null;

		if (await ReadAsync(leg, cancellationToken) is { } previous)
			return previous.Step == HostedVoiceStep.ProcessingNotice && await MayProcessAsync(previous, cancellationToken) ? previous : null;

		var grant = await GrantAsync(leg, cancellationToken);
		if (grant == null)
			return null;

		var profiles = await profileService.ReadPublishedAsync(leg.DepartmentId, leg.NumberId, cancellationToken) ??
			JsonSerializer.Deserialize<HostedVoiceProfile[]>(HostedDispatchLanguageConfig.ApprovedVoiceProfilesJson, ProfileJson);
		var package = profiles?.Where(candidate => candidate?.DepartmentId == leg.DepartmentId && candidate.NumberId == leg.NumberId)
			.OrderBy(candidate => candidate.Language, StringComparer.Ordinal).ToArray() ?? [];
		var profile = package.SingleOrDefault(candidate => candidate.Language == language);
		if (!ValidProfile(profile))
			return null;

		var digest = HostedDispatchLanguageApprovalChallenge.Digest(package);
		if (grant.Qualification.PublishedProfileReference != digest ||
			await DispatcherCanTakeAsync(leg, language) || await routing.GetItemByExternalReferenceAsync(leg.CallSid) != null)
			return null;

		var now = clock.GetUtcNow();
		var expires = now.AddMinutes(2);
		if (expires > grant.Qualification.ExpiresOnUtc)
			expires = grant.Qualification.ExpiresOnUtc;
		var offer = new HostedVoiceIntakeReceipt(leg, 1, grant.Revision, digest, profile,
			HostedVoiceStep.ProcessingNotice, Token(), 0, expires, now, Answers: []);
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

		var canOfferSpeech = HostedDispatchLanguageConfig.SpokenRepliesEnabled && IntakeConfig.PrivateDeskConferenceEnabled &&
			grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.SpokenReplies) && saved.Profile.SpokenReplyNotice != null;
		var canOfferCaptions = HostedDispatchLanguageConfig.LiveCaptionsEnabled && IntakeConfig.PrivateDeskConferenceEnabled &&
			grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.LiveCaptions) && saved.Profile.CaptionsNotice != null;
		var step = saved.Step switch
		{
			HostedVoiceStep.ProcessingNotice => HostedVoiceStep.RecordingNotice,
			HostedVoiceStep.RecordingNotice when canOfferCaptions => HostedVoiceStep.CaptionsNotice,
			HostedVoiceStep.RecordingNotice when canOfferSpeech => HostedVoiceStep.SpokenReplyNotice,
			HostedVoiceStep.CaptionsNotice when canOfferSpeech => HostedVoiceStep.SpokenReplyNotice,
			_ => HostedVoiceStep.Ready
		};
		var next = Next(saved, step) with { Challenge = Token(), Choice = digit,
			SpokenRepliesAllowed = saved.Step == HostedVoiceStep.SpokenReplyNotice && digit == "1" && canOfferSpeech,
			LiveCaptionsAllowed = saved.LiveCaptionsAllowed || saved.Step == HostedVoiceStep.CaptionsNotice && digit == "1" && canOfferCaptions };
		return await AppendAsync(next, true, cancellationToken) ? next : null;
	}

	public async Task<HostedVoiceIntakeReceipt> AdvanceAsync(HostedVoiceLeg leg, string challenge, CancellationToken cancellationToken)
	{
		var saved = await ReadAsync(leg, cancellationToken);
		if (saved?.Challenge != challenge || saved?.Step != HostedVoiceStep.Answered ||
			saved.Turn + 1 >= saved.Profile.Questions.Length || !await MayProcessAsync(saved, cancellationToken))
			return null;

		var next = Next(saved, HostedVoiceStep.Ready) with { Challenge = Token(), Turn = saved.Turn + 1, Original = null, Audio = null, StreamSid = null };
		return await AppendAsync(next, true, cancellationToken) ? next : null;
	}

	public async Task<HostedVoiceStreamGrant> ClaimAsync(int departmentId, string accountSid, string callSid,
		string streamSid, string challenge, CancellationToken cancellationToken)
	{
		if (!Enabled || departmentId <= 0 || !Sid(accountSid, "AC") || !Sid(callSid, "CA") ||
			!Sid(streamSid, "MZ") || challenge is not { Length: 32 })
			return null;

		var saved = await ReadAsync(departmentId, callSid, cancellationToken);
		if (saved?.Leg.AccountSid != accountSid || saved.Challenge != challenge || saved.Step != HostedVoiceStep.Ready)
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

		var capture = Next(receipt, HostedVoiceStep.Captured) with { Original = original, Audio = audio };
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
		receipt.Step == HostedVoiceStep.Answered && receipt.Turn == receipt.Profile.Questions.Length - 1 &&
		receipt.Answers.All(answer => answer.Translation != null) && await MayProcessAsync(receipt, cancellationToken) &&
		await AppendAsync(Next(receipt, HostedVoiceStep.GuidedCompleted) with { Choice = "GuidedCompleted" }, true, cancellationToken);

	public async Task LinkCallAsync(HostedVoiceIntakeReceipt receipt, int callId, CancellationToken cancellationToken)
	{
		var call = await calls.Value.GetCallByIdAsync(callId, bypassCache: true);
		if (call?.DepartmentId != receipt.Leg.DepartmentId || call.IsDeleted)
			return;

		var link = new VoiceCallLink(receipt.Leg.DepartmentId, callId, receipt.Leg.CallSid);
		var key = $"voiceCall/{callId}";
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var links = await ledger.ReadAsync(link.DepartmentId, key, 64, cancellationToken);
			if (links.Any(entry => Unseal<VoiceCallLink>(LinkPrefix, entry.Evidence) == link))
				return;

			var revision = (links.FirstOrDefault()?.Revision ?? 0) + 1;
			if (await ledger.TryAppendAsync(new(link.DepartmentId, key, revision, Seal(LinkPrefix, link)), null, cancellationToken))
				return;
		}
	}

	public async Task<IReadOnlyList<HostedVoiceIntakeReceipt>> ReviewCallAsync(HostedDispatchLanguageApprovalActor actor, int callId,
		CancellationToken cancellationToken)
	{
		if (!await MayReviewAsync(actor, callId, cancellationToken))
			return null;

		var entries = await ledger.ReadAsync(actor.DepartmentId, $"voiceCall/{callId}", 64, cancellationToken);
		if (entries.Count == 0)
			return null;

		var key = $"voiceRead/{callId}";
		var latest = await ledger.LatestAsync(actor.DepartmentId, key, cancellationToken);
		if (!await ledger.TryAppendAsync(new(actor.DepartmentId, key, (latest?.Revision ?? 0) + 1,
			Seal(AccessPrefix, new { Actor = actor.UserId, RecordedOnUtc = clock.GetUtcNow(), CallId = callId })), null, cancellationToken))
			return null;

		var result = new List<HostedVoiceIntakeReceipt>();
		foreach (var row in entries)
		{
			var link = Unseal<VoiceCallLink>(LinkPrefix, row.Evidence);
			if (link?.DepartmentId != actor.DepartmentId || link.CallId != callId || !Sid(link.CallSid, "CA"))
				throw new CryptographicException("Invalid saved voice report link.");
			var history = await ledger.ReadAsync(actor.DepartmentId, Key(link.CallSid), 32, cancellationToken);
			result.AddRange(history.Reverse().Select(entry => ReadReceipt(entry, actor.DepartmentId, link.CallSid)));
		}
		return result;
	}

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

		var grant = await GrantAsync(receipt.Leg, token);
		if (grant?.Revision != receipt.ApprovalRevision || grant.Qualification.PublishedProfileReference != receipt.ProfileDigest ||
			await DispatcherCanTakeAsync(receipt.Leg, receipt.Profile.Language) ||
			await routing.GetItemByExternalReferenceAsync(receipt.Leg.CallSid) != null)
			return null;
		return grant;
	}

	private async Task<HostedDispatchLanguageReceipt> GrantAsync(HostedVoiceLeg leg, CancellationToken cancellationToken)
	{
		var grant = await approvals.GetCurrentGrantAsync(leg.DepartmentId, leg.NumberId, cancellationToken);
		if (grant?.Purposes.HasFlag(HostedDispatchLanguagePurposes.GuidedVoice) != true || grant.Number != leg.To)
			return null;

		var number = await numbers.GetByNumberAsync(leg.To);
		if (number?.DepartmentId != leg.DepartmentId || number.DepartmentPhoneNumberId != leg.NumberId ||
			number.Status != (int)DepartmentPhoneNumberStatuses.Active || !number.VoiceCapable)
			return null;

		var route = await existingVoiceIntake.CheckVoiceEntryAsync(number, leg.From, clock.GetUtcNow().UtcDateTime);
		if (route?.Route != VoiceIntakeRoutes.PublicVoice || !IntakeConfig.Enabled)
			return null;
		var channel = await channels.GetLiveByAddressAsync((int)IntakeChannelTypes.Voice, leg.To);
		return channel?.DepartmentId == leg.DepartmentId && channel.IsEnabled ? grant : null;
	}

	private async Task<bool> DispatcherCanTakeAsync(HostedVoiceLeg leg, string language)
	{
		var members = await presence.GetRoutableAsync(leg.DepartmentId, clock.GetUtcNow().UtcDateTime);
		return members == null || members.Any(member => member.HasVoiceEndpoint && !member.HasActiveVoiceItem &&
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
		return ledger.TryAppendAsync(new(receipt.Leg.DepartmentId, Key(receipt.Leg.CallSid), receipt.Revision, Seal(EvidencePrefix, receipt)),
			requireGrant ? receipt.ApprovalRevision : null, token);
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

	private static bool Enabled => HostedDispatchLanguageConfig.Enabled && HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled;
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
		Notice(profile.ProcessingNotice, HostedVoiceConsentCopy.Processing(profile.Language)) &&
		Notice(profile.RecordingNotice, HostedVoiceConsentCopy.Recording(profile.Language)) && profile.Questions is { Length: > 0 and <= 4 } &&
		(profile.SpokenReplyNotice == null || Notice(profile.SpokenReplyNotice, HostedVoiceConsentCopy.SpokenReplies(profile.Language))) &&
		(profile.CaptionsNotice == null || Notice(profile.CaptionsNotice, HostedVoiceConsentCopy.Captions(profile.Language))) &&
		profile.Questions.All(q => q?.Key is { Length: > 0 and <= 32 } && q.Key.All(char.IsAsciiLetterOrDigit) &&
			q.Label is { Length: > 0 and <= 120 } && !q.Label.Any(char.IsControl) && Audio(q.AudioUrl)) &&
		profile.Questions.Select(q => q.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() == profile.Questions.Length &&
		HostedDispatchAiLanguages.AllowsKeyterms(profile.Keyterms);

	private static bool Notice(HostedVoiceNotice notice, string requiredText) =>
		requiredText != null && notice?.Text == requiredText && Audio(notice.AudioUrl);
	private static bool Audio(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
		string.IsNullOrEmpty(uri.UserInfo);
	private sealed record VoiceCallLink(int DepartmentId, int CallId, string CallSid);
}
