using System;
using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Shifts SM1 time model (shifts plan §4.2, SF-16, SF-18, D9): start minute plus wall-clock duration, instants computed in the department's
	/// zone, elapsed hours from the instants, across spring and fall clock changes in US, EU and southern-hemisphere zones.
	/// </summary>
	[TestFixture]
	public class ShiftTimesTests
	{
		private static Department Dept(string zone) => new Department { DepartmentId = 1, TimeZone = zone };

		private static Shift Shift(int startMinute, int durationMinutes) =>
			new Shift { ShiftId = 1, DepartmentId = 1, StartMinuteOfDay = startMinute, DurationMinutes = durationMinutes };

		[TestCase("07:00", "19:00", null, 420, 720)]
		[TestCase("19:00", "07:00", null, 1140, 720)]
		[TestCase("07:00", null, 48, 420, 2880)]
		[TestCase("07:00", null, null, 420, 1440)]
		[TestCase("07:00", "07:00", null, 420, 1440)]
		[TestCase("7:30 PM", "7:30 AM", null, 1170, 720)]
		public void Legacy_text_resolves_to_start_minute_and_duration(string start, string end, int? hours, int expectedStart, int expectedDuration)
		{
			var shift = new Shift { StartTime = start, EndTime = end, Hours = hours };

			ShiftTimes.Resolve(shift).Should().Be((expectedStart, expectedDuration));
		}

		[Test]
		public void Stored_columns_win_over_the_text()
		{
			var shift = new Shift { StartTime = "07:00", EndTime = "19:00", StartMinuteOfDay = 360, DurationMinutes = 4320 };

			ShiftTimes.Resolve(shift).Should().Be((360, 4320));
		}

		[Test]
		public void Invalid_columns_fall_back_to_the_text()
		{
			var shift = new Shift { StartTime = "07:00", EndTime = "19:00", StartMinuteOfDay = 1440, DurationMinutes = 0 };

			ShiftTimes.Resolve(shift).Should().Be((420, 720));
		}

		[Test]
		public void Posted_duration_wins_over_the_end_time()
		{
			ShiftTimes.TryNormalize("07:00", "19:00", 2880, out var start, out var duration).Should().Be(ShiftTimeErrors.None);
			start.Should().Be(420);
			duration.Should().Be(2880);
		}

		[TestCase(null, "19:00", null, ShiftTimeErrors.StartTimeInvalid)]
		[TestCase("nonsense", "19:00", null, ShiftTimeErrors.StartTimeInvalid)]
		[TestCase("07:00", "later", null, ShiftTimeErrors.EndTimeInvalid)]
		[TestCase("07:00", null, 0, ShiftTimeErrors.DurationOutOfRange)]
		[TestCase("07:00", null, 20161, ShiftTimeErrors.DurationOutOfRange)]
		public void Bad_times_are_refused(string start, string end, int? duration, ShiftTimeErrors expected)
		{
			ShiftTimes.TryNormalize(start, end, duration, out _, out _).Should().Be(expected);
		}

		[Test]
		public void Apply_writes_columns_and_text_in_the_department_style()
		{
			var shift = new Shift();

			ShiftTimes.Apply(shift, 1170, 720, false);
			shift.StartMinuteOfDay.Should().Be(1170);
			shift.DurationMinutes.Should().Be(720);
			shift.StartTime.Should().Be("7:30 PM");
			shift.EndTime.Should().Be("7:30 AM");

			ShiftTimes.Apply(shift, 420, 2880, true);
			shift.StartTime.Should().Be("07:00");
			shift.EndTime.Should().Be("07:00");
		}

		[Test]
		public void A_24_hour_tour_over_the_US_spring_change_is_23_elapsed_hours()
		{
			// 2026-03-08 02:00 EST -> 03:00 EDT.
			var (start, end) = ShiftTimes.ComputeUtcWindow(new DateTime(2026, 3, 7), Shift(420, 1440), Dept("Eastern Standard Time"));

			start.Should().Be(new DateTime(2026, 3, 7, 12, 0, 0, DateTimeKind.Utc));
			end.Should().Be(new DateTime(2026, 3, 8, 11, 0, 0, DateTimeKind.Utc));
			ShiftTimes.ElapsedHours(start, end).Should().Be(23m);
			ShiftTimes.CrossesClockChange(start, end, 1440).Should().BeTrue();
		}

		[Test]
		public void A_24_hour_tour_over_the_US_fall_change_is_25_elapsed_hours()
		{
			// 2026-11-01 02:00 EDT -> 01:00 EST.
			var (start, end) = ShiftTimes.ComputeUtcWindow(new DateTime(2026, 10, 31), Shift(420, 1440), Dept("Eastern Standard Time"));

			ShiftTimes.ElapsedHours(start, end).Should().Be(25m);
		}

		[Test]
		public void A_24_hour_tour_over_the_EU_spring_and_fall_changes()
		{
			var berlin = Dept("W. Europe Standard Time");

			// 2026-03-29 02:00 CET -> 03:00 CEST; 2026-10-25 03:00 CEST -> 02:00 CET.
			var spring = ShiftTimes.ComputeUtcWindow(new DateTime(2026, 3, 28), Shift(480, 1440), berlin);
			var fall = ShiftTimes.ComputeUtcWindow(new DateTime(2026, 10, 24), Shift(480, 1440), berlin);

			ShiftTimes.ElapsedHours(spring.StartUtc, spring.EndUtc).Should().Be(23m);
			ShiftTimes.ElapsedHours(fall.StartUtc, fall.EndUtc).Should().Be(25m);
		}

		[Test]
		public void A_24_hour_tour_over_the_southern_hemisphere_changes()
		{
			var sydney = Dept("AUS Eastern Standard Time");

			// 2026-04-05 03:00 AEDT -> 02:00 AEST (ends, 25 h); 2026-10-04 02:00 AEST -> 03:00 AEDT (starts, 23 h).
			var autumn = ShiftTimes.ComputeUtcWindow(new DateTime(2026, 4, 4), Shift(420, 1440), sydney);
			var spring = ShiftTimes.ComputeUtcWindow(new DateTime(2026, 10, 3), Shift(420, 1440), sydney);

			ShiftTimes.ElapsedHours(autumn.StartUtc, autumn.EndUtc).Should().Be(25m);
			ShiftTimes.ElapsedHours(spring.StartUtc, spring.EndUtc).Should().Be(23m);
		}

		[TestCase(1440, 24)]
		[TestCase(2880, 48)]
		[TestCase(4320, 72)]
		public void Long_tours_away_from_a_clock_change_run_their_full_length(int duration, int hours)
		{
			var (start, end) = ShiftTimes.ComputeUtcWindow(new DateTime(2026, 6, 1), Shift(420, duration), Dept("Eastern Standard Time"));

			ShiftTimes.ElapsedHours(start, end).Should().Be(hours);
			ShiftTimes.CrossesClockChange(start, end, duration).Should().BeFalse();
		}

		[Test]
		public void A_tour_starting_on_the_leap_day_eve_ends_on_the_leap_day()
		{
			var (start, end) = ShiftTimes.ComputeUtcWindow(new DateTime(2028, 2, 28), Shift(420, 1440), Dept("UTC"));

			start.Should().Be(new DateTime(2028, 2, 28, 7, 0, 0, DateTimeKind.Utc));
			end.Should().Be(new DateTime(2028, 2, 29, 7, 0, 0, DateTimeKind.Utc));
		}

		[Test]
		public void Stored_instants_win_over_the_shift_times()
		{
			var frozen = new ShiftDay
			{
				Day = new DateTime(2026, 6, 1),
				StartsOnUtc = new DateTime(2026, 6, 1, 6, 0, 0),
				EndsOnUtc = new DateTime(2026, 6, 1, 18, 0, 0)
			};

			var (start, end) = ShiftTimes.UtcWindow(frozen, Shift(420, 1440), Dept("UTC"));

			start.Should().Be(new DateTime(2026, 6, 1, 6, 0, 0, DateTimeKind.Utc));
			end.Should().Be(new DateTime(2026, 6, 1, 18, 0, 0, DateTimeKind.Utc));
			start.Kind.Should().Be(DateTimeKind.Utc);
		}

		[Test]
		public void The_occurrence_local_window_reads_stored_instants_in_the_department_zone()
		{
			// Started at 07:00-19:00 EDT (11:00-23:00 UTC) before the shift was edited to 09:00-17:00.
			var frozen = new ShiftDay { Day = new DateTime(2026, 6, 1), StartsOnUtc = new DateTime(2026, 6, 1, 11, 0, 0), EndsOnUtc = new DateTime(2026, 6, 1, 23, 0, 0) };
			var shift = Shift(540, 480);

			ShiftTimes.OccurrenceLocalWindow(frozen, shift, Dept("Eastern Standard Time")).Should()
				.Be((new DateTime(2026, 6, 1, 7, 0, 0), new DateTime(2026, 6, 1, 19, 0, 0)));

			// The department can come from the shift.
			shift.Department = Dept("Eastern Standard Time");
			ShiftTimes.OccurrenceLocalWindow(frozen, shift, null).End.Should().Be(new DateTime(2026, 6, 1, 19, 0, 0));
		}

		[Test]
		public void The_occurrence_local_window_uses_the_shift_times_without_a_valid_pair_or_a_department()
		{
			var shift = Shift(540, 480);
			var legacy = new ShiftDay { Day = new DateTime(2026, 6, 1) };
			var backwards = new ShiftDay { Day = new DateTime(2026, 6, 1), StartsOnUtc = new DateTime(2026, 6, 1, 23, 0, 0), EndsOnUtc = new DateTime(2026, 6, 1, 11, 0, 0) };
			var stored = new ShiftDay { Day = new DateTime(2026, 6, 1), StartsOnUtc = new DateTime(2026, 6, 1, 11, 0, 0), EndsOnUtc = new DateTime(2026, 6, 1, 23, 0, 0) };
			var expected = (new DateTime(2026, 6, 1, 9, 0, 0), new DateTime(2026, 6, 1, 17, 0, 0));

			ShiftTimes.OccurrenceLocalWindow(legacy, shift, Dept("Eastern Standard Time")).Should().Be(expected);
			ShiftTimes.OccurrenceLocalWindow(backwards, shift, Dept("Eastern Standard Time")).Should().Be(expected);
			ShiftTimes.OccurrenceLocalWindow(stored, shift, null).Should().Be(expected, "no zone to read the instants in");
		}

		[Test]
		public void A_day_without_instants_is_computed_and_can_be_stamped()
		{
			var day = new ShiftDay { Day = new DateTime(2026, 6, 1) };

			ShiftTimes.Stamp(day, Shift(1140, 720), Dept("UTC"));

			day.StartsOnUtc.Should().Be(new DateTime(2026, 6, 1, 19, 0, 0));
			day.EndsOnUtc.Should().Be(new DateTime(2026, 6, 2, 7, 0, 0));
		}

		[Test]
		public void Look_back_covers_the_longest_shift()
		{
			ShiftTimes.LookBackDays(new List<Shift> { Shift(420, 720) }).Should().Be(2);
			ShiftTimes.LookBackDays(new List<Shift> { Shift(420, 720), Shift(420, 5760) }).Should().Be(6, "a 96-hour day from 07:00 runs into its fifth date");
			ShiftTimes.LookBackDays(null).Should().Be(2);
		}

		[Test]
		public void The_shift_day_window_reads_the_minute_columns()
		{
			var shift = Shift(420, 2880);
			shift.StartTime = "07:00";
			shift.EndTime = "07:00";

			var (start, end) = ShiftTimeWindow.GetWindow(new DateTime(2026, 6, 1), shift);

			start.Should().Be(new DateTime(2026, 6, 1, 7, 0, 0));
			end.Should().Be(new DateTime(2026, 6, 3, 7, 0, 0), "the text alone would say 24 hours");
		}

		[Test]
		public void Length_labels()
		{
			ShiftTimes.DescribeLength(1440).Should().Be("24 h");
			ShiftTimes.DescribeLength(630).Should().Be("10 h 30 m");
		}
	}
}
