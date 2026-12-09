using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;

namespace Resgrid.Tests.LaborAnalytics
{
	/// <summary>
	/// Workforce Pro SM9 labor analytics arithmetic (pure): overtime spend by a dimension (overtime, double time and comp time earned in place of
	/// overtime pay; amounts only with money), the straight-line overtime forecast against a budget by money or by hours, leave liability (a
	/// negative balance is no liability, a missing rate is counted not priced), the weekly forecaster's same-weeks-of-past-years pattern, overtime
	/// equalization's threshold, the filter's ranges and checks, and the CSV cell escaping.
	/// </summary>
	[TestFixture]
	public class LaborAnalyticsCalculatorsTests
	{
		private static LaborFact Fact(string user, DateTime date, PayLineKinds kind, decimal hours, decimal? amount = null, string payCode = null) =>
			new LaborFact { UserId = user, Date = date, Kind = (int)kind, Hours = hours, Amount = amount, PayCodeId = payCode };

		private static readonly DateTime Jan1 = new DateTime(2026, 1, 1);

		// ---------------------------------------------------------------- overtime spend

		[Test]
		public void OvertimeSpend_CountsOvertimeDoubleTimeAndComp_IgnoresOtherKinds_AndLeavesMoneyOutForHoursOnly()
		{
			var facts = new[]
			{
				Fact("a", Jan1, PayLineKinds.Overtime, 4m, 200m), Fact("a", Jan1, PayLineKinds.DoubleTime, 2m, 150m), Fact("b", Jan1, PayLineKinds.Comp, 3m, 0m),
				Fact("a", Jan1, PayLineKinds.Worked, 8m, 240m), Fact("b", Jan1, PayLineKinds.Leave, 8m, 240m), Fact("b", Jan1, PayLineKinds.Premium, 1m, 10m)
			};

			var rows = OvertimeSpendCalculator.Aggregate(facts, f => (f.UserId, f.UserId.ToUpperInvariant()), false);

			rows.Should().HaveCount(2);
			var a = rows.Single(r => r.Key == "a");
			a.OvertimeHours.Should().Be(4m);
			a.DoubleTimeHours.Should().Be(2m);
			a.TotalHours.Should().Be(6m);
			a.Lines.Should().Be(2);
			a.Amount.Should().BeNull("an hours-only reader's rows carry no amount at all, not zero");
			rows.Single(r => r.Key == "b").CompHours.Should().Be(3m);
		}

		[Test]
		public void OvertimeSpend_WithMoney_SumsAmounts_CountsDistinctMembers_AndOrdersByAmount()
		{
			var facts = new[]
			{
				Fact("a", Jan1, PayLineKinds.Overtime, 4m, 200m, "ot"), Fact("b", Jan1, PayLineKinds.Overtime, 4m, 220m, "ot"),
				Fact("a", Jan1, PayLineKinds.DoubleTime, 2m, 150m, "dt")
			};

			var rows = OvertimeSpendCalculator.Aggregate(facts, f => (f.PayCodeId, f.PayCodeId), true);

			rows.Select(r => r.Key).Should().Equal("ot", "dt");
			rows[0].Amount.Should().Be(420m);
			rows[0].Members.Should().Be(2);
			rows[1].Amount.Should().Be(150m);
		}

		// ---------------------------------------------------------------- overtime forecast

		private static List<LaborFact> JanuaryOvertime() => new List<LaborFact>
		{
			Fact("a", new DateTime(2026, 1, 3), PayLineKinds.Overtime, 8m, 200m),
			Fact("b", new DateTime(2026, 1, 5), PayLineKinds.DoubleTime, 4m, 150m),
			Fact("a", new DateTime(2026, 1, 9), PayLineKinds.Comp, 8m, 150m),
			Fact("a", new DateTime(2026, 1, 9), PayLineKinds.Worked, 24m, 600m), // not overtime
			Fact("a", new DateTime(2026, 1, 20), PayLineKinds.Overtime, 8m, 200m) // after "as of": not spent yet
		};

		[Test]
		public void Forecast_RunRate_ProjectsSpentOverTheDaysLeft()
		{
			var result = OvertimeForecaster.Forecast(JanuaryOvertime(), Jan1, new DateTime(2026, 1, 31), new DateTime(2026, 1, 10), null, false);

			result.ElapsedDays.Should().Be(10);
			result.TotalDays.Should().Be(31);
			result.SpentHours.Should().Be(20m);
			result.ProjectedHours.Should().Be(62m, "20 h + 20 h / 10 days x 21 days left");
			result.SpentAmount.Should().BeNull();
			result.ProjectedPercentOfBudget.Should().BeNull("no budget, no comparison");
		}

