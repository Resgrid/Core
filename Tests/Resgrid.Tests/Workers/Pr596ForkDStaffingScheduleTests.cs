using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Workers
{
	/// <summary>
	/// PR #596 review round 2 (fork D), staffing catch-up follow-ups on CR46:
	/// IN4735336996 — a change that ran today and was then deactivated still supersedes an older catch-up (the applied-run history is built
	/// from every staffing task, active or not; only active tasks are upcoming);
	/// R2-22 — two changes at the same time supersede in dispatch order (the occurrence, then the task id), so a retried lower id never
	/// undoes a higher id that already ran at that time.
	/// </summary>
	[TestFixture]
	public sealed class Pr596ForkDStaffingScheduleTests
	{
		private const int Dept = 72;
		private const string Member = "member-1";
		private const int Available = 0;
		private const int Unavailable = 1;
		// 2026-11-23 is a Monday.
		private static readonly DateTime Day = new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);
		private static readonly TimeSpan LookAhead = new TimeSpan(0, 5, 30);
		private static readonly TimeSpan CatchUp = TimeSpan.FromMinutes(60);

		private static ScheduledTask Weekly(int id, string time, TaskTypes type, string data, string userId = Member, bool active = true) => new ScheduledTask
		{
			ScheduledTaskId = id, DepartmentId = Dept, UserId = userId, TaskType = (int)type, Data = data, Active = active, DepartmentTimeZone = "UTC",
			AddedOn = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
			ScheduleType = (int)ScheduleTypes.Weekly, Time = time, Sunday = true, Monday = true, Tuesday = true, Wednesday = true, Thursday = true, Friday = true, Saturday = true
		};

		private static ScheduledTask Staffing(int id, string time, int level, string userId = Member, bool active = true) =>
			Weekly(id, time, TaskTypes.UserStaffingLevel, level.ToString(), userId, active);

		private static Department Department() => new Department { DepartmentId = Dept, TimeZone = "UTC" };

		[Test]
		public void A_retried_lower_id_at_the_same_time_is_superseded_by_the_higher_id_that_ran()
		{
			// Tasks 10 and 20 both at 09:00 (create and edit allow it); dispatch order is 10 then 20. 20 ran and logged, 10 failed and is retried.
			var ten = Staffing(10, "09:00", Available);
			var twenty = Staffing(20, "09:00", Unavailable);

			var items = StaffingScheduleLogic.DueItems(new[] { ten }, new[] { twenty }, new[] { Department() }, Day.AddHours(9).AddMinutes(3), LookAhead, CatchUp);

			items.Single().ScheduledTask.ScheduledTaskId.Should().Be(10);
			items.Single().Superseded.Should().BeTrue("in dispatch order 20 is applied after 10, so 10 would undo it");
		}

		[Test]
		public void A_retried_higher_id_at_the_same_time_still_applies_after_the_lower_id_that_ran()
		{
			var ten = Staffing(10, "09:00", Available);
			var twenty = Staffing(20, "09:00", Unavailable);

			var items = StaffingScheduleLogic.DueItems(new[] { twenty }, new[] { ten }, new[] { Department() }, Day.AddHours(9).AddMinutes(3), LookAhead, CatchUp);

			items.Single().Superseded.Should().BeFalse("20 is the later of the two in dispatch order, as a pass applying both would leave it");
		}

		[Test]
		public void A_retried_reset_at_the_same_time_leaves_the_member_whose_higher_id_change_ran()
		{
			var reset = Weekly(5, "07:00", TaskTypes.DepartmentStaffingReset, "b0", null);
			var change = Staffing(7, "07:00", Unavailable, "changed");

			var items = StaffingScheduleLogic.DueItems(new[] { reset }, new[] { change }, new[] { Department() }, Day.AddHours(7).AddMinutes(3), LookAhead, CatchUp);

			items.Single().Superseded.Should().BeFalse();
			items.Single().SupersededUserIds.Should().BeEquivalentTo(new[] { "changed" });

			// The other way round (the member's change has the lower id): the reset is the later one in dispatch order and applies to everyone.
			var resetAfter = Weekly(9, "07:00", TaskTypes.DepartmentStaffingReset, "b0", null);
			var changeFirst = Staffing(3, "07:00", Unavailable, "changed");
			var after = StaffingScheduleLogic.DueItems(new[] { resetAfter }, new[] { changeFirst }, new[] { Department() }, Day.AddHours(7).AddMinutes(3), LookAhead, CatchUp);
			after.Single().SupersededUserIds.Should().BeEmpty();
		}

		[Test]
		public async Task A_change_deactivated_after_it_ran_still_supersedes_an_older_catch_up()
		{
			// 08:30 Available failed; 09:00 Unavailable ran and was then deactivated. The 09:03 pass retries 08:30 within catch-up.
			var older = Staffing(1, "08:30", Available);
			var newerDeactivated = Staffing(2, "09:00", Unavailable, active: false);
			var written = new List<int>();
			var states = new Mock<IUserStateService>();
			states.Setup(s => s.CreateUserState(Member, Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((string user, int dept, int state, string note, CancellationToken _, bool _) => { written.Add(state); return new UserState(); });
			var scheduled = new Mock<IScheduledTasksService>();
			scheduled.Setup(s => s.CreateScheduleTaskLogAsync(It.IsAny<ScheduledTask>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ScheduledTaskLog());

			var items = StaffingScheduleLogic.DueItems(new[] { older }, new[] { newerDeactivated }, new[] { Department() }, Day.AddHours(9).AddMinutes(3), LookAhead, CatchUp);
			var result = await StaffingScheduleLogic.Process(items.Single(), states.Object, Mock.Of<IDepartmentsService>(), scheduled.Object, Mock.Of<ICustomStateService>(), null);

			items.Single().Superseded.Should().BeTrue();
			result.Item2.Should().StartWith("superseded");
			written.Should().BeEmpty("the member keeps the 09:00 assignment");
		}

		/// <summary>The service split, over a repository that answers like the real one: the active-only read leaves deactivated tasks out.</summary>
		private static ScheduledTasksService Service(List<ScheduledTask> tasks, List<ScheduledTaskLog> logs)
		{
			var repository = new Mock<IScheduledTasksRepository>();
			repository.Setup(r => r.GetAllActiveTasksForTypesAsync(It.IsAny<List<int>>()))
				.ReturnsAsync((List<int> types) => tasks.Where(t => t.Active && types.Contains(t.TaskType)).ToList());
			repository.Setup(r => r.GetAllTasksForTypesAsync(It.IsAny<List<int>>()))
				.ReturnsAsync((List<int> types) => tasks.Where(t => types.Contains(t.TaskType)).ToList());
			var logRepository = new Mock<IScheduledTaskLogsRepository>();
			logRepository.Setup(r => r.GetAllLogForDateAsync(It.IsAny<DateTime>()))
				.ReturnsAsync((DateTime utcDate) => logs.Where(l => l.RunDate.Date == utcDate.Date).ToList());
			return new ScheduledTasksService(repository.Object, logRepository.Object, Mock.Of<IDepartmentsService>(), Mock.Of<ICacheProvider>());
		}

		[Test]
		public async Task The_applied_history_keeps_deactivated_tasks_that_ran_today_but_only_active_tasks_are_upcoming()
		{
			// The service reads the clock itself, so these tasks run every day at noon and the logs are written "now".
			var ranThenDeactivated = Staffing(31, "12:00", Unavailable, active: false);
			var deactivatedNotRun = Staffing(32, "12:00", Available, "someone-else", active: false);
			var activeNotRun = Staffing(33, "12:00", Available, "third");
			var activeRan = Staffing(34, "12:00", Available, "fourth");
			var now = DateTime.UtcNow;
			var logs = new List<ScheduledTaskLog>
			{
				new ScheduledTaskLog { ScheduledTaskId = 31, RunDate = now, Successful = true },
				new ScheduledTaskLog { ScheduledTaskId = 34, RunDate = now, Successful = true }
			};

			var (upcoming, ranToday) = await Service(new List<ScheduledTask> { ranThenDeactivated, deactivatedNotRun, activeNotRun, activeRan }, logs)
				.GetStaffingScheduledTasksForLocalDayAsync();

			ranToday.Select(t => t.ScheduledTaskId).Should().BeEquivalentTo(new[] { 31, 34 }, "a deactivated change that ran today still decides what it supersedes");
			upcoming.Select(t => t.ScheduledTaskId).Should().Equal(new[] { 33 }, "a deactivated schedule never runs again");
		}
	}
}
