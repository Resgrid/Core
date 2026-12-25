using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Reporting;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// A tour that crosses the pay period's edge is paid whole on the card of the period it starts in, and so is every fact on it (recorded
	/// holdover, a fill, a recall answered on duty, a punch back in): the next period's card must not pay it a second time.
	/// Runs on the round 2 harness (same fixture, partial class); cal-1 is weekly, so Sunday 11-22 and Monday 11-23 are on two cards.
	/// </summary>
	public partial class WorkforcePayRound2FixTests
	{
		// Properties: static fields in two files of a partial class have no fixed order, and these read Mon.
		private static DateTime Sunday => Mon.AddDays(6);
		private static DateTime NextMonday => Mon.AddDays(7);

		/// <summary>Sunday 08:00 to Monday 08:00.</summary>
		private int CrossingTour(ShiftRosterSources source = ShiftRosterSources.Assigned)
		{
			var start = Sunday.AddHours(8);
			var id = ++_shiftDayIds;
			_roster.Add(new OnShiftHoursEntry
			{
				UserId = Member, Start = start, End = start.AddHours(24), Hours = 24, RosterSource = source,
				Staffing = new ShiftDayStaffing { ShiftId = 5, ShiftDayId = id, Day = start.Date, Start = start, End = start.AddHours(24) }
			});
			return id;
		}

		private Mock<IWorkforcePaySources> BoundarySources(ShiftSegmentAdjustment segment = null, StaffingVacancy fill = null, WorkforceRecallCallback recall = null)
		{
			_clock.Now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
			var sources = new Mock<IWorkforcePaySources>();
			sources.Setup(x => x.GetSegmentAdjustmentsAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(segment == null ? new List<ShiftSegmentAdjustment>() : new List<ShiftSegmentAdjustment> { segment });
			sources.Setup(x => x.GetFilledVacanciesAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(fill == null ? new List<StaffingVacancy>() : new List<StaffingVacancy> { fill });
			sources.Setup(x => x.GetRecallCallbacksAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(recall == null ? new List<WorkforceRecallCallback>() : new List<WorkforceRecallCallback> { recall });
			return sources;
		}

		private static ShiftSegmentAdjustment Holdover(int shiftDayId) => new ShiftSegmentAdjustment
		{
			ShiftSegmentAdjustmentId = 7, DepartmentId = Dept, ShiftId = 5, ShiftDayId = shiftDayId, UserId = Member, Kind = (int)ShiftSegmentAdjustmentKinds.Holdover,
			StartsOnUtc = NextMonday.AddHours(8), EndsOnUtc = NextMonday.AddHours(12)
		};

		/// <summary>The lines of both cards, the week that ends on Sunday first.</summary>
		private async Task<(List<WorkforceTimeEntry> First, List<WorkforceTimeEntry> Second)> BothPeriodsAsync(Mock<IWorkforcePaySources> sources)
		{
			await Service(sources.Object).GetMyTimecardAsync(As(Member), Sunday);
			await Service(sources.Object).GetMyTimecardAsync(As(Member), NextMonday);
			List<WorkforceTimeEntry> Lines(DateTime start) => EntriesOf(_rows.Of<WorkforceTimecard>().Single(c => c.UserId == Member && c.PeriodStart.Date == start));
			return (Lines(Mon), Lines(NextMonday));
		}

		[Test]
		public async Task Boundary_AHoldoverOfATourFromThePeriodBefore_IsPaidOnThatCardOnly()
		{
			Seed();
			var tour = CrossingTour();

			var (first, second) = await BothPeriodsAsync(BoundarySources(segment: Holdover(tour)));

			first.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.Roster).Which.Hours.Should().Be(24m);
			var holdover = first.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.Holdover).Subject;
			holdover.Hours.Should().Be(4m);
			holdover.WorkDate.Should().Be(Sunday);
			second.Should().BeEmpty("the holdover belongs to the tour that started on Sunday");
		}

		[Test]
		public async Task Boundary_AHoldoverInsideThePeriod_IsStillPaid()
		{
			Seed();
			Shift(Member, NextMonday);
			var segment = Holdover(_shiftDayIds);
			segment.StartsOnUtc = NextMonday.AddHours(16);
			segment.EndsOnUtc = NextMonday.AddHours(18);

			var (first, second) = await BothPeriodsAsync(BoundarySources(segment: segment));

			first.Should().BeEmpty();
			second.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.Holdover).Which.Hours.Should().Be(2m);
		}

		[Test]
		public async Task Boundary_PunchingBackInForTheHoldover_IsNotPaidOnTheNextCardEither()
		{
			Seed(TimeClockModes.RosterWithPunchExtensions);
			var tour = CrossingTour();
			Punch(Member, NextMonday.AddHours(8), TimePunchKinds.In);
			Punch(Member, NextMonday.AddHours(12), TimePunchKinds.Out);

			var (first, second) = await BothPeriodsAsync(BoundarySources(segment: Holdover(tour)));

			first.Sum(e => e.Hours).Should().Be(28m);
			second.Should().BeEmpty();
		}

		[Test]
		public async Task Boundary_PunchedTimePastACrossingTour_PaysOnlyWhatTheTourDoesNotCover()
		{
			Seed(TimeClockModes.RosterWithPunchExtensions);
			CrossingTour();
			Punch(Member, NextMonday.AddHours(6), TimePunchKinds.In);
			Punch(Member, NextMonday.AddHours(12), TimePunchKinds.Out);

			var (first, second) = await BothPeriodsAsync(BoundarySources());

			first.Sum(e => e.Hours).Should().Be(24m);
			second.Should().ContainSingle().Which.Hours.Should().Be(4m, "06:00 to 08:00 is the Sunday tour, already paid");
		}

		[Test]
		public async Task Boundary_APartialFillOfACrossingTour_IsPaidOnce()
		{
			Seed();
			var tour = CrossingTour(ShiftRosterSources.SupervisorAssigned);
			var fill = new StaffingVacancy
			{
				StaffingVacancyId = 21, DepartmentId = Dept, ShiftId = 5, ShiftDayId = tour, FilledByUserId = Member,
				StartsOnUtc = NextMonday.AddHours(1), EndsOnUtc = NextMonday.AddHours(8)
			};

			var (first, second) = await BothPeriodsAsync(BoundarySources(fill: fill));

			first.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.Callback).Which.Hours.Should().Be(7m);
			second.Should().BeEmpty();
		}

		[Test]
		public async Task Boundary_AFillWithNoTourUnderIt_IsPaidOnTheCardItStartsIn()
		{
			Seed();
			var fill = new StaffingVacancy
			{
				StaffingVacancyId = 22, DepartmentId = Dept, FilledByUserId = Member, StartsOnUtc = NextMonday.AddHours(1), EndsOnUtc = NextMonday.AddHours(8)
			};

			var (first, second) = await BothPeriodsAsync(BoundarySources(fill: fill));

			first.Should().BeEmpty();
			second.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.Callback).Which.Hours.Should().Be(7m);
		}

		[Test]
		public async Task Boundary_ARecallAnsweredOnACrossingTour_AddsNoCallback([Values(2, 10)] int hour)
		{
			Seed();
			_rows.Of<WorkforcePayRuleSet>().Single().RulesJson = $"[{{\"Kind\":{(int)PayRuleKinds.CallbackMinimum},\"Enabled\":true,\"Hours\":2}}]";
			CrossingTour();
			var recall = new WorkforceRecallCallback { RecallId = 31, UserId = Member, RespondedOnUtc = NextMonday.AddHours(hour) };

			var (first, second) = await BothPeriodsAsync(BoundarySources(recall: recall));

			first.Sum(e => e.Hours).Should().Be(24m);
			if (hour < 8) second.Should().BeEmpty("the member was on duty until 08:00");
			else second.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.Callback).Which.Hours.Should().Be(2m);
		}

		[Test]
		public async Task Boundary_ACardThatLeftOpen_KeepsTheLinesItWasApprovedWith()
		{
			Seed();
			var tour = CrossingTour();
			var sources = BoundarySources(segment: Holdover(tour));
			await BothPeriodsAsync(sources);
			var next = _rows.Of<WorkforceTimecard>().Single(c => c.PeriodStart.Date == NextMonday);
			// As built before the fix: the duplicate holdover was on the card when it was locked.
			Add(new WorkforceTimeEntry
			{
				Id = "old-duplicate", TimecardId = next.Id, UserId = Member, WorkDate = NextMonday, Hours = 4m, PayCodeId = Reg,
				Source = (int)TimeEntrySources.Holdover, SourceRef = "segment:7", IsSystem = true, Revision = 1
			});
			next.State = (int)TimecardStates.Locked;

			var (_, second) = await BothPeriodsAsync(sources);

			second.Should().ContainSingle(e => e.Id == "old-duplicate");
		}
	}
}
