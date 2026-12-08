using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened to an upcoming shift day's coverage (<see cref="ShiftCoverageWorkflowEvent"/>). The trigger is 339 + the value.</summary>
	public enum ShiftCoverageWorkflowChanges
	{
		Understaffed = 1,
		Restored = 2
	}

	/// <summary>
	/// Family "coverage_event" (Shifts SM4, shifts plan §12.2 F3, triggers 340-341): the look-ahead analyzer found an upcoming shift day short
	/// of a required role, position or minimum complement, or a shortfall it reported earlier is filled. Ids, counts and times only.
	/// </summary>
	public class ShiftCoverageWorkflowEvent
	{
		/// <summary>The first trigger value of the family less one; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 339;

		public int DepartmentId { get; set; }

		public ShiftCoverageWorkflowChanges Change { get; set; }

		public int AlertId { get; set; }

		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		/// <summary><see cref="ShiftCoverageAlertKinds"/>.</summary>
		public int Kind { get; set; }

		public int? GroupId { get; set; }

		public int? PositionId { get; set; }

		public int? RoleId { get; set; }

		public DateTime StartsOn { get; set; }

		public DateTime EndsOn { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		public int Shortfall => Math.Max(0, Required - Filled);

		/// <summary>Whole hours from the analyzer pass to the day's start.</summary>
		public int HoursAhead { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>ShiftUnderstaffed (340) or ShiftCoverageRestored (341).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}

	/// <summary>
	/// Family "availability_event" (Shifts SM4, shifts plan §12.2 F5, trigger 342): a member's availability or stand-by window was added,
	/// changed or removed. Member, kind, window and who changed it only.
	/// </summary>
	public class AvailabilityWorkflowEvent
	{
		public int DepartmentId { get; set; }

		public int AvailabilityId { get; set; }

		public string MemberUserId { get; set; }

		/// <summary><see cref="MemberAvailabilityKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>One-off windows: the start (UTC); recurring: the first date it applies (department local), or null.</summary>
		public DateTime? StartsOn { get; set; }

		/// <summary>One-off windows: the end (UTC); recurring: the last date it applies (department local), or null.</summary>
		public DateTime? EndsOn { get; set; }

		public bool IsRecurring { get; set; }

		public int? ResponseMinutes { get; set; }

		/// <summary>Added, Changed or Removed.</summary>
		public string Action { get; set; }

		/// <summary><see cref="MemberAvailabilitySources"/> name: Member, Supervisor, Integration, Converted.</summary>
		public string ChangedBy { get; set; }

		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		public WorkflowTriggerEventType Trigger => WorkflowTriggerEventType.AvailabilityChanged;
	}

	/// <summary>What happened to a labor rule (<see cref="LaborRuleWorkflowEvent"/>). The trigger is 342 + the value.</summary>
	public enum LaborRuleWorkflowChanges
	{
		Overridden = 1,
		SetActivated = 2
	}

	/// <summary>
	/// Family "labor_rule_event" (Shifts SM4, shifts plan §12.2 F6, triggers 343-344): someone went ahead with a Block or RequireReason
	/// finding, or a rule set was activated. Ids, kind, severity and subject; never the override reason.
	/// </summary>
	public class LaborRuleWorkflowEvent
	{
		public const int TriggerBase = 342;

		public int DepartmentId { get; set; }

		public LaborRuleWorkflowChanges Change { get; set; }

		public int RuleSetId { get; set; }

		public int RuleSetVersion { get; set; }

		public string PackKey { get; set; }

		/// <summary>Overridden: the rule's <see cref="LaborRuleKinds"/> name; activation: empty.</summary>
		public string RuleKind { get; set; }

		/// <summary>Overridden: the finding's <see cref="LaborRuleSeverities"/> name.</summary>
		public string Severity { get; set; }

		/// <summary>Overridden: the <see cref="LaborRulePoints"/> name it happened at.</summary>
		public string AppliesAt { get; set; }

		public string SubjectKind { get; set; }

		public string SubjectId { get; set; }

		/// <summary>Overridden: the member the rule protects.</summary>
		public string MemberUserId { get; set; }

		/// <summary>Activation: how many members the preview found with a finding in the next 28 days.</summary>
		public int ImpactedMembers { get; set; }

		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>LaborRuleOverridden (343) or LaborRuleSetActivated (344).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
