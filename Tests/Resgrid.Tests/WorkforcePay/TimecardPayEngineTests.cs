using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>Golden tests of the SM7 pay engine: FLSA 7(k) / 7(a) thresholds, sleep exclusion, comp time, daily overtime, callback minimum,
	/// premium precedence, lookback across pay periods and the compliance checks.</summary>
	[TestFixture]
	public class TimecardPayEngineTests
	{
		private static readonly DateTime P0 = new DateTime(2026, 11, 1);

		private static Dictionary<string, PayEngineCode> Codes() => new Dictionary<string, PayEngineCode>(StringComparer.OrdinalIgnoreCase)
		{
			["REG"] = new PayEngineCode { Id = "REG", Category = PayCodeCategories.Regular },
			["OT"] = new PayEngineCode { Id = "OT", Category = PayCodeCategories.Overtime, Multiplier = 1.5m },
			["DT"] = new PayEngineCode { Id = "DT", Category = PayCodeCategories.DoubleTime, Multiplier = 2m },
			["PTO"] = new PayEngineCode { Id = "PTO", Category = PayCodeCategories.Leave, CountsAsHoursWorked = false },
			["COMP"] = new PayEngineCode { Id = "COMP", Category = PayCodeCategories.CompEarned, Multiplier = 1.5m, AccrualBankId = "comp" },
			["CB"] = new PayEngineCode { Id = "CB", Category = PayCodeCategories.Callback },
			["ACT"] = new PayEngineCode { Id = "ACT", Category = PayCodeCategories.Acting, Multiplier = 1.1m },
			["PREM2"] = new PayEngineCode { Id = "PREM2", Category = PayCodeCategories.Premium, Multiplier = 2m },
			["STIP"] = new PayEngineCode { Id = "STIP", Category = PayCodeCategories.Stipend, Basis = PayCodeBases.FlatPerUnit },
			["HOLP"] = new PayEngineCode { Id = "HOLP", Category = PayCodeCategories.HolidayPremium, Multiplier = 0.5m }
		};

		private static PayEngineEntry E(string id, DateTime day, double startHour, decimal hours, string code = null, TimeEntrySources source = TimeEntrySources.Roster)
		{
			var start = day.Date.AddHours(startHour);
			return new PayEngineEntry { Id = id, WorkDate = day.Date, Start = start, End = start.AddHours((double)hours), Hours = hours, PayCodeId = code, Source = source };
		}

		private static PayEngineInput Input(DateTime start, int periodDays, int workPeriodDays, IEnumerable<PayRuleDefinition> rules, IEnumerable<PayEngineEntry> entries, DateTime? anchor = null) => new PayEngineInput
		{
			Period = new PayPeriod(start, start.AddDays(periodDays - 1)),
			WorkPeriodAnchor = anchor ?? start,
			WorkPeriodDays = workPeriodDays,
			RuleSetVersion = 3,
			Rules = rules.ToList(),
			RegularPayCodeId = "REG",
			OvertimePayCodeId = "OT",
			DoubleTimePayCodeId = "DT",
			PayCodes = Codes(),
			Entries = entries.ToList()
		};

		private static PayRuleDefinition Ot(decimal hours) => new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = hours };

		/// <summary>24-hour tours every third day starting on <paramref name="first"/>.</summary>
		private static List<PayEngineEntry> Tours(DateTime first, int count, int every = 3, decimal hours = 24m) =>
			Enumerable.Range(0, count).Select(i => E("t" + i.ToString("00"), first.AddDays(i * every), 7, hours)).ToList();

		[Test]
		public void Cfr553_230_FirePeriod28Days_OvertimeAbove212()
		{
			var result = TimecardPayEngine.Calculate(Input(P0, 28, 28, new[] { Ot(Flsa7kThresholds.Fire(28)) }, Tours(P0, 10)));

			result.WorkedHours.Should().Be(240m);
			result.RegularHours.Should().Be(212m);
			result.OvertimeHours.Should().Be(28m);
			result.TotalHours.Should().Be(240m);
			// Hours after the threshold, in time order: the ninth tour crosses 212 (4 hours over), the tenth is all overtime.
			var ot = result.Lines.Where(l => l.Kind == (int)PayLineKinds.Overtime).ToList();
			ot.Select(l => (l.Date, l.Hours)).Should().Equal((P0.AddDays(24), 4m), (P0.AddDays(27), 24m));
			ot.Should().OnlyContain(l => l.PayCodeId == "OT" && l.Counted);
		}

		[Test]
		public void Cfr553_230_FirePeriod14Days_OvertimeAbove106()
		{
			var result = TimecardPayEngine.Calculate(Input(P0, 14, 14, new[] { Ot(Flsa7kThresholds.Fire(14)) }, Tours(P0, 5)));

			result.RegularHours.Should().Be(106m);
			result.OvertimeHours.Should().Be(14m);
		}

		[Test]
		public void Cfr553_230_FirePeriod7Days_OvertimeAbove53()
		{
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, new[] { Ot(Flsa7kThresholds.Fire(7)) }, Tours(P0, 3, every: 2)));

			result.RegularHours.Should().Be(53m);
			result.OvertimeHours.Should().Be(19m);
		}

		[Test]
		public void Cfr553_230_LawEnforcement28Days_OvertimeAbove171()
		{
			var shifts = Enumerable.Range(0, 20).Select(i => E("s" + i.ToString("00"), P0.AddDays(i), 8, 9m)).ToList();
			var result = TimecardPayEngine.Calculate(Input(P0, 28, 28, new[] { Ot(Flsa7kThresholds.LawEnforcement(28)) }, shifts));

			result.RegularHours.Should().Be(171m);
			result.OvertimeHours.Should().Be(9m);
		}

		[TestCase(28, 212, 171)]
		[TestCase(21, 159, 128)]
		[TestCase(14, 106, 86)]
		[TestCase(7, 53, 43)]
		public void Flsa7k_ProratedThresholds_MatchTheRegulationTable(int days, int fire, int lawEnforcement)
		{
			Flsa7kThresholds.Fire(days).Should().Be(fire);
			Flsa7kThresholds.LawEnforcement(days).Should().Be(lawEnforcement);
		}

		[TestCase(6)]
		[TestCase(29)]
		public void Flsa7k_WorkPeriodOutsideSevenToTwentyEightDays_Throws(int days)
		{
			Action act = () => Flsa7kThresholds.Fire(days);
			act.Should().Throw<ArgumentOutOfRangeException>();
		}

		[Test]
		public void Flsa40_BiweeklyPayPeriod_OvertimeIsPerWeekNotPerPayPeriod()
		{
			// Week one 50 hours, week two 30 hours: 10 overtime hours although the pay period totals exactly 80.
			var entries = Enumerable.Range(0, 5).Select(i => E("a" + i, P0.AddDays(i), 8, 10m))
				.Concat(Enumerable.Range(0, 3).Select(i => E("b" + i, P0.AddDays(7 + i), 8, 10m))).ToList();
			var result = TimecardPayEngine.Calculate(Input(P0, 14, 7, new[] { Ot(40m) }, entries));

			result.RegularHours.Should().Be(70m);
			result.OvertimeHours.Should().Be(10m);
			result.Lines.Where(l => l.Kind == (int)PayLineKinds.Overtime).Should().OnlyContain(l => l.Date == P0.AddDays(4));
		}

		[Test]
		public void Lookback_PriorPayPeriodHoursCountTowardTheWorkPeriod_ButAreNotPaidAgain()
		{
			// Biweekly pay inside a 28-day fire work period that began 14 days earlier: the first half's 120 hours are lookback.
			var anchor = P0.AddDays(-14);
			var entries = Tours(anchor, 5).Concat(Tours(P0, 5).Select(e => { e.Id = "n" + e.Id; return e; })).ToList();
			var result = TimecardPayEngine.Calculate(Input(P0, 14, 28, new[] { Ot(212m) }, entries, anchor));

			result.WorkedHours.Should().Be(120m);
			result.RegularHours.Should().Be(92m);
			result.OvertimeHours.Should().Be(28m);
			result.Lines.Should().OnlyContain(l => l.Date >= P0);
		}

		[Test]
		public void SleepExclusion_24HourTours_ExcludesEightHoursEachUnlessInterrupted()
		{
			var rules = new[]
			{
				Ot(40m),
				new PayRuleDefinition { Kind = (int)PayRuleKinds.SleepExclusion, MinTourHours = 24, SleepHours = 8, Label = "Sleep", Citation = "29 CFR 785.22" }
			};
			var twoTours = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, Tours(P0, 2, every: 2)));
			twoTours.WorkedHours.Should().Be(32m);
			twoTours.RegularHours.Should().Be(32m);
			twoTours.OvertimeHours.Should().Be(0m);
			twoTours.Findings.Where(f => f.Code == "sleep_excluded").Should().HaveCount(2).And.OnlyContain(f => f.Severity == (int)PayRuleSeverities.Info && f.Citation == "29 CFR 785.22");

			var threeTours = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, Tours(P0, 3, every: 2)));
			threeTours.RegularHours.Should().Be(40m);
			threeTours.OvertimeHours.Should().Be(8m);

			var interrupted = Tours(P0, 3, every: 2);
			interrupted[2].SleepInterrupted = true;
			var withInterruption = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, interrupted));
			withInterruption.WorkedHours.Should().Be(56m);
			withInterruption.OvertimeHours.Should().Be(16m);
		}

		[Test]
		public void SleepExclusion_PaidSleepHours_ArePaidAsRegularButNotCountedTowardOvertime()
		{
			var rules = new[] { Ot(40m), new PayRuleDefinition { Kind = (int)PayRuleKinds.SleepExclusion, MinTourHours = 24, SleepHours = 8, PaySleepHours = true } };
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, Tours(P0, 3, every: 2)));

			result.WorkedHours.Should().Be(48m);
			result.OvertimeHours.Should().Be(8m);
			result.Lines.Where(l => l.Kind == (int)PayLineKinds.Sleep).Sum(l => l.Hours).Should().Be(24m);
			result.TotalHours.Should().Be(72m);
		}

		[Test]
		public void CompTime_TakesTheLatestOvertimeFirst_AndCreditsAtTimeAndAHalf()
		{
			var rules = new[] { Ot(212m), new PayRuleDefinition { Kind = (int)PayRuleKinds.CompTime, BankId = "comp", Multiplier = 1.5m } };
			var input = Input(P0, 28, 28, rules, Tours(P0, 10));
			input.CompElectionHours = 10m;
			var result = TimecardPayEngine.Calculate(input);

			result.OvertimeHours.Should().Be(18m);
			result.CompEarnedHours.Should().Be(10m);
			result.CompCreditHours.Should().Be(15m);
			result.CompBankId.Should().Be("comp");
			result.Lines.Single(l => l.Kind == (int)PayLineKinds.Comp).Date.Should().Be(P0.AddDays(27));
			result.TotalHours.Should().Be(240m);
		}

		[Test]
		public void CompTime_Cfr553_25_CapLimitsTheElection()
		{
			var rules = new[] { Ot(212m), new PayRuleDefinition { Kind = (int)PayRuleKinds.CompTime, BankId = "comp", Multiplier = 1.5m } };
			var input = Input(P0, 28, 28, rules, Tours(P0, 10));
			input.CompElectionHours = 10m;
			input.CompCapHours = Flsa7kThresholds.PublicSafetyCompCap;
			input.CompBalanceHours = 471m;
			var result = TimecardPayEngine.Calculate(input);

			result.CompEarnedHours.Should().Be(6m);
			result.CompCreditHours.Should().Be(9m);
			result.OvertimeHours.Should().Be(22m);
			result.Findings.Should().ContainSingle(f => f.Code == "comp_cap").Which.Limit.Should().Be(6m);
		}

		[Test]
		public void CompTime_WithoutACompRule_IsFlaggedAndOvertimeIsPaid()
		{
			var input = Input(P0, 28, 28, new[] { Ot(212m) }, Tours(P0, 10));
			input.CompElectionHours = 5m;
			var result = TimecardPayEngine.Calculate(input);

			result.OvertimeHours.Should().Be(28m);
			result.CompEarnedHours.Should().Be(0m);
			result.Findings.Should().ContainSingle(f => f.Code == "comp_not_configured");
		}

		[Test]
		public void DailyOvertimeAndDoubleTime_SplitALongDay()
		{
			var rules = new[]
			{
				new PayRuleDefinition { Kind = (int)PayRuleKinds.DailyOvertime, Hours = 8 },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.DailyDoubleTime, Hours = 12 }
			};
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, new[] { E("d", P0, 6, 14m) }));

			result.RegularHours.Should().Be(8m);
			result.OvertimeHours.Should().Be(4m);
			result.DoubleTimeHours.Should().Be(2m);
		}

		[Test]
		public void DailyOvertime_HoursAlreadyPaidDailyDoNotCountAgainTowardTheWeek()
		{
			var rules = new[] { Ot(40m), new PayRuleDefinition { Kind = (int)PayRuleKinds.DailyOvertime, Hours = 8 } };
			var five = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, Enumerable.Range(0, 5).Select(i => E("d" + i, P0.AddDays(i), 8, 10m))));
			five.RegularHours.Should().Be(40m);
			five.OvertimeHours.Should().Be(10m);

			var six = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, Enumerable.Range(0, 6).Select(i => E("d" + i, P0.AddDays(i), 8, 10m))));
			six.RegularHours.Should().Be(40m);
			six.OvertimeHours.Should().Be(20m);
			six.TotalHours.Should().Be(60m);
		}

		[Test]
		public void CallbackMinimum_PadsAShortCallback()
		{
			var rules = new[] { new PayRuleDefinition { Kind = (int)PayRuleKinds.CallbackMinimum, Hours = 2, PayCodeId = "CB" } };
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, new[] { E("cb", P0, 2, 0.5m, source: TimeEntrySources.Callback) }));

			result.WorkedHours.Should().Be(0.5m);
			result.RegularHours.Should().Be(0.5m);
			result.OtherHours.Should().Be(1.5m);
			result.Lines.Should().ContainSingle(l => l.Kind == (int)PayLineKinds.Padding && l.Hours == 1.5m && l.PayCodeId == "CB" && !l.Counted);
		}

		[Test]
		public void Premiums_TheHigherOfOwnPremiumAndOvertimeWins_NeverBoth()
		{
			var week = Enumerable.Range(0, 4).Select(i => E("r" + i, P0.AddDays(i), 8, 10m)).ToList();

			var acting = TimecardPayEngine.Calculate(Input(P0, 7, 7, new[] { Ot(40m) }, week.Append(E("x", P0.AddDays(4), 8, 8m, "ACT"))));
			acting.OvertimeHours.Should().Be(8m);
			acting.Lines.Should().NotContain(l => l.PayCodeId == "ACT");

			var doubled = TimecardPayEngine.Calculate(Input(P0, 7, 7, new[] { Ot(40m) }, week.Append(E("x", P0.AddDays(4), 8, 8m, "PREM2"))));
			doubled.OvertimeHours.Should().Be(0m);
			doubled.OtherHours.Should().Be(8m);
			doubled.Lines.Should().ContainSingle(l => l.PayCodeId == "PREM2" && l.Hours == 8m && l.Kind == (int)PayLineKinds.Coded);
		}

		[Test]
		public void Leave_IsPaidAsCoded_AndNeverCreatesOvertime()
		{
			var entries = Enumerable.Range(0, 4).Select(i => E("r" + i, P0.AddDays(i), 8, 10m)).Append(E("pto", P0.AddDays(4), 8, 8m, "PTO"));
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, new[] { Ot(40m) }, entries));

			result.RegularHours.Should().Be(40m);
			result.OvertimeHours.Should().Be(0m);
			result.LeaveHours.Should().Be(8m);
			result.TotalHours.Should().Be(48m);
		}

		[Test]
		public void FlatStipends_AndHolidayPremiums_AreLinesButNotHours()
		{
			var stipend = new PayEngineEntry { Id = "s", WorkDate = P0.AddDays(1), Units = 2m, PayCodeId = "STIP", Source = TimeEntrySources.Stipend };
			var rules = new[] { new PayRuleDefinition { Kind = (int)PayRuleKinds.HolidayPremium, PayCodeId = "HOLP", Dates = new List<DateTime> { P0.AddDays(2) } } };
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, new[] { stipend, E("h", P0.AddDays(2), 8, 12m) }));

			result.Lines.Should().ContainSingle(l => l.Kind == (int)PayLineKinds.Flat && l.Units == 2m && l.Hours == 0m);
			result.Lines.Should().ContainSingle(l => l.Kind == (int)PayLineKinds.Premium && l.PayCodeId == "HOLP" && l.Hours == 12m);
			result.TotalHours.Should().Be(12m);
		}

		[Test]
		public void UnknownPayCode_IsAWarning()
		{
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, new[] { Ot(40m) }, new[] { E("u", P0, 8, 8m, "NOPE") }));
			result.Findings.Should().ContainSingle(f => f.Code == "unknown_pay_code" && f.Severity == (int)PayRuleSeverities.Warn);
		}

		[Test]
		public void Compliance_EuDailyRest_FlagsElevenHourGap()
		{
			var rules = PayRulePresets.Rules(PayRulePresets.EuWorkingTime, 7);
			var entries = new[] { E("a", P0, 8, 12m), E("b", P0.AddDays(1), 5, 8m) };
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, entries));

			var finding = result.Findings.Should().ContainSingle(f => f.RuleKind == (int)PayRuleKinds.MinRestBetweenShifts).Subject;
			finding.Value.Should().Be(9m);
			finding.Limit.Should().Be(11m);
			finding.Date.Should().Be(P0.AddDays(1));
			finding.Citation.Should().Be("Directive 2003/88/EC art. 3");
			finding.RuleSetVersion.Should().Be(3);
		}

		[Test]
		public void Compliance_ShiftLengthContinuousDutyConsecutiveDaysAndAverage()
		{
			var rules = new[]
			{
				new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxShiftLength, Hours = 13 },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxContinuousHours, Hours = 16, Minutes = 30 },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxConsecutiveDays, Days = 6 },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.RollingAverageWeeklyHours, Hours = 48, Weeks = 1 }
			};
			// Seven straight days; day 3 is a 14-hour shift followed (20 minutes later) by a 4-hour holdover.
			var entries = Enumerable.Range(0, 7).Select(i => E("d" + i, P0.AddDays(i), 8, i == 3 ? 14m : 8m)).ToList();
			entries.Add(new PayEngineEntry { Id = "h", WorkDate = P0.AddDays(3), Start = P0.AddDays(3).AddHours(22).AddMinutes(20), End = P0.AddDays(4).AddHours(2).AddMinutes(20), Hours = 4m, Source = TimeEntrySources.Holdover });
			var result = TimecardPayEngine.Calculate(Input(P0, 7, 7, rules, entries));

			result.Findings.Should().ContainSingle(f => f.RuleKind == (int)PayRuleKinds.MaxShiftLength && f.Date == P0.AddDays(3) && f.Value == 14m);
			result.Findings.Should().ContainSingle(f => f.RuleKind == (int)PayRuleKinds.MaxContinuousHours && f.Value == 18.3333m);
			result.Findings.Should().ContainSingle(f => f.RuleKind == (int)PayRuleKinds.MaxConsecutiveDays && f.Date == P0.AddDays(6) && f.Value == 7m);
			result.Findings.Should().ContainSingle(f => f.RuleKind == (int)PayRuleKinds.RollingAverageWeeklyHours && f.Value == 66m);
		}

		[Test]
		public void Compliance_BlockingFinding_BlocksUntilOverridden()
		{
			var rule = new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxHoursInRollingDays, Hours = 60, Days = 7, Severity = (int)PayRuleSeverities.Block };
			var entries = Enumerable.Range(0, 7).Select(i => E("d" + i, P0.AddDays(i), 8, 10m)).ToList();
			var blocked = TimecardPayEngine.Calculate(Input(P0, 7, 7, new[] { rule }, entries));
			blocked.BlockingCount.Should().Be(1);
			var key = blocked.Findings.Single().Key;
			key.Should().Be("104:20261107");

			var input = Input(P0, 7, 7, new[] { rule }, entries);
			input.OverriddenFindingKeys = new HashSet<string>(StringComparer.Ordinal) { key };
			var overridden = TimecardPayEngine.Calculate(input);
			overridden.BlockingCount.Should().Be(0);
			overridden.Findings.Single().Overridden.Should().BeTrue();
		}

		[Test]
		public void Calculate_IsDeterministic()
		{
			var entries = Tours(P0, 10);
			var rules = PayRulePresets.Rules(PayRulePresets.Us7kFire, 28, "comp");
			var first = TimecardPayEngine.Calculate(Input(P0, 28, 28, rules, entries));
			var second = TimecardPayEngine.Calculate(Input(P0, 28, 28, rules, entries.AsEnumerable().Reverse()));
			JsonConvert.SerializeObject(second).Should().Be(JsonConvert.SerializeObject(first));
		}

		[TestCase("2026-11-01 07:53", 15, "nearest", "2026-11-01 08:00")]
		[TestCase("2026-11-01 07:52", 15, "nearest", "2026-11-01 07:45")]
		[TestCase("2026-11-01 07:46", 15, "up", "2026-11-01 08:00")]
		[TestCase("2026-11-01 08:00", 15, "up", "2026-11-01 08:00")]
		[TestCase("2026-11-01 08:14", 15, "down", "2026-11-01 08:00")]
		[TestCase("2026-11-01 08:14", 1, "down", "2026-11-01 08:14")]
		public void RoundPunch_RoundsToTheIncrement(string value, int minutes, string mode, string expected)
		{
			TimecardPayEngine.RoundPunch(DateTime.Parse(value), minutes, mode).Should().Be(DateTime.Parse(expected));
		}
	}
}
