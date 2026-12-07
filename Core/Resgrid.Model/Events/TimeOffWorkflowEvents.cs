using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened to a time-off request (<see cref="TimeOffWorkflowEvent"/>). The trigger is 326 + the value (327-329).</summary>
	public enum TimeOffWorkflowChanges
	{
		Requested = 1,
		Decided = 2,
		Cancelled = 3
	}

	/// <summary>
	/// Family "time_off_event" (Shifts SM4, triggers 327-329): a member requested time off (pending, or approved on submission), a request
	/// was approved or denied, or approved time off was cancelled, withdrawn or ended early. Raised by TimeOffService after the change is
	/// stored. Ids, instants, states and counts only (shifts plan §12.2, D14): never the time-off type, the reason or a decision note.
	/// </summary>
	public class TimeOffWorkflowEvent
	{
		/// <summary>The first trigger value of the family; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 326;

		public int DepartmentId { get; set; }

		public TimeOffWorkflowChanges Change { get; set; }

		public int TimeOffRequestId { get; set; }

		/// <summary>The member the time off is for.</summary>
		public string UserId { get; set; }

		/// <summary>Who acted: the member, an approver, or empty for the sweep.</summary>
		public string ActorUserId { get; set; }

		/// <summary>The request's state after the change (TimeOffRequestStates name: Pending, Approved, Denied, Cancelled, Withdrawn).</summary>
		public string State { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public bool IsPartial { get; set; }

		public decimal Hours { get; set; }

		public int ShiftDays { get; set; }

		/// <summary>The member's group (0 when none).</summary>
		public int GroupId { get; set; }

		/// <summary>Decided outside the approver chain (an Approve Time Off holder).</summary>
		public bool OutsideChain { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>TimeOffRequested (327), TimeOffDecided (328) or TimeOffCancelled (329).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
