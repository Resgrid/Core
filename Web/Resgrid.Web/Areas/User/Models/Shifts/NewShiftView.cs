using System.Collections.Generic;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Shifts
{
	public class NewShiftView
	{
		public Shift Shift { get; set; }
		public ShiftAssignmentTypes AssignmentType { get; set; }
		public string Dates { get; set; }
		public List<DepartmentGroup> Groups { get; set; }

		/// <summary>Signups and trades on this shift wait for a supervisor (Shift.RequireApproval).</summary>
		public bool RequireApproval { get; set; }

		/// <summary>
		/// SM1: the shift's length in hours, for a day longer than 24 hours (48, 72, 96); when set it wins over the end time. Blank: the end time
		/// decides (an end at or before the start ends the next day).
		/// </summary>
		public decimal? LengthHours { get; set; }

		/// <summary>Shift-driven staffing's per-shift checkbox is shown (department admins, when Staffing Automation covers chosen shifts only).</summary>
		public bool ShowStaffingAutomation { get; set; }

		/// <summary>Shift-driven staffing covers this shift (Staffing Automation's chosen shifts).</summary>
		public bool StaffingAutomationCovered { get; set; }

		/// <summary>The caller supervises every group (department admin or department-wide shift manager).</summary>
		public bool CanManageAllGroups { get; set; }

		/// <summary>D21 (SF-12): Create Shift is "Everyone" and the caller supervises nothing, so they may create sign-up shifts only.</summary>
		public bool SignupShiftsOnly { get; set; }

		/// <summary>Groups a group-scoped supervisor may put on the shift; empty when <see cref="CanManageAllGroups"/>.</summary>
		public List<int> ManageableGroupIds { get; set; } = new List<int>();

		/// <summary>The "Dispatchers on duty" section (M0324).</summary>
		public ShiftDispatchSectionView Dispatch { get; set; } = new ShiftDispatchSectionView();
	}
}
