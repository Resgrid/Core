using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Who is not paged about calls because they belong to another organization: the units and people in external groups
	/// (<see cref="DepartmentGroup.IsExternal"/>) of a department that has not turned on
	/// <see cref="DepartmentSettingTypes.PageExternalResources"/>. They stay on the call and on its record; only the sending is
	/// held back. None of these methods throws: when the answer cannot be worked out everyone is paged.
	/// </summary>
	public interface IExternalResourcePagingService
	{
		/// <summary>True when the unit's own station is in an external group that is not paged.</summary>
		Task<bool> IsUnitHeldBackAsync(int departmentId, int unitId);

		/// <summary>True when the member's group is an external one that is not paged.</summary>
		Task<bool> IsMemberHeldBackAsync(int departmentId, string userId);

		/// <summary>The external groups that are not paged; empty when external resources are paged like everyone else.</summary>
		Task<HashSet<int>> GetHeldBackGroupIdsAsync(int departmentId);
	}
}
