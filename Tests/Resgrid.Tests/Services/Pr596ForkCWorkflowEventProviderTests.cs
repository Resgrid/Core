using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review (CR82): an in-process (envelope-free) event's run is inserted Pending before it is queued. No durable dispatcher retries
	/// such an event and nothing re-enqueues a Pending run without an envelope, so a refused or failed enqueue closes the run as Failed (visible
	/// in history and the admin health widget) instead of leaving it Pending forever; the event's other workflows still run. Round 2
	/// (IN4735337008): the close is one conditional update that applies only while the run is still Pending (see Pr596ForkDWorkflowRunTests).
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class Pr596ForkCWorkflowEventProviderTests
	{
		// The per-minute and daily trackers are static, keyed by department, so every test takes a department of its own.
		private static int _lastDepartmentId = 960000;

		private int _departmentId;
		private Mock<IWorkflowRepository> _workflows;
		private Mock<IWorkflowRunRepository> _runs;
		private Mock<ISubscriptionsService> _subscriptions;
		private Mock<IProtectedProjectionService> _projection;
		private Mock<IOutboundQueueProvider> _queue;
		private List<WorkflowRun> _inserted;
		private List<WorkflowRun> _updated;
		private EventAggregator _bus;
		private Autofac.IContainer _container;

		[SetUp]
		public void SetUp()
		{
			_departmentId = Interlocked.Increment(ref _lastDepartmentId);
			_workflows = new Mock<IWorkflowRepository>();
			_runs = new Mock<IWorkflowRunRepository>();
			_subscriptions = new Mock<ISubscriptionsService>();
			_projection = new Mock<IProtectedProjectionService>();
			_queue = new Mock<IOutboundQueueProvider>();
			_inserted = new List<WorkflowRun>();
			_updated = new List<WorkflowRun>();

			_runs.Setup(s => s.InsertAsync(It.IsAny<WorkflowRun>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((WorkflowRun run, CancellationToken _, bool _) => { _inserted.Add(run); return run; });
			_runs.Setup(s => s.UpdateAsync(It.IsAny<WorkflowRun>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((WorkflowRun run, CancellationToken _, bool _) => { _updated.Add(run); return run; });
			// The conditional close, as the repository's UPDATE ... WHERE Status = Pending applies it to the stored row.
			_runs.Setup(s => s.TryFailUnqueuedRunAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()))
				.ReturnsAsync((string id, int department, DateTime completedOn) =>
				{
					var stored = _inserted.SingleOrDefault(r => r.WorkflowRunId == id && r.DepartmentId == department);
					if (stored == null || stored.Status != (int)WorkflowRunStatus.Pending)
						return false;
					stored.Status = (int)WorkflowRunStatus.Failed;
					stored.ErrorMessage = WorkflowRunErrors.Unqueued;
					stored.CompletedOn = completedOn;
					return true;
				});
			_projection.Setup(s => s.BuildSafeWorkflowPayloadAsync(_departmentId, It.IsAny<object>())).ReturnsAsync("{}");
			_subscriptions.Setup(s => s.GetCurrentPlanForDepartmentAsync(_departmentId, It.IsAny<bool>())).ReturnsAsync(new Plan { PlanId = (int)Plans.ProfessionalPlanId });

			_container = WorkflowEventProviderScopeTests.Services(_workflows.Object, _runs.Object, Mock.Of<IDepartmentsService>(), _subscriptions.Object, _projection.Object);
			_bus = new EventAggregator();
			_ = new WorkflowEventProvider(_bus, _queue.Object, _container);
		}

		[TearDown]
		public void TearDown() => _container?.Dispose();

		private Workflow[] ActiveWorkflows(int count)
		{
			var workflows = Enumerable.Range(0, count)
				.Select(_ => new Workflow { WorkflowId = Guid.NewGuid().ToString(), DepartmentId = _departmentId, TriggerEventType = (int)WorkflowTriggerEventType.UnitAdded, IsEnabled = true })
				.ToArray();
			_workflows.Setup(s => s.GetAllActiveByDepartmentAndEventTypeAsync(_departmentId, (int)WorkflowTriggerEventType.UnitAdded)).ReturnsAsync(workflows);
			return workflows;
		}

		/// <summary>An in-process event: its listener is async void, but every dependency returns a completed task, so it has finished on return.</summary>
		private void Send() => _bus.SendMessage(new UnitAddedEvent { DepartmentId = _departmentId, Unit = new Unit() });

		[Test]
		public void A_refused_enqueue_closes_the_envelope_free_run_as_failed()
		{
			ActiveWorkflows(1);
			_queue.Setup(s => s.EnqueueWorkflow(It.IsAny<WorkflowQueueItem>())).ReturnsAsync(false);

			Send();

			var run = _inserted.Should().ContainSingle().Subject;
			_runs.Verify(s => s.TryFailUnqueuedRunAsync(run.WorkflowRunId, _departmentId, It.IsAny<DateTime>()), Times.Once);
			_updated.Should().BeEmpty("the close is one conditional update, never the whole row");
			run.Status.Should().Be((int)WorkflowRunStatus.Failed, "nothing re-enqueues a Pending run without an envelope");
			run.ErrorMessage.Should().Be(WorkflowEventProvider.UnqueuedRunError);
			run.CompletedOn.Should().NotBeNull();
		}

		[Test]
		public void A_failed_enqueue_fails_only_its_own_run_and_the_other_workflows_still_run()
		{
			var workflows = ActiveWorkflows(2);
			_queue.Setup(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[0].WorkflowId))).ThrowsAsync(new InvalidOperationException("broker down"));
			_queue.Setup(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[1].WorkflowId))).ReturnsAsync(true);

			Send();

			_inserted.Should().HaveCount(2);
			_inserted.Single(r => r.WorkflowId == workflows[0].WorkflowId).Status.Should().Be((int)WorkflowRunStatus.Failed);
			_inserted.Single(r => r.WorkflowId == workflows[1].WorkflowId).Status.Should().Be((int)WorkflowRunStatus.Pending, "queued: the worker runs it");
			var failedRunId = _inserted.Single(r => r.WorkflowId == workflows[0].WorkflowId).WorkflowRunId;
			var queuedRunId = _inserted.Single(r => r.WorkflowId == workflows[1].WorkflowId).WorkflowRunId;
			_runs.Verify(s => s.TryFailUnqueuedRunAsync(failedRunId, _departmentId, It.IsAny<DateTime>()), Times.Once);
			_runs.Verify(s => s.TryFailUnqueuedRunAsync(queuedRunId, It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
			_updated.Should().BeEmpty();
			_queue.Verify(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[1].WorkflowId)), Times.Once);
		}

		[Test]
		public void An_accepted_enqueue_leaves_the_run_pending_for_the_worker()
		{
			ActiveWorkflows(1);
			_queue.Setup(s => s.EnqueueWorkflow(It.IsAny<WorkflowQueueItem>())).ReturnsAsync(true);

			Send();

			_inserted.Should().ContainSingle().Which.Status.Should().Be((int)WorkflowRunStatus.Pending);
			_updated.Should().BeEmpty();
			_runs.Verify(s => s.TryFailUnqueuedRunAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>()), Times.Never);
		}
	}
}
