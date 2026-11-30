using System;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;

namespace Resgrid.Services
{
	/// <summary>
	/// The durable delivery of a Workforce Pro SM12 shift log's Opened event (PR #596 round 2). The claim that makes a log's Opened event its own
	/// (ShiftLogService.RepairRecordAsync, a conditional bump of the link's revision) writes a ShiftLogOpened row to the domain event outbox in the
	/// same transaction. The outbox dispatches it after the commit and, when that did not happen or a consumer threw, again from worker command
	/// 40 with backoff (DomainEventOutboxService), so a process that stops between the claim's commit and the publish no longer loses the event.
	/// This listener raises the row's <see cref="ShiftLogWorkflowEvent"/> on the in-process rail the F14 workflows already listen on
	/// (WorkflowEventProvider), so the event and its payload are the ones an in-process publish raised. The row carries no trigger, so the
	/// outbox's own workflow path ignores it. An auto-activated singleton like <see cref="ChecklistReviewOutboxListener"/>; it listens on the
	/// async rail, the one the outbox awaits for its retry decision. Delivery is at least once: a crash after the publish and before the outbox
	/// marks the row raises it again.
	/// </summary>
	public sealed class ShiftLogOutboxListener
	{
		public const string ProducerSubsystem = "ShiftLogs";
		public const string OpenedEventName = "ShiftLogOpened";
		public const string LogAggregateType = "ShiftLog";

		private readonly IEventAggregator _events;

		public ShiftLogOutboxListener(IEventAggregator eventAggregator)
		{
			_events = eventAggregator;
			eventAggregator.AddAsyncListener<DomainEventDispatchedEvent>(OnDispatchedAsync);
		}

		/// <summary>Whether the row is a shift log's Opened event (the only rows this listener acts on).</summary>
		public static bool IsOpenedEvent(DomainEventDispatchedEvent dispatched) =>
			dispatched != null && dispatched.DepartmentId > 0 && !string.IsNullOrWhiteSpace(dispatched.AggregateId)
			&& string.Equals(dispatched.ProducerSubsystem, ProducerSubsystem, StringComparison.Ordinal)
			&& string.Equals(dispatched.EventName, OpenedEventName, StringComparison.Ordinal)
			&& string.Equals(dispatched.AggregateType, LogAggregateType, StringComparison.Ordinal);

		/// <summary>Handles one dispatched row (public for tests). A payload that is not the department's Opened event is dropped (logged), never retried.</summary>
		public Task OnDispatchedAsync(DomainEventDispatchedEvent dispatched)
		{
			if (!IsOpenedEvent(dispatched))
				return Task.CompletedTask;

			ShiftLogWorkflowEvent workflowEvent;
			try
			{
				workflowEvent = JsonConvert.DeserializeObject<ShiftLogWorkflowEvent>(dispatched.PayloadJson ?? string.Empty);
			}
			catch (JsonException ex)
			{
				Framework.Logging.LogException(ex, $"The Opened event row {dispatched.EventId} of shift log {dispatched.AggregateId} could not be read.");
				return Task.CompletedTask;
			}
			if (workflowEvent == null || workflowEvent.DepartmentId != dispatched.DepartmentId || workflowEvent.Change != ShiftLogWorkflowChanges.Opened)
			{
				Framework.Logging.LogError($"The Opened event row {dispatched.EventId} of shift log {dispatched.AggregateId} does not carry the log's Opened event.");
				return Task.CompletedTask;
			}

			// A throw here leaves the row pending, so the outbox retries it.
			_events.SendMessage(workflowEvent);
			return Task.CompletedTask;
		}
	}
}
