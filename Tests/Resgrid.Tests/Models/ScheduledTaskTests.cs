using System;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;

namespace Resgrid.Tests.Models
{
	[TestFixture]
	public class ScheduledTaskTests
	{
		[Test]
		public void TestWhenShouldJobBeRunPMtoPM()
		{
			var task = new ScheduledTask();
			task.ScheduleType = (int)ScheduleTypes.Weekly;
			task.Sunday = true;
			task.Monday = true;
			task.Tuesday = true;
			task.Wednesday = true;
			task.Thursday = true;
			task.Friday = true;
			task.Saturday = true;
			task.Time = "7:30 PM";

			var testingDateTime = new DateTime(2013, 7, 21, 21, 2, 44, DateTimeKind.Local);

			var dateTime = task.WhenShouldJobBeRun(testingDateTime);

			dateTime.HasValue.Should().BeTrue();
			dateTime.Value.Hour.Should().Be(19);
			dateTime.Value.Minute.Should().Be(30);
			dateTime.Value.Second.Should().Be(0);
			dateTime.Value.Day.Should().Be(21);
			dateTime.Value.Month.Should().Be(7);
			dateTime.Value.Year.Should().Be(2013);
		}

		[Test]
		public void TestWhenShouldJobBeRunAMtoAM()
		{
			var task = new ScheduledTask();
			task.ScheduleType = (int)ScheduleTypes.Weekly;
			task.Sunday = true;
			task.Monday = true;
			task.Tuesday = true;
			task.Wednesday = true;
			task.Thursday = true;
			task.Friday = true;
			task.Saturday = true;
			task.Time = "8:30 AM";

			var testingDateTime = new DateTime(2013, 7, 21, 6, 2, 44, DateTimeKind.Local);

			var dateTime = task.WhenShouldJobBeRun(testingDateTime);

			dateTime.HasValue.Should().BeTrue();
			dateTime.Value.Hour.Should().Be(8);
			dateTime.Value.Minute.Should().Be(30);
			dateTime.Value.Second.Should().Be(0);
			dateTime.Value.Day.Should().Be(21);
			dateTime.Value.Month.Should().Be(7);
			dateTime.Value.Year.Should().Be(2013);
		}

		[Test]
		public void TestWhenShouldJobBeRunAMtoPM()
		{
			var task = new ScheduledTask();
			task.ScheduleType = (int)ScheduleTypes.Weekly;
			task.Sunday = true;
			task.Monday = true;
			task.Tuesday = true;
			task.Wednesday = true;
			task.Thursday = true;
			task.Friday = true;
			task.Saturday = true;
			task.Time = "8:45 PM";

			var testingDateTime = new DateTime(2013, 7, 21, 6, 2, 1, DateTimeKind.Local);

			var dateTime = task.WhenShouldJobBeRun(testingDateTime);

			dateTime.HasValue.Should().BeTrue();
			dateTime.Value.Hour.Should().Be(20);
			dateTime.Value.Minute.Should().Be(45);
			dateTime.Value.Second.Should().Be(0);
			dateTime.Value.Day.Should().Be(21);
			dateTime.Value.Month.Should().Be(7);
			dateTime.Value.Year.Should().Be(2013);
		}

		[Test]
		public void TestWhenShouldJobBeRunPMtoAM()
		{
			var task = new ScheduledTask();
			task.ScheduleType = (int)ScheduleTypes.Weekly;
			task.Sunday = true;
			task.Monday = true;
			task.Tuesday = true;
			task.Wednesday = true;
			task.Thursday = true;
			task.Friday = true;
			task.Saturday = true;
			task.Time = "6:15 AM";

			var testingDateTime = new DateTime(2013, 7, 21, 19, 59, 59, DateTimeKind.Local);

			var dateTime = task.WhenShouldJobBeRun(testingDateTime);

			dateTime.HasValue.Should().BeTrue();
			dateTime.Value.Hour.Should().Be(6);
			dateTime.Value.Minute.Should().Be(15);
			dateTime.Value.Second.Should().Be(0);
			dateTime.Value.Day.Should().Be(21);
			dateTime.Value.Month.Should().Be(7);
			dateTime.Value.Year.Should().Be(2013);
		}

		// ---- SF-01: one tolerant parser for every picker and every stored format ----

