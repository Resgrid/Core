using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Rotations;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM3 rotation engine (pure): presets generate the right days for two years across leap day and DST changes, tours keep their
	/// numbers, regeneration is idempotent, exceptions skip and move days, and relief (Kelly) days stagger one group per tour.
	/// </summary>
	[TestFixture]
	public class RotationEngineTests
	{
		private static readonly DateTime Anchor = new DateTime(2024, 1, 1);
		private static readonly DateTime TwoYearsEnd = new DateTime(2025, 12, 31);

		private static ShiftRotation Bind(string crew, string code = null, DateTime? anchor = null) =>
			new ShiftRotation { ShiftRotationId = 1, ShiftId = 10, Crew = crew, ShiftCode = code, AnchorDate = anchor ?? Anchor, GenerateDaysAhead = 400 };

		private static RotationGrid Grid(string key)
		{
			var preset = RotationPresets.Find(key);
			return RotationGrid.Parse(preset.CycleDays, preset.CrewsText, preset.Grid);
		}

		[TestCaseSource(nameof(PresetKeys))]
		public void Every_preset_parses_and_has_no_gaps(string key)
		{
			var preset = RotationPresets.Find(key);
			RotationGrid.Validate(preset.CycleDays, preset.CrewsText, preset.Grid).Should().Be(RotationGridErrors.None);
			var grid = Grid(key);
			if (key != RotationPresets.FiveTwo)
				grid.GapDays().Should().BeEmpty("a 24/7 preset covers every day of its cycle");
		}

		private static IEnumerable<string> PresetKeys() => RotationPresets.All.Select(p => p.Key);

		[TestCase(RotationPresets.TwentyFourFortyEight)]
		[TestCase(RotationPresets.TwentyFourSeventyTwo)]
		[TestCase(RotationPresets.FortyEightNinetySix)]
		[TestCase(RotationPresets.California)]
		[TestCase(RotationPresets.Kelly)]
		public void A_24_hour_preset_puts_exactly_one_crew_on_every_day_for_two_years(string key)
		{
			var grid = Grid(key);
			var byDay = new Dictionary<DateTime, int>();
			foreach (var crew in grid.Crews)
				foreach (var day in RotationGenerator.ExpectedDays(grid, Bind(crew), Anchor, TwoYearsEnd, null))
					byDay[day] = byDay.TryGetValue(day, out var n) ? n + 1 : 1;

			byDay.Count.Should().Be(731, "2024 is a leap year: 366 + 365 days");
			byDay.Values.Should().OnlyContain(n => n == 1);
			byDay.Should().ContainKey(new DateTime(2024, 2, 29));
		}

		[TestCase(RotationPresets.Pitman)]
		[TestCase(RotationPresets.DuPont)]
		[TestCase(RotationPresets.FourOnFourOff)]
		public void A_12_hour_four_crew_preset_staffs_one_day_crew_and_one_night_crew_every_day(string key)
		{
			var grid = Grid(key);
			foreach (var code in new[] { "D", "N" })
			{
				var byDay = new Dictionary<DateTime, int>();
				foreach (var crew in grid.Crews)
					foreach (var day in RotationGenerator.ExpectedDays(grid, Bind(crew, code), Anchor, TwoYearsEnd, null))
						byDay[day] = byDay.TryGetValue(day, out var n) ? n + 1 : 1;
				byDay.Count.Should().Be(731, $"every day has a {code} crew");
				byDay.Values.Should().OnlyContain(n => n == 1, $"exactly one {code} crew a day");
			}
		}

		[Test]
		public void Golden_24_48_days_hold_across_leap_day_and_the_us_dst_changes()
		{
			var grid = Grid(RotationPresets.TwentyFourFortyEight);
			// Day index from the 2024-01-01 anchor: leap day is 59 (C), the March DST change 2024-03-10 is 69 (A), the November change
			// 2024-11-03 is 307 (B), and 2025-12-31 is 730 (B).
			grid.TokenOn("C", Anchor, new DateTime(2024, 2, 29)).Should().Be("W");
			grid.TokenOn("A", Anchor, new DateTime(2024, 3, 10)).Should().Be("W");
			grid.TokenOn("B", Anchor, new DateTime(2024, 11, 3)).Should().Be("W");
			grid.TokenOn("B", Anchor, new DateTime(2025, 12, 31)).Should().Be("W");
			grid.TokenOn("A", Anchor, new DateTime(2025, 12, 31)).Should().Be(RotationGrid.Off);

			var a = RotationGenerator.ExpectedDays(grid, Bind("A"), Anchor, TwoYearsEnd, null).ToList();
			a.Count.Should().Be(244, "731 days, one in three from day 0");
			a.Zip(a.Skip(1), (x, y) => (y - x).TotalDays).Should().OnlyContain(gap => gap == 3, "the cycle never drifts across leap day or DST");
		}

		[Test]
		public void A_date_before_the_anchor_keeps_the_cycle()
		{
			var grid = Grid(RotationPresets.TwentyFourFortyEight);
			grid.TokenOn("A", Anchor, Anchor.AddDays(-3)).Should().Be("W");
			grid.TokenOn("C", Anchor, Anchor.AddDays(-1)).Should().Be("W");
			grid.TourIndex("A", null, Anchor, Anchor.AddDays(-3)).Should().Be(-1);
			grid.TourIndex("A", null, Anchor, Anchor).Should().Be(0);
			grid.TourIndex("A", null, Anchor, Anchor.AddDays(300)).Should().Be(100);
			grid.TourIndex("A", null, Anchor, Anchor.AddDays(1)).Should().BeNull("crew A is off that day");
		}

		[Test]
		public void Generation_is_idempotent_and_never_adds_past_days()
		{
			var grid = Grid(RotationPresets.TwentyFourFortyEight);
			var binding = Bind("A");
			var today = new DateTime(2024, 6, 1);
			var first = RotationGenerator.DaysToAdd(grid, binding, today, today.AddDays(30), new List<DateTime>(), null);
			first.Should().NotBeEmpty();
			first.Should().OnlyContain(d => d >= today);

			RotationGenerator.DaysToAdd(grid, binding, today, today.AddDays(30), first, null).Should().BeEmpty("the days are already there");
			// Tomorrow's pass only extends the horizon.
			RotationGenerator.DaysToAdd(grid, binding, today.AddDays(1), today.AddDays(31), first, null).Should().OnlyContain(d => d > today.AddDays(30));
		}

		[Test]
		public void Exceptions_skip_and_move_days_and_a_changed_pattern_lists_off_pattern_days()
		{
			var grid = Grid(RotationPresets.TwentyFourFortyEight);
			var binding = Bind("A");
			var skipped = new DateTime(2024, 1, 4);
			var moved = new DateTime(2024, 1, 7);
			var exceptions = new List<ShiftDayException>
			{
				new ShiftDayException { ShiftDayExceptionId = 1, Day = skipped, Kind = (int)ShiftDayExceptionKinds.Holiday },
				new ShiftDayException { ShiftDayExceptionId = 2, Day = moved, Kind = (int)ShiftDayExceptionKinds.Moved, MovedToDay = new DateTime(2024, 1, 8) }
			};

			var days = RotationGenerator.ExpectedDays(grid, binding, Anchor, new DateTime(2024, 1, 12), exceptions).ToList();
			days.Should().Equal(new DateTime(2024, 1, 1), new DateTime(2024, 1, 8), new DateTime(2024, 1, 10));

			// The crew moved to B's days: A's future days are off pattern; today's is left alone.
			var existing = new[] { new DateTime(2024, 1, 1), new DateTime(2024, 1, 4), new DateTime(2024, 1, 7) };
			RotationGenerator.OffPatternDays(grid, Bind("B"), new DateTime(2024, 1, 1), existing, null)
				.Should().Equal(new DateTime(2024, 1, 4), new DateTime(2024, 1, 7));
		}

		[Test]
		public void Kelly_staggers_one_group_off_per_tour_and_each_member_every_seventh_tour()
		{
			var grid = Grid(RotationPresets.Kelly);
			var binding = Bind("A");
			var rule = new ReliefRule { ReliefRuleId = 5, EveryNthTour = 7, IsActive = true };
			var members = Enumerable.Range(1, 7).Select(g => new ReliefRuleMember { UserId = "m" + g, ReliefGroup = g }).ToList();

			var relief = ReliefCalculator.ReliefDays(grid, binding, rule, members, Anchor, Anchor.AddDays(3 * 70 - 1), null);
			relief.Should().HaveCount(70, "70 tours, one member off each");
			relief.GroupBy(r => r.Day).Should().OnlyContain(g => g.Count() == 1);
			foreach (var member in members)
			{
				var days = relief.Where(r => r.UserId == member.UserId).Select(r => r.Day).ToList();
				days.Should().HaveCount(10);
				days.Zip(days.Skip(1), (x, y) => (y - x).TotalDays).Should().OnlyContain(gap => gap == 21, "every 7th tour of a 24/48 crew is 21 days apart");
			}

			relief.First().Should().Be(("m1", Anchor), "group 1 takes tour 0");
		}

		[Test]
		public void Kelly_skips_a_skipped_tour_and_follows_a_moved_one()
		{
			var grid = Grid(RotationPresets.Kelly);
			var rule = new ReliefRule { EveryNthTour = 7, IsActive = true };
			var members = new List<ReliefRuleMember> { new ReliefRuleMember { UserId = "m1", ReliefGroup = 1 } };
			var exceptions = new List<ShiftDayException>
			{
				new ShiftDayException { ShiftDayExceptionId = 1, Day = Anchor, Kind = (int)ShiftDayExceptionKinds.Skip },
				new ShiftDayException { ShiftDayExceptionId = 2, Day = Anchor.AddDays(21), Kind = (int)ShiftDayExceptionKinds.Moved, MovedToDay = Anchor.AddDays(22) }
			};

			ReliefCalculator.ReliefDays(grid, Bind("A"), rule, members, Anchor, Anchor.AddDays(30), exceptions)
				.Select(r => r.Day).Should().Equal(Anchor.AddDays(22));
		}

		[Test]
		public void Relief_ignores_members_outside_the_groups_and_inactive_rules()
		{
			var grid = Grid(RotationPresets.Kelly);
			var members = new List<ReliefRuleMember> { new ReliefRuleMember { UserId = "x", ReliefGroup = 9 }, new ReliefRuleMember { UserId = "y", ReliefGroup = 0 } };
			ReliefCalculator.ReliefDays(grid, Bind("A"), new ReliefRule { EveryNthTour = 7, IsActive = true }, members, Anchor, Anchor.AddDays(60), null).Should().BeEmpty();
			ReliefCalculator.ReliefDays(grid, Bind("A"), new ReliefRule { EveryNthTour = 7, IsActive = false },
				new List<ReliefRuleMember> { new ReliefRuleMember { UserId = "m", ReliefGroup = 1 } }, Anchor, Anchor.AddDays(60), null).Should().BeEmpty();
			ReliefCalculator.SuggestGroups(new[] { "a", "b", "c", "d" }, 3).Values.Should().Equal(1, 2, 3, 1);
		}

		[TestCase(0, "A", "W,O,O", RotationGridErrors.CycleOutOfRange)]
		[TestCase(3, "", "W,O,O", RotationGridErrors.NoCrews)]
		[TestCase(3, "A,a", "W,O,O|O,W,O", RotationGridErrors.DuplicateCrew)]
		[TestCase(3, "A,B", "W,O,O", RotationGridErrors.RowCountMismatch)]
		[TestCase(3, "A", "W,O", RotationGridErrors.RowLengthMismatch)]
		[TestCase(3, "A", "W,O,??", RotationGridErrors.BadToken)]
		[TestCase(3, "A", "O,-,", RotationGridErrors.NoWorkDays)]
		[TestCase(3, "A", "w, o ,d", RotationGridErrors.None)]
		public void Grid_validation(int cycle, string crews, string grid, RotationGridErrors expected)
		{
			RotationGrid.Validate(cycle, crews, grid).Should().Be(expected);
		}

		[Test]
		public void A_custom_grid_with_gaps_is_reported_for_the_admin_assist_rule()
		{
			var grid = RotationGrid.Parse(4, "A,B", "W,O,O,O|O,W,O,O");
			grid.GapDays().Should().Equal(2, 3);
			grid.Codes().Should().Equal("W");
		}
	}
}
