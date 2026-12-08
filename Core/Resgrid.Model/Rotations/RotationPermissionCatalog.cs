using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// Shifts SM3 rotations and positions (free tier D28, shifts plan SM3, §12.4): the Manage Rotations permission as a Records-family
	/// descriptor, so the Security screen offers it (actions 0, 1, 2 and 4 with the group lock; Everyone is never offered) and
	/// ShiftRotationService evaluates the same no-row default. No claim: the service reads the row on every call.
	/// </summary>
	public static class RotationPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 147: patterns, crew bindings, exceptions, relief rules and days, positions and role coverage. No row: department admins.
			new RecordPermissionDescriptor(PermissionTypes.ManageRotations, PermissionActions.DepartmentAdminsOnly, true, "ManageRotationsNote", false, false)
		};

		/// <summary>The descriptor of a rotation permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
