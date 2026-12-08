using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Shifts SM4 availability, stand-by, member labor classes and partial/holdover/early-relief segments (shifts plan §4.3, §4.6, SM4;
	// free). Values stored as ints are append only; never renumber.

	/// <summary>What an availability window says (shifts plan §4.6, R13, R14).</summary>
	public enum MemberAvailabilityKinds
	{
		/// <summary>Can be called in or signed up.</summary>
		Available = 0,
		/// <summary>Cannot work (not leave: no approval, no pay).</summary>
		Unavailable = 1,
		/// <summary>Would rather work these hours (sign-up suggestions).</summary>
		Preferred = 2,
		/// <summary>On stand-by / on call: reachable and able to respond within <see cref="MemberAvailability.ResponseMinutes"/>.</summary>
		Standby = 3
	}

	/// <summary>Who wrote an availability window.</summary>
	public enum MemberAvailabilitySources
	{
		Member = 0,
		Supervisor = 1,
		Integration = 2,
		/// <summary>Converted from a member's Staffing Schedule (ScheduledTask UserStaffingLevel).</summary>
		Converted = 3
	}

	/// <summary>A member labor class (R28). <see cref="Custom"/> carries a department-defined name.</summary>
	public enum MemberLaborClassKinds
	{
		Career = 0,
		PartTime = 1,
		PerDiem = 2,
		Volunteer = 3,
		PaidOnCall = 4,
		Dispatcher = 5,
		Contractor = 6,
		Custom = 99
	}

	/// <summary>A supervisor's change to who worked which part of a shift day (SF-35, VS40 segments).</summary>
	public enum ShiftSegmentAdjustmentKinds
	{
		/// <summary>The member worked only [StartsOnUtc, EndsOnUtc] of their day.</summary>
		Partial = 0,
		/// <summary>The member stayed on past the day's end, until EndsOnUtc.</summary>
		Holdover = 1,
		/// <summary>The member came in before the day's start, from StartsOnUtc (relieving the outgoing crew early).</summary>
		EarlyRelief = 2
	}

	/// <summary>
	/// One availability window for a member (shifts plan §4.6): either a weekly recurrence (<see cref="DaysOfWeek"/> bits, a department-local
	/// start minute and a length, between optional local dates) or one-off UTC instants. Operational data (§12.5: kind and windows are pinned
	/// operational; there is no free-text note).
	/// </summary>
	[Table("MemberAvailabilities")]
	public class MemberAvailability : IEntity
	{
		/// <summary>Longest window, recurring or one-off (14 days).</summary>
		public const int MaxDurationMinutes = 14 * 24 * 60;

		/// <summary>Longest stand-by response time.</summary>
		public const int MaxResponseMinutes = 24 * 60;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int MemberAvailabilityId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary><see cref="MemberAvailabilityKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>Weekly recurrence: bit 0 Sunday … bit 6 Saturday (<see cref="DayOfWeek"/> order). 0 = a one-off window.</summary>
		public int DaysOfWeek { get; set; }

		/// <summary>Recurring: the department-local start, minutes from midnight (0–1439).</summary>
		public int? StartMinuteOfDay { get; set; }

		/// <summary>Recurring: the length in minutes (may run past midnight).</summary>
		public int? DurationMinutes { get; set; }

		/// <summary>Recurring: the first department-local date it applies (null = from now).</summary>
		public DateTime? EffectiveFrom { get; set; }

		/// <summary>Recurring: the last department-local date it applies (null = open-ended).</summary>
		public DateTime? EffectiveTo { get; set; }

		/// <summary>One-off: the window's start (UTC).</summary>
		public DateTime? StartsOnUtc { get; set; }

		/// <summary>One-off: the window's end (UTC).</summary>
		public DateTime? EndsOnUtc { get; set; }

		/// <summary>Stand-by: minutes the member needs to respond.</summary>
		public int? ResponseMinutes { get; set; }

		/// <summary>Optional staffing level (a custom state detail id, or a built-in UserStateTypes value) set when the window starts.</summary>
		public int? StaffingLevel { get; set; }

		/// <summary><see cref="MemberAvailabilitySources"/>.</summary>
		public int Source { get; set; }

		/// <summary>The Staffing Schedule this window was converted from (<see cref="MemberAvailabilitySources.Converted"/>).</summary>
		public int? ScheduledTaskId { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		public bool IsDeleted { get; set; }

		[NotMapped]
		public bool IsRecurring => DaysOfWeek != 0;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return MemberAvailabilityId; }
			set { MemberAvailabilityId = (int)value; }
		}

		[NotMapped]
		public string TableName => "MemberAvailabilities";

		[NotMapped]
		public string IdName => "MemberAvailabilityId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsRecurring" };
	}

	/// <summary>A member's labor class for a date range (R28). A member can hold several at once (career and volunteer, say).</summary>
	[Table("MemberLaborClasses")]
	public class MemberLaborClass : IEntity
	{
		public const int MaxCustomNameLength = 50;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int MemberLaborClassId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary><see cref="MemberLaborClassKinds"/>.</summary>
		public int ClassKind { get; set; }

		/// <summary>The department's name for a <see cref="MemberLaborClassKinds.Custom"/> class.</summary>
		public string CustomName { get; set; }

		/// <summary>First department-local date (null = always).</summary>
		public DateTime? EffectiveFrom { get; set; }

		/// <summary>Last department-local date (null = open-ended).</summary>
		public DateTime? EffectiveTo { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return MemberLaborClassId; }
			set { MemberLaborClassId = (int)value; }
		}

		[NotMapped]
		public string TableName => "MemberLaborClasses";

		[NotMapped]
		public string IdName => "MemberLaborClassId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// A partial, holdover or early-relief segment a supervisor recorded on a shift day (SF-35). The roster resolver applies it to the
	/// member's segment for the day (Partial narrows it) or adds a segment (Holdover after the end, EarlyRelief before the start).
	/// </summary>
	[Table("ShiftSegmentAdjustments")]
	public class ShiftSegmentAdjustment : IEntity
	{
		/// <summary>Longest holdover or early relief (24 h).</summary>
		public const int MaxExtensionMinutes = 24 * 60;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftSegmentAdjustmentId { get; set; }

		public int DepartmentId { get; set; }

		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		public string UserId { get; set; }

		/// <summary><see cref="ShiftSegmentAdjustmentKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>The group the member worked for (null = their slot's group).</summary>
		public int? DepartmentGroupId { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		public bool IsDeleted { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftSegmentAdjustmentId; }
			set { ShiftSegmentAdjustmentId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftSegmentAdjustments";

		[NotMapped]
		public string IdName => "ShiftSegmentAdjustmentId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}
}
