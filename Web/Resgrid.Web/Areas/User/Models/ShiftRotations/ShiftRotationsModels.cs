using System;
using System.Collections.Generic;

namespace Resgrid.Web.Areas.User.Models.ShiftRotations
{
	/// <summary>Banners and section tabs of the rotation pages (Shifts SM3).</summary>
	public sealed class RotationsShellView
	{
		public bool CanManageDepartment { get; set; }

		public bool CanManage { get; set; }

		public string Message { get; set; }

		public string Error { get; set; }
	}

	public sealed class RotationsIndexView
	{
		public bool CanManageDepartment { get; set; }

		public bool CanManage { get; set; }

		public List<RotationPatternRow> Patterns { get; set; } = new List<RotationPatternRow>();

		public List<ShiftRotationRow> Rotations { get; set; } = new List<ShiftRotationRow>();

		public List<CrewRow> Crews { get; set; } = new List<CrewRow>();

		public List<RotationPresetRow> Presets { get; set; } = new List<RotationPresetRow>();

		/// <summary>Shifts the member may set a rotation up on that have none yet.</summary>
		public List<ShiftChoice> UnboundShifts { get; set; } = new List<ShiftChoice>();
	}

	public sealed class RotationPatternRow
	{
		public int Id { get; set; }

		public string Name { get; set; }

		public int CycleDays { get; set; }

		public string Crews { get; set; }

		public int Version { get; set; }

		public string PresetName { get; set; }

		public int BoundShifts { get; set; }

		public int GapDays { get; set; }
	}

	public sealed class ShiftRotationRow
	{
		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public string PatternName { get; set; }

		public string Crew { get; set; }

		public string ShiftCode { get; set; }

		public string AnchorDate { get; set; }

		public string GeneratedThrough { get; set; }

		public bool IsActive { get; set; }

		public bool CanManage { get; set; }
	}

	public sealed class CrewRow
	{
		public string Crew { get; set; }

		public string ShiftName { get; set; }

		public string PatternName { get; set; }

		public bool OnDutyNow { get; set; }

		public bool WorksToday { get; set; }

		public string NextWorkDay { get; set; }

		public int Members { get; set; }
	}

	public sealed class RotationPresetRow
	{
		public string Key { get; set; }

		public string Name { get; set; }

		public string Description { get; set; }

		public int CycleDays { get; set; }

		public string Crews { get; set; }
	}

	public sealed class ShiftChoice
	{
		public int Id { get; set; }

		public string Name { get; set; }
	}

	public sealed class SimpleChoice
	{
		public string Value { get; set; }

		public string Text { get; set; }

		public bool Selected { get; set; }
	}

	/// <summary>The pattern editor (posted back as is).</summary>
	public sealed class RotationPatternInput
	{
		public int Id { get; set; }

		public string Name { get; set; }

		public int CycleDays { get; set; }

		/// <summary>Crew labels, comma separated (A,B,C).</summary>
		public string Crews { get; set; }

		/// <summary>One line per crew; tokens separated by spaces or commas, or one character per day when the line has no separators.</summary>
		public string GridText { get; set; }

		public string PresetKey { get; set; }
	}

	public sealed class RotationPatternEditView
	{
		public RotationPatternInput Input { get; set; } = new RotationPatternInput();

		public int Version { get; set; }

		public bool IsNew => Input.Id == 0;

		public List<string> Errors { get; set; } = new List<string>();

		/// <summary>Crew label and its tokens over one cycle (empty while the grid does not parse).</summary>
		public List<KeyValuePair<string, List<string>>> Grid { get; set; } = new List<KeyValuePair<string, List<string>>>();

		/// <summary>1-based cycle days no crew works.</summary>
		public List<int> GapDays { get; set; } = new List<int>();

		/// <summary>1-based cycle days two crews work the same code.</summary>
		public List<int> OverlapDays { get; set; } = new List<int>();

		public List<string> Codes { get; set; } = new List<string>();

		public int BoundShifts { get; set; }
	}

	public sealed class ShiftRotationInput
	{
		public int ShiftId { get; set; }

		public int RotationPatternId { get; set; }

		public string Crew { get; set; }

		public string ShiftCode { get; set; }

		/// <summary>yyyy-MM-dd, department local.</summary>
		public string AnchorDate { get; set; }

		public int GenerateDaysAhead { get; set; }

		public bool RemoveOffPatternDays { get; set; }

		/// <summary>"preview" or "apply".</summary>
		public string Submit { get; set; }
	}

	public sealed class DayExceptionInput
	{
		public int ShiftId { get; set; }

		public string Day { get; set; }

