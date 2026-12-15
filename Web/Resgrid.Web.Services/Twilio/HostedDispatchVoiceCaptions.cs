using System;
using System.Collections.Generic;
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
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Web.Services.Twilio;

public sealed record HostedLiveCaptionStatus(string Notice, bool Active, bool Ended, IReadOnlyList<HostedLiveCaption> Captions,
	string SessionId = null, int Revision = 0, bool HasMore = false, HostedLiveCaption Provisional = null, string RenderReceipt = null);

public sealed class HostedDispatchVoiceCaptions(HostedDispatchVoiceReplies access, IHostedDispatchVoiceIntakeService intake,
	IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption, IDispatcherVoiceProvider carrier,
	AzureDispatchSmsTranslator translator, IHostedDispatchCaptionArchive archive, ICacheProvider cache, TimeProvider clock,
	IEventAggregator eventAggregator, IHostedDispatchVoiceProfileService profiles = null)
{
	internal const string MediaRoute = "PrivateVoiceCaptionsMedia";
	internal static Uri MediaUrl => HostedDispatchVoiceCallFlow.WebSocketUrl(MediaRoute);
	private const string Prefix = "resgrid-hosted-live-captions-v1|";
	private const string RenderPrefix = Prefix + "rendered|";
	private static readonly ResourceManager Resources = new(typeof(DedicatedNumber));
	private static readonly TimeSpan PendingStreamLifetime = TimeSpan.FromSeconds(15);

	public async Task<HostedLiveCaptionStatus> StatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale,
		string sessionId, int? afterRevision, CancellationToken token)
	{
		var allowed = await access.CurrentAsync(actor, itemId, token, captions: true);
		if (allowed == null)
			return new(null, false, false, []);

		var session = await ReadAsync(actor.DepartmentId, itemId, token);
		if (!Bound(session, allowed) || session.ActorId != actor.UserId)
			return new(Notice(locale), false, false, []);

		const int pageSize = 32;
		var cursor = session.Id == sessionId ? Math.Max(0, afterRevision.GetValueOrDefault()) : 0;
		var rows = afterRevision.HasValue
			? await ledger.ReadAfterAsync(actor.DepartmentId, SegmentKey(session), cursor, pageSize + 1, token)
			: (await ledger.ReadAsync(actor.DepartmentId, SegmentKey(session), pageSize, token)).Reverse().ToArray();
		var page = rows.Take(pageSize).ToArray();
		var revision = page.LastOrDefault()?.Revision ?? cursor;
		var captions = page.Select(row => Decode<HostedLiveCaption>(row.Evidence,
			HostedDispatchCaptionArchive.MediaContext(row.DepartmentId, row.SubjectKey, row.Revision)))
			.Where(row => row != null).GroupBy(row => row.Index).Select(group => group.Last()).ToArray();
		var ended = !await HasMediaAsync(session, token);
		var hasMore = rows.Count > pageSize;
		var provisional = !ended && !hasMore && cache.IsConnected()
			? Decode<HostedLiveCaption>(await cache.GetStringAsync(ProvisionalKey(session)), ProvisionalKey(session)) : null;
		if (provisional != null)
		{
			var final = await ledger.LatestAsync(actor.DepartmentId, SegmentKey(session), token);
			if (final != null && Decode<HostedLiveCaption>(final.Evidence, HostedDispatchCaptionArchive.MediaContext(
				final.DepartmentId, final.SubjectKey, final.Revision))?.Index >= provisional.Index)
				provisional = null;
		}
		if (await CurrentAsync(session, token) == null)
			return new(Notice(locale), false, false, []);
		var receipt = captions.Length == 0 ? null : Encode(new RenderReceipt(actor.DepartmentId, actor.UserId, itemId,
			session.Id, page[0].Revision, revision, clock.GetUtcNow().AddSeconds(45)), RenderPrefix);
		return new(Notice(locale), !ended && session.StreamSid != null, ended, captions, session.Id, revision, hasMore, provisional, receipt);
	}

	public async Task<bool> AcknowledgeRenderAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string receipt, CancellationToken token)
	{
		if (receipt is not { Length: > 0 and <= 2048 } || !Guid.TryParse(itemId, out _))
			return false;
		RenderReceipt rendered;
		try
		{
			rendered = Decode<RenderReceipt>(receipt, RenderPrefix);
		}
		catch (Exception ex) when (ex is FormatException or CryptographicException)
		{
			return false;
		}
		if (rendered == null || rendered.DepartmentId != actor.DepartmentId || rendered.ActorId != actor.UserId ||
			rendered.ItemId != itemId || rendered.ExpiresOnUtc <= clock.GetUtcNow())
			return false;
		var session = await ReadAsync(actor.DepartmentId, itemId, token);
		if (session?.Id != rendered.SessionId || !string.Equals(session.ActorId, actor.UserId, StringComparison.OrdinalIgnoreCase) || await CurrentAsync(session, token) == null)
			return false;

		var key = $"captionDisplay/{session.Id}/{rendered.FirstRevision}/{rendered.LastRevision}";
		var proof = Encode(rendered with { AcknowledgedOnUtc = clock.GetUtcNow() },
			HostedDispatchCaptionArchive.MediaContext(actor.DepartmentId, key, 1));
		return await ledger.TryAppendAsync(Evidence(session, key, 1, proof), session.ApprovalRevision, token)
			|| await ledger.LatestAsync(actor.DepartmentId, key, token) != null;
	}

	public async Task<bool> StartAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale, CancellationToken token)
	{
		if (HostedDispatchLanguageConfig.Draining)
			return false;
		var allowed = await access.CurrentAsync(actor, itemId, token, captions: true);
		if (allowed == null || MediaUrl is not { } url ||
			!await carrier.IsConferenceParticipantAsync(allowed.Bridge.ConferenceSid, allowed.Item.ExternalReference, token))
			return false;

		var current = await ReadAsync(actor.DepartmentId, itemId, token);
		if (Bound(current, allowed) && await HasMediaAsync(current, token))
			return current.StreamSid != null || current.CarrierAccepted;
		var now = clock.GetUtcNow();
		var maxMinutes = Math.Clamp(HostedDispatchLanguageConfig.LiveCaptionMaxDurationMinutes, 1, 120);
		var next = new CaptionSession(actor.DepartmentId, itemId, actor.UserId, allowed.Item.ExternalReference,
			allowed.Bridge.ConferenceSid, allowed.Bridge.OwnerLeg, allowed.Grant.Revision, allowed.Receipt.Revision,
			(current?.Revision ?? 0) + 1, Guid.NewGuid().ToString("N"), Notice(locale), now.AddMinutes(maxMinutes),
			ConnectByUtc: now + PendingStreamLifetime, OperatorAcknowledgedOnUtc: now, ConfirmedNoImmediateThreat: true,
			DisclosureVersion: HostedDispatchLanguageDisclosure.Version);
		if (!await StoreAsync(next, token, requireGrant: true))
			return false;
		var confirmed = false;
		try
		{
			if (!await archive.RegisterAsync(next.DepartmentId, next.ApprovalRevision, new(next.Id, next.CallerLeg,
				allowed.Receipt.Profile.Language, allowed.Receipt.Profile.DispatcherLanguage, now, next.OperatorNotice), token) ||
				!await carrier.StartInboundStreamAsync(next.CallerLeg, url.AbsoluteUri, next.DepartmentId, itemId, next.Id, token))
				return false;
			if (await StoreAsync(next with { Revision = next.Revision + 1, CarrierAccepted = true }, token, requireGrant: true))
				return confirmed = true;
			var latest = await ReadAsync(next.DepartmentId, next.ItemId, token);
			confirmed = latest?.Id == next.Id && IsOpen(latest) && (latest.StreamSid != null || latest.CarrierAccepted);
			return confirmed;
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Resgrid.Framework.Logging.LogStructuredError(error, "{Operation} could not start captions for queue item {ItemId} in department {DepartmentId}.",
				nameof(StartAsync), itemId, next.DepartmentId);
			return false;
		}
		finally
		{
			if (!confirmed)
			{
				try
				{
					using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
					await EndAsync(next, cleanup.Token, pendingOnly: true);
				}
				catch (Exception error)
				{
					Resgrid.Framework.Logging.LogWarning("Pending caption session cleanup failed (" + error.GetType().Name + ").");
				}
			}
		}
	}

	internal async Task<CaptionPermission> ClaimAsync(int department, string itemId, string challenge, string account, string caller,
		string stream, CancellationToken token)
	{
		if (string.IsNullOrEmpty(account) || account != NumberProviderConfig.TwilioAccountSid ||
			!Resgrid.Services.HostedDispatchVoiceIntakeService.Sid(stream, "MZ"))
			return null;
		var session = await ReadAsync(department, itemId, token);
		if (session is not { StreamSid: null } || !IsOpen(session) ||
			session.Id != challenge || session.CallerLeg != caller)
			return null;
		var current = await CurrentAsync(session, token);
		if (current == null)
			return null;

		for (var attempt = 0; attempt < 2; attempt++)
		{
			var allowKeyterms = current.Grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.RecognitionKeywords);
			var claimed = session with
			{
				Revision = session.Revision + 1, StreamSid = stream, MediaClaimedOnUtc = clock.GetUtcNow(),
				RequestedKeyterms = allowKeyterms ? profiles == null
					? HostedVoiceProfiles.RecognitionTerms(current.Receipt.Profile, current.Receipt.Site, null, clock.GetUtcNow())
					: await profiles.EffectiveRecognitionTermsAsync(department, current.Receipt.Profile, current.Receipt.Site, null, clock.GetUtcNow(), token)
					: []
			};
			if (await ledger.TryAppendBeforeAsync(SessionRow(claimed), session.ApprovalRevision, ConnectionDeadline(session).UtcDateTime, token))
				return new(claimed, current.Receipt.Profile, current.Grant.Qualification.DeepgramRegion,
					current.Grant.Qualification.AzureTranslatorRegion, current.Receipt.Site, allowKeyterms);
			session = await ReadAsync(department, itemId, token);
			if (session is not { StreamSid: null, CarrierAccepted: true } || session.Id != challenge || !IsOpen(session))
				return null;
		}
		return null;
	}

	internal async Task<bool> IsCurrentAsync(CaptionSession session, CancellationToken token)
	{
		var latest = await ReadAsync(session.DepartmentId, session.ItemId, token);
		return latest is { Ended: false } && latest.Revision == session.Revision && latest.ExpiresOnUtc > clock.GetUtcNow() &&
			await CurrentAsync(latest, token) != null;
	}

	internal async Task StoreSegmentAsync(CaptionPermission stream, int index, DispatchSpeechSegment segment, CancellationToken token)
	{
		if (!await IsCurrentAsync(stream.Session, token))
			return;
		if (segment.Text.Length > 4096)
			return;

		var key = SegmentKey(stream.Session);
		var original = new HostedLiveCaption(index, segment.StartSeconds, segment.Text, null, segment.Confidence, segment.StartSeconds + segment.DurationSeconds);
		var revision = (await ledger.LatestAsync(stream.Session.DepartmentId, key, token))?.Revision + 1 ?? 1;
		if (!await ledger.TryAppendAsync(Evidence(stream.Session, key, revision, Encode(original, HostedDispatchCaptionArchive.MediaContext(stream.Session.DepartmentId, key, revision))), stream.Session.ApprovalRevision, token) ||
			!await IsCurrentAsync(stream.Session, token))
			return;
		await NotifyAsync(stream.Session, revision);
		var text = await translator.TranslateRegionalAsync(new(segment.Text, stream.Profile.Language, stream.Profile.DispatcherLanguage,
			stream.TranslatorRegion, Guid.NewGuid().ToString("N"), stream.Session.DepartmentId, HostedDispatchUsageKind.CaptionTranslationCharacters), token);
		if (text is { Length: > 0 and <= 4096 } && !string.IsNullOrWhiteSpace(text) && await IsCurrentAsync(stream.Session, token) &&
			await ledger.TryAppendAsync(Evidence(stream.Session, key, revision + 1, Encode(original with { Translation = text },
				HostedDispatchCaptionArchive.MediaContext(stream.Session.DepartmentId, key, revision + 1))), stream.Session.ApprovalRevision, token))
			await NotifyAsync(stream.Session, revision + 1);
	}

	private async Task NotifyAsync(CaptionSession session, int revision)
	{
		try
		{
			await eventAggregator.SendMessageAsync(new DispatcherDeskUpdatedEvent
			{
				DepartmentId = session.DepartmentId,
				UserId = session.ActorId,
				Payload = $"{DispatcherDeskUpdatedEvent.CaptionReadySignal}:{session.Id}:{revision}"
			});
		}
		catch (Exception ex)
		{
			Resgrid.Framework.Logging.LogException(ex, "Could not signal new private dispatch captions.");
		}
	}

	internal async Task StoreProvisionalAsync(CaptionPermission stream, int index, DispatchSpeechSegment segment, CancellationToken token)
	{
		if (segment.Text.Length > 4096 || !cache.IsConnected() || !await IsCurrentAsync(stream.Session, token))
			return;

		var key = ProvisionalKey(stream.Session);
		var preview = new HostedLiveCaption(index, segment.StartSeconds, segment.Text, null, segment.Confidence,
			segment.StartSeconds + segment.DurationSeconds);
		await cache.SetStringAsync(key, Encode(preview, key), TimeSpan.FromSeconds(8));
	}

	internal Task<bool> StoreAudioAsync(CaptionSession session, int sequence, byte[] audio, CancellationToken token)
	{
		var key = HostedDispatchCaptionArchive.AudioKey(session.Id);
		return ledger.TryAppendAsync(Evidence(session, key, sequence,
			Encode(audio, HostedDispatchCaptionArchive.MediaContext(session.DepartmentId, key, sequence))), null, token);
	}

	public async Task<bool> StopAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var allowed = await access.CurrentAsync(actor, itemId, token, captions: true);
		if (allowed == null)
			return false;
		var current = await ReadAsync(actor.DepartmentId, itemId, token);
		if (Bound(current, allowed))
			await EndAsync(current, token);
		return await intake.StopAsync(allowed.Receipt with { Choice = "DispatcherOriginalOnly" }, token);
	}

	internal async Task EndAsync(CaptionSession session, CancellationToken token, bool pendingOnly = false)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var current = await ReadAsync(session.DepartmentId, session.ItemId, token);
			if (current?.Id != session.Id || current.Ended || pendingOnly && current.StreamSid != null)
				return;
			if (await StoreAsync(current with { Revision = current.Revision + 1, Ended = true }, token, false))
				return;
		}
	}

	private async Task<HostedDispatchVoiceReplies.ReplyAccess> CurrentAsync(CaptionSession session, CancellationToken token)
	{
		var actor = new HostedDispatchLanguageApprovalActor(session.DepartmentId, session.ActorId, HostedDispatchLanguageApprovalSurface.Api);
		var current = await access.CurrentAsync(actor, session.ItemId, token, captions: true);
		return Bound(session, current) && (session.RequestedKeyterms is not { Length: > 0 } ||
			current.Grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.RecognitionKeywords)) ? current : null;
	}

	private async Task<CaptionSession> ReadAsync(int department, string itemId, CancellationToken token)
	{
		if (department <= 0 || !Guid.TryParse(itemId, out _))
			return null;
		var row = await ledger.LatestAsync(department, "captions/" + itemId, token);
		var value = Decode<CaptionSession>(row?.Evidence);
		return value?.DepartmentId == department && value.ItemId == itemId && value.Revision == row.Revision ? value : null;
	}

	private Task<bool> StoreAsync(CaptionSession session, CancellationToken token, bool requireGrant) =>
		ledger.TryAppendAsync(SessionRow(session), requireGrant ? session.ApprovalRevision : null, token);

	private HostedDispatchLanguageEvidenceRow SessionRow(CaptionSession session) =>
		Evidence(session, "captions/" + session.ItemId, session.Revision, Encode(session));

	private HostedDispatchLanguageEvidenceRow Evidence(CaptionSession session, string key, int revision, string payload) =>
		new(session.DepartmentId, key, revision, payload) { InteractionKey = "voice/" + session.CallerLeg, RecordedOnUtc = clock.GetUtcNow().UtcDateTime };

	private static string SegmentKey(CaptionSession session) => HostedDispatchCaptionArchive.SegmentKey(session.Id);

	private async Task<bool> HasMediaAsync(CaptionSession session, CancellationToken token)
	{
		if (!IsOpen(session))
			return false;
		if (session.StreamSid == null)
			return true;
		var active = await ledger.IsVoiceMediaActiveAsync(session.DepartmentId, session.StreamSid[2..].ToLowerInvariant(), token);
		// Between claim and admission a socket gets a short setup window. Legacy sessions retain their original deadline.
		return active ?? (session.MediaClaimedOnUtc == null || session.MediaClaimedOnUtc.Value.AddSeconds(5) > clock.GetUtcNow());
	}

	private bool IsOpen(CaptionSession session)
	{
		var now = clock.GetUtcNow();
		return session is { Ended: false } && session.ExpiresOnUtc > now &&
			(session.StreamSid != null || ConnectionDeadline(session) > now);
	}
	private static DateTimeOffset ConnectionDeadline(CaptionSession session) =>
		session.ConnectByUtc ?? session.ExpiresOnUtc.AddMinutes(-Math.Clamp(HostedDispatchLanguageConfig.LiveCaptionMaxDurationMinutes, 1, 120)) + PendingStreamLifetime;
	private static string ProvisionalKey(CaptionSession session) => $"private-caption-provisional:{session.DepartmentId}:{session.Id}";
	private static bool Bound(CaptionSession state, HostedDispatchVoiceReplies.ReplyAccess current) => state != null && current != null &&
		state.CallerLeg == current.Item.ExternalReference && state.ConferenceSid == current.Bridge.ConferenceSid &&
		state.OwnerLeg == current.Bridge.OwnerLeg && state.ApprovalRevision <= current.Grant.Revision && state.ConsentRevision == current.Receipt.Revision;

	private string Encode<T>(T data, string prefix = Prefix)
	{
		var encrypted = encryption.Encrypt(prefix + JsonSerializer.Serialize(data));
		return encrypted?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encrypted :
			throw new CryptographicException("Live caption evidence could not be sealed.");
	}

	private T Decode<T>(string value, string prefix = Prefix) where T : class
	{
		var decoded = value?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(value) : null;
		return decoded?.StartsWith(prefix, StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<T>(decoded[prefix.Length..]) : null;
	}

	private static string Notice(string requested)
	{
		var language = requested?.Split('-', 2)[0].ToLowerInvariant() ?? "en";
		return Resources.GetString("VoiceCaptions.OperatorNotice",
			System.Globalization.CultureInfo.GetCultureInfo(SupportedLocales.SupportedLanguagesMap.ContainsKey(language) ? language : "en"));
	}

	internal sealed record CaptionSession(int DepartmentId, string ItemId, string ActorId, string CallerLeg, string ConferenceSid,
		string OwnerLeg, int ApprovalRevision, int ConsentRevision, int Revision, string Id, string OperatorNotice, DateTimeOffset ExpiresOnUtc,
		string StreamSid = null, bool Ended = false, DateTimeOffset? ConnectByUtc = null, bool CarrierAccepted = false,
		[property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
		string[] RequestedKeyterms = null,
		[property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
		DateTimeOffset? MediaClaimedOnUtc = null,
		[property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
		DateTimeOffset? OperatorAcknowledgedOnUtc = null,
		[property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
		bool? ConfirmedNoImmediateThreat = null,
		[property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
		string DisclosureVersion = null);
	internal sealed record CaptionPermission(CaptionSession Session, HostedVoiceProfile Profile, string DeepgramRegion, string TranslatorRegion,
		PrivateDispatchSiteRoute Site = null, bool SendKeyterms = false);
	private sealed record RenderReceipt(int DepartmentId, string ActorId, string ItemId, string SessionId, int FirstRevision, int LastRevision,
		DateTimeOffset ExpiresOnUtc, DateTimeOffset? AcknowledgedOnUtc = null);
}
