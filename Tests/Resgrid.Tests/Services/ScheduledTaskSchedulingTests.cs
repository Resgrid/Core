using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// SF-01 / SF-27: drives the staffing and status scheduler path end to end over real 5-minute ticks — the service's
	/// "not yet run on this local day" filter (run logs by department-local day) and then the due window with catch-up —
	/// across ordinary days, midnight, and the DST changes in America/New_York and Europe/Berlin.
	/// </summary>
	[TestFixture]
	public class ScheduledTaskSchedulingTests
	{
		// The same values the staffing and status schedulers use (5 minute 30 second look-ahead, WorkerConfig default catch-up).
		private static readonly TimeSpan LookAhead = new TimeSpan(0, 5, 30);
		private static readonly TimeSpan CatchUp = TimeSpan.FromMinutes(120);

		private const string Eastern = "Eastern Standard Time";
		private const string Pacific = "Pacific Standard Time";
		private const string Berlin = "W. Europe Standard Time";

		private sealed class Scheduler
		{
			public readonly List<ScheduledTaskLog> Logs = new List<ScheduledTaskLog>();
			public readonly ScheduledTasksService Service;

			public Scheduler()
			{
				var logs = new Mock<IScheduledTaskLogsRepository>();
				logs.Setup(x => x.GetAllLogForDateAsync(It.IsAny<DateTime>()))
					.ReturnsAsync((DateTime utcDate) => Logs.Where(l => l.RunDate.Date == utcDate.Date).ToList());

				Service = new ScheduledTasksService(Mock.Of<IScheduledTasksRepository>(), logs.Object, Mock.Of<IDepartmentsService>(), Mock.Of<ICacheProvider>());
			}

			/// <summary>One scheduler pass. A run that the attempt rejects (lock deferral, exception) writes no log, like the logic.</summary>
			public async Task<bool> TickAsync(ScheduledTask task, Department department, DateTime utcNow, Func<DateTime, bool> attemptSucceeds)
			{
				var upcoming = await Service.GetUpcomingScheduledTasksAsync(utcNow, new List<ScheduledTask> { task });

				if (!upcoming.Any(st => st.GetDueOccurrence(department, utcNow, LookAhead, CatchUp).HasValue))
					return false;

				if (attemptSucceeds != null && !attemptSucceeds(utcNow))
					return false;

				Logs.Add(new ScheduledTaskLog { ScheduledTaskId = task.ScheduledTaskId, RunDate = utcNow, Successful = true });
				return true;
			}
		}

		private static ScheduledTask Daily(string time, string zone) => new ScheduledTask
		{
			ScheduledTaskId = 41, DepartmentId = 9, ScheduleType = (int)ScheduleTypes.Weekly, Time = time, Active = true, DepartmentTimeZone = zone,
			TaskType = (int)TaskTypes.DepartmentStaffingReset, AddedOn = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
			Sunday = true, Monday = true, Tuesday = true, Wednesday = true, Thursday = true, Friday = true, Saturday = true
		};

		/// <summary>Ticks every 5 minutes (3 seconds past, like the cron) from <paramref name="fromUtc"/> to <paramref name="toUtc"/>; returns local run times.</summary>
		private static async Task<List<DateTime>> RunAsync(ScheduledTask task, DateTime fromUtc, DateTime toUtc,
			Func<DateTime, bool> tickHappens = null, Func<DateTime, bool> attemptSucceeds = null, Scheduler scheduler = null)
		{
			scheduler ??= new Scheduler();
			var department = new Department { DepartmentId = task.DepartmentId, TimeZone = task.DepartmentTimeZone };
			var runs = new List<DateTime>();

			for (var utc = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc).AddSeconds(3); utc <= toUtc; utc = utc.AddMinutes(5))
			{
				if (tickHappens != null && !tickHappens(utc.TimeConverter(department)))
					continue;

				if (await scheduler.TickAsync(task, department, utc, attemptSucceeds))
					runs.Add(utc.TimeConverter(department));
			}

			return runs;
		}

		private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) => new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc);

		[Test]
		public async Task twenty_four_hour_afternoon_time_runs_once_a_day_at_its_local_time()
		{
			var runs = await RunAsync(Daily("14:00", Eastern), Utc(2026, 11, 23, 0), Utc(2026, 11, 26, 5));

			runs.Should().Equal(new DateTime(2026, 11, 23, 13, 55, 3), new DateTime(2026, 11, 24, 13, 55, 3), new DateTime(2026, 11, 25, 13, 55, 3));
		}

		[Test]
		public async Task twelve_hour_strings_saved_before_the_24_hour_picker_still_run_at_their_time()
		{
			(await RunAsync(Daily("7:30 PM", Eastern), Utc(2026, 11, 23, 5), Utc(2026, 11, 24, 5))).Should().Equal(new DateTime(2026, 11, 23, 19, 25, 3));
			(await RunAsync(Daily("8:30 AM", Eastern), Utc(2026, 11, 23, 5), Utc(2026, 11, 24, 5))).Should().Equal(new DateTime(2026, 11, 23, 8, 25, 3));
			(await RunAsync(Daily("5 PM", Eastern), Utc(2026, 11, 23, 5), Utc(2026, 11, 24, 5))).Should().Equal(new DateTime(2026, 11, 23, 16, 55, 3));
		}

		[Test]
		public async Task zero_fifteen_runs_just_after_midnight_every_day()
		{
			var runs = await RunAsync(Daily("00:15", Eastern), Utc(2026, 11, 23, 4), Utc(2026, 11, 25, 6));

			runs.Should().Equal(new DateTime(2026, 11, 23, 0, 10, 3), new DateTime(2026, 11, 24, 0, 10, 3), new DateTime(2026, 11, 25, 0, 10, 3));
		}

		[Test]
		public async Task midnight_time_runs_on_its_own_weekday_after_midnight_not_the_evening_before()
		{
			var tuesdayOnly = Daily("00:00", Eastern);
			tuesdayOnly.Sunday = tuesdayOnly.Monday = tuesdayOnly.Wednesday = tuesdayOnly.Thursday = tuesdayOnly.Friday = tuesdayOnly.Saturday = false;

			// A full week, Sunday 2026-11-22 to Sunday 2026-11-29 local.
			var runs = await RunAsync(tuesdayOnly, Utc(2026, 11, 22, 5), Utc(2026, 11, 29, 5));

			runs.Should().Equal(new DateTime(2026, 11, 24, 0, 0, 3));
			runs.Single().DayOfWeek.Should().Be(DayOfWeek.Tuesday);
		}

		[Test]
		public async Task evening_run_west_of_utc_is_not_repeated_when_utc_rolls_over()
		{
			// 15:00 PST is 23:00 UTC: at 16:05 PST it is already the next UTC day, but still the same local day.
			var runs = await RunAsync(Daily("15:00", Pacific), Utc(2026, 11, 23, 8), Utc(2026, 11, 26, 8));

			runs.Should().HaveCount(3);
			runs.Select(x => x.Date).Should().OnlyHaveUniqueItems();
			runs.Should().OnlyContain(x => x.TimeOfDay == new TimeSpan(14, 55, 3));
		}

		[Test]
		public async Task service_counts_a_run_on_the_department_local_day_across_two_utc_dates()
		{
			var scheduler = new Scheduler();
			var task = Daily("15:00", Pacific);

			// Ran at 15:00 PST on 2026-11-23 = 23:00 UTC; it is now 20:00 PST the same local day = 04:00 UTC 2026-11-24.
			scheduler.Logs.Add(new ScheduledTaskLog { ScheduledTaskId = task.ScheduledTaskId, RunDate = Utc(2026, 11, 23, 23), Successful = true });
			(await scheduler.Service.GetUpcomingScheduledTasksAsync(Utc(2026, 11, 24, 4), new List<ScheduledTask> { task })).Should().BeEmpty();

			// The next local day it is upcoming again.
			(await scheduler.Service.GetUpcomingScheduledTasksAsync(Utc(2026, 11, 24, 20), new List<ScheduledTask> { task })).Should().ContainSingle();
		}

		[Test]
		public async Task missed_ticks_are_caught_up_late_within_the_bound()
		{
			// Worker down from 13:50 to 14:40 local.
			var runs = await RunAsync(Daily("14:00", Eastern), Utc(2026, 11, 23, 5), Utc(2026, 11, 24, 5),
				tickHappens: local => local.TimeOfDay < new TimeSpan(13, 50, 0) || local.TimeOfDay >= new TimeSpan(14, 40, 0));

			runs.Should().Equal(new DateTime(2026, 11, 23, 14, 40, 3));
		}

		[Test]
		public async Task missed_ticks_are_not_caught_up_beyond_the_bound()
		{
			// Worker down from 13:50 to 16:05 local on the first day only; the next day runs normally.
			var runs = await RunAsync(Daily("14:00", Eastern), Utc(2026, 11, 23, 5), Utc(2026, 11, 25, 5),
				tickHappens: local => local.Date != new DateTime(2026, 11, 23) || local.TimeOfDay < new TimeSpan(13, 50, 0) || local.TimeOfDay >= new TimeSpan(16, 5, 0));

			runs.Should().Equal(new DateTime(2026, 11, 24, 13, 55, 3));
		}

		[Test]
		public async Task lock_deferral_or_failed_attempt_runs_late_once()
		{
			var department = new Department { TimeZone = Eastern };

			// Department locked (or the attempt throws) until 14:20 local.
			var runs = await RunAsync(Daily("14:00", Eastern), Utc(2026, 11, 23, 5), Utc(2026, 11, 24, 5),
				attemptSucceeds: utc => utc.TimeConverter(department).TimeOfDay >= new TimeSpan(14, 20, 0));

			runs.Should().Equal(new DateTime(2026, 11, 23, 14, 20, 3));
		}

		[TestCase("abc")]
		[TestCase("25:00")]
		[TestCase("")]
		[TestCase(null)]
		public async Task unreadable_time_never_runs_and_never_throws(string time)
		{
			var runs = await RunAsync(Daily(time, Eastern), Utc(2026, 11, 23, 5), Utc(2026, 11, 24, 5));

			runs.Should().BeEmpty();
		}

		// ---- DST: each scheduled time runs exactly once on the change day ----

		[TestCase(Eastern, 2026, 3, 8, "01:30", 1, 25)]   // before the jump
		[TestCase(Eastern, 2026, 3, 8, "02:30", 3, 0)]    // 02:00–02:59 does not exist: runs as soon as the clock reads 03:00
		[TestCase(Eastern, 2026, 3, 8, "03:00", 3, 0)]
		[TestCase(Eastern, 2026, 3, 8, "14:00", 13, 55)]
		[TestCase(Berlin, 2026, 3, 29, "02:30", 3, 0)]
		[TestCase(Berlin, 2026, 3, 29, "14:00", 13, 55)]
		public async Task spring_forward_day_runs_each_time_once(string zone, int year, int month, int day, string time, int runHour, int runMinute)
		{
			var task = Daily(time, zone);
			var localDay = new DateTime(year, month, day);
			var runs = await RunAsync(task, Utc(year, month, day, 0).AddDays(-1), Utc(year, month, day, 0).AddDays(2));

			runs.Where(x => x.Date == localDay).Should().Equal(localDay.Add(new TimeSpan(runHour, runMinute, 3)));
			runs.Select(x => x.Date).Should().OnlyHaveUniqueItems();
		}

		[TestCase(Eastern, 2026, 11, 1, "01:30", 1, 25)]  // 01:00–01:59 happens twice: the second pass does not run it again
		[TestCase(Eastern, 2026, 11, 1, "01:00", 0, 55)]
		[TestCase(Eastern, 2026, 11, 1, "14:00", 13, 55)]
		[TestCase(Berlin, 2026, 10, 25, "02:30", 2, 25)]
		[TestCase(Berlin, 2026, 10, 25, "02:00", 1, 55)]
		[TestCase(Berlin, 2026, 10, 25, "14:00", 13, 55)]
		public async Task fall_back_day_runs_each_time_once(string zone, int year, int month, int day, string time, int runHour, int runMinute)
		{
			var task = Daily(time, zone);
			var localDay = new DateTime(year, month, day);
			var runs = await RunAsync(task, Utc(year, month, day, 0).AddDays(-1), Utc(year, month, day, 0).AddDays(2));

			runs.Where(x => x.Date == localDay).Should().Equal(localDay.Add(new TimeSpan(runHour, runMinute, 3)));
			runs.Select(x => x.Date).Should().OnlyHaveUniqueItems();
		}
	}
}
