using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class HostedDispatchCaseArchive(IHostedDispatchEvidenceRetentionService retention, IHostedDispatchVoiceIntakeService voice,
	IHostedDispatchCaptionArchive captions, IHostedDispatchSmsConsentService sms, IHostedDispatchAmbiguousSmsService recovery,
	IHostedDispatchLegacyRecordingArchive legacy, IIntakeConversationsRepository threads, IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption,
	TimeProvider clock, Lazy<ICallsService> calls, IHostedEvidenceLifecycleRepository lifecycle = null) : IHostedDispatchCaseArchive
{
	private const int MaxExportBytes = 32 * 1024 * 1024;
	private const int MaxEntries = 3000;
	private const int PageSize = 64;
	private const string AuditPrefix = "resgrid-hosted-case-export-v1|";

	public async Task<HostedDispatchCaseArchiveResult> ExportAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		var state = await retention.ReadAsync(actor, callId, token);
		if (state == null || state.State == HostedDispatchEvidenceCaseState.Expired ||
			(await calls.Value.GetCallByIdAsync(callId, bypassCache: true)) is not { IsDeleted: false } call ||
			call.DepartmentId != actor.DepartmentId || !await AuditAsync(actor, callId, token))
			return null;

		var linkedOrigins = new Dictionary<int, int>();
		using var output = new MemoryStream();
		try
		{
			using (var archive = new ArchiveWriter(output, token))
			{
				await AddIntakeAsync(archive, actor, callId, token);
				await AddLegacyRecordingAsync(archive, actor, callId, linkedOrigins, token);
				var origins = lifecycle == null ? [] : await lifecycle.GetRecordingOriginsAsync(actor.DepartmentId, callId, token);
				var included = new List<int>();
				foreach (var origin in origins.Where(id => id != callId))
				{
					if (await retention.ReadAsync(actor, origin, token) is not { State: not HostedDispatchEvidenceCaseState.Expired })
						continue;
					archive.Prefix = $"merged/{origin}/";
					await AddIntakeAsync(archive, actor, origin, token);
					included.Add(origin);
				}
				archive.Prefix = "";
				state = await retention.ReadAsync(actor, callId, token);
				if (state == null || state.State == HostedDispatchEvidenceCaseState.Expired)
					return null;
				foreach (var origin in included)
					if (await retention.ReadAsync(actor, origin, token) is not { State: not HostedDispatchEvidenceCaseState.Expired })
						return null;
				await archive.JsonAsync("manifest.json", new
				{
					Version = 1, DepartmentId = actor.DepartmentId, CallId = callId, ExportedOnUtc = clock.GetUtcNow(), Retention = state,
					Scope = "HostedDispatchEvidence", Files = archive.Names.ToArray(), Gaps = archive.Gaps.ToArray(), Sha256 = archive.Digests
				});
			}
		}
		catch (ArchiveTooLargeException)
		{
			return new(null, TooLarge: true);
		}

		foreach (var origin in linkedOrigins)
			if (await retention.ReadAsync(actor, origin.Key, token) is not { State: not HostedDispatchEvidenceCaseState.Expired } linked ||
				linked.Revision != origin.Value)
				return null;

		var current = await retention.ReadAsync(actor, callId, token);
		return current == null || current.State == HostedDispatchEvidenceCaseState.Expired || current.Revision != state.Revision
			? null : new(output.ToArray());
	}

	private async Task AddIntakeAsync(ArchiveWriter archive, HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		await AddVoiceAsync(archive, actor, callId, token);
		if (await ledger.ReadVoiceMediaAsync(actor.DepartmentId, callId, token) is { Count: > 0 } coverage)
		{
			const string path = "voice/media-coverage.json";
			await archive.JsonAsync(path, coverage);
			foreach (var run in coverage.Where(run => run.HasAudioGap))
				archive.Gap(path + "#" + run.RunId);
		}
		await AddSmsAsync(archive, actor, callId, token);
		await AddReplyRevisionsAsync(archive, actor.DepartmentId, callId, token);
		await AddLocationsAsync(archive, actor.DepartmentId, callId, token);
		await AddReviewRecordsAsync(archive, actor.DepartmentId, callId, token);
	}

	public async Task<IReadOnlyList<HostedLegacyRecordingManifest>> ReviewCarrierRecordingsAsync(HostedDispatchLanguageApprovalActor actor,
		int callId, CancellationToken token)
	{
		var state = await retention.ReadAsync(actor, callId, token);
		if (state == null || state.State == HostedDispatchEvidenceCaseState.Expired)
			return null;
		IReadOnlyList<int> origins = lifecycle == null ? [callId] : await lifecycle.GetRecordingOriginsAsync(actor.DepartmentId, callId, token);
		var list = new List<HostedLegacyRecordingManifest>();
		foreach (var origin in origins)
		{
			if (origin != callId && !await CanReadOriginAsync(actor, origin, token))
				continue;
			foreach (var entry in await legacy.ListAsync(actor.DepartmentId, origin, token))
				list.Add(origin == callId ? entry : entry with { OriginatingCallId = origin });
		}
		return list;
	}

	private async Task<bool> CanReadOriginAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token) =>
		await retention.ReadAsync(actor, callId, token) is { State: not HostedDispatchEvidenceCaseState.Expired };

	public async Task<IReadOnlyList<HostedVoiceMediaCoverage>> ReviewMediaCoverageAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		var state = await retention.ReadAsync(actor, callId, token);
		if (state == null || state.State == HostedDispatchEvidenceCaseState.Expired)
			return null;
		var coverage = await ledger.ReadVoiceMediaAsync(actor.DepartmentId, callId, token);
		return coverage is { Count: > 0 } && !await AuditAsync(actor, callId, token, coverage: true) ? null : coverage;
	}

	public async Task<byte[]> ReadCarrierRecordingAsync(HostedDispatchLanguageApprovalActor actor, int callId, string recordingSid, CancellationToken token)
	{
		if (!HostedDispatchVoiceIntakeService.Sid(recordingSid, "RE"))
			return null;
		var index = await ReviewCarrierRecordingsAsync(actor, callId, token);
		var matching = index?.Where(row => row.RecordingSid == recordingSid && row.HasPlayableAudio).Take(2).ToArray();
		if (matching is not { Length: 1 } || !await AuditAsync(actor, callId, token, recordingSid))
			return null;
		var entry = matching[0];
		var origin = entry.OriginatingCallId ?? callId;
		var audio = await legacy.ReadAudioAsync(actor.DepartmentId, origin, entry, token);
		var state = await retention.ReadAsync(actor, callId, token);
		return state == null || state.State == HostedDispatchEvidenceCaseState.Expired ||
			(origin != callId && !await CanReadOriginAsync(actor, origin, token)) ? null : audio;
	}

	private async Task AddLegacyRecordingAsync(ArchiveWriter archive, HostedDispatchLanguageApprovalActor actor, int callId,
		Dictionary<int, int> linkedOrigins, CancellationToken token)
	{
		// The caller already checked the root case. Recheck merged origins independently for irreversible expiry.
		IReadOnlyList<int> origins = lifecycle == null ? [callId] : await lifecycle.GetRecordingOriginsAsync(actor.DepartmentId, callId, token);
		var index = new List<HostedLegacyRecordingManifest>();
		foreach (var origin in origins)
		{
			if (origin != callId && !await CanReadOriginAsync(actor, origin, token))
				continue;
			foreach (var entry in await legacy.ListAsync(actor.DepartmentId, origin, token))
			{
				var path = origin == callId ? $"carrier-recordings/{entry.RecordingSid}.mp3" : $"carrier-recordings/{origin}/{entry.RecordingSid}.mp3";
				var audio = entry.HasPlayableAudio ? await legacy.ReadAudioAsync(actor.DepartmentId, origin, entry, token) : null;
				if (origin != callId)
				{
					if (await retention.ReadAsync(actor, origin, token) is not { State: not HostedDispatchEvidenceCaseState.Expired } linked)
						continue;
					linkedOrigins.TryAdd(origin, linked.Revision);
				}
				index.Add(origin == callId ? entry : entry with { OriginatingCallId = origin });
				if (audio != null)
					await archive.BytesAsync(path, audio);
				else
				archive.Gap(path);
			}
		}
		if (index.Count != 0)
			await archive.JsonAsync("carrier-recordings.json", index);
	}

	private async Task AddVoiceAsync(ArchiveWriter archive, HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		var history = await voice.ReviewCallAsync(actor, callId, token);
		if (history == null)
			return;
		await archive.JsonAsync("guided-and-live-consent.json", history.Select(row => new
		{
			VoiceId = row.Leg.CallSid, row.Revision, row.ApprovalRevision, row.ProfileDigest, row.Step, row.Choice, row.Turn,
			row.Profile.Language, row.Profile.DispatcherLanguage, ProcessingNotice = row.Profile.ProcessingNotice?.Text, RecordingNotice = row.Profile.RecordingNotice?.Text,
			CaptionNotice = row.Profile.CaptionsNotice?.Text, SpokenNotice = row.Profile.SpokenReplyNotice?.Text,
			CarrierNotice = row.CarrierRecordingNotice?.Text, row.CarrierRecordingConsentRevision, row.CarrierWithdrawalRequestedOnUtc,
			Site = row.Site == null ? null : new { row.Site.Digit, row.Site.Name, row.Site.PrimaryGroupId, row.Site.BackupGroupId },
			row.RecordedOnUtc, row.LiveCaptionsAllowed, row.SpokenRepliesAllowed, row.Original, row.Answers, row.Candidate, row.QuestionRetriesUsed,
			HasAudio = row.Audio?.Length > 0, HasReadbackAudio = row.ReadbackAudio?.Length > 0, row.ReadbackFetched, row.HasCarrierAudio
		}));
		foreach (var row in history.Where(row => row.Audio is { Length: > 0 }))
			await archive.BytesAsync($"voice/{row.Leg.CallSid}/answer-{row.Revision}.wav", G711Audio.ToWave(row.Audio));
		foreach (var row in history.Where(row => row.Step == HostedVoiceStep.ConfirmingAnswer && !row.ReadbackFetched && row.ReadbackAudio is { Length: > 0 }))
			await archive.BytesAsync($"voice/{row.Leg.CallSid}/readback-{row.Revision}.wav", G711Audio.ToWave(row.ReadbackAudio));

		var index = await captions.ReviewAsync(actor, callId, null, null, token);
		if (index == null)
			return;
		await archive.JsonAsync("caption-sessions.json", index.Sessions);
		foreach (var session in index.Sessions)
		{
			if (session.HasAudio)
			{
				var path = $"captions/{session.Id}/original.wav";
				if (await captions.OriginalAudioAsync(actor, callId, session.Id, token) is { } audio)
					await archive.BytesAsync(path, audio);
				else
					archive.Gap(path);
			}
			var page = index.SelectedSession == session.Id ? index : await captions.ReviewAsync(actor, callId, session.Id, null, token);
			while (page is { Captions.Count: > 0 })
			{
				await archive.JsonAsync($"captions/{session.Id}/segments-{page.Captions[0].Index}.json", page.Captions);
				page = page.BeforeIndex.HasValue ? await captions.ReviewAsync(actor, callId, session.Id, page.BeforeIndex, token) : null;
			}
		}
		await AddCaptionAuditAsync(archive, actor.DepartmentId, callId, "captionCorrections/", token);
		await AddCaptionAuditAsync(archive, actor.DepartmentId, callId, "captionDisplay/", token);
	}

	private async Task AddCaptionAuditAsync(ArchiveWriter archive, int department, int callId, string prefix, CancellationToken token)
	{
		await foreach (var row in RowsAsync(department, callId, prefix, token))
		{
			var context = HostedDispatchCaptionArchive.MediaContext(department, row.SubjectKey, row.Revision);
			var value = Decode<JsonElement>(row, context);
			var key = row.SubjectKey.Split('/');
			if (key.Length < 3 || !Guid.TryParseExact(key[1], "N", out _) || key.Skip(2).Any(part => !int.TryParse(part, out _)))
				throw new CryptographicException("Invalid archived caption audit binding.");
			await archive.JsonAsync($"captions/{key[1]}/{key[0]}-{string.Join("-", key.Skip(2))}-{row.Revision}.json", value);
		}
	}

	private async Task AddSmsAsync(ArchiveWriter archive, HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		var recovered = await recovery.ReadRecoveredCallAsync(actor.DepartmentId, callId, token);
		if (recovered.Count > 0)
			await archive.JsonAsync("sms-recovered.json", recovered);
		await foreach (var row in RowsAsync(actor.DepartmentId, callId, "smsCaseLink/", token))
		{
			var link = Decode<HostedDispatchSmsCaseLink>(row, $"{HostedDispatchEvidenceFormats.SmsCaseLink}{actor.DepartmentId}|{row.SubjectKey}|{row.Revision}|");
			if (link?.TargetCallId != callId || link.Revision != row.Revision || !Guid.TryParseExact(row.SubjectKey["smsCaseLink/".Length..], "N", out var messageId))
				throw new CryptographicException("Invalid archived SMS case link.");
			var current = (await ledger.LatestAsync(actor.DepartmentId, row.SubjectKey, token))?.Revision == row.Revision;
			await archive.JsonAsync($"sms-linked/{messageId:N}-{link.Revision}.json", new { Link = link, Current = current });
		}
		var linked = await threads.GetAllForCallAsync(actor.DepartmentId, callId, 128, token);
		if (linked.Count == 128)
			throw new ArchiveTooLargeException();
		foreach (var thread in linked.Where(thread => thread.ChannelType == (int)IntakeChannelTypes.Sms &&
			Guid.TryParseExact(thread.IntakeConversationId, "D", out _)))
		{
			string key = null;
			var revision = 0;
			var pageNumber = 0;
			do
			{
				var page = await sms.ReviewCallAsync(actor, callId, thread.IntakeConversationId, key, revision, export: true, token);
				if (page == null)
					throw new CryptographicException("The archived SMS thread could not be authorized or reconciled.");
				if (page.Entries.Count > 0)
					await archive.JsonAsync($"sms/{thread.IntakeConversationId}/messages-{++pageNumber}.json", page.Entries);
				(key, revision) = (page.AfterKey, page.AfterRevision);
			} while (key != null);
		}
	}

	private async Task AddReplyRevisionsAsync(ArchiveWriter archive, int department, int callId, CancellationToken token)
	{
		var clips = new HashSet<string>(StringComparer.Ordinal);
		var attempts = new Dictionary<string, ReplyRecord>(StringComparer.Ordinal);
		await foreach (var row in RowsAsync(department, callId, "voiceReply/", token))
		{
			var reply = Decode<ReplyRecord>(row, HostedDispatchEvidenceFormats.VoiceReply);
			if (reply?.DepartmentId != department || reply.Revision != row.Revision || !Guid.TryParse(reply.ItemId, out _) ||
				!Guid.TryParseExact(reply.Id, "N", out _) || row.SubjectKey != $"voiceReply/{reply.ItemId}/{reply.Id}")
				throw new CryptographicException("Invalid archived reply binding.");
			attempts[reply.Id] = reply;
			var folder = $"spoken-replies/{reply.Id}";
			await archive.JsonAsync($"{folder}/revision-{reply.Revision}.json", new
			{
				reply.Revision, RecordedOnUtc = row.RecordedOnUtc, reply.ActorId, reply.ApprovalRevision, reply.Original, reply.Translation,
				reply.Notice, reply.Playback, reply.FetchedOnUtc, reply.CompletedChunks, reply.AudioDigest, reply.PlaybackDeadline
			});
			if (reply.AudioLength is > 0 && !clips.Contains(reply.Id))
			{
				var clip = await ledger.LatestAsync(department, $"voiceClip/{reply.ItemId}/{reply.Id}", token);
				var context = $"{HostedDispatchEvidenceFormats.VoiceReply}audio|{department}|{reply.ItemId}|{reply.Id}|";
				var audio = Convert.FromBase64String(Plaintext(clip, context));
				if (audio.Length != reply.AudioLength || reply.AudioDigest != null &&
					Convert.ToHexString(SHA256.HashData(audio)) != reply.AudioDigest)
					throw new CryptographicException("Invalid archived spoken reply audio.");
				await archive.BytesAsync($"{folder}/approved.wav", G711Audio.ToWave(audio));
				clips.Add(reply.Id);
			}
			else if (reply.Audio is { Length: > 0 } original && clips.Add(reply.Id))
				await archive.BytesAsync($"{folder}/approved.wav", G711Audio.ToWave(original));
		}
		var now = clock.GetUtcNow();
		foreach (var reply in attempts.Values.Where(reply => reply.Playback.HasValue))
			await archive.JsonAsync($"spoken-replies/{reply.Id}/outcome.json", new
			{
				ObservedState = reply.Playback.Value.ToString(),
				EffectiveState = HostedVoicePlayback.EffectiveState(reply.Playback.Value, reply.PlaybackDeadline, now).ToString(),
				reply.CompletedChunks, AsOfUtc = now
			});
	}

	private async Task AddLocationsAsync(ArchiveWriter archive, int department, int callId, CancellationToken token)
	{
		await foreach (var row in RowsAsync(department, callId, "location/", token))
		{
			var value = Decode<LocationRecord>(row, $"{HostedDispatchEvidenceFormats.ReporterLocation}{department}|{row.SubjectKey}|{row.Revision}|");
			if (value?.CallId != callId || !Guid.TryParse(value.ItemId, out _) || value.Revision != row.Revision || row.SubjectKey != $"location/{value.ItemId}")
				throw new CryptographicException("Invalid archived location binding.");
			await archive.JsonAsync($"location/{value.ItemId}-{value.Revision}.json", value);
		}
	}

	private async Task AddReviewRecordsAsync(ArchiveWriter archive, int department, int callId, CancellationToken token)
	{
		foreach (var prefix in new[] { "intakeEvidenceReview/", "siteHandoff/", "recognitionTerms/" })
			await foreach (var row in RowsAsync(department, callId, prefix, token))
			{
				if (!IsSafeReviewSubjectKey(prefix, row.SubjectKey) || row.Revision <= 0)
					throw new CryptographicException("Invalid archived review evidence.");
				var plain = encryption.Decrypt(row.Evidence);
				var json = plain?.IndexOf('{') ?? -1;
				if (json < 0 || !plain.StartsWith("resgrid-", StringComparison.Ordinal))
					throw new CryptographicException("Invalid archived review evidence.");
				await archive.BytesAsync($"{row.SubjectKey}/{row.Revision}.json", System.Text.Encoding.UTF8.GetBytes(plain[json..]));
			}
	}

	private static bool IsSafeReviewSubjectKey(string prefix, string subjectKey)
	{
		if (subjectKey == null || !subjectKey.StartsWith(prefix, StringComparison.Ordinal))
			return false;
		var suffix = subjectKey[prefix.Length..];
		return suffix.Length is > 0 and <= 128 &&
			suffix.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
	}

	private async IAsyncEnumerable<HostedDispatchLanguageEvidenceRow> RowsAsync(int department, int callId, string prefix,
		[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
	{
		string key = null;
		var revision = 0;
		while (true)
		{
			var page = await ledger.ReadCaseAsync(department, callId, prefix, key, revision, PageSize, token);
			foreach (var row in page)
				yield return row;
			if (page.Count < PageSize)
				yield break;
			(key, revision) = (page[^1].SubjectKey, page[^1].Revision);
		}
	}

	private async Task<bool> AuditAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token, string recordingSid = null, bool coverage = false)
	{
		var key = $"caseArchiveRead/{callId}";
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var latest = await ledger.LatestAsync(actor.DepartmentId, key, token);
			var revision = (latest?.Revision ?? 0) + 1;
			var now = clock.GetUtcNow();
			var audit = encryption.Encrypt(AuditPrefix + JsonSerializer.Serialize(new
			{
				actor.DepartmentId, CallId = callId, actor.UserId, revision, When = now, RecordingSid = recordingSid, MediaCoverage = coverage
			}));
			if (audit?.StartsWith("enc2:", StringComparison.Ordinal) != true)
				return false;
			if (await ledger.TryAppendAsync(new(actor.DepartmentId, key, revision, audit), null, token))
				return true;
		}
		return false;
	}

	private T Decode<T>(HostedDispatchLanguageEvidenceRow row, string prefix) => JsonSerializer.Deserialize<T>(Plaintext(row, prefix));

	private string Plaintext(HostedDispatchLanguageEvidenceRow row, string prefix)
	{
		var clear = row?.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		return clear?.StartsWith(prefix, StringComparison.Ordinal) == true ? clear[prefix.Length..] :
			throw new CryptographicException("Invalid archived language evidence.");
	}

	private sealed record ReplyRecord(int DepartmentId, string ItemId, string Id, int Revision, string Original, string Translation,
		string Notice, int ApprovalRevision, string ActorId, HostedVoicePlaybackState? Playback, DateTimeOffset? FetchedOnUtc, DateTimeOffset? PlaybackDeadline, int CompletedChunks,
		string AudioDigest, int? AudioLength, byte[] Audio);

	private sealed record LocationRecord(int CallId, string ItemId, int Revision, string RequestedBy, DateTimeOffset CreatedOnUtc,
		DateTimeOffset ExpiresOnUtc, ReporterLocationStatus Status, ReporterLocationObservation Observation,
		DateTimeOffset? SubmittedOnUtc, string Reviewer, string ReviewNote, ReporterSiteMatch SiteMatch);

	private sealed class ArchiveWriter(Stream output, CancellationToken token) : IDisposable
	{
		public string Prefix { get; set; } = "";
		public List<string> Gaps { get; } = [];
		private readonly ZipArchive _archive = new(output, ZipArchiveMode.Create, leaveOpen: true);
		private int _written;
		public List<string> Names { get; } = [];
		public Dictionary<string, string> Digests { get; } = new(StringComparer.Ordinal);

		public Task JsonAsync<T>(string name, T value) => BytesAsync(name, JsonSerializer.SerializeToUtf8Bytes(value));
		public void Gap(string name) => Gaps.Add(Prefix + name);

		public async Task BytesAsync(string name, byte[] value)
		{
			token.ThrowIfCancellationRequested();
			if (Names.Count >= MaxEntries || value.Length > MaxExportBytes - _written)
				throw new ArchiveTooLargeException();
			name = Prefix + name;
			await using var entry = _archive.CreateEntry(name, CompressionLevel.Fastest).Open();
			await entry.WriteAsync(value, token);
			Names.Add(name);
			Digests.Add(name, Convert.ToHexString(SHA256.HashData(value)));
			_written += value.Length;
		}

		public void Dispose() => _archive.Dispose();
	}

	private sealed class ArchiveTooLargeException : Exception;
}
