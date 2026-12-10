using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Shifts
{
	/// <summary>
	/// The reply to a shift write (Shifts SM1 v4 writes). Status is Created, Updated or Deleted on success; a refusal is Failure with a
	/// snake_case ErrorCode: not_found, not_allowed, name_required, start_time_invalid, end_time_invalid, duration_out_of_range, signup_only,
	/// groups_outside_scope, invalid_group, invalid_role, invalid_user, invalid_date, too_many_days, no_days, remove_all_confirm_required.
	/// </summary>
	public class ShiftWriteResult : StandardApiResponseV4Base
	{
		/// <summary>The shift id</summary>
		public string Id { get; set; } = "";

		/// <summary>Why the write was refused (empty on success)</summary>
		public string ErrorCode { get; set; } = "";

		/// <summary>Days the write added</summary>
		public int DaysAdded { get; set; }

		/// <summary>Days the write removed</summary>
		public int DaysRemoved { get; set; }

		/// <summary>Days asked to be removed that were kept because they have started or been processed</summary>
		public int DaysKept { get; set; }

		/// <summary>True when the shift's start or length changed</summary>
		public bool TimesChanged { get; set; }

		/// <summary>True when shift details were saved, including when a later personnel write was refused.</summary>
		public bool DetailsChanged { get; set; }
	}

	/// <summary>A role need on a shift group</summary>
	public class ShiftGroupRoleInput
	{
		/// <summary>Personnel role id</summary>
		public int RoleId { get; set; }

		/// <summary>How many of the role the group needs on each day (1 to 99)</summary>
		public int Required { get; set; } = 1;
	}

	/// <summary>A group (station or team) on a shift with its role needs</summary>
	public class ShiftGroupInput
	{
		/// <summary>Department group id</summary>
		public int GroupId { get; set; }

		/// <summary>Role needs (none: anyone in the group)</summary>
		public List<ShiftGroupRoleInput> Roles { get; set; } = new List<ShiftGroupRoleInput>();
	}

	/// <summary>A member of an Assigned shift's standing roster</summary>
	public class ShiftPersonInput
	{
		/// <summary>Member user id</summary>
		public string UserId { get; set; }

		/// <summary>The group the member works in on the shift (none: the shift as a whole)</summary>
		public int? GroupId { get; set; }
	}

	/// <summary>
	/// A shift's times: StartMinuteOfDay and DurationMinutes (both set: these win), or StartTime ("07:00" / "7:00 AM") with EndTime or
	/// LengthHours (LengthHours wins over EndTime; a shift longer than a day needs it).
	/// </summary>
	public abstract class ShiftTimesInput
	{
		/// <summary>Start minute of the department-local day (0 to 1439)</summary>
		public int? StartMinuteOfDay { get; set; }

		/// <summary>Wall-clock length in minutes (1 to 20160)</summary>
		public int? DurationMinutes { get; set; }

		/// <summary>Start time of day</summary>
		public string StartTime { get; set; }

		/// <summary>End time of day (an end at or before the start ends the next day)</summary>
		public string EndTime { get; set; }

		/// <summary>Length in hours</summary>
		public decimal? LengthHours { get; set; }
	}

	/// <summary>Creates a shift (Shift_Create)</summary>
	public class CreateShiftInput : ShiftTimesInput
	{
		/// <summary>Name</summary>
		public string Name { get; set; }

		/// <summary>Short code</summary>
		public string Code { get; set; }

		/// <summary>Colour (#rrggbb)</summary>
		public string Color { get; set; }

		/// <summary>0 Assigned (a standing roster), 1 Signup</summary>
		public int AssignmentType { get; set; }

		/// <summary>Sign-ups need a supervisor's approval</summary>
		public bool RequireApproval { get; set; }

		/// <summary>The shift's days, yyyy-MM-dd (department local), at most 400</summary>
		public List<string> Days { get; set; } = new List<string>();

		/// <summary>Groups and their role needs</summary>
		public List<ShiftGroupInput> Groups { get; set; } = new List<ShiftGroupInput>();

		/// <summary>The standing roster (Assigned shifts only)</summary>
		public List<ShiftPersonInput> Personnel { get; set; } = new List<ShiftPersonInput>();
	}

	/// <summary>Updates a shift's details (Shift_Update). Assignment type, days and groups do not change here.</summary>
	public class UpdateShiftInput : ShiftTimesInput
	{
		/// <summary>Shift id</summary>
		public int ShiftId { get; set; }

		/// <summary>Name</summary>
		public string Name { get; set; }

		/// <summary>Short code</summary>
		public string Code { get; set; }

		/// <summary>Colour (#rrggbb)</summary>
		public string Color { get; set; }

		/// <summary>Sign-ups need a supervisor's approval</summary>
		public bool RequireApproval { get; set; }

		/// <summary>A time change also rewrites days that already started (default: they keep the times they ran with)</summary>
		public bool ApplyTimesToPastDays { get; set; }

		/// <summary>
		/// The whole standing roster of an Assigned shift; null leaves it as it is. A group-scoped supervisor's list only covers their own
		/// groups: members placed in other groups stay.
		/// </summary>
		public List<ShiftPersonInput> Personnel { get; set; }
	}

	/// <summary>Deletes a shift (Shift_Delete)</summary>
	public class DeleteShiftInput
	{
		/// <summary>Shift id</summary>
		public int ShiftId { get; set; }
	}

	/// <summary>Adds or removes shift days (Shift_Update)</summary>
	public class ShiftDaysInput
	{
		/// <summary>Shift id</summary>
		public int ShiftId { get; set; }

		/// <summary>Days, yyyy-MM-dd (department local), at most 400</summary>
		public List<string> Days { get; set; } = new List<string>();

		/// <summary>Removing: confirms a removal that leaves the shift without an upcoming day</summary>
		public bool ConfirmRemoveAll { get; set; }
	}

	/// <summary>Replaces a shift's groups and role needs (Shift_Update)</summary>
	public class SetShiftGroupsInput
	{
		/// <summary>Shift id</summary>
		public int ShiftId { get; set; }

		/// <summary>Groups and their role needs</summary>
		public List<ShiftGroupInput> Groups { get; set; } = new List<ShiftGroupInput>();
	}

	/// <summary>
	/// The department's shift days in a range of department-local dates with their needs, roster segments and (optionally) seats (Shifts
	/// SM1). Every date in the range is present; a shift day belongs to its own date even when it runs past midnight.
	/// </summary>
	public class RosterRangeResult : StandardApiResponseV4Base
	{
		/// <summary>Response Data</summary>
		public RosterRangeResultData Data { get; set; } = new RosterRangeResultData();
	}

	/// <summary>A range of days</summary>
	public class RosterRangeResultData
	{
		/// <summary>The department's time zone id</summary>
		public string TimeZone { get; set; }

		/// <summary>Start of the first day, UTC, ISO 8601</summary>
		public string FromUtc { get; set; }

		/// <summary>End of the last day (exclusive), UTC, ISO 8601</summary>
		public string ToUtc { get; set; }

		/// <summary>True when static (unit) crews count as on duty in this department</summary>
		public bool StaticCrewsOnDuty { get; set; }

		/// <summary>True when seats were evaluated (includeSeats, at most 14 days, rotations on)</summary>
		public bool SeatsIncluded { get; set; }

		/// <summary>One entry per date, in order</summary>
		public List<RosterRangeDayResultData> Days { get; set; } = new List<RosterRangeDayResultData>();
	}

	/// <summary>One department-local date</summary>
	public class RosterRangeDayResultData
	{
		/// <summary>yyyy-MM-dd</summary>
		public string Date { get; set; }

		/// <summary>Shift days on this date, by start</summary>
		public List<RosterRangeShiftDayResultData> ShiftDays { get; set; } = new List<RosterRangeShiftDayResultData>();

		/// <summary>Static crew segments starting on this date (when static crews count as on duty and no shift filter is set)</summary>
		public List<RosterSegmentResultData> StaticSegments { get; set; } = new List<RosterSegmentResultData>();
	}

	/// <summary>One shift day</summary>
	public class RosterRangeShiftDayResultData
	{
		public string ShiftDayId { get; set; }
		public string ShiftId { get; set; }
		public string ShiftName { get; set; }
		public string ShiftCode { get; set; }
		public string Color { get; set; }

		/// <summary>0 Assigned, 1 Signup</summary>
		public int AssignmentType { get; set; }

		public bool RequireApproval { get; set; }

		/// <summary>UTC, ISO 8601</summary>
		public string StartsOnUtc { get; set; }

		/// <summary>UTC, ISO 8601</summary>
		public string EndsOnUtc { get; set; }

		/// <summary>Elapsed hours (23 or 25 over a clock change)</summary>
		public decimal Hours { get; set; }

		/// <summary>Running now</summary>
		public bool IsActive { get; set; }

		/// <summary>Every group's role needs are met</summary>
		public bool Filled { get; set; }

		/// <summary>Role slots still open</summary>
		public int OpenSlots { get; set; }

		/// <summary>The caller supervises this shift</summary>
		public bool CanManage { get; set; }

		/// <summary>Each group's open role needs</summary>
		public List<RosterRangeGroupNeedsResultData> Needs { get; set; } = new List<RosterRangeGroupNeedsResultData>();

		/// <summary>Seats and who fills them (SeatsIncluded only)</summary>
		public List<RosterRangeSeatResultData> Seats { get; set; } = new List<RosterRangeSeatResultData>();

		/// <summary>Empty seats on required, active positions (SeatsIncluded only)</summary>
		public int RequiredShortfall { get; set; }

		/// <summary>The day's roster segments</summary>
		public List<RosterSegmentResultData> Segments { get; set; } = new List<RosterSegmentResultData>();
	}

	/// <summary>A group's needs on a shift day</summary>
	public class RosterRangeGroupNeedsResultData
	{
		public string GroupId { get; set; }
		public string GroupName { get; set; }

		/// <summary>The caller supervises this group</summary>
		public bool CanManage { get; set; }

		public List<RosterRangeRoleNeedResultData> Roles { get; set; } = new List<RosterRangeRoleNeedResultData>();
	}

	/// <summary>A role need</summary>
	public class RosterRangeRoleNeedResultData
	{
		public string RoleId { get; set; }
		public string RoleName { get; set; }

		/// <summary>How many the group needs</summary>
		public int Required { get; set; }

		/// <summary>How many are still missing</summary>
		public int Needed { get; set; }
	}

	/// <summary>A seat (position) on a shift day</summary>
	public class RosterRangeSeatResultData
	{
		public string PositionId { get; set; }
		public string Name { get; set; }
		public string GroupId { get; set; }
		public string RoleId { get; set; }
		public string UnitId { get; set; }
		public bool IsRequired { get; set; }
		public int MinimumCount { get; set; }

		/// <summary>False when the seat's time window does not include the day's start</summary>
		public bool Active { get; set; }

		public int Shortfall { get; set; }
		public List<RosterRangeSeatedResultData> Seated { get; set; } = new List<RosterRangeSeatedResultData>();
	}

	/// <summary>A member in a seat</summary>
	public class RosterRangeSeatedResultData
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public string ViaRoleId { get; set; }
		public bool Acting { get; set; }
		public bool QualificationWarning { get; set; }
	}
}
