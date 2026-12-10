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
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Web.Services.Twilio;

public sealed record HostedLiveCaption(int Index, double StartSeconds, string Original, string Translation, double Confidence);
public sealed record HostedLiveCaptionStatus(string Notice, bool Active, bool Ended, IReadOnlyList<HostedLiveCaption> Captions);

public sealed class HostedDispatchVoiceCaptions(HostedDispatchVoiceReplies access, IHostedDispatchVoiceIntakeService intake,
	IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption, IDispatcherVoiceProvider carrier,
	AzureDispatchSmsTranslator translator, TimeProvider clock)
{
	internal const string MediaRoute = "PrivateVoiceCaptionsMedia";
	internal static Uri MediaUrl => HostedDispatchVoiceCallFlow.WebSocketUrl(MediaRoute);
	private const string Prefix = "resgrid-hosted-live-captions-v1|";
	private static readonly ResourceManager Resources = new(typeof(DedicatedNumber));

	public async Task<HostedLiveCaptionStatus> StatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale, CancellationToken token)
	{
		var allowed = await access.CurrentAsync(actor, itemId, token, captions: true);
		if (allowed == null)
			return new(null, false, false, []);

		var session = await ReadAsync(actor.DepartmentId, itemId, token);
		if (!Bound(session, allowed) || session.ActorId != actor.UserId)
			return new(Notice(locale), false, false, []);

		var rows = await ledger.ReadAsync(actor.DepartmentId, SegmentKey(session), 32, token);
		var captions = rows.Reverse().Select(row => Decode<HostedLiveCaption>(row.Evidence)).Where(row => row != null).GroupBy(row => row.Index).Select(group => group.Last()).ToArray();
		var ended = session.Ended || session.ExpiresOnUtc <= clock.GetUtcNow();
		return new(Notice(locale), !ended, ended, captions);
	}

	public async Task<bool> StartAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale, CancellationToken token)
	{
		var allowed = await access.CurrentAsync(actor, itemId, token, captions: true);
		if (allowed == null || MediaUrl is not { } url ||
			!await carrier.IsConferenceParticipantAsync(allowed.Bridge.ConferenceSid, allowed.Item.ExternalReference, token))
			return false;

		var current = await ReadAsync(actor.DepartmentId, itemId, token);
		if (Bound(current, allowed) && current is { Ended: false } && current.ExpiresOnUtc > clock.GetUtcNow())
			return true;
		var next = new CaptionSession(actor.DepartmentId, itemId, actor.UserId, allowed.Item.ExternalReference,
			allowed.Bridge.ConferenceSid, allowed.Bridge.OwnerLeg, allowed.Grant.Revision, allowed.Receipt.Revision,
			(current?.Revision ?? 0) + 1, Guid.NewGuid().ToString("N"), Notice(locale), clock.GetUtcNow().AddMinutes(3));
		if (!await StoreAsync(next, token, requireGrant: true))
			return false;

		var started = await carrier.StartInboundStreamAsync(next.CallerLeg, url.AbsoluteUri, next.DepartmentId, itemId, next.Id, token);
		if (!started)
			await EndAsync(next, CancellationToken.None);
		return started;
	}

	internal async Task<CaptionPermission> ClaimAsync(int department, string itemId, string challenge, string account, string caller,
		string stream, CancellationToken token)
	{
		if (string.IsNullOrEmpty(account) || account != NumberProviderConfig.TwilioAccountSid ||
			!Resgrid.Services.HostedDispatchVoiceIntakeService.Sid(stream, "MZ"))
			return null;
		var session = await ReadAsync(department, itemId, token);
		if (session is not { Ended: false, StreamSid: null } || session.ExpiresOnUtc <= clock.GetUtcNow() ||
			session.Id != challenge || session.CallerLeg != caller)
			return null;
		var current = await CurrentAsync(session, token);
		if (current == null)
			return null;

		var claimed = session with { Revision = session.Revision + 1, StreamSid = stream };
		return await StoreAsync(claimed, token, requireGrant: true)
			? new(claimed, current.Receipt.Profile, current.Grant.Qualification.DeepgramRegion, current.Grant.Qualification.AzureTranslatorRegion,
				current.Grant.Purposes.HasFlag(HostedDispatchLanguagePurposes.RecognitionKeywords)) : null;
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
		var original = new HostedLiveCaption(index, segment.StartSeconds, segment.Text, null, segment.Confidence);
		var revision = index * 2 - 1;
		if (!await ledger.TryAppendAsync(new(stream.Session.DepartmentId, key, revision, Encode(original)), stream.Session.ApprovalRevision, token) ||
			!await IsCurrentAsync(stream.Session, token))
			return;
		var text = await translator.TranslateRegionalAsync(new(segment.Text, stream.Profile.Language, stream.Profile.DispatcherLanguage,
			stream.TranslatorRegion, Guid.NewGuid().ToString("N")), token);
		// Append both rows even on provider failure so that the next final segment can advance the same ordered ledger.
		if (await IsCurrentAsync(stream.Session, token))
			await ledger.TryAppendAsync(new(stream.Session.DepartmentId, key, revision + 1, Encode(original with { Translation = text })),
				stream.Session.ApprovalRevision, token);
	}

	internal Task<bool> StoreAudioAsync(CaptionSession session, int sequence, byte[] audio, CancellationToken token) =>
		ledger.TryAppendAsync(new(session.DepartmentId, "captionAudio/" + session.Id, sequence, Encode(audio)), null, token);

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

	internal async Task EndAsync(CaptionSession session, CancellationToken token)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var current = await ReadAsync(session.DepartmentId, session.ItemId, token);
			if (current?.Id != session.Id || current.Ended)
				return;
			if (await StoreAsync(current with { Revision = current.Revision + 1, Ended = true }, token, false))
				return;
		}
	}

	private async Task<HostedDispatchVoiceReplies.ReplyAccess> CurrentAsync(CaptionSession session, CancellationToken token)
	{
		var actor = new HostedDispatchLanguageApprovalActor(session.DepartmentId, session.ActorId, HostedDispatchLanguageApprovalSurface.Api);
		var current = await access.CurrentAsync(actor, session.ItemId, token, captions: true);
		return Bound(session, current) ? current : null;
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
		ledger.TryAppendAsync(new(session.DepartmentId, "captions/" + session.ItemId, session.Revision, Encode(session)),
			requireGrant ? session.ApprovalRevision : null, token);

	private static string SegmentKey(CaptionSession session) => "captionSegments/" + session.Id;
	private static bool Bound(CaptionSession state, HostedDispatchVoiceReplies.ReplyAccess current) => state != null && current != null &&
		state.CallerLeg == current.Item.ExternalReference && state.ConferenceSid == current.Bridge.ConferenceSid &&
		state.OwnerLeg == current.Bridge.OwnerLeg && state.ApprovalRevision == current.Grant.Revision && state.ConsentRevision == current.Receipt.Revision;

	private string Encode<T>(T data)
	{
		var encrypted = encryption.Encrypt(Prefix + JsonSerializer.Serialize(data));
		return encrypted?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encrypted :
			throw new CryptographicException("Live caption evidence could not be sealed.");
	}

	private T Decode<T>(string value) where T : class
	{
		var decoded = value?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(value) : null;
		return decoded?.StartsWith(Prefix, StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<T>(decoded[Prefix.Length..]) : null;
	}

	private static string Notice(string requested)
	{
		var language = requested?.Split('-', 2)[0].ToLowerInvariant() ?? "en";
		return Resources.GetString("VoiceCaptions.OperatorNotice",
			System.Globalization.CultureInfo.GetCultureInfo(SupportedLocales.SupportedLanguagesMap.ContainsKey(language) ? language : "en"));
	}

	internal sealed record CaptionSession(int DepartmentId, string ItemId, string ActorId, string CallerLeg, string ConferenceSid,
		string OwnerLeg, int ApprovalRevision, int ConsentRevision, int Revision, string Id, string OperatorNotice, DateTimeOffset ExpiresOnUtc,
		string StreamSid = null, bool Ended = false);
	internal sealed record CaptionPermission(CaptionSession Session, HostedVoiceProfile Profile, string DeepgramRegion, string TranslatorRegion, bool KeytermsAllowed);
}
