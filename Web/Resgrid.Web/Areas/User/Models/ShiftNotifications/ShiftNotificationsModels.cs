using System.Collections.Generic;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.ShiftNotifications
{
	/// <summary>Heading and section strip of the shift notification pages: which tabs show, the current one and the saved banner.</summary>
	public sealed class ShiftNotificationsShellView
	{
		/// <summary>Department admins see the department settings tab.</summary>
		public bool CanManageDepartment { get; set; }

		/// <summary>Index (department settings) or Mine.</summary>
		public string Section { get; set; }

		public string Message { get; set; }
	}

	/// <summary>Shifts → Notification settings (department admins): the shift notice policy (setting 158). Times are "HH:mm".</summary>
	public sealed class ShiftNotificationSettingsView
	{
		public bool DigestAllowed { get; set; }

		public string DigestTime { get; set; }

		public bool QuietHoursEnabled { get; set; }

		public string QuietStart { get; set; }

		public string QuietEnd { get; set; }

		public bool ExemptFromStaffingSuppression { get; set; }

		public List<int> ApproverRoleIds { get; set; } = new List<int>();

		public bool RemindersEnabled { get; set; }

		public int StartingLeadMinutes { get; set; }

		/// <summary>The department's personnel roles (the approver role choices).</summary>
		public List<PersonnelRole> Roles { get; set; } = new List<PersonnelRole>();

		public ShiftNotificationsShellView Shell { get; set; } = new ShiftNotificationsShellView();
	}

	/// <summary>One category on My shift notifications.</summary>
	public sealed class ShiftNotificationCategoryRow
	{
		/// <summary>The <see cref="Resgrid.Model.ShiftNotifications.ShiftNotificationCategories"/> flag.</summary>
		public int Value { get; set; }

		public string Key { get; set; }

		public string Label { get; set; }

		public string Help { get; set; }

		/// <summary>The member gets this category (not opted out).</summary>
		public bool Receive { get; set; }

		/// <summary>An extra line under the help (Assignments: inside 24 hours always sent; Reminders: the department sends none).</summary>
		public string Note { get; set; }
	}

	/// <summary>My shift notifications (every member): per-category opt-outs and the daily digest when the department allows it.</summary>
	public sealed class MyShiftNotificationsView
	{
		/// <summary>The categories the member keeps (flag values); everything else is opted out of.</summary>
		public List<int> Receive { get; set; } = new List<int>();

		public bool Digest { get; set; }

		public bool DigestAllowed { get; set; }

		/// <summary>The department's digest time, "HH:mm".</summary>
		public string DigestTime { get; set; }

		public List<ShiftNotificationCategoryRow> Categories { get; set; } = new List<ShiftNotificationCategoryRow>();

		public ShiftNotificationsShellView Shell { get; set; } = new ShiftNotificationsShellView();
	}
}
