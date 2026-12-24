using System.Collections.Generic;

namespace Resgrid.Model.Announcements
{
	/// <summary>
	/// Department announcements (free): Publish Announcements as a Records-family descriptor, so the Security screen offers it (Everyone is
	/// never offered) and DepartmentAnnouncementsService evaluates the same no-row default. No claim: the service reads the row on every call.
	/// </summary>
	public static class DepartmentAnnouncementPermissionCatalog
	{
		public static readonly IReadOnlyList<RecordPermissionDescriptor> All = new[]
		{
			// 157: publish, edit and withdraw announcements and see who has closed them. Department-wide: no group lock. No row: department admins.
			new RecordPermissionDescriptor(PermissionTypes.PublishAnnouncements, PermissionActions.DepartmentAdminsOnly, false, "PublishAnnouncementsNote", false, false)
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
