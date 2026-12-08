using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.LaborRules
{
	/// <summary>One rule of a pack: kind, parameters, severity and the points it is checked at.</summary>
	public sealed class LaborRuleTemplate
	{
		public LaborRuleTemplate(LaborRuleKinds kind, LaborRuleParameters parameters, LaborRuleSeverities severity, LaborRulePoints appliesAt = LaborRulePacks.Scheduling)
		{
			Kind = kind;
			Parameters = (parameters ?? LaborRuleParameters.Defaults(kind)).WithDefaults(kind);
			Severity = severity;
			AppliesAt = appliesAt;
		}

		public LaborRuleKinds Kind { get; }

		public LaborRuleParameters Parameters { get; }

		public LaborRuleSeverities Severity { get; }

		public LaborRulePoints AppliesAt { get; }
	}

	/// <summary>A preset rule set (shifts plan §4.12, R26): editable data citing its source, never hard-coded law.</summary>
	public sealed class LaborRulePack
	{
		public LaborRulePack(string key, string source, params LaborRuleTemplate[] rules)
		{
			Key = key;
			Source = source;
			Rules = rules ?? Array.Empty<LaborRuleTemplate>();
		}

		/// <summary><see cref="LaborRulePackKeys"/>; the localized name and description are "Pack.{Key}" and "PackDescription.{Key}".</summary>
		public string Key { get; }

		/// <summary>The rules' source and edition (English citation, shown as is).</summary>
		public string Source { get; }

		public IReadOnlyList<LaborRuleTemplate> Rules { get; }
	}

	/// <summary>
	/// The free safety packs (shifts plan §3.1, §4.12, D4): NWCG work/rest, EU Working Time Directive, UK Working Time Regulations, Canada
	/// Labour Code (federal) and a generic fatigue pack, plus an empty custom set. Numbers are the research brief's (shifts-segment-research.md);
	/// severities are Resgrid defaults a department edits. Each pack is checked at sign-up, assignment, trade and offer.
	/// </summary>
	public static class LaborRulePacks
	{
		/// <summary>The scheduling points: sign-up, assignment, trade and offer (time off adds no work; timecards are SM7).</summary>
		public const LaborRulePoints Scheduling = LaborRulePoints.SignUp | LaborRulePoints.Assign | LaborRulePoints.Trade | LaborRulePoints.Offer;

		/// <summary>
		/// NWCG Standards for Interagency Incident Business Management (PMS 902), chapter 10, work/rest and length of assignment:
		/// <list type="bullet">
		/// <item>2:1 work to rest (for every 2 hours of work or travel, 1 hour of sleep or rest): at most 16 h of work in any 24 h; not meeting it
		/// must be justified and documented → RequireReason;</item>
		/// <item>a work shift over 16 hours must be justified ("justification") → RequireReason;</item>
		/// <item>no work shift should exceed 24 hours → Block (24 h continuous, breaks under an hour joined);</item>
		/// <item>after a 14-day assignment, 2 mandatory days off (2 after 14) → Block, so going on is an override by an Override Labor Rules
		/// holder (an approved extension). An assignment extended to 21 days needs 3 days off after it: edit DaysOff (and Days) for that.</item>
		/// </list>
		/// </summary>
		public static readonly LaborRulePack NwcgWorkRest = new LaborRulePack(LaborRulePackKeys.NwcgWorkRest,
			"NWCG Standards for Interagency Incident Business Management (PMS 902), chapter 10: work/rest, length of assignment and days off",
			new LaborRuleTemplate(LaborRuleKinds.RollingWindowWorkRest, new LaborRuleParameters { Ratio = 2m, WindowHours = 24m }, LaborRuleSeverities.RequireReason),
			new LaborRuleTemplate(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 16m }, LaborRuleSeverities.RequireReason),
			new LaborRuleTemplate(LaborRuleKinds.MaxContinuousHours, new LaborRuleParameters { Hours = 24m, JoinGapMinutes = 60 }, LaborRuleSeverities.Block),
			new LaborRuleTemplate(LaborRuleKinds.MinDaysOffAfter, new LaborRuleParameters { Days = 14, DaysOff = 2 }, LaborRuleSeverities.Block));

		/// <summary>
		/// Directive 2003/88/EC (Working Time Directive):
		/// <list type="bullet">
		/// <item>art. 3: 11 consecutive hours of daily rest per 24 h → Warn (art. 17(3)(c)(iii) lets fire, ambulance and civil protection
		/// derogate with compensatory rest);</item>
		/// <item>art. 5: an uninterrupted 24 h of weekly rest in each 7 days (the article adds the 11 h daily rest, 35 h, which a department
		/// can set) → Warn;</item>
		/// <item>art. 6 and 16(b): at most 48 h a week on average over a reference period of up to four months (17 weeks); the art. 22 opt-out
		/// switches it off per member → Block;</item>
		/// <item>art. 8: night workers' normal hours at most 8 h per 24 h on average (night time: at least 7 h including midnight to 05:00;
		/// 23:00–06:00 here, three hours of it make night work) → Warn;</item>
		/// <item>art. 4: a break when the working day is longer than 6 h → Info.</item>
		/// </list>
		/// </summary>
		public static readonly LaborRulePack EuWtd = new LaborRulePack(LaborRulePackKeys.EuWtd,
			"Directive 2003/88/EC (Working Time Directive), articles 3, 4, 5, 6, 8, 16 and 22",
			new LaborRuleTemplate(LaborRuleKinds.MinRestBetweenShifts, new LaborRuleParameters { Hours = 11m, JoinGapMinutes = 60 }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.WeeklyRest, new LaborRuleParameters { Hours = 24m, WindowDays = 7 }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.RollingAverageHours, new LaborRuleParameters { Hours = 48m, ReferenceWeeks = 17 }, LaborRuleSeverities.Block),
			new LaborRuleTemplate(LaborRuleKinds.NightWorkAverage, NightDefaults(), LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.BreakAfterHours, new LaborRuleParameters { Hours = 6m }, LaborRuleSeverities.Info));

		/// <summary>
		/// Working Time Regulations 1998 (SI 1998/1833): reg. 4 (48 h average over 17 weeks; reg. 5 opt-out), reg. 10 (11 h daily rest),
		/// reg. 11 (24 h uninterrupted rest in each 7 days), reg. 6 (night workers 8 h per 24 h on average over 17 weeks; night time
		/// 23:00–06:00 by default, reg. 2), reg. 12 (20-minute break when the day is over 6 h). Reg. 21 lets continuity services (ambulance,
		/// fire) derogate from regs. 6, 10, 11 and 12 with compensatory rest (reg. 24), hence Warn.
		/// </summary>
		public static readonly LaborRulePack UkWtr = new LaborRulePack(LaborRulePackKeys.UkWtr,
			"Working Time Regulations 1998 (SI 1998/1833), regulations 2, 4, 5, 6, 10, 11, 12 and 21",
			new LaborRuleTemplate(LaborRuleKinds.MinRestBetweenShifts, new LaborRuleParameters { Hours = 11m, JoinGapMinutes = 60 }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.WeeklyRest, new LaborRuleParameters { Hours = 24m, WindowDays = 7 }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.RollingAverageHours, new LaborRuleParameters { Hours = 48m, ReferenceWeeks = 17 }, LaborRuleSeverities.Block),
			new LaborRuleTemplate(LaborRuleKinds.NightWorkAverage, NightDefaults(), LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.BreakAfterHours, new LaborRuleParameters { Hours = 6m }, LaborRuleSeverities.Info));

		/// <summary>
		/// Canada Labour Code, Part III (federally regulated employers): s. 169.1(1) at least 8 consecutive hours of rest between work periods
		/// or shifts; s. 173 at least one full day (24 h) of rest each week. The Code's emergency exceptions (s. 177) are why both ask for a
		/// reason rather than block. Provincial rules (Ontario FPPA firefighters are exempt) are not this pack.
		/// </summary>
		public static readonly LaborRulePack CanadaFederal = new LaborRulePack(LaborRulePackKeys.CanadaFederal,
			"Canada Labour Code, Part III: s. 169.1 (rest between shifts) and s. 173 (weekly day of rest)",
			new LaborRuleTemplate(LaborRuleKinds.MinRestBetweenShifts, new LaborRuleParameters { Hours = 8m, JoinGapMinutes = 60 }, LaborRuleSeverities.RequireReason),
			new LaborRuleTemplate(LaborRuleKinds.WeeklyRest, new LaborRuleParameters { Hours = 24m, WindowDays = 7 }, LaborRuleSeverities.RequireReason));

		/// <summary>
		/// Ontario Employment Standards Act, 2000 (SM9, as read 2026-12-08): s. 18(1) at least 11 consecutive hours free from work each day →
		/// Warn (modelled as rest between shifts; s. 18(3) asks 8 h between shifts, which the 11 h covers); s. 18(4) 24 consecutive hours off
		/// each work week → Warn; s. 17(1) at most 48 hours of work a week unless the member agreed in writing → Warn; s. 17(1) at most 8 hours a
		/// day or the department's established regular day → Info; s. 20 a 30-minute eating period after 5 hours → Info. Firefighters under the
		/// Fire Protection and Prevention Act, 1997 are exempt from these hours-of-work parts (O. Reg. 285/01); overtime (44 h, s. 22) is the
		/// Workforce Pro pay preset "ca-on-esa". Confirm against the current Act and regulations.
		/// </summary>
		public static readonly LaborRulePack OntarioEsa = new LaborRulePack(LaborRulePackKeys.OntarioEsa,
			"Employment Standards Act, 2000 (Ontario), ss. 17, 18 and 20; firefighters exempt under O. Reg. 285/01",
			new LaborRuleTemplate(LaborRuleKinds.MinRestBetweenShifts, new LaborRuleParameters { Hours = 11m, JoinGapMinutes = 60 }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.WeeklyRest, new LaborRuleParameters { Hours = 24m, WindowDays = 7 }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.RollingAverageHours, new LaborRuleParameters { Hours = 48m, ReferenceWeeks = 1 }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 8m }, LaborRuleSeverities.Info),
			new LaborRuleTemplate(LaborRuleKinds.BreakAfterHours, new LaborRuleParameters { Hours = 5m }, LaborRuleSeverities.Info));

		/// <summary>
		/// Generic fatigue guard for departments without a binding rule: no shift over 24 h (EMS fatigue guideline, Prehosp Emerg Care 2018,
		/// recommends shifts under 24 h), at least 8 h of rest between shifts, at most 7 consecutive work days. All warnings.
		/// </summary>
		public static readonly LaborRulePack FatigueBasics = new LaborRulePack(LaborRulePackKeys.FatigueBasics,
			"Resgrid generic fatigue guard (EMS fatigue guideline, Prehospital Emergency Care 2018: shifts under 24 hours)",
			new LaborRuleTemplate(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 24m }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.MinRestBetweenShifts, new LaborRuleParameters { Hours = 8m, JoinGapMinutes = 60 }, LaborRuleSeverities.Warn),
			new LaborRuleTemplate(LaborRuleKinds.MaxConsecutiveDays, new LaborRuleParameters { Days = 7 }, LaborRuleSeverities.Warn));

		/// <summary>An empty set the department fills with its own rules.</summary>
		public static readonly LaborRulePack Custom = new LaborRulePack(LaborRulePackKeys.Custom, string.Empty);

		/// <summary>Every pack, in the order the add form lists them.</summary>
		public static IReadOnlyList<LaborRulePack> All { get; } = new[] { NwcgWorkRest, EuWtd, UkWtr, CanadaFederal, OntarioEsa, FatigueBasics, Custom };

		/// <summary>The pack with the key (case-insensitive), or null.</summary>
		public static LaborRulePack Find(string key) =>
			string.IsNullOrWhiteSpace(key) ? null : All.FirstOrDefault(p => string.Equals(p.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

		/// <summary>A new (inactive) set from the pack and its rules, ready to insert (the rules' set id is filled after the set is saved).</summary>
		public static (LaborRuleSet Set, List<LaborRule> Rules) Build(LaborRulePack pack, int departmentId, string name, DateTime effectiveFromLocal, string userId, DateTime nowUtc)
		{
			if (pack == null)
				throw new ArgumentNullException(nameof(pack));

			var set = new LaborRuleSet
			{
				DepartmentId = departmentId,
				PackKey = pack.Key,
				Name = name,
				Version = 1,
				EffectiveFrom = effectiveFromLocal.Date,
				AppliesToClasses = null,
				IsActive = false,
				CreatedOn = nowUtc,
				CreatedByUserId = userId
			};

			var rules = pack.Rules.Select((r, index) => new LaborRule
			{
				DepartmentId = departmentId,
				Kind = (int)r.Kind,
				Parameters = r.Parameters.Serialize(r.Kind),
				Severity = (int)r.Severity,
				AppliesAt = (int)r.AppliesAt,
				IsActive = true,
				SortOrder = index
			}).ToList();

			return (set, rules);
		}

		private static LaborRuleParameters NightDefaults() =>
			new LaborRuleParameters { Hours = 8m, ReferenceWeeks = 17, NightStartMinute = 23 * 60, NightEndMinute = 6 * 60, MinNightHours = 3m };
	}
}
