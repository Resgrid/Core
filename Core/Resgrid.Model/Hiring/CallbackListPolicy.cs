using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace Resgrid.Model.Hiring
{
	/// <summary>One step of a fallback chain.</summary>
	public sealed class CallbackFallbackStep
	{
		/// <summary><see cref="CallbackFallbackKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary><see cref="CallbackFallbackKinds.NextList"/>: the list to continue with.</summary>
		public int? CallbackListId { get; set; }
	}

	/// <summary>
	/// The whole rule model of one ranking list (shifts plan §4.11), stored as JSON on <see cref="CallbackList.Policy"/> and in every snapshot.
	/// It is the model a drafting helper (SM9 "draft my ranking rules") produces: a manager reviews it and saves it through the list service,
	/// which validates it with <see cref="CallbackListPolicyRules.Validate"/>. Generic and configurable: a contract becomes this data plus test
	/// cases, never code.
	/// </summary>
	public sealed class CallbackListPolicy
	{
		/// <summary><see cref="CallbackListStyles"/>.</summary>
		public int Style { get; set; }

		/// <summary><see cref="CallbackSeedSources"/>.</summary>
		public int SeedSource { get; set; }

		/// <summary>Seniority order by rank first (highest first), then the seniority date (seed order and Seniority-style lists).</summary>
		public bool RankFirst { get; set; }

		/// <summary><see cref="CallbackFillKinds"/> flags (Voluntary and Mandatory share the ranking when both are set).</summary>
		public int FillKinds { get; set; } = (int)CallbackFillKinds.Voluntary;

		// ---- Eligibility (§4.11 Eligibility) ----

		/// <summary>Qualifiers: personnel roles a member must hold or cover (role coverage). Several roles rank one member once (global ranking). Empty: any.</summary>
		public List<int> RoleIds { get; set; } = new List<int>();

		/// <summary>Groups whose members are on the list. Empty: every group.</summary>
		public List<int> GroupIds { get; set; } = new List<int>();

		/// <summary>SM4 labor classes (MemberLaborClassKinds values) the list applies to. Empty: every class.</summary>
		public List<int> LaborClassKinds { get; set; } = new List<int>();

		/// <summary>Members whose seniority date is fewer than this many days ago are not on the list (probation). 0: no probation.</summary>
		public int ProbationDays { get; set; }

		// ---- Ordering ----

		/// <summary>Tiered call shifts: members are offered tier by tier (tier 1 first); each tier starts a new wave.</summary>
		public bool UseTiers { get; set; }

		/// <summary><see cref="CallbackHoursBases"/> (hours-based lists).</summary>
		public int HoursBasis { get; set; }

		// ---- Charge policy ("move if") ----

		/// <summary><see cref="CallbackMoveOutcomes"/> flags: the outcomes that send a member to the bottom of a rotation.</summary>
		public int MoveIf { get; set; } = (int)(CallbackMoveOutcomes.Accepted | CallbackMoveOutcomes.Declined);

		/// <summary><see cref="CallbackHoursCharges"/> for an accept (Actual or None).</summary>
		public int AcceptedHours { get; set; } = (int)CallbackHoursCharges.Actual;

		public int DeclinedHours { get; set; } = (int)CallbackHoursCharges.None;

		public int NoAnswerHours { get; set; } = (int)CallbackHoursCharges.None;

		public int ContactErrorHours { get; set; } = (int)CallbackHoursCharges.None;

		/// <summary>Forced hire charges no hours by default (§4.11 fallback: "forced hire by inverse seniority with no hours charged").</summary>
		public int ForcedHireHours { get; set; } = (int)CallbackHoursCharges.None;

		// ---- Periods ----

		/// <summary><see cref="CallbackResetSchedules"/>.</summary>
		public int ResetSchedule { get; set; }

		/// <summary>Yearly resets: the month (1-12) whose first day starts the period.</summary>
		public int ResetMonth { get; set; } = 1;

		public bool ResetKeepsOrder { get; set; }

		/// <summary><see cref="CallbackNewMemberPlacements"/>.</summary>
		public int NewMemberPlacement { get; set; }

		// ---- Fallback, escalation, automation ----

		public List<CallbackFallbackStep> Fallback { get; set; } = new List<CallbackFallbackStep>();

		/// <summary>The mandatory list forced hire uses (holdover / mandatory overtime order); null: this list when it ranks mandatory fills.</summary>
		public int? MandatoryListId { get; set; }

		/// <summary><see cref="CallbackEscalationModes"/>.</summary>
		public int EscalationMode { get; set; }

		/// <summary>Escalate when the seat is still unfilled this many hours before it starts.</summary>
		public int EscalationLeadHours { get; set; } = 4;

		/// <summary><see cref="CallbackAutoStartSources"/> flags: automatic vacancies the list starts a campaign for by itself.</summary>
		public int AutoStart { get; set; }

		/// <summary>Auto-start campaigns run in this mode (<see cref="VacancyCampaignModes.Ranked"/> or <see cref="VacancyCampaignModes.Posting"/>).</summary>
		public int CampaignMode { get; set; } = (int)VacancyCampaignModes.Ranked;

		/// <summary>Overtime posting: minutes bidding stays open (closed no later than the seat's start).</summary>
		public int PostingMinutes { get; set; } = 240;

		[JsonIgnore]
		public CallbackListStyles StyleValue => (CallbackListStyles)Style;

		[JsonIgnore]
		public CallbackMoveOutcomes MoveIfValue => (CallbackMoveOutcomes)MoveIf;

		public CallbackListPolicy Clone() => JsonConvert.DeserializeObject<CallbackListPolicy>(JsonConvert.SerializeObject(this));

		/// <summary>Canonical JSON (sorted lists, no nulls dropped) for storage and snapshot hashes.</summary>
		public string ToJson()
		{
			var copy = Clone();
			copy.RoleIds = (copy.RoleIds ?? new List<int>()).Distinct().OrderBy(x => x).ToList();
			copy.GroupIds = (copy.GroupIds ?? new List<int>()).Distinct().OrderBy(x => x).ToList();
			copy.LaborClassKinds = (copy.LaborClassKinds ?? new List<int>()).Distinct().OrderBy(x => x).ToList();
			copy.Fallback = (copy.Fallback ?? new List<CallbackFallbackStep>()).Where(f => f != null).ToList();
			return JsonConvert.SerializeObject(copy, Formatting.None);
		}

		public static CallbackListPolicy FromJson(string json)
		{
			if (string.IsNullOrWhiteSpace(json))
				return new CallbackListPolicy();
			try
			{
				return JsonConvert.DeserializeObject<CallbackListPolicy>(json) ?? new CallbackListPolicy();
			}
			catch (JsonException)
			{
				return new CallbackListPolicy();
			}
		}
	}

	/// <summary>Why a policy was refused (codes; the pages localize them as <c>PolicyError.{Code}</c>).</summary>
	public enum CallbackPolicyErrors
	{
		None = 0,
		UnknownStyle = 1,
		UnknownSeed = 2,
		NoFillKind = 3,
		UnknownHoursCharge = 4,
		UnknownReset = 5,
		ResetMonthOutOfRange = 6,
		UnknownPlacement = 7,
		AverageHoursNeedsHoursList = 8,
		UnknownFallback = 9,
		FallbackListMissing = 10,
		FallbackLoopsToItself = 11,
		ForcedHireNotLast = 12,
		UnknownEscalation = 13,
		EscalationNeedsMandatoryList = 14,
		EscalationLeadOutOfRange = 15,
		UnknownCampaignMode = 16,
		PostingMinutesOutOfRange = 17,
		ProbationOutOfRange = 18,
		UnknownHoursBasis = 19,
		TooManyFallbackSteps = 20,
		/// <summary>A fallback step or the mandatory list names a list that is not the department's.</summary>
		UnknownList = 21,
		/// <summary>The bound shift is not the department's.</summary>
		UnknownShift = 22
	}

	/// <summary>Pure policy checks (the save path and the drafting helper share them).</summary>
	public static class CallbackListPolicyRules
	{
		public const int MaxFallbackSteps = 5;
		public const int MaxEscalationLeadHours = 336;
		public const int MinPostingMinutes = 15;
		public const int MaxPostingMinutes = 10080;
		public const int MaxProbationDays = 3650;
		public const int MaxTier = 9;

		/// <summary>Every problem with <paramref name="policy"/>; empty when it can be saved. <paramref name="listId"/> is the list's own id (0 when new).</summary>
		public static List<CallbackPolicyErrors> Validate(CallbackListPolicy policy, int listId = 0)
		{
			var errors = new List<CallbackPolicyErrors>();
			if (policy == null)
			{
				errors.Add(CallbackPolicyErrors.UnknownStyle);
				return errors;
			}
			if (!Enum.IsDefined(typeof(CallbackListStyles), policy.Style))
				errors.Add(CallbackPolicyErrors.UnknownStyle);
			if (!Enum.IsDefined(typeof(CallbackSeedSources), policy.SeedSource))
				errors.Add(CallbackPolicyErrors.UnknownSeed);
			if ((policy.FillKinds & (int)(CallbackFillKinds.Voluntary | CallbackFillKinds.Mandatory)) == 0)
				errors.Add(CallbackPolicyErrors.NoFillKind);
			if (!Enum.IsDefined(typeof(CallbackHoursBases), policy.HoursBasis))
				errors.Add(CallbackPolicyErrors.UnknownHoursBasis);
			foreach (var hours in new[] { policy.AcceptedHours, policy.DeclinedHours, policy.NoAnswerHours, policy.ContactErrorHours, policy.ForcedHireHours })
				if (!Enum.IsDefined(typeof(CallbackHoursCharges), hours))
				{
					errors.Add(CallbackPolicyErrors.UnknownHoursCharge);
					break;
				}
			if (!Enum.IsDefined(typeof(CallbackResetSchedules), policy.ResetSchedule))
				errors.Add(CallbackPolicyErrors.UnknownReset);
			if (policy.ResetSchedule == (int)CallbackResetSchedules.Yearly && (policy.ResetMonth < 1 || policy.ResetMonth > 12))
				errors.Add(CallbackPolicyErrors.ResetMonthOutOfRange);
			if (!Enum.IsDefined(typeof(CallbackNewMemberPlacements), policy.NewMemberPlacement))
				errors.Add(CallbackPolicyErrors.UnknownPlacement);
			else if (policy.NewMemberPlacement == (int)CallbackNewMemberPlacements.AverageHours && policy.Style != (int)CallbackListStyles.HoursBased)
				errors.Add(CallbackPolicyErrors.AverageHoursNeedsHoursList);
			if (policy.ProbationDays < 0 || policy.ProbationDays > MaxProbationDays)
				errors.Add(CallbackPolicyErrors.ProbationOutOfRange);

			var steps = (policy.Fallback ?? new List<CallbackFallbackStep>()).Where(s => s != null).ToList();
			if (steps.Count > MaxFallbackSteps)
				errors.Add(CallbackPolicyErrors.TooManyFallbackSteps);
			for (var i = 0; i < steps.Count; i++)
			{
				var step = steps[i];
				if (!Enum.IsDefined(typeof(CallbackFallbackKinds), step.Kind))
				{
					errors.Add(CallbackPolicyErrors.UnknownFallback);
					continue;
				}
				if (step.Kind == (int)CallbackFallbackKinds.NextList)
				{
					if (!step.CallbackListId.HasValue || step.CallbackListId.Value <= 0)
						errors.Add(CallbackPolicyErrors.FallbackListMissing);
					else if (listId > 0 && step.CallbackListId.Value == listId)
						errors.Add(CallbackPolicyErrors.FallbackLoopsToItself);
				}
				if (step.Kind == (int)CallbackFallbackKinds.ForcedHire && i != steps.Count - 1)
					errors.Add(CallbackPolicyErrors.ForcedHireNotLast);
			}

			if (!Enum.IsDefined(typeof(CallbackEscalationModes), policy.EscalationMode))
				errors.Add(CallbackPolicyErrors.UnknownEscalation);
			var forcedHire = policy.EscalationMode != (int)CallbackEscalationModes.None || steps.Any(s => s.Kind == (int)CallbackFallbackKinds.ForcedHire);
			if (forcedHire && !policy.MandatoryListId.HasValue && (policy.FillKinds & (int)CallbackFillKinds.Mandatory) == 0)
				errors.Add(CallbackPolicyErrors.EscalationNeedsMandatoryList);
			if (policy.EscalationLeadHours < 0 || policy.EscalationLeadHours > MaxEscalationLeadHours)
				errors.Add(CallbackPolicyErrors.EscalationLeadOutOfRange);
			if (policy.CampaignMode != (int)VacancyCampaignModes.Ranked && policy.CampaignMode != (int)VacancyCampaignModes.Posting)
				errors.Add(CallbackPolicyErrors.UnknownCampaignMode);
			if (policy.PostingMinutes < MinPostingMinutes || policy.PostingMinutes > MaxPostingMinutes)
				errors.Add(CallbackPolicyErrors.PostingMinutesOutOfRange);
			return errors.Distinct().ToList();
		}

		/// <summary>
		/// The next scheduled reset after <paramref name="localNow"/> (department-local midnight of the 1st of the next month, or of the reset
		/// month), or null for Never.
		/// </summary>
		public static DateTime? NextResetLocal(CallbackListPolicy policy, DateTime localNow)
		{
			if (policy == null)
				return null;
			switch ((CallbackResetSchedules)policy.ResetSchedule)
			{
				case CallbackResetSchedules.Monthly:
					return new DateTime(localNow.Year, localNow.Month, 1).AddMonths(1);
				case CallbackResetSchedules.Yearly:
					var month = Math.Min(12, Math.Max(1, policy.ResetMonth));
					var candidate = new DateTime(localNow.Year, month, 1);
					return candidate > localNow ? candidate : candidate.AddYears(1);
				default:
					return null;
			}
		}
	}

	/// <summary>A neutral starting point (never a named customer's contract). Names and help are localized as <c>Preset.{Key}</c>.</summary>
	public sealed class CallbackListPreset
	{
		public string Key { get; set; }

		public CallbackListPolicy Policy { get; set; }
	}

	/// <summary>Neutral presets for common callback structures; each is editable and none is legal advice.</summary>
	public static class CallbackListPresets
	{
		public const string LowestHours = "lowest-hours";
		public const string SeniorityRotation = "seniority-rotation";
		public const string HoldoverOrder = "holdover-order";
		public const string InverseSeniorityForcedHire = "inverse-seniority-forced-hire";
		public const string OvertimePosting = "overtime-posting";

		public static IReadOnlyList<CallbackListPreset> All => new[]
		{
			// Voluntary overtime equalized by hours: an accept charges the hours worked, a refusal the most hours offered, no answer nothing.
			new CallbackListPreset
			{
				Key = LowestHours,
				Policy = new CallbackListPolicy
				{
					Style = (int)CallbackListStyles.HoursBased,
					SeedSource = (int)CallbackSeedSources.MostSeniorFirst,
					FillKinds = (int)CallbackFillKinds.Voluntary,
					MoveIf = (int)(CallbackMoveOutcomes.Accepted | CallbackMoveOutcomes.Declined),
					AcceptedHours = (int)CallbackHoursCharges.Actual,
					DeclinedHours = (int)CallbackHoursCharges.HighestOffered,
					NoAnswerHours = (int)CallbackHoursCharges.None,
					ResetSchedule = (int)CallbackResetSchedules.Yearly,
					ResetMonth = 1,
					NewMemberPlacement = (int)CallbackNewMemberPlacements.AverageHours
				}
			},
			// A rotation seeded by seniority: whoever is offered and answers moves to the bottom.
			new CallbackListPreset
			{
				Key = SeniorityRotation,
				Policy = new CallbackListPolicy
				{
					Style = (int)CallbackListStyles.Rotating,
					SeedSource = (int)CallbackSeedSources.MostSeniorFirst,
					FillKinds = (int)CallbackFillKinds.Voluntary,
					MoveIf = (int)(CallbackMoveOutcomes.Accepted | CallbackMoveOutcomes.Declined | CallbackMoveOutcomes.NoAnswer),
					ResetSchedule = (int)CallbackResetSchedules.Never,
					NewMemberPlacement = (int)CallbackNewMemberPlacements.BySeniority
				}
			},
			// Holdover / mandatory overtime order (R08): a rotation of who is held or ordered in next; being forced moves you to the bottom.
			new CallbackListPreset
			{
				Key = HoldoverOrder,
				Policy = new CallbackListPolicy
				{
					Style = (int)CallbackListStyles.Rotating,
					SeedSource = (int)CallbackSeedSources.LeastSeniorFirst,
					FillKinds = (int)CallbackFillKinds.Mandatory,
					MoveIf = (int)CallbackMoveOutcomes.ForcedHire,
					ForcedHireHours = (int)CallbackHoursCharges.None,
					ResetSchedule = (int)CallbackResetSchedules.Yearly,
					ResetMonth = 1,
					ResetKeepsOrder = true,
					NewMemberPlacement = (int)CallbackNewMemberPlacements.Top
				}
			},
			// Forced hire straight by inverse seniority (least senior first), no hours charged, nobody moves.
			new CallbackListPreset
			{
				Key = InverseSeniorityForcedHire,
				Policy = new CallbackListPolicy
				{
					Style = (int)CallbackListStyles.Seniority,
					SeedSource = (int)CallbackSeedSources.LeastSeniorFirst,
					FillKinds = (int)CallbackFillKinds.Mandatory,
					MoveIf = (int)CallbackMoveOutcomes.None,
					ForcedHireHours = (int)CallbackHoursCharges.None
				}
			},
			// Overtime posting: members bid while it is posted, the lowest-hours bidder is awarded.
			new CallbackListPreset
			{
				Key = OvertimePosting,
				Policy = new CallbackListPolicy
				{
					Style = (int)CallbackListStyles.HoursBased,
					SeedSource = (int)CallbackSeedSources.MostSeniorFirst,
					FillKinds = (int)CallbackFillKinds.Voluntary,
					MoveIf = (int)CallbackMoveOutcomes.Accepted,
					AcceptedHours = (int)CallbackHoursCharges.Actual,
					ResetSchedule = (int)CallbackResetSchedules.Yearly,
					ResetMonth = 1,
					NewMemberPlacement = (int)CallbackNewMemberPlacements.AverageHours,
					CampaignMode = (int)VacancyCampaignModes.Posting,
					PostingMinutes = 1440
				}
			}
		};

		public static CallbackListPreset Get(string key) =>
			All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
	}
}
