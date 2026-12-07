using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// Shifts SM4 trade ledger (free tier, shifts plan §4.9, §12.4 rule 1): the Manage Trade Ledger permission as a Records-family descriptor,
	/// so the Security screen offers it (actions 0, 1, 2 and 4 with the group lock; Everyone is never offered) and ShiftTradeLedgerService
	/// evaluates the same no-row default. No claim: the service reads the row on every call.
	/// </summary>
	public static class ShiftTradePermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 146: every member's balances and history, adjustments and forgiving on a member's behalf (audited). No row: department and
			// group admins, locked to group. The lock is read (ShiftTradeLedgerService.CanManageAsync): a holder with it works only with
			// trades where either member is in their own group.
			new RecordPermissionDescriptor(PermissionTypes.ManageShiftTradeLedger, PermissionActions.DepartmentAndGroupAdmins, true, "ManageShiftTradeLedgerNote", false, true)
		};

		/// <summary>The descriptor of a trade ledger permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
