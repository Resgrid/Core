using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public sealed record HostedLegacyRecordingManifest(string CallSid, string RecordingSid, DateTime StartedOnUtc,
	int? DurationSeconds, int Size, int Chunks, string Sha256, string Outcome)
{
	public int? OriginalAttachmentId { get; init; }
}

public interface IHostedDispatchLegacyRecordingArchive
{
	Task<bool> StoreAsync(VoiceIntakeSession session, byte[] audio, string outcome, CancellationToken token);
	Task<IReadOnlyList<HostedLegacyRecordingManifest>> ListAsync(int departmentId, int callId, CancellationToken token);
	Task<byte[]> ReadAudioAsync(int departmentId, int callId, HostedLegacyRecordingManifest index, CancellationToken token);
	Task<bool> IsHeldAsync(int departmentId, int callId, CancellationToken token);
	Task<int> BackfillAsync(CancellationToken token);
}
