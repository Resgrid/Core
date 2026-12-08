using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened (<see cref="ShiftWorkflowEvent"/>). The trigger is 350 + the value.</summary>
	public enum ShiftWorkflowChanges
	{
		ShiftDeleted = 1,
		ShiftDaysChanged = 2,
		ShiftRosterChanged = 3,
		ShiftSignupAdded = 4,
		ShiftSignupRemoved = 5,
		ShiftDayStarting = 6
	}

	/// <summary>
	/// Family "shift_event" (shifts plan §12.2 F1, triggers 351-356): a shift was deleted, days were added to or removed from it, a shift
	/// day's roster changed, a member was added to or removed from a shift day, or a shift day is about to start (the department's reminder
	/// lead). Ids, names, counts, kinds and instants only; never the trade note or reason text (D38, §12.2 rule 2).
	/// </summary>
	public class ShiftWorkflowEvent
	{
		/// <summary>The first trigger value of the family less one; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 350;

		public int DepartmentId { get; set; }

		public ShiftWorkflowChanges Change { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		public string ShiftName { get; set; }

		public string ShiftCode { get; set; }

		/// <summary><see cref="ShiftAssignmentTypes"/> name (Assigned, Signup).</summary>
		public string AssignmentType { get; set; }

		public int? GroupId { get; set; }

		public DateTime? StartsOn { get; set; }

		public DateTime? EndsOn { get; set; }

		/// <summary>Added or removed: the member.</summary>
		public string MemberUserId { get; set; }

		/// <summary>How the member is on the day: Standing, Signup, SupervisorAssigned, Trade, Static or Dispatcher.</summary>
		public string Source { get; set; }

		/// <summary>Removed: Withdrawn, RemovedBySupervisor or Denied.</summary>
		public string RemovalKind { get; set; }

		public int DaysAdded { get; set; }

		public int DaysRemoved { get; set; }

		public DateTime? FirstDay { get; set; }

		public DateTime? LastDay { get; set; }

		public int MembersAdded { get; set; }

		public int MembersRemoved { get; set; }

		/// <summary>ShiftDayStarting: how many minutes before the start it fired.</summary>
		public int LeadMinutes { get; set; }

		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>ShiftDeleted (351) … ShiftDayStarting (356).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
