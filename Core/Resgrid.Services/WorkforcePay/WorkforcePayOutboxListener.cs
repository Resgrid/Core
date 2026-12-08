using System;
using System.Threading.Tasks;
using Autofac;
using Newtonsoft.Json;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// The durable Business Ops hours sync of a Workforce Pro SM7 timecard (PR #599 round 2). Locking a card (or reopening it) writes a
	/// TimecardBusinessOpsSync row to the domain event outbox in the same transaction (WorkforcePayService.QueueBusinessOpsSyncAsync). The
	/// outbox dispatches it after the commit and, when that did not happen or this listener threw, again from worker command 40 with backoff
	/// (DomainEventOutboxService), so a sync that fails after the card's change commits is retried. The retries are bounded: after
	/// DomainEventOutboxService.MaximumAttempts (8) failed deliveries the row is parked as Failed and the Business Ops copy can stay behind the
	/// card (the parked row shows in the outbox health counts) until the card's next lock or reopen queues a new sync. The sync reads the card
	/// afresh, so a late or repeated row always brings the copy to the card's current state. An auto-activated singleton like
	/// <see cref="ChecklistReviewOutboxListener"/>; it listens on the async rail, the one the outbox awaits for its retry decision.
	/// </summary>
	public sealed class WorkforcePayOutboxListener
	{
		public const string ProducerSubsystem = "WorkforcePay";
		public const string BusinessOpsSyncEventName = "TimecardBusinessOpsSync";
		public const string TimecardAggregateType = "WorkforceTimecard";

		/// <summary>The row's payload: the card and who changed it (the Business Ops rows are saved as that member).</summary>
		public sealed class SyncPayload
		{
			public string TimecardId { get; set; }
			public string ActorUserId { get; set; }
		}

		private readonly ILifetimeScope _lifetimeScope;

		public WorkforcePayOutboxListener(IEventAggregator eventAggregator, ILifetimeScope lifetimeScope)
		{
			_lifetimeScope = lifetimeScope;
			eventAggregator.AddAsyncListener<DomainEventDispatchedEvent>(OnDispatchedAsync);
		}

		/// <summary>Whether the row is a timecard's Business Ops sync (the only rows this listener acts on).</summary>
		public static bool IsBusinessOpsSync(DomainEventDispatchedEvent dispatched) =>
			dispatched != null && dispatched.DepartmentId > 0 && !string.IsNullOrWhiteSpace(dispatched.AggregateId)
			&& string.Equals(dispatched.ProducerSubsystem, ProducerSubsystem, StringComparison.Ordinal)
			&& string.Equals(dispatched.EventName, BusinessOpsSyncEventName, StringComparison.Ordinal)
			&& string.Equals(dispatched.AggregateType, TimecardAggregateType, StringComparison.Ordinal);

		/// <summary>Handles one dispatched row (public for tests). A throw leaves the row pending, so the outbox retries it.</summary>
		public async Task OnDispatchedAsync(DomainEventDispatchedEvent dispatched)
		{
			if (!IsBusinessOpsSync(dispatched))
				return;

			string actorUserId = null;
			try
			{
				actorUserId = JsonConvert.DeserializeObject<SyncPayload>(dispatched.PayloadJson ?? string.Empty)?.ActorUserId;
			}
			catch (JsonException ex)
			{
				// The card id is the row's aggregate; only the actor is lost, and the sync runs as the system.
				Framework.Logging.LogException(ex, $"The Business Ops sync row {dispatched.EventId} of timecard {dispatched.AggregateId} could not be read.");
			}

			using var scope = _lifetimeScope.BeginLifetimeScope();
			await scope.Resolve<IWorkforcePayService>().SyncBusinessOpsCopyAsync(dispatched.DepartmentId, dispatched.AggregateId.Trim(), actorUserId);
		}
	}
}
