using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Rotations
{
	// Shifts SM3 rotations and positions (v4). Department-local dates are "yyyy-MM-dd" strings; moments are UTC. Every route is 404 while
	// the department's Shifts.Rotations flag is off.

	public class GetRotationAccessResult : StandardApiResponseV4Base
	{
		public RotationAccessResultData Data { get; set; }
	}

	public class RotationAccessResultData
	{
		public bool Enabled { get; set; }

		/// <summary>Patterns and the role coverage hierarchy (department admins, or Manage Rotations 147 not locked to a group).</summary>
		public bool CanManageDepartment { get; set; }

		/// <summary>Holds Manage Rotations (147); with LockedToGroup only shifts with one of the holder's groups.</summary>
		public bool CanManage { get; set; }

		public bool LockedToGroup { get; set; }
	}

	public class GetRotationPresetsResult : StandardApiResponseV4Base
	{
		public List<RotationPresetResultData> Data { get; set; } = new List<RotationPresetResultData>();
	}

	public class RotationPresetResultData
	{
		public string Key { get; set; }

		public int CycleDays { get; set; }

		public List<string> Crews { get; set; } = new List<string>();

		/// <summary>One list of tokens per crew ("O" off; W, D, N… work).</summary>
		public List<List<string>> Rows { get; set; } = new List<List<string>>();

		public int HoursPerTour { get; set; }

		public Dictionary<string, string> StartTimes { get; set; } = new Dictionary<string, string>();

		public int? SuggestedReliefEveryNthTour { get; set; }

		public string Segment { get; set; }
	}

	public class GetRotationPatternsResult : StandardApiResponseV4Base
	{
		public List<RotationPatternData> Data { get; set; } = new List<RotationPatternData>();
	}

	public class RotationPatternData
	{
		public int RotationPatternId { get; set; }

		public string Name { get; set; }

		public int CycleDays { get; set; }

		public List<string> Crews { get; set; } = new List<string>();

		public List<List<string>> Rows { get; set; } = new List<List<string>>();

		public string PresetKey { get; set; }

		public int Version { get; set; }

		/// <summary>Cycle days (0-based) on which no crew works.</summary>
		public List<int> GapDays { get; set; } = new List<int>();
	}

	public class ShiftRotationData
	{
		public int ShiftId { get; set; }

		public int RotationPatternId { get; set; }

		public string Crew { get; set; }

		/// <summary>Only days with this work code (D, N); null for any work day.</summary>
		public string ShiftCode { get; set; }

		/// <summary>yyyy-MM-dd: day 1 of the cycle.</summary>
		public string AnchorDate { get; set; }

		public int GenerateDaysAhead { get; set; }

		public string GeneratedThrough { get; set; }

		public bool IsActive { get; set; }
	}

	/// <summary>
	/// Preview or save of a shift's rotation: only what a caller sets. GeneratedThrough and IsActive are server state (see
	/// <see cref="ShiftRotationData"/>), not part of the write.
	/// </summary>
	public class SaveShiftRotationInput
	{
		public int ShiftId { get; set; }

		public int RotationPatternId { get; set; }

		public string Crew { get; set; }

		/// <summary>Only days with this work code (D, N); null for any work day.</summary>
		public string ShiftCode { get; set; }

		/// <summary>yyyy-MM-dd: day 1 of the cycle.</summary>
		public string AnchorDate { get; set; }

		/// <summary>Days ahead to generate (1..800); 0 is the default, 400.</summary>
		public int GenerateDaysAhead { get; set; }

		/// <summary>Remove future days the pattern no longer works (days with sign-ups always stay).</summary>
		public bool RemoveOffPatternDays { get; set; }
	}

	public class GetShiftRotationResult : StandardApiResponseV4Base
	{
		public ShiftRotationDetailData Data { get; set; }
	}

	public class ShiftRotationDetailData
	{
		/// <summary>Null when the shift is not on a rotation.</summary>
		public ShiftRotationData Rotation { get; set; }

		public List<DayExceptionData> Exceptions { get; set; } = new List<DayExceptionData>();

		public List<ReliefRuleData> ReliefRules { get; set; } = new List<ReliefRuleData>();

		/// <summary>The caller may change this shift's rotation, exceptions, relief and positions.</summary>
		public bool CanManage { get; set; }
	}

	public class DayExceptionData
	{
		public int ShiftDayExceptionId { get; set; }

		public int ShiftId { get; set; }

		public string Day { get; set; }

		/// <summary>ShiftDayExceptionKinds: 0 Skip, 1 Holiday, 2 Moved.</summary>
		public int Kind { get; set; }

		public string MovedToDay { get; set; }

		public string Note { get; set; }
	}

	public class ReliefRuleData
	{
		public int ReliefRuleId { get; set; }

		public int ShiftId { get; set; }

		public string Name { get; set; }

		public int EveryNthTour { get; set; }

		/// <summary>
		/// A time-off type: with Shifts time off on, each relief day is granted as an approved time-off request of this type (Source 1, relief)
		/// that only the rotation changes. Null: plain relief leave. Saving refuses a type that is not one of the department's active types
		/// (invalid_time_off_type); changing it re-grants the rule's future relief days.
		/// </summary>
		public int? TimeOffTypeId { get; set; }

		/// <summary>Read only: the time-off type's name (null without a type).</summary>
		public string TimeOffTypeName { get; set; }

		public bool IsActive { get; set; }

		/// <summary>Member user id → relief group (1..EveryNthTour).</summary>
		public Dictionary<string, int> MemberGroups { get; set; } = new Dictionary<string, int>();
	}

	public class ReliefDayData
	{
		public int ShiftReliefDayId { get; set; }

		public int ReliefRuleId { get; set; }

		public int ShiftId { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		public string Day { get; set; }

		public bool Cancelled { get; set; }

		/// <summary>The approved time-off request the relief day was granted as (the rule names a time-off type); null for plain relief leave.</summary>
		public int? TimeOffRequestId { get; set; }
	}

	public class GetReliefDaysResult : StandardApiResponseV4Base
	{
		public List<ReliefDayData> Data { get; set; } = new List<ReliefDayData>();
	}

	public class GetCrewsResult : StandardApiResponseV4Base
	{
		public List<CrewData> Data { get; set; } = new List<CrewData>();
	}

	public class CrewData
	{
		public string Crew { get; set; }

		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public string PatternName { get; set; }

		/// <summary>The crew works today (department local) on its effective schedule: the pattern after skip, holiday and move exceptions.</summary>
		public bool WorksToday { get; set; }

		public bool OnDutyNow { get; set; }

		/// <summary>yyyy-MM-dd: the next work date on or after today on the effective schedule (two cycles ahead); null when none.</summary>
		public string NextWorkDay { get; set; }

		public int MemberCount { get; set; }
	}

	public class ShiftPositionData
	{
		public int ShiftPositionId { get; set; }

		public int ShiftId { get; set; }

		public int? DepartmentGroupId { get; set; }

		public string Name { get; set; }

		public int? RequiredRoleId { get; set; }

		public int? UnitId { get; set; }

		public int MinimumCount { get; set; }

		public bool IsRequired { get; set; }

		/// <summary>SeatQualificationModes: 0 Warn, 1 Block.</summary>
		public int QualificationMode { get; set; }

		public int? ActiveFromMinute { get; set; }

		public int? ActiveToMinute { get; set; }

		public int SortOrder { get; set; }
	}

	public class GetShiftPositionsResult : StandardApiResponseV4Base
	{
		public List<ShiftPositionData> Data { get; set; } = new List<ShiftPositionData>();
	}

	public class RoleCoverageData
	{
		public int PersonnelRoleCoverageId { get; set; }

		public int RoleId { get; set; }

		public int CoversRoleId { get; set; }

		public bool IsActing { get; set; }

		public string PayCode { get; set; }
	}

	public class GetRoleCoveragesResult : StandardApiResponseV4Base
	{
		public List<RoleCoverageData> Data { get; set; } = new List<RoleCoverageData>();
	}

	public class GetShiftDayPositionsResult : StandardApiResponseV4Base
	{
		public ShiftDayPositionsData Data { get; set; }
	}

	public class ShiftDayPositionsData
	{
		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		public int RequiredShortfall { get; set; }

		/// <summary>The caller may seat a blocked member anyway (OverrideSeat) and remove an override (Manage Rotations for the shift).</summary>
		public bool CanManage { get; set; }

		/// <summary>Move-up and backfill suggestions were worked out (suggestions=true, a seat is short and the reads succeeded).</summary>
		public bool HasSuggestions { get; set; }

		public List<PositionFillData> Positions { get; set; } = new List<PositionFillData>();
	}

	public class PositionFillData
	{
		public ShiftPositionData Position { get; set; }

		public string RoleName { get; set; }

		public bool Active { get; set; }

		public int Shortfall { get; set; }

		public List<SeatData> Seats { get; set; } = new List<SeatData>();

		/// <summary>Block mode: members kept out because their qualification is not current.</summary>
		public int BlockedCount { get; set; }

		/// <summary>Block mode: who is kept out (a supervisor may seat one anyway with OverrideSeat).</summary>
		public List<SeatMemberData> Blocked { get; set; } = new List<SeatMemberData>();

		/// <summary>Move-up and backfill suggestions for a short, active seat; empty unless asked for with suggestions=true. Nothing is assigned.</summary>
		public List<SeatSuggestionData> Suggestions { get; set; } = new List<SeatSuggestionData>();
	}

	public class SeatMemberData
	{
		public string UserId { get; set; }

		public string Name { get; set; }
	}

	public class SeatSuggestionData
	{
		/// <summary>0 MoveUp (an on-duty member seated elsewhere moves up), 1 Backfill (an off-duty member called in).</summary>
		public int Kind { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>The role that lets the member sit (the seat's role, or one that covers it).</summary>
		public string ViaRoleName { get; set; }

		public bool Acting { get; set; }

		public string PayCode { get; set; }

		/// <summary>Would sit with a qualification warning (Warn mode). Block mode never suggests an unqualified member.</summary>
		public bool QualificationWarning { get; set; }

		/// <summary>Backfill: marked available (stand-by) for the whole day.</summary>
		public bool StandBy { get; set; }

		/// <summary>Move up: the seat the member leaves.</summary>
		public int? FromShiftPositionId { get; set; }

		public string FromPositionName { get; set; }

		/// <summary>Move up: the seat the member leaves is optional.</summary>
		public bool FromOptionalSeat { get; set; }

		/// <summary>Move up: who could take the seat the member leaves; null for none.</summary>
		public string BackfillUserId { get; set; }

		public string BackfillName { get; set; }

		/// <summary>Move up: the backfill is already on duty (no call-in).</summary>
		public bool BackfillOnDuty { get; set; }
	}

	/// <summary>Seat a member the seat's Block mode keeps out, on one shift day (audited).</summary>
	public class OverrideSeatInput
	{
		public int ShiftDayId { get; set; }

		public int ShiftPositionId { get; set; }

		public string UserId { get; set; }
	}

	public class SeatData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>Filling the seat acting up through the coverage hierarchy (the acting badge).</summary>
		public bool Acting { get; set; }

		public string ViaRoleName { get; set; }

		public bool QualificationWarning { get; set; }

		/// <summary>Seated by a supervisor's override despite Block mode (the "Overridden" badge).</summary>
		public bool Overridden { get; set; }

		/// <summary>The override to remove with RemoveSeatOverride; null when not overridden.</summary>
		public int? ShiftSeatOverrideId { get; set; }

		/// <summary>Acting pay code, when acting.</summary>
		public string PayCode { get; set; }
	}

	/// <summary>
	/// Every rotation and position write. A refused or invalid write is HTTP 200 with Status "Failure" and Data.Success false; read Data.Error.
	/// </summary>
	public class RotationActionResult : StandardApiResponseV4Base
	{
		public RotationActionResultData Data { get; set; }
	}

	public class RotationActionResultData
	{
		/// <summary>The write was made (or, for a preview, planned). False: nothing was written and <see cref="Error"/> says why.</summary>
		public bool Success { get; set; }

		/// <summary>
		/// disabled, not_allowed, not_found, invalid_name, invalid_grid, pattern_in_use, invalid_crew, invalid_code, invalid_anchor,
		/// invalid_horizon, invalid_exception, invalid_rule, invalid_groups, not_a_rotation_shift, already_cancelled, not_blocked (a seat
		/// override for a member the seat does not keep out), invalid_time_off_type (a relief rule's time-off type is not an active type).
		/// </summary>
		public string Error { get; set; }

		/// <summary>invalid_grid only: cycle_out_of_range, no_crews, duplicate_crew, row_count_mismatch, row_length_mismatch, bad_token, no_work_days, too_many_crews, bad_crew_name.</summary>
		public string GridError { get; set; }

		/// <summary>
		/// On success, the row the action is about: the pattern, exception, relief rule, relief day, position or role coverage id it saved or
		/// removed (OverrideSeat: the override id). Rotation preview, save and remove return the ShiftId (not a ShiftRotationId; a preview saves nothing). Null on failure.
		/// </summary>
		public int? Id { get; set; }

		/// <summary>Save or preview of a shift rotation: days added, removed and kept (yyyy-MM-dd).</summary>
		public List<string> DaysAdded { get; set; } = new List<string>();

		public List<string> DaysRemoved { get; set; } = new List<string>();

		public List<string> DaysKept { get; set; } = new List<string>();

		public int ReliefDaysWritten { get; set; }
	}
}