		[Test]
		public void Forecast_WithMoney_OverBudgetByAmount()
		{
			var result = OvertimeForecaster.Forecast(JanuaryOvertime(), Jan1, new DateTime(2026, 1, 31), new DateTime(2026, 1, 10),
				new LaborBudgetContent { OvertimeAmount = 1000m, OvertimeHours = 100m }, true);

			result.SpentAmount.Should().Be(500m);
			result.ProjectedAmount.Should().Be(1550m);
			result.BudgetAmount.Should().Be(1000m);
			result.ProjectedPercentOfBudget.Should().Be(155.0m);
			result.ProjectedVariance.Should().Be(-550m);
			result.ProjectedOverBudget.Should().BeTrue();
		}

		[Test]
		public void Forecast_HoursOnlyReader_ComparesTheBudgetsHours_NeverItsAmount()
		{
			var result = OvertimeForecaster.Forecast(JanuaryOvertime(), Jan1, new DateTime(2026, 1, 31), new DateTime(2026, 1, 10),
				new LaborBudgetContent { OvertimeAmount = 1000m, OvertimeHours = 100m }, false);

			result.BudgetAmount.Should().BeNull();
			result.BudgetHours.Should().Be(100m);
			result.ProjectedPercentOfBudget.Should().Be(62.0m);
			result.ProjectedVariance.Should().Be(38m);
			result.ProjectedOverBudget.Should().BeFalse();
		}

		[Test]
		public void Forecast_Months_SplitActualAndProjected_AndAddUpToTheProjection()
		{
			var facts = new[] { Fact("a", new DateTime(2026, 1, 15), PayLineKinds.Overtime, 31m) };

			var result = OvertimeForecaster.Forecast(facts, Jan1, new DateTime(2026, 3, 31), new DateTime(2026, 1, 31), null, false);

			result.Months.Select(m => m.Month).Should().Equal(Jan1, new DateTime(2026, 2, 1), new DateTime(2026, 3, 1));
			result.Months.Select(m => m.ActualHours).Should().Equal(31m, 0m, 0m);
			result.Months.Select(m => m.ProjectedHours).Should().Equal(31m, 28m, 31m);
			result.ProjectedHours.Should().Be(90m);
			result.Months.Sum(m => m.ProjectedHours).Should().Be(result.ProjectedHours);
		}

		[Test]
		public void Forecast_BeforeThePeriodStarts_ProjectsNothing()
		{
			var result = OvertimeForecaster.Forecast(JanuaryOvertime(), Jan1, new DateTime(2026, 1, 31), new DateTime(2025, 12, 20), null, false);

			result.ElapsedDays.Should().Be(0);
			result.SpentHours.Should().Be(0m);
			result.ProjectedHours.Should().Be(0m);
		}

		// ---------------------------------------------------------------- leave liability

		[Test]
		public void Liability_PricesPositiveBalances_ANegativeBalanceIsNoLiability_AndAMissingRateIsCountedNotPriced()
		{
			var result = LeaveLiabilityCalculator.Calculate(new[]
			{
				new LeaveLiabilityInput { UserId = "a", Name = "A", BankId = "vac", BankName = "Vacation", BalanceHours = 40m, HourlyRate = 25m, RateSource = LeaveRateSources.BusinessOps },
				new LeaveLiabilityInput { UserId = "a", Name = "A", BankId = "sick", BankName = "Sick", BalanceHours = -8m, HourlyRate = 25m, RateSource = LeaveRateSources.BusinessOps },
				new LeaveLiabilityInput { UserId = "b", Name = "B", BankId = "vac", BankName = "Vacation", BalanceHours = 10m, HourlyRate = null, RateSource = LeaveRateSources.WorkforcePro }
			});

			result.Rows.Single(r => r.UserId == "a" && r.BankId == "vac").Amount.Should().Be(1000m);
			result.Rows.Single(r => r.BankId == "sick").Amount.Should().Be(0m);
			result.Rows.Single(r => r.BankId == "sick").BalanceHours.Should().Be(-8m);
			var unpriced = result.Rows.Single(r => r.UserId == "b");
			unpriced.Amount.Should().BeNull();
			unpriced.RateSource.Should().BeNull("no rate, no rate source");
			result.MembersWithoutRate.Should().Be(1);
			result.Banks.Single(b => b.BankId == "vac").BalanceHours.Should().Be(50m);
			result.Banks.Single(b => b.BankId == "sick").BalanceHours.Should().Be(0m);
			result.TotalHours.Should().Be(50m);
			result.TotalAmount.Should().Be(1000m);
		}

		// ---------------------------------------------------------------- weekly forecaster

