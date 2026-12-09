using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>
	/// One rule of a pay rule set (shifts plan §4.12). A flat shape: each <see cref="PayRuleKinds"/> reads the parameters it needs and ignores the
	/// rest. <see cref="Label"/> and <see cref="Citation"/> are the department's own words ("CBA art. 12.3", "29 CFR 553.230"), shown with every
	/// finding so a supervisor sees which agreement a line came from.
	/// </summary>
	public sealed class PayRuleDefinition
	{
		/// <summary><see cref="PayRuleKinds"/>.</summary>
		public int Kind { get; set; }
		public bool Enabled { get; set; } = true;
		/// <summary>Compliance kinds: <see cref="PayRuleSeverities"/>.</summary>
		public int Severity { get; set; } = (int)PayRuleSeverities.Warn;
		public string Label { get; set; }
		public string Citation { get; set; }

		/// <summary>Thresholds and limits in hours (overtime after, minimum rest, maximum continuous …).</summary>
		public decimal? Hours { get; set; }
		/// <summary>Rolling windows and consecutive-day limits.</summary>
		public int? Days { get; set; }
		/// <summary>Averaging reference period (RollingAverageWeeklyHours).</summary>
		public int? Weeks { get; set; }
		/// <summary>Rounding increment; MaxContinuousHours gap tolerance.</summary>
		public int? Minutes { get; set; }
		/// <summary>Rounding: "nearest", "up" or "down". Traded time: "scheduled" or "worker" (<see cref="TradedTimeModes"/>).</summary>
		public string Mode { get; set; }
		/// <summary>Comp time: hours credited per overtime hour (1.5 under FLSA 7(o)). Nominal fee ceiling: the share of the reference pay (0.20).</summary>
		public decimal? Multiplier { get; set; }
		/// <summary>Nominal fee ceiling: what the department would pay an employee for the same services in one pay period (department policy,
		/// entered by the department; not a member's rate).</summary>
		public decimal? ReferenceAmount { get; set; }
		/// <summary>The pay code the rule writes (holiday premium, callback padding).</summary>
		public string PayCodeId { get; set; }
		/// <summary>Comp time: the bank comp hours go into.</summary>
		public string BankId { get; set; }
		/// <summary>Sleep exclusion: the shortest tour it applies to (24 under 29 CFR 785.22 and 553.222).</summary>
		public decimal? MinTourHours { get; set; }
		/// <summary>Sleep exclusion: hours of sleep excluded per tour (at most 8).</summary>
		public decimal? SleepHours { get; set; }
		/// <summary>Sleep exclusion: excluded sleep is still paid at the regular rate but does not count toward overtime.</summary>
		public bool PaySleepHours { get; set; }
		/// <summary>Daily overtime: hours already paid as daily overtime still count toward the work-period threshold (pyramiding). Off by default.</summary>
		public bool CountTowardWorkPeriod { get; set; }
		/// <summary>Holiday premium: the holiday dates (department local).</summary>
		public List<DateTime> Dates { get; set; }
	}

	public static class PayRuleJson
	{
		private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore, DateFormatString = "yyyy-MM-dd" };

		public static List<PayRuleDefinition> Parse(string json)
		{
			if (string.IsNullOrWhiteSpace(json)) return new List<PayRuleDefinition>();
			try { return JsonConvert.DeserializeObject<List<PayRuleDefinition>>(json, Settings) ?? new List<PayRuleDefinition>(); }
			catch (JsonException) { return new List<PayRuleDefinition>(); }
		}

		/// <summary>
		/// The write path's parse: false for malformed JSON or a list with a null element, so a bad edit never saves as an empty rule set.
		/// Blank input and an explicit <c>[]</c> are a valid empty list.
		/// </summary>
		public static bool TryParseStrict(string json, out List<PayRuleDefinition> rules)
		{
			rules = new List<PayRuleDefinition>();
			if (string.IsNullOrWhiteSpace(json)) return true;
			try
			{
				var parsed = JsonConvert.DeserializeObject<List<PayRuleDefinition>>(json, Settings);
				if (parsed == null || parsed.Any(r => r == null)) return false;
				rules = parsed;
				return true;
			}
			catch (JsonException) { return false; }
		}

		public static string Write(IEnumerable<PayRuleDefinition> rules) => JsonConvert.SerializeObject((rules ?? Enumerable.Empty<PayRuleDefinition>()).ToList(), Settings);

		/// <summary>The validation errors of a rule list (codes; empty when valid).</summary>
		public static List<string> Validate(IEnumerable<PayRuleDefinition> rules)
		{
			var errors = new List<string>();
			foreach (var rule in rules ?? Enumerable.Empty<PayRuleDefinition>())
			{
				if (rule == null) { errors.Add("rule_invalid"); continue; }
				if (!Enum.IsDefined(typeof(PayRuleKinds), rule.Kind)) { errors.Add("rule_kind_invalid"); continue; }
				if (!Enum.IsDefined(typeof(PayRuleSeverities), rule.Severity)) errors.Add("rule_severity_invalid");
				var kind = (PayRuleKinds)rule.Kind;
				switch (kind)
				{
					case PayRuleKinds.WorkPeriodOvertime:
					case PayRuleKinds.DailyOvertime:
					case PayRuleKinds.DailyDoubleTime:
					case PayRuleKinds.CallbackMinimum:
					case PayRuleKinds.MaxContinuousHours:
					case PayRuleKinds.MinRestBetweenShifts:
					case PayRuleKinds.MaxHoursInWorkPeriod:
					case PayRuleKinds.MaxShiftLength:
						if (!rule.Hours.HasValue || rule.Hours <= 0 || rule.Hours > 24 * 28) errors.Add("rule_hours_invalid");
						break;
					case PayRuleKinds.MaxHoursInRollingDays:
						if (!rule.Hours.HasValue || rule.Hours <= 0 || !rule.Days.HasValue || rule.Days < 1 || rule.Days > 366) errors.Add("rule_window_invalid");
						break;
					case PayRuleKinds.MaxConsecutiveDays:
						if (!rule.Days.HasValue || rule.Days < 1 || rule.Days > 366) errors.Add("rule_days_invalid");
						break;
					case PayRuleKinds.RollingAverageWeeklyHours:
						if (!rule.Hours.HasValue || rule.Hours <= 0 || !rule.Weeks.HasValue || rule.Weeks < 1 || rule.Weeks > 52) errors.Add("rule_window_invalid");
						break;
					case PayRuleKinds.Rounding:
						if (!rule.Minutes.HasValue || rule.Minutes < 1 || rule.Minutes > 60) errors.Add("rule_minutes_invalid");
						break;
					case PayRuleKinds.SleepExclusion:
						if (rule.SleepHours.HasValue && (rule.SleepHours <= 0 || rule.SleepHours > 8)) errors.Add("rule_sleep_invalid");
						break;
					case PayRuleKinds.CompTime:
						if (string.IsNullOrWhiteSpace(rule.BankId)) errors.Add("rule_bank_required");
						if (rule.Multiplier.HasValue && (rule.Multiplier <= 0 || rule.Multiplier > 3)) errors.Add("rule_multiplier_invalid");
						break;
					case PayRuleKinds.HolidayPremium:
						if (string.IsNullOrWhiteSpace(rule.PayCodeId)) errors.Add("rule_paycode_required");
						break;
					case PayRuleKinds.TradedTime:
						if (!TradedTimeModes.IsValid(rule.Mode)) errors.Add("rule_mode_invalid");
						break;
					case PayRuleKinds.PerCallPay:
						if (string.IsNullOrWhiteSpace(rule.PayCodeId)) errors.Add("rule_paycode_required");
						if (!string.IsNullOrWhiteSpace(rule.Mode) && !string.Equals(rule.Mode.Trim(), "responded", StringComparison.OrdinalIgnoreCase)
							&& !string.Equals(rule.Mode.Trim(), "checked_in", StringComparison.OrdinalIgnoreCase))
							errors.Add("rule_mode_invalid");
						break;
					case PayRuleKinds.NominalFeeCeiling:
						if (!rule.ReferenceAmount.HasValue || rule.ReferenceAmount <= 0) errors.Add("rule_reference_amount_invalid");
						if (rule.Multiplier.HasValue && (rule.Multiplier <= 0 || rule.Multiplier > 1)) errors.Add("rule_multiplier_invalid");
						break;
				}
			}
			return errors.Distinct().ToList();
		}
	}

	/// <summary>
	/// How shift-trade time is paid (<see cref="PayRuleKinds.TradedTime"/>, SM4 trade ledger and SM7). "scheduled" is the default (no rule, a
	/// disabled rule or no mode): the member scheduled for a traded shift is paid as if they worked it (a TradeCredit line) and the substitute's
	/// hours (a TradeWorked line) are left out of hours worked and overtime, as 29 CFR 553.31 describes for public agency employees under FLSA
	/// 7(p)(3). "worker" pays the member who worked it and credits nobody. A preset, not a legal determination: the department confirms which
	/// applies to it.
	/// </summary>
	public static class TradedTimeModes
	{
		public const string Scheduled = "scheduled";
		public const string Worker = "worker";

		public static bool IsValid(string mode) =>
			string.IsNullOrWhiteSpace(mode) || Same(mode.Trim(), Scheduled) || Same(mode.Trim(), Worker);

		/// <summary>The mode in force for a rule list.</summary>
		public static string Of(IEnumerable<PayRuleDefinition> rules)
		{
			var rule = (rules ?? Enumerable.Empty<PayRuleDefinition>()).FirstOrDefault(r => r != null && r.Enabled && r.Kind == (int)PayRuleKinds.TradedTime);
			return rule != null && Same(rule.Mode?.Trim(), Worker) ? Worker : Scheduled;
		}

		/// <summary>The scheduled member is credited and the substitute's hours are excluded.</summary>
		public static bool CreditsScheduledMember(IEnumerable<PayRuleDefinition> rules) => Of(rules) == Scheduled;

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// FLSA section 7(k) overtime thresholds (29 CFR 553.230): fire protection 212 hours and law enforcement 171 hours in a 28-day work period,
	/// prorated for work periods of 7 to 28 days and rounded to the nearest hour (the regulation's table: fire 53/7, 106/14; law enforcement
	/// 43/7, 86/14). Presets only: the department confirms the values it is paid under.
	/// </summary>
	public static class Flsa7kThresholds
	{
		public const decimal FireHoursPer28Days = 212m;
		public const decimal LawEnforcementHoursPer28Days = 171m;
		public const decimal StandardWeeklyHours = 40m;
		/// <summary>FLSA 7(o): comp-time caps for public safety (480) and other employees (240).</summary>
		public const decimal PublicSafetyCompCap = 480m;
		public const decimal OtherCompCap = 240m;

		public static decimal Fire(int workPeriodDays) => Prorate(FireHoursPer28Days, workPeriodDays);

		public static decimal LawEnforcement(int workPeriodDays) => Prorate(LawEnforcementHoursPer28Days, workPeriodDays);

		private static decimal Prorate(decimal hoursPer28, int days)
		{
			if (days < 7 || days > 28) throw new ArgumentOutOfRangeException(nameof(days), "A 7(k) work period is 7 to 28 days.");
			return Math.Round(hoursPer28 * days / 28m, 0, MidpointRounding.AwayFromZero);
		}
	}

	/// <summary>
	/// Starter rule sets. Every value is an editable preset with its source; none is a compliance claim. The keys are stored on the rule set.
	/// </summary>
	public static class PayRulePresets
	{
		public const string UsFlsa40 = "us-flsa-40";
		public const string Us7kFire = "us-7k-fire";
		public const string Us7kLawEnforcement = "us-7k-law";
		public const string UsPrivateEms24 = "us-private-ems-24";
		public const string EuWorkingTime = "eu-wtd";
		public const string UkWorkingTime = "uk-wtr";
		/// <summary>Canada Labour Code Part III (federally regulated employers): overtime after 8 hours a day and 40 a week at 1.5× (ss. 169(1), 174).</summary>
		public const string CanadaFederal = "ca-federal";
		/// <summary>Ontario Employment Standards Act, 2000: overtime after 44 hours a week at 1.5× (s. 22); firefighters under the Fire Protection and
		/// Prevention Act, 1997 are exempt (O. Reg. 285/01).</summary>
		public const string OntarioEsa = "ca-on-esa";
		public const string Custom = "custom";

		public static readonly IReadOnlyList<string> All = new[] { UsFlsa40, Us7kFire, Us7kLawEnforcement, UsPrivateEms24, EuWorkingTime, UkWorkingTime, CanadaFederal, OntarioEsa, Custom };

		/// <summary>
		/// The name a rule set made from the preset starts with when the caller passes none (English, as the quick start's other starter rows;
		/// the same wording as the setup page's preset list). The key itself is never a name.
		/// </summary>
		public static string DisplayName(string key) => key switch
		{
			UsFlsa40 => "40-hour week (US FLSA)",
			Us7kFire => "Fire protection 7(k) (US FLSA)",
			Us7kLawEnforcement => "Law enforcement 7(k) (US FLSA)",
			UsPrivateEms24 => "24-hour shifts, private EMS (US)",
			EuWorkingTime => "EU Working Time Directive",
			UkWorkingTime => "UK Working Time Regulations",
			CanadaFederal => "Canada Labour Code (federal)",
			OntarioEsa => "Ontario Employment Standards Act",
			_ => "Custom"
		};

		/// <summary>The work period length a preset starts with.</summary>
		public static int WorkPeriodDays(string key) => key switch
		{
			Us7kFire => 28,
			Us7kLawEnforcement => 28,
			_ => 7
		};

		/// <summary>The preset's rules. <paramref name="compBankId"/> wires comp time when the department has a comp bank.</summary>
		public static List<PayRuleDefinition> Rules(string key, int workPeriodDays, string compBankId = null)
		{
			var rules = new List<PayRuleDefinition>();
			switch (key)
			{
				case Us7kFire:
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = Flsa7kThresholds.Fire(Clamp(workPeriodDays)), Label = "FLSA 7(k) fire overtime", Citation = "29 CFR 553.230" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.SleepExclusion, Enabled = false, MinTourHours = 24, SleepHours = 8, Label = "Sleep time on tours over 24 hours (needs an agreement)", Citation = "29 CFR 553.222" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxContinuousHours, Hours = 48, Severity = (int)PayRuleSeverities.Warn, Label = "Continuous duty limit", Citation = "Department policy" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MinRestBetweenShifts, Hours = 8, Severity = (int)PayRuleSeverities.Warn, Label = "Rest between tours", Citation = "Department policy" });
					rules.Add(TradedTime(TradedTimeModes.Scheduled, "Traded shifts: paid as scheduled, substitute's hours excluded", "29 CFR 553.31; 29 USC 207(p)(3)"));
					break;
				case Us7kLawEnforcement:
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = Flsa7kThresholds.LawEnforcement(Clamp(workPeriodDays)), Label = "FLSA 7(k) law enforcement overtime", Citation = "29 CFR 553.230" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxContinuousHours, Hours = 16, Severity = (int)PayRuleSeverities.Warn, Label = "Continuous duty limit", Citation = "Department policy" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MinRestBetweenShifts, Hours = 8, Severity = (int)PayRuleSeverities.Warn, Label = "Rest between shifts", Citation = "Department policy" });
					rules.Add(TradedTime(TradedTimeModes.Scheduled, "Traded shifts: paid as scheduled, substitute's hours excluded", "29 CFR 553.31; 29 USC 207(p)(3)"));
					break;
				case UsPrivateEms24:
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = Flsa7kThresholds.StandardWeeklyHours, Label = "FLSA overtime after 40 hours", Citation = "29 USC 207(a)" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.SleepExclusion, MinTourHours = 24, SleepHours = 8, Label = "Sleep time on 24-hour tours (needs an agreement)", Citation = "29 CFR 785.22" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MinRestBetweenShifts, Hours = 8, Severity = (int)PayRuleSeverities.Warn, Label = "Rest between tours", Citation = "Department policy" });
					// 29 CFR 553.31 describes public agency employees; a private employer's traded shift is usually paid to whoever worked it.
					rules.Add(TradedTime(TradedTimeModes.Worker, "Traded shifts: paid to the member who worked", "Department policy"));
					break;
				case EuWorkingTime:
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MinRestBetweenShifts, Hours = 11, Severity = (int)PayRuleSeverities.Warn, Label = "Daily rest", Citation = "Directive 2003/88/EC art. 3" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.RollingAverageWeeklyHours, Hours = 48, Weeks = 17, Severity = (int)PayRuleSeverities.Warn, Label = "Average weekly working time", Citation = "Directive 2003/88/EC art. 6, 16" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxConsecutiveDays, Days = 13, Severity = (int)PayRuleSeverities.Warn, Label = "Weekly rest (one day in fourteen)", Citation = "Directive 2003/88/EC art. 5, 16" });
					break;
				case UkWorkingTime:
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MinRestBetweenShifts, Hours = 11, Severity = (int)PayRuleSeverities.Warn, Label = "Daily rest", Citation = "Working Time Regulations 1998 reg. 10" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.RollingAverageWeeklyHours, Hours = 48, Weeks = 17, Severity = (int)PayRuleSeverities.Warn, Label = "Average weekly working time (unless opted out)", Citation = "Working Time Regulations 1998 reg. 4" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxConsecutiveDays, Days = 13, Severity = (int)PayRuleSeverities.Warn, Label = "Weekly rest (two days in fourteen)", Citation = "Working Time Regulations 1998 reg. 11" });
					break;
				case CanadaFederal:
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.DailyOvertime, Hours = 8, Label = "Overtime after 8 hours a day", Citation = "Canada Labour Code s. 169(1), 174" });
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = 40, Label = "Overtime after 40 hours a week", Citation = "Canada Labour Code s. 169(1), 174" });
					break;
				case OntarioEsa:
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = 44, Label = "Overtime after 44 hours a week (firefighters exempt)", Citation = "Employment Standards Act, 2000 (Ontario) s. 22; O. Reg. 285/01" });
					break;
				case UsFlsa40:
					rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = Flsa7kThresholds.StandardWeeklyHours, Label = "FLSA overtime after 40 hours", Citation = "29 USC 207(a)" });
					break;
				default:
					break;
			}
			if (!string.IsNullOrWhiteSpace(compBankId) && (key == Us7kFire || key == Us7kLawEnforcement))
				rules.Add(new PayRuleDefinition { Kind = (int)PayRuleKinds.CompTime, BankId = compBankId, Multiplier = 1.5m, Label = "Comp time in place of overtime pay", Citation = "29 USC 207(o)" });
			return rules;
		}

		private static PayRuleDefinition TradedTime(string mode, string label, string citation) =>
			new PayRuleDefinition { Kind = (int)PayRuleKinds.TradedTime, Mode = mode, Severity = (int)PayRuleSeverities.Info, Label = label, Citation = citation };

		private static int Clamp(int days) => Math.Max(7, Math.Min(28, days));
	}
}
