using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// Shifts SM9 volunteer activity points (free, shifts plan §3.2 R15): Manage Activity Points as a Records-family descriptor, so the Security
	/// screen offers it (Everyone is never offered) and ActivityPointsService evaluates the same no-row default. No claim: the service reads the
	/// row on every call.
	/// </summary>
	public static class ActivityPointsPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 154: set up the point program, credit points by hand, decide correction requests and see every member's points and the annual
			// service-credit report. Department-wide (the report is the department's): no group lock. No row: department admins.
			new RecordPermissionDescriptor(PermissionTypes.ManageActivityPoints, PermissionActions.DepartmentAdminsOnly, false, "ManageActivityPointsNote", false, false)
		};

		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}

	/// <summary>
	/// Workforce Pro SM9 labor analytics (shifts plan §7.3, §11.3, §12.4 "View labor analytics (money)"): View Labor Analytics as a Records-family
	/// descriptor. Its holders read every view department-wide, money included (ADP departments reveal amounts under the reader's grant). SM7's
	/// labor cost readers (Manage pay setup, Export payroll, and Approve timecards within its group lock) read the same views over the members they
	/// already see pay for. No claim: LaborAnalyticsService reads the row on every call.
	/// </summary>
	public static class LaborAnalyticsPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 155: see overtime spend, the overtime forecast and budgets, leave liability, leave and vacancy forecasts and equalization, keep
			// saved reports, export, and tag hours to funding sources. Department-wide: no group lock. No row: department admins.
			new RecordPermissionDescriptor(PermissionTypes.ViewLaborAnalytics, PermissionActions.DepartmentAdminsOnly, false, "ViewLaborAnalyticsNote", false, false)
		};

		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
