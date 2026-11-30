using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review round 2 (fork D), IN4735337008: a false from the envelope-free enqueue is not proof the message was refused (a publish
	/// can fail after the broker took it, and this queue sends without publisher confirmation). So the run is closed as Failed only while it
	/// is still Pending, by one conditional update that never overwrites a worker's progress; and a worker that does receive the message may
	/// still claim the run on its first attempt (Failed with <see cref="WorkflowRunErrors.Unqueued"/>), which clears that error. The claim of a
	/// checklist-family run (TryStartChecklistRunAsync) is proven against a real database in Pr596ForkDWorkflowRunDatabaseTests.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class Pr596ForkDWorkflowRunTests
	{
		// The per-minute and daily trackers are static, keyed by department, so every test takes a department of its own.
		private static int _lastDepartmentId = 970000;

		private int _departmentId;
		private Mock<IWorkflowRepository> _workflows;
		private Mock<IWorkflowRunRepository> _runs;
		private Mock<IOutboundQueueProvider> _queue;
		private List<WorkflowRun> _inserted;
		private EventAggregator _bus;
		private Autofac.IContainer _container;

		[SetUp]
		public void SetUp()
		{
			_departmentId = Interlocked.Increment(ref _lastDepartmentId);
			_workflows = new Mock<IWorkflowRepository>();
			_runs = new Mock<IWorkflowRunRepository>();
			_queue = new Mock<IOutboundQueueProvider>();
			_inserted = new List<WorkflowRun>();

			_runs.Setup(s => s.InsertAsync(It.IsAny<WorkflowRun>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((WorkflowRun run, CancellationToken _, bool _) => { _inserted.Add(run); return run; });
			// The conditional close as the repository's UPDATE ... WHERE Status = Pending applies it to the stored row.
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

			var subscriptions = new Mock<ISubscriptionsService>();
			subscriptions.Setup(s => s.GetCurrentPlanForDepartmentAsync(_departmentId, It.IsAny<bool>())).ReturnsAsync(new Plan { PlanId = (int)Plans.ProfessionalPlanId });
			var projection = new Mock<IProtectedProjectionService>();
			projection.Setup(s => s.BuildSafeWorkflowPayloadAsync(_departmentId, It.IsAny<object>())).ReturnsAsync("{}");

			_container = WorkflowEventProviderScopeTests.Services(_workflows.Object, _runs.Object, Mock.Of<IDepartmentsService>(), subscriptions.Object, projection.Object);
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
		public void A_run_a_worker_already_claimed_is_not_overwritten_when_the_send_reports_failure_afterwards()
		{
			var workflows = ActiveWorkflows(2);
			// The broker took the first message and a worker claimed and finished the run before the publish reported failure (channel disposal threw).
			_queue.Setup(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[0].WorkflowId)))
				.ReturnsAsync((WorkflowQueueItem q) =>
				{
					var claimed = _inserted.Single(r => r.WorkflowRunId == q.WorkflowRunId);
					claimed.Status = (int)WorkflowRunStatus.Completed;
					return false;
				});
			_queue.Setup(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[1].WorkflowId))).ReturnsAsync(true);

			Send();

			var first = _inserted.Single(r => r.WorkflowId == workflows[0].WorkflowId);
			first.Status.Should().Be((int)WorkflowRunStatus.Completed, "the worker's outcome stands");
			first.ErrorMessage.Should().BeNull();
			_runs.Verify(s => s.UpdateAsync(It.IsAny<WorkflowRun>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never, "the stale inserted row is never written back");
			_queue.Verify(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[1].WorkflowId)), Times.Once);
		}

		[Test]
		public void A_close_that_cannot_be_written_is_logged_and_the_other_workflows_still_run()
		{
			var workflows = ActiveWorkflows(2);
			_queue.Setup(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[0].WorkflowId))).ReturnsAsync(false);
			_queue.Setup(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[1].WorkflowId))).ReturnsAsync(true);
			_runs.Setup(s => s.TryFailUnqueuedRunAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>())).ThrowsAsync(new TimeoutException());

			Send();

			_inserted.Single(r => r.WorkflowId == workflows[0].WorkflowId).Status.Should().Be((int)WorkflowRunStatus.Pending, "the failed close leaves the run as it was");
			_queue.Verify(s => s.EnqueueWorkflow(It.Is<WorkflowQueueItem>(q => q.WorkflowId == workflows[1].WorkflowId)), Times.Once);
		}

		[Test]
		public async Task A_worker_that_receives_an_unqueued_runs_message_runs_it_and_clears_the_unqueued_error()
		{
			const int department = 42;
			var workflow = new Workflow { WorkflowId = Guid.NewGuid().ToString("D"), DepartmentId = department, TriggerEventType = (int)WorkflowTriggerEventType.UnitAdded, IsEnabled = true };
			var stored = new WorkflowRun
			{
				WorkflowRunId = Guid.NewGuid().ToString("D"), WorkflowId = workflow.WorkflowId, DepartmentId = department, TriggerEventType = workflow.TriggerEventType,
				Status = (int)WorkflowRunStatus.Failed, ErrorMessage = WorkflowRunErrors.Unqueued, CompletedOn = DateTime.UtcNow, AttemptNumber = 1, InputPayload = "{}"
			};
			var workflows = new Mock<IWorkflowRepository>();
			workflows.Setup(s => s.GetByIdAsync(workflow.WorkflowId)).ReturnsAsync(workflow);
			var runs = new Mock<IWorkflowRunRepository>();
			runs.Setup(s => s.GetByIdAsync(stored.WorkflowRunId)).ReturnsAsync(() => new WorkflowRun
			{
				WorkflowRunId = stored.WorkflowRunId, WorkflowId = stored.WorkflowId, DepartmentId = stored.DepartmentId, TriggerEventType = stored.TriggerEventType,
				Status = stored.Status, ErrorMessage = stored.ErrorMessage, CompletedOn = stored.CompletedOn, AttemptNumber = stored.AttemptNumber, InputPayload = stored.InputPayload
			});
			var writes = new List<(int Status, string Error, DateTime? CompletedOn)>();
			runs.Setup(s => s.UpdateAsync(It.IsAny<WorkflowRun>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((WorkflowRun run, CancellationToken _, bool _) => { writes.Add((run.Status, run.ErrorMessage, run.CompletedOn)); return run; });
			var steps = new Mock<IWorkflowStepRepository>();
			steps.Setup(s => s.GetAllByWorkflowIdAsync(workflow.WorkflowId)).ReturnsAsync(new List<WorkflowStep>());
			var context = new Mock<IWorkflowTemplateContextBuilder>();
			context.Setup(s => s.BuildContextAsync(department, It.IsAny<WorkflowTriggerEventType>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new object());
			var service = new WorkflowService(workflows.Object, steps.Object, Mock.Of<IWorkflowCredentialRepository>(), runs.Object,
				Mock.Of<IWorkflowRunLogRepository>(), Mock.Of<IWorkflowDailyUsageRepository>(), Mock.Of<IEncryptionService>(), Mock.Of<IWorkflowActionExecutorFactory>(),
				context.Object, Mock.Of<ISubscriptionsService>(), Mock.Of<IRecordsExportService>());

			var run = await service.ExecuteWorkflowAsync(workflow.WorkflowId, "{}", department, string.Empty, attemptNumber: 1, existingRunId: stored.WorkflowRunId);

			run.Status.Should().Be((int)WorkflowRunStatus.Completed);
			run.ErrorMessage.Should().BeNull("the run did run: the unqueued error no longer describes it");
			writes.First().Should().Be(((int)WorkflowRunStatus.Running, (string)null, (DateTime?)null), "a running run carries neither the error nor a completion time");
		}
	}
}
