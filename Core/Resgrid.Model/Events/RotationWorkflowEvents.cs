using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened to a rotation (<see cref="RotationWorkflowEvent"/>). The trigger is 337 + the value (338, 339).</summary>
	public enum RotationWorkflowChanges
	{
		DaysGenerated = 1,
		PatternChanged = 2
	}

	/// <summary>
	/// Family "rotation_event" (Shifts SM3, shifts plan §12.2 F2, triggers 338-339): a rotation added shift days (the daily worker or an
	/// applied binding), or a pattern's grid, cycle or crews changed. Ids, counts and dates only.
	/// </summary>
	public class RotationWorkflowEvent
	{
		/// <summary>The first trigger value of the family; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 337;

		public int DepartmentId { get; set; }

		public RotationWorkflowChanges Change { get; set; }

		public int PatternId { get; set; }

		public int PatternVersion { get; set; }

		/// <summary>The shift that gained days (0 for a pattern change).</summary>
		public int ShiftId { get; set; }

		public string Crew { get; set; }

		public int DaysGenerated { get; set; }

		/// <summary>The last department-local date generated (the horizon).</summary>
		public DateTime? GeneratedThrough { get; set; }

		/// <summary>The first department-local date the change applies to.</summary>
		public DateTime? EffectiveFrom { get; set; }

		/// <summary>Who made the change; null for the worker.</summary>
		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>RotationDaysGenerated (338) or RotationPatternChanged (339).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
