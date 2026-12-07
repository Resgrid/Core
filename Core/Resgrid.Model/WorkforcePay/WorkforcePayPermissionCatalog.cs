using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// Workforce Pro SM7 time and pay (shifts plan §12.4): the three pay permissions as Records-family descriptors, so the Security screen
	/// offers them (actions 0, 1, 2 and 4; Everyone is never offered) and WorkforcePayService evaluates the same no-row defaults. No claim:
	/// the service reads the rows on every decision.
	/// </summary>
	public static class WorkforcePayPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 143: pay codes, calendars, rules, banks, export profiles and members' pay setup and rates. No row: department admins only.
			new RecordPermissionDescriptor(PermissionTypes.ManagePaySetup, PermissionActions.DepartmentAdminsOnly, false, "ManagePaySetupNote", false),
			// 144: approve or return timecards, add and correct lines and punches, override findings, adjust balances. No row: department and
			// group admins, locked to group (the lock is read: a holder with it decides only for members of their own group).
			new RecordPermissionDescriptor(PermissionTypes.ApproveTimecards, PermissionActions.DepartmentAndGroupAdmins, true, "ApproveTimecardsNote", false, true),
			// 145: lock periods, reopen locked cards, create and download payroll export batches. No row: department admins only.
			new RecordPermissionDescriptor(PermissionTypes.ExportPayroll, PermissionActions.DepartmentAdminsOnly, false, "ExportPayrollNote", false)
		};

		/// <summary>The descriptor of a pay permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
