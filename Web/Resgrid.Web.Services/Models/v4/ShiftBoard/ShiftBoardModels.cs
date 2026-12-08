using System.Collections.Generic;
using Resgrid.Web.Services.Models.v4.LaborRules;

namespace Resgrid.Web.Services.Models.v4.ShiftBoard
{
	/// <summary>
	/// The roster board (Shifts SM2, shifts plan §5.3): shift days in a department-local date range with their groups, role needs, seats and the
	/// members on each day (with their resolver segments, certification warnings and conflicts), the member pool and, when the department counts
	/// static crews as on duty, the static shift crews alongside. The web board and the Omni day board read this.
	/// </summary>
	public class ShiftBoardResult : StandardApiResponseV4Base
	{
		/// <summary>Response Data</summary>
		public ShiftBoardData Data { get; set; } = new ShiftBoardData();
	}

	/// <summary>A board read</summary>
	public class ShiftBoardData
	{
		/// <summary>First department-local day, yyyy-MM-dd</summary>
		public string Start { get; set; }

		/// <summary>Last department-local day (inclusive), yyyy-MM-dd</summary>
		public string End { get; set; }

		/// <summary>The department's time zone id (Windows or IANA, as stored on the department)</summary>
		public string TimeZone { get; set; }

		/// <summary>Department-local today, yyyy-MM-dd</summary>
		public string Today { get; set; }

		/// <summary>When the board was read, UTC, ISO 8601</summary>
		public string GeneratedOnUtc { get; set; }

		/// <summary>The caller supervises at least one group (may change some day on the board)</summary>
		public bool CanManage { get; set; }

		/// <summary>Static (unit) crews count as on duty (roster settings): <see cref="StaticCrews"/> is filled</summary>
		public bool StaticCrewsOnDuty { get; set; }

		/// <summary>Seats (SM3 positions) were evaluated for the days (rotations on and a day read or a range of at most 7 days)</summary>
		public bool PositionsIncluded { get; set; }

		/// <summary>The shifts with days on the board (or the requested shift)</summary>
		public List<BoardShiftData> Shifts { get; set; } = new List<BoardShiftData>();

		/// <summary>Every shift of the department, for the shift filter</summary>
		public List<BoardShiftOptionData> ShiftOptions { get; set; } = new List<BoardShiftOptionData>();

		/// <summary>Personnel roles named on the board</summary>
		public List<BoardRoleData> Roles { get; set; } = new List<BoardRoleData>();

		/// <summary>Department groups named on the board</summary>
		public List<BoardGroupData> Groups { get; set; } = new List<BoardGroupData>();

		/// <summary>
		/// The member pool: for supervisors every active member of the department; for others only the members on the board's days
		/// </summary>
		public List<BoardPoolMemberData> Members { get; set; } = new List<BoardPoolMemberData>();

		/// <summary>The shift days on the board, by day then shift</summary>
		public List<BoardDayData> Days { get; set; } = new List<BoardDayData>();

		/// <summary>Static (unit) shift crews in the range, when <see cref="StaticCrewsOnDuty"/></summary>
		public List<BoardStaticCrewDayData> StaticCrews { get; set; } = new List<BoardStaticCrewDayData>();
	}

	public class BoardShiftOptionData
	{
		public int ShiftId { get; set; }

		public string Name { get; set; }

		public string Color { get; set; }

		/// <summary>0 Assigned (has a standing roster, so "From this day on" applies), 1 Signup (day-only changes).</summary>
		public int AssignmentType { get; set; }
	}

	public class BoardShiftData
	{
		public int ShiftId { get; set; }

		public string Name { get; set; }

		public string Code { get; set; }

		public string Color { get; set; }

		/// <summary>Start minute of the department-local day (0-1439), SM1 time model</summary>
		public int? StartMinuteOfDay { get; set; }

		/// <summary>Length in minutes (up to 336 hours)</summary>
		public int? DurationMinutes { get; set; }

		/// <summary>0 assigned (standing roster), 1 sign-up</summary>
		public int AssignmentType { get; set; }

		/// <summary>The caller may change every group of this shift</summary>
		public bool CanManage { get; set; }

		public List<BoardShiftGroupData> Groups { get; set; } = new List<BoardShiftGroupData>();
	}

	public class BoardShiftGroupData
	{
		public int GroupId { get; set; }

		public string Name { get; set; }

		/// <summary>The caller may change this group's roster</summary>
		public bool CanManage { get; set; }

		public List<BoardGroupRoleData> Roles { get; set; } = new List<BoardGroupRoleData>();
	}

