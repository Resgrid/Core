using System;
using System.Collections.Generic;
using System.IO;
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

public sealed class HostedDispatchLegacyRecordingArchive(IHostedDispatchLanguageEvidenceRepository ledger,
	IEncryptionService encryption, TimeProvider clock, ICallAttachmentRepository attachments,
	IDepartmentDataProtectionService dataProtection) : IHostedDispatchLegacyRecordingArchive
{
	private const int ChunkSize = 512 * 1024;
	internal const int MaxSize = IHostedDispatchLegacyRecordingArchive.MaximumAudioBytes;
	private const string Prefix = "resgrid-private-carrier-audio-v1|";

	public Task<bool> StoreAsync(VoiceIntakeSession session, byte[] audio, string outcome, CancellationToken token) =>
		session?.CallId is int callId
			? StoreAsync(session.DepartmentId, callId, new(session.ProviderCallId, session.RecordingSid, session.StartedOn,
				session.RecordingDurationSeconds, 0, 0, null, outcome) { OriginalAttachmentId = session.RecordingCallAttachmentId }, audio, token)
			: Task.FromResult(false);

	public Task<bool> StoreLegAsync(VoiceCarrierRecording recording, int callId, byte[] audio, string outcome, CancellationToken token) =>
		StoreAsync(recording.DepartmentId, callId, new(recording.CallSid, recording.RecordingSid, recording.StartedOnUtc,
			recording.DurationSeconds, 0, 0, null, outcome)
		{
			AccountSid = recording.AccountSid,
			CoverageStartedOnUtc = recording.CoverageStartedOnUtc,
			Track = recording.HostedConsentRevision.HasValue ? "inbound" : null,
			ConsentWithdrawnOnUtc = recording.ConsentWithdrawnOnUtc
		}, audio, token);

	private async Task<bool> StoreAsync(int departmentId, int callId, HostedLegacyRecordingManifest manifest, byte[] audio, CancellationToken token)
	{
		if (callId <= 0 || !HostedDispatchVoiceIntakeService.Sid(manifest.CallSid, "CA") ||
			!HostedDispatchVoiceIntakeService.Sid(manifest.RecordingSid, "RE") || audio is { Length: 0 or > MaxSize } ||
			(manifest.Outcome == "Captured") != (audio != null))
			return false;
		var count = audio == null ? 0 : (audio.Length + ChunkSize - 1) / ChunkSize;
		var digest = audio == null ? null : Convert.ToHexString(SHA256.HashData(audio));
		manifest = manifest with { Size = audio?.Length ?? 0, Chunks = count, Sha256 = digest };

		var indexKey = IndexKey(callId);
		var (lastRevision, entries) = await ReadIndexAsync(departmentId, callId, token);
		var previous = entries.LastOrDefault(row => row.RecordingSid == manifest.RecordingSid);
		if (previous != null)
		{
			if (previous.CallSid != manifest.CallSid ||
				(previous.AccountSid != null && manifest.AccountSid != null && previous.AccountSid != manifest.AccountSid))
				return false;
			if (previous.Outcome == "Captured" && manifest.Outcome != "Captured")
				return false;
			if (previous.Outcome == manifest.Outcome && previous.Sha256 == digest &&
				(previous.AccountSid != null || manifest.AccountSid == null) &&
				(previous.CoverageStartedOnUtc.HasValue || !manifest.CoverageStartedOnUtc.HasValue))
				return true;
			if (previous.Outcome == "Captured" && previous.Sha256 != digest)
				return false;
		}

		var audioKey = AudioKey(callId, manifest.RecordingSid);
		for (var index = 0; index < count; index++)
		{
			var offset = ChunkSize * index;
			var slice = audio.AsMemory(offset, Math.Min(ChunkSize, audio.Length - offset)).ToArray();
			if (!await AppendAsync(departmentId, callId, audioKey, index + 1, slice, token))
			{
				var prior = (await ledger.ReadBeforeAsync(departmentId, audioKey, index + 2, 1, token)).SingleOrDefault();
				if (prior?.Revision != index + 1 || !slice.AsSpan().SequenceEqual(Decode<byte[]>(prior)))
					return false;
			}
		}
		return await AppendAsync(departmentId, callId, indexKey, lastRevision + 1, manifest, token);
	}

	public async Task<IReadOnlyList<HostedLegacyRecordingManifest>> ListAsync(int departmentId, int callId, CancellationToken token)
	{
		if ((await ledger.ReadCaseControlAsync(departmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return [];
		var entries = (await ReadIndexAsync(departmentId, callId, token)).Entries.ToList();
		var seen = entries.Select(entry => entry.RecordingSid).ToHashSet(StringComparer.Ordinal);
		foreach (var source in await ledger.ReadHistoricalRecordingSourcesAsync(departmentId, callId, token) ?? [])
		{
			if (seen.Contains(source.RecordingSid) || source.RecordingCallAttachmentId is not int attachmentId ||
				!HostedDispatchVoiceIntakeService.Sid(source.RecordingSid, "RE"))
				continue;

			var file = await attachments.ReadRecordingAttachmentAsync(attachmentId);
			if (!IsHistoricalFile(file, callId))
				continue;
			var playable = ReadableHistoricalFile(file, callId);
			var outcome = playable ? "HistoricalAttachment" : file.IsProtected || ProtectedReadService.IsBinaryEnveloped(file.Data)
				? "ProtectedAttachmentRequiresMigration" : file.Data?.Length > MaxSize ? "ExceedsArchiveLimit" : "MissingHistoricalAudio";
			seen.Add(source.RecordingSid);
			entries.Add(new(source.ProviderCallId, source.RecordingSid, source.StartedOn, source.RecordingDurationSeconds,
				playable ? file.Data.Length : 0, 0, playable ? Convert.ToHexString(SHA256.HashData(file.Data)) : null, outcome)
			{
				OriginalAttachmentId = attachmentId
			});
		}
		return entries;
	}

	private async Task<(int Revision, IReadOnlyList<HostedLegacyRecordingManifest> Entries)> ReadIndexAsync(int departmentId, int callId, CancellationToken token)
	{
		const int pageSize = 64;
		var entries = new List<HostedLegacyRecordingManifest>();
		var latestByRecording = new HashSet<string>(StringComparer.Ordinal);
		int? before = null;
		var latestRevision = 0;
		while (true)
		{
			var rows = await ledger.ReadBeforeAsync(departmentId, IndexKey(callId), before, pageSize, token);
			latestRevision = before == null ? rows.FirstOrDefault()?.Revision ?? 0 : latestRevision;
			foreach (var row in rows)
			{
				var entry = Decode<HostedLegacyRecordingManifest>(row);
				if (latestByRecording.Add(entry.RecordingSid))
					entries.Add(entry);
			}
			if (rows.Count < pageSize)
				break;
			before = rows[^1].Revision;
		}
		entries.Reverse();
		return (latestRevision, entries);
	}

	public async Task<byte[]> ReadAudioAsync(int departmentId, int callId, HostedLegacyRecordingManifest index, CancellationToken token)
	{
		if ((await ledger.ReadCaseControlAsync(departmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return null;
		if (index?.Outcome == "HistoricalAttachment" && index.OriginalAttachmentId is int attachmentId)
		{
			var sources = await ledger.ReadHistoricalRecordingSourcesAsync(departmentId, callId, token);
			if (sources == null || !sources.Any(source => source.RecordingCallAttachmentId == attachmentId &&
				source.RecordingSid == index.RecordingSid && source.ProviderCallId == index.CallSid))
				return null;
			var file = await attachments.ReadRecordingAttachmentAsync(attachmentId);
			return ReadableHistoricalFile(file, callId) && file.Data.Length == index.Size &&
				Convert.ToHexString(SHA256.HashData(file.Data)) == index.Sha256 ? file.Data : null;
		}
		if (index?.Outcome != "Captured" || index.Size is <= 0 or > MaxSize || index.Chunks is <= 0 or > MaxSize / ChunkSize ||
			!HostedDispatchVoiceIntakeService.Sid(index.RecordingSid, "RE"))
			return null;
		var rows = await ledger.ReadAfterAsync(departmentId, AudioKey(callId, index.RecordingSid), 0, index.Chunks, token);
		if (rows.Count != index.Chunks)
			return null;

		using var audio = new MemoryStream(index.Size);
		foreach (var row in rows)
		{
			var part = Decode<byte[]>(row);
			if (part.Length is <= 0 or > ChunkSize || audio.Length + part.Length > index.Size)
				return null;
			audio.Write(part);
		}
		var bytes = audio.ToArray();
		return bytes.Length == index.Size && Convert.ToHexString(SHA256.HashData(bytes)) == index.Sha256 ? bytes : null;
	}

	private static bool IsHistoricalFile(CallAttachment file, int callId) =>
		file is { IsPrivateVoiceRecording: true, IsDeleted: false } &&
		file.CallId == callId && file.CallAttachmentType == (int)CallAttachmentTypes.File;

	private static bool ReadableHistoricalFile(CallAttachment file, int callId) =>
		IsHistoricalFile(file, callId) && !file.IsProtected && file.Data is { Length: > 0 and <= MaxSize } &&
		!ProtectedReadService.IsBinaryEnveloped(file.Data);

	public async Task<bool> IsHeldAsync(int departmentId, int callId, CancellationToken token) =>
		(await ledger.ReadCaseControlAsync(departmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Held;

	public async Task<int> BackfillAsync(CancellationToken token)
	{
		var migrated = 0;
		foreach (var department in IntakeConfig.GetRestrictedRecordingBackfillDepartments())
		{
			if ((await dataProtection.GetPolicyByDepartmentIdAsync(department, bypassCache: true))?.State is int state &&
				state != (int)DepartmentDataProtectionState.Disabled)
				continue;
			var candidates = await ledger.ListLinkedLegacyRecordingsAsync(department, MaxSize, 16, token);
			foreach (var session in candidates)
			{
				var source = await attachments.ReadRecordingAttachmentAsync(session.RecordingCallAttachmentId.Value);
				if (source == null || source.CallId != session.CallId || source.IsProtected || source.IsDeleted ||
					source.CallAttachmentType != (int)CallAttachmentTypes.File || source.Data is not { Length: > 0 and <= MaxSize } bytes ||
					ProtectedReadService.IsBinaryEnveloped(bytes) || !await StoreAsync(session, bytes, "Captured", token))
					continue;
				var entry = (await ListAsync(department, session.CallId.Value, token)).LastOrDefault(row =>
					row.RecordingSid == session.RecordingSid && row.CallSid == session.ProviderCallId && row.Outcome == "Captured");
				if (entry != null && (await ReadAudioAsync(department, session.CallId.Value, entry, token)) is { } archived &&
					archived.AsSpan().SequenceEqual(bytes) && await ledger.RemoveArchivedRecordingAttachmentAsync(session, bytes, token))
					migrated++;
			}
		}
		return migrated;
	}

	private Task<bool> AppendAsync<T>(int departmentId, int callId, string key, int revision, T data, CancellationToken token)
	{
		var secured = encryption.Encrypt(Context(departmentId, key, revision) + JsonSerializer.Serialize(data));
		return secured?.StartsWith("enc2:", StringComparison.Ordinal) == true
			? ledger.TryAppendAsync(new(departmentId, key, revision, secured) { CallId = callId, RecordedOnUtc = clock.GetUtcNow().UtcDateTime }, null, token)
			: Task.FromResult(false);
	}

	private T Decode<T>(HostedDispatchLanguageEvidenceRow row)
	{
		var context = Context(row.DepartmentId, row.SubjectKey, row.Revision);
		var clear = row.Evidence.StartsWith("enc2:", StringComparison.Ordinal) ? encryption.Decrypt(row.Evidence) : null;
		return clear?.StartsWith(context, StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<T>(clear[context.Length..]) :
			throw new CryptographicException("Invalid caller recording evidence.");
	}

	private static string Context(int departmentId, string key, int revision) => $"{Prefix}{departmentId}|{key}|{revision}|";
	private static string IndexKey(int callId) => "legacyRecordingIndex/" + callId;
	private static string AudioKey(int callId, string sid) => $"legacyRecordingAudio/{callId}/{sid}";
}
