using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// Department-configurable Workforce Pro permissions (shifts-scheduling-modernization-plan.md §12.4 rule 1: catalog descriptors, not
	/// fixed rows). They render on the Security screen as Records-family rows (actions 0, 1, 2 and 4; Everyone is never offered), issue
	/// their claims through ClaimsLogic.AddRecordClaims, and compose with the Workforce Pro gate: an offered, licensed department and a seat
	/// held by the acting member (D33). Later phases append their permissions here as they merge.
	/// </summary>
	public static class WorkforceProPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// SM10 (139): create tasks for others, reassign, cancel or reopen others' tasks, verify, run the board and recurrences. No row:
			// department and group admins. The lock is read: a group admin (or a role holder with the lock) manages only their groups' tasks.
			new RecordPermissionDescriptor(PermissionTypes.ManageTasks, PermissionActions.DepartmentAndGroupAdmins, true, "ManageTasksNote", false),
			// SM6 (156): ranking lists (create, edit, tiers, exemptions, moves, resets, corrections) and forced hire. Department-wide: no group
			// lock. No row: department admins.
			new RecordPermissionDescriptor(PermissionTypes.ManageCallbackLists, PermissionActions.DepartmentAdminsOnly, false, "ManageCallbackListsNote", false, false)
		};

		/// <summary>The descriptor of a Workforce Pro permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
