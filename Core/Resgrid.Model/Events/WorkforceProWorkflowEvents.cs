using System;

namespace Resgrid.Model.Events
{
	// Workforce Pro workflow families (shifts-scheduling-modernization-plan.md §12.2). Same rules as Events/ContentWorkflowEvents.cs:
	// ids, names of content, UTC instants, states and counts only; never a member's name or contact details, protected (ADP) values,
	// wellness or health data, or free text (a task's title, description, notes and comments never enter a workflow). Property names avoid
	// the protected-field catalog's column names. Raised in process after the change is stored, through ContentWorkflowContext.Publish;
	// Workforce Pro families only while the add-on is licensed (the admin family F15 excepted). Variables and samples come from
	// ContentWorkflowTriggers.

	/// <summary>What happened to a task (<see cref="DepartmentTaskWorkflowEvent"/>).</summary>
	public enum DepartmentTaskWorkflowChanges
	{
		Assigned = 1,
		Overdue = 2,
		Completed = 3,
		Verified = 4,
		Cancelled = 5
	}

	/// <summary>
	/// Family F12 "task_event" (SM10; triggers 307-311): a task was created for or reassigned to an audience, became overdue (once, the
	/// sweep), was completed, verified, or cancelled (including skipped and promoted). Raised by DepartmentTasksService.
	/// </summary>
	public class DepartmentTaskWorkflowEvent
	{
		public int DepartmentId { get; set; }

		public DepartmentTaskWorkflowChanges Change { get; set; }

		public string TaskId { get; set; }

		/// <summary>The task's number as issued ("TSK-2026-000012").</summary>
		public string TaskNumber { get; set; }

		public string CategoryId { get; set; }

		/// <summary>The category's name (department configuration).</summary>
		public string CategoryName { get; set; }

		/// <summary>Low, Normal, High or Urgent.</summary>
		public string Priority { get; set; }

		/// <summary>Open, InProgress, Blocked, Done, Verified or Cancelled.</summary>
		public string State { get; set; }

		/// <summary>Person, Role, Group or Unit.</summary>
		public string AudienceKind { get; set; }

		/// <summary>The member's user id, or the role, group or unit id as text.</summary>
		public string AudienceId { get; set; }

		/// <summary>The member the task is with: the person it is for, or who claimed it (empty for an unclaimed shared task).</summary>
		public string AssigneeUserId { get; set; }

		public DateTime? DueOn { get; set; }

		/// <summary>Manual, ChecklistItem, RecordRow, InspectionViolation, Call or Recurrence.</summary>
		public string SourceKind { get; set; }

		/// <summary>The source's id (a completion, a record, a violation, a call) when there is one.</summary>
		public string SourceId { get; set; }

		public int? CallId { get; set; }

		public string WorkOrderId { get; set; }

		public string RecurrenceId { get; set; }

		/// <summary>Cancelled: Cancelled, Skipped or Promoted.</summary>
		public string CancelKind { get; set; }

		/// <summary>The member who caused it (empty for the sweep).</summary>
		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		public WorkflowTriggerEventType Trigger
		{
			get
			{
				switch (Change)
				{
					case DepartmentTaskWorkflowChanges.Overdue: return WorkflowTriggerEventType.TaskOverdue;
					case DepartmentTaskWorkflowChanges.Completed: return WorkflowTriggerEventType.TaskCompleted;
					case DepartmentTaskWorkflowChanges.Verified: return WorkflowTriggerEventType.TaskVerified;
					case DepartmentTaskWorkflowChanges.Cancelled: return WorkflowTriggerEventType.TaskCancelled;
					default: return WorkflowTriggerEventType.TaskAssigned;
				}
			}
		}
	}

	/// <summary>What happened to a checklist run's review (<see cref="ChecklistReviewWorkflowEvent"/>).</summary>
	public enum ChecklistReviewWorkflowChanges
	{
		Requested = 1,
		Overdue = 2,
		Acknowledged = 3,
		Returned = 4,
		Approved = 5
	}

