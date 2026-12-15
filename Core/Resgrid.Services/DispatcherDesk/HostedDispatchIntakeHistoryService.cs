using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class HostedDispatchIntakeHistoryService(IHostedDispatchEvidenceRetentionService retention,
	IHostedDispatchLanguageEvidenceRepository ledger, IDepartmentsService departments, IDispatcherQueueItemsRepository queue,
	IDispatcherDeskNotifier notices, IEncryptionService encryption, TimeProvider clock, IHostedEvidenceLifecycleRepository lifecycle,
	IDispatchAccessService dispatchAccess = null, Lazy<ICallsService> calls = null) : IHostedDispatchIntakeHistoryService
{
	private const int PageSize = 24;
	private const string ReviewPrefix = "intakeEvidenceReview/";
	private const string BriefPrefix = "siteHandoff/";
	private static readonly Dictionary<string, string[]> Channels = new(StringComparer.OrdinalIgnoreCase)
	{
		["voice"] = ["voice/", "legacyRecordingIndex/", "recognitionTerms/"],
		["sms"] = ["source/", "reporter/", "reply/", "renderes/", "renderen/"],
		["captions"] = ["captionIndex/", "captionSegments/", "captionCorrections/"],
		["playback"] = ["voiceReply/"],
		["location"] = ["location/"],
		["review"] = [ReviewPrefix, BriefPrefix]
	};

	public async Task<HostedIntakeHistoryPage> ReadAsync(HostedDispatchLanguageApprovalActor actor, int callId, string channel,
		HostedIntakeHistoryCursor after, CancellationToken token, HostedIntakeHistoryFilter filter = null)
	{
		if (!await MayReadAsync(actor, callId, token) || after is { Revision: < 1 } or { SubjectKey: not { Length: > 0 and <= 200 } } ||
			filter?.Question is { Length: > 160 } || filter?.Speaker is not (null or "" or "reporter" or "dispatcher" or "system") ||
			!await AuditAsync(actor, callId, "timeline", token))
			return null;
		var subjects = channel is null or "" ? Channels.Values.SelectMany(prefixes => prefixes).ToArray() : Channels.GetValueOrDefault(channel);
		if (subjects == null)
			return null;
		var cases = await ReadableCasesAsync(actor, callId, token);
		if (cases.Length == 0)
			return null;
		var entries = new List<HostedIntakeHistoryEntry>(PageSize);
		var cursor = after;
		for (var page = 0; page < 5; page++)
		{
			var rows = await ledger.ReadIntakeTimelineAsync(actor.DepartmentId, cases, subjects, cursor, PageSize + 1, token);
			var batch = rows.Take(PageSize).Select(Project).ToArray();
			var captionAudio = batch.Where(entry => entry.Channel == "captions" && entry.AudioSource != null)
				.Select(entry => HostedDispatchCaptionArchive.AudioKey(entry.AudioSource));
			var reviews = (await ledger.LatestForSubjectsAsync(actor.DepartmentId,
				batch.Where(entry => entry.Channel != "review").Select(entry => ReviewKey(entry.Source)).Concat(captionAudio), token))
				.ToDictionary(review => review.SubjectKey, StringComparer.Ordinal);
			foreach (var entry in batch)
			{
				if (entries.Count == PageSize)
					break;
				cursor = entry.Source;
				var review = reviews.GetValueOrDefault(ReviewKey(entry.Source));
				if (Matches(entry, review, filter))
					entries.Add(entry with
					{
						ReviewRevision = review?.Revision ?? 0,
						HasAudio = entry.Channel == "captions"
							? entry.AudioSource != null && reviews.ContainsKey(HostedDispatchCaptionArchive.AudioKey(entry.AudioSource))
							: entry.HasAudio
					});
			}
			if (rows.Count <= PageSize && (batch.Length == 0 || batch[^1].Source == cursor))
			{
				cursor = null;
				break;
			}
			if (entries.Count == PageSize)
				break;
		}
		return (await ReadableCasesAsync(actor, callId, token)).SequenceEqual(cases) ? new(entries, cursor) : null;
	}

	private bool Matches(HostedIntakeHistoryEntry entry, HostedDispatchLanguageEvidenceRow review, HostedIntakeHistoryFilter filter)
	{
		if (filter == null)
			return true;
		if (!string.IsNullOrEmpty(filter.Speaker) && entry.Speaker != filter.Speaker ||
			!string.IsNullOrWhiteSpace(filter.Question) && entry.Question?.Contains(filter.Question.Trim(), StringComparison.OrdinalIgnoreCase) != true)
			return false;
		if (!filter.FlaggedOnly)
			return true;
		if (review == null)
			return false;
		using var detail = JsonDocument.Parse(Plain(review));
		return Text(detail.RootElement, "Outcome") is nameof(HostedIntakeReviewAction.Flagged) or nameof(HostedIntakeReviewAction.Assigned)
			or nameof(HostedIntakeReviewAction.Corrected);
	}

	public async Task<byte[]> ExportRedactedAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		if (!await MayReadAsync(actor, callId, token) ||
			!string.Equals((await departments.GetDepartmentByIdAsync(actor.DepartmentId, bypassCache: true))?.ManagingUserId, actor.UserId, StringComparison.OrdinalIgnoreCase) ||
			!await AuditAsync(actor, callId, "redacted-export", token))
			return null;
		var rows = new List<object>();
		HostedIntakeHistoryCursor cursor = null;
		var subjects = Channels.Values.SelectMany(prefixes => prefixes).ToArray();
		var cases = await ReadableCasesAsync(actor, callId, token);
		if (cases.Length == 0)
			return null;
		while (rows.Count < 3000)
		{
			var page = await ledger.ReadIntakeTimelineAsync(actor.DepartmentId, cases, subjects, cursor, PageSize, token);
			foreach (var row in page)
			{
				rows.Add(new { AtUtc = row.RecordedOnUtc, Channel = Channel(row.SubjectKey), row.Revision });
				cursor = Cursor(row);
			}
			if (page.Count < PageSize)
				break;
		}
		if (!(await ReadableCasesAsync(actor, callId, token)).SequenceEqual(cases))
			return null;
		var payload = JsonSerializer.SerializeToUtf8Bytes(rows);
		return JsonSerializer.SerializeToUtf8Bytes(new
		{
			CallId = callId, ExportedOnUtc = clock.GetUtcNow(), Entries = rows, Truncated = rows.Count >= 3000,
			Sha256 = Convert.ToHexString(SHA256.HashData(payload))
		});
	}

	public async Task<bool> ReviewAsync(HostedDispatchLanguageApprovalActor actor, int callId, HostedIntakeReviewChange change, CancellationToken token)
	{
		if (change?.Source is not { Revision: > 0, SubjectKey.Length: > 0 and <= 200 } source ||
			change.ExpectedRevision is < 0 or int.MaxValue || !Enum.IsDefined(change.Action) ||
			!ValidText(change.Detail, 500) || !await MayReadAsync(actor, callId, token))
			return false;
		var prefix = Channels.Values.SelectMany(subjects => subjects).FirstOrDefault(key => source.SubjectKey.StartsWith(key, StringComparison.Ordinal));
		var origin = source.OriginCallId ?? callId;
		if (prefix == null || prefix == ReviewPrefix || prefix == BriefPrefix ||
			!(await ReadableCasesAsync(actor, callId, token)).Contains(origin) ||
			!(await ledger.ReadCaseAsync(actor.DepartmentId, origin, prefix, source.SubjectKey, source.Revision - 1, 1, token))
				.Any(row => row.SubjectKey == source.SubjectKey && row.Revision == source.Revision))
			return false;
		if (change.Action == HostedIntakeReviewAction.Assigned && (string.IsNullOrWhiteSpace(change.ReviewerId) ||
			(await departments.GetDepartmentMemberAsync(change.ReviewerId, actor.DepartmentId, bypassCache: true)) is not { IsDeleted: not true, IsDisabled: not true }))
			return false;
		var subject = ReviewKey(source);
		var prior = await ledger.LatestAsync(actor.DepartmentId, subject, token);
		if ((prior?.Revision ?? 0) != change.ExpectedRevision)
			return false;
		var recorded = clock.GetUtcNow();
		if (!await AppendAsync(actor, callId, subject, change.ExpectedRevision + 1, recorded, new
			{
				Source = source, Outcome = change.Action.ToString(), change.ReviewerId, Original = change.Detail.Trim(),
				change.ChangesDispatchedFact, ActorId = actor.UserId
			}, token))
			return false;
		if (change.Action == HostedIntakeReviewAction.Assigned || change.Action == HostedIntakeReviewAction.Corrected && change.ChangesDispatchedFact)
		{
			var current = await queue.GetLatestForCallAsync(actor.DepartmentId, callId, CancellationToken.None);
			if (change.Action == HostedIntakeReviewAction.Assigned)
			{
				var targetItem = current ?? new DispatcherQueueItem { DepartmentId = actor.DepartmentId, CallId = callId };
				await notices.NotifyIntakeEvidenceReviewAsync(targetItem, change.ReviewerId, correction: false);
			}
			else if (current is { State: (int)DispatcherQueueItemStates.Accepted } && !string.IsNullOrWhiteSpace(current.AssignedUserId))
			{
				await notices.NotifyIntakeEvidenceReviewAsync(current, current.AssignedUserId, correction: true);
			}
		}
		return true;
	}

	public async Task<HostedSiteHandoffBrief> ReadHandoffAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		if (!await MayUseHandoffAsync(actor, callId, token))
			return null;
		var row = await ledger.LatestAsync(actor.DepartmentId, BriefPrefix + callId, token);
		return row == null ? new(0, null, null, null, default, null) : JsonSerializer.Deserialize<HostedSiteHandoffBrief>(Plain(row));
	}

	public async Task<bool> WriteHandoffAsync(HostedDispatchLanguageApprovalActor actor, int callId, int revision, string summary, string recipient,
		string outstanding, string acknowledgedBy, CancellationToken token)
	{
		var prior = await ReadHandoffAsync(actor, callId, token);
		if (prior?.Revision != revision || revision is < 0 or int.MaxValue)
			return false;
		var at = clock.GetUtcNow();
		HostedSiteHandoffBrief updated;
		if (!string.IsNullOrWhiteSpace(acknowledgedBy))
		{
			if (prior.Revision == 0 || prior.AcknowledgedOnUtc.HasValue || !ValidText(acknowledgedBy, 160))
				return false;
			updated = prior with { Revision = revision + 1, AcknowledgedBy = acknowledgedBy.Trim(), AcknowledgedOnUtc = at,
				AcknowledgedByUserId = actor.UserId };
		}
		else
		{
			if (!ValidText(summary, 1800) || !ValidText(recipient, 160) || outstanding != null && !ValidText(outstanding, 600))
				return false;
			updated = new(revision + 1, summary.Trim(), recipient.Trim(), outstanding?.Trim(), at, actor.UserId);
		}
		return await AppendAsync(actor, callId, BriefPrefix + callId, updated.Revision, at, updated, token);
	}

	private async Task<bool> MayReadAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token) =>
		actor?.DepartmentId > 0 && callId > 0 &&
		await retention.ReadAsync(actor, callId, token) is { State: not HostedDispatchEvidenceCaseState.Expired };

	private async Task<int[]> ReadableCasesAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		if (!await MayReadAsync(actor, callId, token))
			return [];
		var origins = await lifecycle.GetRecordingOriginsAsync(actor.DepartmentId, callId, token);
		var allowed = new List<int>();
		foreach (var origin in origins)
			if (origin == callId || await MayReadAsync(actor, origin, token))
				allowed.Add(origin);
		return allowed.ToArray();
	}

	private async Task<bool> MayUseHandoffAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		if (actor?.DepartmentId is not > 0 || string.IsNullOrWhiteSpace(actor.UserId) || callId <= 0 ||
			(await ledger.ReadCaseControlAsync(actor.DepartmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return false;
		if (calls != null)
		{
			var call = await calls.Value.GetCallByIdAsync(callId, bypassCache: true);
			if (call == null || call.DepartmentId != actor.DepartmentId || call.IsDeleted)
				return false;
		}
		var item = await queue.GetLatestForCallAsync(actor.DepartmentId, callId, token);
		var activeOwner = item is { State: (int)DispatcherQueueItemStates.Accepted } &&
			string.Equals(item.AssignedUserId, actor.UserId, StringComparison.OrdinalIgnoreCase) &&
			(dispatchAccess == null || await dispatchAccess.CanUseDispatchAsync(actor.DepartmentId, actor.UserId));
		return activeOwner || await MayReadAsync(actor, callId, token);
	}

	private Task<bool> AuditAsync(HostedDispatchLanguageApprovalActor actor, int callId, string purpose, CancellationToken token)
	{
		var payload = encryption.Encrypt("resgrid-hosted-intake-history-audit-v1|" +
			JsonSerializer.Serialize(new { callId, actor.UserId, purpose, AtUtc = clock.GetUtcNow() }));
		return ledger.TryAppendAuditAsync(new(actor.DepartmentId, $"intakeRead/{callId}", 0, payload), token);
	}

	private Task<bool> AppendAsync<T>(HostedDispatchLanguageApprovalActor actor, int callId, string subject, int revision,
		DateTimeOffset at, T data, CancellationToken token) =>
		ledger.TryAppendAsync(new(actor.DepartmentId, subject, revision,
			encryption.Encrypt("resgrid-hosted-intake-review-v1|" + JsonSerializer.Serialize(data)))
			{ CallId = callId, RecordedOnUtc = at.UtcDateTime }, null, token);

	private HostedIntakeHistoryEntry Project(HostedDispatchLanguageEvidenceRow row)
	{
		using var document = JsonDocument.Parse(Plain(row));
		var json = document.RootElement;
		var subject = row.SubjectKey;
		var voice = subject.StartsWith("voice/", StringComparison.Ordinal);
		var caption = row.SubjectKey.StartsWith("captionSegments/", StringComparison.Ordinal);
		var original = Text(json, "Original") ?? Text(json, "AcceptedText") ?? Text(json, "Summary") ?? Text(json, "Text") ?? Text(json, "ReviewNote");
		var translation = Text(json, "Translation") ?? Text(json, "Translated");
		string question = null;
		if (json.TryGetProperty("Candidate", out var candidate) && candidate.ValueKind == JsonValueKind.Object)
		{
			original ??= Text(candidate, "Original");
			translation ??= Text(candidate, "Translation");
			question = Text(candidate, "Label");
		}
		if (question == null && json.TryGetProperty("Question", out var prompt) && prompt.ValueKind == JsonValueKind.Object)
			question = Text(prompt, "Label");
		var audioPresent = voice && json.TryGetProperty("Audio", out var audio) && audio.ValueKind == JsonValueKind.String;
		var outcome = Text(json, "Outcome") ?? ChoiceName<HostedVoiceStep>(json, "Step") ??
			ChoiceName<HostedVoicePlaybackState>(json, "Playback") ?? Text(json, "Choice") ?? Text(json, "State") ?? Text(json, "Status");
		if (subject.StartsWith("location/", StringComparison.Ordinal))
			outcome ??= ChoiceName<ReporterLocationStatus>(json, "Status");
		return new(Cursor(row), Channel(row.SubjectKey), outcome,
			original, translation, Text(json, "ActorId") ?? Text(json, "AuthorUserId") ?? Text(json, "Reviewer"), audioPresent)
		{
			Question = question ?? Text(json, "Question"),
			Speaker = caption || voice && original != null || subject.StartsWith("source/", StringComparison.Ordinal) ||
				subject.StartsWith("reporter/", StringComparison.Ordinal) || subject.StartsWith("location/", StringComparison.Ordinal) ? "reporter" :
				subject.StartsWith("reply/", StringComparison.Ordinal) || subject.StartsWith("voiceReply/", StringComparison.Ordinal) ||
				subject.StartsWith(ReviewPrefix, StringComparison.Ordinal) || subject.StartsWith(BriefPrefix, StringComparison.Ordinal) ? "dispatcher" : "system",
			AudioSource = audioPresent || caption ? row.SubjectKey[(row.SubjectKey.IndexOf('/') + 1)..] : null,
			AudioOffsetSeconds = caption && json.TryGetProperty("StartSeconds", out var offset) && offset.TryGetDouble(out var seconds)
				&& double.IsFinite(seconds) && seconds >= 0 ? seconds : null
		};
	}

	private string Plain(HostedDispatchLanguageEvidenceRow row)
	{
		var plaintext = encryption.Decrypt(row.Evidence);
		var start = plaintext?.IndexOf('{') ?? -1;
		if (start < 0 || !plaintext.StartsWith("resgrid-", StringComparison.Ordinal))
			throw new CryptographicException("Invalid intake evidence.");
		return plaintext[start..];
	}

	private static string Text(JsonElement item, string key) =>
		item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
	private static string ChoiceName<T>(JsonElement item, string key) where T : struct, Enum =>
		Text(item, key) ?? (item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
			value.TryGetInt32(out var choice) ? Enum.GetName(typeof(T), choice) : null);
	private static bool ValidText(string text, int max) => !string.IsNullOrWhiteSpace(text) && text.Length <= max &&
		!ProtectedOutboundGuard.MightContainEnvelope(text);
	private static string ReviewKey(HostedIntakeHistoryCursor source) => ReviewPrefix +
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{source.SubjectKey}|{source.Revision}")));
	private static string Channel(string subject) => Channels.First(pair => pair.Value.Any(prefix => subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).Key;
	private static HostedIntakeHistoryCursor Cursor(HostedDispatchLanguageEvidenceRow row) =>
		new(DateTime.SpecifyKind(row.RecordedOnUtc.Value, DateTimeKind.Utc), row.SubjectKey, row.Revision, row.CallId);
}
