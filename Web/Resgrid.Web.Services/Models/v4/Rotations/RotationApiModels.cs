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

		public int? TimeOffTypeId { get; set; }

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
	}

	public class SeatData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>Filling the seat acting up through the coverage hierarchy (the acting badge).</summary>
		public bool Acting { get; set; }

		public string ViaRoleName { get; set; }

		public bool QualificationWarning { get; set; }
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
		/// invalid_horizon, invalid_exception, invalid_rule, invalid_groups, not_a_rotation_shift, already_cancelled.
		/// </summary>
		public string Error { get; set; }

		/// <summary>invalid_grid only: cycle_out_of_range, no_crews, duplicate_crew, row_count_mismatch, row_length_mismatch, bad_token, no_work_days, too_many_crews, bad_crew_name.</summary>
		public string GridError { get; set; }

		/// <summary>
		/// On success, the row the action is about: the pattern, exception, relief rule, relief day, position or role coverage id it saved or
		/// removed. Rotation preview, save and remove return the ShiftId (not a ShiftRotationId; a preview saves nothing). Null on failure.
		/// </summary>
		public int? Id { get; set; }

		/// <summary>Save or preview of a shift rotation: days added, removed and kept (yyyy-MM-dd).</summary>
		public List<string> DaysAdded { get; set; } = new List<string>();

		public List<string> DaysRemoved { get; set; } = new List<string>();

		public List<string> DaysKept { get; set; } = new List<string>();

		public int ReliefDaysWritten { get; set; }
	}
}
