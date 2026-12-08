using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.LaborRules
{
	// Shifts SM4 labor rules (v4). Department-local dates are "yyyy-MM-dd" strings; moments are UTC. Every route is 404 while the department's
	// Shifts.LaborRules flag or the Shifts module is off. Kinds, severities and points are the LaborRuleKinds / LaborRuleSeverities /
	// LaborRulePoints numbers; Parameters is the kind's JSON (Hours, Ratio, WindowHours, Days, DaysOff, WindowDays, ReferenceWeeks,
	// JoinGapMinutes, NightStartMinute, NightEndMinute, MinNightHours; invariant numbers).

	public class GetLaborRulesAccessResult : StandardApiResponseV4Base
	{
		public LaborRulesAccessResultData Data { get; set; }
	}

	public class LaborRulesAccessResultData
	{
		public bool Enabled { get; set; }

		/// <summary>Manage Labor Rules (148): rule sets, rules, activation and opt-outs.</summary>
		public bool CanManage { get; set; }

		/// <summary>Override Labor Rules (149): go past a Block finding with a reason (never for themself).</summary>
		public bool CanOverride { get; set; }

		/// <summary>149 is locked to group: only for members of the holder's groups.</summary>
		public bool OverrideLockedToGroup { get; set; }

		public bool CanViewOverrides { get; set; }
	}

	public class GetLaborRuleSetsResult : StandardApiResponseV4Base
	{
		public List<LaborRuleSetData> Data { get; set; } = new List<LaborRuleSetData>();
	}

	public class LaborRuleSetData
	{
		public int LaborRuleSetId { get; set; }

		public string Name { get; set; }

		public string PackKey { get; set; }

		public int Version { get; set; }

		/// <summary>yyyy-MM-dd (department-local).</summary>
		public string EffectiveFrom { get; set; }

		/// <summary>MemberLaborClassKinds numbers; empty = every member.</summary>
		public List<int> AppliesToClasses { get; set; } = new List<int>();

		public bool IsActive { get; set; }

		public List<LaborRuleData> Rules { get; set; } = new List<LaborRuleData>();
	}

	public class LaborRuleData
	{
		public int LaborRuleId { get; set; }

		public int LaborRuleSetId { get; set; }

		public int Kind { get; set; }

		public string KindName { get; set; }

		public string Parameters { get; set; }

		public int Severity { get; set; }

		/// <summary>LaborRulePoints flags.</summary>
		public int AppliesAt { get; set; }

		public bool IsActive { get; set; }

		public int SortOrder { get; set; }
	}

	public class GetLaborRulePacksResult : StandardApiResponseV4Base
	{
		public List<LaborRulePackData> Data { get; set; } = new List<LaborRulePackData>();

		/// <summary>
		/// Localized notice to show wherever pack values are offered: the values are suggestions, not legal advice, and the department must
		/// confirm each number for its own jurisdiction (labor rules plan, SM4).
		/// </summary>
		public string LegalNotice { get; set; }
	}

	public class LaborRulePackData
	{
		public string Key { get; set; }

		public string Name { get; set; }

		public string Description { get; set; }

		/// <summary>The published source the values come from.</summary>
		public string Source { get; set; }

		public List<LaborRuleData> Rules { get; set; } = new List<LaborRuleData>();
	}

	public class AddLaborRulePackInput
	{
		public string PackKey { get; set; }

		public string Name { get; set; }

		/// <summary>yyyy-MM-dd; today when empty.</summary>
		public string EffectiveFrom { get; set; }
	}

	public class SaveLaborRuleSetInput
	{
		public int LaborRuleSetId { get; set; }

		public string Name { get; set; }

		public string EffectiveFrom { get; set; }

		public List<int> AppliesToClasses { get; set; } = new List<int>();

		/// <summary>True on an inactive set activates it (as ActivateRuleSet); false on an active set deactivates it.</summary>
		public bool IsActive { get; set; }
	}

	public class SaveLaborRuleInput
	{
		/// <summary>0 for a new rule.</summary>
		public int LaborRuleId { get; set; }

		public int LaborRuleSetId { get; set; }

		/// <summary>Fixed for an existing rule.</summary>
		public int Kind { get; set; }

		public string Parameters { get; set; }

		public int Severity { get; set; }

		public int AppliesAt { get; set; }

		public bool IsActive { get; set; } = true;
	}

	public class LaborRuleSetIdInput
	{
		public int LaborRuleSetId { get; set; }
	}

	public class LaborRuleActionResult : StandardApiResponseV4Base
	{
		public LaborRuleActionResultData Data { get; set; }
	}

	public class LaborRuleActionResultData
	{
		public bool Success { get; set; }

		/// <summary>
		/// disabled, not_allowed, not_found, invalid_name, invalid_pack, invalid_effective_date, invalid_classes, invalid_kind, invalid_parameters,
		/// invalid_severity, invalid_points, invalid_member, invalid_opt_out_kind, opt_out_exists, invalid_date, already_withdrawn, set_changed.
		/// </summary>
		public string Error { get; set; }

		/// <summary>invalid_parameters only: unreadable, hours_out_of_range, ratio_out_of_range, ... (LaborRuleParameterErrors).</summary>
		public string ParameterError { get; set; }

		public int? Id { get; set; }

		/// <summary>PreviewActivation / ActivateRuleSet: the 28-day impact.</summary>
		public LaborRulePreviewData Preview { get; set; }
	}

	public class LaborRulePreviewData
	{
		public int Days { get; set; }

		public DateTime FromUtc { get; set; }

		public DateTime ToUtc { get; set; }

		public int MembersChecked { get; set; }

		public int ImpactedMembers { get; set; }

		public bool RosterUnavailable { get; set; }

		public List<LaborRuleMemberImpactData> Members { get; set; } = new List<LaborRuleMemberImpactData>();
	}

	public class LaborRuleMemberImpactData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public List<LaborRuleFindingData> Findings { get; set; } = new List<LaborRuleFindingData>();
	}

	/// <summary>One labor rule finding (also on the Shifts sign-up, assignment and trade replies).</summary>
	public class LaborRuleFindingData
	{
		public string UserId { get; set; }

		public int LaborRuleSetId { get; set; }

		public int RuleSetVersion { get; set; }

		public int LaborRuleId { get; set; }

		public int Kind { get; set; }

		public string KindName { get; set; }

		public int Severity { get; set; }

		public string SeverityName { get; set; }

		public decimal Measured { get; set; }

		public decimal Limit { get; set; }

		public DateTime? WindowStartUtc { get; set; }

		public DateTime? WindowEndUtc { get; set; }

		/// <summary>The finding in words, in the caller's language.</summary>
		public string Message { get; set; }
	}

	public class GetLaborRuleOptOutsResult : StandardApiResponseV4Base
	{
		public List<LaborRuleOptOutData> Data { get; set; } = new List<LaborRuleOptOutData>();
	}

	public class LaborRuleOptOutData
	{
		public int LaborRuleOptOutId { get; set; }

		public string UserId { get; set; }

		public int Kind { get; set; }

		public string SignedOn { get; set; }

		public string WithdrawnOn { get; set; }

		public string RecordedByUserId { get; set; }

		public DateTime RecordedOn { get; set; }
	}

	public class SaveLaborRuleOptOutInput
	{
		public string UserId { get; set; }

		/// <summary>Only RollingAverageHours (10) can be opted out of; 10 when 0.</summary>
		public int Kind { get; set; }

		public string SignedOn { get; set; }
	}

	public class WithdrawLaborRuleOptOutInput
	{
		public int LaborRuleOptOutId { get; set; }

		/// <summary>yyyy-MM-dd; today when empty.</summary>
		public string WithdrawnOn { get; set; }
	}

	public class GetLaborRuleOverridesResult : StandardApiResponseV4Base
	{
		public List<LaborRuleOverrideData> Data { get; set; } = new List<LaborRuleOverrideData>();
	}

	public class LaborRuleOverrideData
	{
		public int LaborRuleOverrideId { get; set; }

		public int LaborRuleSetId { get; set; }

		public string SetName { get; set; }

		public int RuleSetVersion { get; set; }

		public int LaborRuleId { get; set; }

		public int Kind { get; set; }

		public int Severity { get; set; }

		public int Point { get; set; }

		public string SubjectUserId { get; set; }

		public string SubjectKind { get; set; }

		public string SubjectId { get; set; }

		public string Measure { get; set; }

		/// <summary>The reason when revealed to the caller (send the ADP grant); null otherwise.</summary>
		public string Reason { get; set; }

		public bool ReasonWithheld { get; set; }

		public string OverriddenByUserId { get; set; }

		public DateTime OverriddenOn { get; set; }
	}

	public class CheckLaborRulesResult : StandardApiResponseV4Base
	{
		public CheckLaborRulesResultData Data { get; set; }
	}

	public class CheckLaborRulesResultData
	{
		public bool IsBlocked { get; set; }

		public bool NeedsReason { get; set; }

		/// <summary>The caller could go past a Block finding with a reason (holds 149 for the member, and is not the member).</summary>
		public bool CanOverride { get; set; }

		public List<LaborRuleFindingData> Findings { get; set; } = new List<LaborRuleFindingData>();
	}
}
