using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	/// <summary>Where a duty window comes from. Persisted in <see cref="ShiftDutyStaffingChange.SourceKind"/>; never renumber.</summary>
	public enum DutyWindowSourceKinds
	{
		/// <summary>A day of a shift (<see cref="ShiftDay"/>); SourceId is the ShiftDayId.</summary>
		ShiftDay = 1,

		/// <summary>
		/// A day of a static (unit) shift's crew (SM1, D6): SourceId is 0 and <see cref="ShiftDutyStaffingChange.SourceKey"/> holds the
		/// WorkshiftDayId (static shift ids are text). Only when the department's automation includes static shifts.
		/// </summary>
		StaticShiftDay = 2

		// SM4 time off is read as leave by the planner, not as a window source (shifts plan §13.12).
	}

	/// <summary>
	/// What shift-driven staffing did at the start or end of a duty window, and why. Persisted in
	/// <see cref="ShiftDutyStaffingChange.StartOutcome"/> / <see cref="ShiftDutyStaffingChange.EndOutcome"/>; never renumber.
	/// </summary>
	public enum ShiftDutyStaffingOutcomes
	{
		/// <summary>Claimed by a pass that has not finished yet; a later pass decides it again.</summary>
		Pending = 0,

		/// <summary>The staffing was changed.</summary>
		Applied = 1,

		/// <summary>The member's staffing was already the target; nothing was written.</summary>
		AlreadyAtTarget = 2,

		/// <summary>The member set a protected staffing (for example Unavailable) themselves; it was kept (D41).</summary>
		Protected = 3,

		/// <summary>The member is deleted, disabled or hidden; automation leaves them alone.</summary>
		Inactive = 4,

		/// <summary>End only: the member is on, or about to start, another shift, so their staffing stays.</summary>
		StillOnDuty = 5,

		/// <summary>End only, never final: the member is on a call, so the end waits (D42).</summary>
		Deferred = 6,

		/// <summary>The member's staffing changed after the change was due; that later change wins.</summary>
		Superseded = 7,

		/// <summary>The department's target matches none of its staffing levels; nothing was written.</summary>
		NoTarget = 8,

		/// <summary>The automation was switched off, or the shift taken out of it, while the window was open.</summary>
		Disabled = 9,

		/// <summary>The change kept failing until it was too late to make.</summary>
		Failed = 10,

		/// <summary>
		/// The member is on off-duty leave (leave of absence or approved time off, D45) when the window starts: the start writes nothing,
		/// and neither does that window's end.
		/// </summary>
		OnLeave = 11
	}

	/// <summary>
	/// One duty window (a member on one shift day) as shift-driven staffing saw it (M0440, shifts plan §13.5): when it started and
	/// ended, what was done at each end and the staffing rows written. The unique key (department, source, member, window start) is
	/// the claim that stops two passes changing the same member twice. Ids, instants and outcomes only; no free text.
	/// </summary>
	public class ShiftDutyStaffingChange : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftDutyStaffingChangeId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>A <see cref="DutyWindowSourceKinds"/> value.</summary>
		public int SourceKind { get; set; }

		/// <summary>The ShiftDayId for <see cref="DutyWindowSourceKinds.ShiftDay"/>; 0 for a static shift day.</summary>
		public int SourceId { get; set; }

		/// <summary>
		/// The text source id (M0454): the WorkshiftDayId for <see cref="DutyWindowSourceKinds.StaticShiftDay"/>, empty for shift days. Part
		/// of the window key.
		/// </summary>
		public string SourceKey { get; set; } = String.Empty;

		public int ShiftId { get; set; }

		public string UserId { get; set; }

		/// <summary>The window's start when it was first seen; part of the key, never changed.</summary>
		public DateTime WindowStartsOnUtc { get; set; }

		/// <summary>The window's end, kept current while the shift day is running (an edited end time moves it).</summary>
		public DateTime WindowEndsOnUtc { get; set; }

		/// <summary>A <see cref="ShiftDutyStaffingOutcomes"/> value.</summary>
		public int StartOutcome { get; set; }

		public DateTime StartDueOnUtc { get; set; }

		public DateTime? StartedOnUtc { get; set; }

		/// <summary>The staffing row the start wrote, when it wrote one.</summary>
		public int? StartUserStateId { get; set; }

		/// <summary>A <see cref="ShiftDutyStaffingOutcomes"/> value; null while the window is open.</summary>
		public int? EndOutcome { get; set; }

		public DateTime? EndDueOnUtc { get; set; }

		public DateTime? EndedOnUtc { get; set; }

		/// <summary>The staffing row the end wrote, when it wrote one.</summary>
		public int? EndUserStateId { get; set; }

		/// <summary>When the end first waited for the member to come off a call.</summary>
		public DateTime? DeferredSinceUtc { get; set; }

		/// <summary>How many passes tried to change this window's staffing and failed.</summary>
		public int Attempts { get; set; }

		public DateTime UpdatedOnUtc { get; set; }

		/// <summary>Open: the end has not been decided (or a pass claimed it and has not finished).</summary>
		[NotMapped]
		[JsonIgnore]
		public bool IsOpen => !EndOutcome.HasValue || EndOutcome.Value == (int)ShiftDutyStaffingOutcomes.Pending;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftDutyStaffingChangeId; }
			set { ShiftDutyStaffingChangeId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftDutyStaffingChanges";

		[NotMapped]
		public string IdName => "ShiftDutyStaffingChangeId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsOpen" };
	}
}