		public int Kind { get; set; }

		public string MovedToDay { get; set; }

		public string Note { get; set; }
	}

	public sealed class ReliefRuleInput
	{
		public int ShiftId { get; set; }

		public int ReliefRuleId { get; set; }

		public string Name { get; set; }

		public int EveryNthTour { get; set; }

		/// <summary>Member user id → relief group (0 or blank: not in the rule).</summary>
		public Dictionary<string, int> Groups { get; set; } = new Dictionary<string, int>();

		/// <summary>Grant each relief day as approved time off of this type (Shifts time off on); null or 0: plain relief leave.</summary>
		public int? TimeOffTypeId { get; set; }
	}

	public sealed class ShiftRotationView
	{
		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public ShiftRotationInput Input { get; set; } = new ShiftRotationInput();

		public bool IsBound { get; set; }

		public bool IsActive { get; set; }

		public string GeneratedThrough { get; set; }

		public List<SimpleChoice> Patterns { get; set; } = new List<SimpleChoice>();

		/// <summary>Every crew label of every pattern (for the crew picker).</summary>
		public List<string> CrewLabels { get; set; } = new List<string>();

		public List<string> Errors { get; set; } = new List<string>();

		public RotationPreviewView Preview { get; set; }

		public List<DayExceptionRow> Exceptions { get; set; } = new List<DayExceptionRow>();

		public List<SimpleChoice> ExceptionKinds { get; set; } = new List<SimpleChoice>();

		public List<ReliefRuleRow> ReliefRules { get; set; } = new List<ReliefRuleRow>();

		public ReliefRuleInput ReliefInput { get; set; } = new ReliefRuleInput();

		public List<ShiftMemberRow> Members { get; set; } = new List<ShiftMemberRow>();

		public List<ReliefDayRow> ReliefDays { get; set; } = new List<ReliefDayRow>();

		/// <summary>Shifts time off is on: the relief editor offers the time-off types.</summary>
		public bool TimeOffEnabled { get; set; }

		public List<SimpleChoice> TimeOffTypes { get; set; } = new List<SimpleChoice>();

		public int? SuggestedEveryNthTour { get; set; }

		public string Today { get; set; }
	}

	public sealed class RotationPreviewView
	{
		public int DaysToAdd { get; set; }

		public int DaysToRemove { get; set; }

		public int DaysKept { get; set; }

		public string GenerateThrough { get; set; }

		public List<string> FirstDays { get; set; } = new List<string>();

		public List<string> RemovedDays { get; set; } = new List<string>();

		public List<string> KeptDays { get; set; } = new List<string>();
	}

	public sealed class DayExceptionRow
	{
		public int Id { get; set; }

		public string Day { get; set; }

		public string Kind { get; set; }

		public string MovedTo { get; set; }

		public string Note { get; set; }
	}

	public sealed class ReliefRuleRow
	{
		public int Id { get; set; }

		public string Name { get; set; }

		public int EveryNthTour { get; set; }

		public bool IsActive { get; set; }

		public string AppliedThrough { get; set; }

		/// <summary>The time-off type the rule grants its relief days as; null for plain relief leave.</summary>
		public string TimeOffType { get; set; }

		public List<string> Members { get; set; } = new List<string>();
	}

