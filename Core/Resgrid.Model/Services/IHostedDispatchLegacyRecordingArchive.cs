using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Repositories;

namespace Resgrid.Model.Services;

public sealed record HostedLegacyRecordingManifest(string CallSid, string RecordingSid, DateTime StartedOnUtc,
	int? DurationSeconds, int Size, int Chunks, string Sha256, string Outcome)
{
	public int? OriginalAttachmentId { get; init; }
	public int? OriginatingCallId { get; init; }
	public bool HasPlayableAudio => Outcome is "Captured" or "HistoricalAttachment";
	public string AccountSid { get; init; }
	public DateTime? CoverageStartedOnUtc { get; init; }
	public string Track { get; init; }
	public DateTime? ConsentWithdrawnOnUtc { get; init; }
	public DateTime? CoverageEndedOnUtc => CoverageStartedOnUtc is { } start && DurationSeconds is >= 0 &&
		(DateTime.MaxValue - start).TotalSeconds >= DurationSeconds.Value ? start.AddSeconds(DurationSeconds.Value) : null;
}

public interface IHostedDispatchLegacyRecordingArchive
{
	const int MaximumAudioBytes = 32 * 1024 * 1024;

	Task<bool> StoreAsync(VoiceIntakeSession session, byte[] audio, string outcome, CancellationToken token);
	Task<bool> StoreLegAsync(VoiceCarrierRecording recording, int callId, byte[] audio, string outcome, CancellationToken token);
	Task<IReadOnlyList<HostedLegacyRecordingManifest>> ListAsync(int departmentId, int callId, CancellationToken token);
	Task<byte[]> ReadAudioAsync(int departmentId, int callId, HostedLegacyRecordingManifest index, CancellationToken token);
	Task<bool> IsHeldAsync(int departmentId, int callId, CancellationToken token);
	Task<int> BackfillAsync(CancellationToken token);
}
