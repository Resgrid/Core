using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.LaborRules;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 labor rules: the pure evaluator, one kind at a time with the published numbers the packs use (NWCG 16 h, 24 h continuous,
	/// 2:1 work/rest, 2 days off after 14; EU WTD / UK WTR 11 h daily rest, 24 h weekly rest, 48 h average over 17 weeks, night work 8 h a
	/// day; fatigue basics 7 days in a row), elapsed hours across DST, and the rule that only findings the proposal causes are reported.
	/// </summary>
	[TestFixture]
	public class LaborRuleEvaluatorTests
	{
		// A Monday, in UTC; the tests that are not about time zones use the UTC clock (local = UTC).
		private static readonly DateTime D0 = new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc);

		private static DateTime Day(int day, double hour = 0) => D0.AddDays(day).AddHours(hour);

		private static LaborWorkInterval Work(DateTime start, double hours) => new LaborWorkInterval(start, start.AddHours(hours));

		private static LaborRuleEvaluationRule Rule(LaborRuleKinds kind, LaborRuleParameters parameters, LaborRuleSeverities severity = LaborRuleSeverities.Warn,
			LaborRulePoints appliesAt = LaborRulePacks.Scheduling, int id = 1, bool active = true) => new LaborRuleEvaluationRule
		{
			LaborRuleSetId = 10,
			RuleSetVersion = 3,
			PackKey = LaborRulePackKeys.Custom,
			Rule = new LaborRule
			{
				LaborRuleId = id,
				LaborRuleSetId = 10,
				Kind = (int)kind,
				Parameters = parameters.Serialize(kind),
				Severity = (int)severity,
				AppliesAt = (int)appliesAt,
				IsActive = active
			}
		};

		private static List<LaborRuleFinding> Evaluate(LaborRuleEvaluationRule rule, LaborWorkInterval proposed, params LaborWorkInterval[] existing) =>
			Evaluate(new[] { rule }, proposed, LaborRuleClock.Utc, LaborRulePoints.SignUp, null, existing);

		private static List<LaborRuleFinding> Evaluate(IEnumerable<LaborRuleEvaluationRule> rules, LaborWorkInterval proposed, LaborRuleClock clock, LaborRulePoints point,
			ICollection<int> optedOut, params LaborWorkInterval[] existing) =>
			LaborRuleEvaluator.Evaluate(new LaborRuleEvaluationInput
			{
				Rules = rules.ToList(),
				Existing = existing.ToList(),
				Proposed = proposed,
				Clock = clock,
				Point = point,
				OptedOutKinds = optedOut ?? new List<int>()
			});

		/// <summary>Day shifts 08:00–20:00 on each of the given days.</summary>
		private static LaborWorkInterval[] DayShifts(IEnumerable<int> days) => days.Select(d => Work(Day(d, 8), 12)).ToArray();

		private static TimeZoneInfo Eastern() => TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

		#region Shift length and continuous hours (NWCG)

		[Test]
		public void A_shift_over_16_hours_needs_a_reason_under_the_nwcg_numbers()
		{
			var rule = Rule(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 16m }, LaborRuleSeverities.RequireReason);

			var findings = Evaluate(rule, Work(Day(0, 6), 17));

			findings.Should().ContainSingle();
			findings[0].Kind.Should().Be((int)LaborRuleKinds.MaxShiftLength);
			findings[0].Severity.Should().Be((int)LaborRuleSeverities.RequireReason);
			findings[0].Measured.Should().Be(17m);
			findings[0].Limit.Should().Be(16m);
			findings[0].Measure.Should().Be("17/16");
			findings[0].LaborRuleSetId.Should().Be(10);
			findings[0].RuleSetVersion.Should().Be(3);

			var result = LaborRuleEvaluator.ToResult(findings);
			result.NeedsReason.Should().BeTrue();
			result.IsBlocked.Should().BeFalse();

			Evaluate(rule, Work(Day(0, 6), 16)).Should().BeEmpty("16 hours is the limit, not over it");
		}

		[Test]
		public void Work_joined_across_a_gap_under_an_hour_is_one_block_and_26_hours_breaks_the_24_hour_limit()
		{
			var rule = Rule(LaborRuleKinds.MaxContinuousHours, new LaborRuleParameters { Hours = 24m, JoinGapMinutes = 60 }, LaborRuleSeverities.Block);
			var dayShift = Work(Day(0, 8), 12); // 08:00–20:00

			var findings = Evaluate(rule, Work(Day(0, 20.5), 13.5), dayShift); // 20:30–10:00, a 30-minute gap

			findings.Should().ContainSingle();
			findings[0].Measured.Should().Be(26m);
			findings[0].Limit.Should().Be(24m);
			findings[0].WindowStartUtc.Should().Be(Day(0, 8));
			findings[0].WindowEndUtc.Should().Be(Day(1, 10));
			LaborRuleEvaluator.ToResult(findings).IsBlocked.Should().BeTrue();

			Evaluate(rule, Work(Day(0, 21.5), 12.5), dayShift).Should().BeEmpty("a 90-minute gap is rest, so neither block is over 24 hours");
		}

		[Test]
		public void A_long_block_the_member_already_has_is_not_reported_when_the_proposal_does_not_lengthen_it()
		{
			var rule = Rule(LaborRuleKinds.MaxContinuousHours, new LaborRuleParameters { Hours = 24m, JoinGapMinutes = 60 }, LaborRuleSeverities.Block);
			var thirtyHours = Work(Day(0, 0), 30);

			Evaluate(rule, Work(Day(0, 10), 2), thirtyHours).Should().BeEmpty("the proposal sits inside the existing block");
			Evaluate(rule, Work(Day(5, 8), 12), thirtyHours).Should().BeEmpty("the proposal is days away from it");
			Evaluate(rule, Work(Day(1, 6.5), 3), thirtyHours).Should().ContainSingle("joining it makes the block longer")
				.Which.Measured.Should().Be(33.5m);
		}

		#endregion Shift length and continuous hours (NWCG)

		#region Work/rest (NWCG 2:1)

		[Test]
		public void Two_to_one_work_rest_allows_16_hours_in_any_24()
		{
			var rule = Rule(LaborRuleKinds.RollingWindowWorkRest, new LaborRuleParameters { Ratio = 2m, WindowHours = 24m }, LaborRuleSeverities.RequireReason);
			var morning = Work(Day(0, 6), 10); // 06:00–16:00

			var findings = Evaluate(rule, Work(Day(0, 18), 7), morning); // 18:00–01:00: 17 hours in the 24 from 06:00

			findings.Should().ContainSingle();
			findings[0].Limit.Should().Be(16m);
			findings[0].Measured.Should().Be(17m);
			(findings[0].WindowEndUtc - findings[0].WindowStartUtc).Should().Be(TimeSpan.FromHours(24));

			Evaluate(rule, Work(Day(0, 18), 6), morning).Should().BeEmpty("16 hours of 24 is exactly 2:1");
		}

		#endregion Work/rest (NWCG 2:1)

		#region Days in a row and days off

		[Test]
		public void After_14_days_of_assignment_two_days_off_are_due()
		{
			var rule = Rule(LaborRuleKinds.MinDaysOffAfter, new LaborRuleParameters { Days = 14, DaysOff = 2 }, LaborRuleSeverities.Block);
			var assignment = DayShifts(Enumerable.Range(0, 14)); // days 0–13

			var oneDayOff = Evaluate(rule, Work(Day(15, 8), 12), assignment);
			oneDayOff.Should().ContainSingle();
			oneDayOff[0].Measured.Should().Be(1m);
			oneDayOff[0].Limit.Should().Be(2m);
			oneDayOff[0].WindowStartUtc.Should().Be(Day(14));

			var fifteenthDay = Evaluate(rule, Work(Day(14, 8), 12), assignment);
			fifteenthDay.Should().ContainSingle("working day 15 means no days off at all");
			fifteenthDay[0].Measured.Should().Be(0m);

			Evaluate(rule, Work(Day(16, 8), 12), assignment).Should().BeEmpty("days 14 and 15 off are the two days");
		}

		[Test]
		public void A_proposal_that_closes_the_days_off_after_a_finished_assignment_is_reported_against_that_assignment()
		{
			var rule = Rule(LaborRuleKinds.MinDaysOffAfter, new LaborRuleParameters { Days = 14, DaysOff = 2 }, LaborRuleSeverities.Block);
			var assignment = DayShifts(Enumerable.Range(0, 14));
			var later = Work(Day(20, 8), 12);

			// The member's next work (day 20) left 6 days off; a proposal on day 15 leaves one.
			var findings = Evaluate(rule, Work(Day(15, 8), 12), assignment.Append(later).ToArray());

			findings.Should().ContainSingle().Which.Measured.Should().Be(1m);
		}

		[Test]
		public void Seven_days_in_a_row_is_the_fatigue_limit_and_a_night_counts_as_the_day_it_starts()
		{
			var rule = Rule(LaborRuleKinds.MaxConsecutiveDays, new LaborRuleParameters { Days = 7 });

			var findings = Evaluate(rule, Work(Day(7, 8), 12), DayShifts(Enumerable.Range(0, 7)));
			findings.Should().ContainSingle();
			findings[0].Measured.Should().Be(8m);
			findings[0].Limit.Should().Be(7m);

			// Seven 19:00–07:00 nights are seven work days, not fourteen.
			var nights = Enumerable.Range(0, 6).Select(d => Work(Day(d, 19), 12)).ToArray();
			Evaluate(rule, Work(Day(6, 19), 12), nights).Should().BeEmpty();
			LaborRuleEvaluator.WorkDates(nights.Select(n => (n.StartsOnUtc, n.EndsOnUtc)), LaborRuleClock.Utc).Should().HaveCount(6);
		}

		#endregion Days in a row and days off

		#region Rest (EU WTD / UK WTR / Canada)

		[Test]
		public void Daily_rest_under_11_hours_is_reported_with_the_rest_it_leaves()
		{
			var rule = Rule(LaborRuleKinds.MinRestBetweenShifts, new LaborRuleParameters { Hours = 11m, JoinGapMinutes = 60 });
			var dayShift = Work(Day(0, 7), 12); // 07:00–19:00

			var findings = Evaluate(rule, Work(Day(1, 3), 12), dayShift); // 03:00: 8 hours after

			findings.Should().ContainSingle();
			findings[0].Measured.Should().Be(8m);
			findings[0].Limit.Should().Be(11m);
			findings[0].WindowStartUtc.Should().Be(Day(0, 19));
			findings[0].WindowEndUtc.Should().Be(Day(1, 3));

			Evaluate(rule, Work(Day(1, 6), 12), dayShift).Should().BeEmpty("11 hours of rest meets the rule");
		}

		[Test]
		public void A_short_rest_the_member_already_has_is_not_the_proposals_finding()
		{
			var rule = Rule(LaborRuleKinds.MinRestBetweenShifts, new LaborRuleParameters { Hours = 11m, JoinGapMinutes = 60 });
			var day = Work(Day(0, 7), 12);       // 07:00–19:00
			var night = Work(Day(0, 23), 8);     // 23:00–07:00: four hours of rest already

			Evaluate(rule, Work(Day(3, 8), 12), day, night).Should().BeEmpty();
		}

		[Test]
		public void Weekly_rest_needs_24_uninterrupted_hours_in_each_7_days()
		{
			var rule = Rule(LaborRuleKinds.WeeklyRest, new LaborRuleParameters { Hours = 24m, WindowDays = 7 });
			var sixDays = DayShifts(Enumerable.Range(0, 6)); // days 0–5, 12 hours of rest between them

			var findings = Evaluate(rule, Work(Day(6, 8), 12), sixDays);

			findings.Should().ContainSingle();
			findings[0].Measured.Should().Be(12m);
			findings[0].Limit.Should().Be(24m);
			(findings[0].WindowEndUtc - findings[0].WindowStartUtc).Should().Be(TimeSpan.FromDays(7));

			Evaluate(rule, Work(Day(7, 8), 12), sixDays).Should().BeEmpty("day 6 off is 36 hours of rest");
		}

		#endregion Rest (EU WTD / UK WTR / Canada)

		#region Averages (EU WTD / UK WTR)

		[Test]
		public void The_48_hour_week_averaged_over_17_weeks_blocks_unless_the_member_opted_out()
		{
			var rule = Rule(LaborRuleKinds.RollingAverageHours, new LaborRuleParameters { Hours = 48m, ReferenceWeeks = 17 }, LaborRuleSeverities.Block);
			// Four 12-hour shifts a week for 17 weeks: exactly 48 a week.
			var weeks = Enumerable.Range(0, 17).SelectMany(w => Enumerable.Range(0, 4).Select(d => Work(Day(w * 7 + d, 8), 12))).ToArray();
			var extra = Work(Day(16 * 7 + 4, 8), 12);

			var findings = Evaluate(new[] { rule }, extra, LaborRuleClock.Utc, LaborRulePoints.Assign, null, weeks);

			findings.Should().ContainSingle();
			findings[0].Measured.Should().Be(48.71m); // 828 hours / 17 weeks
			findings[0].Limit.Should().Be(48m);
			(findings[0].WindowEndUtc - findings[0].WindowStartUtc).Should().Be(TimeSpan.FromDays(119));
			LaborRuleEvaluator.ToResult(findings).IsBlocked.Should().BeTrue();

			Evaluate(new[] { rule }, extra, LaborRuleClock.Utc, LaborRulePoints.Assign, new List<int> { (int)LaborRuleKinds.RollingAverageHours }, weeks)
				.Should().BeEmpty("an opt-out in force switches the 48-hour average off for the member");
			Evaluate(new[] { rule }, Work(Day(16 * 7 + 4, 8), 0.5), LaborRuleClock.Utc, LaborRulePoints.Assign, null,
				weeks.Take(weeks.Length - 1).ToArray()).Should().BeEmpty("under 48 a week on average is fine");
		}

		[Test]
		public void Night_work_averages_8_hours_a_day_and_only_night_proposals_are_measured()
		{
			// The pack's night numbers (23:00–06:00, 3 hours of it is night work) over a one-week reference period.
			var parameters = new LaborRuleParameters { Hours = 8m, ReferenceWeeks = 1, NightStartMinute = 23 * 60, NightEndMinute = 6 * 60, MinNightHours = 3m };
			var rule = Rule(LaborRuleKinds.NightWorkAverage, parameters);
			var nights = Enumerable.Range(0, 5).Select(d => Work(Day(d, 22), 10)).ToArray(); // 22:00–08:00, 50 hours

			var findings = Evaluate(rule, Work(Day(5, 22), 10), nights);

			findings.Should().ContainSingle();
			findings[0].Measured.Should().Be(8.57m); // 60 hours / 7 days
			findings[0].Limit.Should().Be(8m);

			Evaluate(rule, Work(Day(5, 8), 10), nights).Should().BeEmpty("a 08:00–18:00 day is not night work");
		}

		#endregion Averages (EU WTD / UK WTR)

		#region Time zones and DST

		[Test]
		public void Elapsed_hours_and_night_hours_follow_the_department_zone_across_dst()
		{
			var clock = LaborRuleClock.For(Eastern());
			var rule = Rule(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 10m });

			// Fall back (1 November 2026): 22:00–08:00 local is 11 hours of work, and 23:00–06:00 holds 8 hours of night.
			var fallStart = clock.ToUtc(new DateTime(2026, 10, 31, 22, 0, 0));
			var fallEnd = clock.ToUtc(new DateTime(2026, 11, 1, 8, 0, 0));
			(fallEnd - fallStart).Should().Be(TimeSpan.FromHours(11));
			Evaluate(new[] { rule }, new LaborWorkInterval(fallStart, fallEnd), clock, LaborRulePoints.SignUp, null)
				.Should().ContainSingle().Which.Measured.Should().Be(11m);
			LaborRuleEvaluator.NightHours((fallStart, fallEnd), 23 * 60, 6 * 60, clock).Should().Be(8m);

			// Spring forward (8 March 2026): the same local night is 9 hours, 6 of them night time.
			var springStart = clock.ToUtc(new DateTime(2026, 3, 7, 22, 0, 0));
			var springEnd = clock.ToUtc(new DateTime(2026, 3, 8, 8, 0, 0));
			(springEnd - springStart).Should().Be(TimeSpan.FromHours(9));
			Evaluate(new[] { rule }, new LaborWorkInterval(springStart, springEnd), clock, LaborRulePoints.SignUp, null).Should().BeEmpty();
			LaborRuleEvaluator.NightHours((springStart, springEnd), 23 * 60, 6 * 60, clock).Should().Be(6m);
		}

		[Test]
		public void A_department_clock_matches_the_zone_clock()
		{
			var department = new Department { DepartmentId = 7, TimeZone = "Eastern Standard Time" };
			var fromDepartment = LaborRuleClock.For(department);
			var fromZone = LaborRuleClock.For(Eastern());
			var instant = new DateTime(2026, 11, 1, 12, 30, 0, DateTimeKind.Utc);

			fromDepartment.ToLocal(instant).Should().Be(fromZone.ToLocal(instant));
			fromDepartment.ToUtc(new DateTime(2026, 7, 4, 9, 0, 0)).Should().Be(new DateTime(2026, 7, 4, 13, 0, 0, DateTimeKind.Utc));
		}

		#endregion Time zones and DST

		#region Points, opt-outs, severities and order

		[Test]
		public void A_rule_applies_only_at_its_points_and_only_while_active_with_valid_parameters()
		{
			var signUpOnly = Rule(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 12m }, appliesAt: LaborRulePoints.SignUp);
			var proposal = Work(Day(0, 6), 14);

			Evaluate(new[] { signUpOnly }, proposal, LaborRuleClock.Utc, LaborRulePoints.Trade, null).Should().BeEmpty();
			Evaluate(new[] { signUpOnly }, proposal, LaborRuleClock.Utc, LaborRulePoints.SignUp, null).Should().ContainSingle();

			Evaluate(Rule(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 12m }, active: false), proposal).Should().BeEmpty();

			var invalid = Rule(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 12m });
			invalid.Rule.Parameters = "{\"Hours\":0}";
			Evaluate(invalid, proposal).Should().BeEmpty("a rule with parameters out of range is skipped, not guessed at");

			var unknown = Rule(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 12m });
			unknown.Rule.Kind = 500;
			Evaluate(unknown, proposal).Should().BeEmpty();
		}

		[Test]
		public void A_break_rule_never_blocks_and_findings_come_worst_first()
		{
			LaborRuleEvaluator.SeverityOf(LaborRuleKinds.BreakAfterHours, (int)LaborRuleSeverities.Block).Should().Be((int)LaborRuleSeverities.Warn);
			LaborRuleEvaluator.SeverityOf(LaborRuleKinds.BreakAfterHours, (int)LaborRuleSeverities.RequireReason).Should().Be((int)LaborRuleSeverities.Warn);
			LaborRuleEvaluator.SeverityOf(LaborRuleKinds.BreakAfterHours, (int)LaborRuleSeverities.Info).Should().Be((int)LaborRuleSeverities.Info);
			LaborRuleEvaluator.SeverityOf(LaborRuleKinds.MaxShiftLength, 99).Should().Be((int)LaborRuleSeverities.Warn);

			var rules = new[]
			{
				Rule(LaborRuleKinds.BreakAfterHours, new LaborRuleParameters { Hours = 6m }, LaborRuleSeverities.Block, id: 1),
				Rule(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 16m }, LaborRuleSeverities.RequireReason, id: 2),
				Rule(LaborRuleKinds.MaxContinuousHours, new LaborRuleParameters { Hours = 16m, JoinGapMinutes = 60 }, LaborRuleSeverities.Block, id: 3)
			};

			var findings = Evaluate(rules, Work(Day(0, 6), 17), LaborRuleClock.Utc, LaborRulePoints.SignUp, null);

			findings.Select(f => f.LaborRuleId).Should().Equal(3, 2, 1);
			findings.Last().Severity.Should().Be((int)LaborRuleSeverities.Warn);
		}

		[Test]
		public void Results_need_a_reason_for_block_or_require_reason_and_block_only_for_block()
		{
			LaborRuleEvaluator.ToResult(null).Findings.Should().BeEmpty();
			var warn = LaborRuleEvaluator.ToResult(new List<LaborRuleFinding> { new LaborRuleFinding { Severity = (int)LaborRuleSeverities.Warn } });
			warn.NeedsReason.Should().BeFalse();
			warn.IsBlocked.Should().BeFalse();
			var reason = LaborRuleEvaluator.ToResult(new List<LaborRuleFinding> { new LaborRuleFinding { Severity = (int)LaborRuleSeverities.RequireReason } });
			reason.NeedsReason.Should().BeTrue();
			reason.IsBlocked.Should().BeFalse();
			var block = LaborRuleEvaluator.ToResult(new List<LaborRuleFinding> { new LaborRuleFinding { Severity = (int)LaborRuleSeverities.Block } });
			block.NeedsReason.Should().BeTrue();
			block.IsBlocked.Should().BeTrue();
		}

		[Test]
		public void An_empty_or_backwards_proposal_has_no_findings()
		{
			var rule = Rule(LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 1m });
			LaborRuleEvaluator.Evaluate(null).Should().BeEmpty();
			LaborRuleEvaluator.Evaluate(new LaborRuleEvaluationInput { Rules = new List<LaborRuleEvaluationRule> { rule } }).Should().BeEmpty();
			Evaluate(rule, new LaborWorkInterval(Day(1), Day(0))).Should().BeEmpty();
		}

		[Test]
		public void The_roster_is_read_back_as_far_as_the_longest_reference_period()
		{
			var eu = LaborRulePacks.Build(LaborRulePacks.EuWtd, 7, "EU", D0, "u", D0).Rules;
			var nwcg = LaborRulePacks.Build(LaborRulePacks.NwcgWorkRest, 7, "NWCG", D0, "u", D0).Rules;

			LaborRuleEvaluator.LookbackDays(eu).Should().Be(119);
			LaborRuleEvaluator.LookbackDays(nwcg).Should().Be(17); // 14 days + 2 off + 1
			LaborRuleEvaluator.LookbackDays(null).Should().Be(1);
		}

		#endregion Points, opt-outs, severities and order
	}
}
