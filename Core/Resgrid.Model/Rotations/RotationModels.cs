using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Shifts SM3: rotations, crews, exceptions, relief (Kelly) days, positions and the role coverage hierarchy (shifts plan §6 SM3, free
	// tier D28). Values stored as ints are append only; never renumber.

	/// <summary>What a <see cref="ShiftDayException"/> does to a rotation day.</summary>
	public enum ShiftDayExceptionKinds
	{
		/// <summary>No shift that day (a closure, a training day).</summary>
		Skip = 0,

		/// <summary>A holiday: no shift that day; reports can tell it apart from a skip.</summary>
		Holiday = 1,

		/// <summary>The day's shift runs on <see cref="ShiftDayException.MovedToDay"/> instead.</summary>
		Moved = 2
	}

	/// <summary>How a position treats a member whose qualification for the seat's role is not current (SF-21).</summary>
	public enum SeatQualificationModes
	{
		/// <summary>The member fills the seat with a warning (the default).</summary>
		Warn = 0,

		/// <summary>The member cannot fill the seat; it stays short until a qualified member takes it.</summary>
		Block = 1
	}

	/// <summary>
	/// A repeating work/off grid shared by one or more crews (R01). <see cref="Grid"/> holds one row per crew (rows separated by "|", in the
	/// order of <see cref="Crews"/>), each a comma-separated token per cycle day: "O" is off, anything else (W, D, N…) works that day under
	/// that code. A platoon is an ordinary Shift bound to the pattern through <see cref="ShiftRotation"/> (D8).
	/// </summary>
	[Table("RotationPatterns")]
	public class RotationPattern : IEntity
	{
		public const int MaxNameLength = 100;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int RotationPatternId { get; set; }

		public int DepartmentId { get; set; }

		public string Name { get; set; }

		/// <summary>Days in one cycle (1–366).</summary>
		public int CycleDays { get; set; }

		/// <summary>Crew labels, comma separated (A,B,C).</summary>
		public string Crews { get; set; }

		/// <summary>Rows per crew separated by "|"; tokens per day separated by ",".</summary>
		public string Grid { get; set; }

		/// <summary>The preset it started from (<see cref="RotationPresets"/>), or null for a custom pattern.</summary>
		public string PresetKey { get; set; }

		/// <summary>Bumped on every change to the grid, cycle or crews.</summary>
		public int Version { get; set; } = 1;

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		public bool IsDeleted { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return RotationPatternId; }
			set { RotationPatternId = (int)value; }
		}

		[NotMapped]
		public string TableName => "RotationPatterns";

		[NotMapped]
		public string IdName => "RotationPatternId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// Binds one Shift (one crew, D8) to a <see cref="RotationPattern"/>. The generation worker keeps the shift's days filled
	/// <see cref="GenerateDaysAhead"/> days ahead; past days are never rewritten.
	/// </summary>
	[Table("ShiftRotations")]
	public class ShiftRotation : IEntity
	{
		public const int DefaultDaysAhead = 400;
		public const int MaxDaysAhead = 800;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftRotationId { get; set; }

		public int DepartmentId { get; set; }

		public int ShiftId { get; set; }

		public int RotationPatternId { get; set; }

		/// <summary>The crew row this shift follows.</summary>
		public string Crew { get; set; }

		/// <summary>Only days carrying this work code (D for days, N for nights); null for any work day.</summary>
		public string ShiftCode { get; set; }

		/// <summary>The department-local date that is day 1 of the cycle.</summary>
		public DateTime AnchorDate { get; set; }

		public int GenerateDaysAhead { get; set; } = DefaultDaysAhead;

		/// <summary>The last department-local date generation has covered; null before the first run.</summary>
		public DateTime? GeneratedThrough { get; set; }

		/// <summary>The pattern version the shift's future days were last generated from.</summary>
		public int PatternVersion { get; set; }

		public bool IsActive { get; set; } = true;

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftRotationId; }
			set { ShiftRotationId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftRotations";

		[NotMapped]
		public string IdName => "ShiftRotationId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>A change to one rotation day: skipped, a holiday, or moved to another date. Kept as the record of the change.</summary>
	[Table("ShiftDayExceptions")]
	public class ShiftDayException : IEntity
	{
		public const int MaxNoteLength = 500;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftDayExceptionId { get; set; }

		public int DepartmentId { get; set; }

		public int ShiftId { get; set; }

		/// <summary>The department-local date the rotation would have worked.</summary>
		public DateTime Day { get; set; }

		/// <summary><see cref="ShiftDayExceptionKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>Moved: the department-local date the shift runs instead.</summary>
		public DateTime? MovedToDay { get; set; }

		public string Note { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftDayExceptionId; }
			set { ShiftDayExceptionId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftDayExceptions";

		[NotMapped]
		public string IdName => "ShiftDayExceptionId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// A relief (Kelly) rule on a rotation shift (R02): every Nth tour each member is off, staggered by relief group so about one member in
	/// N is off on any tour. Relief days are written to <see cref="ShiftReliefDay"/> and taken off the roster as off-duty leave.
	/// </summary>
	[Table("ReliefRules")]
	public class ReliefRule : IEntity
	{
		public const int MaxNameLength = 100;
		public const int MinEveryNthTour = 2;
		public const int MaxEveryNthTour = 30;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ReliefRuleId { get; set; }

		public int DepartmentId { get; set; }

		public int ShiftId { get; set; }

		public string Name { get; set; }

		/// <summary>N: a member is off one tour in N (Kelly: 7).</summary>
		public int EveryNthTour { get; set; }

		/// <summary>The department's Relief/Kelly time-off type, for reports and timecards.</summary>
		public int? TimeOffTypeId { get; set; }

		public bool IsActive { get; set; } = true;

		/// <summary>The last department-local date relief days have been written through.</summary>
		public DateTime? AppliedThrough { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ReliefRuleId; }
			set { ReliefRuleId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ReliefRules";

		[NotMapped]
		public string IdName => "ReliefRuleId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>A member's relief group (1..N) under a <see cref="ReliefRule"/>.</summary>
	[Table("ReliefRuleMembers")]
	public class ReliefRuleMember : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ReliefRuleMemberId { get; set; }

		public int DepartmentId { get; set; }

		public int ReliefRuleId { get; set; }

		public string UserId { get; set; }

		public int ReliefGroup { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ReliefRuleMemberId; }
			set { ReliefRuleMemberId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ReliefRuleMembers";

		[NotMapped]
		public string IdName => "ReliefRuleMemberId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>One relief day granted to one member (the ledger). Cancelling keeps the row and removes the off-duty leave.</summary>
	[Table("ShiftReliefDays")]
	public class ShiftReliefDay : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftReliefDayId { get; set; }

		public int DepartmentId { get; set; }

		public int ReliefRuleId { get; set; }

		public int ShiftId { get; set; }

		public string UserId { get; set; }

		/// <summary>The department-local date of the tour taken off.</summary>
		public DateTime Day { get; set; }

		/// <summary>The off-duty leave period that takes the member off the roster; null once cancelled.</summary>
		public int? MemberLeavePeriodId { get; set; }

		/// <summary>
		/// The approved time-off request the day was granted as, when the rule names a time-off type and time off is on (§4.4: system time off
		/// of the rule's type, so who's off, timecards and leave staffing see it). The request owns the leave period. Null for plain relief leave
		/// and once cancelled.
		/// </summary>
		public int? TimeOffRequestId { get; set; }

		public DateTime CreatedOn { get; set; }

		public DateTime? CancelledOn { get; set; }

		public string CancelledByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public bool IsCancelled => CancelledOn.HasValue;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftReliefDayId; }
			set { ShiftReliefDayId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftReliefDays";

		[NotMapped]
		public string IdName => "ShiftReliefDayId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsCancelled" };
	}

	/// <summary>
	/// A seat on a shift (R09, R22): a role a member must hold (or cover), optionally tied to a unit and a time of day, with a minimum count.
	/// A position without a unit is a minimum complement (N members with the interior qualification, D28).
	/// </summary>
	[Table("ShiftPositions")]
	public class ShiftPosition : IEntity
	{
		public const int MaxNameLength = 100;
		public const int MaxMinimumCount = 50;
		public const int MaxPresetKeyLength = 64;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftPositionId { get; set; }

		public int DepartmentId { get; set; }

		public int ShiftId { get; set; }

		/// <summary>The shift group (station) the seat belongs to; null for the whole shift.</summary>
		public int? DepartmentGroupId { get; set; }

		public string Name { get; set; }

		/// <summary>The personnel role the seat needs; null for any member.</summary>
		public int? RequiredRoleId { get; set; }

		/// <summary>The unit the seat rides; null for a complement seat.</summary>
		public int? UnitId { get; set; }

		public int MinimumCount { get; set; } = 1;

		/// <summary>A required seat counts toward the shift's shortfall; an optional one only shows.</summary>
		public bool IsRequired { get; set; } = true;

		/// <summary><see cref="SeatQualificationModes"/>.</summary>
		public int QualificationMode { get; set; }

		/// <summary>Minute of the shift day the seat starts to count (0–1439), with <see cref="ActiveToMinute"/>; null for all day.</summary>
		public int? ActiveFromMinute { get; set; }

		public int? ActiveToMinute { get; set; }

		public int SortOrder { get; set; }

		/// <summary>
		/// The pack preset the seat was added from (e.g. the ECC console preset "call-taker"), lowercase; null for a seat an admin or a template
		/// made. Set on insert only and kept through edits and renames. M0464's filtered unique index allows one live seat per (DepartmentId,
		/// ShiftId, PresetKey), so two requests adding the same preset at once cannot both insert it; seats without a key are not constrained.
		/// </summary>
		public string PresetKey { get; set; }

		public bool IsDeleted { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftPositionId; }
			set { ShiftPositionId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftPositions";

		[NotMapped]
		public string IdName => "ShiftPositionId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// The coverage hierarchy (VS16, R10): a member holding <see cref="RoleId"/> can fill a seat needing <see cref="CoversRoleId"/>. With
	/// <see cref="IsActing"/> the member fills it acting up (shown with an acting badge; SM7 reads <see cref="PayCode"/>).
	/// </summary>
	[Table("PersonnelRoleCoverages")]
	public class PersonnelRoleCoverage : IEntity
	{
		public const int MaxPayCodeLength = 32;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int PersonnelRoleCoverageId { get; set; }

		public int DepartmentId { get; set; }

		public int RoleId { get; set; }

		public int CoversRoleId { get; set; }

		public bool IsActing { get; set; }

		public string PayCode { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return PersonnelRoleCoverageId; }
			set { PersonnelRoleCoverageId = (int)value; }
		}

		[NotMapped]
		public string TableName => "PersonnelRoleCoverages";

		[NotMapped]
		public string IdName => "PersonnelRoleCoverageId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// A supervisor seated a member whose qualification for the seat is not current, on one shift day (§12.3 SeatQualificationOverridden). The
	/// member sits with a warning instead of being kept out in Block mode. One row per day, position and member; removing it deletes the row
	/// (both audited).
	/// </summary>
	[Table("ShiftSeatOverrides")]
	public class ShiftSeatOverride : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftSeatOverrideId { get; set; }

		public int DepartmentId { get; set; }

		public int ShiftDayId { get; set; }

		public int ShiftPositionId { get; set; }

		public string UserId { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftSeatOverrideId; }
			set { ShiftSeatOverrideId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftSeatOverrides";

		[NotMapped]
		public string IdName => "ShiftSeatOverrideId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}
}
