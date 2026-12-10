using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public class CallRenumberJobServiceTests
	{
		private readonly Mock<ICallRenumberJobsRepository> _jobs = new();
		private readonly Mock<ICallNumberingService> _numbering = new();
		private readonly Mock<IAuthorizationService> _authorization = new();
		private readonly Mock<IUnitOfWork> _unit = new();

		[SetUp]
		public void Reset()
		{
			_jobs.Reset();
			_numbering.Reset();
			_authorization.Reset();
			_unit.Reset();
		}

		[Test]
		public async Task A_revoked_actor_cannot_apply_a_previously_queued_job()
		{
			var job = PendingJob();
			var worker = Worker(job);
			_authorization.Setup(s => s.CanUserModifyDepartmentAsync("admin", 17)).ReturnsAsync(false);

			(await worker.ProcessNextAsync(default)).Should().BeTrue();

			_numbering.Verify(n => n.ApplyQueuedRenumberAsync(It.IsAny<CallRenumberJob>(), It.IsAny<CancellationToken>()), Times.Never);
			_jobs.Verify(j => j.SaveProgressAsync(It.Is<CallRenumberJob>(p => p.State == CallRenumberJobState.Denied), default), Times.Once);
		}

		[TestCase(false, CallRenumberJobState.Canceled), TestCase(true, CallRenumberJobState.Denied), NonParallelizable]
		public async Task Reassignment_rechecks_the_switch_and_the_approvers_active_membership(bool enabled, CallRenumberJobState expected)
		{
			var previous = WorkerConfig.CallNumberReassignmentEnabled;
			try
			{
				WorkerConfig.CallNumberReassignmentEnabled = enabled;
				var job = PendingJob();
				job.IsReassignment = true;
				job.ApprovedOn = DateTime.UtcNow;
				_authorization.Setup(a => a.CanUserModifyDepartmentAsync("admin", 17)).ReturnsAsync(true);
				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetDepartmentByIdAsync(17, true)).ReturnsAsync(new Department
				{
					DepartmentId = 17,
					Members = [new DepartmentMember { UserId = "admin", IsAdmin = true, IsDisabled = true }]
				});
				var worker = Worker(job, departments.Object);

				(await worker.ProcessNextAsync(default)).Should().BeTrue();
				_numbering.Verify(n => n.ApplyQueuedRenumberAsync(It.IsAny<CallRenumberJob>(), default), Times.Never);
				_jobs.Verify(j => j.SaveProgressAsync(It.Is<CallRenumberJob>(p => p.State == expected), default), Times.Once);
			}
			finally { WorkerConfig.CallNumberReassignmentEnabled = previous; }
		}

		[Test]
		public async Task A_committed_rewrite_advances_to_durable_cache_refresh()
		{
			var job = PendingJob();
			var worker = Worker(job);
			_authorization.Setup(s => s.CanUserModifyDepartmentAsync("admin", 17)).ReturnsAsync(true);
			_numbering.Setup(s => s.ApplyQueuedRenumberAsync(job, default))
				.ReturnsAsync(new CallNumberRenumberResult { Renumbered = true, Calls = 5, Changed = 4 });

			(await worker.ProcessNextAsync(default)).Should().BeTrue();

			_jobs.Verify(j => j.SaveProgressAsync(It.Is<CallRenumberJob>(p => p.JobId == job.JobId &&
				p.State == CallRenumberJobState.Refreshing && p.Changed == 4 && !p.FinishedOn.HasValue), default), Times.Once);
			_unit.Verify(u => u.CommitChanges(), Times.Once);
		}

		[Test, NonParallelizable]
		public async Task A_legacy_transfer_without_recorded_approval_requires_a_new_review()
		{
			var enabled = WorkerConfig.CallNumberReassignmentEnabled;
			try
			{
				WorkerConfig.CallNumberReassignmentEnabled = true;
				var job = PendingJob();
				job.IsReassignment = true;
				var worker = Worker(job);

				(await worker.ProcessNextAsync(default)).Should().BeTrue();

				_numbering.Verify(n => n.ApplyQueuedRenumberAsync(It.IsAny<CallRenumberJob>(), default), Times.Never);
				_jobs.Verify(j => j.AppendAuditAsync(17, job.JobId, "admin", "Stale", null, default), Times.Once);
			}
			finally { WorkerConfig.CallNumberReassignmentEnabled = enabled; }
		}

		[Test, NonParallelizable]
		public async Task Failed_client_delivery_resumes_after_committed_projection_and_previous_delivery()
		{
			var enabled = SystemBehaviorConfig.CacheEnabled;
			try
			{
				SystemBehaviorConfig.CacheEnabled = true;
				var job = PendingJob();
				job.State = CallRenumberJobState.Refreshing;
				var call = new Call { DepartmentId = 17, CallId = 26, Number = "26-1", IsDeleted = true };
				var calls = new Mock<ICallsRepository>();
				calls.Setup(c => c.GetByIdAsync(26)).ReturnsAsync(call);
				var cache = new Mock<ICacheProvider>();
				cache.Setup(c => c.SetStringAsync("CallNumberVersion_26", job.JobId.ToString("N"), It.IsAny<TimeSpan>())).ReturnsAsync(true);
				var search = new Mock<ISearchProjectionService>();
				var events = new Mock<IEventAggregator>();
				var nextCall = new Call { DepartmentId = 17, CallId = 27 };
				calls.Setup(c => c.GetByIdAsync(27)).ReturnsAsync(nextCall);
				cache.Setup(c => c.SetStringAsync("CallNumberVersion_27", job.JobId.ToString("N"), It.IsAny<TimeSpan>())).ReturnsAsync(true);
				events.Setup(e => e.SendMessageAsync(new CallNumberChangedEvent(17, 27, job.JobId)))
					.ThrowsAsync(new InvalidOperationException("Client delivery temporarily unavailable."));
				var persisted = job;
				_jobs.Setup(j => j.LockNextAsync(It.IsAny<DateTime>(), default)).ReturnsAsync(() => persisted);
				_jobs.Setup(j => j.SaveProgressAsync(It.IsAny<CallRenumberJob>(), default))
					.Callback((CallRenumberJob progress, CancellationToken _) => persisted = progress)
					.Returns(Task.CompletedTask);
				_jobs.Setup(j => j.GetChangesAsync(17, job.JobId, 0, 50, default))
					.ReturnsAsync([new CallNumberChange { CallId = 26 }, new CallNumberChange { CallId = 27 }]);
				_jobs.Setup(j => j.GetChangesAsync(17, job.JobId, 0, 1, default)).ReturnsAsync([new CallNumberChange { CallId = 26 }]);
				_jobs.Setup(j => j.GetChangesAsync(17, job.JobId, 26, 1, default)).ReturnsAsync([new CallNumberChange { CallId = 27 }]);
				var worker = new CallRenumberJobService(_jobs.Object, _numbering.Object, _unit.Object, _authorization.Object,
					calls.Object, cache.Object, search.Object, events: events.Object);

				(await worker.ProcessNextAsync(default)).Should().BeTrue();
				persisted.LastProjectedCallId.Should().Be(27);
				persisted.LastNotifiedCallId.Should().Be(0);
				events.Verify(e => e.SendMessageAsync(It.IsAny<CallNumberChangedEvent>()), Times.Never);

				(await worker.ProcessNextAsync(default)).Should().BeTrue();
				persisted.LastNotifiedCallId.Should().Be(26);
				(await worker.ProcessNextAsync(default)).Should().BeTrue();
				(await worker.ProcessNextAsync(default)).Should().BeTrue();
				persisted.LastNotifiedCallId.Should().Be(26);

				events.Verify(e => e.SendMessageAsync(new CallNumberChangedEvent(17, 26, job.JobId)), Times.Once);
				events.Verify(e => e.SendMessageAsync(new CallNumberChangedEvent(17, 27, job.JobId)), Times.Exactly(2));
				search.Verify(s => s.ProjectCallForMaintenanceAsync(call, default), Times.Once);
				cache.Verify(c => c.SetStringAsync("CallNumberVersion_26", job.JobId.ToString("N"), It.IsAny<TimeSpan>()), Times.Once);
				_numbering.Verify(n => n.ApplyQueuedRenumberAsync(It.IsAny<CallRenumberJob>(), default), Times.Never);
				_jobs.Verify(j => j.SaveProgressAsync(It.IsAny<CallRenumberJob>(), default), Times.Exactly(2));
				_jobs.Verify(j => j.RecordFailureAsync(persisted, It.IsAny<DateTime>(), default), Times.Exactly(2));
			}
			finally { SystemBehaviorConfig.CacheEnabled = enabled; }
		}

		[Test]
		public async Task A_legacy_refresh_treats_its_committed_projection_cursor_as_delivered()
		{
			var job = PendingJob();
			job.State = CallRenumberJobState.Refreshing;
			job.LastProjectedCallId = 26;
			job.LastNotifiedCallId = null;
			_jobs.Setup(j => j.LockNextAsync(It.IsAny<DateTime>(), default)).ReturnsAsync(job);
			_jobs.Setup(j => j.GetChangesAsync(17, job.JobId, 26, 50, default)).ReturnsAsync([]);
			var events = new Mock<IEventAggregator>();
			var worker = new CallRenumberJobService(_jobs.Object, _numbering.Object, _unit.Object, _authorization.Object,
				Mock.Of<ICallsRepository>(), Mock.Of<ICacheProvider>(), Mock.Of<ISearchProjectionService>(), events: events.Object);

			(await worker.ProcessNextAsync(default)).Should().BeTrue();

			events.Verify(e => e.SendMessageAsync(It.IsAny<CallNumberChangedEvent>()), Times.Never);
			_jobs.Verify(j => j.SaveProgressAsync(It.Is<CallRenumberJob>(p => p.State == CallRenumberJobState.Completed
				&& p.LastNotifiedCallId == 26), default), Times.Once);
		}

		[Test]
		public async Task A_failed_worker_rolls_back_its_write_and_records_a_retry()
		{
			var job = PendingJob();
			var worker = Worker(job);
			_authorization.Setup(s => s.CanUserModifyDepartmentAsync("admin", 17)).ReturnsAsync(true);
			_numbering.Setup(s => s.ApplyQueuedRenumberAsync(job, default)).ThrowsAsync(new InvalidOperationException("Write interrupted."));

			(await worker.ProcessNextAsync(default)).Should().BeTrue();

			_unit.Verify(u => u.DiscardChanges(), Times.Once);
			_unit.Verify(u => u.CommitChanges(), Times.Once);
			_jobs.Verify(j => j.RecordFailureAsync(job, It.IsAny<DateTime>(), default), Times.Once);
		}

		private CallRenumberJobService Worker(CallRenumberJob job, IDepartmentsService departments = null)
		{
			_jobs.Setup(j => j.LockNextAsync(It.IsAny<DateTime>(), default)).ReturnsAsync(job);
			var activeDepartments = new Mock<IDepartmentsService>();
			activeDepartments.Setup(d => d.GetDepartmentByIdAsync(17, true))
				.ReturnsAsync(new Department { DepartmentId = 17, ManagingUserId = "admin" });
			return new CallRenumberJobService(_jobs.Object, _numbering.Object, _unit.Object, _authorization.Object,
				Mock.Of<ICallsRepository>(), Mock.Of<ICacheProvider>(), Mock.Of<ISearchProjectionService>(),
				departments ?? activeDepartments.Object);
		}

		private static CallRenumberJob PendingJob() => new()
		{
			DepartmentId = 17, UserId = "admin", JobId = Guid.NewGuid(), State = CallRenumberJobState.Queued,
			ExpiresOn = DateTime.UtcNow.AddMinutes(5)
		};
	}
}