		[TestCase("14:00", 14, 0)]
		[TestCase("9:30", 9, 30)]
		[TestCase("09:30", 9, 30)]
		[TestCase("00:15", 0, 15)]
		[TestCase("0:15", 0, 15)]
		[TestCase("23:59", 23, 59)]
		[TestCase(" 14:00 ", 14, 0)]
		[TestCase("14:00:00", 14, 0)]
		[TestCase("9.30", 9, 30)]
		[TestCase("1430", 14, 30)]
		[TestCase("0015", 0, 15)]
		[TestCase("930", 9, 30)]
		[TestCase("17", 17, 0)]
		[TestCase("5", 5, 0)]
		[TestCase("7:30 PM", 19, 30)]
		[TestCase("07:30 PM", 19, 30)]
		[TestCase("7:30 pm", 19, 30)]
		[TestCase("7:30PM", 19, 30)]
		[TestCase("7:30pm", 19, 30)]
		[TestCase("7:30:00 PM", 19, 30)]
		[TestCase("8:30 AM", 8, 30)]
		[TestCase("08:30 am", 8, 30)]
		[TestCase("8:30AM", 8, 30)]
		[TestCase("5 PM", 17, 0)]
		[TestCase("5 pm", 17, 0)]
		[TestCase("5pm", 17, 0)]
		[TestCase("5 p.m.", 17, 0)]
		[TestCase("5 P.M.", 17, 0)]
		[TestCase("5 p. m.", 17, 0)]
		[TestCase("5 a.m.", 5, 0)]
		[TestCase("530pm", 17, 30)]
		[TestCase("12:00 AM", 0, 0)]
		[TestCase("12:30 AM", 0, 30)]
		[TestCase("12 AM", 0, 0)]
		[TestCase("12:00 PM", 12, 0)]
		[TestCase("12:45 PM", 12, 45)]
		[TestCase("12 PM", 12, 0)]
		[TestCase("00:15 AM", 0, 15)]
		[TestCase("14:00 PM", 14, 0)]
		[TestCase("7:30 PM", 19, 30)]
		[TestCase("7:30 PM", 19, 30)]
		public void TryParseTimeOfDay_reads_every_format(string value, int hour, int minute)
		{
			ScheduledTask.TryParseTimeOfDay(value, out var timeOfDay).Should().BeTrue();
			timeOfDay.Should().Be(new TimeSpan(hour, minute, 0));
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("   ")]
		[TestCase("abc")]
		[TestCase("PM")]
		[TestCase("24:00")]
		[TestCase("25:00")]
		[TestCase("12:60")]
		[TestCase("7:3")]
		[TestCase(":30")]
		[TestCase("13:00 AM")]
		[TestCase("0 PM")]
		[TestCase("12345")]
		[TestCase("7:30 XM")]
		[TestCase("-1:00")]
		[TestCase("7:30:75")]
		[TestCase("spam")]
		public void TryParseTimeOfDay_rejects_garbage(string value)
		{
			ScheduledTask.TryParseTimeOfDay(value, out var timeOfDay).Should().BeFalse();
			timeOfDay.Should().Be(TimeSpan.Zero);
		}

		// Digits of other scripts match .NET's \d but not Int32.Parse: these must read as unreadable, never throw (PR #598).
		[TestCase("١:00")]
		[TestCase("١٤:٣٠")]
		[TestCase("１４:00")]
		[TestCase("१०")]
		[TestCase("١٤٣٠")]
		[TestCase("٥ PM")]
		public void TryParseTimeOfDay_rejects_non_ascii_digits_without_throwing(string value)
		{
			Action parse = () => ScheduledTask.TryParseTimeOfDay(value, out _);
			parse.Should().NotThrow();

			ScheduledTask.TryParseTimeOfDay(value, out var timeOfDay).Should().BeFalse();
			timeOfDay.Should().Be(TimeSpan.Zero);
		}

		[Test]
		public void NormalizeTime_keeps_a_non_ascii_digit_time_as_stored()
		{
			ScheduledTask.NormalizeTime("١:00").Should().Be("١:00");
		}

		private static ScheduledTask EveryDay(string time) => new ScheduledTask
		{
			ScheduledTaskId = 1, ScheduleType = (int)ScheduleTypes.Weekly, Time = time, Active = true,
			Sunday = true, Monday = true, Tuesday = true, Wednesday = true, Thursday = true, Friday = true, Saturday = true
		};

