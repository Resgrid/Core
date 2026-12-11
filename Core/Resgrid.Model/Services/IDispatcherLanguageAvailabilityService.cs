using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IDispatcherLanguageAvailabilityService
{
	Task ObserveAsync(DispatcherQueueItem item, string availableMemberId, DateTime observedOnUtc, CancellationToken token);
}
