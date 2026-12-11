using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public enum HostedDispatchEvidenceCaseState { Released, Held, Expired }

public sealed record HostedDispatchEvidenceCase(int DepartmentId, int CallId);
public sealed record HostedDispatchEvidenceCaseControl(int DepartmentId, int CallId, int Revision, HostedDispatchEvidenceCaseState State, string Evidence);
public sealed record HostedDispatchEvidenceCaseStatus(int Revision, HostedDispatchEvidenceCaseState State, string Reason, DateTimeOffset? RecordedOnUtc);

public interface IHostedDispatchEvidenceRetentionService
{
	Task<HostedDispatchEvidenceCaseStatus> ReadAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token);
	Task<bool> SetHoldAsync(HostedDispatchLanguageApprovalActor actor, int callId, int expectedRevision, bool hold, string reason, CancellationToken token);
	Task<int> PurgeDueAsync(DateTime nowUtc, CancellationToken token);
}
