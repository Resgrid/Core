using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Workers.Framework.Logic;
using Resgrid.Workers.Framework.Workers.ReportDelivery;

namespace Resgrid.Tests.Workers
{
	/// <summary>
	/// PR #596 review (CR17, CR59): the "Task completion and overdue" delivery (report 18) follows the ERT branch. A refused send is a failed run
	/// that stays retryable (no occurrence log), and a skip whose log cannot be written is a failed run, never an exception out of Process.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class Pr596ForkCReportDeliveryTests
	{
		private const int Dept = 61;

		private bool _previousDoNotBroadcast;
		private ScheduledTask _task;
		private Mock<IScheduledTasksService> _tasks;
		private Mock<IEmailService> _email;
		private Mock<IDepartmentTaskScheduledReportService> _reports;

		[SetUp]
		public void SetUp()
		{
			_previousDoNotBroadcast = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
			_task = new ScheduledTask { ScheduledTaskId = 7, DepartmentId = Dept, UserId = "manager-1", Data = ((int)ReportTypes.DepartmentTaskCompletion).ToString(), TaskType = (int)TaskTypes.ReportDelivery, Active = true };
			_tasks = new Mock<IScheduledTasksService>();
			_tasks.Setup(t => t.CreateScheduleTaskLogAsync(_task, It.IsAny<CancellationToken>())).ReturnsAsync(new ScheduledTaskLog());
			_email = new Mock<IEmailService>();
			_reports = new Mock<IDepartmentTaskScheduledReportService>();
			_reports.Setup(r => r.BuildScheduledAsync(_task)).ReturnsAsync(new EmailNotification { To = "manager@example.test", Subject = "Task completion and overdue", AttachmentName = "r.pdf", AttachmentData = new byte[] { 1 } });
		}

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = _previousDoNotBroadcast;

		private ReportDeliveryLogic Logic() => new ReportDeliveryLogic(_tasks.Object, _email.Object, Mock.Of<IPdfProvider>(), null, Mock.Of<IBusinessOperationsAccessService>(), null, _reports.Object);

		private ReportDeliveryQueueItem Item() => new ReportDeliveryQueueItem { ScheduledTask = _task, Department = new Department { DepartmentId = Dept }, Email = "manager@example.test" };

		[Test]
		public async Task A_refused_send_is_a_failed_run_and_the_occurrence_stays_retryable()
		{
			_email.Setup(e => e.SendReportDeliveryAsync(It.IsAny<EmailNotification>(), Dept, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false);

			var result = await Logic().Process(Item());

			result.Item1.Should().BeFalse("the report was not delivered");
			_tasks.Verify(t => t.CreateScheduleTaskLogAsync(It.IsAny<ScheduledTask>(), It.IsAny<CancellationToken>()), Times.Never, "a logged occurrence is never retried");
		}

		[TestCase(null)]
		[TestCase(false)]
		public async Task A_subscriber_whose_email_is_not_verified_gets_no_report_and_the_occurrence_is_logged(bool? verified)
		{
			// An administrator can type any address when adding a person and then schedule reports to it.
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetProfileByUserIdAsync("manager-1", It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = "manager-1", EmailVerified = verified });
			var logic = new ReportDeliveryLogic(_tasks.Object, _email.Object, Mock.Of<IPdfProvider>(), null, Mock.Of<IBusinessOperationsAccessService>(), null, _reports.Object, profiles.Object);

			var result = await logic.Process(Item());

			result.Item1.Should().BeTrue("a skipped occurrence is not retried");
			_email.Verify(e => e.SendReportDeliveryAsync(It.IsAny<EmailNotification>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_tasks.Verify(t => t.CreateScheduleTaskLogAsync(_task, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_subscriber_with_a_verified_email_gets_the_report()
		{
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetProfileByUserIdAsync("manager-1", It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = "manager-1", EmailVerified = true });
			_email.Setup(e => e.SendReportDeliveryAsync(It.IsAny<EmailNotification>(), Dept, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
			var logic = new ReportDeliveryLogic(_tasks.Object, _email.Object, Mock.Of<IPdfProvider>(), null, Mock.Of<IBusinessOperationsAccessService>(), null, _reports.Object, profiles.Object);

			(await logic.Process(Item())).Item1.Should().BeTrue();
			_email.Verify(e => e.SendReportDeliveryAsync(It.IsAny<EmailNotification>(), Dept, It.IsAny<string>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task A_delivered_report_logs_the_occurrence()
		{
			_email.Setup(e => e.SendReportDeliveryAsync(It.IsAny<EmailNotification>(), Dept, It.Is<string>(u => u.EndsWith("/User/Tasks/Reports")), It.IsAny<string>())).ReturnsAsync(true);

			var result = await Logic().Process(Item());

			result.Item1.Should().BeTrue();
			_tasks.Verify(t => t.CreateScheduleTaskLogAsync(_task, It.IsAny<CancellationToken>()), Times.Once);
		}

		[TestCase(402)]
		[TestCase(403)]
		[TestCase(404)]
		public async Task A_subscriber_who_lost_the_report_is_skipped_and_logged(int status)
		{
			_reports.Setup(r => r.BuildScheduledAsync(_task)).ThrowsAsync(new DepartmentTaskException(status, "PermissionRequired"));

			var result = await Logic().Process(Item());

			result.Item1.Should().BeTrue();
			result.Item2.Should().StartWith("Task report skipped");
			_tasks.Verify(t => t.CreateScheduleTaskLogAsync(_task, It.IsAny<CancellationToken>()), Times.Once);
			_email.VerifyNoOtherCalls();
		}

		[Test]
		public async Task A_skip_whose_log_cannot_be_written_is_a_failed_run_not_an_exception()
		{
			_reports.Setup(r => r.BuildScheduledAsync(_task)).ThrowsAsync(new DepartmentTaskException(403, "SeatRequired"));
			_tasks.Setup(t => t.CreateScheduleTaskLogAsync(_task, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("database unavailable"));

			Tuple<bool, string> result = null;
			await FluentActions.Awaiting(async () => result = await Logic().Process(Item())).Should().NotThrowAsync();

			result.Item1.Should().BeFalse("the skip is retried on a later pass");
			result.Item2.Should().Be("Task report skip could not be logged.");
			_email.VerifyNoOtherCalls();
		}
	}
}
