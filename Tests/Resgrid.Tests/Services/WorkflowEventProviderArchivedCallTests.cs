using System;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #598: an archived call (saved already closed, states 1-7) still raises CallAddedEvent, but Call Added workflows only run
	/// for live calls (owner decision 2026-12-06).
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class WorkflowEventProviderArchivedCallTests
	{
		[TestCase(CallStates.Closed)]
		[TestCase(CallStates.Cancelled)]
		[TestCase(CallStates.Unfounded)]
		[TestCase(CallStates.Founded)]
		[TestCase(CallStates.Minor)]
		[TestCase(CallStates.Transferred)]
		[TestCase(CallStates.FalseAlarm)]
		public void An_archived_call_does_not_start_call_added_workflows(CallStates state)
		{
			var departmentId = 910000 + new Random().Next(9999);
			var workflows = new Mock<IWorkflowRepository>();
			var bus = Provider(workflows);

			bus.SendMessage(new CallAddedEvent { DepartmentId = departmentId, Call = new Call { CallId = 5, DepartmentId = departmentId, State = (int)state } });

			// The skip happens in the listener before any work is handed off, so nothing can still be running here.
			workflows.Verify(s => s.GetAllActiveByDepartmentAndEventTypeAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task A_live_call_still_starts_call_added_workflows()
		{
			var departmentId = 920000 + new Random().Next(9999);
			var looked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
			var workflows = new Mock<IWorkflowRepository>();
			workflows.Setup(s => s.GetAllActiveByDepartmentAndEventTypeAsync(departmentId, (int)WorkflowTriggerEventType.CallAdded))
				.Callback(() => looked.TrySetResult(departmentId))
				.ReturnsAsync(Array.Empty<Workflow>());
			var bus = Provider(workflows);

			bus.SendMessage(new CallAddedEvent { DepartmentId = departmentId, Call = new Call { CallId = 6, DepartmentId = departmentId, State = (int)CallStates.Active } });

			(await Task.WhenAny(looked.Task, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(looked.Task,
				"an active call's Call Added event reaches the department's workflows");
		}

		[TestCase(CallStates.Active, true)]
		[TestCase(CallStates.Pending, true)]
		[TestCase(CallStates.Closed, false)]
		[TestCase(CallStates.FalseAlarm, false)]
		public void IsLiveCallAdded_tells_live_from_archived(CallStates state, bool live)
		{
			WorkflowEventProvider.IsLiveCallAdded(new CallAddedEvent { Call = new Call { State = (int)state } }).Should().Be(live);
		}

		[TestCase(CallStates.Active)]
		[TestCase(CallStates.Closed)]
		public void An_event_marked_archived_is_never_live_whatever_the_calls_state(CallStates state)
		{
			// A retry finishing an archived call that someone reopened in between sends it Active: the mark on the event still holds.
			WorkflowEventProvider.IsLiveCallAdded(new CallAddedEvent { IsArchived = true, Call = new Call { State = (int)state } }).Should().BeFalse();
		}

		private static EventAggregator Provider(Mock<IWorkflowRepository> workflows)
		{
			var bus = new EventAggregator();
			var container = WorkflowEventProviderScopeTests.Services(workflows.Object, Mock.Of<IWorkflowRunRepository>(), Mock.Of<IDepartmentsService>(),
				Mock.Of<ISubscriptionsService>(), Mock.Of<IProtectedProjectionService>());
			_ = new WorkflowEventProvider(bus, Mock.Of<IOutboundQueueProvider>(), container);
			return bus;
		}
	}
}
