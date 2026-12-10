using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	public interface ICallRenumberJobsRepository
	{
		Task SaveReviewAsync(CallRenumberReview review, CancellationToken cancellationToken);
		Task<CallRenumberReview> GetReviewAsync(int departmentId, string userId, Guid jobId, CancellationToken cancellationToken);
		Task AppendAuditAsync(int departmentId, Guid jobId, string userId, string action, string reason, CancellationToken cancellationToken);
		Task<IReadOnlyList<CallRenumberAuditEntry>> ReadAuditAsync(int departmentId, Guid jobId, CancellationToken cancellationToken);
		Task<bool> EnqueueAsync(CallRenumberJob job, CancellationToken cancellationToken);
		Task<CallRenumberJob> GetAsync(int departmentId, Guid jobId, CancellationToken cancellationToken);
		Task<IReadOnlyList<CallRenumberJob>> ListAsync(int departmentId, CancellationToken cancellationToken);
		Task<CallRenumberJob> LockNextAsync(DateTime utcNow, CancellationToken cancellationToken);
		Task SaveProgressAsync(CallRenumberJob job, CancellationToken cancellationToken);
		Task<bool> CancelAsync(int departmentId, Guid jobId, DateTime utcNow, CancellationToken cancellationToken);
		Task<bool> ResumeRefreshAsync(int departmentId, Guid jobId, DateTime utcNow, CancellationToken cancellationToken);
		Task RecordFailureAsync(CallRenumberJob job, DateTime utcNow, CancellationToken cancellationToken);
		Task<List<CallNumberChange>> GetChangesAsync(int departmentId, Guid jobId, int afterCallId, int take, CancellationToken cancellationToken);
	}
}
