using System;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Providers;

namespace Resgrid.Services.BadgeCounts
{
	/// <summary>Cache-aside for the badge count providers: off when caching is off, never failing a count.</summary>
	internal static class BadgeCountCache
	{
		public static bool IsEnabled(ICacheProvider cacheProvider) => cacheProvider != null && Config.SystemBehaviorConfig.CacheEnabled;

		/// <summary>The department's calls version (rolled by CallsService on every call save, delete and reopen).</summary>
		public static async Task<string> GetCallsVersionAsync(ICacheProvider cacheProvider, int departmentId)
		{
			var version = await cacheProvider.GetStringAsync(BadgeCountCacheKeys.OpenCallsVersion(departmentId));

			return string.IsNullOrWhiteSpace(version) ? "0" : version;
		}

		/// <summary>
		/// A member's status moved on or off a call: their "calls I'm on" count is read again on the next request. The count is
		/// kept for a minute at most, so a cache failure is logged and never fails the status.
		/// </summary>
		public static async Task ForgetCallsImOnAsync(ICacheProvider cacheProvider, int departmentId, string userId)
		{
			if (!IsEnabled(cacheProvider) || string.IsNullOrWhiteSpace(userId))
				return;

			try
			{
				await cacheProvider.RemoveAsync(BadgeCountCacheKeys.CallsImOn(departmentId, userId.ToLowerInvariant(), await GetCallsVersionAsync(cacheProvider, departmentId)));
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}
		}

		public static async Task<int> RetrieveAsync(ICacheProvider cacheProvider, string key, Func<Task<int>> count, TimeSpan length)
		{
			if (!IsEnabled(cacheProvider))
				return await count();

			return await cacheProvider.RetrieveAsync(key, count, length);
		}
	}
}
