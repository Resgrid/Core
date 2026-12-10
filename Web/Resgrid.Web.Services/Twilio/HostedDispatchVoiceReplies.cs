using System;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Localization;
using Resgrid.Localization.Areas.User.Department;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Web.Services.Twilio;

public sealed record HostedVoiceReplyPreview(string Id, string Translation, DateTimeOffset ExpiresOnUtc);

public sealed class HostedDispatchVoiceReplies(IHostedDispatchVoiceIntakeService intake, IHostedDispatchLanguageApprovalService approvals,
	IHostedDispatchLanguageEvidenceRepository ledger, IDispatcherQueueItemsRepository items, IDispatcherPresenceService presence,
	IDepartmentPhoneNumbersService numbers, IDispatchAccessService access, IDispatcherVoiceProvider carrier,
	IEncryptionService encryption, AzureDispatchSmsTranslator translator, AzureDispatchSpeech speech, TimeProvider clock)
{
	internal const string AudioRoute = "PrivateVoiceReplyAudio";
	private const string Prefix = "resgrid-dispatch-voice-reply-v1|";
	private static readonly ResourceManager Resources = new(typeof(DedicatedNumber));

	public async Task<string> NoticeAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale, CancellationToken token) =>
		await CurrentAsync(actor, itemId, token) != null ? Notice(locale) : null;

	public async Task<HostedVoiceReplyPreview> PreviewAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string text, string locale,
		CancellationToken token)
	{
		if (string.IsNullOrWhiteSpace(text) || text.Length > 300 || ProtectedOutboundGuard.MightContainEnvelope(text))
			return null;
		var current = await CurrentAsync(actor, itemId, token);
		if (current == null)
			return null;

		var id = Guid.NewGuid().ToString("N");
		var draft = new Reply(id, actor.DepartmentId, itemId, actor.UserId, current.Bridge.ConferenceSid, current.Item.ExternalReference,
			current.Bridge.OwnerLeg, current.Grant.Revision, 1, text, Notice(locale), clock.GetUtcNow().AddMinutes(2));
		if (!await AppendAsync(draft, token) || !Matches(current, await CurrentAsync(actor, itemId, token)))
			return null;
		var output = await translator.TranslateRegionalAsync(new(text, current.Receipt.Profile.DispatcherLanguage, current.Receipt.Profile.Language,
			current.Grant.Qualification.AzureTranslatorRegion, id), token);
		if (string.IsNullOrWhiteSpace(output) || output.Length > 300 || !Matches(current, await CurrentAsync(actor, itemId, token)))
			return null;

		return await AppendAsync(draft with { Revision = 2, Translation = output }, token) ? new(id, output, draft.ExpiresOnUtc) : null;
	}

	public async Task<bool> SpeakAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string id, CancellationToken token)
	{
		var current = await CurrentAsync(actor, itemId, token);
		if (current == null)
			return false;
		var draft = await ReadAsync(actor.DepartmentId, itemId, id, token);
		if (!Bound(draft, current) || draft.ActorId != actor.UserId || draft.Revision != 2 || draft.ExpiresOnUtc <= clock.GetUtcNow() ||
			!await carrier.IsConferenceParticipantAsync(draft.ConferenceSid, draft.CallerLeg, token))
			return false;

		var requested = draft with { Revision = 3 };
		if (!await AppendAsync(requested, token) || !Matches(current, await CurrentAsync(actor, itemId, token)))
			return false;

		var audio = await speech.SynthesizeAsync(current.Grant.Qualification.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechKey,
			current.Receipt.Profile.Language, requested.Translation, token);
		if (audio == null || !Matches(current, await CurrentAsync(actor, itemId, token)))
			return false;

		var ready = requested with { Revision = 4, Audio = audio, ExpiresOnUtc = clock.GetUtcNow().AddSeconds(25) };
		if (!await AppendAsync(ready, token) || !Matches(current, await CurrentAsync(actor, itemId, token)))
			return false;

		var url = $"{DispatcherVoiceRoutes.BaseUrl}/api/Twilio/{AudioRoute}?department={actor.DepartmentId}&itemId={itemId}&id={id}";
		return await carrier.AnnounceToParticipantAsync(draft.ConferenceSid, draft.CallerLeg, url, token);
	}

	public async Task<byte[]> FetchAudioAsync(int departmentId, string itemId, string id, string callSid, CancellationToken token)
	{
		var draft = await ReadAsync(departmentId, itemId, id, token);
		if (draft?.Revision is not (4 or 5) || draft.Audio == null || draft.CallerLeg != callSid || draft.ExpiresOnUtc <= clock.GetUtcNow())
			return null;

		var current = await CurrentAsync(new(departmentId, draft.ActorId, HostedDispatchLanguageApprovalSurface.Api), itemId, token);
		if (current == null || !Bound(draft, current))
			return null;

		// Carrier request and audio retrieval are separate evidence. A retrieval does not claim the caller heard the clip.
		if (draft.Revision == 4 && !await AppendAsync(draft with { Revision = 5, FetchedOnUtc = clock.GetUtcNow() }, token))
			return null;
		return draft.Audio;
	}

	public async Task<bool> OriginalOnlyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var current = await CurrentAsync(actor, itemId, token);
		return current != null && await intake.StopAsync(current.Receipt with { Choice = "DispatcherOriginalOnly" }, token);
	}

	internal async Task<ReplyAccess> CurrentAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token,
		bool captions = false)
	{
		if (!HostedDispatchLanguageConfig.Enabled || !(captions ? HostedDispatchLanguageConfig.LiveCaptionsEnabled : HostedDispatchLanguageConfig.SpokenRepliesEnabled) ||
			actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId) || !Guid.TryParse(itemId, out _) ||
			!await access.CanUseDispatchAsync(actor.DepartmentId, actor.UserId) ||
			!Uri.TryCreate(DispatcherVoiceRoutes.BaseUrl, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps)
			return null;

		var item = await items.GetItemAsync(itemId);
		if (item?.IsPrivateVoice != true || item.DepartmentId != actor.DepartmentId || item.AssignedUserId != actor.UserId ||
			item.State != (int)DispatcherQueueItemStates.Accepted || item.PrivateVoiceConferenceState == null ||
			item.PrivateVoiceHandoffExpiresOn > clock.GetUtcNow().UtcDateTime)
			return null;
		var bridge = JsonSerializer.Deserialize<PrivateVoiceConference>(item.PrivateVoiceConferenceState);
		if (bridge is not { Ended: false, CallerJoined: true, OwnerJoined: true, ConferenceSid: not null })
			return null;

		var number = await numbers.GetByNumberAsync(item.TargetAddress);
		if (number?.DepartmentId != actor.DepartmentId || number.Status != (int)DepartmentPhoneNumberStatuses.Active)
			return null;
		var leg = new HostedVoiceLeg(item.DepartmentId, number.DepartmentPhoneNumberId, NumberProviderConfig.TwilioAccountSid,
			item.ExternalReference, item.SourceAddress, item.TargetAddress);
		var receipt = await intake.ReadAsync(leg, token);
		if (receipt?.Step != HostedVoiceStep.GuidedCompleted || !(captions ? receipt.LiveCaptionsAllowed : receipt.SpokenRepliesAllowed) ||
			receipt.RecordedOnUtc.AddMinutes(15) <= clock.GetUtcNow() || receipt.Profile.Language != item.ReporterLanguage)
			return null;

		var grant = await approvals.GetCurrentGrantAsync(item.DepartmentId, number.DepartmentPhoneNumberId, token);
		if (grant?.Revision != receipt.ApprovalRevision || !grant.Purposes.HasFlag(captions
				? HostedDispatchLanguagePurposes.LiveCaptions : HostedDispatchLanguagePurposes.SpokenReplies))
			return null;
		if (captions
			? !string.Equals(grant.Qualification.DeepgramRegion, HostedDispatchLanguageConfig.DeepgramRegion, StringComparison.OrdinalIgnoreCase) ||
				string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.DeepgramKey)
			: !string.Equals(grant.Qualification.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechRegion, StringComparison.OrdinalIgnoreCase) ||
				string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.AzureSpeechKey))
			return null;
		var board = await presence.GetDeskAsync(actor.DepartmentId, clock.GetUtcNow().UtcDateTime);
		var owner = board?.Members.FirstOrDefault(member => member.UserId == actor.UserId);
		if (owner?.IsOnDuty != true || DispatcherLanguageRules.Weight(owner.LanguageProfile, DispatcherQueueItemKinds.Voice, receipt.Profile.Language) > 0)
			return null;

		return new(item, bridge, grant, receipt);
	}

	private async Task<Reply> ReadAsync(int dept, string itemId, string id, CancellationToken token)
	{
		if (dept <= 0 || !Guid.TryParse(itemId, out _) || !Guid.TryParseExact(id, "N", out _))
			return null;
		var row = await ledger.LatestAsync(dept, Key(itemId, id), token);
		if (row?.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			return null;
		var clear = encryption.Decrypt(row.Evidence);
		if (clear?.StartsWith(Prefix, StringComparison.Ordinal) != true)
			return null;
		var draft = JsonSerializer.Deserialize<Reply>(clear[Prefix.Length..]);
		return draft?.DepartmentId == dept && draft.ItemId == itemId && draft.Id == id && draft.Revision == row.Revision ? draft : null;
	}

	private Task<bool> AppendAsync(Reply item, CancellationToken token)
	{
		var sealedDraft = encryption.Encrypt(Prefix + JsonSerializer.Serialize(item));
		if (sealedDraft?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("The voice reply could not be sealed.");
		return ledger.TryAppendAsync(new(item.DepartmentId, Key(item.ItemId, item.Id), item.Revision, sealedDraft), item.ApprovalRevision, token);
	}

	private static string Notice(string requested)
	{
		var language = requested?.Split('-', 2)[0].ToLowerInvariant() ?? "en";
		if (!SupportedLocales.SupportedLanguagesMap.ContainsKey(language))
			language = "en";
		return Resources.GetString("VoiceReply.OperatorNotice", CultureInfo.GetCultureInfo(language));
	}

	private static bool Bound(Reply draft, ReplyAccess current) => draft != null && draft.ActorId == current.Item.AssignedUserId &&
		draft.ConferenceSid == current.Bridge.ConferenceSid && draft.CallerLeg == current.Item.ExternalReference &&
		draft.DispatcherLeg == current.Bridge.OwnerLeg && draft.ApprovalRevision == current.Grant.Revision;

	private static bool Matches(ReplyAccess old, ReplyAccess current) => current != null &&
		old.Item.AssignedUserId == current.Item.AssignedUserId && old.Bridge == current.Bridge &&
		old.Grant.Revision == current.Grant.Revision && old.Receipt.Revision == current.Receipt.Revision;

	private static string Key(string itemId, string id) => $"voiceReply/{itemId}/{id}";
	internal sealed record ReplyAccess(DispatcherQueueItem Item, PrivateVoiceConference Bridge, HostedDispatchLanguageReceipt Grant,
		HostedVoiceIntakeReceipt Receipt);
	private sealed record Reply(string Id, int DepartmentId, string ItemId, string ActorId, string ConferenceSid, string CallerLeg,
		string DispatcherLeg, int ApprovalRevision, int Revision, string Original, string Notice, DateTimeOffset ExpiresOnUtc,
		string Translation = null, byte[] Audio = null, DateTimeOffset? FetchedOnUtc = null);
}
