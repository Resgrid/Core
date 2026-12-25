using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// P5: protocol reads into the daily rollup (ProtocolUsageDaily). Opens are counted every time. A reader and a call view count each member
	/// once a day per protocol and surface: the first read claims a short-lived counter in the shared cache (or, when the cache is down, in this
	/// process, so a second node may count the same member once more). The dedupe key is a hash of the member, never the member id, and the
	/// rollup itself never stores who read. Every failure is logged and swallowed: counting never fails the read.
	/// </summary>
	public class ProtocolUsageService : IProtocolUsageService
	{
		private const int MaxProtocolsPerCall = 50;
		private const int MaxLocalKeys = 100000;

		private static readonly ConcurrentDictionary<string, byte> LocalSeen = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
		private static DateTime _localDay = DateTime.MinValue;
		private static readonly object LocalLock = new object();

		private readonly IProtocolUsageDailyRepository _usage;
		private readonly ICacheProvider _cache;

		public ProtocolUsageService(IProtocolUsageDailyRepository usage, ICacheProvider cache)
		{
			_usage = usage;
			_cache = cache;
		}

		public async Task RecordOpenAsync(int departmentId, string userId, int dispatchProtocolId, int? protocolVersionId, ProtocolUsageSurfaces surface)
		{
			if (departmentId <= 0 || dispatchProtocolId <= 0)
				return;
			try
			{
				var now = DateTime.UtcNow;
				var firstToday = await FirstTodayAsync("o", departmentId, userId, dispatchProtocolId, surface, now);
				// The write runs to completion even if the member's request is cancelled: a half-counted read is worse than a late one.
				await _usage.RecordAsync(departmentId, dispatchProtocolId, protocolVersionId ?? 0, surface, now, 1, firstToday ? 1 : 0, 0, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "A protocol open could not be counted.");
			}
		}

		public async Task RecordCallViewsAsync(int departmentId, string userId, IEnumerable<(int DispatchProtocolId, int? ProtocolVersionId)> protocols, ProtocolUsageSurfaces surface)
		{
			if (departmentId <= 0 || protocols == null || string.IsNullOrWhiteSpace(userId))
				return;
			try
			{
				var now = DateTime.UtcNow;
				foreach (var protocol in protocols.Where(p => p.DispatchProtocolId > 0).GroupBy(p => p.DispatchProtocolId).Select(g => g.First()).Take(MaxProtocolsPerCall))
				{
					if (!await FirstTodayAsync("v", departmentId, userId, protocol.DispatchProtocolId, surface, now))
						continue;
					await _usage.RecordAsync(departmentId, protocol.DispatchProtocolId, protocol.ProtocolVersionId ?? 0, surface, now, 0, 0, 1, CancellationToken.None);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Protocol call views could not be counted.");
			}
		}

		/// <summary>True the first time today this member reads the protocol on this surface (true for an unknown member: nothing to dedupe on).</summary>
		private async Task<bool> FirstTodayAsync(string kind, int departmentId, string userId, int protocolId, ProtocolUsageSurfaces surface, DateTime utcNow)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return kind == "o";

			var key = DedupeKey(kind, departmentId, userId, protocolId, surface, utcNow);
			if (_cache != null)
			{
				try
				{
					if (_cache.IsConnected())
						return await _cache.IncrementAsync(key, TimeSpan.FromHours(26)) == 1;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "The protocol read counter could not reach the cache; this process deduplicates instead.");
				}
			}

			lock (LocalLock)
			{
				if (_localDay != utcNow.Date || LocalSeen.Count > MaxLocalKeys)
				{
					LocalSeen.Clear();
					_localDay = utcNow.Date;
				}
			}
			return LocalSeen.TryAdd(key, 0);
		}

		/// <summary>The once-a-day key: kind, department, day, protocol, surface and a hash of the member (never the id itself).</summary>
		public static string DedupeKey(string kind, int departmentId, string userId, int protocolId, ProtocolUsageSurfaces surface, DateTime utcNow)
		{
			var member = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((userId ?? string.Empty).ToLowerInvariant()))).Substring(0, 16);
			return string.Join(":", "ProtocolRead", kind, departmentId.ToString(CultureInfo.InvariantCulture), utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
				protocolId.ToString(CultureInfo.InvariantCulture), ((int)surface).ToString(CultureInfo.InvariantCulture), member);
		}
	}
}
