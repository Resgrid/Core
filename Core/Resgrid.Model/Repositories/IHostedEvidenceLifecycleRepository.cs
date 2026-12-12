using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Services;

namespace Resgrid.Model.Repositories;

public sealed record HostedEvidenceMerge(int DepartmentId, int SourceCallId, int TargetCallId, DateTime MergedOnUtc);

public sealed record HostedQuarantinedRecording(int AttachmentId, DateTime? RecordedOnUtc, int? Size);
public interface IHostedEvidenceLifecycleRepository
{
	Task<IReadOnlyList<HostedQuarantinedRecording>> GetQuarantinedRecordingsAsync(int departmentId, int callId, CancellationToken token);
	Task<bool> VerifyHistoricalRecordingAsync(int departmentId, int callId, int attachmentId, CancellationToken token);
	Task<bool> MergeRecordingCasesAsync(HostedEvidenceMerge merge, CancellationToken token);
	Task<IReadOnlyList<int>> GetRecordingOriginsAsync(int departmentId, int callId, CancellationToken token);
	Task<bool> IsDepartmentClosedAsync(int departmentId, CancellationToken token);
	IReadOnlyList<int> GetRecoveryJournalDepartments();
	Task<int> ReplayRetentionJournalAsync(int departmentId, CancellationToken token);
	Task SeedRetentionJournalAsync(int departmentId, CancellationToken token);
	/// <summary>Checks the local signed retention journal without touching the database.</summary>
	bool HasJournalWithdrawalOrClosure(int departmentId, int? sinceRevision = null) => false;
}
