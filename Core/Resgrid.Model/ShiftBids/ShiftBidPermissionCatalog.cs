using System.Collections.Generic;

namespace Resgrid.Model.ShiftBids
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority (shifts plan §12.4): Manage bids and seniority as a Records-family descriptor, so the Security
	/// screen offers it (Everyone is never offered) and ShiftBidService evaluates the same no-row default. No claim: the service reads the
	/// row on every decision.
	/// </summary>
	public static class ShiftBidPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 153: the seniority list, ranks and tie-breaks, and running bid rounds. No row: department admins only; no group lock.
			new RecordPermissionDescriptor(PermissionTypes.ManageShiftBids, PermissionActions.DepartmentAdminsOnly, false, "ManageShiftBidsNote", false, false)
		};

		/// <summary>The descriptor of a bids permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
