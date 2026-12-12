using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IIntakeDeskRecoveryService
{
	Task<int> RecoverAsync(DateTime nowUtc, CancellationToken token);
	Task<IntakeDeskReview> GetReviewAsync(int departmentId, string reviewId, DateTime nowUtc, CancellationToken token);
	Task<bool?> ReviewMissingIntakeAsync(int departmentId, string reviewId, string userId, DateTime nowUtc, CancellationToken token);
}
