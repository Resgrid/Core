using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// SM7 traded time (shifts plan §4.9, §14 "trade exclusion"): under the default "scheduled" treatment (29 CFR 553.31, 29 USC 207(p)(3))
	/// the scheduled member's TradeCredit line is paid as hours worked and the substitute's TradeWorked line is not hours worked or overtime
	/// (noted "trade_excluded"); under "worker" the member who worked is paid and credits are ignored. The compliance checks always look at
	/// who was actually on duty.
	/// </summary>
	[TestFixture]
	public class TradedTimePayTests
	{
		private static readonly DateTime P0 = new DateTime(2026, 11, 1);

		private static Dictionary<string, PayEngineCode> Codes() => new Dictionary<string, PayEngineCode>(StringComparer.OrdinalIgnoreCase)
		{
			["REG"] = new PayEngineCode { Id = "REG", Category = PayCodeCategories.Regular },
			["OT"] = new PayEngineCode { Id = "OT", Category = PayCodeCategories.Overtime, Multiplier = 1.5m },
			["DT"] = new PayEngineCode { Id = "DT", Category = PayCodeCategories.DoubleTime, Multiplier = 2m }
		};

		private static PayEngineEntry E(string id, DateTime day, double startHour, decimal hours, TimeEntrySources source = TimeEntrySources.Roster)
		{
			var start = day.Date.AddHours(startHour);
			return new PayEngineEntry { Id = id, WorkDate = day.Date, Start = start, End = start.AddHours((double)hours), Hours = hours, Source = source };
		}

		private static PayEngineInput Input(IEnumerable<PayRuleDefinition> rules, IEnumerable<PayEngineEntry> entries, int periodDays = 28, int workPeriodDays = 28) => new PayEngineInput
		{
			Period = new PayPeriod(P0, P0.AddDays(periodDays - 1)),
			WorkPeriodAnchor = P0,
			WorkPeriodDays = workPeriodDays,
			RuleSetVersion = 1,
			Rules = rules.ToList(),
			RegularPayCodeId = "REG",
			OvertimePayCodeId = "OT",
			DoubleTimePayCodeId = "DT",
			PayCodes = Codes(),
			Entries = entries.ToList()
		};

		private static PayRuleDefinition Ot(decimal hours) => new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = hours };

		private static PayRuleDefinition Traded(string mode) => new PayRuleDefinition { Kind = (int)PayRuleKinds.TradedTime, Mode = mode, Severity = (int)PayRuleSeverities.Info, Citation = "29 CFR 553.31" };

		/// <summary>Nine 24-hour tours every third day (216 hours, 4 over the 28-day fire threshold of 212).</summary>
		private static List<PayEngineEntry> Tours(int count = 9) =>
			Enumerable.Range(0, count).Select(i => E("t" + i, P0.AddDays(i * 3), 7, 24m)).ToList();

		[Test]
		public void Scheduled_IsTheDefault_WithoutATradedTimeRule()
		{
			TradedTimeModes.Of(new List<PayRuleDefinition>()).Should().Be(TradedTimeModes.Scheduled);
			TradedTimeModes.Of(null).Should().Be(TradedTimeModes.Scheduled);
			TradedTimeModes.CreditsScheduledMember(new[] { Ot(212) }).Should().BeTrue();
			TradedTimeModes.CreditsScheduledMember(new[] { Traded("WORKER") }).Should().BeFalse();
			TradedTimeModes.CreditsScheduledMember(new[] { Traded("scheduled") }).Should().BeTrue();
		}

		[TestCase("scheduled", true)]
		[TestCase("worker", true)]
		[TestCase(" Worker ", true)]
		[TestCase("both", false)]
		[TestCase(null, true)]
		[TestCase("", true)]
		public void Validate_TradedTimeModeMustBeScheduledOrWorker_BlankIsTheDefault(string mode, bool valid)
		{
			var errors = PayRuleJson.Validate(new[] { Traded(mode) });
			if (valid)
				errors.Should().NotContain("rule_mode_invalid");
			else
				errors.Should().Contain("rule_mode_invalid");
		}

		[Test]
		public void Scheduled_TheCreditIsHoursWorkedForTheScheduledMember_AndCountsTowardOvertime()
		{
			// The member traded away their ninth tour: the credit stands in for it, so they are still 4 hours over 212.
			var entries = Tours(8);
			entries.Add(E("credit", P0.AddDays(24), 7, 24m, TimeEntrySources.TradeCredit));

			var result = TimecardPayEngine.Calculate(Input(new[] { Ot(Flsa7kThresholds.Fire(28)) }, entries));

			result.WorkedHours.Should().Be(216m);
			result.OvertimeHours.Should().Be(4m);
			result.Lines.Should().Contain(l => l.EntryId == "credit" && l.Source == (int)TimeEntrySources.TradeCredit);
			result.Findings.Should().NotContain(f => f.Code == "trade_excluded");
		}

		[Test]
		public void Scheduled_TheSubstitutesTradedShiftIsNotHoursWorked_NorOvertime_AndIsNoted()
		{
			// Eight own tours (192 hours) plus a 24-hour tour worked for another member: still 192 hours worked, no overtime.
			var entries = Tours(8);
			entries.Add(E("worked-for", P0.AddDays(25), 7, 24m, TimeEntrySources.TradeWorked));

			var result = TimecardPayEngine.Calculate(Input(new[] { Ot(Flsa7kThresholds.Fire(28)), Traded(TradedTimeModes.Scheduled) }, entries));

			result.WorkedHours.Should().Be(192m);
			result.OvertimeHours.Should().Be(0m);
			result.Lines.Should().NotContain(l => l.EntryId == "worked-for");
			var note = result.Findings.Should().ContainSingle(f => f.Code == "trade_excluded").Subject;
			note.Date.Should().Be(P0.AddDays(25));
			note.Value.Should().Be(24m);
			note.Severity.Should().Be((int)PayRuleSeverities.Info);
			note.Citation.Should().Be("29 CFR 553.31");
		}

		[Test]
		public void Scheduled_WithoutARule_StillExcludesTheSubstitutesHours()
		{
			var entries = Tours(9);
			entries.Add(E("worked-for", P0.AddDays(26), 7, 24m, TimeEntrySources.TradeWorked));

			var result = TimecardPayEngine.Calculate(Input(new[] { Ot(Flsa7kThresholds.Fire(28)) }, entries));

			result.WorkedHours.Should().Be(216m);
			result.OvertimeHours.Should().Be(4m);
			result.Findings.Should().ContainSingle(f => f.Code == "trade_excluded" && f.Date == P0.AddDays(26));
		}

		[Test]
		public void Worker_TheMemberWhoWorkedIsPaid_AndCreditsAreIgnored()
		{
			var substitute = Tours(8);
			substitute.Add(E("worked-for", P0.AddDays(25), 7, 24m, TimeEntrySources.TradeWorked));
			var worked = TimecardPayEngine.Calculate(Input(new[] { Ot(Flsa7kThresholds.Fire(28)), Traded(TradedTimeModes.Worker) }, substitute));

			worked.WorkedHours.Should().Be(216m);
			worked.OvertimeHours.Should().Be(4m);
			worked.Lines.Should().Contain(l => l.EntryId == "worked-for" && l.Source == (int)TimeEntrySources.TradeWorked);
			worked.Findings.Should().NotContain(f => f.Code == "trade_excluded");

			var scheduled = Tours(8);
			scheduled.Add(E("credit", P0.AddDays(24), 7, 24m, TimeEntrySources.TradeCredit));
			var credited = TimecardPayEngine.Calculate(Input(new[] { Ot(Flsa7kThresholds.Fire(28)), Traded(TradedTimeModes.Worker) }, scheduled));

			credited.WorkedHours.Should().Be(192m);
			credited.Lines.Should().NotContain(l => l.EntryId == "credit");
		}

		[Test]
		public void Compliance_CountsTheShiftWorkedForSomeoneElse_NotTheCredit()
		{
			var longShift = new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxShiftLength, Hours = 13, Severity = (int)PayRuleSeverities.Warn };

			// The substitute worked a 24-hour tour for someone else: not hours worked, but they were on duty 24 hours.
			var substitute = TimecardPayEngine.Calculate(Input(new[] { longShift, Traded(TradedTimeModes.Scheduled) },
				new[] { E("worked-for", P0.AddDays(2), 7, 24m, TimeEntrySources.TradeWorked) }));
			substitute.WorkedHours.Should().Be(0m);
			substitute.Findings.Should().ContainSingle(f => f.RuleKind == (int)PayRuleKinds.MaxShiftLength && f.Date == P0.AddDays(2) && f.Value == 24m);

			// The scheduled member is paid for the day but was not there: no shift-length finding for the credit.
			var scheduled = TimecardPayEngine.Calculate(Input(new[] { longShift, Traded(TradedTimeModes.Scheduled) },
				new[] { E("credit", P0.AddDays(2), 7, 24m, TimeEntrySources.TradeCredit) }));
			scheduled.WorkedHours.Should().Be(24m);
			scheduled.Findings.Should().NotContain(f => f.RuleKind == (int)PayRuleKinds.MaxShiftLength);
		}

		[Test]
		public void Compliance_WorkPeriodHoursLimit_CountsTimeOnDuty()
		{
			var limit = new PayRuleDefinition { Kind = (int)PayRuleKinds.MaxHoursInWorkPeriod, Hours = 200, Severity = (int)PayRuleSeverities.Warn };
			var entries = Tours(8);
			entries.Add(E("worked-for", P0.AddDays(25), 7, 24m, TimeEntrySources.TradeWorked));

			var result = TimecardPayEngine.Calculate(Input(new[] { limit, Traded(TradedTimeModes.Scheduled) }, entries));

			result.WorkedHours.Should().Be(192m);
			result.Findings.Should().Contain(f => f.RuleKind == (int)PayRuleKinds.MaxHoursInWorkPeriod && f.Value == 216m);
		}

		[Test]
		public void Presets_SevenKPresetsCreditTheScheduledMember_PrivateEmsPaysTheWorker()
		{
			TradedTimeModes.Of(PayRulePresets.Rules(PayRulePresets.Us7kFire, 28)).Should().Be(TradedTimeModes.Scheduled);
			TradedTimeModes.Of(PayRulePresets.Rules(PayRulePresets.Us7kLawEnforcement, 28)).Should().Be(TradedTimeModes.Scheduled);
			TradedTimeModes.Of(PayRulePresets.Rules(PayRulePresets.UsPrivateEms24, PayRulePresets.WorkPeriodDays(PayRulePresets.UsPrivateEms24))).Should().Be(TradedTimeModes.Worker);
			PayRuleJson.Validate(PayRulePresets.Rules(PayRulePresets.Us7kFire, 28)).Should().BeEmpty();
		}
	}
}
