using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	public interface ICallRenumberJobService
	{
		Task<bool> CanManageAsync(string userId, int departmentId);
		Task<Guid> SaveReviewAsync(int departmentId, string userId, CallNumberRenumberPreview preview, DateTime? referenceUtc,
			Guid? reverseJobId, CancellationToken cancellationToken);
		Task<CallRenumberJob> ApproveAsync(int departmentId, string userId, Guid jobId, string reason,
			bool approveReassignment, CancellationToken cancellationToken);
		Task CancelAsync(int departmentId, string userId, Guid jobId, CancellationToken cancellationToken);
		Task ResumeRefreshAsync(int departmentId, string userId, Guid jobId, CancellationToken cancellationToken);
		Task<bool> ProcessNextAsync(CancellationToken cancellationToken);
	}
}
