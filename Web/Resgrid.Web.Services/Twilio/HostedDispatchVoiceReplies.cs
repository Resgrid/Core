using System;
using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;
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
using Resgrid.Services;

namespace Resgrid.Web.Services.Twilio;

public sealed record HostedVoicePlaybackStatus(string Id, HostedVoicePlaybackState State, bool CanCancel);

public sealed record HostedVoiceReplyPreview(string Id, string Translation, DateTimeOffset ExpiresOnUtc);

public sealed class HostedDispatchVoiceReplies(IHostedDispatchVoiceIntakeService intake, IHostedDispatchLanguageApprovalService approvals,
	IHostedDispatchLanguageEvidenceRepository ledger, IDispatcherQueueItemsRepository items, IDispatcherPresenceService presence,
	IDepartmentPhoneNumbersService numbers, IDispatchAccessService access, IDispatcherVoiceProvider carrier,
	IEncryptionService encryption, AzureDispatchSmsTranslator translator, AzureDispatchSpeech speech, TimeProvider clock)
{
	internal const string AudioRoute = "PrivateVoiceReplyAudio";
	private const int AudioPartBytes = 24000;
	private const string Prefix = HostedDispatchEvidenceFormats.VoiceReply;
	private static readonly ResourceManager Resources = new(typeof(DedicatedNumber));

	public async Task<string> NoticeAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale, CancellationToken token) =>
		await CurrentAsync(actor, itemId, token) != null ? Notice(locale) : null;

	public async Task<HostedVoiceReplyPreview> PreviewAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string text, string locale,
		CancellationToken token)
	{
		if (HostedDispatchLanguageConfig.Draining || string.IsNullOrWhiteSpace(text) || text.Length > 300 || ProtectedOutboundGuard.MightContainEnvelope(text))
			return null;
		var current = await CurrentAsync(actor, itemId, token);
		if (current == null)
			return null;

		var id = Guid.NewGuid().ToString("N");
		var now = clock.GetUtcNow();
		var draft = new Reply(id, actor.DepartmentId, itemId, actor.UserId, current.Bridge.ConferenceSid, current.Item.ExternalReference,
			current.Bridge.OwnerLeg, current.Grant.Revision, 1, text, Notice(locale), now.AddMinutes(2),
			OperatorAcknowledgedOnUtc: now, ConfirmedNoImmediateThreat: true, DisclosureVersion: HostedDispatchLanguageDisclosure.Version);
		if (!await AppendAsync(draft, token) || !Matches(current, await CurrentAsync(actor, itemId, token)))
			return null;
		var output = await translator.TranslateRegionalAsync(new(text, current.Receipt.Profile.DispatcherLanguage, current.Receipt.Profile.Language,
			current.Grant.Qualification.AzureTranslatorRegion, id, actor.DepartmentId, HostedDispatchUsageKind.ReplyTranslationCharacters), token);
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
		if (!Bound(draft, current) || draft.ActorId != actor.UserId ||
			!(draft.Revision == 2 || draft is { Playback: HostedVoicePlaybackState.Failed, AudioUrl: null }) ||
			draft.ExpiresOnUtc <= clock.GetUtcNow() ||
			!await carrier.IsConferenceParticipantAsync(draft.ConferenceSid, draft.CallerLeg, token))
			return false;

		var preparing = draft with
		{
			Revision = draft.Revision + 1, Playback = HostedVoicePlaybackState.Preparing,
			PlaybackDeadline = clock.GetUtcNow().AddSeconds(90), PreparationId = Guid.NewGuid().ToString("N")
		};
		Reply ready = null;
		var preserve = false;
		try
		{
			if (!await AppendAsync(preparing, token))
			{
				preserve = true; // A concurrent request may own this preparation revision.
				return false;
			}
			if (!await ClaimPlaybackAsync(preparing, token) || !Matches(current, await CurrentAsync(actor, itemId, token)))
				return false;

			var audio = await ReadClipAsync(preparing, token);
			if (audio == null)
			{
				audio = await speech.SynthesizeAsync(current.Grant.Qualification.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechKey,
					current.Receipt.Profile.Language, preparing.Translation, token, actor.DepartmentId);
				if (audio is not { Length: > 0 } || !Matches(current, await CurrentAsync(actor, itemId, token)) ||
					!await SaveClipAsync(preparing, audio, token))
					return false;
			}

			var url = PartUrl(preparing, 0);
			ready = preparing with { Revision = preparing.Revision + 1, AudioLength = audio.Length, ExpiresOnUtc = clock.GetUtcNow().AddSeconds(25),
				ChunkIndex = 0, Playback = HostedVoicePlaybackState.Requested, AudioUrl = url, AudioDigest = Convert.ToHexString(SHA256.HashData(audio)) };
			if (!await AppendAsync(ready, token) || !Matches(current, await CurrentAsync(actor, itemId, token)))
				return false;
			var latest = await ReadAsync(actor.DepartmentId, itemId, id, token);
			if (latest?.Revision != ready.Revision)
				return false;

			preserve = true;
			var submission = await carrier.AnnounceToParticipantAsync(draft.ConferenceSid, draft.CallerLeg, url, token);
			preserve = submission != DispatcherAnnouncementSubmission.NotSent;
			return preserve;
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Resgrid.Framework.Logging.LogException(ex, "The spoken reply could not be submitted or confirmed.");
			return false;
		}
		finally
		{
			if (!preserve)
				await RetirePreparationAsync(preparing, ready, draft.ExpiresOnUtc);
		}
	}

	public async Task<byte[]> FetchAudioAsync(int departmentId, string itemId, string id, string callSid, CancellationToken token, int? part = null)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var draft = await ReadAsync(departmentId, itemId, id, token);
			if (draft?.Playback is not (HostedVoicePlaybackState.Requested or HostedVoicePlaybackState.Playing) ||
				draft.CallerLeg != callSid || part != draft.ChunkIndex || draft.ExpiresOnUtc <= clock.GetUtcNow())
				return null;

			var current = await CurrentAsync(new(departmentId, draft.ActorId, HostedDispatchLanguageApprovalSurface.Api), itemId, token);
			if (current == null || !Bound(draft, current))
				return null;
			var audio = await ReadClipAsync(draft, token);
			if (audio == null || draft.AudioDigest != Convert.ToHexString(SHA256.HashData(audio)))
				return null;

			var confirmed = draft.Playback == HostedVoicePlaybackState.Playing
				? (await ReadAsync(departmentId, itemId, id, token))?.Revision == draft.Revision
				: await AppendAsync(draft with { Revision = draft.Revision + 1, Playback = HostedVoicePlaybackState.Playing, FetchedOnUtc = clock.GetUtcNow() }, token);
			if (confirmed)
			{
				if (draft.ExpiresOnUtc <= clock.GetUtcNow())
					return null;

				if (draft.ChunkIndex == null)
					return audio;
				var offset = draft.ChunkIndex.Value * AudioPartBytes;
				var count = Math.Min(AudioPartBytes, audio.Length - offset);
				return count > 0 ? audio.AsSpan(offset, count).ToArray() : null;
			}
		}
		return null;
	}

	public async Task<HostedVoicePlaybackStatus> PlaybackAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string id, CancellationToken token)
	{
		if (string.IsNullOrEmpty(id) && actor?.DepartmentId > 0 && Guid.TryParse(itemId, out _))
			id = await ActiveIdAsync(actor.DepartmentId, itemId, token);
		var draft = await OwnedReplyAsync(actor, itemId, id, token);
		if (draft?.Playback == null)
			return null;
		var state = EffectiveState(draft);
		if (state == HostedVoicePlaybackState.Unconfirmed && draft.Playback != state)
			await AppendAsync(draft with { Revision = draft.Revision + 1, Playback = state }, token, requireGrant: false);
		return new(draft.Id, state, state is HostedVoicePlaybackState.Preparing or HostedVoicePlaybackState.Requested or HostedVoicePlaybackState.Playing);
	}

	public async Task<HostedVoicePlaybackStatus> CancelAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string id, CancellationToken token)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var draft = await OwnedReplyAsync(actor, itemId, id, token);
			if (draft?.Playback == null)
				return null;
			var current = EffectiveState(draft);
			var next = current switch
			{
				HostedVoicePlaybackState.Preparing or HostedVoicePlaybackState.Requested =>
					draft.CompletedChunks > 0 ? HostedVoicePlaybackState.Interrupted : HostedVoicePlaybackState.Cancelled,
				HostedVoicePlaybackState.Playing => HostedVoicePlaybackState.InterruptionUnconfirmed,
				_ => current
			};
			if (next == current)
				return new(draft.Id, current, false);
			if (await AppendAsync(draft with { Revision = draft.Revision + 1, Playback = next }, token, requireGrant: false))
				return new(draft.Id, next, false);
		}
		return null;
	}

	internal async Task ObserveAsync(DispatcherQueueItem item, string conferenceSid, string callerLeg, string kind, string announceUrl, CancellationToken token)
	{
		if (item?.IsPrivateVoice != true || string.IsNullOrEmpty(conferenceSid) ||
			(!string.IsNullOrEmpty(callerLeg) && callerLeg != item.ExternalReference))
			return;

		string id;
		if (kind is "announcement-end" or "announcement-fail")
		{
			if (!Uri.TryCreate(announceUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
				!QueryHelpers.ParseQuery(uri.Query).TryGetValue("id", out var values) || values.Count != 1)
				return;
			id = values[0];
		}
		else if (kind == "conference-end" || kind == "participant-leave" && callerLeg == item.ExternalReference)
		{
			id = await ActiveIdAsync(item.DepartmentId, item.DispatcherQueueItemId, token);
		}
		else
			return;

		for (var attempt = 0; attempt < 3; attempt++)
		{
			var draft = await ReadAsync(item.DepartmentId, item.DispatcherQueueItemId, id, token);
			if (draft?.Playback == null || draft.CallerLeg != item.ExternalReference || draft.ConferenceSid != conferenceSid ||
				draft.Playback is HostedVoicePlaybackState.Cancelled or HostedVoicePlaybackState.Failed or HostedVoicePlaybackState.Completed or HostedVoicePlaybackState.Interrupted)
				return;

			HostedVoicePlaybackState result;
			var completedChunks = draft.CompletedChunks;
			if (kind is "announcement-end" or "announcement-fail")
			{
				if (draft.AudioUrl != announceUrl)
					return;
				if (kind == "announcement-fail")
					result = HostedVoicePlaybackState.Failed;
				else if (draft.FetchedOnUtc == null)
					result = HostedVoicePlaybackState.Unconfirmed;
				else if (draft.ChunkIndex.HasValue && MoreAudio(draft))
				{
					completedChunks++;
					if (draft.Playback == HostedVoicePlaybackState.Playing && draft.PlaybackDeadline > clock.GetUtcNow())
					{
						var next = await TryAdvancePartAsync(draft, completedChunks, token);
						if (next == null)
							continue;
						if (next.Value)
							return;
					}
					result = HostedVoicePlaybackState.Interrupted;
				}
				else
				{
					completedChunks++;
					result = HostedVoicePlaybackState.Completed;
				}
			}
			else
			{
				if (draft.Playback == HostedVoicePlaybackState.ConnectionEnded)
					return;
				result = HostedVoicePlaybackState.ConnectionEnded;
			}

			if (await AppendAsync(draft with { Revision = draft.Revision + 1, Playback = result, CompletedChunks = completedChunks }, token, requireGrant: false))
				return;
		}
	}

	// Each part has its own signed fetch and completion URL. The carrier receives the next part only
	// after the previous one ends and the live ownership and consent checks still succeed.
	private async Task<bool?> TryAdvancePartAsync(Reply draft, int completedChunks, CancellationToken token)
	{
		var actor = new HostedDispatchLanguageApprovalActor(draft.DepartmentId, draft.ActorId, HostedDispatchLanguageApprovalSurface.Api);
		var current = await CurrentAsync(actor, draft.ItemId, token);
		if (current == null || !Bound(draft, current))
			return false;
		var index = draft.ChunkIndex.Value + 1;
		var next = draft with
		{
			Revision = draft.Revision + 1, Playback = HostedVoicePlaybackState.Requested, ChunkIndex = index, CompletedChunks = completedChunks,
			FetchedOnUtc = null, AudioUrl = PartUrl(draft, index), ExpiresOnUtc = clock.GetUtcNow().AddSeconds(15)
		};
		if (!await AppendAsync(next, token))
		{
			var latest = await ReadAsync(draft.DepartmentId, draft.ItemId, draft.Id, token);
			return latest?.Revision == draft.Revision ? false : null;
		}

		var saved = await ReadAsync(next.DepartmentId, next.ItemId, next.Id, token);
		if (saved?.Revision != next.Revision)
			return null;
		if (!Matches(current, await CurrentAsync(actor, draft.ItemId, token)) ||
			await carrier.AnnounceToParticipantAsync(next.ConferenceSid, next.CallerLeg, next.AudioUrl, token) == DispatcherAnnouncementSubmission.NotSent)
			await AppendAsync(next with { Revision = next.Revision + 1, Playback = HostedVoicePlaybackState.Interrupted }, token, requireGrant: false);
		return true;
	}

	private static bool MoreAudio(Reply draft) => (draft.ChunkIndex.Value + 1) * AudioPartBytes < (draft.AudioLength ?? draft.Audio?.Length ?? 0);
	private static string PartUrl(Reply draft, int index) =>
		$"{DispatcherVoiceRoutes.BaseUrl}/api/Twilio/{AudioRoute}?department={draft.DepartmentId}&itemId={draft.ItemId}&id={draft.Id}&part={index}";

	private async Task<bool> ClaimPlaybackAsync(Reply draft, CancellationToken token)
	{
		var key = "replyActive/" + draft.ItemId;
		var row = await ledger.LatestAsync(draft.DepartmentId, key, token);
		var current = await ReadAsync(draft.DepartmentId, draft.ItemId, DecodeActive(row), token);
		if (current != null && current.ConferenceSid == draft.ConferenceSid &&
			(current.Playback == null || EffectiveState(current) is HostedVoicePlaybackState.Preparing or HostedVoicePlaybackState.Requested
				or HostedVoicePlaybackState.Playing or HostedVoicePlaybackState.InterruptionUnconfirmed) &&
			draft.Id != current.Id && (current.PlaybackDeadline ?? current.ExpiresOnUtc) > clock.GetUtcNow())
			return false;

		var secured = encryption.Encrypt(ActivePrefix + draft.DepartmentId + "|" + draft.ItemId + "|" + draft.Id);
		if (secured?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			return false;
		return await ledger.TryAppendAsync(new(draft.DepartmentId, key, (row?.Revision ?? 0) + 1, secured)
		{
			InteractionKey = "voice/" + draft.CallerLeg, RecordedOnUtc = clock.GetUtcNow().UtcDateTime
		}, draft.ApprovalRevision, token);
	}

	private async Task<string> ActiveIdAsync(int department, string itemId, CancellationToken token) =>
		DecodeActive(await ledger.LatestAsync(department, "replyActive/" + itemId, token));

	private const string ActivePrefix = "resgrid-voice-active-v1|";

	private string DecodeActive(HostedDispatchLanguageEvidenceRow row)
	{
		if (row == null)
			return null;
		var context = ActivePrefix + row.DepartmentId + "|" + row.SubjectKey["replyActive/".Length..] + "|";
		var clear = row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		return clear?.StartsWith(context, StringComparison.Ordinal) == true ? clear[context.Length..] : null;
	}

	private async Task<Reply> OwnedReplyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string id, CancellationToken token)
	{
		if (actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId) || !Guid.TryParse(itemId, out _) ||
			!await access.CanUseDispatchAsync(actor.DepartmentId, actor.UserId))
			return null;
		var item = await items.GetItemAsync(itemId);
		var reply = item?.IsPrivateVoice == true && item.DepartmentId == actor.DepartmentId && item.AssignedUserId == actor.UserId
			? await ReadAsync(actor.DepartmentId, itemId, id, token) : null;
		return reply?.ActorId == actor.UserId && reply.CallerLeg == item.ExternalReference ? reply : null;
	}

	private HostedVoicePlaybackState EffectiveState(Reply draft) =>
		HostedVoicePlayback.EffectiveState(draft.Playback.Value, draft.PlaybackDeadline, clock.GetUtcNow());

	private async Task RetirePreparationAsync(Reply preparing, Reply ready, DateTimeOffset draftExpiry)
	{
		using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		try
		{
			var latest = await ReadAsync(preparing.DepartmentId, preparing.ItemId, preparing.Id, reconcile.Token);
			if (latest?.PreparationId != preparing.PreparationId)
				return;
			if (latest.Revision == preparing.Revision && latest.Playback == HostedVoicePlaybackState.Preparing ||
				ready != null && latest.Revision == ready.Revision && latest.Playback == HostedVoicePlaybackState.Requested)
				await AppendAsync(latest with { Revision = latest.Revision + 1, Playback = HostedVoicePlaybackState.Failed,
					AudioUrl = null, AudioLength = null, ExpiresOnUtc = draftExpiry }, reconcile.Token, requireGrant: false);
		}
		catch (Exception error)
		{
			Resgrid.Framework.Logging.LogException(error, "The unsent spoken reply could not be retired.");
		}
	}

	public async Task<bool> OriginalOnlyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var current = await CurrentAsync(actor, itemId, token);
		if (current == null)
			return false;
		var id = await ActiveIdAsync(actor.DepartmentId, itemId, token);
		if (id != null)
			await CancelAsync(actor, itemId, id, token);
		return await intake.StopAsync(current.Receipt with { Choice = "DispatcherOriginalOnly" }, token);
	}

	internal async Task<ReplyAccess> CurrentAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token,
		bool captions = false)
	{
		if (!HostedDispatchLanguageConfig.Enabled || !IntakeConfig.PrivateDeskConferenceEnabled ||
			!(captions ? HostedDispatchLanguageConfig.LiveCaptionsEnabled : HostedDispatchLanguageConfig.SpokenRepliesEnabled) ||
			actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId) || !Guid.TryParse(itemId, out _) ||
			!await access.CanUseDispatchAsync(actor.DepartmentId, actor.UserId) ||
			!Uri.TryCreate(DispatcherVoiceRoutes.BaseUrl, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps)
			return null;

		var item = await items.GetItemAsync(itemId);
		if (item?.IsPrivateVoice != true || item.DepartmentId != actor.DepartmentId ||
			!string.Equals(item.AssignedUserId, actor.UserId, StringComparison.OrdinalIgnoreCase) ||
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
		var consentMinutes = Math.Clamp(HostedDispatchLanguageConfig.LiveAssistanceConsentMinutes, 1, 240);
		if (receipt?.IsLiveAssistanceReady != true || !(captions ? receipt.LiveCaptionsAllowed : receipt.SpokenRepliesAllowed) ||
			receipt.RecordedOnUtc.AddMinutes(consentMinutes) <= clock.GetUtcNow() || receipt.Profile.Language != item.ReporterLanguage)
			return null;

		var grant = await approvals.GetCurrentGrantAsync(item.DepartmentId, number.DepartmentPhoneNumberId, token);
		if (grant == null || grant.Revision < receipt.ApprovalRevision ||
			!grant.Purposes.HasFlag(captions
				? HostedDispatchLanguagePurposes.LiveCaptions : HostedDispatchLanguagePurposes.SpokenReplies) ||
			await approvals.HasWithdrawalSinceAsync(item.DepartmentId, receipt.ApprovalRevision, grant.Revision, token))
			return null;
		if (captions
			? !string.Equals(grant.Qualification.DeepgramRegion, HostedDispatchLanguageConfig.DeepgramRegion, StringComparison.OrdinalIgnoreCase) ||
				string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.DeepgramKey)
			: !string.Equals(grant.Qualification.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechRegion, StringComparison.OrdinalIgnoreCase) ||
				string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.AzureSpeechKey))
			return null;
		var board = await presence.GetDeskAsync(actor.DepartmentId, clock.GetUtcNow().UtcDateTime);
		var owner = board?.Members.FirstOrDefault(member => string.Equals(member.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase));
		if (owner is not { IsOnDuty: true, LanguageCoverageKnown: true } ||
			DispatcherLanguageRules.Weight(owner.LanguageProfile, DispatcherQueueItemKinds.Voice, receipt.Profile.Language) > 0)
			return null;

		return new(item, bridge, grant, receipt);
	}

	private async Task<bool> SaveClipAsync(Reply draft, byte[] audio, CancellationToken token)
	{
		var key = ClipKey(draft);
		var secured = encryption.Encrypt(ClipContext(draft) + Convert.ToBase64String(audio));
		if (secured?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			return false;
		return await ledger.TryAppendAsync(new(draft.DepartmentId, key, 1, secured)
		{
			InteractionKey = "voice/" + draft.CallerLeg, RecordedOnUtc = clock.GetUtcNow().UtcDateTime
		}, draft.ApprovalRevision, token);
	}

	private async Task<byte[]> ReadClipAsync(Reply draft, CancellationToken token)
	{
		if (draft.Audio != null)
			return draft.Audio;
		var row = await ledger.LatestAsync(draft.DepartmentId, ClipKey(draft), token);
		var plain = row?.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		var context = ClipContext(draft);
		if (plain?.StartsWith(context, StringComparison.Ordinal) != true)
			return null;
		var audio = Convert.FromBase64String(plain[context.Length..]);
		return audio.Length > 0 && (!draft.AudioLength.HasValue || audio.Length == draft.AudioLength) ? audio : null;
	}

	private static string ClipKey(Reply draft) => $"voiceClip/{draft.ItemId}/{draft.Id}";
	private static string ClipContext(Reply draft) => $"{Prefix}audio|{draft.DepartmentId}|{draft.ItemId}|{draft.Id}|";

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

	private Task<bool> AppendAsync(Reply item, CancellationToken token, bool requireGrant = true)
	{
		var sealedDraft = encryption.Encrypt(Prefix + JsonSerializer.Serialize(item));
		if (sealedDraft?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("The voice reply could not be sealed.");
		return ledger.TryAppendAsync(new(item.DepartmentId, Key(item.ItemId, item.Id), item.Revision, sealedDraft)
		{
			InteractionKey = "voice/" + item.CallerLeg, RecordedOnUtc = clock.GetUtcNow().UtcDateTime
		}, requireGrant ? item.ApprovalRevision : null, token);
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
		string Translation = null, byte[] Audio = null, DateTimeOffset? FetchedOnUtc = null, HostedVoicePlaybackState? Playback = null,
		DateTimeOffset? PlaybackDeadline = null, string AudioUrl = null, string AudioDigest = null, int? ChunkIndex = null, int CompletedChunks = 0, int? AudioLength = null,
		string PreparationId = null,
		[property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
		DateTimeOffset? OperatorAcknowledgedOnUtc = null,
		[property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
		bool? ConfirmedNoImmediateThreat = null,
		[property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
		string DisclosureVersion = null);
}
