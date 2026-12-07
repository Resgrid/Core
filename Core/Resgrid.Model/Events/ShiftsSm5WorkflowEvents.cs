using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened (<see cref="VacancyWorkflowEvent"/>). The trigger is 344 + the value.</summary>
	public enum VacancyWorkflowChanges
	{
		VacancyCreated = 1,
		OfferAccepted = 2,
		VacancyFilled = 3,
		VacancyUnfilled = 4,
		RecallStarted = 5,
		RecallClosed = 6
	}

	/// <summary>
	/// Family "vacancy_event" (Shifts SM5, shifts plan §12.2 F8, triggers 345-350): a vacancy opened, a member accepted an offer, a vacancy was
	/// filled or is still unfilled near its start, or an emergency recall or deployment poll started or closed. Ids, cause, mode, wave and
	/// counts only; never a reason or an answer's text. Time off and sick calls both read Cause "Absence" (D14).
	/// </summary>
	public class VacancyWorkflowEvent
	{
		/// <summary>The first trigger value of the family less one; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 344;

		public int DepartmentId { get; set; }

		public VacancyWorkflowChanges Change { get; set; }

		public int? VacancyId { get; set; }

		public int? CampaignId { get; set; }

		public int? RecallId { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		public int? PositionId { get; set; }

		public int? RoleId { get; set; }

		public int? GroupId { get; set; }

		public DateTime? StartsOn { get; set; }

		public DateTime? EndsOn { get; set; }

		/// <summary>
		/// <see cref="VacancyCauses"/> name (Absence, Understaffed, Deployment, Upstaff, Event); empty for recalls. Named VacancyCause, not
		/// the plan's "Cause": Cause is a protected Records column, and a payload field sharing a protected column name is blanked.
		/// </summary>
		public string VacancyCause { get; set; }

		/// <summary>Campaign <see cref="VacancyCampaignModes"/> name, or the recall's <see cref="RecallKinds"/> name.</summary>
		public string Mode { get; set; }

		public int Wave { get; set; }

		public int OffersSent { get; set; }

		/// <summary>Accepted or filled: the member.</summary>
		public string FilledByUserId { get; set; }

		/// <summary><see cref="VacancyFillMethods"/> name (Offer, Manual, ForcedHire).</summary>
		public string FilledVia { get; set; }

		public int ComingCount { get; set; }

		public int CantCount { get; set; }

		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>VacancyCreated (345) … RecallClosed (350).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
