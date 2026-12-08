using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>What the engine needs to know about a pay code.</summary>
	public sealed class PayEngineCode
	{
		public string Id { get; set; }
		public PayCodeCategories Category { get; set; }
		public PayCodeBases Basis { get; set; }
		public decimal Multiplier { get; set; } = 1m;
		public bool CountsAsHoursWorked { get; set; } = true;
		public bool IsPaid { get; set; } = true;
		public string AccrualBankId { get; set; }

		public static PayEngineCode From(WorkforcePayCode code) => code == null ? null : new PayEngineCode
		{
			Id = code.Id, Category = (PayCodeCategories)code.Category, Basis = (PayCodeBases)code.Basis, Multiplier = code.Multiplier,
			CountsAsHoursWorked = code.CountsAsHoursWorked, IsPaid = code.IsPaid, AccrualBankId = code.AccrualBankId
		};
	}

	/// <summary>A timecard input line as the engine sees it. Times are department local wall clock.</summary>
	public sealed class PayEngineEntry
	{
		public string Id { get; set; }
		public DateTime WorkDate { get; set; }
		public DateTime? Start { get; set; }
		public DateTime? End { get; set; }
		/// <summary>Elapsed hours (a 24-hour tour over the spring clock change is 23).</summary>
		public decimal Hours { get; set; }
		public decimal? Units { get; set; }
		public string PayCodeId { get; set; }
		public TimeEntrySources Source { get; set; }
		public bool Excluded { get; set; }
		public bool SleepInterrupted { get; set; }
		/// <summary>A line with no hours or units that carries a private amount (an amount-only adjustment), or whose amount could not be read:
		/// it still gets a zero-hour pay line, so the amount is priced (or its unreadable amount flagged) instead of the line being dropped.</summary>
		public bool AmountOnly { get; set; }

		public static PayEngineEntry From(WorkforceTimeEntry entry, Func<DateTime, DateTime> toLocal) => new PayEngineEntry
		{
			Id = entry.Id, WorkDate = entry.WorkDate.Date, Start = entry.StartsOnUtc.HasValue ? toLocal(entry.StartsOnUtc.Value) : (DateTime?)null,
			End = entry.EndsOnUtc.HasValue ? toLocal(entry.EndsOnUtc.Value) : (DateTime?)null, Hours = entry.Hours, Units = entry.Units, PayCodeId = entry.PayCodeId,
			Source = (TimeEntrySources)entry.Source, Excluded = entry.IsExcluded, SleepInterrupted = entry.SleepInterrupted
		};
	}

	public sealed class PayEngineInput
	{
		public PayPeriod Period { get; set; }
		public DateTime WorkPeriodAnchor { get; set; }
		public int WorkPeriodDays { get; set; } = 7;
		public int RuleSetVersion { get; set; }
		public List<PayRuleDefinition> Rules { get; set; } = new List<PayRuleDefinition>();
		public string RegularPayCodeId { get; set; }
		public string OvertimePayCodeId { get; set; }
		public string DoubleTimePayCodeId { get; set; }
		public Dictionary<string, PayEngineCode> PayCodes { get; set; } = new Dictionary<string, PayEngineCode>(StringComparer.OrdinalIgnoreCase);
		/// <summary>The pay period's lines plus earlier lines for the work periods and compliance windows that reach back before it.</summary>
		public List<PayEngineEntry> Entries { get; set; } = new List<PayEngineEntry>();
		/// <summary>Overtime hours the member takes as comp time.</summary>
		public decimal CompElectionHours { get; set; }
		/// <summary>The comp bank balance before this card (for the cap).</summary>
		public decimal CompBalanceHours { get; set; }
		/// <summary>The comp bank's maximum balance (480 / 240 under FLSA 7(o)), null for none.</summary>
		public decimal? CompCapHours { get; set; }
		/// <summary>Finding keys a supervisor overrode (with a reason, in the timecard history).</summary>
		public ISet<string> OverriddenFindingKeys { get; set; } = new HashSet<string>(StringComparer.Ordinal);
	}

	public enum PayLineKinds { Worked = 0, Overtime = 1, DoubleTime = 2, Coded = 3, Leave = 4, Flat = 5, Padding = 6, Sleep = 7, Premium = 8, Comp = 9 }

	/// <summary>A pay result line: hours (or units) of one pay code on one day, from one input line. Operational (no money).</summary>
	public sealed class PayLine
	{
		public DateTime Date { get; set; }
		public string PayCodeId { get; set; }
		/// <summary><see cref="PayCodeCategories"/>.</summary>
		public int Category { get; set; }
		/// <summary><see cref="PayLineKinds"/>.</summary>
		public int Kind { get; set; }
		public decimal Hours { get; set; }
		public decimal? Units { get; set; }
		/// <summary>Counted toward overtime thresholds (hours worked).</summary>
		public bool Counted { get; set; }
		public string EntryId { get; set; }
		/// <summary><see cref="TimeEntrySources"/> of the input line.</summary>
		public int Source { get; set; }
		/// <summary>Comp lines: the bank credited when the card was priced (the lock posts what was approved, not the rule as it is later).</summary>
		public string CompBankId { get; set; }
		/// <summary>Comp lines: hours credited per comp hour (the comp rule's multiplier) when the card was priced.</summary>
		public decimal? CompMultiplier { get; set; }
		/// <summary>Whether the line's hours were paid when the card was priced (its pay code's IsPaid then; comp lines always): the Business Ops
		/// copy of a frozen card reads this, not the code as it is later. Null on lines priced before it was kept.</summary>
		public bool? Paid { get; set; }
		/// <summary><see cref="Resgrid.Model.Workforce.WorkHoursTypes"/> of the line when the card was priced (the code's costing pay code then). Null on
		/// lines priced before it was kept.</summary>
		public int? HoursType { get; set; }
	}

	/// <summary>A compliance or calculation finding on a timecard, with the rule that raised it.</summary>
	public sealed class PayFinding
	{
		/// <summary>Stable per card ("102:20261204"): overrides attach to it.</summary>
		public string Key { get; set; }
		/// <summary><see cref="PayRuleKinds"/>, or 0 for a calculation note (<see cref="Code"/>).</summary>
		public int RuleKind { get; set; }
		/// <summary>Calculation notes: "sleep_excluded", "comp_cap", "unknown_pay_code", "missing_punch", "no_rule_set", "trade_excluded".</summary>
		public string Code { get; set; }
		/// <summary><see cref="PayRuleSeverities"/>.</summary>
		public int Severity { get; set; }
		public DateTime Date { get; set; }
		/// <summary>What was found (hours, days).</summary>
		public decimal Value { get; set; }
		/// <summary>The rule's limit.</summary>
		public decimal Limit { get; set; }
		public string Label { get; set; }
		public string Citation { get; set; }
		public int RuleSetVersion { get; set; }
		public bool Overridden { get; set; }
		public string OverriddenByUserId { get; set; }
		public DateTime? OverriddenOn { get; set; }

		/// <summary>
		/// Calculation notes an override cannot clear: the line they report would be approved and exported at an amount that is wrong, not merely
		/// unusual ("currency_mismatch": the line is left unpriced because its rate is in another currency than the card). They block until
		/// the cause is corrected (an amount on the line, or rates in one currency); an override recorded before this rule does not clear them.
		/// </summary>
		public static readonly IReadOnlyCollection<string> CorrectionRequiredCodes = new HashSet<string>(StringComparer.Ordinal) { "currency_mismatch" };

		/// <summary>Whether a supervisor's override clears this finding (false for <see cref="CorrectionRequiredCodes"/>).</summary>
		public bool Overridable => Code == null || !CorrectionRequiredCodes.Contains(Code);

		/// <summary>Stops approval until a supervisor overrides it (or, for a finding that is not <see cref="Overridable"/>, until it is corrected).</summary>
		public bool Blocks => (!Overridden || !Overridable) && (Severity == (int)PayRuleSeverities.Block || Severity == (int)PayRuleSeverities.RequireReason);
	}

	public sealed class PayEngineResult
	{
		public List<PayLine> Lines { get; set; } = new List<PayLine>();
		public List<PayFinding> Findings { get; set; } = new List<PayFinding>();
		public decimal WorkedHours { get; set; }
		public decimal RegularHours { get; set; }
		public decimal OvertimeHours { get; set; }
		public decimal DoubleTimeHours { get; set; }
		public decimal LeaveHours { get; set; }
		public decimal OtherHours { get; set; }
		public decimal CompEarnedHours { get; set; }
		/// <summary>Hours credited to the comp bank (comp earned × the comp multiplier).</summary>
		public decimal CompCreditHours { get; set; }
		public string CompBankId { get; set; }
		/// <summary>Paid hours: every hourly line except additive premiums.</summary>
		public decimal TotalHours { get; set; }
		public int BlockingCount => Findings.Count(f => f.Blocks);
	}

	/// <summary>
	/// The pure timecard pay engine (shifts plan §4.12-§4.13; "Resgrid calculates; your department confirms"). Order: sleep exclusion,
	/// callback minimum, daily overtime and double time, work-period overtime (hours after the threshold, in time order, so a locked
	/// card never changes when a later card is calculated), the higher of an hour's own premium and overtime (never both), comp time in place
	/// of overtime up to the bank cap, holiday premium, then the compliance checks. Deterministic: the same input gives the same output.
	/// </summary>
	public static class TimecardPayEngine
	{
		private const int HoursPrecision = 4;

		private sealed class Portion
		{
			public decimal Hours;
			public PayLineKinds Class;
		}

		private sealed class Segment
		{
			public PayEngineEntry Entry;
			public PayEngineCode Code;
			public DateTime SortKey;
			public decimal CountedHours;
			public List<Portion> Portions = new List<Portion>();
		}

		public static PayEngineResult Calculate(PayEngineInput input)
		{
			if (input == null) throw new ArgumentNullException(nameof(input));
			var result = new PayEngineResult();
			var period = input.Period;
			var rules = (input.Rules ?? new List<PayRuleDefinition>()).Where(r => r != null && r.Enabled).ToList();
			var codes = input.PayCodes ?? new Dictionary<string, PayEngineCode>(StringComparer.OrdinalIgnoreCase);
			var overridden = input.OverriddenFindingKeys ?? new HashSet<string>(StringComparer.Ordinal);
			var entries = (input.Entries ?? new List<PayEngineEntry>()).Where(e => e != null && !e.Excluded && (e.Hours > 0 || e.Units > 0 || e.AmountOnly))
				.OrderBy(e => e.Start ?? e.WorkDate).ThenBy(e => e.WorkDate).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();

			PayEngineCode CodeOf(string id) => !string.IsNullOrWhiteSpace(id) && codes.TryGetValue(id, out var code) ? code : null;
			var otCode = CodeOf(input.OvertimePayCodeId);
			var dtCode = CodeOf(input.DoubleTimePayCodeId);
			bool InPeriod(DateTime date) => period.Contains(date);

			void Find(PayRuleDefinition rule, int kind, string code, DateTime date, decimal value, decimal limit, int severity)
			{
				if (!InPeriod(date)) return;
				var key = (kind == 0 ? code : kind.ToString(CultureInfo.InvariantCulture)) + ":" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
				if (result.Findings.Any(f => f.Key == key)) return;
				result.Findings.Add(new PayFinding
				{
					Key = key, RuleKind = kind, Code = code, Severity = severity, Date = date.Date, Value = Round(value), Limit = Round(limit),
					Label = rule?.Label, Citation = rule?.Citation, RuleSetVersion = input.RuleSetVersion, Overridden = overridden.Contains(key)
				});
			}

			// ---- traded time (SM4 trade ledger): under "scheduled" (the default) the scheduled member's TradeCredit line is paid as worked and the
			// substitute's TradeWorked line is on duty but not hours worked (29 CFR 553.31); under "worker" the worked line pays and credits do not.
			var tradeRule = rules.FirstOrDefault(r => r.Kind == (int)PayRuleKinds.TradedTime);
			var creditsScheduled = TradedTimeModes.CreditsScheduledMember(rules);
			// Time on duty that is not hours worked (a substitute's traded shift): the compliance checks still count it.
			var presenceOnly = new List<Segment>();

			// ---- classify the input lines
			var segments = new List<Segment>();
			foreach (var entry in entries)
			{
				if (entry.Source == TimeEntrySources.TradeWorked && creditsScheduled)
				{
					presenceOnly.Add(new Segment { Entry = entry, SortKey = entry.Start ?? entry.WorkDate, CountedHours = entry.Hours });
					continue;
				}
				if (entry.Source == TimeEntrySources.TradeCredit && !creditsScheduled)
					continue;
				var code = CodeOf(entry.PayCodeId);
				if (!string.IsNullOrWhiteSpace(entry.PayCodeId) && code == null)
				{
					Find(null, 0, "unknown_pay_code", entry.WorkDate, entry.Hours, 0, (int)PayRuleSeverities.Warn);
					code = null;
				}
				if (entry.AmountOnly && entry.Hours <= 0 && !(entry.Units > 0))
				{
					// An amount with no hours (an amount-only adjustment): a zero-hour line carries it to pricing. It counts toward nothing.
					if (InPeriod(entry.WorkDate))
						result.Lines.Add(new PayLine { Date = entry.WorkDate, PayCodeId = code?.Id ?? input.RegularPayCodeId, Category = (int)(code?.Category ?? PayCodeCategories.Regular), Kind = (int)PayLineKinds.Coded, Hours = 0, EntryId = entry.Id, Source = (int)entry.Source });
					continue;
				}
				if (code != null && code.Basis == PayCodeBases.FlatPerUnit)
				{
					if (InPeriod(entry.WorkDate))
						result.Lines.Add(new PayLine { Date = entry.WorkDate, PayCodeId = code.Id, Category = (int)code.Category, Kind = (int)PayLineKinds.Flat, Hours = 0, Units = entry.Units ?? 1m, EntryId = entry.Id, Source = (int)entry.Source });
					continue;
				}
				var worked = code == null || code.Category == PayCodeCategories.Regular;
				if (!worked && !code.CountsAsHoursWorked)
				{
					// Leave, holiday not worked, comp taken, standby that does not count: paid as coded, never overtime.
					if (InPeriod(entry.WorkDate) && entry.Hours > 0)
					{
						var leave = code.Category == PayCodeCategories.Leave || code.Category == PayCodeCategories.Holiday;
						result.Lines.Add(new PayLine { Date = entry.WorkDate, PayCodeId = code.Id, Category = (int)code.Category, Kind = (int)(leave ? PayLineKinds.Leave : PayLineKinds.Coded), Hours = Round(entry.Hours), EntryId = entry.Id, Source = (int)entry.Source });
					}
					continue;
				}
				segments.Add(new Segment { Entry = entry, Code = worked ? null : code, SortKey = entry.Start ?? entry.WorkDate, CountedHours = entry.Hours });
			}

			foreach (var day in presenceOnly.GroupBy(s => s.Entry.WorkDate.Date))
				Find(tradeRule, 0, "trade_excluded", day.Key, day.Sum(s => s.Entry.Hours), 0, (int)PayRuleSeverities.Info);

			// The time each member was actually on duty, for the compliance checks: worked lines except credits for a shift someone else worked,
			// plus traded shifts worked for someone else. Same segment objects, so sleep exclusion below applies to both.
			var presence = segments.Where(s => s.Entry.Source != TimeEntrySources.TradeCredit).Concat(presenceOnly).ToList();

			// ---- sleep exclusion (29 CFR 785.22 / 553.222): tours of 24 hours or more, not interrupted
			var sleep = rules.FirstOrDefault(r => r.Kind == (int)PayRuleKinds.SleepExclusion);
			if (sleep != null)
			{
				var minTour = sleep.MinTourHours ?? 24m;
				var perDay = Math.Min(8m, sleep.SleepHours ?? 8m);
				foreach (var seg in segments.Concat(presenceOnly).Where(s => s.Code == null && !s.Entry.SleepInterrupted && s.Entry.Hours >= minTour))
				{
					var excluded = Math.Min(seg.CountedHours, perDay * Math.Floor(seg.Entry.Hours / 24m));
					if (excluded <= 0) continue;
					seg.CountedHours -= excluded;
					// A substitute's traded tour is not paid here, so its sleep time is neither paid nor noted.
					if (InPeriod(seg.Entry.WorkDate) && !presenceOnly.Contains(seg))
					{
						if (sleep.PaySleepHours)
							result.Lines.Add(new PayLine { Date = seg.Entry.WorkDate, PayCodeId = input.RegularPayCodeId, Category = (int)PayCodeCategories.Regular, Kind = (int)PayLineKinds.Sleep, Hours = Round(excluded), EntryId = seg.Entry.Id, Source = (int)seg.Entry.Source });
						Find(sleep, 0, "sleep_excluded", seg.Entry.WorkDate, excluded, perDay, (int)PayRuleSeverities.Info);
					}
				}
			}

			// ---- callback minimum: a short callback is paid up to the minimum (the padding is paid, not hours worked)
			var callback = rules.FirstOrDefault(r => r.Kind == (int)PayRuleKinds.CallbackMinimum);
			if (callback?.Hours > 0)
			{
				foreach (var seg in segments.Where(s => s.Entry.Source == TimeEntrySources.Callback || s.Code?.Category == PayCodeCategories.Callback))
				{
					var gap = callback.Hours.Value - seg.Entry.Hours;
					if (gap <= 0 || !InPeriod(seg.Entry.WorkDate)) continue;
					var codeId = seg.Code?.Id ?? callback.PayCodeId ?? input.RegularPayCodeId;
					var code = CodeOf(codeId);
					result.Lines.Add(new PayLine { Date = seg.Entry.WorkDate, PayCodeId = codeId, Category = (int)(code?.Category ?? PayCodeCategories.Callback), Kind = (int)PayLineKinds.Padding, Hours = Round(gap), EntryId = seg.Entry.Id, Source = (int)seg.Entry.Source });
				}
			}

			// ---- daily overtime and double time (hours past the daily thresholds, in time order within the work day)
			var dailyOt = rules.FirstOrDefault(r => r.Kind == (int)PayRuleKinds.DailyOvertime);
			var dailyDt = rules.FirstOrDefault(r => r.Kind == (int)PayRuleKinds.DailyDoubleTime);
			var dailyCounts = dailyOt?.CountTowardWorkPeriod == true || dailyDt?.CountTowardWorkPeriod == true;
			foreach (var day in segments.GroupBy(s => s.Entry.WorkDate.Date))
			{
				var running = 0m;
				foreach (var seg in day.OrderBy(s => s.SortKey).ThenBy(s => s.Entry.Id, StringComparer.Ordinal))
				{
					var remaining = seg.CountedHours;
					while (remaining > 0)
					{
						PayLineKinds cls; decimal room;
						if (dailyDt?.Hours > 0 && running >= dailyDt.Hours.Value) { cls = PayLineKinds.DoubleTime; room = remaining; }
						else if (dailyOt?.Hours > 0 && running >= dailyOt.Hours.Value) { cls = PayLineKinds.Overtime; room = dailyDt?.Hours > 0 ? dailyDt.Hours.Value - running : remaining; }
						else { cls = PayLineKinds.Worked; room = dailyOt?.Hours > 0 ? dailyOt.Hours.Value - running : dailyDt?.Hours > 0 ? dailyDt.Hours.Value - running : remaining; }
						var take = Math.Min(remaining, Math.Max(room, 0m));
						if (take <= 0) take = remaining;
						seg.Portions.Add(new Portion { Hours = take, Class = cls });
						running += take; remaining -= take;
					}
				}
			}

			// ---- work-period overtime (FLSA 7(a) / 7(k)): hours after the threshold, in time order
			var periodOt = rules.FirstOrDefault(r => r.Kind == (int)PayRuleKinds.WorkPeriodOvertime);
			var maxInPeriod = rules.FirstOrDefault(r => r.Kind == (int)PayRuleKinds.MaxHoursInWorkPeriod);
			var wpDays = Math.Max(1, input.WorkPeriodDays);
			var anchor = input.WorkPeriodAnchor == default ? period.Start : input.WorkPeriodAnchor;
			foreach (var wp in segments.GroupBy(s => PayPeriodCalculator.Cycle(anchor, wpDays, s.Entry.WorkDate)))
			{
				var running = 0m;
				foreach (var seg in wp.OrderBy(s => s.SortKey).ThenBy(s => s.Entry.Id, StringComparer.Ordinal))
				{
					var rebuilt = new List<Portion>();
					foreach (var portion in seg.Portions)
					{
						if (portion.Class != PayLineKinds.Worked)
						{
							if (dailyCounts) running += portion.Hours;
							rebuilt.Add(portion);
							continue;
						}
						if (periodOt?.Hours > 0)
						{
							var threshold = periodOt.Hours.Value;
							var straight = Math.Max(0m, Math.Min(portion.Hours, threshold - running));
							if (straight > 0) rebuilt.Add(new Portion { Hours = straight, Class = PayLineKinds.Worked });
							if (portion.Hours - straight > 0) rebuilt.Add(new Portion { Hours = portion.Hours - straight, Class = PayLineKinds.Overtime });
						}
						else rebuilt.Add(portion);
						running += portion.Hours;
					}
					seg.Portions = rebuilt;
				}
			}

			// The work-period hours limit is a compliance check: hours on duty (a substitute's traded shift counts, a credit does not).
			if (maxInPeriod?.Hours > 0)
			{
				foreach (var wp in presence.GroupBy(s => PayPeriodCalculator.Cycle(anchor, wpDays, s.Entry.WorkDate)))
				{
					var total = wp.Sum(s => s.CountedHours);
					if (total > maxInPeriod.Hours.Value)
						Find(maxInPeriod, maxInPeriod.Kind, null, wp.Key.End > period.End ? period.End : wp.Key.End, total, maxInPeriod.Hours.Value, maxInPeriod.Severity);
				}
			}

			// ---- pay lines of the period's worked time; an hour's own premium and overtime never stack (the higher multiplier wins)
			foreach (var seg in segments.Where(s => InPeriod(s.Entry.WorkDate)))
			{
				result.WorkedHours += seg.CountedHours;
				foreach (var portion in seg.Portions.Where(p => p.Hours > 0))
				{
					string codeId; PayCodeCategories category; PayLineKinds kind;
					if (portion.Class == PayLineKinds.Worked)
					{
						codeId = seg.Code?.Id ?? input.RegularPayCodeId;
						category = seg.Code?.Category ?? PayCodeCategories.Regular;
						kind = seg.Code == null ? PayLineKinds.Worked : PayLineKinds.Coded;
					}
					else
					{
						var premium = portion.Class == PayLineKinds.DoubleTime ? dtCode ?? otCode : otCode;
						var premiumCategory = portion.Class == PayLineKinds.DoubleTime && dtCode != null ? PayCodeCategories.DoubleTime : PayCodeCategories.Overtime;
						if (seg.Code != null && (premium == null || seg.Code.Multiplier >= premium.Multiplier))
						{
							codeId = seg.Code.Id; category = seg.Code.Category; kind = PayLineKinds.Coded;
						}
						else
						{
							codeId = premium?.Id ?? (portion.Class == PayLineKinds.DoubleTime ? input.DoubleTimePayCodeId ?? input.OvertimePayCodeId : input.OvertimePayCodeId);
							category = premiumCategory;
							kind = category == PayCodeCategories.DoubleTime ? PayLineKinds.DoubleTime : PayLineKinds.Overtime;
						}
					}
					result.Lines.Add(new PayLine { Date = seg.Entry.WorkDate, PayCodeId = codeId, Category = (int)category, Kind = (int)kind, Hours = Round(portion.Hours), Counted = true, EntryId = seg.Entry.Id, Source = (int)seg.Entry.Source });
				}
			}

			// ---- comp time in place of overtime (FLSA 7(o)): the latest overtime first, up to the bank cap
			var comp = rules.FirstOrDefault(r => r.Kind == (int)PayRuleKinds.CompTime);
			if (input.CompElectionHours > 0)
			{
				var compCode = comp == null ? null : CodeOf(comp.PayCodeId) ?? codes.Values.Where(c => c.Category == PayCodeCategories.CompEarned && (string.IsNullOrWhiteSpace(comp.BankId) || string.Equals(c.AccrualBankId, comp.BankId, StringComparison.OrdinalIgnoreCase))).OrderBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault();
				if (comp == null || compCode == null)
					Find(comp, 0, "comp_not_configured", period.End, input.CompElectionHours, 0, (int)PayRuleSeverities.Warn);
				else
				{
					var multiplier = comp.Multiplier ?? 1.5m;
					var wanted = input.CompElectionHours;
					if (input.CompCapHours.HasValue)
					{
						var room = Math.Max(0m, input.CompCapHours.Value - input.CompBalanceHours);
						var allowed = multiplier > 0 ? Math.Floor(room / multiplier * 100m) / 100m : 0m;
						if (allowed < wanted)
						{
							Find(comp, 0, "comp_cap", period.End, wanted, allowed, (int)PayRuleSeverities.Warn);
							wanted = allowed;
						}
					}
					var overtime = result.Lines.Where(l => l.Kind == (int)PayLineKinds.Overtime).OrderByDescending(l => l.Date).ThenByDescending(l => l.EntryId, StringComparer.Ordinal).ToList();
					foreach (var line in overtime)
					{
						if (wanted <= 0) break;
						var take = Math.Min(wanted, line.Hours);
						line.Hours = Round(line.Hours - take);
						result.Lines.Add(new PayLine { Date = line.Date, PayCodeId = compCode.Id, Category = (int)PayCodeCategories.CompEarned, Kind = (int)PayLineKinds.Comp, Hours = Round(take), Counted = true, EntryId = line.EntryId, Source = line.Source,
							CompBankId = comp.BankId ?? compCode.AccrualBankId, CompMultiplier = multiplier });
						result.CompEarnedHours += take;
						wanted -= take;
					}
					result.Lines.RemoveAll(l => l.Kind == (int)PayLineKinds.Overtime && l.Hours <= 0);
					result.CompCreditHours = Round(result.CompEarnedHours * multiplier);
					result.CompBankId = comp.BankId ?? compCode.AccrualBankId;
				}
			}

			// ---- holiday premium: an additive premium on hours worked on the department's holidays
			foreach (var holiday in rules.Where(r => r.Kind == (int)PayRuleKinds.HolidayPremium && r.Dates?.Count > 0 && !string.IsNullOrWhiteSpace(r.PayCodeId)))
			{
				var dates = new HashSet<DateTime>(holiday.Dates.Select(d => d.Date));
				var premium = CodeOf(holiday.PayCodeId);
				foreach (var group in result.Lines.Where(l => l.Counted && dates.Contains(l.Date.Date)).GroupBy(l => (l.Date.Date, l.EntryId)).ToList())
					result.Lines.Add(new PayLine { Date = group.Key.Item1, PayCodeId = holiday.PayCodeId, Category = (int)(premium?.Category ?? PayCodeCategories.HolidayPremium), Kind = (int)PayLineKinds.Premium, Hours = Round(group.Sum(l => l.Hours)), EntryId = group.Key.EntryId, Source = group.First().Source });
			}

			// ---- compliance checks over the time on duty (spans as scheduled or punched: sleep time is still on duty; traded shifts count for
			// whoever worked them)
			var spans = presence.Where(s => s.Entry.Start.HasValue && s.Entry.End.HasValue && s.Entry.End > s.Entry.Start)
				.Select(s => (Start: s.Entry.Start.Value, End: s.Entry.End.Value, Date: s.Entry.WorkDate.Date)).OrderBy(s => s.Start).ToList();
			foreach (var rule in rules.Where(r => r.Kind > 100))
			{
				var kind = (PayRuleKinds)rule.Kind;
				var limit = rule.Hours ?? 0m;
				switch (kind)
				{
					case PayRuleKinds.MaxShiftLength:
						foreach (var span in spans)
						{
							var hours = (decimal)(span.End - span.Start).TotalHours;
							if (hours > limit) Find(rule, rule.Kind, null, span.Date, hours, limit, rule.Severity);
						}
						break;
					case PayRuleKinds.MaxContinuousHours:
						foreach (var block in Merge(spans, rule.Minutes ?? 0))
						{
							var hours = (decimal)(block.End - block.Start).TotalHours;
							if (hours > limit) Find(rule, rule.Kind, null, block.Date, hours, limit, rule.Severity);
						}
						break;
					case PayRuleKinds.MinRestBetweenShifts:
					{
						var blocks = Merge(spans, 0);
						for (var i = 1; i < blocks.Count; i++)
						{
							var rest = (decimal)(blocks[i].Start - blocks[i - 1].End).TotalHours;
							if (rest > 0 && rest < limit) Find(rule, rule.Kind, null, blocks[i].Date, rest, limit, rule.Severity);
						}
						break;
					}
					case PayRuleKinds.MaxHoursInRollingDays:
					{
						var days = Math.Max(1, rule.Days ?? 7);
						var byDate = presence.GroupBy(s => s.Entry.WorkDate.Date).ToDictionary(g => g.Key, g => g.Sum(s => s.CountedHours));
						var previous = false;
						for (var d = period.Start; d <= period.End; d = d.AddDays(1))
						{
							var sum = byDate.Where(p => p.Key > d.AddDays(-days) && p.Key <= d).Sum(p => p.Value);
							var over = sum > limit;
							if (over && !previous) Find(rule, rule.Kind, null, d, sum, limit, rule.Severity);
							previous = over;
						}
						break;
					}
					case PayRuleKinds.MaxConsecutiveDays:
					{
						var max = Math.Max(1, rule.Days ?? 6);
						var dates = new SortedSet<DateTime>(presence.Where(s => s.CountedHours > 0).Select(s => s.Entry.WorkDate.Date));
						var run = 0; DateTime? last = null;
						foreach (var date in dates)
						{
							run = last.HasValue && date == last.Value.AddDays(1) ? run + 1 : 1;
							last = date;
							if (run == max + 1) Find(rule, rule.Kind, null, date, run, max, rule.Severity);
						}
						break;
					}
					case PayRuleKinds.RollingAverageWeeklyHours:
					{
						var weeks = Math.Max(1, rule.Weeks ?? 17);
						var from = period.End.AddDays(-(weeks * 7) + 1);
						var sum = presence.Where(s => s.Entry.WorkDate.Date >= from && s.Entry.WorkDate.Date <= period.End).Sum(s => s.CountedHours);
						var average = sum / weeks;
						if (average > limit) Find(rule, rule.Kind, null, period.End, average, limit, rule.Severity);
						break;
					}
				}
			}

			// ---- totals
			foreach (var line in result.Lines)
			{
				var category = (PayCodeCategories)line.Category;
				if (line.Kind == (int)PayLineKinds.Flat || line.Kind == (int)PayLineKinds.Premium) continue;
				result.TotalHours += line.Hours;
				switch (category)
				{
					case PayCodeCategories.Regular: result.RegularHours += line.Hours; break;
					case PayCodeCategories.Overtime: result.OvertimeHours += line.Hours; break;
					case PayCodeCategories.DoubleTime: result.DoubleTimeHours += line.Hours; break;
					case PayCodeCategories.Leave:
					case PayCodeCategories.Holiday: result.LeaveHours += line.Hours; break;
					case PayCodeCategories.CompEarned: break;
					default: result.OtherHours += line.Hours; break;
				}
			}
			result.Lines = result.Lines.OrderBy(l => l.Date).ThenBy(l => l.EntryId ?? string.Empty, StringComparer.Ordinal).ThenBy(l => l.Kind).ThenBy(l => l.PayCodeId ?? string.Empty, StringComparer.Ordinal).ToList();
			result.Findings = result.Findings.OrderBy(f => f.Date).ThenBy(f => f.Key, StringComparer.Ordinal).ToList();
			result.WorkedHours = Round(result.WorkedHours); result.RegularHours = Round(result.RegularHours); result.OvertimeHours = Round(result.OvertimeHours);
			result.DoubleTimeHours = Round(result.DoubleTimeHours); result.LeaveHours = Round(result.LeaveHours); result.OtherHours = Round(result.OtherHours);
			result.CompEarnedHours = Round(result.CompEarnedHours); result.TotalHours = Round(result.TotalHours);
			return result;
		}

		/// <summary>Joins spans whose gap is at most <paramref name="toleranceMinutes"/> into continuous blocks.</summary>
		private static List<(DateTime Start, DateTime End, DateTime Date)> Merge(List<(DateTime Start, DateTime End, DateTime Date)> spans, int toleranceMinutes)
		{
			var blocks = new List<(DateTime Start, DateTime End, DateTime Date)>();
			foreach (var span in spans.OrderBy(s => s.Start))
			{
				if (blocks.Count > 0 && span.Start <= blocks[^1].End.AddMinutes(toleranceMinutes))
				{
					var last = blocks[^1];
					blocks[^1] = (last.Start, span.End > last.End ? span.End : last.End, last.Date);
				}
				else blocks.Add(span);
			}
			return blocks;
		}

		/// <summary>Rounds a punch to the rule's increment ("nearest", "up" or "down").</summary>
		public static DateTime RoundPunch(DateTime value, int incrementMinutes, string mode)
		{
			if (incrementMinutes <= 1) return value;
			var ticks = TimeSpan.FromMinutes(incrementMinutes).Ticks;
			var floor = value.Ticks / ticks * ticks;
			var rounded = (mode ?? "nearest").ToLowerInvariant() switch
			{
				"up" => value.Ticks % ticks == 0 ? value.Ticks : floor + ticks,
				"down" => floor,
				_ => value.Ticks - floor >= ticks / 2 ? floor + ticks : floor
			};
			return new DateTime(rounded, value.Kind);
		}

		public static decimal Round(decimal value) => Math.Round(value, HoursPrecision, MidpointRounding.AwayFromZero);
	}
}
