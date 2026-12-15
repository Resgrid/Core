using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IDispatcherLanguageAvailabilityService
{
	Task ObserveAsync(DispatcherQueueItem item, string availableMemberId, DateTime observedOnUtc, CancellationToken token);
	Task<bool> DismissAsync(DispatcherQueueItem item, string userId, DateTime dismissedOnUtc, CancellationToken token) => Task.FromResult(false);
	Task<bool> IsDismissedAsync(DispatcherQueueItem item, string candidateUserId, CancellationToken token) => Task.FromResult(false);
}