		private static ScheduledTask OnlyOn(DayOfWeek day, string time) => new ScheduledTask
		{
			ScheduledTaskId = 2, ScheduleType = (int)ScheduleTypes.Weekly, Time = time, Active = true,
			Sunday = day == DayOfWeek.Sunday, Monday = day == DayOfWeek.Monday, Tuesday = day == DayOfWeek.Tuesday, Wednesday = day == DayOfWeek.Wednesday,
			Thursday = day == DayOfWeek.Thursday, Friday = day == DayOfWeek.Friday, Saturday = day == DayOfWeek.Saturday
		};

		[Test]
		public void WhenShouldJobBeRun_24_hour_afternoon_time_runs_that_afternoon_not_hour_26()
		{
			// 2026-11-23 is a Monday.
			EveryDay("14:00").WhenShouldJobBeRun(new DateTime(2026, 11, 23, 13, 56, 10)).Should().Be(new DateTime(2026, 11, 23, 14, 0, 0));
		}

		[Test]
		public void WhenShouldJobBeRun_24_hour_morning_time_runs_in_the_morning_not_12_hours_late()
		{
			EveryDay("09:30").WhenShouldJobBeRun(new DateTime(2026, 11, 23, 8, 0, 0)).Should().Be(new DateTime(2026, 11, 23, 9, 30, 0));
		}

		[Test]
		public void WhenShouldJobBeRun_00_15_runs_just_after_midnight_not_at_noon()
		{
			EveryDay("00:15").WhenShouldJobBeRun(new DateTime(2026, 11, 23, 0, 5, 0)).Should().Be(new DateTime(2026, 11, 23, 0, 15, 0));
		}

		[TestCase("12:00 AM", 0)]
		[TestCase("12:00 PM", 12)]
		public void WhenShouldJobBeRun_12_AM_is_midnight_and_12_PM_is_noon(string time, int hour)
		{
			EveryDay(time).WhenShouldJobBeRun(new DateTime(2026, 11, 23, 6, 0, 0)).Should().Be(new DateTime(2026, 11, 23, hour, 0, 0));
		}

		[Test]
		public void WhenShouldJobBeRun_result_has_no_leftover_seconds_or_milliseconds()
		{
			EveryDay("7:30 PM").WhenShouldJobBeRun(new DateTime(2026, 11, 23, 19, 2, 44, 517)).Should().Be(new DateTime(2026, 11, 23, 19, 30, 0, 0));
		}

		[Test]
		public void WhenShouldJobBeRun_in_the_last_hour_a_midnight_time_is_the_coming_midnight_on_that_days_weekday()
		{
			var mondayLate = new DateTime(2026, 11, 23, 23, 40, 0);

			OnlyOn(DayOfWeek.Tuesday, "00:15").WhenShouldJobBeRun(mondayLate).Should().Be(new DateTime(2026, 11, 24, 0, 15, 0));
			OnlyOn(DayOfWeek.Monday, "00:15").WhenShouldJobBeRun(mondayLate).Should().BeNull("Tuesday's 00:15 is not on a Monday schedule");
			OnlyOn(DayOfWeek.Tuesday, "12:00 AM").WhenShouldJobBeRun(mondayLate).Should().Be(new DateTime(2026, 11, 24, 0, 0, 0));
		}

		[Test]
		public void WhenShouldJobBeRun_uses_the_weekday_of_the_occurrence()
		{
			var tuesdayJustAfterMidnight = new DateTime(2026, 11, 24, 0, 1, 0);

			OnlyOn(DayOfWeek.Tuesday, "00:05").WhenShouldJobBeRun(tuesdayJustAfterMidnight).Should().Be(new DateTime(2026, 11, 24, 0, 5, 0));
			OnlyOn(DayOfWeek.Monday, "00:05").WhenShouldJobBeRun(tuesdayJustAfterMidnight).Should().BeNull();
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("abc")]
		[TestCase("25:00")]
		public void WhenShouldJobBeRun_unreadable_time_does_not_run_and_does_not_throw(string time)
		{
			var task = EveryDay(time);

			FluentActions.Invoking(() => task.WhenShouldJobBeRun(new DateTime(2026, 11, 23, 12, 0, 0))).Should().NotThrow();
			task.WhenShouldJobBeRun(new DateTime(2026, 11, 23, 12, 0, 0)).Should().BeNull();
			task.GetDueOccurrence(new DateTime(2026, 11, 23, 12, 0, 0), TimeSpan.FromMinutes(6), TimeSpan.FromHours(24)).Should().BeNull();
		}

		// ---- SF-27: due window with a bounded catch-up on the department's local day ----

		private static readonly TimeSpan LookAhead = new TimeSpan(0, 5, 30);
		private static readonly TimeSpan CatchUp = TimeSpan.FromHours(2);

