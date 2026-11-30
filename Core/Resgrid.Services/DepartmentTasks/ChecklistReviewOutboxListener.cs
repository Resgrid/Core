using System;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// The durable delivery of the Workforce Pro SM11 submit hook (PR #596 CR31). A checklist run that becomes Submitted (on submit, or once its
	/// witness attests) writes a ChecklistCompleted row to the domain event outbox in the same transaction. The outbox dispatches it after the
	/// commit and, when a consumer throws, again from worker command 40 with backoff (DomainEventOutboxService). This listener hands each such row
	/// to <see cref="IChecklistReviewService.EnsureReviewForRunAsync"/>, which is idempotent per completion and throws on failure, so a review the
	/// in-request hook could not open is retried rather than lost (the Rabbit checklist listener uses the same throw-to-retry contract).
	/// An auto-activated singleton like <see cref="AiDestination.AiDestinationReviewEventListener"/>; each row runs in its own lifetime scope (its own
	/// unit of work). It listens on the async rail, the one the outbox awaits for its retry decision.
	/// </summary>
	public sealed class ChecklistReviewOutboxListener
	{
		public const string ProducerSubsystem = "Checklists";
		public const string CompletedEventName = "ChecklistCompleted";
		public const string CompletionAggregateType = "ChecklistCompletion";

		private readonly ILifetimeScope _lifetimeScope;

		public ChecklistReviewOutboxListener(IEventAggregator eventAggregator, ILifetimeScope lifetimeScope)
		{
			_lifetimeScope = lifetimeScope;
			eventAggregator.AddAsyncListener<DomainEventDispatchedEvent>(OnDispatchedAsync);
		}

		/// <summary>Whether the row is a checklist run that became Submitted (the only rows this listener acts on).</summary>
		public static bool IsCompletedRun(DomainEventDispatchedEvent dispatched) =>
			dispatched != null && dispatched.DepartmentId > 0 && !string.IsNullOrWhiteSpace(dispatched.AggregateId)
			&& string.Equals(dispatched.ProducerSubsystem, ProducerSubsystem, StringComparison.Ordinal)
			&& string.Equals(dispatched.EventName, CompletedEventName, StringComparison.Ordinal)
			&& string.Equals(dispatched.AggregateType, CompletionAggregateType, StringComparison.Ordinal);

		/// <summary>Handles one dispatched row (public for tests). Throws when the review could not be opened, so the outbox retries the row.</summary>
		public async Task OnDispatchedAsync(DomainEventDispatchedEvent dispatched)
		{
			if (!IsCompletedRun(dispatched))
				return;

			using var scope = _lifetimeScope.BeginLifetimeScope();
			await scope.Resolve<IChecklistReviewService>().EnsureReviewForRunAsync(dispatched.DepartmentId, dispatched.AggregateId.Trim());
		}
	}
}
