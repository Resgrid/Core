using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.Queue;

namespace Resgrid.Providers.Bus.Rabbit
{
	/// <summary>
	/// Keeps this process from paging one queued broadcast twice. The broker delivers a message again when the channel drops
	/// before the ack, which may be while the first delivery is still paging or just after it finished. The second delivery
	/// joins the first and shares its result. A broadcast that failed is forgotten, so its retry runs.
	/// </summary>
	internal sealed class CallDeliveryGuard
	{
		private static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

		private readonly ConcurrentDictionary<string, (Lazy<Task> Work, DateTime StartedOn)> _broadcasts = new();

		internal async Task RunAsync(CallQueueItem item, Func<CallQueueItem, Task> process)
		{
			// Without its queued time a broadcast cannot be told from a deliberate rebroadcast of the same call.
			if (item?.Call == null || !item.EnqueuedOn.HasValue)
			{
				await process(item);
				return;
			}

			var oldest = DateTime.UtcNow.Subtract(KeepFor);
			foreach (var old in _broadcasts.Where(x => x.Value.StartedOn < oldest && x.Value.Work.IsValueCreated && x.Value.Work.Value.IsCompleted).ToList())
				_broadcasts.TryRemove(old);

			var key = $"{item.Call.CallId}|{item.EnqueuedOn.Value.Ticks}";
			var entry = _broadcasts.GetOrAdd(key, _ => (new Lazy<Task>(() => process(item)), DateTime.UtcNow));

			try
			{
				await entry.Work.Value;
			}
			catch
			{
				_broadcasts.TryRemove(new System.Collections.Generic.KeyValuePair<string, (Lazy<Task>, DateTime)>(key, entry));
				throw;
			}
		}
	}
}
