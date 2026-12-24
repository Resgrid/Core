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
using Resgrid.Workers.Framework.Workers.ReportDelivery;

namespace Resgrid.Tests.Workers
{
	[TestFixture]
	public class BroadcastStepsTests
	{
		private static BroadcastSteps Steps() => new BroadcastSteps("Call 1", TimeSpan.Zero);

		[Test]
		public async Task A_step_that_keeps_failing_neither_throws_nor_stops_the_steps_after_it()
		{
			var steps = Steps();
			var paged = new List<string>();

			await steps.RunAsync("group 1", () => throw new InvalidOperationException("no such group"));
			await steps.RunAsync("group 2", () => { paged.Add("group 2"); return Task.CompletedTask; });

			(await steps.RetryFailedAsync()).Should().Be(1);
			paged.Should().Equal("group 2");
			steps.Completed.Should().Be(1);
		}

		[Test]
		public async Task Nothing_completed_when_every_step_kept_failing()
		{
			var steps = Steps();

			await steps.RunAsync("recipient 1", () => throw new TimeoutException());
			await steps.RunAsync("recipient 2", () => throw new TimeoutException());

			(await steps.RetryFailedAsync()).Should().Be(2);
			steps.Completed.Should().Be(0, "a message queue may then safely deliver the message again");
		}

		[Test]
		public async Task A_step_that_fails_once_is_run_again_and_one_that_worked_is_not()
		{
			var steps = Steps();
			int good = 0, flaky = 0;

			await steps.RunAsync("good", () => { good++; return Task.CompletedTask; });
			await steps.RunAsync("flaky", () => ++flaky < 2 ? throw new TimeoutException() : Task.CompletedTask);

			(await steps.RetryFailedAsync()).Should().Be(0);
			good.Should().Be(1);
			flaky.Should().Be(2);
		}

		[Test]
		public async Task A_failed_step_gets_a_last_turn_after_the_others()
		{
			var steps = Steps();
			var order = new List<string>();

			await steps.RunAsync("first", () =>
			{
				if (!steps.IsLastPass)
					throw new TimeoutException();

				order.Add("first");
				return Task.CompletedTask;
			});
			await steps.RunAsync("second", () => { order.Add("second"); return Task.CompletedTask; });

			(await steps.RetryFailedAsync()).Should().Be(0);
			order.Should().Equal("second", "first");
		}

		[Test]
		public async Task Steps_that_fail_inside_a_step_on_the_last_turn_are_counted_and_do_not_throw()
		{
			var steps = Steps();

			await steps.RunAsync("group", async () =>
			{
				if (!steps.IsLastPass)
					throw new TimeoutException();

				await steps.RunAsync("member", () => throw new TimeoutException());
			});

			(await steps.RetryFailedAsync()).Should().Be(1);
		}
	}

	[TestFixture]
	public class CallPruneDueTests
	{
		private static readonly DateTime Now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

		[Test]
		public void A_scheduled_call_not_dispatched_yet_is_not_pruned_however_long_ago_it_was_typed_in()
		{
			var call = new Call { LoggedOn = Now.AddDays(-10), DispatchOn = Now.AddDays(2), HasBeenDispatched = false };

			CallPruneLogic.IsDue(call, 60, Now).Should().BeFalse();
		}

		[Test]
		public void A_scheduled_call_ages_from_its_dispatch_time()
		{
			var call = new Call { LoggedOn = Now.AddDays(-10), DispatchOn = Now.AddMinutes(-30), HasBeenDispatched = true };

			CallPruneLogic.IsDue(call, 60, Now).Should().BeFalse();
			CallPruneLogic.IsDue(call, 60, Now.AddMinutes(31)).Should().BeTrue();
		}

		[Test]
		public void An_ordinary_call_ages_from_when_it_was_logged()
		{
			CallPruneLogic.IsDue(new Call { LoggedOn = Now.AddMinutes(-61) }, 60, Now).Should().BeTrue();
			CallPruneLogic.IsDue(new Call { LoggedOn = Now.AddMinutes(-59) }, 60, Now).Should().BeFalse();
		}
	}

	[TestFixture, NonParallelizable]
	public class ScheduledReportAndJobTests
	{
		private const string Eastern = "Eastern Standard Time";

