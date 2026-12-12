using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories;

public enum VoiceCarrierRecordingState
{
	Requested = 0,
	Available = 1,
	Archived = 2,
	Attached = 3,
	MissingAtCarrier = 4,
	ExceedsArchiveLimit = 5,
	ConsentBoundaryUnverified = 6
}

public sealed class VoiceCarrierRecordingLeg
{
	public string AccountSid { get; set; }
	public string CallSid { get; set; }
	public int DepartmentId { get; set; }
	public string SessionId { get; set; }
	public int? CallId { get; set; }
	public DateTime StartedOnUtc { get; set; }
	public int? HostedConsentRevision { get; set; }
	public int? HostedApprovalRevision { get; set; }
	public string HostedNumberId { get; set; }
	public string HostedRecordingSid { get; set; }
	public DateTime? ConsentWithdrawnOnUtc { get; set; }
	public DateTime? CaptureEndedOnUtc { get; set; }
	public DateTime? ControlDueOnUtc { get; set; }
	public DateTime? AlertDueOnUtc { get; set; }
	public DateTime? CarrierExpiryOnUtc { get; set; }
}

public sealed class VoiceCarrierRecording
{
	public string AccountSid { get; set; }
	public string RecordingSid { get; set; }
	public string CallSid { get; set; }
	public int DepartmentId { get; set; }
	public string SessionId { get; set; }
	public int? CallId { get; set; }
	public DateTime StartedOnUtc { get; set; }
	public DateTime? CoverageStartedOnUtc { get; set; }
	public int? DurationSeconds { get; set; }
	public VoiceCarrierRecordingState State { get; set; }
	public int? AttachmentId { get; set; }
	public string Sha256 { get; set; }
	public int? ArchiveChunks { get; set; }
	public int? HostedConsentRevision { get; set; }
	public DateTime? ConsentWithdrawnOnUtc { get; set; }
	public DateTime? CaptureEndedOnUtc { get; set; }
	public DateTime? CarrierExpiryOnUtc { get; set; }
	public DateTime? CarrierDeletedOnUtc { get; set; }
	public bool CaseExpired { get; set; }
	public bool HasAmbiguousCase { get; set; }
}

public interface IVoiceCarrierRecordingRepository
{
	Task<bool> AuthorizeLegAsync(VoiceCarrierRecordingLeg leg, CancellationToken token);
	Task<VoiceCarrierRecordingLeg> GetLegAsync(string accountSid, string callSid, CancellationToken token);
	Task<VoiceCarrierRecording> ObserveAsync(VoiceCarrierRecordingLeg leg, string recordingSid, VoiceCarrierRecordingState state,
		DateTime? coverageStart, int? durationSeconds, DateTime nextAttemptOn, CancellationToken token);
	Task<IReadOnlyList<VoiceCarrierRecording>> ListDueAsync(string accountSid, DateTime now, bool deleteEnabled, int limit, CancellationToken token);
	Task<VoiceCarrierRecording> ClaimAsync(VoiceCarrierRecording recording, DateTime now, DateTime until, string lease, CancellationToken token);
	Task<bool> SaveOutcomeAsync(VoiceCarrierRecording recording, VoiceCarrierRecordingState state, int? attachmentId, string sha256,
		DateTime nextAttemptOn, string lease, CancellationToken token, int? archiveChunks = null);
	Task<bool> DeleteIfEligibleAsync(VoiceCarrierRecording recording, DateTime now, DateTime abandonBefore,
		Func<CancellationToken, Task<bool>> delete, CancellationToken token);
}

public interface IHostedCarrierRecordingRepository
{
	Task<bool> TryAuthorizeHostedLegAsync(VoiceCarrierRecordingLeg leg, CancellationToken token);
	Task<VoiceCarrierRecordingLeg> WithdrawAsync(VoiceCarrierRecordingLeg leg, DateTime now, string actor, CancellationToken token);
	Task<bool> SaveHostedCarrierStatusAsync(VoiceCarrierRecordingLeg leg, string sid, DateTime? endedOn, CancellationToken token);
	Task<IReadOnlyList<VoiceCarrierRecordingLeg>> ListHostedControlsAsync(string accountSid, DateTime now, int limit, CancellationToken token);
	Task<bool> ClaimHostedControlAsync(VoiceCarrierRecordingLeg leg, DateTime now, DateTime nextAttempt, CancellationToken token);
	Task<IReadOnlyList<VoiceCarrierRecordingLeg>> ListHostedAlertsAsync(string accountSid, DateTime now, int limit, CancellationToken token);
	Task<IReadOnlyList<VoiceCarrierRecordingLeg>> ListHostedRecoveryAsync(int departmentId, int limit, CancellationToken token);
	Task SetHostedAlertDueAsync(VoiceCarrierRecordingLeg leg, DateTime? nextAttempt, CancellationToken token);
}