	/// <summary>
	/// Family F13 "checklist_review" (SM11; triggers 316-320): a submitted run needs review, its review became overdue (once), or a reviewer
	/// acknowledged, returned or approved it. Raised by ChecklistReviewService. <see cref="ForUserId"/> is the reviewer for Requested and
	/// Overdue (a Person reviewer; empty for a role or group) and the submitter otherwise.
	/// </summary>
	public class ChecklistReviewWorkflowEvent
	{
		public int DepartmentId { get; set; }

		public ChecklistReviewWorkflowChanges Change { get; set; }

		public string ReviewId { get; set; }

		public string CompletionId { get; set; }

		public string DefinitionId { get; set; }

		public string VersionId { get; set; }

		public string OccurrenceId { get; set; }

		/// <summary>Pending, Acknowledged, Returned or Approved.</summary>
		public string ReviewState { get; set; }

		/// <summary>FailedOnly or All.</summary>
		public string ReviewPolicy { get; set; }

		public string ForUserId { get; set; }

		/// <summary>The member who reviewed (empty while pending).</summary>
		public string ReviewerUserId { get; set; }

		public string SubmitterUserId { get; set; }

		public DateTime? ReviewDueOn { get; set; }

		public int FailedItemCount { get; set; }

		/// <summary>A correction run: the returned run it corrects.</summary>
		public string CorrectsCompletionId { get; set; }

		/// <summary>Approved: the signature level used (0 none, 1 attest, 2 step-up).</summary>
		public int SignatureLevel { get; set; }

		public DateTime OccurredOn { get; set; }

		public WorkflowTriggerEventType Trigger
		{
			get
			{
				switch (Change)
				{
					case ChecklistReviewWorkflowChanges.Overdue: return WorkflowTriggerEventType.ChecklistReviewOverdue;
					case ChecklistReviewWorkflowChanges.Acknowledged: return WorkflowTriggerEventType.ChecklistReviewAcknowledged;
					case ChecklistReviewWorkflowChanges.Returned: return WorkflowTriggerEventType.ChecklistReturned;
					case ChecklistReviewWorkflowChanges.Approved: return WorkflowTriggerEventType.ChecklistApproved;
					default: return WorkflowTriggerEventType.ChecklistReviewRequested;
				}
			}
		}
	}

	/// <summary>What happened to the department's Workforce Pro add-on (<see cref="WorkforceProAdminWorkflowEvent"/>).</summary>
	public enum WorkforceProAdminWorkflowChanges
	{
		GraceStarted = 1,
		AddonLapsed = 2,
		AddonReactivated = 3,
		SeatsChanged = 4
	}

	/// <summary>
	/// Family F15 "workforce_pro_admin" (triggers 312-315): a failed renewal entered the 7-day dunning grace, the add-on lapsed (read-only)
	/// or came back, or member seats were switched on or off (counts only, never who). Raised once per transition (the sweep compares
	/// WorkforceProAddonStates) or per seat change (WorkforceProSeatService).
	/// </summary>
	public class WorkforceProAdminWorkflowEvent
	{
		public int DepartmentId { get; set; }

		public WorkforceProAdminWorkflowChanges Change { get; set; }

		/// <summary>Lapsed: RenewalCancelled, PaymentFailed, Refunded or Unknown.</summary>
		public string LapseReason { get; set; }

		public DateTime? LapsedSince { get; set; }

		public DateTime? PaidThrough { get; set; }

		public DateTime? GraceEndsOn { get; set; }

		public int Packs { get; set; }

		public int? PreviousPacks { get; set; }

		public int SeatsAdded { get; set; }

		public int SeatsRemoved { get; set; }

		public int? EnabledSeats { get; set; }

		/// <summary>The admin who changed the seats (empty for a billing transition).</summary>
		public string UserId { get; set; }

		public DateTime OccurredOn { get; set; }

		public WorkflowTriggerEventType Trigger
		{
			get
			{
				switch (Change)
				{
					case WorkforceProAdminWorkflowChanges.AddonLapsed: return WorkflowTriggerEventType.WorkforceProAddonLapsed;
					case WorkforceProAdminWorkflowChanges.AddonReactivated: return WorkflowTriggerEventType.WorkforceProAddonReactivated;
					case WorkforceProAdminWorkflowChanges.SeatsChanged: return WorkflowTriggerEventType.WorkforceProSeatsChanged;
					default: return WorkflowTriggerEventType.WorkforceProGraceStarted;
				}
			}
		}
	}
}
