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
	internal const int MaxSize = 32 * 1024 * 1024;
	private const string Prefix = "resgrid-private-carrier-audio-v1|";

	public async Task<bool> StoreAsync(VoiceIntakeSession session, byte[] audio, string outcome, CancellationToken token)
	{
		if (session?.CallId is not > 0 || !HostedDispatchVoiceIntakeService.Sid(session.ProviderCallId, "CA") ||
			!HostedDispatchVoiceIntakeService.Sid(session.RecordingSid, "RE") || audio is { Length: 0 or > MaxSize } ||
			(outcome == "Captured") != (audio != null))
			return false;
		var callId = session.CallId.Value;
		var count = audio == null ? 0 : (audio.Length + ChunkSize - 1) / ChunkSize;
		var digest = audio == null ? null : Convert.ToHexString(SHA256.HashData(audio));
		var manifest = new HostedLegacyRecordingManifest(session.ProviderCallId, session.RecordingSid, session.StartedOn,
			session.RecordingDurationSeconds, audio?.Length ?? 0, count, digest, outcome) { OriginalAttachmentId = session.RecordingCallAttachmentId };

		var indexKey = IndexKey(callId);
		var manifests = await ledger.ReadAsync(session.DepartmentId, indexKey, 64, token);
		var previous = manifests.Select(row => Decode<HostedLegacyRecordingManifest>(row)).FirstOrDefault(row => row.RecordingSid == manifest.RecordingSid);
		if (previous != null)
		{
			if (previous.CallSid != manifest.CallSid)
				return false;
			if (previous.Outcome == "Captured" || previous.Outcome == outcome)
				return previous.Sha256 == digest;
		}

		var audioKey = AudioKey(callId, manifest.RecordingSid);
		for (var index = 0; index < count; index++)
		{
			var offset = ChunkSize * index;
			var slice = audio.AsMemory(offset, Math.Min(ChunkSize, audio.Length - offset)).ToArray();
			if (!await AppendAsync(session.DepartmentId, callId, audioKey, index + 1, slice, token))
			{
				var prior = (await ledger.ReadBeforeAsync(session.DepartmentId, audioKey, index + 2, 1, token)).SingleOrDefault();
				if (prior?.Revision != index + 1 || !slice.AsSpan().SequenceEqual(Decode<byte[]>(prior)))
					return false;
			}
		}
		return await AppendAsync(session.DepartmentId, callId, indexKey, (manifests.FirstOrDefault()?.Revision ?? 0) + 1, manifest, token);
	}

	public async Task<IReadOnlyList<HostedLegacyRecordingManifest>> ListAsync(int departmentId, int callId, CancellationToken token)
	{
		var rows = await ledger.ReadAsync(departmentId, IndexKey(callId), 64, token);
		return rows.Reverse().Select(Decode<HostedLegacyRecordingManifest>).ToArray();
	}

	public async Task<byte[]> ReadAudioAsync(int departmentId, int callId, HostedLegacyRecordingManifest index, CancellationToken token)
	{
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
				var source = await attachments.GetByIdAsync(session.RecordingCallAttachmentId.Value);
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
