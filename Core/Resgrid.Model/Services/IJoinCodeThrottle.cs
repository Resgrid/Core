using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Limits guesses of a department's short join code: failures per account and per address in an hour, and per target department in
	/// a day. A correct code is given back, so many people joining from one network or into one department never reach the limits.
	/// </summary>
	public interface IJoinCodeThrottle
	{
		/// <summary>Counts an attempt before the code is compared; false (refuse it, right or wrong) once a limit is passed.</summary>
		Task<bool> TryAcquireAsync(string userId, string ipAddress, int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Takes an acquired attempt back out of the counts: the code was correct.</summary>
		Task ReleaseAsync(string userId, string ipAddress, int departmentId, CancellationToken cancellationToken = default);
	}
}
