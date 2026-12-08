using System;
using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.LaborRules;
using Resgrid.Model.Roster;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// The built-in overlap warning (kind 99): one finding per other day the member is on, split positions on one day counted once, hours
	/// rounded to the quarter hour, leave and touching tours ignored, and static crew days keyed by their workshift day.
	/// </summary>
	[TestFixture]
	public class LaborRuleOverlapsTests
	{
		private static readonly DateTime Day = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

		private static RosterSegment Segment(int? shiftDayId, string name, double fromHour, double toHour, bool onLeave = false, string workshiftDayId = null) => new RosterSegment
		{
			ShiftDayId = shiftDayId,
			WorkshiftDayId = workshiftDayId,
			ShiftName = name,
			StartsOnUtc = Day.AddHours(fromHour),
			EndsOnUtc = Day.AddHours(toHour),
			OnLeave = onLeave
		};

		[Test]
		public void Split_positions_on_one_day_are_one_finding_counted_once()
		{
			var work = new List<RosterSegment>
			{
				Segment(7, " Station 1 A ", 6, 14),
				Segment(7, "Station 1 A", 12, 18)
			};

			var findings = LaborRuleOverlaps.Find(work, Day.AddHours(10), Day.AddHours(22));

			findings.Should().ContainSingle();
			var finding = findings[0];
			finding.Kind.Should().Be(LaborRuleBuiltInKinds.OverlappingShift);
			finding.Severity.Should().Be((int)LaborRuleSeverities.Warn);
			finding.Measured.Should().Be(8m);
			finding.Limit.Should().Be(0m);
			finding.WindowStartUtc.Should().Be(Day.AddHours(10));
			finding.WindowEndUtc.Should().Be(Day.AddHours(18));
			finding.Detail.Should().Be("Station 1 A");
		}

		[Test]
		public void Each_other_day_is_its_own_finding_in_time_order_and_a_static_crew_day_counts()
		{
			var work = new List<RosterSegment>
			{
				Segment(9, "Standby", 20, 23),
				Segment(null, "Crew B", 8, 11, workshiftDayId: "wd-1")
			};

			var findings = LaborRuleOverlaps.Find(work, Day.AddHours(10), Day.AddHours(22));

			findings.Should().HaveCount(2);
			findings[0].Detail.Should().Be("Crew B");
			findings[0].Measured.Should().Be(1m);
			findings[1].Detail.Should().Be("Standby");
			findings[1].Measured.Should().Be(2m);
		}

		[Test]
		public void Leave_and_tours_that_only_touch_the_proposal_are_not_overlaps()
		{
			var work = new List<RosterSegment>
			{
				Segment(1, "Night", -2, 10),
				Segment(2, "Evening", 22, 30),
				Segment(3, "Vacation", 12, 16, onLeave: true)
			};

			LaborRuleOverlaps.Find(work, Day.AddHours(10), Day.AddHours(22)).Should().BeEmpty();
		}

		[Test]
		public void A_few_minutes_is_at_least_a_quarter_hour_and_hours_round_to_the_quarter()
		{
			LaborRuleOverlaps.Find(new[] { Segment(1, null, 9, 10.05) }, Day.AddHours(10), Day.AddHours(22))
				.Should().ContainSingle().Which.Measured.Should().Be(0.25m);

			var finding = LaborRuleOverlaps.Find(new[] { Segment(1, "  ", 9, 11.4) }, Day.AddHours(10), Day.AddHours(22)).Should().ContainSingle().Which;
			finding.Measured.Should().Be(1.5m);
			finding.Detail.Should().BeNull();
		}

		[Test]
		public void No_work_or_an_empty_window_finds_nothing()
		{
			LaborRuleOverlaps.Find(null, Day, Day.AddHours(1)).Should().BeEmpty();
			LaborRuleOverlaps.Find(new[] { Segment(1, "A", 0, 5) }, Day.AddHours(2), Day.AddHours(2)).Should().BeEmpty();
		}
	}
}
