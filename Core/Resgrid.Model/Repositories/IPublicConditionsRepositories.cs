using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>Public conditions boards (lifeguard use case G1, M0435): one per department.</summary>
	public interface IPublicConditionBoardsRepository : IRepository<PublicConditionBoard>
	{
		Task<PublicConditionBoard> GetByDepartmentIdAsync(int departmentId);

		/// <summary>Null for a token of the wrong shape (no query runs).</summary>
		Task<PublicConditionBoard> GetByTokenAsync(string token);
	}

	public interface IPublicConditionLocationsRepository : IRepository<PublicConditionLocation>
	{
		Task<List<PublicConditionLocation>> GetForDepartmentAsync(int departmentId);

		Task<PublicConditionLocation> GetByIdForDepartmentAsync(int departmentId, int locationId);
	}

	public interface IPublicConditionNoticesRepository : IRepository<PublicConditionNotice>
	{
		/// <summary>Notices not removed and not expired at <paramref name="utcNow"/> (scheduled ones included), newest first.</summary>
		Task<List<PublicConditionNotice>> GetCurrentForDepartmentAsync(int departmentId, DateTime utcNow);

		Task<PublicConditionNotice> GetByIdForDepartmentAsync(int departmentId, int noticeId);

		/// <summary>Marks a notice removed; false when it was already removed or is not the department's.</summary>
		Task<bool> TryRemoveAsync(int departmentId, int noticeId, string userId, DateTime utcNow, CancellationToken cancellationToken = default);
	}

	public interface IPublicConditionChangesRepository : IRepository<PublicConditionChange>
	{
		Task<List<PublicConditionChange>> GetForLocationAsync(int departmentId, int locationId, int take);
	}
}
