using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Availability
{
	// Shifts SM4 availability, stand-by, labor classes and shift-day segments (v4). Weekly windows carry department-local day bits (Sunday bit 0),
	// a start minute and a length; one-off windows and segments carry UTC instants; dates are "yyyy-MM-dd" department-local. Every route is 404
	// while the Shifts module or the department's Shifts.Availability flag is off.

	public class GetAvailabilityAccessResult : StandardApiResponseV4Base
	{
		public AvailabilityAccessResultData Data { get; set; }
	}

	public class AvailabilityAccessResultData
	{
		public bool Enabled { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Reads and edits other members' windows (department admins: everyone; group admins: their groups' members) and the team view.</summary>
		public bool CanSupervise { get; set; }

		public bool CanManageLaborClasses { get; set; }

		/// <summary>Groups the caller is a group admin of.</summary>
		public List<int> AdminOfGroupIds { get; set; } = new List<int>();

		/// <summary>
		/// Active Staffing Schedules the caller has: the candidates ConvertStaffingSchedules reads. Not every one becomes a window: one with
		/// an unreadable time, no days or a level that is not a number is skipped, and a dated one already past the scheduler's catch-up is
		/// turned off with no window.
		/// </summary>
		public int StaffingSchedulesToConvert { get; set; }
	}

	public class AvailabilityWindowData
	{
		public int MemberAvailabilityId { get; set; }

		/// <summary>The member (blank on save: the caller).</summary>
		public string UserId { get; set; }

		/// <summary>0 Available, 1 Unavailable, 2 Preferred, 3 Standby.</summary>
		public int Kind { get; set; }

		/// <summary>Weekly: day bits, Sunday = 1, Monday = 2 … Saturday = 64. 0 = one-off window.</summary>
		public int DaysOfWeek { get; set; }

		/// <summary>Weekly: department-local start, minutes after midnight (0–1439).</summary>
		public int? StartMinuteOfDay { get; set; }

		/// <summary>Weekly: length in minutes (15 – 20160); may cross midnight.</summary>
		public int? DurationMinutes { get; set; }

		/// <summary>Weekly: first department-local date (yyyy-MM-dd), optional.</summary>
		public string EffectiveFrom { get; set; }

		/// <summary>Weekly: last department-local date (yyyy-MM-dd), optional.</summary>
		public string EffectiveTo { get; set; }

		/// <summary>One-off: start (UTC).</summary>
		public DateTime? StartsOnUtc { get; set; }

		/// <summary>One-off: end (UTC).</summary>
		public DateTime? EndsOnUtc { get; set; }

		/// <summary>Stand-by only: minutes the member needs to respond (0–1440).</summary>
		public int? ResponseMinutes { get; set; }

		/// <summary>The staffing level set when the window starts (a custom staffing level id, or a built-in UserStateTypes value).</summary>
		public int? StaffingLevel { get; set; }

		/// <summary>0 Member, 1 Supervisor, 2 Integration, 3 Converted (read only).</summary>
		public int Source { get; set; }

		/// <summary>The Staffing Schedule a converted window came from (read only).</summary>
		public int? ScheduledTaskId { get; set; }
	}

	public class GetMyAvailabilityResult : StandardApiResponseV4Base
	{
		public List<AvailabilityWindowData> Data { get; set; } = new List<AvailabilityWindowData>();
	}

	public class DeleteAvailabilityInput
	{
		public int MemberAvailabilityId { get; set; }

		/// <summary>The member whose window it is (blank: the caller).</summary>
		public string UserId { get; set; }
	}

	public class ConvertStaffingSchedulesInput
	{
		/// <summary>The member whose Staffing Schedules to convert (blank: the caller; another member: department admins only).</summary>
		public string UserId { get; set; }
	}

	public class AvailabilityActionResult : StandardApiResponseV4Base
	{
		public AvailabilityActionResultData Data { get; set; }
	}

	public class AvailabilityActionResultData
	{
		public bool Success { get; set; }

		/// <summary>
		/// not_found, not_allowed, not_a_member, invalid_kind, invalid_days, invalid_start_minute, invalid_duration, invalid_effective_dates,
		/// invalid_window, response_not_standby, invalid_response_minutes, invalid_staffing_level, invalid_labor_class, invalid_custom_name,
		/// invalid_segment_kind, invalid_segment_window, segment_too_long, not_on_shift_day, nothing_to_convert. A feature that is off answers
		/// HTTP 404 with no body (no disabled code); GetTeamAvailability's invalid_range is an HTTP 400 of its own, not this body.
		/// </summary>
		public string Error { get; set; }

		/// <summary>The saved row's id.</summary>
		public int? Id { get; set; }

		/// <summary>ConvertStaffingSchedules: the windows written.</summary>
		public List<AvailabilityWindowData> Windows { get; set; } = new List<AvailabilityWindowData>();
	}

	public class GetTeamAvailabilityResult : StandardApiResponseV4Base
	{
		public List<TeamAvailabilityDayData> Data { get; set; } = new List<TeamAvailabilityDayData>();
	}

	public class TeamAvailabilityDayData
	{
		/// <summary>Department-local date (yyyy-MM-dd).</summary>
		public string Date { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary>Members with a window of each kind on the day (Available, Unavailable, Preferred, Standby).</summary>
		public int Available { get; set; }

		public int Unavailable { get; set; }

		public int Preferred { get; set; }

		public int Standby { get; set; }

		public List<TeamAvailabilityWindowData> Windows { get; set; } = new List<TeamAvailabilityWindowData>();
	}

	public class TeamAvailabilityWindowData
	{
		public int MemberAvailabilityId { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		public int Kind { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public int? ResponseMinutes { get; set; }

		public int? StaffingLevel { get; set; }

		public bool IsRecurring { get; set; }
	}

	public class LaborClassData
	{
		public int MemberLaborClassId { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>0 Career, 1 PartTime, 2 PerDiem, 3 Volunteer, 4 PaidOnCall, 5 Dispatcher, 6 Contractor, 99 Custom.</summary>
		public int ClassKind { get; set; }

		/// <summary>Custom (99) only: the department's name for the class (up to 50 characters).</summary>
		public string CustomName { get; set; }

		public string EffectiveFrom { get; set; }

		public string EffectiveTo { get; set; }
	}

	public class GetLaborClassesResult : StandardApiResponseV4Base
	{
		public List<LaborClassData> Data { get; set; } = new List<LaborClassData>();
	}

	public class DeleteLaborClassInput
	{
		public int MemberLaborClassId { get; set; }
	}

	public class SegmentAdjustmentData
	{
		public int ShiftSegmentAdjustmentId { get; set; }

		public int ShiftDayId { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>The roster slot's group (optional).</summary>
		public int? DepartmentGroupId { get; set; }

		/// <summary>0 Partial, 1 Holdover, 2 EarlyRelief.</summary>
		public int Kind { get; set; }

		/// <summary>Partial and early relief: the start (UTC). A holdover starts at the day's end.</summary>
		public DateTime? StartsOnUtc { get; set; }

		/// <summary>Partial and holdover: the end (UTC). An early relief ends at the day's start.</summary>
		public DateTime? EndsOnUtc { get; set; }
	}

	public class SegmentMemberData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public int? DepartmentGroupId { get; set; }

		/// <summary>The caller may add or change this member's segments.</summary>
		public bool CanAdjust { get; set; }
	}

	public class GetSegmentAdjustmentsResult : StandardApiResponseV4Base
	{
		public SegmentDayData Data { get; set; }
	}

	public class SegmentDayData
	{
		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		public string ShiftName { get; set; }

		public string Day { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public bool CanAdjust { get; set; }

		public List<SegmentMemberData> Members { get; set; } = new List<SegmentMemberData>();

		public List<SegmentAdjustmentData> Adjustments { get; set; } = new List<SegmentAdjustmentData>();
	}

	public class DeleteSegmentAdjustmentInput
	{
		public int ShiftSegmentAdjustmentId { get; set; }
	}
}
