using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Resgrid.Web.Tts.Configuration
{
	/// <summary>
	/// Charges a batch for every text in it. The "tts" policy counts requests, before the body is read, so without this one request
	/// could ask for any number of generations.
	/// </summary>
	public sealed class TtsBatchLimiter : IDisposable
	{
		private readonly PartitionedRateLimiter<string> _limiter;

		public TtsBatchLimiter(IOptions<RateLimitOptions> options)
		{
			var limits = options.Value;
			// A single batch never needs more than the whole window's budget, or it could never be accepted.
			MaxItems = Math.Min(limits.MaxBatchItems, limits.PermitLimit);
			_limiter = PartitionedRateLimiter.Create<string, string>(client => RateLimitPartition.GetFixedWindowLimiter(client,
				_ => new FixedWindowRateLimiterOptions
				{
					PermitLimit = limits.PermitLimit,
					QueueLimit = 0,
					Window = TimeSpan.FromSeconds(limits.WindowSeconds)
				}));
		}

		public int MaxItems { get; }

		public bool TryAcquire(string clientId, int items)
		{
			using var lease = _limiter.AttemptAcquire(clientId, items);
			return lease.IsAcquired;
		}

		public void Dispose() => _limiter.Dispose();
	}
}
