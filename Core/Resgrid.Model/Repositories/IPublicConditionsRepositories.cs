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

		/// <summary>
		/// Writes only the page placement (public name, sort order, visibility), so a settings save never writes back a condition that a
		/// member changed since the row was read. False when the row is not the department's.
		/// </summary>
		Task<bool> UpdatePlacementAsync(int departmentId, int locationId, string publicName, int sortOrder, bool isVisible, CancellationToken cancellationToken = default);

		/// <summary>
		/// Writes only the condition (level, hazards, note, when and by whom), so a condition update never writes back a placement that an
		/// administrator changed since the row was read. False when the row is not the department's.
		/// </summary>
		Task<bool> UpdateConditionAsync(int departmentId, int locationId, string level, string hazards, string note, DateTime updatedOnUtc, string updatedByUserId,
			CancellationToken cancellationToken = default);

		/// <summary>Clears the level only while it is still <paramref name="level"/> (a level the board's new level set does not have).</summary>
		Task<bool> ClearLevelAsync(int departmentId, int locationId, string level, CancellationToken cancellationToken = default);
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