	public class BoardGroupRoleData
	{
		public int RoleId { get; set; }

		public int Required { get; set; }
	}

	public class BoardRoleData
	{
		public int RoleId { get; set; }

		public string Name { get; set; }
	}

	public class BoardGroupData
	{
		public int GroupId { get; set; }

		public string Name { get; set; }
	}

	public class BoardPoolMemberData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>The member's department group (0 when none)</summary>
		public int GroupId { get; set; }

		public List<int> RoleIds { get; set; } = new List<int>();

		/// <summary>Hidden in the department (shown to supervisors only)</summary>
		public bool Hidden { get; set; }
	}

	public class BoardDayData
	{
		public int ShiftDayId { get; set; }

		public int ShiftId { get; set; }

		/// <summary>Department-local day, yyyy-MM-dd</summary>
		public string Date { get; set; }

		/// <summary>UTC, ISO 8601</summary>
		public string StartsOnUtc { get; set; }

		/// <summary>UTC, ISO 8601</summary>
		public string EndsOnUtc { get; set; }

		/// <summary>Running now</summary>
		public bool IsActive { get; set; }

		/// <summary>Ended: no changes</summary>
		public bool IsPast { get; set; }

		/// <summary>Leave could not be read: someone on leave may show as on duty</summary>
		public bool LeaveUnavailable { get; set; }

		/// <summary>People still needed over every group and role</summary>
		public int OpenSlots { get; set; }

		/// <summary>Empty seats on required, active positions (0 when positions are not included)</summary>
		public int RequiredShortfall { get; set; }

		public List<BoardDayGroupData> Groups { get; set; } = new List<BoardDayGroupData>();

		public List<BoardPositionData> Positions { get; set; } = new List<BoardPositionData>();
	}

	public class BoardDayGroupData
	{
		/// <summary>The department group; 0 for members on the shift without a group</summary>
		public int GroupId { get; set; }

		public List<BoardNeedData> Needs { get; set; } = new List<BoardNeedData>();

		public List<BoardMemberData> Members { get; set; } = new List<BoardMemberData>();
	}

	public class BoardNeedData
	{
		public int RoleId { get; set; }

		/// <summary>People still needed in the role (0 when filled)</summary>
		public int Needed { get; set; }
	}

	public class BoardMemberData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public int GroupId { get; set; }

		/// <summary>How the member is on the day: 0 standing roster, 1 sign-up, 2 supervisor assigned, 3 trade</summary>
		public int Source { get; set; }

		public int? ShiftSignupId { get; set; }

		/// <summary>Waiting for approval: shown, not on duty</summary>
		public bool Pending { get; set; }

		/// <summary>Off (time off or other leave). Shown as "Off", never the leave type.</summary>
		public bool OnLeave { get; set; }

		/// <summary>Hidden member (supervisors only)</summary>
		public bool Hidden { get; set; }

		/// <summary>For a trade: whose slot it was</summary>
		public string TradedFromUserId { get; set; }

		public List<int> RoleIds { get; set; } = new List<int>();

		/// <summary>
		/// The member's resolver segments for the day: usually one for the whole day, or partial, holdover and early relief windows
		/// </summary>
		public List<BoardSegmentData> Segments { get; set; } = new List<BoardSegmentData>();

		public List<BoardCertificationWarningData> CertificationWarnings { get; set; } = new List<BoardCertificationWarningData>();

		public List<BoardConflictData> Conflicts { get; set; } = new List<BoardConflictData>();
	}

	public class BoardSegmentData
	{
		public string StartsOnUtc { get; set; }

		public string EndsOnUtc { get; set; }

		/// <summary>RosterSegmentSources: 0 standing, 1 sign-up, 2 assigned, 3 trade, 6 callback, 7 holdover, 8 early relief, 9 partial</summary>
		public int Source { get; set; }
	}

	public class BoardCertificationWarningData
	{
		public int RoleId { get; set; }

		/// <summary>The certification types missing or lapsed (codes, comma separated)</summary>
		public string Reason { get; set; }
	}

	public class BoardConflictData
	{
		/// <summary>1 another shift or crew, 2 deployment, 3 calendar item, 4 class session</summary>
		public int Kind { get; set; }

		public string Label { get; set; }

		public string StartsOnUtc { get; set; }

		public string EndsOnUtc { get; set; }
	}

	public class BoardPositionData
	{
		public int ShiftPositionId { get; set; }

		public string Name { get; set; }

		/// <summary>The group the seat belongs to; 0 for the whole shift</summary>
		public int GroupId { get; set; }

		/// <summary>The role the seat needs; 0 for any member</summary>
		public int RoleId { get; set; }

		public int UnitId { get; set; }

		public int MinimumCount { get; set; }

		public bool IsRequired { get; set; }

		/// <summary>The seat's time window includes the day's start</summary>
		public bool Active { get; set; }

		public int Shortfall { get; set; }

		public List<BoardSeatData> Seats { get; set; } = new List<BoardSeatData>();

		/// <summary>Block mode: members who hold the role but whose qualification is not current</summary>
		public List<string> BlockedUserIds { get; set; } = new List<string>();
	}

	public class BoardSeatData
	{
		public string UserId { get; set; }

		public int ViaRoleId { get; set; }

		public bool Acting { get; set; }

		public bool QualificationWarning { get; set; }
	}

	public class BoardStaticCrewDayData
	{
		public string WorkshiftId { get; set; }

		public string WorkshiftDayId { get; set; }

		public string Name { get; set; }

		public string Color { get; set; }

		/// <summary>Department-local day, yyyy-MM-dd</summary>
		public string Date { get; set; }

		public string StartsOnUtc { get; set; }

		public string EndsOnUtc { get; set; }

		public List<BoardStaticUnitData> Units { get; set; } = new List<BoardStaticUnitData>();
	}

	public class BoardStaticUnitData
	{
		/// <summary>0 when the crew member is not tied to a unit</summary>
		public int UnitId { get; set; }

		public string Name { get; set; }

		public List<BoardStaticMemberData> Members { get; set; } = new List<BoardStaticMemberData>();
	}

	public class BoardStaticMemberData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public bool OnLeave { get; set; }
	}

	/// <summary>The scope of a board change (VS9)</summary>
	public enum BoardChangeScopes
	{
		/// <summary>This day only: a supervisor assignment or removal for the one day</summary>
		DayOnly = 0,

		/// <summary>From this day on: the standing roster, effective from the day (agent B's effective-dated ShiftPersons)</summary>
		FromThisDayOn = 1
	}

	/// <summary>Put a member on a shift day</summary>
	public class BoardAssignInput
	{
		public int ShiftDayId { get; set; }

		public string UserId { get; set; }

		/// <summary>The shift group; null or 0 for the shift without a group</summary>
		public int? GroupId { get; set; }

		/// <summary><see cref="BoardChangeScopes"/></summary>
		public int Scope { get; set; }

		/// <summary>Labor rules: the reason to go ahead past RequireReason findings</summary>
		public string LaborRuleReason { get; set; }
	}

	/// <summary>Move a member from one group to another on a shift day</summary>
	public class BoardMoveInput
	{
		public int ShiftDayId { get; set; }

		public string UserId { get; set; }

		public int? FromGroupId { get; set; }

		public int? ToGroupId { get; set; }

		public int Scope { get; set; }

		public string LaborRuleReason { get; set; }

		public string Note { get; set; }
	}

	/// <summary>Take a member off a shift day</summary>
	public class BoardRemoveInput
	{
		public int ShiftDayId { get; set; }

		public string UserId { get; set; }

		/// <summary>Only the member's entry in this group (0 for the shift without a group); null takes them off every group of the day</summary>
		public int? GroupId { get; set; }

		public int Scope { get; set; }

		public string Note { get; set; }
	}

	/// <summary>Put a member on a shift day in a seat's group so the seat evaluator seats them</summary>
	public class BoardSeatInput
	{
		public int ShiftDayId { get; set; }

		public int ShiftPositionId { get; set; }

		public string UserId { get; set; }

		public string LaborRuleReason { get; set; }
	}

	/// <summary>The result of a board change, with the day as it is after the change</summary>
	public class ShiftBoardActionResult : StandardApiResponseV4Base
	{
		/// <summary>Id of the signup that was created or changed (when there is one)</summary>
		public string Id { get; set; }

		/// <summary>Why the change failed (snake_case code), empty on success</summary>
		public string ErrorCode { get; set; }

		/// <summary>Labor rules: send the change again with LaborRuleReason (error code requires_reason)</summary>
		public bool RequiresReason { get; set; }

		/// <summary>Labor rule findings: why the change was refused, or Warn/Info findings of one that went ahead</summary>
		public List<LaborRuleFindingData> LaborRuleFindings { get; set; } = new List<LaborRuleFindingData>();

		/// <summary>The day after the change (null when it failed before reading the day)</summary>
		public BoardDayData Data { get; set; }
	}
}