		[Test]
		public void GetDueOccurrence_picks_up_a_time_within_the_look_ahead()
		{
			var task = EveryDay("14:00");

			task.GetDueOccurrence(new DateTime(2026, 11, 23, 13, 55, 2), LookAhead, CatchUp).Should().Be(new DateTime(2026, 11, 23, 14, 0, 0));
			task.GetDueOccurrence(new DateTime(2026, 11, 23, 13, 50, 2), LookAhead, CatchUp).Should().BeNull("10 minutes ahead is the next pass's job");
		}

		[Test]
		public void GetDueOccurrence_catches_up_a_missed_time_within_the_bound()
		{
			var task = EveryDay("14:00");

			task.GetDueOccurrence(new DateTime(2026, 11, 23, 14, 0, 4), LookAhead, CatchUp).Should().Be(new DateTime(2026, 11, 23, 14, 0, 0));
			task.GetDueOccurrence(new DateTime(2026, 11, 23, 15, 59, 0), LookAhead, CatchUp).Should().Be(new DateTime(2026, 11, 23, 14, 0, 0));
		}

		[Test]
		public void GetDueOccurrence_does_not_catch_up_beyond_the_bound()
		{
			var task = EveryDay("14:00");

			task.GetDueOccurrence(new DateTime(2026, 11, 23, 16, 0, 1), LookAhead, CatchUp).Should().BeNull();
			task.GetDueOccurrence(new DateTime(2026, 11, 23, 14, 0, 4), LookAhead, TimeSpan.Zero).Should().BeNull("catch-up 0 turns it off");
			task.GetDueOccurrence(new DateTime(2026, 11, 23, 14, 0, 4), LookAhead, TimeSpan.FromMinutes(-5)).Should().BeNull("a negative bound is no catch-up");
		}

		[Test]
		public void GetDueOccurrence_never_crosses_the_local_day()
		{
			var task = EveryDay("00:02");

			task.GetDueOccurrence(new DateTime(2026, 11, 23, 23, 58, 0), LookAhead, CatchUp).Should().BeNull("Tuesday's 00:02 runs on Tuesday");
			task.GetDueOccurrence(new DateTime(2026, 11, 24, 0, 0, 30), LookAhead, CatchUp).Should().Be(new DateTime(2026, 11, 24, 0, 2, 0));

			var lateEvening = EveryDay("23:58");
			lateEvening.GetDueOccurrence(new DateTime(2026, 11, 24, 0, 3, 0), LookAhead, CatchUp).Should().BeNull("Monday's 23:58 is not caught up on Tuesday");
		}

		[Test]
		public void GetDueOccurrence_checks_the_weekday_of_the_current_local_day_at_midnight()
		{
			var tuesdayOnly = OnlyOn(DayOfWeek.Tuesday, "00:00");

			tuesdayOnly.GetDueOccurrence(new DateTime(2026, 11, 24, 0, 0, 20), LookAhead, CatchUp).Should().Be(new DateTime(2026, 11, 24, 0, 0, 0));
			tuesdayOnly.GetDueOccurrence(new DateTime(2026, 11, 23, 23, 55, 20), LookAhead, CatchUp).Should().BeNull();
			tuesdayOnly.GetDueOccurrence(new DateTime(2026, 11, 25, 0, 0, 20), LookAhead, CatchUp).Should().BeNull("Wednesday");
		}

		[Test]
		public void GetDueOccurrence_does_not_catch_up_a_time_from_before_the_task_was_added()
		{
			var task = EveryDay("14:00");
			var now = new DateTime(2026, 11, 23, 14, 30, 0);

			task.GetDueOccurrence(now, LookAhead, CatchUp, addedOnLocal: new DateTime(2026, 11, 23, 14, 20, 0)).Should().BeNull();
			task.GetDueOccurrence(now, LookAhead, CatchUp, addedOnLocal: new DateTime(2026, 11, 23, 13, 0, 0)).Should().Be(new DateTime(2026, 11, 23, 14, 0, 0));
			task.GetDueOccurrence(new DateTime(2026, 11, 23, 13, 56, 0), LookAhead, CatchUp, addedOnLocal: new DateTime(2026, 11, 23, 13, 55, 0))
				.Should().Be(new DateTime(2026, 11, 23, 14, 0, 0), "an upcoming time still runs");
		}

