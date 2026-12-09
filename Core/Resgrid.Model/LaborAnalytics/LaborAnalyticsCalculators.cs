using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Model.LaborAnalytics
{
	/// <summary>One priced pay line of a timecard, as labor analytics reads it. <see cref="Amount"/> is the estimated labor cost, hours (or units)
	/// × the line's rate (base × multiplier), never pay (shifts plan §8 "Hours and rate only"); null unless the reader may see pay.</summary>
	public sealed class LaborFact
	{
		public string UserId { get; set; }
		public string TimecardId { get; set; }
		public string EntryId { get; set; }
		public DateTime Date { get; set; }
		/// <summary><see cref="PayLineKinds"/>.</summary>
		public int Kind { get; set; }
		/// <summary><see cref="PayCodeCategories"/>.</summary>
		public int Category { get; set; }
		public string PayCodeId { get; set; }
		public decimal Hours { get; set; }
		public decimal? Amount { get; set; }
		/// <summary>The SM3 shift day the entry was worked on, when the entry came from the roster.</summary>
		public string ShiftDayId { get; set; }
	}

	public sealed class LaborSpendRow
	{
		public string Key { get; set; }
		public string Label { get; set; }
		public decimal OvertimeHours { get; set; }
		public decimal DoubleTimeHours { get; set; }
		public decimal CompHours { get; set; }
		public decimal TotalHours => OvertimeHours + DoubleTimeHours + CompHours;
		/// <summary>Null when the reader may not see pay.</summary>
		public decimal? Amount { get; set; }
		public int Members { get; set; }
		public int Lines { get; set; }
	}

	/// <summary>A dimension value of a fact (key and label).</summary>
	public delegate (string Key, string Label) LaborDimensionResolver(LaborFact fact);

	/// <summary>Overtime spend grouped by a dimension (pure).</summary>
	public static class OvertimeSpendCalculator
	{
		/// <summary>Overtime, double time and comp time earned in place of overtime pay.</summary>
		public static bool IsOvertime(int kind) => kind == (int)PayLineKinds.Overtime || kind == (int)PayLineKinds.DoubleTime || kind == (int)PayLineKinds.Comp;

		public static List<LaborSpendRow> Aggregate(IEnumerable<LaborFact> facts, LaborDimensionResolver dimension, bool includeMoney)
		{
			if (dimension == null) throw new ArgumentNullException(nameof(dimension));
			var rows = new Dictionary<string, (LaborSpendRow Row, HashSet<string> Members)>(StringComparer.Ordinal);
			foreach (var fact in (facts ?? Enumerable.Empty<LaborFact>()).Where(f => f != null && IsOvertime(f.Kind)))
			{
				var (key, label) = dimension(fact);
				key ??= string.Empty;
				if (!rows.TryGetValue(key, out var entry))
				{
					entry = (new LaborSpendRow { Key = key, Label = label ?? key, Amount = includeMoney ? 0m : (decimal?)null }, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
					rows[key] = entry;
				}
				var row = entry.Row;
				if (fact.Kind == (int)PayLineKinds.DoubleTime) row.DoubleTimeHours += fact.Hours;
				else if (fact.Kind == (int)PayLineKinds.Comp) row.CompHours += fact.Hours;
				else row.OvertimeHours += fact.Hours;
				if (includeMoney) row.Amount = (row.Amount ?? 0m) + (fact.Amount ?? 0m);
				row.Lines++;
				if (!string.IsNullOrEmpty(fact.UserId)) entry.Members.Add(fact.UserId);
			}
			foreach (var entry in rows.Values)
			{
				entry.Row.Members = entry.Members.Count;
				entry.Row.OvertimeHours = Math.Round(entry.Row.OvertimeHours, 2);
				entry.Row.DoubleTimeHours = Math.Round(entry.Row.DoubleTimeHours, 2);
				entry.Row.CompHours = Math.Round(entry.Row.CompHours, 2);
				if (entry.Row.Amount.HasValue) entry.Row.Amount = Math.Round(entry.Row.Amount.Value, 2);
			}
			return rows.Values.Select(e => e.Row).OrderByDescending(r => r.Amount ?? 0m).ThenByDescending(r => r.TotalHours).ThenBy(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList();
		}
	}

	public sealed class OvertimeForecastMonth
	{
		public DateTime Month { get; set; }
		public decimal ActualHours { get; set; }
		public decimal? ActualAmount { get; set; }
		public decimal ProjectedHours { get; set; }
		public decimal? ProjectedAmount { get; set; }
	}

	public sealed class OvertimeForecastResult
	{
		public DateTime PeriodStart { get; set; }
		public DateTime PeriodEnd { get; set; }
		public DateTime AsOf { get; set; }
		public int ElapsedDays { get; set; }
		public int TotalDays { get; set; }
		public decimal SpentHours { get; set; }
		public decimal? SpentAmount { get; set; }
		/// <summary>Spent plus the run rate (spent ÷ elapsed days) over the days left.</summary>
		public decimal ProjectedHours { get; set; }
		public decimal? ProjectedAmount { get; set; }
		public decimal? BudgetAmount { get; set; }
		public decimal? BudgetHours { get; set; }
		/// <summary>Projected ÷ budget × 100 (money when the reader may see pay and the budget has an amount, else hours).</summary>
		public decimal? ProjectedPercentOfBudget { get; set; }
		/// <summary>Budget − projected (negative = over budget).</summary>
		public decimal? ProjectedVariance { get; set; }
		public bool ProjectedOverBudget { get; set; }
		public List<OvertimeForecastMonth> Months { get; set; } = new List<OvertimeForecastMonth>();
	}

	/// <summary>Overtime forecast against a budget: a straight-line run rate from the period's own spend (pure, transparent arithmetic).</summary>
	public static class OvertimeForecaster
	{
		public static OvertimeForecastResult Forecast(IEnumerable<LaborFact> facts, DateTime periodStart, DateTime periodEnd, DateTime asOfLocal,
			LaborBudgetContent budget, bool includeMoney)
		{
			var start = periodStart.Date;
			var end = periodEnd.Date < start ? start : periodEnd.Date;
			var asOf = asOfLocal.Date < start ? start.AddDays(-1) : (asOfLocal.Date > end ? end : asOfLocal.Date);
			var total = (end - start).Days + 1;
			var elapsed = Math.Max(0, (asOf - start).Days + 1);
			var inPeriod = (facts ?? Enumerable.Empty<LaborFact>())
				.Where(f => f != null && OvertimeSpendCalculator.IsOvertime(f.Kind) && f.Date.Date >= start && f.Date.Date <= asOf).ToList();

			var result = new OvertimeForecastResult
			{
				PeriodStart = start, PeriodEnd = end, AsOf = asOf, ElapsedDays = elapsed, TotalDays = total,
				SpentHours = Math.Round(inPeriod.Sum(f => f.Hours), 2),
				SpentAmount = includeMoney ? Math.Round(inPeriod.Sum(f => f.Amount ?? 0m), 2) : (decimal?)null,
				BudgetAmount = includeMoney ? budget?.OvertimeAmount : null,
				BudgetHours = budget?.OvertimeHours
			};
			var remaining = total - elapsed;
			decimal Project(decimal spent) => elapsed > 0 ? Math.Round(spent + spent / elapsed * remaining, 2) : 0m;
			result.ProjectedHours = Project(result.SpentHours);
			result.ProjectedAmount = result.SpentAmount.HasValue ? Project(result.SpentAmount.Value) : (decimal?)null;

			if (result.BudgetAmount.HasValue && result.BudgetAmount.Value > 0 && result.ProjectedAmount.HasValue)
			{
				result.ProjectedPercentOfBudget = Math.Round(result.ProjectedAmount.Value * 100m / result.BudgetAmount.Value, 1);
				result.ProjectedVariance = Math.Round(result.BudgetAmount.Value - result.ProjectedAmount.Value, 2);
			}
			else if (result.BudgetHours.HasValue && result.BudgetHours.Value > 0)
			{
				result.ProjectedPercentOfBudget = Math.Round(result.ProjectedHours * 100m / result.BudgetHours.Value, 1);
				result.ProjectedVariance = Math.Round(result.BudgetHours.Value - result.ProjectedHours, 2);
			}
			result.ProjectedOverBudget = result.ProjectedVariance.HasValue && result.ProjectedVariance.Value < 0;

			var dailyHours = elapsed > 0 ? result.SpentHours / elapsed : 0m;
			var dailyAmount = elapsed > 0 && result.SpentAmount.HasValue ? result.SpentAmount.Value / elapsed : 0m;
			for (var month = new DateTime(start.Year, start.Month, 1); month <= end; month = month.AddMonths(1))
			{
				var monthStart = month < start ? start : month;
				var monthEnd = month.AddMonths(1).AddDays(-1) > end ? end : month.AddMonths(1).AddDays(-1);
				var actual = inPeriod.Where(f => f.Date.Date >= monthStart && f.Date.Date <= monthEnd).ToList();
				var futureDays = Math.Max(0, (monthEnd - (asOf >= monthStart ? asOf.AddDays(1) : monthStart)).Days + 1);
				if (asOf >= monthEnd) futureDays = 0;
				var row = new OvertimeForecastMonth
				{
					Month = month,
					ActualHours = Math.Round(actual.Sum(f => f.Hours), 2),
					ActualAmount = includeMoney ? Math.Round(actual.Sum(f => f.Amount ?? 0m), 2) : (decimal?)null
				};
				row.ProjectedHours = Math.Round(row.ActualHours + dailyHours * futureDays, 2);
				row.ProjectedAmount = includeMoney ? Math.Round((row.ActualAmount ?? 0m) + dailyAmount * futureDays, 2) : (decimal?)null;
				result.Months.Add(row);
			}
			return result;
		}
	}

	public sealed class LeaveLiabilityInput
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public string BankId { get; set; }
		public string BankName { get; set; }
		public decimal BalanceHours { get; set; }
		/// <summary>Null when no rate is known for the member.</summary>
		public decimal? HourlyRate { get; set; }
		/// <summary><see cref="LeaveRateSources"/>.</summary>
		public string RateSource { get; set; }
	}

	public static class LeaveRateSources
	{
		public const string BusinessOps = "business-ops";
		public const string WorkforcePro = "workforce-pro";
	}

	public sealed class LeaveLiabilityRow
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public string BankId { get; set; }
		public string BankName { get; set; }
		public decimal BalanceHours { get; set; }
		public decimal? HourlyRate { get; set; }
		public string RateSource { get; set; }
		/// <summary>Positive balance × rate (a negative balance is owed to the department, not a liability).</summary>
		public decimal? Amount { get; set; }
	}

	public sealed class LeaveLiabilityBankTotal
	{
		public string BankId { get; set; }
		public string BankName { get; set; }
		public decimal BalanceHours { get; set; }
		public decimal Amount { get; set; }
		public int MembersWithoutRate { get; set; }
	}

	public sealed class LeaveLiabilityResult
	{
		public List<LeaveLiabilityRow> Rows { get; set; } = new List<LeaveLiabilityRow>();
		public List<LeaveLiabilityBankTotal> Banks { get; set; } = new List<LeaveLiabilityBankTotal>();
		public decimal TotalHours { get; set; }
		public decimal TotalAmount { get; set; }
		public int MembersWithoutRate { get; set; }
	}

	/// <summary>Leave liability: accrued balances × hourly rate (pure).</summary>
	public static class LeaveLiabilityCalculator
	{
		public static LeaveLiabilityResult Calculate(IEnumerable<LeaveLiabilityInput> inputs)
		{
			var result = new LeaveLiabilityResult();
			foreach (var input in (inputs ?? Enumerable.Empty<LeaveLiabilityInput>()).Where(i => i != null))
			{
				var positive = Math.Max(0m, input.BalanceHours);
				result.Rows.Add(new LeaveLiabilityRow
				{
					UserId = input.UserId, Name = input.Name, BankId = input.BankId, BankName = input.BankName, BalanceHours = Math.Round(input.BalanceHours, 2),
					HourlyRate = input.HourlyRate, RateSource = input.HourlyRate.HasValue ? input.RateSource : null,
					Amount = input.HourlyRate.HasValue ? Math.Round(positive * input.HourlyRate.Value, 2) : (decimal?)null
				});
			}
			result.Banks = result.Rows.GroupBy(r => r.BankId ?? string.Empty).Select(g => new LeaveLiabilityBankTotal
			{
				BankId = g.Key, BankName = g.First().BankName,
				BalanceHours = Math.Round(g.Sum(r => Math.Max(0m, r.BalanceHours)), 2),
				Amount = Math.Round(g.Sum(r => r.Amount ?? 0m), 2),
				MembersWithoutRate = g.Where(r => !r.HourlyRate.HasValue && r.BalanceHours > 0).Select(r => r.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count()
			}).OrderBy(b => b.BankName, StringComparer.OrdinalIgnoreCase).ToList();
			result.TotalHours = result.Banks.Sum(b => b.BalanceHours);
			result.TotalAmount = result.Banks.Sum(b => b.Amount);
			result.MembersWithoutRate = result.Rows.Where(r => !r.HourlyRate.HasValue && r.BalanceHours > 0).Select(r => r.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			result.Rows = result.Rows.OrderByDescending(r => r.Amount ?? 0m).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
			return result;
		}
	}

	public sealed class WeeklyForecastRow
	{
		/// <summary>Monday of the week (department-local).</summary>
		public DateTime WeekStart { get; set; }
		/// <summary>Already known: approved time off (leave forecast) or vacancies it creates on scheduled shifts (vacancy forecast).</summary>
		public decimal Known { get; set; }
		/// <summary>What the department's history says for the same week: the mean of that calendar week over the past years with data.</summary>
		public decimal Pattern { get; set; }
		public int PatternYears { get; set; }
		/// <summary>The larger of known and pattern: what to plan for.</summary>
		public decimal Forecast => Math.Max(Known, Pattern);
	}

	/// <summary>Leave and vacancy forecasts: what is booked plus the same weeks of past years (pure).</summary>
	public static class WeeklyForecaster
	{
		public static DateTime WeekStart(DateTime date)
		{
			var d = date.Date;
			var offset = ((int)d.DayOfWeek + 6) % 7;
			return d.AddDays(-offset);
		}

		/// <summary>The most weeks one forecast returns (a range with more is refused by the caller, never cut short).</summary>
		public const int MaxWeeks = 160;

		/// <summary>The weeks (Monday to Sunday) a forecast of [<paramref name="fromLocal"/>, <paramref name="toLocal"/>] has rows for.</summary>
		public static int WeekCount(DateTime fromLocal, DateTime toLocal) =>
			toLocal.Date < fromLocal.Date ? 1 : (WeekStart(toLocal) - WeekStart(fromLocal)).Days / 7 + 1;

		/// <param name="known">Dated values already known in the forecast window.</param>
		/// <param name="history">Dated values of past years (for example approved leave hours or vacancies opened).</param>
		/// <param name="historyYears">How many past years to average over (each must have at least one value somewhere to count).</param>
		/// <param name="observedBefore">The first day not yet observed (department-local today): a past year's week that ends on or after it is
		/// not a sample (it has not happened, or not wholly), so leave or vacancies booked ahead never count as history.</param>
		public static List<WeeklyForecastRow> Forecast(DateTime fromLocal, DateTime toLocal, IEnumerable<(DateTime Date, decimal Value)> known,
			IEnumerable<(DateTime Date, decimal Value)> history, int historyYears = 3, DateTime? observedBefore = null)
		{
			var rows = new List<WeeklyForecastRow>();
			var from = WeekStart(fromLocal);
			var to = toLocal.Date < fromLocal.Date ? fromLocal.Date : toLocal.Date;
			var knownList = (known ?? Enumerable.Empty<(DateTime, decimal)>()).ToList();
			var historyList = (history ?? Enumerable.Empty<(DateTime Date, decimal Value)>()).ToList();
			var years = Math.Max(1, Math.Min(10, historyYears));
			var yearsWithData = new HashSet<int>(historyList.Select(h => h.Date.Year));
			for (var week = from; week <= to && rows.Count < MaxWeeks; week = week.AddDays(7))
			{
				var weekEnd = week.AddDays(6);
				var row = new WeeklyForecastRow { WeekStart = week, Known = Math.Round(knownList.Where(k => k.Item1.Date >= week && k.Item1.Date <= weekEnd).Sum(k => k.Item2), 2) };
				var samples = new List<decimal>();
				for (var back = 1; back <= years; back++)
				{
					var pastStart = week.AddDays(-364 * back);
					var pastEnd = pastStart.AddDays(6);
					if (observedBefore.HasValue && pastEnd >= observedBefore.Value.Date) continue;
					if (!yearsWithData.Contains(pastStart.Year) && !yearsWithData.Contains(pastEnd.Year)) continue;
					samples.Add(historyList.Where(h => h.Date.Date >= pastStart && h.Date.Date <= pastEnd).Sum(h => h.Value));
				}
				row.PatternYears = samples.Count;
				row.Pattern = samples.Count > 0 ? Math.Round(samples.Average(), 2) : 0m;
				rows.Add(row);
			}
			return rows;
		}
	}

	public sealed class EqualizationInput
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public int? RankId { get; set; }
		public string RankName { get; set; }
		public decimal OvertimeHours { get; set; }
	}

	public sealed class EqualizationMember
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public decimal OvertimeHours { get; set; }
		/// <summary>Hours above (+) or below (−) the rank's mean.</summary>
		public decimal DeltaFromMean { get; set; }
		public bool AboveThreshold { get; set; }
	}

	public sealed class EqualizationRank
	{
		public int? RankId { get; set; }
		public string RankName { get; set; }
		public decimal MeanHours { get; set; }
		public decimal MinHours { get; set; }
		public decimal MaxHours { get; set; }
		/// <summary>Max − min within the rank.</summary>
		public decimal Spread { get; set; }
		public List<EqualizationMember> Members { get; set; } = new List<EqualizationMember>();
	}

	/// <summary>
	/// Overtime equalization by rank from overtime hours worked (pure). Members of one rank are compared with each other; a member above the
	/// rank's mean by more than the threshold percent is flagged. Hours offered or refused (SM6 charges) are not in this view.
	/// </summary>
	public static class EqualizationCalculator
	{
		public static List<EqualizationRank> ByRank(IEnumerable<EqualizationInput> inputs, decimal thresholdPercent)
		{
			var threshold = Math.Max(0m, thresholdPercent);
			return (inputs ?? Enumerable.Empty<EqualizationInput>()).Where(i => i != null)
				.GroupBy(i => i.RankId)
				.Select(g =>
				{
					var hours = g.Select(i => i.OvertimeHours).ToList();
					var mean = hours.Count > 0 ? hours.Average() : 0m;
					var rank = new EqualizationRank
					{
						RankId = g.Key, RankName = g.First().RankName, MeanHours = Math.Round(mean, 2),
						MinHours = hours.Count > 0 ? Math.Round(hours.Min(), 2) : 0m, MaxHours = hours.Count > 0 ? Math.Round(hours.Max(), 2) : 0m
					};
					rank.Spread = rank.MaxHours - rank.MinHours;
					rank.Members = g.Select(i => new EqualizationMember
					{
						UserId = i.UserId, Name = i.Name, OvertimeHours = Math.Round(i.OvertimeHours, 2), DeltaFromMean = Math.Round(i.OvertimeHours - mean, 2),
						AboveThreshold = mean > 0 ? i.OvertimeHours > mean * (1m + threshold / 100m) : i.OvertimeHours > 0 && g.Count() > 1
					}).OrderByDescending(m => m.OvertimeHours).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
					return rank;
				})
				.OrderBy(r => r.RankName ?? "￿", StringComparer.OrdinalIgnoreCase).ToList();
		}
	}
}
