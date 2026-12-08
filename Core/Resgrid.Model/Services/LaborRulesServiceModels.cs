using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.LaborRules;

namespace Resgrid.Model.Services
{
	// Shifts SM4 labor rules (shifts plan §4.12, §12.3, §12.4): the service's results beyond the shared check contract.

	/// <summary>Why a labor rule change was refused. Persisted nowhere; the web maps these to "Error.{name}" text and v4 to snake_case codes.</summary>
	public enum LaborRuleErrors
	{
		None = 0,
		/// <summary>The Shifts module or the Shifts.LaborRules flag is off.</summary>
		Disabled = 1,
		NotAllowed = 2,
		NotFound = 3,
		InvalidName = 4,
		InvalidPack = 5,
		InvalidEffectiveDate = 6,
		InvalidClasses = 7,
		InvalidKind = 8,
		/// <summary>See <see cref="LaborRuleOutcome{T}.ParameterError"/>.</summary>
		InvalidParameters = 9,
		InvalidSeverity = 10,
		InvalidPoints = 11,
		/// <summary>Not an active member of the department.</summary>
		InvalidMember = 12,
		/// <summary>Only the 48-hour average can be opted out of.</summary>
		InvalidOptOutKind = 13,
		/// <summary>The member already has an opt-out of that kind in force.</summary>
		OptOutExists = 14,
		InvalidDate = 15,
		AlreadyWithdrawn = 16,
		/// <summary>The set changed (or was activated) after its activation preview ran: preview it again.</summary>
		SetChanged = 17
	}

	/// <summary>A labor rule change's result.</summary>
	public sealed class LaborRuleOutcome<T>
	{
		public bool Success => Error == LaborRuleErrors.None;

		public LaborRuleErrors Error { get; private set; }

		public LaborRuleParameterErrors ParameterError { get; private set; }

		public T Value { get; private set; }

		public static LaborRuleOutcome<T> Ok(T value) => new LaborRuleOutcome<T> { Value = value };

		public static LaborRuleOutcome<T> Fail(LaborRuleErrors error, LaborRuleParameterErrors parameterError = LaborRuleParameterErrors.None) =>
			new LaborRuleOutcome<T> { Error = error, ParameterError = parameterError };
	}

	/// <summary>What the caller may do with labor rules (Manage 148, Override 149; department admins hold both).</summary>
	public sealed class LaborRuleAccess
	{
		public bool Enabled { get; set; }

		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Manage Labor Rules (148): rule sets, rules, activation and opt-outs.</summary>
		public bool CanManage { get; set; }

		/// <summary>Override Labor Rules (149): go ahead past a Block finding with a reason (never for themself).</summary>
		public bool CanOverride { get; set; }

		/// <summary>149 is locked to group: only for members of <see cref="GroupIds"/>.</summary>
		public bool OverrideLockedToGroup { get; set; }

		/// <summary>The groups the caller is in or administers.</summary>
		public HashSet<int> GroupIds { get; set; } = new HashSet<int>();

		/// <summary>The overrides log: Manage or Override holders.</summary>
		public bool CanViewOverrides => CanManage || CanOverride;
	}

	/// <summary>A set with its rules.</summary>
	public sealed class LaborRuleSetView
	{
		public LaborRuleSet Set { get; set; }

		public List<LaborRule> Rules { get; set; } = new List<LaborRule>();
	}

	/// <summary>One member the activation preview found with findings in the next 28 days.</summary>
	public sealed class LaborRuleMemberImpact
	{
		public string UserId { get; set; }

		/// <summary>One finding per rule and window (deduplicated).</summary>
		public List<LaborRuleFinding> Findings { get; set; } = new List<LaborRuleFinding>();
	}

	/// <summary>What activating a set would flag on the roster of the next <see cref="Days"/> days.</summary>
	public sealed class LaborRuleActivationPreview
	{
		public const int Days = 28;

		public int LaborRuleSetId { get; set; }

		public int Version { get; set; }

		public DateTime FromUtc { get; set; }

		public DateTime ToUtc { get; set; }

		/// <summary>Members with at least one roster segment in the window who the set applies to.</summary>
		public int MembersChecked { get; set; }

		public List<LaborRuleMemberImpact> Members { get; set; } = new List<LaborRuleMemberImpact>();

		public int ImpactedMembers => Members.Count;

		/// <summary>The roster could not be read: the preview is empty, not "no impact".</summary>
		public bool RosterUnavailable { get; set; }
	}

	/// <summary>An override as a viewer sees it: the reason only when revealed to them.</summary>
	public sealed class LaborRuleOverrideView
	{
		public LaborRuleOverride Override { get; set; }

		/// <summary>The revealed reason (null when withheld).</summary>
		public string Reason { get; set; }

		/// <summary>The reason exists but stays sealed for this viewer (no grant, or not one of the people who may read it).</summary>
		public bool ReasonWithheld { get; set; }

		public string SetName { get; set; }
	}

	/// <summary>What a gate lets the action do.</summary>
	public enum LaborRuleGateOutcomes
	{
		/// <summary>Go ahead (show any Warn/Info findings after; record overrides when a reason was needed).</summary>
		Proceed = 0,
		/// <summary>Refused until a reason is given (RequireReason, or a Block the actor may override).</summary>
		ReasonRequired = 1,
		/// <summary>Refused: a Block finding the actor may not override.</summary>
		Blocked = 2
	}

	/// <summary>One member's check inside a gate.</summary>
	public sealed class LaborRuleGateItem
	{
		public LaborRuleCheckInput Input { get; set; }

		public LaborRuleCheckResult Result { get; set; } = LaborRuleCheckResult.None;

		/// <summary>The actor holds Override Labor Rules for this member (and is not the member).</summary>
		public bool CanOverride { get; set; }

		public LaborRuleGateOutcomes Outcome { get; set; }
	}

	/// <summary>
	/// The labor rule gate in front of a sign-up, assignment or trade (shifts plan §4.12): every member's check, the worst outcome, and the
	/// reason given (if any). After the action succeeds, <see cref="ILaborRulesService.CompleteGateAsync"/> records the overrides.
	/// </summary>
	public sealed class LaborRuleGate
	{
		public List<LaborRuleGateItem> Items { get; set; } = new List<LaborRuleGateItem>();

		/// <summary>The reason given with the action (trimmed, capped), or null.</summary>
		public string Reason { get; set; }

		public LaborRuleGateOutcomes Outcome => Items.Count == 0 ? LaborRuleGateOutcomes.Proceed : Items.Max(i => i.Outcome);

		public bool Proceeds => Outcome == LaborRuleGateOutcomes.Proceed;

		public IEnumerable<LaborRuleFinding> Findings => Items.SelectMany(i => i.Result?.Findings ?? new List<LaborRuleFinding>());

		public bool HasFindings => Findings.Any();

		/// <summary>Going ahead records overrides (a Block or RequireReason finding with a reason).</summary>
		public bool RecordsOverride => Proceeds && Items.Any(i => i.Result != null && i.Result.NeedsReason);

		/// <summary>A gate with nothing to check (the flag off, nothing to read): proceed.</summary>
		public static LaborRuleGate Open => new LaborRuleGate();
	}
}
