using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public sealed record HostedDispatchCaseArchiveResult(byte[] Zip, bool TooLarge = false);
public sealed record HostedDispatchVoiceEvidenceReview(IReadOnlyList<HostedVoiceIntakeReceipt> History,
	IReadOnlyList<HostedLegacyRecordingManifest> CarrierRecordings, IReadOnlyList<HostedVoiceMediaCoverage> MediaCoverage = null);

public enum HostedVoicePlaybackState
{
	Preparing = 1, Requested, Playing, Completed, Failed, Cancelled, InterruptionUnconfirmed, Unconfirmed, ConnectionEnded, Interrupted
}

public static class HostedVoicePlayback
{
	public static HostedVoicePlaybackState EffectiveState(HostedVoicePlaybackState state, DateTimeOffset? deadline, DateTimeOffset now) =>
		deadline <= now && state is (HostedVoicePlaybackState.Preparing or HostedVoicePlaybackState.Requested or
			HostedVoicePlaybackState.Playing or HostedVoicePlaybackState.InterruptionUnconfirmed)
			? HostedVoicePlaybackState.Unconfirmed : state;
}

public interface IHostedDispatchCaseArchive
{
	Task<HostedDispatchCaseArchiveResult> ExportAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token);
	Task<IReadOnlyList<HostedLegacyRecordingManifest>> ReviewCarrierRecordingsAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token);
	Task<byte[]> ReadCarrierRecordingAsync(HostedDispatchLanguageApprovalActor actor, int callId, string recordingSid, CancellationToken token);
	Task<IReadOnlyList<HostedVoiceMediaCoverage>> ReviewMediaCoverageAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token);
}

public static class HostedDispatchEvidenceFormats
{
	public const string VoiceReply = "resgrid-dispatch-voice-reply-v1|";
	public const string ReporterLocation = "resgrid-reporter-location-v1|";
	public const string SmsCaseLink = "resgrid-dispatch-sms-case-link-v1|";
	public const string PurgedSmsCaseLink = "resgrid-dispatch-sms-case-link-purged-v1";
}
