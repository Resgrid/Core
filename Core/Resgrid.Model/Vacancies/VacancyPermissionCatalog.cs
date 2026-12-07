using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// Shifts SM5 open shifts and recall (free, shifts plan §4.10, §12.4): Manage Vacancies and Start Recall as Records-family descriptors, so
	/// the Security screen offers them (Everyone is never offered) and VacancyService / RecallService evaluate the same no-row defaults. No
	/// claim: the services read the row on every call.
	/// </summary>
	public static class VacancyPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 150: open, cancel and fill vacancies by hand, start and stop callbacks, change the delivery policy. The lock limits a holder to
			// vacancies of their own group. No row: department and group admins (a group admin works their own group's vacancies).
			new RecordPermissionDescriptor(PermissionTypes.ManageVacancies, PermissionActions.DepartmentAndGroupAdmins, true, "ManageVacanciesNote", false, true),
			// 151: start and close an emergency recall or a deployment poll. Department-wide: no group lock. No row: department admins.
			new RecordPermissionDescriptor(PermissionTypes.StartRecall, PermissionActions.DepartmentAdminsOnly, false, "StartRecallNote", false, false)
		};

		/// <summary>The descriptor of a vacancy permission, or null (the twin of RecordPermissionCatalog.Get).</summary>
		public static RecordPermissionDescriptor Get(PermissionTypes type)
		{
			foreach (var descriptor in All)
				if (descriptor.Type == type)
					return descriptor;
			return null;
		}
	}
}
