using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened to a timecard (<see cref="TimecardWorkflowEvent"/>). The trigger is 329 + the value (330-336).</summary>
	public enum TimecardWorkflowChanges
	{
		Submitted = 1,
		Approved = 2,
		Returned = 3,
		Locked = 4,
		Reopened = 5,
		ComplianceFlagged = 6,
		PayrollExported = 7
	}

	/// <summary>
	/// Family "timecard_event" (Workforce Pro SM7, §12.2 F10, triggers 330-336): a member signed their timecard, a supervisor approved or
	/// returned it, a period's card was locked or reopened, a submitted card carried a blocking compliance finding, or a payroll export batch
	/// was written (one event per batch: no timecard or member). Raised by WorkforcePayService after the change is stored. Ids, states, dates,
	/// hours and counts only: never notes, reasons, rates or amounts.
	/// </summary>
	public class TimecardWorkflowEvent
	{
		/// <summary>The first trigger value of the family; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 329;

		public int DepartmentId { get; set; }

		public TimecardWorkflowChanges Change { get; set; }

		/// <summary>The card (empty for PayrollExported).</summary>
		public string TimecardId { get; set; }

		/// <summary>The member the card belongs to (empty for PayrollExported).</summary>
		public string UserId { get; set; }

		/// <summary>Who acted: the member, a supervisor, or empty for the sweep.</summary>
		public string ActorUserId { get; set; }

		/// <summary>The card's state after the change (TimecardStates name: Open, Submitted, Approved, Locked, Exported).</summary>
		public string State { get; set; }

		public string PayCalendarId { get; set; }

		public DateTime PeriodStart { get; set; }

		/// <summary>The period's last day (inclusive).</summary>
		public DateTime PeriodEnd { get; set; }

		public decimal TotalHours { get; set; }

		public decimal RegularHours { get; set; }

		public decimal OvertimeHours { get; set; }

		public decimal LeaveHours { get; set; }

		public int FindingCount { get; set; }

		public int BlockingCount { get; set; }

		/// <summary>The member's group (0 when none).</summary>
		public int GroupId { get; set; }

		/// <summary>The export batch (PayrollExported only).</summary>
		public string ExportBatchId { get; set; }

		/// <summary>Cards in the batch (PayrollExported only).</summary>
		public int TimecardCount { get; set; }

		public DateTime OccurredOn { get; set; }

		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
