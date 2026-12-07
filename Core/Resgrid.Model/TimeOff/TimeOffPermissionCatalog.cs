using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// Shifts SM4 time off (free tier, shifts plan §4.7, §12.4 rule 1): the Approve Time Off permission as a Records-family descriptor, so
	/// the Security screen offers it (actions 0, 1, 2 and 4 with the group lock; Everyone is never offered) and TimeOffService evaluates the
	/// same no-row default. No claim: TimeOffService.GetActorAsync reads the row on every decision.
	/// </summary>
	public static class TimeOffPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 142: approve or deny any member's time off outside the policy's approvers or the approval chain (audited), record time off
			// for a member and cancel approved time off before it starts. No row: department admins only. The lock is read
			// (TimeOffAuthority.CanOverride): a holder with it decides only for members of their own group.
			new RecordPermissionDescriptor(PermissionTypes.ApproveTimeOff, PermissionActions.DepartmentAdminsOnly, true, "ApproveTimeOffNote", false)
		};

		/// <summary>The descriptor of a time-off permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
