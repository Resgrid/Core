using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	[TestFixture]
	public class PayPeriodCalculatorTests
	{
		private static readonly DateTime Anchor = new DateTime(2026, 1, 4);

		[Test]
		public void Biweekly_CountsFourteenDayCyclesFromTheAnchor()
		{
			var period = PayPeriodCalculator.For(PayFrequencies.Biweekly, Anchor, 16, new DateTime(2026, 12, 6));
			period.Start.Should().Be(new DateTime(2026, 12, 6));
			period.End.Should().Be(new DateTime(2026, 12, 19));
			period.Days.Should().Be(14);
			period.EndExclusive.Should().Be(new DateTime(2026, 12, 20));
		}

		[Test]
		public void Biweekly_WorksBeforeTheAnchor()
		{
			var period = PayPeriodCalculator.For(PayFrequencies.Biweekly, Anchor, 16, new DateTime(2026, 1, 3));
			period.Start.Should().Be(new DateTime(2025, 12, 21));
			period.End.Should().Be(new DateTime(2026, 1, 3));
		}

		[TestCase("2026-02-03", "2026-02-01", "2026-02-15")]
		[TestCase("2026-02-20", "2026-02-16", "2026-02-28")]
		[TestCase("2028-02-20", "2028-02-16", "2028-02-29")]
		[TestCase("2026-12-31", "2026-12-16", "2026-12-31")]
		public void SemiMonthly_SplitsOnTheSecondPeriodStartDay(string date, string start, string end)
		{
			var period = PayPeriodCalculator.For(PayFrequencies.SemiMonthly, Anchor, 16, DateTime.Parse(date));
			period.Start.Should().Be(DateTime.Parse(start));
			period.End.Should().Be(DateTime.Parse(end));
		}

		[Test]
		public void Monthly_IsTheCalendarMonth()
		{
			var period = PayPeriodCalculator.For(PayFrequencies.Monthly, Anchor, 16, new DateTime(2026, 12, 6));
			period.Should().Be(new PayPeriod(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31)));
		}

		[Test]
		public void Between_ListsEveryOverlappingPeriod_AndNextPreviousWalk()
		{
			var calendar = new WorkforcePayCalendar { Frequency = (int)PayFrequencies.Weekly, AnchorDate = new DateTime(2026, 11, 29) };
			var periods = PayPeriodCalculator.Between(calendar, new DateTime(2026, 12, 1), new DateTime(2026, 12, 20));
			periods.Select(p => p.Start).Should().Equal(new DateTime(2026, 11, 29), new DateTime(2026, 12, 6), new DateTime(2026, 12, 13), new DateTime(2026, 12, 20));

			PayPeriodCalculator.Next(calendar, periods[0]).Should().Be(periods[1]);
			PayPeriodCalculator.Previous(calendar, periods[1]).Should().Be(periods[0]);
		}

		[Test]
		public void WorkPeriods_TwentyEightDayCycles()
		{
			var periods = PayPeriodCalculator.WorkPeriods(new DateTime(2026, 11, 1), 28, new DateTime(2026, 11, 20), new DateTime(2026, 12, 6));
			periods.Should().HaveCount(2);
			periods[1].Start.Should().Be(new DateTime(2026, 11, 29));
			periods[1].End.Should().Be(new DateTime(2026, 12, 26));
		}
	}

	[TestFixture]
	public class AccrualCalculatorTests
	{
		[TestCase("2020-03-15", "2026-03-14", 71)]
		[TestCase("2020-03-15", "2026-03-15", 72)]
		[TestCase("2026-12-07", "2026-12-06", 0)]
		public void ServiceMonths_CountsWholeMonths(string start, string asOf, int expected)
		{
			AccrualCalculator.ServiceMonths(DateTime.Parse(start), DateTime.Parse(asOf)).Should().Be(expected);
		}

		[Test]
		public void Effective_PicksTheMostSeniorTierPerMethod_AndHonorsRoles()
		{
			var rules = new List<WorkforceAccrualRule>
			{
				new WorkforceAccrualRule { Id = "a", BankId = "vac", Method = (int)AccrualMethods.PerPayPeriod, RateHours = 4m, MaxServiceMonths = 60 },
				new WorkforceAccrualRule { Id = "b", BankId = "vac", Method = (int)AccrualMethods.PerPayPeriod, RateHours = 6m, MinServiceMonths = 60 },
				new WorkforceAccrualRule { Id = "c", BankId = "vac", Method = (int)AccrualMethods.Annual, RateHours = 16m, RoleIdsCsv = "7, 9" },
				new WorkforceAccrualRule { Id = "d", BankId = "sick", Method = (int)AccrualMethods.PerHourWorked, RateHours = 0.0385m },
				new WorkforceAccrualRule { Id = "e", BankId = "vac", Method = (int)AccrualMethods.PerPayPeriod, RateHours = 9m, IsArchived = true }
			};
			var serviceStart = new DateTime(2020, 3, 15);
			var asOf = new DateTime(2026, 12, 6);

			AccrualCalculator.Effective(rules, "vac", new[] { 3 }, serviceStart, asOf).Select(r => r.Id).Should().Equal("b");
			AccrualCalculator.Effective(rules, "vac", new[] { 9 }, serviceStart, asOf).Select(r => r.Id).Should().BeEquivalentTo(new[] { "b", "c" });
			AccrualCalculator.Effective(rules, "vac", new[] { 3 }, new DateTime(2024, 1, 1), asOf).Select(r => r.Id).Should().Equal("a");
		}

		[Test]
		public void WaitingDays_HoldOffNewMembers()
		{
			var rule = new WorkforceAccrualRule { BankId = "vac", Method = (int)AccrualMethods.PerPayPeriod, RateHours = 4m, WaitingDays = 90 };
			AccrualCalculator.Applies(rule, Array.Empty<int>(), new DateTime(2026, 10, 1), new DateTime(2026, 12, 6)).Should().BeFalse();
			AccrualCalculator.Applies(rule, Array.Empty<int>(), new DateTime(2026, 9, 1), new DateTime(2026, 12, 6)).Should().BeTrue();
			AccrualCalculator.Applies(rule, Array.Empty<int>(), null, new DateTime(2026, 12, 6)).Should().BeFalse();
		}

		[Test]
		public void ForTimecard_PerHourAndPerPeriod()
		{
			AccrualCalculator.ForTimecard(new WorkforceAccrualRule { Method = (int)AccrualMethods.PerHourWorked, RateHours = 0.0385m }, 80m).Should().Be(3.08m);
			AccrualCalculator.ForTimecard(new WorkforceAccrualRule { Method = (int)AccrualMethods.PerPayPeriod, RateHours = 4.6154m }, 0m).Should().Be(4.6154m);
			AccrualCalculator.ForTimecard(new WorkforceAccrualRule { Method = (int)AccrualMethods.Monthly, RateHours = 8m }, 80m).Should().Be(0m);
		}

		[Test]
		public void CapsCarryoverAndFiscalYear()
		{
			var bank = new WorkforceAccrualBank { MaxBalanceHours = 240m, CarryoverMaxHours = 80m, FiscalYearStartMonth = 7 };
			AccrualCalculator.Capped(bank, 238m, 5m).Should().Be(2m);
			AccrualCalculator.Capped(bank, 245m, 5m).Should().Be(0m);
			AccrualCalculator.Capped(new WorkforceAccrualBank(), 1000m, 5m).Should().Be(5m);
			AccrualCalculator.YearEndExpiry(bank, 100m).Should().Be(20m);
			AccrualCalculator.YearEndExpiry(bank, 60m).Should().Be(0m);
			AccrualCalculator.FiscalYearStart(bank, new DateTime(2026, 3, 1)).Should().Be(new DateTime(2025, 7, 1));
			AccrualCalculator.FiscalYearStart(bank, new DateTime(2026, 7, 1)).Should().Be(new DateTime(2026, 7, 1));
			AccrualCalculator.GrantKey(new WorkforceAccrualRule { Method = (int)AccrualMethods.Monthly }, bank, new DateTime(2026, 12, 6)).Should().Be("2026-12");
			AccrualCalculator.GrantKey(new WorkforceAccrualRule { Method = (int)AccrualMethods.Annual }, bank, new DateTime(2026, 12, 6)).Should().Be("2026-07");
			AccrualCalculator.GrantKey(new WorkforceAccrualRule { Method = (int)AccrualMethods.PerHourWorked }, bank, new DateTime(2026, 12, 6)).Should().BeNull();
		}

		[Test]
		public void Balance_SumsTheSignedLedger()
		{
			AccrualCalculator.Balance(new[]
			{
				new WorkforceAccrualEntry { Hours = 40m }, new WorkforceAccrualEntry { Hours = 4.6154m }, new WorkforceAccrualEntry { Hours = -12m }
			}).Should().Be(32.6154m);
		}
	}

	[TestFixture]
	public class PayRuleTests
	{
		[Test]
		public void CanadianPresets_CarryTheirOvertimeThresholds()
		{
			// SM9 rule packs: Canada Labour Code Part III (8 a day, 40 a week) and the Ontario ESA (44 a week); time and a half by default.
			var federal = PayRulePresets.Rules(PayRulePresets.CanadaFederal, PayRulePresets.WorkPeriodDays(PayRulePresets.CanadaFederal));
			federal.Single(r => r.Kind == (int)PayRuleKinds.DailyOvertime).Hours.Should().Be(8);
			federal.Single(r => r.Kind == (int)PayRuleKinds.WorkPeriodOvertime).Hours.Should().Be(40);
			var ontario = PayRulePresets.Rules(PayRulePresets.OntarioEsa, PayRulePresets.WorkPeriodDays(PayRulePresets.OntarioEsa));
			ontario.Should().ContainSingle().Which.Should().Match<PayRuleDefinition>(r => r.Kind == (int)PayRuleKinds.WorkPeriodOvertime && r.Hours == 44 && r.Citation.Contains("O. Reg. 285/01"));
			PayRulePresets.WorkPeriodDays(PayRulePresets.OntarioEsa).Should().Be(7);
			PayRulePresets.DisplayName(PayRulePresets.OntarioEsa).Should().Be("Ontario Employment Standards Act");
		}

		[Test]
		public void Presets_AreValid_AndRoundTripThroughJson()
		{
			foreach (var key in PayRulePresets.All)
			{
				var rules = PayRulePresets.Rules(key, PayRulePresets.WorkPeriodDays(key), "comp");
				PayRuleJson.Validate(rules).Should().BeEmpty(key);
				var json = PayRuleJson.Write(rules);
				PayRuleJson.Write(PayRuleJson.Parse(json)).Should().Be(json, key);
			}
		}

		[Test]
		public void Presets_FireUsesThe28DayThreshold_AndWiresCompTime()
		{
			PayRulePresets.WorkPeriodDays(PayRulePresets.Us7kFire).Should().Be(28);
			var rules = PayRulePresets.Rules(PayRulePresets.Us7kFire, 28, "comp");
			rules.Single(r => r.Kind == (int)PayRuleKinds.WorkPeriodOvertime).Hours.Should().Be(212m);
			rules.Single(r => r.Kind == (int)PayRuleKinds.CompTime).BankId.Should().Be("comp");
			rules.Single(r => r.Kind == (int)PayRuleKinds.SleepExclusion).Enabled.Should().BeFalse();
			PayRulePresets.Rules(PayRulePresets.Us7kFire, 14).Single(r => r.Kind == (int)PayRuleKinds.WorkPeriodOvertime).Hours.Should().Be(106m);
			PayRulePresets.Rules(PayRulePresets.UsFlsa40, 7, "comp").Should().NotContain(r => r.Kind == (int)PayRuleKinds.CompTime);
		}

		[Test]
		public void Validate_ReportsEachProblem()
		{
			PayRuleJson.Validate(new[]
			{
				new PayRuleDefinition { Kind = 999 },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.CompTime, Multiplier = 5m },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.HolidayPremium },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxConsecutiveDays, Severity = 9 }
			}).Should().BeEquivalentTo("rule_kind_invalid", "rule_hours_invalid", "rule_bank_required", "rule_multiplier_invalid", "rule_paycode_required", "rule_severity_invalid", "rule_days_invalid");
		}
	}

	[TestFixture]
	public class PayrollExportFormatterTests
	{
		private static readonly DateTime Start = new DateTime(2026, 11, 22);
		private static readonly DateTime End = new DateTime(2026, 12, 5);

		private static List<PayrollExportRow> Rows() => new List<PayrollExportRow>
		{
			new PayrollExportRow { EmployeeId = "E200", FirstName = "Ana", LastName = "Zeller", TimecardId = "tc2", PeriodStart = Start, PeriodEnd = End, WorkDate = Start.AddDays(1), PayCode = "REG", Hours = 12m, CostCenter = "St 2" },
			new PayrollExportRow { EmployeeId = "E100", FirstName = "Bo", LastName = "Adams, Jr.", TimecardId = "tc1", PeriodStart = Start, PeriodEnd = End, WorkDate = Start, PayCode = "REG", Hours = 8m, CostCenter = "=HYPERLINK(1)" },
			new PayrollExportRow { EmployeeId = "E100", FirstName = "Bo", LastName = "Adams, Jr.", TimecardId = "tc1", PeriodStart = Start, PeriodEnd = End, WorkDate = Start, PayCode = "REG", Hours = 4.125m, CostCenter = "=HYPERLINK(1)" },
			new PayrollExportRow { EmployeeId = "E100", FirstName = "Bo", LastName = "Adams, Jr.", TimecardId = "tc1", PeriodStart = Start, PeriodEnd = End, WorkDate = Start.AddDays(3), PayCode = "OT", Hours = 6m, CostCenter = "=HYPERLINK(1)", Rate = 45m }
		};

		[Test]
		public void CsvPerDay_GroupsQuotesGuardsAndOmitsMoney()
		{
			var profile = PayrollExportPresets.Create(PayrollExportPresets.CsvPerDay, "Payroll");
			var layout = PayrollExportLayout.From(profile);
			PayrollExportFormatter.Validate(layout).Should().BeEmpty();

			var text = PayrollExportFormatter.Render(layout, Rows());
			text.Should().Be(
				"Employee ID,Last Name,First Name,Date,Pay Code,Hours,Units,Cost Center\r\n" +
				"E100,\"Adams, Jr.\",Bo,2026-11-22,REG,12.13,,'=HYPERLINK(1)\r\n" +
				"E100,\"Adams, Jr.\",Bo,2026-11-25,OT,6.00,,'=HYPERLINK(1)\r\n" +
				"E200,Zeller,Ana,2026-11-23,REG,12.00,,St 2\r\n");
		}

		[Test]
		public void FixedWidthPerPeriod_PadsAndAligns()
		{
			var layout = PayrollExportLayout.From(PayrollExportPresets.Create(PayrollExportPresets.FixedWidthPerPeriod, "Payroll"));
			PayrollExportFormatter.Validate(layout).Should().BeEmpty();

			var text = PayrollExportFormatter.Render(layout, Rows());
			text.Should().Be(
				"E100      20261205OT    000006.00'=HYPERLIN\r\n" +
				"E100      20261205REG   000012.13'=HYPERLIN\r\n" +
				"E200      20261205REG   000012.00St 2      \r\n");
		}

		[Test]
		public void Json_UsesNumbersForNumericFields()
		{
			var layout = PayrollExportLayout.From(PayrollExportPresets.Create(PayrollExportPresets.JsonPerLine, "Payroll"));
			var text = PayrollExportFormatter.Render(layout, Rows().Take(1));
			text.Should().Contain("\"hours\": 12.00").And.Contain("\"units\": null").And.Contain("\"workDate\": \"2026-11-23\"");
		}

		[Test]
		public void Rates_AreRenderedOnlyWhenTheProfileIncludesThem()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Csv, Grouping = PayrollExportGroupings.PerLine, IncludeAmounts = true,
				Columns = new List<PayrollExportColumn> { new PayrollExportColumn { Field = PayrollExportFields.PayCode }, new PayrollExportColumn { Field = PayrollExportFields.Rate } }
			};
			PayrollExportFormatter.Render(layout, Rows().Skip(3)).Should().Be("payCode,rate\r\nOT,45.00\r\n");
			layout.IncludeAmounts = false;
			PayrollExportFormatter.Validate(layout).Should().Contain("export_amounts_off");
			PayrollExportFormatter.Render(layout, Rows().Skip(3)).Should().Be("payCode\r\nOT\r\n");
		}

		[Test]
		public void Validate_RejectsBadLayouts()
		{
			PayrollExportFormatter.Validate(new PayrollExportLayout { Format = PayrollExportFormats.Csv }).Should().Contain("export_columns_required");
			PayrollExportFormatter.Validate(new PayrollExportLayout
			{
				Format = PayrollExportFormats.FixedWidth, Grouping = PayrollExportGroupings.PerPeriod, DateFormat = "%",
				Columns = new List<PayrollExportColumn> { new PayrollExportColumn { Field = "salary" }, new PayrollExportColumn { Field = PayrollExportFields.WorkDate, Width = 8 } }
			}).Should().BeEquivalentTo("export_field_invalid", "export_width_required", "export_date_per_period", "export_date_format_invalid");
		}

		[Test]
		public void Checksum_IsSha256Hex_AndRenderIsStable()
		{
			PayrollExportFormatter.Checksum("abc").Should().Be("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
			var layout = PayrollExportLayout.From(PayrollExportPresets.Create(PayrollExportPresets.CsvPerPeriod, "Payroll"));
			var rows = Rows();
			var first = PayrollExportFormatter.Render(layout, rows);
			rows.Reverse();
			PayrollExportFormatter.Checksum(PayrollExportFormatter.Render(layout, rows)).Should().Be(PayrollExportFormatter.Checksum(first));
		}

		[Test]
		public void EveryPreset_IsValid()
		{
			foreach (var key in PayrollExportPresets.All)
				PayrollExportFormatter.Validate(PayrollExportLayout.From(PayrollExportPresets.Create(key, key))).Should().BeEmpty(key);
		}
	}
}
