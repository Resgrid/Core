using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories;

public interface IExternalVoiceOccupancyRepository
{
	/// <summary>Applies a newer observation exactly once and keeps ended legs terminal.</summary>
	Task RecordAsync(ExternalVoiceLeg leg, CancellationToken token);
	Task<IReadOnlyList<string>> GetBusyBindingsAsync(int departmentId, string[] bindingIds, DateTime utcNow, CancellationToken token);
	Task<int> PurgeAsync(DateTime utcNow, CancellationToken token);
}
