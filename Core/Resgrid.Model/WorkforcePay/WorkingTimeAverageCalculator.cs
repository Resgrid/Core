using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>How a timecard line counts toward working time.</summary>
	public enum WorkingTimeLineKinds
	{
		/// <summary>Time worked (rostered, punched, callback, holdover, training, a traded shift worked for someone else).</summary>
		Worked = 0,
		/// <summary>Leave or a holiday not worked: shown, never working time.</summary>
		Leave = 1,
		/// <summary>Not time at all, or not this member's time on duty (payouts, stipends, premiums, a shift traded away, excluded lines).</summary>
		NotCounted = 2
	}

	/// <summary>One line's hours on a department-local date.</summary>
	public sealed class WorkingTimeLine
	{
		public DateTime Date { get; set; }
		public decimal Hours { get; set; }
		public WorkingTimeLineKinds Kind { get; set; }
	}

	/// <summary>One member's working time over a reference period (<see cref="WorkingTimeAverageCalculator.Calculate"/>).</summary>
	public sealed class WorkingTimeAverage
	{
		public DateTime StartDate { get; set; }
		public DateTime EndDate { get; set; }
		public int Weeks { get; set; }
		public decimal WeeklyLimit { get; set; }
		public decimal WorkedHours { get; set; }
		public decimal LeaveHours { get; set; }
		public decimal AverageWeeklyHours { get; set; }
		public decimal HighestWeekHours { get; set; }
		public int DaysCovered { get; set; }
		public bool OverLimit { get; set; }
		/// <summary>Hours worked in each week of the period, oldest first (the last week ends on the end date).</summary>
		public IReadOnlyList<decimal> WeeklyHours { get; set; } = Array.Empty<decimal>();
	}

	/// <summary>
	/// The average weekly working time over a reference period (EU Working Time Directive art. 6 and 16, UK Working Time Regulations reg. 4), as
	/// the rolling-average check (pay rule 106) computes it on a timecard: the hours worked on the dates from <c>end - weeks × 7 + 1</c> to the end
	/// date, divided by the number of weeks. Pure and date based: hours are the stored line hours, so a daylight-saving change never moves a
	/// figure. A calculation for the department to confirm, not a legal determination: the limit, the reference period, how leave and sick days
	/// extend it and who has opted out are the department's to confirm with its jurisdiction.
	/// </summary>
	public static class WorkingTimeAverageCalculator
	{
		/// <summary>The EU and UK reference period most departments start from (17 weeks); a suggestion, not legal advice.</summary>
		public const int DefaultWeeks = 17;
		/// <summary>The EU and UK weekly limit most departments start from (48 hours); a suggestion, not legal advice.</summary>
		public const decimal DefaultWeeklyLimit = 48m;
		public const int MinWeeks = 1;
		public const int MaxWeeks = 52;
		public const decimal MaxWeeklyLimit = 168m;

		/// <summary>The first day of a reference period of <paramref name="weeks"/> weeks ending on <paramref name="endDate"/> (inclusive).</summary>
		public static DateTime StartOf(DateTime endDate, int weeks) => endDate.Date.AddDays(-(weeks * 7) + 1);

		public static bool IsValid(int weeks, decimal weeklyLimit) => weeks >= MinWeeks && weeks <= MaxWeeks && weeklyLimit > 0m && weeklyLimit <= MaxWeeklyLimit;

		/// <summary>
		/// How a timecard input line counts: excluded lines, payouts and a shift traded away (the scheduled member's credit) are not this member's
		/// time on duty; a traded shift worked for someone else is, whoever is paid for it. Time off and leave or holiday pay codes are leave.
		/// Premiums, stipends, per-call and comp-earned codes and flat-per-unit codes carry no time. Otherwise a line with no pay code, a regular
		/// code or a code that counts as hours worked is worked time, and an unknown pay code is counted (the pay engine flags it on the card).
		/// </summary>
		public static WorkingTimeLineKinds Classify(WorkforceTimeEntry entry, IReadOnlyDictionary<string, WorkforcePayCode> codes)
		{
			if (entry == null || entry.IsExcluded || entry.Hours <= 0m) return WorkingTimeLineKinds.NotCounted;
			var source = (TimeEntrySources)entry.Source;
			switch (source)
			{
				case TimeEntrySources.TradeCredit:
				case TimeEntrySources.Payout:
				case TimeEntrySources.Stipend:
					return WorkingTimeLineKinds.NotCounted;
				case TimeEntrySources.TimeOff:
					return WorkingTimeLineKinds.Leave;
				case TimeEntrySources.TradeWorked:
					return WorkingTimeLineKinds.Worked;
			}
			if (string.IsNullOrWhiteSpace(entry.PayCodeId) || codes == null || !codes.TryGetValue(entry.PayCodeId, out var code) || code == null)
				return WorkingTimeLineKinds.Worked;
			var category = (PayCodeCategories)code.Category;
			switch (category)
			{
				case PayCodeCategories.Leave:
				case PayCodeCategories.Holiday:
					return WorkingTimeLineKinds.Leave;
				case PayCodeCategories.Premium:
				case PayCodeCategories.HolidayPremium:
				case PayCodeCategories.Stipend:
				case PayCodeCategories.PerCall:
				case PayCodeCategories.CompEarned:
					return WorkingTimeLineKinds.NotCounted;
			}
			if (code.Basis == (int)PayCodeBases.FlatPerUnit) return WorkingTimeLineKinds.NotCounted;
			return category == PayCodeCategories.Regular || code.CountsAsHoursWorked ? WorkingTimeLineKinds.Worked : WorkingTimeLineKinds.NotCounted;
		}

		/// <summary>
		/// One member's working time over the <paramref name="weeks"/> weeks ending on <paramref name="endDate"/>: worked hours (lines outside the
		/// period ignored), leave hours (shown, not counted), the average per week over the whole period (days without a timecard count as no
		/// hours), the highest week, and the days inside one of <paramref name="covered"/> (the member's timecard periods). Over the limit when the
		/// worked hours exceed limit × weeks (compared before rounding).
		/// </summary>
		public static WorkingTimeAverage Calculate(IEnumerable<WorkingTimeLine> lines, IEnumerable<(DateTime Start, DateTime End)> covered, DateTime endDate, int weeks,
			decimal weeklyLimit)
		{
			if (!IsValid(weeks, weeklyLimit)) throw new ArgumentOutOfRangeException(nameof(weeks), "The reference period is 1 to 52 weeks and the limit above 0 and at most 168 hours.");
			var end = endDate.Date;
			var start = StartOf(end, weeks);
			var weekly = new decimal[weeks];
			decimal worked = 0m, leave = 0m;
			foreach (var line in lines ?? Enumerable.Empty<WorkingTimeLine>())
			{
				if (line == null || line.Hours <= 0m) continue;
				var date = line.Date.Date;
				if (date < start || date > end) continue;
				if (line.Kind == WorkingTimeLineKinds.Leave) { leave += line.Hours; continue; }
				if (line.Kind != WorkingTimeLineKinds.Worked) continue;
				worked += line.Hours;
				weekly[(date - start).Days / 7] += line.Hours;
			}

			var days = new HashSet<DateTime>();
			foreach (var (periodStart, periodEnd) in covered ?? Enumerable.Empty<(DateTime, DateTime)>())
			{
				var from = periodStart.Date < start ? start : periodStart.Date;
				var to = periodEnd.Date > end ? end : periodEnd.Date;
				for (var day = from; day <= to; day = day.AddDays(1)) days.Add(day);
			}

			return new WorkingTimeAverage
			{
				StartDate = start, EndDate = end, Weeks = weeks, WeeklyLimit = weeklyLimit, WorkedHours = Round(worked), LeaveHours = Round(leave),
				AverageWeeklyHours = Round(worked / weeks), HighestWeekHours = Round(weekly.Max()), DaysCovered = days.Count,
				OverLimit = worked > weeklyLimit * weeks, WeeklyHours = weekly.Select(Round).ToArray()
			};
		}

		/// <summary>Whether a member's working-time opt-out (<see cref="LaborRuleKinds.RollingAverageHours"/>) was in force over [start, end]: a
		/// signed opt-out applies from its signing date and stops on its withdrawal date (the SM4 rule).</summary>
		public static WorkingTimeOptOutStates OptOutState(IEnumerable<LaborRuleOptOut> optOuts, string userId, DateTime start, DateTime end)
		{
			if (string.IsNullOrWhiteSpace(userId)) return WorkingTimeOptOutStates.None;
			var mine = (optOuts ?? Enumerable.Empty<LaborRuleOptOut>())
				.Where(o => o != null && o.Kind == (int)LaborRuleKinds.RollingAverageHours && string.Equals(o.UserId, userId, StringComparison.OrdinalIgnoreCase)).ToList();
			if (mine.Any(o => o.SignedOn.Date <= start.Date && (o.WithdrawnOn == null || o.WithdrawnOn.Value.Date > end.Date))) return WorkingTimeOptOutStates.WholePeriod;
			if (mine.Any(o => o.SignedOn.Date <= end.Date && (o.WithdrawnOn == null || o.WithdrawnOn.Value.Date > start.Date))) return WorkingTimeOptOutStates.PartOfPeriod;
			return WorkingTimeOptOutStates.None;
		}

		/// <summary>Marks each row's opt-out over the report's period (the SM4 opt-outs are read by the caller) and shows the opted-out column.</summary>
		public static void ApplyOptOuts(WorkforceWorkingTimeAverageReport report, IEnumerable<LaborRuleOptOut> optOuts)
		{
			if (report == null) return;
			var list = (optOuts ?? Enumerable.Empty<LaborRuleOptOut>()).ToList();
			foreach (var row in report.Rows ?? new List<WorkforceWorkingTimeAverageRow>())
				row.OptOut = OptOutState(list, row.UserId, report.StartDate, report.EndDate);
			report.OptOutsChecked = true;
		}

		private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
	}
}
