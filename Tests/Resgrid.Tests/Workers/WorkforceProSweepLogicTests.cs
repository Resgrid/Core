using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Workers
{
	/// <summary>
	/// Worker 103, the Workforce Pro sweep (shifts plan §11.7): pages the task sweep's departments and then the add-on announcer's, one
	/// department at a time; a failing department (or page) is counted and the run goes on; a locked department is deferred.
	/// </summary>
	[TestFixture]
	public class WorkforceProSweepLogicTests
	{
		private Mock<IDepartmentTasksService> _tasks;
		private Mock<IWorkforceProStateAnnouncer> _announcer;

		[SetUp]
		public void SetUp()
		{
			_tasks = new Mock<IDepartmentTasksService>();
			_announcer = new Mock<IWorkforceProStateAnnouncer>();
			_tasks.Setup(x => x.SweepDepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<int>());
			_tasks.Setup(x => x.SweepDepartmentAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DepartmentTaskSweepResult());
			_announcer.Setup(x => x.DepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<int>());
			_announcer.Setup(x => x.SweepDepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<int>());
		}

		private void TaskPages(params List<int>[] pages) => Pages(pages, (after, take, page) =>
			_tasks.Setup(x => x.SweepDepartmentsAsync(after, take)).ReturnsAsync(page));

		private void AddonPages(params List<int>[] pages) => Pages(pages, (after, take, page) =>
		{
			_announcer.Setup(x => x.DepartmentsAsync(after, take)).ReturnsAsync(page);
			// The pay and bid passes page through SweepDepartmentsAsync (the state rows when hosted), the same list here.
			_announcer.Setup(x => x.SweepDepartmentsAsync(after, take)).ReturnsAsync(page);
		});

		/// <summary>Each page is asked for after the previous page's last id, with take 2.</summary>
		private static void Pages(List<int>[] pages, Action<int, int, List<int>> setup)
		{
			var after = 0;
			foreach (var page in pages)
			{
				setup(after, 2, page);
				if (page.Count > 0)
					after = page.Max();
			}
		}

		private Task<WorkforceProSweepRunResult> Run(Func<int, Task<bool>> locked = null, CancellationToken cancellationToken = default) =>
			WorkforceProSweepLogic.Process(_tasks.Object, _announcer.Object, locked, cancellationToken, pageSize: 2);

		[Test]
		public async Task It_pages_through_every_department_and_sums_the_sweeps()
		{
			TaskPages(new List<int> { 1, 2 }, new List<int> { 3, 4 }, new List<int> { 5 });
			_tasks.Setup(x => x.SweepDepartmentAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new DepartmentTaskSweepResult { RemindersSent = 2, Escalations = 1, OverdueRaised = 1, OwnersInactive = 0 });

			var result = await Run();

			foreach (var departmentId in new[] { 1, 2, 3, 4, 5 })
				_tasks.Verify(x => x.SweepDepartmentAsync(departmentId, It.IsAny<CancellationToken>()), Times.Once);
			_tasks.Verify(x => x.SweepDepartmentsAsync(0, 2), Times.Once);
			_tasks.Verify(x => x.SweepDepartmentsAsync(2, 2), Times.Once);
			_tasks.Verify(x => x.SweepDepartmentsAsync(4, 2), Times.Once);
			_tasks.Verify(x => x.SweepDepartmentsAsync(5, It.IsAny<int>()), Times.Never, "a short page is the last one");
			result.TaskDepartments.Should().Be(5);
			result.RemindersSent.Should().Be(10);
			result.Escalations.Should().Be(5);
			result.OverdueRaised.Should().Be(5);
			result.Failures.Should().Be(0);
		}

		[Test]
		public async Task A_full_last_page_asks_once_more_and_stops_on_an_empty_page()
		{
			TaskPages(new List<int> { 7, 9 }, new List<int>());

			var result = await Run();

			_tasks.Verify(x => x.SweepDepartmentsAsync(9, 2), Times.Once);
			result.TaskDepartments.Should().Be(2);
		}

		[Test]
		public async Task One_failing_department_never_stops_the_run()
		{
			TaskPages(new List<int> { 1, 2 }, new List<int> { 3 });
			_tasks.Setup(x => x.SweepDepartmentAsync(2, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("department 2 broke"));
			AddonPages(new List<int> { 2 });
			_announcer.Setup(x => x.AnnounceAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(true);

			var result = await Run();

			_tasks.Verify(x => x.SweepDepartmentAsync(1, It.IsAny<CancellationToken>()), Times.Once);
			_tasks.Verify(x => x.SweepDepartmentAsync(3, It.IsAny<CancellationToken>()), Times.Once);
			_announcer.Verify(x => x.AnnounceAsync(2, It.IsAny<CancellationToken>()), Times.Once, "the announcer runs after a failed task department");
			result.Failures.Should().Be(1);
			result.Announcements.Should().Be(1);
		}

		[Test]
		public async Task The_announcer_pages_its_departments_and_counts_announcements()
		{
			AddonPages(new List<int> { 4, 8 }, new List<int> { 15 });
			_announcer.Setup(x => x.AnnounceAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
			_announcer.Setup(x => x.AnnounceAsync(8, It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_announcer.Setup(x => x.AnnounceAsync(15, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

			var result = await Run();

			_announcer.Verify(x => x.AnnounceAsync(4, It.IsAny<CancellationToken>()), Times.Once);
			_announcer.Verify(x => x.AnnounceAsync(8, It.IsAny<CancellationToken>()), Times.Once);
			_announcer.Verify(x => x.AnnounceAsync(15, It.IsAny<CancellationToken>()), Times.Once);
			_announcer.Verify(x => x.DepartmentsAsync(8, 2), Times.Once);
			result.AddonDepartments.Should().Be(3);
			result.Announcements.Should().Be(1);
			result.Failures.Should().Be(1);
		}

		[Test]
		public async Task A_failing_page_query_ends_that_pass_only()
		{
			_tasks.Setup(x => x.SweepDepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ThrowsAsync(new InvalidOperationException("database down"));
			AddonPages(new List<int> { 6 });
			_announcer.Setup(x => x.AnnounceAsync(6, It.IsAny<CancellationToken>())).ReturnsAsync(true);

			var result = await Run();

			result.Failures.Should().Be(1);
			result.Announcements.Should().Be(1);
			_tasks.Verify(x => x.SweepDepartmentAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_locked_department_is_deferred_and_the_others_swept()
		{
			TaskPages(new List<int> { 1, 2 }, new List<int>());

			var result = await Run(departmentId => Task.FromResult(departmentId == 1));

			_tasks.Verify(x => x.SweepDepartmentAsync(1, It.IsAny<CancellationToken>()), Times.Never);
			_tasks.Verify(x => x.SweepDepartmentAsync(2, It.IsAny<CancellationToken>()), Times.Once);
			result.Deferred.Should().Be(1);
			result.TaskDepartments.Should().Be(1);
			result.Failures.Should().Be(0);
		}

		[Test]
		public async Task A_page_that_does_not_move_forward_ends_the_pass()
		{
			// A misbehaving query that keeps answering the same full page must not loop the worker forever.
			_tasks.Setup(x => x.SweepDepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<int> { 3, 3 });

			var result = await Run();

			_tasks.Verify(x => x.SweepDepartmentAsync(3, It.IsAny<CancellationToken>()), Times.Once);
			_tasks.Verify(x => x.SweepDepartmentsAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Exactly(2));
			result.TaskDepartments.Should().Be(1);
		}

		[Test]
		public async Task Null_answers_are_nothing_to_do()
		{
			_tasks.Setup(x => x.SweepDepartmentsAsync(0, 2)).ReturnsAsync(new List<int> { 1 });
			_tasks.Setup(x => x.SweepDepartmentAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync((DepartmentTaskSweepResult)null);
			_announcer.Setup(x => x.DepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync((List<int>)null);

			var result = await Run();

			result.Failures.Should().Be(0);
			result.TaskDepartments.Should().Be(1);
			result.DidWork.Should().BeFalse();
		}

		[Test]
		public async Task A_requested_cancellation_stops_the_run()
		{
			using var cancellation = new CancellationTokenSource();
			TaskPages(new List<int> { 1, 2 }, new List<int>());
			_tasks.Setup(x => x.SweepDepartmentAsync(1, It.IsAny<CancellationToken>()))
				.Returns(() =>
				{
					cancellation.Cancel();
					return Task.FromException<DepartmentTaskSweepResult>(new OperationCanceledException(cancellation.Token));
				});

			Func<Task> run = () => Run(cancellationToken: cancellation.Token);

			await run.Should().ThrowAsync<OperationCanceledException>();
			_tasks.Verify(x => x.SweepDepartmentAsync(2, It.IsAny<CancellationToken>()), Times.Never);
			_announcer.Verify(x => x.DepartmentsAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task The_bid_pass_runs_every_tick_for_the_addon_departments_defers_locked_ones_and_counts_a_failure()
		{
			// SM8: turn timers run every tick, not only on the hourly pay tick (minute 17 here).
			AddonPages(new List<int> { 4, 5 }, new List<int> { 6 });
			var bids = new Mock<IShiftBidService>();
			var now = new DateTime(2027, 1, 5, 12, 17, 0, DateTimeKind.Utc);
			bids.Setup(b => b.SweepAsync(4, now, It.IsAny<CancellationToken>())).ReturnsAsync(new ShiftBidSweepResult { RoundsOpened = 1, TurnsStarted = 2, TimedOut = 1, RoundsClosed = 1 });
			bids.Setup(b => b.SweepAsync(6, now, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));

			var result = await WorkforceProSweepLogic.Process(_tasks.Object, _announcer.Object, id => Task.FromResult(id == 5), default, pageSize: 2, utcNow: now, bids: bids.Object);

			bids.Verify(b => b.SweepAsync(5, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never, "a locked department waits for the next tick");
			result.BidDepartments.Should().Be(2);
			result.BidRoundsOpened.Should().Be(1);
			result.BidTurnsStarted.Should().Be(2);
			result.BidTimeouts.Should().Be(1);
			result.BidRoundsClosed.Should().Be(1);
			result.Deferred.Should().Be(1);
			result.Failures.Should().Be(1, "one department failing does not stop the others");
			result.DidWork.Should().BeTrue();
		}

		[Test]
		public void The_worker_host_schedules_the_sweep_every_five_minutes_under_id_103()
		{
			var program = FindRepositoryFile(Path.Combine("Workers", "Resgrid.Workers.Console", "Program.cs"));
			if (program == null)
			{
				Assert.Inconclusive("Workers.Console Program.cs not found relative to the test assembly; source-scan check skipped.");
				return;
			}

			var source = File.ReadAllText(program);
			Regex.IsMatch(source, @"new\s+Commands\.WorkforceProSweepCommand\s*\(\s*103\s*\)\s*,\s*Cron\.MinuteIntervals\s*\(\s*5\s*\)").Should()
				.BeTrue("worker 103 (shifts plan §11.7) runs every 5 minutes");
		}

		private static string FindRepositoryFile(string relativePath)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null)
			{
				var candidate = Path.Combine(directory.FullName, relativePath);
				if (File.Exists(candidate))
					return candidate;
				directory = directory.Parent;
			}

			return null;
		}
	}
}
