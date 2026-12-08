using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// Shifts SM4 labor rules (free safety packs, shifts plan §4.12, §12.4): Manage Labor Rules and Override Labor Rules as Records-family
	/// descriptors, so the Security screen offers them (actions 0, 1, 2 and 4; Everyone is never offered) and LaborRulesService evaluates the
	/// same no-row defaults. No claim: the service reads the row on every call.
	/// </summary>
	public static class LaborRulePermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 148: rule sets, their rules and members' working-time opt-outs. Department-wide: no group lock. No row: department admins.
			new RecordPermissionDescriptor(PermissionTypes.ManageLaborRules, PermissionActions.DepartmentAdminsOnly, false, "ManageLaborRulesNote", false, false),
			// 149: go ahead past a Block finding (with a reason). The lock limits a holder to members of their own group. No row: department admins.
			new RecordPermissionDescriptor(PermissionTypes.OverrideLaborRules, PermissionActions.DepartmentAdminsOnly, true, "OverrideLaborRulesNote", false, false)
		};

		/// <summary>The descriptor of a labor rule permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