		[Test]
		public void Weekly_PatternAveragesTheSameWeekOfPastYearsWithData_AndForecastIsTheLarger()
		{
			var monday = new DateTime(2026, 6, 1);
			var rows = WeeklyForecaster.Forecast(monday, monday.AddDays(6),
				new[] { (new DateTime(2026, 6, 2), 8m), (new DateTime(2026, 6, 5), 4m) },
				new[] { (new DateTime(2025, 6, 3), 10m), (new DateTime(2024, 6, 4), 20m) }, 3);

			rows.Should().ContainSingle();
			rows[0].WeekStart.Should().Be(monday);
			rows[0].Known.Should().Be(12m);
			rows[0].PatternYears.Should().Be(2, "2023 has no history at all, so it is not counted as a zero year");
			rows[0].Pattern.Should().Be(15m);
			rows[0].Forecast.Should().Be(15m);
		}

		[Test]
		public void Weekly_WeeksStartOnMonday()
		{
			WeeklyForecaster.WeekStart(new DateTime(2026, 6, 7)).Should().Be(new DateTime(2026, 6, 1)); // Sunday
			WeeklyForecaster.WeekStart(new DateTime(2026, 6, 1)).Should().Be(new DateTime(2026, 6, 1));
		}

		// ---------------------------------------------------------------- equalization

		[Test]
		public void Equalization_FlagsMembersAboveTheirRanksMeanByMoreThanTheThreshold()
		{
			var ranks = EqualizationCalculator.ByRank(new[]
			{
				new EqualizationInput { UserId = "a", Name = "A", RankId = 1, RankName = "Rank 1", OvertimeHours = 10m },
				new EqualizationInput { UserId = "b", Name = "B", RankId = 1, RankName = "Rank 1", OvertimeHours = 10m },
				new EqualizationInput { UserId = "c", Name = "C", RankId = 1, RankName = "Rank 1", OvertimeHours = 40m },
				new EqualizationInput { UserId = "d", Name = "D", RankId = null, RankName = "No rank", OvertimeHours = 5m }
			}, 20m);

			var rank1 = ranks.Single(r => r.RankId == 1);
			rank1.MeanHours.Should().Be(20m);
			rank1.Spread.Should().Be(30m);
			rank1.Members.Where(m => m.AboveThreshold).Select(m => m.UserId).Should().Equal("c");
			rank1.Members.Single(m => m.UserId == "c").DeltaFromMean.Should().Be(20m);
			ranks.Single(r => r.RankId == null).Members.Single().AboveThreshold.Should().BeFalse("a member alone in a rank is the mean");
		}

		[Test]
		public void Equalization_AHigherThresholdFlagsNobody()
		{
			var ranks = EqualizationCalculator.ByRank(new[]
			{
				new EqualizationInput { UserId = "a", RankId = 1, OvertimeHours = 10m },
				new EqualizationInput { UserId = "c", RankId = 1, OvertimeHours = 40m }
			}, 100m);

			ranks.Single().Members.Should().OnlyContain(m => !m.AboveThreshold);
		}

		// ---------------------------------------------------------------- filter and CSV

		[Test]
		public void Filter_RelativeDays_ResolveBackwardForReports_AndForwardForForecasts()
		{
			var today = new DateTime(2026, 12, 8);
			var filter = new LaborReportFilter { RelativeDays = 30 };

			filter.Resolve(today).Should().Be((new DateTime(2026, 11, 9), today));
			filter.Resolve(today, true).Should().Be((today, new DateTime(2027, 1, 6)));
			new LaborReportFilter { From = today, To = new DateTime(2026, 12, 1) }.Resolve(today).Should().Be((new DateTime(2026, 12, 1), today), "a reversed range is swapped");
		}

		[Test]
		public void Filter_Validate_NamesTheBadFields()
		{
			new LaborReportFilter { GroupBy = "nope", RelativeDays = 0, ThresholdPercent = -1m }.Validate().Should().BeEquivalentTo("GroupBy", "RelativeDays", "ThresholdPercent");
			new LaborReportFilter { From = new DateTime(2010, 1, 1), To = new DateTime(2026, 1, 1) }.Validate().Should().Equal("Range");
			new LaborReportFilter { GroupBy = LaborDimensions.FundingSource, RelativeDays = 90 }.Validate().Should().BeEmpty();
		}

		[Test]
		public void Csv_EscapesFormulaCellsAndQuotes_ButLeavesNumbersAlone()
		{
			LaborAnalyticsService.Cell("=HYPERLINK(\"x\")").Should().Be("\"'=HYPERLINK(\"\"x\"\")\"");
			LaborAnalyticsService.Cell("@cmd").Should().Be("'@cmd");
			LaborAnalyticsService.Cell("+1 call").Should().Be("'+1 call");
			LaborAnalyticsService.Cell("-5.5").Should().Be("-5.5");
			LaborAnalyticsService.Cell("Smith, Pat").Should().Be("\"Smith, Pat\"");
			LaborAnalyticsService.Csv(new[] { (IReadOnlyList<string>)new[] { "a", null, "1" } }).Should().Be("a,,1\r\n");
		}
	}
}