	public sealed class ShiftMemberRow
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public int Group { get; set; }
	}

	public sealed class ReliefDayRow
	{
		public int Id { get; set; }

		public string Member { get; set; }

		public string Day { get; set; }

		public bool Cancelled { get; set; }

		public bool Past { get; set; }

		/// <summary>Granted as an approved time-off request (the rule names a time-off type).</summary>
		public bool AsTimeOff { get; set; }
	}

	public sealed class ShiftPositionInput
	{
		public int ShiftId { get; set; }

		public int ShiftPositionId { get; set; }

		public string Name { get; set; }

		public int? DepartmentGroupId { get; set; }

		public int? RequiredRoleId { get; set; }

		public int? UnitId { get; set; }

		public int MinimumCount { get; set; } = 1;

		public bool IsRequired { get; set; } = true;

		public int QualificationMode { get; set; }

		/// <summary>HH:mm, minutes from the shift day's start; blank for the whole day.</summary>
		public string ActiveFrom { get; set; }

		public string ActiveTo { get; set; }

		public int SortOrder { get; set; }
	}

	public sealed class ShiftPositionsView
	{
		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public List<ShiftPositionRow> Positions { get; set; } = new List<ShiftPositionRow>();

		public ShiftPositionInput Input { get; set; } = new ShiftPositionInput();

		public List<SimpleChoice> Groups { get; set; } = new List<SimpleChoice>();

		public List<SimpleChoice> Roles { get; set; } = new List<SimpleChoice>();

		public List<SimpleChoice> Units { get; set; } = new List<SimpleChoice>();

		public List<SimpleChoice> Modes { get; set; } = new List<SimpleChoice>();

		public List<string> Errors { get; set; } = new List<string>();

		public List<UpcomingDayRow> UpcomingDays { get; set; } = new List<UpcomingDayRow>();
	}

	public sealed class ShiftPositionRow
	{
		public int Id { get; set; }

		public string Name { get; set; }

		public string Group { get; set; }

		public string Role { get; set; }

		public string Unit { get; set; }

		public int MinimumCount { get; set; }

		public bool IsRequired { get; set; }

		public string Mode { get; set; }

		public string Window { get; set; }

		public int SortOrder { get; set; }
	}

	public sealed class UpcomingDayRow
	{
		public int ShiftDayId { get; set; }

		public string Day { get; set; }
	}

	public sealed class RoleCoverageInput
	{
		public int RoleId { get; set; }

		public int CoversRoleId { get; set; }

		public bool IsActing { get; set; }

		public string PayCode { get; set; }
	}

	public sealed class RoleCoverageView
	{
		public List<RoleCoverageRow> Rows { get; set; } = new List<RoleCoverageRow>();

		public RoleCoverageInput Input { get; set; } = new RoleCoverageInput();

		public List<SimpleChoice> Roles { get; set; } = new List<SimpleChoice>();

		public List<string> Errors { get; set; } = new List<string>();
	}

	public sealed class RoleCoverageRow
	{
		public int Id { get; set; }

		public string Role { get; set; }

		public string CoversRole { get; set; }

		public bool IsActing { get; set; }

		public string PayCode { get; set; }
	}

	public sealed class DayPositionsView
	{
		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		public string ShiftName { get; set; }

		public string Day { get; set; }

		public string Window { get; set; }

		public bool CanManage { get; set; }

		public int RequiredShortfall { get; set; }

		/// <summary>Move-up and backfill suggestions were worked out for the short seats.</summary>
		public bool HasSuggestions { get; set; }

		/// <summary>The evaluated moment as given ("at"), kept across the override forms.</summary>
		public string At { get; set; }

		/// <summary>The department's handover record definition key (Start handover); null when not installed or not allowed.</summary>
		public string HandoverDefinitionKey { get; set; }

		/// <summary>No handover record is installed and the member may install one from the template catalog.</summary>
		public bool CanInstallHandover { get; set; }

		public List<DayPositionRow> Positions { get; set; } = new List<DayPositionRow>();
	}

	public sealed class DayPositionRow
	{
		public int ShiftPositionId { get; set; }

		public string Name { get; set; }

		public bool IsRequired { get; set; }

		public bool Active { get; set; }

		public int MinimumCount { get; set; }

		public int Shortfall { get; set; }

		public List<DaySeatRow> Seats { get; set; } = new List<DaySeatRow>();

		public List<string> Blocked { get; set; } = new List<string>();

		/// <summary>Block mode: who is kept out, with ids for "Seat anyway".</summary>
		public List<DayMemberRow> BlockedMembers { get; set; } = new List<DayMemberRow>();

		public List<DaySuggestionRow> Suggestions { get; set; } = new List<DaySuggestionRow>();
	}

	public sealed class DayMemberRow
	{
		public string UserId { get; set; }

		public string Name { get; set; }
	}

	/// <summary>A move-up (an on-duty member seated elsewhere) or backfill (an off-duty member) who could fill a short seat. Nothing is assigned.</summary>
	public sealed class DaySuggestionRow
	{
		public bool MoveUp { get; set; }

		public string Name { get; set; }

		public string ViaRole { get; set; }

		public bool Acting { get; set; }

		public string PayCode { get; set; }

		public bool QualificationWarning { get; set; }

		public bool StandBy { get; set; }

		public string FromPosition { get; set; }

		public bool FromOptionalSeat { get; set; }

		/// <summary>Move up: who could take the seat left behind; null for none.</summary>
		public string Backfill { get; set; }

		public bool BackfillOnDuty { get; set; }
	}

	public sealed class DaySeatRow
	{
		public string Name { get; set; }

		public bool Acting { get; set; }

		public string ViaRole { get; set; }

		public string PayCode { get; set; }

		public bool QualificationWarning { get; set; }

		/// <summary>Seated by a supervisor's override despite Block mode.</summary>
		public bool Overridden { get; set; }

		public int? ShiftSeatOverrideId { get; set; }
	}
}
