using System;
using Resgrid.Model.Services;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories;

public interface IHostedDispatchLanguageEvidenceRepository
{
	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadIntakeTimelineAsync(int departmentId, int[] callIds,
		string[] subjects, HostedIntakeHistoryCursor after, int limit, CancellationToken token);
	Task<DateTime?> ReadParticipantWithdrawalAsync(int departmentId, string subjectKey, CancellationToken token);
	Task<HostedDispatchLanguageEvidenceRow> LatestAsync(int departmentId, string subjectKey, CancellationToken cancellationToken);
	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> LatestForSubjectsAsync(int departmentId, IEnumerable<string> subjects, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadAsync(int departmentId, string subjectKey, int limit, CancellationToken cancellationToken);

	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadBeforeAsync(int departmentId, string subjectKey, int? beforeRevision, int limit, CancellationToken cancellationToken);
	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadAfterAsync(int departmentId, string subjectKey, int revision, int limit, CancellationToken cancellationToken);

	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadSmsThreadAsync(int departmentId, string threadId, string afterKey,
		int afterRevision, int limit, CancellationToken cancellationToken);
	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadCaseAsync(int departmentId, int callId, string prefix,
		string afterKey, int afterRevision, int limit, CancellationToken token);

	Task<bool> TryApplyIncidentPointAsync(HostedDispatchLanguageEvidenceRow observation, string itemId, int itemVersion,
		string operatorId, string coordinates, CancellationToken token);

	Task<int> ExpireUnassignedSmsAsync(DateTime nowUtc, int limit, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> FindUnassignedSmsAsync(string senderKey, DateTime nowUtc, CancellationToken token);

	Task<IReadOnlyList<VoiceIntakeSession>> ReadHistoricalRecordingSourcesAsync(int departmentId, int callId, CancellationToken token);
	Task<IReadOnlyList<VoiceIntakeSession>> ListLinkedLegacyRecordingsAsync(int departmentId, int maxBytes, int limit, CancellationToken token);
	Task<bool> RemoveArchivedRecordingAttachmentAsync(VoiceIntakeSession session, byte[] verifiedBytes, CancellationToken token);
	Task<bool> BindInteractionAsync(int departmentId, string interactionKey, int callId, CancellationToken token);
	Task<int?> GetBoundCallAsync(int departmentId, string interactionKey, CancellationToken token);
	Task<IReadOnlyList<HostedGuidedReportRecovery>> ListDueGuidedReportsAsync(DateTime nowUtc, int limit, CancellationToken token);
	Task SetGuidedReportRetryAsync(int departmentId, string subjectKey, DateTime? nextAttemptUtc, CancellationToken token);
	Task<HostedDispatchEvidenceCaseControl> ReadCaseControlAsync(int departmentId, int callId, CancellationToken token);
	Task<bool> TrySetCaseHoldAsync(HostedDispatchEvidenceCaseControl control, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchEvidenceCase>> ListDueCasesAsync(DateTime cutoffUtc, int limit, CancellationToken token);
	Task<int> TryPurgeCaseAsync(HostedDispatchEvidenceCaseControl marker, DateTime cutoffUtc, CancellationToken token);
	Task<bool> TryStartVoiceMediaAsync(HostedVoiceMediaStart stream, CancellationToken token);
	Task<bool> CheckpointVoiceMediaAsync(int departmentId, string runId, HostedVoiceMediaProgress progress, CancellationToken token);
	Task EndVoiceMediaAsync(int departmentId, string runId, HostedVoiceMediaProgress progress, HostedVoiceMediaEnd reason, CancellationToken token);
	Task<bool?> IsVoiceMediaActiveAsync(int departmentId, string runId, CancellationToken token);
	Task<IReadOnlyList<HostedVoiceMediaCoverage>> ReadVoiceMediaAsync(int departmentId, int callId, CancellationToken token);

	/// <summary>Appends exactly one next revision and optionally requires an unchanged department approval.</summary>
	Task<bool> TryAppendAsync(HostedDispatchLanguageEvidenceRow row, int? approvalRevision, CancellationToken cancellationToken);

	/// <summary>Admits an operation only while the referenced evidence revision is still current.</summary>
	Task<bool> TryAppendIfCurrentAsync(HostedDispatchLanguageEvidenceRow row, int approvalRevision, string currentSubject,
		int currentRevision, CancellationToken cancellationToken);
	Task<bool> TryAppendCaseProjectionAsync(HostedDispatchLanguageEvidenceRow row, string sourceSubject, int sourceRevision,
		CancellationToken token);

	/// <summary>Allocates and appends the next revision for an audit payload that is independent of the revision number.</summary>
	Task<bool> TryAppendAuditAsync(HostedDispatchLanguageEvidenceRow row, CancellationToken cancellationToken);

	/// <summary>Appends the next revision only if the database clock is still before the operation deadline.</summary>
	Task<bool> TryAppendBeforeAsync(HostedDispatchLanguageEvidenceRow row, int? approvalRevision, DateTime deadlineUtc, CancellationToken cancellationToken);
}
