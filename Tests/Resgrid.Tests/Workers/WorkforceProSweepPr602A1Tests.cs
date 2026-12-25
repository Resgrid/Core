using System;
using System.Collections.Generic;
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
	/// <summary>PR #602 review pass (fork A1): rounds the bid sweep could not move on fail worker 103's run, with the counts of the rounds it did.</summary>
	[TestFixture]
	public class WorkforceProSweepPr602A1Tests
	{
		[Test]
		public async Task Rounds_the_bid_sweep_could_not_move_on_count_as_failures_of_the_run()
		{
			var tasks = new Mock<IDepartmentTasksService>();
			tasks.Setup(x => x.SweepDepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<int>());
			var announcer = new Mock<IWorkforceProStateAnnouncer>();
			announcer.Setup(x => x.DepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<int>());
			announcer.Setup(x => x.DepartmentsAsync(0, 2)).ReturnsAsync(new List<int> { 4 });
			announcer.Setup(x => x.SweepDepartmentsAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<int>());
			announcer.Setup(x => x.SweepDepartmentsAsync(0, 2)).ReturnsAsync(new List<int> { 4 });
			var now = new DateTime(2027, 1, 5, 12, 17, 0, DateTimeKind.Utc);
			var bids = new Mock<IShiftBidService>();
			bids.Setup(b => b.SweepAsync(4, now, It.IsAny<CancellationToken>())).ReturnsAsync(new ShiftBidSweepResult { TimedOut = 1, TurnsStarted = 1, Failed = 2 });

			var result = await WorkforceProSweepLogic.Process(tasks.Object, announcer.Object, null, default, pageSize: 2, utcNow: now, bids: bids.Object);

			result.BidDepartments.Should().Be(1);
			result.BidTimeouts.Should().Be(1);
			result.BidTurnsStarted.Should().Be(1);
			result.Failures.Should().Be(2, "the service went on with the department's other rounds and reported the ones it could not move on");
		}
	}
}
