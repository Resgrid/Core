using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Model.LaborRules
{
	/// <summary>
	/// Department-local time for the evaluator: converts UTC instants to local wall-clock values and back (DST-aware). Built from a
	/// <see cref="Department"/> (NodaTime, like every other department conversion, so it works in the hardened container without ICU) or a
	/// <see cref="TimeZoneInfo"/>.
	/// </summary>
	public sealed class LaborRuleClock
	{
		private readonly Func<DateTime, DateTime> _toLocal;
		private readonly Func<DateTime, DateTime> _toUtc;

		public LaborRuleClock(Func<DateTime, DateTime> toLocal, Func<DateTime, DateTime> toUtc)
		{
			_toLocal = toLocal ?? (d => d);
			_toUtc = toUtc ?? (d => d);
		}

		public static LaborRuleClock Utc { get; } = new LaborRuleClock(d => DateTime.SpecifyKind(d, DateTimeKind.Unspecified), d => DateTime.SpecifyKind(d, DateTimeKind.Utc));

		/// <summary>The department's zone (Pacific when the department has none, as everywhere else).</summary>
		public static LaborRuleClock For(Department department) =>
			department == null
				? Utc
				: new LaborRuleClock(d => DateTime.SpecifyKind(DateTime.SpecifyKind(d, DateTimeKind.Utc).TimeConverter(department), DateTimeKind.Unspecified),
					d => DateTime.SpecifyKind(DateTime.SpecifyKind(d, DateTimeKind.Unspecified).DepartmentLocalToUtc(department), DateTimeKind.Utc));

		public static LaborRuleClock For(TimeZoneInfo zone) =>
			zone == null
				? Utc
				: new LaborRuleClock(d => DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(d, DateTimeKind.Utc), zone), DateTimeKind.Unspecified),
					d => ToUtcLeniently(d, zone));

		/// <summary>A UTC instant as department-local wall-clock time.</summary>
		public DateTime ToLocal(DateTime utc) => _toLocal(utc);

		/// <summary>A department-local wall-clock value as its UTC instant (a time in the spring gap moves forward).</summary>
		public DateTime ToUtc(DateTime local) => _toUtc(local);

		/// <summary>The department-local date of a UTC instant.</summary>
		public DateTime LocalDate(DateTime utc) => ToLocal(utc).Date;

		private static DateTime ToUtcLeniently(DateTime local, TimeZoneInfo zone)
		{
			var value = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
			while (zone.IsInvalidTime(value))
				value = value.AddMinutes(30);
			return TimeZoneInfo.ConvertTimeToUtc(value, zone);
		}
	}

	/// <summary>One piece of work in UTC (a roster segment, or the proposal).</summary>
	public sealed class LaborWorkInterval
	{
		public LaborWorkInterval() { }

		public LaborWorkInterval(DateTime startsOnUtc, DateTime endsOnUtc, int? shiftDayId = null)
		{
			StartsOnUtc = startsOnUtc;
			EndsOnUtc = endsOnUtc;
			ShiftDayId = shiftDayId;
		}

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public int? ShiftDayId { get; set; }
	}

	/// <summary>An active rule with the set it belongs to (the finding names the set, its version and pack).</summary>
	public sealed class LaborRuleEvaluationRule
	{
		public LaborRule Rule { get; set; }

		public int LaborRuleSetId { get; set; }

		public int RuleSetVersion { get; set; }

		public string PackKey { get; set; }

		public static IEnumerable<LaborRuleEvaluationRule> From(LaborRuleSet set, IEnumerable<LaborRule> rules) =>
			(rules ?? Enumerable.Empty<LaborRule>()).Where(r => r != null).Select(r => new LaborRuleEvaluationRule
			{
				Rule = r,
				LaborRuleSetId = set?.LaborRuleSetId ?? r.LaborRuleSetId,
				RuleSetVersion = set?.Version ?? 1,
				PackKey = set?.PackKey
			});
	}

	/// <summary>What the evaluator checks: rules, the member's existing work, the proposal, local time, opt-outs and the check point.</summary>
	public sealed class LaborRuleEvaluationInput
	{
		public List<LaborRuleEvaluationRule> Rules { get; set; } = new List<LaborRuleEvaluationRule>();

		/// <summary>The member's work already on the roster (UTC), the proposal's replaced day already removed.</summary>
		public List<LaborWorkInterval> Existing { get; set; } = new List<LaborWorkInterval>();

		public LaborWorkInterval Proposed { get; set; }

		public LaborRuleClock Clock { get; set; } = LaborRuleClock.Utc;

		/// <summary><see cref="LaborRuleKinds"/> values the member has a working-time opt-out for on the proposal's date.</summary>
		public ICollection<int> OptedOutKinds { get; set; } = new List<int>();

		/// <summary>The point being checked: only rules whose <see cref="LaborRule.AppliesAt"/> has one of these bits run.</summary>
		public LaborRulePoints Point { get; set; } = LaborRulePoints.All;
	}

	/// <summary>
	/// The labor rule evaluator (shifts plan §4.12, R11, R12): pure, generalizing the IBO work/rest rule (one shift over the policy's hours,
	/// <c>IncidentBackOfficePolicies.cs:88-99</c>, <c>IncidentDomainRules.cs:564-584</c>) to every free safety kind over a member's roster.
	/// It merges overlapping and adjacent work, measures each active rule with and without the proposal, and reports only findings the
	/// proposal causes or worsens: a violation the member already has that the proposal does not touch is never reported. Elapsed hours
	/// come from UTC instants (DST-correct); days and night time are department-local.
	/// </summary>
	public static class LaborRuleEvaluator
	{
		private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(30);

		/// <summary>The findings of one proposal (empty when nothing breaks or no rule applies at the point).</summary>
		public static List<LaborRuleFinding> Evaluate(LaborRuleEvaluationInput input)
		{
			var findings = new List<LaborRuleFinding>();
			var proposed = input?.Proposed;
			if (proposed == null || proposed.EndsOnUtc <= proposed.StartsOnUtc)
				return findings;

			var clock = input.Clock ?? LaborRuleClock.Utc;
			var optedOut = new HashSet<int>(input.OptedOutKinds ?? Array.Empty<int>());
			var existing = (input.Existing ?? new List<LaborWorkInterval>()).Where(i => i != null && i.EndsOnUtc > i.StartsOnUtc)
				.Select(i => (Utc(i.StartsOnUtc), Utc(i.EndsOnUtc))).ToList();
			var proposal = (Utc(proposed.StartsOnUtc), Utc(proposed.EndsOnUtc));

			foreach (var entry in (input.Rules ?? new List<LaborRuleEvaluationRule>()).Where(r => r?.Rule != null && r.Rule.IsActive))
			{
				var rule = entry.Rule;
				if (!LaborRuleParameters.IsKnownKind(rule.Kind) || ((LaborRulePoints)rule.AppliesAt & input.Point) == 0 || optedOut.Contains(rule.Kind))
					continue;

				var kind = (LaborRuleKinds)rule.Kind;
				var p = LaborRuleParameters.Parse(kind, rule.Parameters);
				if (p.Validate(kind) != LaborRuleParameterErrors.None)
					continue;

				Measure measure;
				switch (kind)
				{
					case LaborRuleKinds.MaxContinuousHours: measure = MaxContinuous(existing, proposal, p); break;
					case LaborRuleKinds.MinRestBetweenShifts: measure = MinRest(existing, proposal, p); break;
					case LaborRuleKinds.MaxShiftLength: measure = LongerThan(proposal, p.Hours.Value); break;
					case LaborRuleKinds.BreakAfterHours: measure = LongerThan(proposal, p.Hours.Value); break;
					case LaborRuleKinds.RollingWindowWorkRest: measure = WorkRest(existing, proposal, p); break;
					case LaborRuleKinds.MaxConsecutiveDays: measure = ConsecutiveDays(existing, proposal, p, clock); break;
					case LaborRuleKinds.MinDaysOffAfter: measure = DaysOffAfter(existing, proposal, p, clock); break;
					case LaborRuleKinds.WeeklyRest: measure = WeeklyRest(existing, proposal, p); break;
					case LaborRuleKinds.NightWorkAverage: measure = NightAverage(existing, proposal, p, clock); break;
					case LaborRuleKinds.RollingAverageHours: measure = RollingAverage(existing, proposal, p); break;
					default: measure = null; break;
				}

				if (measure == null)
					continue;

				findings.Add(new LaborRuleFinding
				{
					LaborRuleSetId = entry.LaborRuleSetId,
					RuleSetVersion = entry.RuleSetVersion,
					PackKey = entry.PackKey,
					LaborRuleId = rule.LaborRuleId,
					Kind = rule.Kind,
					Severity = SeverityOf(kind, rule.Severity),
					Measured = Math.Round(measure.Measured, 2),
					Limit = Math.Round(measure.Limit, 2),
					WindowStartUtc = measure.From,
					WindowEndUtc = measure.To
				});
			}

			return findings
				.OrderByDescending(f => Rank(f.Severity))
				.ThenBy(f => f.Kind)
				.ThenBy(f => f.LaborRuleSetId)
				.ToList();
		}

		/// <summary>The stored severity, except that a break rule only warns (breaks are not recorded, so it cannot know one was taken).</summary>
		public static int SeverityOf(LaborRuleKinds kind, int severity)
		{
			if (!Enum.IsDefined(typeof(LaborRuleSeverities), severity))
				return (int)LaborRuleSeverities.Warn;
			if (kind == LaborRuleKinds.BreakAfterHours && severity != (int)LaborRuleSeverities.Info)
				return (int)LaborRuleSeverities.Warn;
			return severity;
		}

		/// <summary>Block, then RequireReason, then Warn, then Info.</summary>
		public static int Rank(int severity)
		{
			switch ((LaborRuleSeverities)severity)
			{
				case LaborRuleSeverities.Block: return 3;
				case LaborRuleSeverities.RequireReason: return 2;
				case LaborRuleSeverities.Warn: return 1;
				default: return 0;
			}
		}

		/// <summary>The result of a list of findings: blocked by any Block, needs a reason for any Block or RequireReason.</summary>
		public static LaborRuleCheckResult ToResult(List<LaborRuleFinding> findings)
		{
			var list = findings ?? new List<LaborRuleFinding>();
			return new LaborRuleCheckResult
			{
				Findings = list,
				IsBlocked = list.Any(f => f.Severity == (int)LaborRuleSeverities.Block),
				NeedsReason = list.Any(f => f.Severity == (int)LaborRuleSeverities.Block || f.Severity == (int)LaborRuleSeverities.RequireReason)
			};
		}

		/// <summary>How many days back the roster must be read for these rules (the longest lookback, at most 17 weeks).</summary>
		public static int LookbackDays(IEnumerable<LaborRule> rules)
		{
			var days = 1;
			foreach (var rule in (rules ?? Enumerable.Empty<LaborRule>()).Where(r => r != null && r.IsActive && LaborRuleParameters.IsKnownKind(r.Kind)))
			{
				var kind = (LaborRuleKinds)rule.Kind;
				days = Math.Max(days, LaborRuleParameters.LookbackDays(kind, LaborRuleParameters.Parse(kind, rule.Parameters)));
			}
			return days;
		}

		/// <summary>Merges intervals that overlap or whose gap is at most <paramref name="joinGap"/>, sorted by start.</summary>
		public static List<(DateTime Start, DateTime End)> Merge(IEnumerable<(DateTime Start, DateTime End)> intervals, TimeSpan joinGap)
		{
			var merged = new List<(DateTime Start, DateTime End)>();
			foreach (var interval in (intervals ?? Enumerable.Empty<(DateTime, DateTime)>()).Where(i => i.Item2 > i.Item1).OrderBy(i => i.Item1).ThenBy(i => i.Item2))
			{
				if (merged.Count > 0 && interval.Item1 - merged[merged.Count - 1].End <= joinGap)
				{
					var last = merged[merged.Count - 1];
					merged[merged.Count - 1] = (last.Start, interval.Item2 > last.End ? interval.Item2 : last.End);
				}
				else
				{
					merged.Add((interval.Item1, interval.Item2));
				}
			}
			return merged;
		}

		/// <summary>
		/// The department-local dates that count as work days: the date each merged work period starts, and every later date whose local noon
		/// the period covers (a 48-hour tour counts two days; a 19:00–07:00 night counts one, the night it starts).
		/// </summary>
		public static SortedSet<DateTime> WorkDates(IEnumerable<(DateTime Start, DateTime End)> intervals, LaborRuleClock clock)
		{
			var dates = new SortedSet<DateTime>();
			clock = clock ?? LaborRuleClock.Utc;
			foreach (var period in Merge(intervals, TimeSpan.Zero))
				foreach (var date in DatesOf(period, clock))
					dates.Add(date);
			return dates;
		}

		#region Kinds

		private sealed class Measure
		{
			public decimal Measured { get; set; }
			public decimal Limit { get; set; }
			public DateTime? From { get; set; }
			public DateTime? To { get; set; }
		}

		private static Measure LongerThan((DateTime Start, DateTime End) proposal, decimal limitHours)
		{
			var hours = Hours(proposal.End - proposal.Start);
			return hours > limitHours ? new Measure { Measured = hours, Limit = limitHours, From = proposal.Start, To = proposal.End } : null;
		}

		/// <summary>The merged block holding the proposal (gaps up to the join gap joined) is longer than the limit and longer than without it.</summary>
		private static Measure MaxContinuous(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, LaborRuleParameters p)
		{
			var join = TimeSpan.FromMinutes(p.JoinGapMinutes ?? 0);
			var block = Merge(existing.Append(proposal), join).First(b => b.Start <= proposal.Start && b.End >= proposal.End);
			var with = block.End - block.Start;
			if (Hours(with) <= p.Hours.Value)
				return null;

			var without = Merge(existing, join).Where(b => b.Start < block.End && b.End > block.Start).Select(b => b.End - b.Start).DefaultIfEmpty(TimeSpan.Zero).Max();
			if (with - without <= Tolerance)
				return null;

			return new Measure { Measured = Hours(with), Limit = p.Hours.Value, From = block.Start, To = block.End };
		}

		/// <summary>A rest next to the proposal's work period is shorter than the minimum and did not exist without the proposal.</summary>
		private static Measure MinRest(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, LaborRuleParameters p)
		{
			var join = TimeSpan.FromMinutes(p.JoinGapMinutes ?? 0);
			var periods = Merge(existing.Append(proposal), join);
			var index = periods.FindIndex(b => b.Start <= proposal.Start && b.End >= proposal.End);
			var before = Gaps(Merge(existing, join));

			var candidates = new List<(DateTime Start, DateTime End)>();
			if (index > 0)
				candidates.Add((periods[index - 1].End, periods[index].Start));
			if (index >= 0 && index < periods.Count - 1)
				candidates.Add((periods[index].End, periods[index + 1].Start));

			var limit = TimeSpan.FromMinutes((double)(p.Hours.Value * 60m));
			var worst = candidates.Where(g => limit - (g.End - g.Start) > Tolerance && !before.Contains(g)).OrderBy(g => g.End - g.Start).FirstOrDefault();
			if (worst.End <= worst.Start)
				return null;

			return new Measure { Measured = Hours(worst.End - worst.Start), Limit = p.Hours.Value, From = worst.Start, To = worst.End };
		}

		/// <summary>
		/// NWCG 2:1: in any rolling window (24 h) touching the proposal, work may not exceed window × ratio / (1 + ratio) (16 h of 24). Reports
		/// the window with the most work where the proposal pushes it over.
		/// </summary>
		private static Measure WorkRest(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, LaborRuleParameters p)
		{
			var window = TimeSpan.FromMinutes((double)(p.WindowHours.Value * 60m));
			var allowedHours = p.WindowHours.Value * p.Ratio.Value / (1m + p.Ratio.Value);
			var best = WorstWindow(existing, proposal, window, (with, without) => Hours(with) > allowedHours && with - without > Tolerance);
			if (best == null)
				return null;
			return new Measure { Measured = Hours(best.Value.With), Limit = allowedHours, From = best.Value.Start, To = best.Value.Start + window };
		}

		/// <summary>EU WTD art. 6 / UK WTR reg. 4: the average weekly hours over any rolling reference period touching the proposal.</summary>
		private static Measure RollingAverage(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, LaborRuleParameters p)
		{
			var weeks = p.ReferenceWeeks.Value;
			var window = TimeSpan.FromDays(7 * weeks);
			var best = WorstWindow(existing, proposal, window, (with, without) => Hours(with) / weeks > p.Hours.Value && with - without > Tolerance);
			if (best == null)
				return null;
			return new Measure { Measured = Hours(best.Value.With) / weeks, Limit = p.Hours.Value, From = best.Value.Start, To = best.Value.Start + window };
		}

		/// <summary>
		/// EU WTD art. 8 / UK WTR reg. 6: when the proposal is night work (at least MinNightHours of department-local night time), the
		/// member's hours averaged per 24 h over any rolling reference period touching it. Every day of the period is a divisor (the
		/// regulations allow leaving weekly rest days out, which would be stricter).
		/// </summary>
		private static Measure NightAverage(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, LaborRuleParameters p, LaborRuleClock clock)
		{
			if (NightHours(proposal, p.NightStartMinute.Value, p.NightEndMinute.Value, clock) < p.MinNightHours.Value)
				return null;

			var days = 7 * p.ReferenceWeeks.Value;
			var window = TimeSpan.FromDays(days);
			var best = WorstWindow(existing, proposal, window, (with, without) => Hours(with) / days > p.Hours.Value && with - without > Tolerance);
			if (best == null)
				return null;
			return new Measure { Measured = Hours(best.Value.With) / days, Limit = p.Hours.Value, From = best.Value.Start, To = best.Value.Start + window };
		}

		/// <summary>The run of consecutive local work days holding the proposal is longer than the limit and longer than without it.</summary>
		private static Measure ConsecutiveDays(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, LaborRuleParameters p, LaborRuleClock clock)
		{
			var with = WorkDates(existing.Append(proposal), clock);
			var without = WorkDates(existing, clock);
			var proposalDates = DatesOf(proposal, clock).ToList();

			Measure worst = null;
			foreach (var run in Runs(with).Where(r => proposalDates.Any(d => d >= r.First && d <= r.Last)))
			{
				var length = (int)(run.Last - run.First).TotalDays + 1;
				if (length <= p.Days.Value)
					continue;
				var longestBefore = Runs(without).Where(r => r.First <= run.Last && r.Last >= run.First).Select(r => (int)(r.Last - r.First).TotalDays + 1).DefaultIfEmpty(0).Max();
				if (length <= longestBefore)
					continue;
				if (worst == null || length > worst.Measured)
					worst = new Measure { Measured = length, Limit = p.Days.Value, From = clock.ToUtc(run.First), To = clock.ToUtc(run.Last.AddDays(1)) };
			}
			return worst;
		}

		/// <summary>
		/// NWCG: after N consecutive work days, at least M consecutive days off. A run longer than N, or a run of N followed by fewer than M
		/// days off before the next work day, is a violation; reported when the proposal created it (it was not there without the proposal).
		/// </summary>
		private static Measure DaysOffAfter(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, LaborRuleParameters p, LaborRuleClock clock)
		{
			var withDates = WorkDates(existing.Append(proposal), clock);
			var withoutViolations = new HashSet<(DateTime, DateTime, DateTime?)>(DaysOffViolations(Runs(WorkDates(existing, clock)), p).Select(v => v.Key));
			var proposalDates = DatesOf(proposal, clock).ToList();
			var runs = Runs(withDates);

			Measure worst = null;
			for (var i = 0; i < runs.Count; i++)
			{
				// The proposal's own run, and the run before it (the proposal may have shortened the days off after it).
				var touches = proposalDates.Any(d => d >= runs[i].First && d <= runs[i].Last) ||
				              (i + 1 < runs.Count && proposalDates.Any(d => d >= runs[i + 1].First && d <= runs[i + 1].Last));
				if (!touches)
					continue;

				foreach (var violation in DaysOffViolations(runs.Skip(i).Take(2).ToList(), p).Where(v => v.Key.Item1 == runs[i].First))
				{
					if (withoutViolations.Contains(violation.Key))
						continue;
					if (worst == null || violation.DaysOff < worst.Measured)
						worst = new Measure { Measured = violation.DaysOff, Limit = p.DaysOff.Value, From = clock.ToUtc(violation.From), To = clock.ToUtc(violation.To) };
				}
			}
			return worst;
		}

		/// <summary>
		/// EU WTD art. 5 / UK WTR reg. 11: every rolling window (7 days) touching the proposal holds one uninterrupted rest of at least the
		/// rest hours. Reported when some window has none with the proposal but had one without it.
		/// </summary>
		private static Measure WeeklyRest(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, LaborRuleParameters p)
		{
			var window = TimeSpan.FromDays(p.WindowDays.Value);
			var rest = TimeSpan.FromMinutes((double)(p.Hours.Value * 60m));
			var from = proposal.Start - window;
			var to = proposal.End;

			var uncoveredWith = Uncovered(Merge(existing.Append(proposal), TimeSpan.Zero), rest, window, from, to);
			var uncoveredWithout = Uncovered(Merge(existing, TimeSpan.Zero), rest, window, from, to);
			var fresh = Subtract(uncoveredWith, uncoveredWithout).Where(r => r.End - r.Start > Tolerance).ToList();
			if (fresh.Count == 0)
				return null;

			var start = fresh[0].Start + TimeSpan.FromTicks((fresh[0].End - fresh[0].Start).Ticks / 2);
			var longest = LongestRest(Merge(existing.Append(proposal), TimeSpan.Zero), start, start + window);
			return new Measure { Measured = Hours(longest), Limit = p.Hours.Value, From = start, To = start + window };
		}

		#endregion Kinds

		#region Helpers

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		private static decimal Hours(TimeSpan span) => span <= TimeSpan.Zero ? 0m : Math.Round((decimal)span.TotalMinutes / 60m, 2);

		private static HashSet<(DateTime, DateTime)> Gaps(List<(DateTime Start, DateTime End)> periods)
		{
			var gaps = new HashSet<(DateTime, DateTime)>();
			for (var i = 0; i + 1 < periods.Count; i++)
				gaps.Add((periods[i].End, periods[i + 1].Start));
			return gaps;
		}

		private static TimeSpan WorkIn(List<(DateTime Start, DateTime End)> merged, DateTime from, DateTime to)
		{
			var total = TimeSpan.Zero;
			foreach (var period in merged)
			{
				var start = period.Start > from ? period.Start : from;
				var end = period.End < to ? period.End : to;
				if (end > start)
					total += end - start;
			}
			return total;
		}

		/// <summary>
		/// The rolling window of the given length touching the proposal with the most work, among those the predicate (work with, work without)
		/// flags. The most work in a sliding window is reached with the window starting at a period's start or ending at a period's end.
		/// </summary>
		private static (DateTime Start, TimeSpan With)? WorstWindow(List<(DateTime, DateTime)> existing, (DateTime Start, DateTime End) proposal, TimeSpan window,
			Func<TimeSpan, TimeSpan, bool> violates)
		{
			var with = Merge(existing.Append(proposal), TimeSpan.Zero);
			var without = Merge(existing, TimeSpan.Zero);
			var lowest = proposal.Start - window;
			var highest = proposal.End;

			var starts = new SortedSet<DateTime> { lowest, highest, proposal.Start, proposal.End - window };
			foreach (var period in with)
			{
				starts.Add(period.Start);
				starts.Add(period.End - window);
			}

			(DateTime Start, TimeSpan With)? best = null;
			foreach (var start in starts.Where(s => s >= lowest && s <= highest))
			{
				var workWith = WorkIn(with, start, start + window);
				var workWithout = WorkIn(without, start, start + window);
				if (!violates(workWith, workWithout))
					continue;
				if (best == null || workWith > best.Value.With)
					best = (start, workWith);
			}
			return best;
		}

		/// <summary>Hours of department-local night time [start minute, end minute) inside the interval (DST-aware: each night converted on its own date).</summary>
		public static decimal NightHours((DateTime Start, DateTime End) interval, int nightStartMinute, int nightEndMinute, LaborRuleClock clock)
		{
			clock = clock ?? LaborRuleClock.Utc;
			var total = TimeSpan.Zero;
			var firstDate = clock.LocalDate(interval.Start).AddDays(-1);
			var lastDate = clock.LocalDate(interval.End);
			for (var date = firstDate; date <= lastDate; date = date.AddDays(1))
			{
				var localStart = date.AddMinutes(nightStartMinute);
				var localEnd = (nightEndMinute > nightStartMinute ? date : date.AddDays(1)).AddMinutes(nightEndMinute);
				var start = clock.ToUtc(localStart);
				var end = clock.ToUtc(localEnd);
				var from = start > interval.Start ? start : interval.Start;
				var to = end < interval.End ? end : interval.End;
				if (to > from)
					total += to - from;
			}
			return Hours(total);
		}

		private static IEnumerable<DateTime> DatesOf((DateTime Start, DateTime End) period, LaborRuleClock clock)
		{
			var first = clock.LocalDate(period.Start);
			yield return first;
			var last = clock.LocalDate(period.End);
			for (var date = first.AddDays(1); date <= last; date = date.AddDays(1))
			{
				var noon = clock.ToUtc(date.AddHours(12));
				if (noon >= period.Start && noon < period.End)
					yield return date;
			}
		}

		private static List<(DateTime First, DateTime Last)> Runs(SortedSet<DateTime> dates)
		{
			var runs = new List<(DateTime First, DateTime Last)>();
			foreach (var date in dates)
			{
				if (runs.Count > 0 && (date - runs[runs.Count - 1].Last).TotalDays <= 1)
					runs[runs.Count - 1] = (runs[runs.Count - 1].First, date);
				else
					runs.Add((date, date));
			}
			return runs;
		}

		private sealed class DaysOffViolation
		{
			/// <summary>(run first date, run last date, next run first date or null).</summary>
			public (DateTime, DateTime, DateTime?) Key { get; set; }
			public int DaysOff { get; set; }
			public DateTime From { get; set; }
			public DateTime To { get; set; }
		}

		private static IEnumerable<DaysOffViolation> DaysOffViolations(List<(DateTime First, DateTime Last)> runs, LaborRuleParameters p)
		{
			for (var i = 0; i < runs.Count; i++)
			{
				var run = runs[i];
				var length = (int)(run.Last - run.First).TotalDays + 1;
				DateTime? next = i + 1 < runs.Count ? runs[i + 1].First : (DateTime?)null;
				if (length > p.Days.Value)
				{
					// Worked past day N without a day off.
					var due = run.First.AddDays(p.Days.Value);
					yield return new DaysOffViolation { Key = (run.First, run.Last, next), DaysOff = 0, From = due, To = run.Last.AddDays(1) };
				}
				else if (length == p.Days.Value && next.HasValue)
				{
					var off = (int)(next.Value - run.Last).TotalDays - 1;
					if (off < p.DaysOff.Value)
						yield return new DaysOffViolation { Key = (run.First, run.Last, next), DaysOff = off, From = run.Last.AddDays(1), To = next.Value.AddDays(1) };
				}
			}
		}

		/// <summary>
		/// The window starts in [from, to] whose window of the given length holds no uninterrupted rest of at least <paramref name="rest"/>. A rest
		/// gap (a, b) covers window starts [a + rest − window, b − rest]; time before the first and after the last period counts as rest.
		/// </summary>
		private static List<(DateTime Start, DateTime End)> Uncovered(List<(DateTime Start, DateTime End)> periods, TimeSpan rest, TimeSpan window, DateTime from, DateTime to)
		{
			var covered = new List<(DateTime Start, DateTime End)>();
			var gaps = new List<(DateTime Start, DateTime End)>();
			var previousEnd = DateTime.MinValue;
			foreach (var period in periods)
			{
				gaps.Add((previousEnd, period.Start));
				previousEnd = period.End;
			}
			gaps.Add((previousEnd, DateTime.MaxValue));

			foreach (var gap in gaps)
			{
				if (gap.End - gap.Start < rest)
					continue;
				var start = gap.Start == DateTime.MinValue ? DateTime.MinValue : gap.Start + rest - window;
				var end = gap.End == DateTime.MaxValue ? DateTime.MaxValue : gap.End - rest;
				if (end >= start)
					covered.Add((start, end));
			}

			return Subtract(new List<(DateTime, DateTime)> { (from, to) }, Merge(covered, TimeSpan.Zero));
		}

		/// <summary>The parts of <paramref name="ranges"/> not inside any of <paramref name="remove"/>.</summary>
		private static List<(DateTime Start, DateTime End)> Subtract(List<(DateTime Start, DateTime End)> ranges, List<(DateTime Start, DateTime End)> remove)
		{
			var result = new List<(DateTime Start, DateTime End)>();
			var cuts = Merge(remove, TimeSpan.Zero);
			foreach (var range in ranges)
			{
				var pieces = new List<(DateTime Start, DateTime End)> { range };
				foreach (var cut in cuts)
				{
					var next = new List<(DateTime Start, DateTime End)>();
					foreach (var piece in pieces)
					{
						if (cut.End <= piece.Start || cut.Start >= piece.End)
						{
							next.Add(piece);
							continue;
						}
						if (cut.Start > piece.Start)
							next.Add((piece.Start, cut.Start));
						if (cut.End < piece.End)
							next.Add((cut.End, piece.End));
					}
					pieces = next;
				}
				result.AddRange(pieces.Where(p => p.End > p.Start));
			}
			return result.OrderBy(r => r.Start).ToList();
		}

		private static TimeSpan LongestRest(List<(DateTime Start, DateTime End)> periods, DateTime from, DateTime to)
		{
			var longest = TimeSpan.Zero;
			var cursor = from;
			foreach (var period in periods.Where(p => p.End > from && p.Start < to))
			{
				if (period.Start > cursor && period.Start - cursor > longest)
					longest = period.Start - cursor;
				if (period.End > cursor)
					cursor = period.End;
			}
			if (to > cursor && to - cursor > longest)
				longest = to - cursor;
			return longest;
		}

		#endregion Helpers
	}
}
