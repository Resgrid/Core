using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// Workforce Pro SM7 working time average (EU WTD / UK WTR): the average weekly hours worked over a reference period, leave shown but not
	/// counted, partial periods divided over the whole period, dates (not clock time) placing hours in weeks, and the SM4 opt-out state.
	/// </summary>
	[TestFixture]
	public class WorkingTimeAverageCalculatorTests
	{
		/// <summary>Sunday 2026-11-29; a 17-week period ending on it starts on Monday 2026-08-03.</summary>
		private static readonly DateTime End = new DateTime(2026, 11, 29);
		private static readonly DateTime Start17 = new DateTime(2026, 8, 3);

		private static WorkingTimeLine Worked(DateTime date, decimal hours) => new WorkingTimeLine { Date = date, Hours = hours, Kind = WorkingTimeLineKinds.Worked };
		private static WorkingTimeLine Leave(DateTime date, decimal hours) => new WorkingTimeLine { Date = date, Hours = hours, Kind = WorkingTimeLineKinds.Leave };

		/// <summary>The same hours every week of the period (on the Wednesday of each week).</summary>
		private static List<WorkingTimeLine> EveryWeek(decimal hours, int weeks = 17, DateTime? start = null) =>
			Enumerable.Range(0, weeks).Select(w => Worked((start ?? Start17).AddDays(w * 7 + 2), hours)).ToList();

		private static IEnumerable<(DateTime, DateTime)> Whole(int weeks = 17) => new[] { (WorkingTimeAverageCalculator.StartOf(End, weeks), End) };

		[Test]
		public void StartOf_CountsTheEndDateAsTheLastDayOfThePeriod()
		{
			WorkingTimeAverageCalculator.StartOf(End, 17).Should().Be(Start17);
			WorkingTimeAverageCalculator.StartOf(End.AddHours(23), 1).Should().Be(new DateTime(2026, 11, 23), "a time of day on the end date is ignored");
		}

		[Test]
		public void SeventeenWeekAverage_IsTheWorkedHoursOverSeventeenWeeks()
		{
			var lines = EveryWeek(40m);
			lines.Add(Worked(Start17.AddDays(7 * 10 + 4), 20m)); // week 11: 60 hours

			var result = WorkingTimeAverageCalculator.Calculate(lines, Whole(), End, 17, 48m);

			result.StartDate.Should().Be(Start17);
			result.EndDate.Should().Be(End);
			result.WorkedHours.Should().Be(700m);
			result.AverageWeeklyHours.Should().Be(41.18m, "700 / 17 = 41.176…, rounded to two places");
			result.HighestWeekHours.Should().Be(60m);
			result.WeeklyHours.Should().HaveCount(17);
			result.WeeklyHours[10].Should().Be(60m);
			result.OverLimit.Should().BeFalse("one long week does not take the average over 48");
			result.DaysCovered.Should().Be(119);
		}

		[Test]
		public void OverLimit_WhenTheWorkedHoursExceedTheLimitTimesTheWeeks()
		{
			WorkingTimeAverageCalculator.Calculate(EveryWeek(50m), Whole(), End, 17, 48m).OverLimit.Should().BeTrue();

			var exactly = WorkingTimeAverageCalculator.Calculate(EveryWeek(48m), Whole(), End, 17, 48m);
			exactly.AverageWeeklyHours.Should().Be(48m);
			exactly.OverLimit.Should().BeFalse("an average of exactly the limit is not over it");

			var justOver = EveryWeek(48m);
			justOver.Add(Worked(End, 0.01m));
			WorkingTimeAverageCalculator.Calculate(justOver, Whole(), End, 17, 48m).OverLimit.Should().BeTrue("the comparison is made before rounding");
		}

		[Test]
		public void Leave_IsShownButNotCounted()
		{
			var lines = EveryWeek(40m);
			lines.AddRange(Enumerable.Range(0, 17).Select(w => Leave(Start17.AddDays(w * 7 + 4), 8m)));

			var result = WorkingTimeAverageCalculator.Calculate(lines, Whole(), End, 17, 48m);

			result.WorkedHours.Should().Be(680m);
			result.LeaveHours.Should().Be(136m);
			result.AverageWeeklyHours.Should().Be(40m, "leave does not raise the average");
			result.HighestWeekHours.Should().Be(40m);
		}

		[Test]
		public void NotCountedLines_AndLinesOutsideThePeriod_AreIgnored()
		{
			var lines = new List<WorkingTimeLine>
			{
				Worked(Start17.AddDays(-1), 100m),
				Worked(End.AddDays(1), 100m),
				Worked(Start17, 10m),
				Worked(End, 12m),
				new WorkingTimeLine { Date = End, Hours = 30m, Kind = WorkingTimeLineKinds.NotCounted },
				Worked(End, -5m),
				null
			};

			var result = WorkingTimeAverageCalculator.Calculate(lines, Whole(), End, 17, 48m);

			result.WorkedHours.Should().Be(22m);
			result.WeeklyHours.First().Should().Be(10m, "the first day of the period is in its first week");
			result.WeeklyHours.Last().Should().Be(12m, "the end date is in the last week");
		}

		[Test]
		public void PartialPeriod_DividesOverTheWholePeriod_AndReportsTheDaysCovered()
		{
			// Timecards only for the last four weeks (one started before them), 48 hours a week: days without a card count as no hours.
			var fourWeeksIn = End.AddDays(-27);
			var lines = EveryWeek(48m, 4, fourWeeksIn);
			var covered = new[] { (fourWeeksIn.AddDays(-3), fourWeeksIn.AddDays(13)), (fourWeeksIn.AddDays(14), End.AddDays(5)) };

			var result = WorkingTimeAverageCalculator.Calculate(lines, covered, End, 17, 48m);

			result.WorkedHours.Should().Be(192m);
			result.AverageWeeklyHours.Should().Be(11.29m, "192 / 17");
			result.DaysCovered.Should().Be(31, "the cards cover 3 days before the four weeks and the 28 days of them, clipped to the period's end");
			result.OverLimit.Should().BeFalse();

			var short4 = WorkingTimeAverageCalculator.Calculate(lines, covered, End, 4, 48m);
			short4.AverageWeeklyHours.Should().Be(48m);
			short4.DaysCovered.Should().Be(28, "coverage is clipped to the period's start too");
		}

		[Test]
		public void DaylightSavingChanges_DoNotMoveHoursOrChangeThem()
		{
			// EU summer time ends Sunday 2026-10-25 and US daylight time Sunday 2026-11-01: a night shift across either change is stored as the
			// hours actually worked (13 instead of 12), and its work date places it in a week whatever the clock or DateTime kind.
			var lines = new List<WorkingTimeLine>
			{
				Worked(new DateTime(2026, 10, 25, 23, 30, 0, DateTimeKind.Local), 13m),
				Worked(new DateTime(2026, 10, 26, 0, 30, 0, DateTimeKind.Utc), 12m),
				Worked(new DateTime(2026, 11, 1, 1, 30, 0, DateTimeKind.Unspecified), 13m),
				Worked(new DateTime(2026, 3, 29), 1000m) // EU summer time start, outside the period
			};
			var unspecified = lines.Select(l => Worked(DateTime.SpecifyKind(l.Date.Date, DateTimeKind.Unspecified), l.Hours)).ToList();

			var result = WorkingTimeAverageCalculator.Calculate(lines, Whole(), End, 17, 48m);
			var same = WorkingTimeAverageCalculator.Calculate(unspecified, Whole(), End, 17, 48m);

			result.WorkedHours.Should().Be(38m);
			result.WeeklyHours.Should().Equal(same.WeeklyHours);
			// 2026-10-25 is the last day of week 12 (19 Oct..25 Oct); 26 Oct starts week 13, which also ends on 1 Nov.
			result.WeeklyHours[11].Should().Be(13m);
			result.WeeklyHours[12].Should().Be(25m);
		}

		[TestCase(0, 48)]
		[TestCase(53, 48)]
		[TestCase(17, 0)]
		[TestCase(17, 169)]
		public void InvalidPeriodOrLimit_IsRefused(int weeks, int limit)
		{
			WorkingTimeAverageCalculator.IsValid(weeks, limit).Should().BeFalse();
			FluentActions.Invoking(() => WorkingTimeAverageCalculator.Calculate(new List<WorkingTimeLine>(), null, End, weeks, limit))
				.Should().Throw<ArgumentOutOfRangeException>();
		}

		[Test]
		public void NoLines_IsAZeroAverage()
		{
			var result = WorkingTimeAverageCalculator.Calculate(null, null, End, 1, 48m);
			result.WorkedHours.Should().Be(0m);
			result.AverageWeeklyHours.Should().Be(0m);
			result.DaysCovered.Should().Be(0);
			result.WeeklyHours.Should().Equal(0m);
		}

		// ---------------------------------------------------------------- what a timecard line counts as

		private static readonly IReadOnlyDictionary<string, WorkforcePayCode> Codes = new Dictionary<string, WorkforcePayCode>(StringComparer.OrdinalIgnoreCase)
		{
			["reg"] = new WorkforcePayCode { Id = "reg", Category = (int)PayCodeCategories.Regular, CountsAsHoursWorked = true },
			["ot"] = new WorkforcePayCode { Id = "ot", Category = (int)PayCodeCategories.Overtime, CountsAsHoursWorked = true },
			["training"] = new WorkforcePayCode { Id = "training", Category = (int)PayCodeCategories.Training, CountsAsHoursWorked = true },
			["vacation"] = new WorkforcePayCode { Id = "vacation", Category = (int)PayCodeCategories.Leave, CountsAsHoursWorked = true },
			["holiday"] = new WorkforcePayCode { Id = "holiday", Category = (int)PayCodeCategories.Holiday },
			["premium"] = new WorkforcePayCode { Id = "premium", Category = (int)PayCodeCategories.Premium, CountsAsHoursWorked = true },
			["comp"] = new WorkforcePayCode { Id = "comp", Category = (int)PayCodeCategories.CompEarned },
			["meal"] = new WorkforcePayCode { Id = "meal", Category = (int)PayCodeCategories.Training, Basis = (int)PayCodeBases.FlatPerUnit, CountsAsHoursWorked = true },
			["other"] = new WorkforcePayCode { Id = "other", Category = (int)PayCodeCategories.Other, CountsAsHoursWorked = false }
		};

		private static WorkingTimeLineKinds Kind(TimeEntrySources source, string payCodeId = null, decimal hours = 8m, bool excluded = false) =>
			WorkingTimeAverageCalculator.Classify(new WorkforceTimeEntry { Source = (int)source, PayCodeId = payCodeId, Hours = hours, IsExcluded = excluded, WorkDate = End }, Codes);

		[Test]
		public void Classify_CountsTimeOnDuty_NotPaymentsOrTimeAway()
		{
			Kind(TimeEntrySources.Roster).Should().Be(WorkingTimeLineKinds.Worked, "a line without a pay code is worked time");
			Kind(TimeEntrySources.TimeClock, "reg").Should().Be(WorkingTimeLineKinds.Worked);
			Kind(TimeEntrySources.Callback, "ot").Should().Be(WorkingTimeLineKinds.Worked, "overtime is working time");
			Kind(TimeEntrySources.Training, "training").Should().Be(WorkingTimeLineKinds.Worked);
			Kind(TimeEntrySources.Manual, "unknown").Should().Be(WorkingTimeLineKinds.Worked, "an unknown code is counted (the card flags it)");
			Kind(TimeEntrySources.TradeWorked, "vacation").Should().Be(WorkingTimeLineKinds.Worked, "a traded shift worked for someone else is time on duty");

			Kind(TimeEntrySources.TimeOff, "reg").Should().Be(WorkingTimeLineKinds.Leave);
			Kind(TimeEntrySources.Manual, "vacation").Should().Be(WorkingTimeLineKinds.Leave);
			Kind(TimeEntrySources.Manual, "holiday").Should().Be(WorkingTimeLineKinds.Leave);

			Kind(TimeEntrySources.TradeCredit, "reg").Should().Be(WorkingTimeLineKinds.NotCounted, "a shift traded away was worked by someone else");
			Kind(TimeEntrySources.Payout, "reg").Should().Be(WorkingTimeLineKinds.NotCounted);
			Kind(TimeEntrySources.Stipend, "reg").Should().Be(WorkingTimeLineKinds.NotCounted);
			Kind(TimeEntrySources.Manual, "premium").Should().Be(WorkingTimeLineKinds.NotCounted);
			Kind(TimeEntrySources.Manual, "comp").Should().Be(WorkingTimeLineKinds.NotCounted);
			Kind(TimeEntrySources.Manual, "meal").Should().Be(WorkingTimeLineKinds.NotCounted, "a flat-per-unit code carries no time");
			Kind(TimeEntrySources.Manual, "other").Should().Be(WorkingTimeLineKinds.NotCounted, "a code that does not count as hours worked");
			Kind(TimeEntrySources.Roster, excluded: true).Should().Be(WorkingTimeLineKinds.NotCounted);
			Kind(TimeEntrySources.Roster, hours: 0m).Should().Be(WorkingTimeLineKinds.NotCounted);
			WorkingTimeAverageCalculator.Classify(null, Codes).Should().Be(WorkingTimeLineKinds.NotCounted);
		}

		// ---------------------------------------------------------------- opt-outs (SM4)

		private static LaborRuleOptOut OptOut(string user, DateTime signed, DateTime? withdrawn = null, LaborRuleKinds kind = LaborRuleKinds.RollingAverageHours) =>
			new LaborRuleOptOut { UserId = user, Kind = (int)kind, SignedOn = signed, WithdrawnOn = withdrawn };

		[Test]
		public void OptOutState_FollowsTheSigningAndWithdrawalDates()
		{
			var optOuts = new List<LaborRuleOptOut>
			{
				OptOut("whole", Start17.AddDays(-30)),
				OptOut("signed-late", Start17.AddDays(20)),
				OptOut("withdrawn-inside", Start17.AddDays(-30), Start17.AddDays(40)),
				OptOut("withdrawn-before", Start17.AddDays(-60), Start17),
				OptOut("signed-after", End.AddDays(1)),
				OptOut("other-kind", Start17.AddDays(-30), kind: LaborRuleKinds.MaxShiftLength),
				OptOut("withdrawn-after", Start17.AddDays(-30), End.AddDays(1))
			};

			WorkingTimeAverageCalculator.OptOutState(optOuts, "WHOLE", Start17, End).Should().Be(WorkingTimeOptOutStates.WholePeriod, "user ids compare without case");
			WorkingTimeAverageCalculator.OptOutState(optOuts, "withdrawn-after", Start17, End).Should().Be(WorkingTimeOptOutStates.WholePeriod);
			WorkingTimeAverageCalculator.OptOutState(optOuts, "signed-late", Start17, End).Should().Be(WorkingTimeOptOutStates.PartOfPeriod);
			WorkingTimeAverageCalculator.OptOutState(optOuts, "withdrawn-inside", Start17, End).Should().Be(WorkingTimeOptOutStates.PartOfPeriod);
			WorkingTimeAverageCalculator.OptOutState(optOuts, "withdrawn-before", Start17, End).Should().Be(WorkingTimeOptOutStates.None, "withdrawn on the first day");
			WorkingTimeAverageCalculator.OptOutState(optOuts, "signed-after", Start17, End).Should().Be(WorkingTimeOptOutStates.None);
			WorkingTimeAverageCalculator.OptOutState(optOuts, "other-kind", Start17, End).Should().Be(WorkingTimeOptOutStates.None);
			WorkingTimeAverageCalculator.OptOutState(optOuts, "nobody", Start17, End).Should().Be(WorkingTimeOptOutStates.None);
		}

		[Test]
		public void ApplyOptOuts_MarksEachRowAndShowsTheColumn()
		{
			var report = new WorkforceWorkingTimeAverageReport
			{
				StartDate = Start17, EndDate = End, Weeks = 17,
				Rows = new List<WorkforceWorkingTimeAverageRow> { new WorkforceWorkingTimeAverageRow { UserId = "a" }, new WorkforceWorkingTimeAverageRow { UserId = "b" } }
			};

			WorkingTimeAverageCalculator.ApplyOptOuts(report, new[] { OptOut("a", Start17.AddDays(-1)) });

			report.OptOutsChecked.Should().BeTrue();
			report.Rows.Select(r => r.OptOut).Should().Equal(WorkingTimeOptOutStates.WholePeriod, WorkingTimeOptOutStates.None);
		}
	}
}
