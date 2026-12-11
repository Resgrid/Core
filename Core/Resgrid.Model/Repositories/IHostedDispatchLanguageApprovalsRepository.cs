using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories;

/// <summary>The immutable decision envelope is authenticated and encrypted by the service.</summary>
public sealed record HostedDispatchLanguageApprovalRow(int DepartmentId, int Revision, string DecisionId, string Evidence);

public interface IHostedDispatchLanguageApprovalsRepository
{
	Task<IReadOnlyList<HostedDispatchLanguageApprovalRow>> ReadAsync(int departmentId, int? beforeRevision, int limit,
		CancellationToken cancellationToken);

	/// <summary>Commits one decision only if the actor still manages the department and the revision is current.</summary>
	Task<bool> TryAppendAsync(HostedDispatchLanguageApprovalRow row, string actorUserId, string approvedNumberId, CancellationToken cancellationToken);
}
