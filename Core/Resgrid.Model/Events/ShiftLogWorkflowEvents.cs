using System;

namespace Resgrid.Model.Events
{
	// Workforce Pro family F14 "shift_log_event" (SM12, shifts-scheduling-modernization-plan.md §12.2): same rules as the other Workforce Pro
	// families: ids, states, counts and UTC instants only; never an entry's text, the handover summary or any protected value, and no
	// property named after a protected column. Raised after the change is stored, only while the add-on is licensed. Records' own
	// lifecycle triggers (100-107) fire for the log as for any record; this family adds only what Records cannot express.

	/// <summary>What happened to a shift log (<see cref="ShiftLogWorkflowEvent"/>). The trigger is 320 + the value (321-323).</summary>
	public enum ShiftLogWorkflowChanges
	{
		Opened = 1,
		HandoverSigned = 2,
		HandoverAcknowledged = 3
	}

	/// <summary>
	/// Family F14 "shift_log_event" (SM12; triggers 321-323): a log opened for an anchor window, its outgoing crew signed the handover, or
	/// the incoming crew acknowledged it. Raised by ShiftLogService. <see cref="SignedByUserId"/> fills the user block.
	/// </summary>
	public class ShiftLogWorkflowEvent
	{
		/// <summary>The first trigger value of the family; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 320;

		public int DepartmentId { get; set; }

		public ShiftLogWorkflowChanges Change { get; set; }

		/// <summary>The log's Records record id.</summary>
		public string RecordId { get; set; }

		public string AnchorId { get; set; }

		/// <summary>ShiftGroup or DailyGroup.</summary>
		public string AnchorKind { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		public int GroupId { get; set; }

		public DateTime WindowStart { get; set; }

		public DateTime WindowEnd { get; set; }

		public int EntryCount { get; set; }

		/// <summary>Open SM10 tasks of the crew carried over at handover (a count; the tasks stay open).</summary>
		public int OpenTasksCarried { get; set; }

		public string SignedByUserId { get; set; }

		public string AcknowledgedByUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>ShiftLogOpened (321), ShiftLogHandoverSigned (322) or ShiftLogHandoverAcknowledged (323).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
