using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened (<see cref="CallbackWorkflowEvent"/>). The trigger is 361 + the value.</summary>
	public enum CallbackWorkflowChanges
	{
		CallbackListChanged = 1,
		CallbackListReset = 2,
		ForcedHireAssigned = 3
	}

	/// <summary>
	/// Family "callback_event" (Workforce Pro SM6, shifts plan §12.2 F9, triggers 362-364): a ranking list was created or changed, a list was
	/// reset, or a forced hire filled a vacancy. Ids, the list's version and ordering, counts and instants only; never a reason, an hour count or
	/// a note. Raised only while the add-on is in force.
	/// </summary>
	public class CallbackWorkflowEvent
	{
		/// <summary>The first trigger value of the family less one; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 361;

		public int DepartmentId { get; set; }

		public CallbackWorkflowChanges Change { get; set; }

		public int CallbackListId { get; set; }

		public int ListVersion { get; set; }

		/// <summary><see cref="Hiring.CallbackListStyles"/> name (Rotating, HoursBased, Seniority, Static).</summary>
		public string Ordering { get; set; }

		/// <summary>ForcedHireAssigned: the vacancy filled.</summary>
		public int? VacancyId { get; set; }

		/// <summary>ForcedHireAssigned: the member placed.</summary>
		public string MemberUserId { get; set; }

		/// <summary>CallbackListReset: members on the list at the reset.</summary>
		public int MembersReset { get; set; }

		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>CallbackListChanged (362) … ForcedHireAssigned (364).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