		[TestCase(true)]
		[TestCase(false)]
		public async Task A_report_counts_as_delivered_only_when_its_email_was_accepted(bool accepted)
		{
			var doNotBroadcast = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
			try
			{
				var task = new ScheduledTask { ScheduledTaskId = 5, DepartmentId = 77, UserId = "u1", Data = "4", Active = true };
				var tasks = new Mock<IScheduledTasksService>();
				var email = new Mock<IEmailService>();
				email.Setup(e => e.SendReportDeliveryAsync(It.IsAny<EmailNotification>(), 77, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(accepted);
				var reports = new Mock<IChecklistScheduledReportService>();
				reports.Setup(r => r.BuildAsync(task)).ReturnsAsync(new EmailNotification { To = "u1@example.org", Subject = "Report" });
				var logic = new ReportDeliveryLogic(tasks.Object, email.Object, Mock.Of<IPdfProvider>(), reports.Object, Mock.Of<IBusinessOperationsAccessService>());

				var result = await logic.Process(new ReportDeliveryQueueItem { ScheduledTask = task, Department = new Department { DepartmentId = 77 } });

				result.Item1.Should().Be(accepted);
				tasks.Verify(t => t.CreateScheduleTaskLogAsync(task, It.IsAny<CancellationToken>()), Times.Exactly(accepted ? 1 : 0));
			}
			finally
			{
				Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = doNotBroadcast;
			}
		}

		private static ScheduledTask Report(int id) => new ScheduledTask
		{
			ScheduledTaskId = id, DepartmentId = 9, ScheduleType = (int)ScheduleTypes.Weekly, Time = "08:00", Active = true, DepartmentTimeZone = Eastern,
			TaskType = (int)TaskTypes.ReportDelivery, AddedOn = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
			Sunday = true, Monday = true, Tuesday = true, Wednesday = true, Thursday = true, Friday = true, Saturday = true
		};

		[Test]
		public async Task A_report_already_delivered_today_is_not_offered_again()
		{
			var repository = new Mock<IScheduledTasksRepository>();
			repository.Setup(r => r.GetAllUpcomingOrRecurringReportDeliveryTasksAsync()).ReturnsAsync(new List<ScheduledTask> { Report(1), Report(2) });
			var logs = new Mock<IScheduledTaskLogsRepository>();
			var ranOn = DateTime.UtcNow;
			logs.Setup(l => l.GetAllLogForDateAsync(It.IsAny<DateTime>()))
				.ReturnsAsync((DateTime day) => day.Date == ranOn.Date
					? new List<ScheduledTaskLog> { new ScheduledTaskLog { ScheduledTaskId = 1, RunDate = ranOn, Successful = true } }
					: new List<ScheduledTaskLog>());
			var service = new ScheduledTasksService(repository.Object, logs.Object, Mock.Of<IDepartmentsService>(), Mock.Of<ICacheProvider>());

			var due = await service.GetAllUpcomingOrRecurringReportDeliveryTasksAsync();

			due.Select(t => t.ScheduledTaskId).Should().Equal(2);
		}

		[TestCase(TaskTypes.DepartmentStaffingReset)]
		[TestCase(TaskTypes.DepartmentStatusReset)]
		public async Task Removing_a_departments_reset_job_keeps_the_one_of_another_department_with_the_same_manager(TaskTypes type)
		{
			ScheduledTask Job(int id, int departmentId) => new ScheduledTask { ScheduledTaskId = id, DepartmentId = departmentId, UserId = "manager", TaskType = (int)type };
			var jobs = new List<ScheduledTask> { Job(1, 9), Job(2, 10), Job(3, 0) };
			var repository = new Mock<IScheduledTasksRepository>();
			repository.Setup(r => r.GetAllAsync()).ReturnsAsync(() => jobs.ToList());
			repository.Setup(r => r.DeleteAsync(It.IsAny<ScheduledTask>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ScheduledTask job, CancellationToken _) => jobs.Remove(job));
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(9, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = 9, ManagingUserId = "manager" });
			var service = new ScheduledTasksService(repository.Object, Mock.Of<IScheduledTaskLogsRepository>(), departments.Object, Mock.Of<ICacheProvider>());

			if (type == TaskTypes.DepartmentStaffingReset)
				await service.DeleteDepartmentStaffingResetJobAsync(9);
			else
				await service.DeleteDepartmentStatusResetJob(9);

			jobs.Select(j => j.ScheduledTaskId).Should().Equal(2);
		}
	}
}
