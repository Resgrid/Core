using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Fixed-window counters over the shared cache, like <see cref="PublicFormRateLimiter"/>. The attempt is counted first and decided
	/// on its own count, so parallel guesses cannot all pass the check. A cache failure lets the attempt through and is logged.
	/// </summary>
	public class JoinCodeThrottle : IJoinCodeThrottle
	{
		private const string CachePrefix = "security:join-code:";
		private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
		private static readonly TimeSpan Day = TimeSpan.FromDays(1);
		private readonly ICacheProvider _cacheProvider;

		public JoinCodeThrottle(ICacheProvider cacheProvider)
		{
			_cacheProvider = cacheProvider;
		}

		public async Task<bool> TryAcquireAsync(string userId, string ipAddress, int departmentId, CancellationToken cancellationToken = default)
		{
			var allowed = await CountAsync("user", userId, SessionSecurityConfig.JoinCodeFailuresPerUserPerHour, Hour);
			allowed &= await CountAsync("ip", ipAddress, SessionSecurityConfig.JoinCodeFailuresPerIpPerHour, Hour);

			// Not counted for an attempt already refused: one blocked account must not be able to use up a department's allowance.
			if (allowed)
				allowed = await CountAsync("department", departmentId.ToString(), SessionSecurityConfig.JoinCodeFailuresPerDepartmentPerDay, Day);

			return allowed;
		}

		public async Task ReleaseAsync(string userId, string ipAddress, int departmentId, CancellationToken cancellationToken = default)
		{
			await GiveBackAsync("user", userId, SessionSecurityConfig.JoinCodeFailuresPerUserPerHour, Hour);
			await GiveBackAsync("ip", ipAddress, SessionSecurityConfig.JoinCodeFailuresPerIpPerHour, Hour);
			await GiveBackAsync("department", departmentId.ToString(), SessionSecurityConfig.JoinCodeFailuresPerDepartmentPerDay, Day);
		}

		private async Task<bool> CountAsync(string limit, string subject, int cap, TimeSpan window)
		{
			if (cap <= 0 || string.IsNullOrWhiteSpace(subject))
				return true;

			try
			{
				// The increment returns 0 when the cache is unavailable.
				var count = await _cacheProvider.IncrementAsync(Key(limit, subject), window);
				if (count == cap + 1)
					Logging.LogError($"A {limit} passed the join code attempt limit ({cap}); further attempts are refused until the window ends.");
				return count <= cap;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"The join code attempts per {limit} could not be counted; the attempt continues.");
				return true;
			}
		}

		private async Task GiveBackAsync(string limit, string subject, int cap, TimeSpan window)
		{
			if (cap <= 0 || string.IsNullOrWhiteSpace(subject))
				return;

			try
			{
				await _cacheProvider.IncrementByAsync(Key(limit, subject), -1, window);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"A correct join code could not be taken back out of the {limit} count.");
			}
		}

		// Hashed so the cache never holds an account id or address itself.
		private static string Key(string limit, string subject) =>
			$"{CachePrefix}{limit}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subject.Trim()))).ToLowerInvariant()}";
	}
}