		[Test]
		public void GetDueOccurrence_specific_date_runs_on_its_day_within_the_window()
		{
			var task = new ScheduledTask { ScheduleType = (int)ScheduleTypes.SpecifcDateTime, SpecifcDate = new DateTime(2026, 11, 23, 14, 0, 0) };

			task.GetDueOccurrence(new DateTime(2026, 11, 23, 13, 56, 0), LookAhead, CatchUp).Should().Be(new DateTime(2026, 11, 23, 14, 0, 0));
			task.GetDueOccurrence(new DateTime(2026, 11, 23, 15, 0, 0), LookAhead, CatchUp).Should().Be(new DateTime(2026, 11, 23, 14, 0, 0));
			task.GetDueOccurrence(new DateTime(2026, 11, 24, 14, 0, 0), LookAhead, CatchUp).Should().BeNull();
			new ScheduledTask { ScheduleType = (int)ScheduleTypes.SpecifcDateTime }.GetDueOccurrence(new DateTime(2026, 11, 23, 14, 0, 0), LookAhead, CatchUp).Should().BeNull();
		}

		[Test]
		public void GetDueOccurrence_for_a_department_reads_the_tick_and_added_on_in_the_department_zone()
		{
			var department = new Department { TimeZone = "America/New_York" };
			var task = EveryDay("14:00");
			task.AddedOn = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

			// 18:57 UTC is 13:57 EST.
			task.GetDueOccurrence(department, new DateTime(2026, 11, 23, 18, 57, 0, DateTimeKind.Utc), LookAhead, CatchUp).Should().Be(new DateTime(2026, 11, 23, 14, 0, 0));
			// Added at 19:20 UTC (14:20 EST), after the time had passed: not caught up at 14:30 EST.
			task.AddedOn = new DateTime(2026, 11, 23, 19, 20, 0, DateTimeKind.Utc);
			task.GetDueOccurrence(department, new DateTime(2026, 11, 23, 19, 30, 0, DateTimeKind.Utc), LookAhead, CatchUp).Should().BeNull();
		}

		// ---- Stored 12-hour times shown and saved as the 24-hour "HH:mm" the H:i time pickers read ----

		[TestCase("7:30 PM", "19:30")]
		[TestCase("12:00 AM", "00:00")]
		[TestCase("12:45 PM", "12:45")]
		[TestCase("5 PM", "17:00")]
		[TestCase("9:00", "09:00")]
		[TestCase("19:30", "19:30")]
		[TestCase("not a time", "not a time")]
		[TestCase(null, null)]
		public void NormalizeTime_returns_the_pickers_twenty_four_hour_format(string time, string expected)
		{
			ScheduledTask.NormalizeTime(time).Should().Be(expected);
		}

		// The window StaffingScheduleTask and StatusScheduleTask pick a run time up in.
		private static bool InScheduleWorkerWindow(DateTime? runTime, DateTime now)
		{
			return runTime.HasValue && runTime.Value >= now && runTime.Value <= now.AddMinutes(5).AddSeconds(30);
		}

		// US Eastern changed clocks on 2026-03-08 (02:00 EST to 03:00 EDT) and 2026-11-01 (02:00 EDT to 01:00 EST). The
		// worker converts UTC now to the department's wall clock and the run lands on that wall clock, not an hour off.
		[TestCase(2026, 3, 8, 17, 57, "14:00", 14, 0)]
		[TestCase(2026, 3, 8, 17, 57, "2:00 PM", 14, 0)]
		[TestCase(2026, 3, 8, 12, 57, "09:00", 9, 0)]
		[TestCase(2026, 11, 1, 18, 57, "14:00", 14, 0)]
		[TestCase(2026, 11, 1, 10, 57, "06:00", 6, 0)]
		[TestCase(2026, 11, 2, 4, 57, "00:00", 0, 0)]
		public void WhenShouldJobBeRun_runs_on_the_departments_wall_clock_on_a_dst_day(int year, int month, int day, int utcHour, int utcMinute, string time, int runHour, int runMinute)
		{
			var department = new Department { TimeZone = "Eastern Standard Time" };
			var localNow = new DateTime(year, month, day, utcHour, utcMinute, 0, DateTimeKind.Utc).TimeConverter(department);

			var runTime = EveryDay(time).WhenShouldJobBeRun(localNow);

			runTime.Should().NotBeNull();
			runTime.Value.TimeOfDay.Should().Be(new TimeSpan(runHour, runMinute, 0));
			InScheduleWorkerWindow(runTime, localNow).Should().BeTrue();
		}
	}
}
