using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Providers;

namespace Resgrid.Web.Services.ApplicationCore.FitCheck
{
	/// <summary>Which fit check limit refused a request.</summary>
	public enum FitCheckLimit
	{
		/// <summary>The caller's network (an IPv4 address or an IPv6 /64) used its hourly allowance.</summary>
		Address,
		/// <summary>This instance already has as many fit checks waiting on the model as it allows.</summary>
		Concurrency,
		/// <summary>All visitors together reached the per-minute cap.</summary>
		Burst,
		/// <summary>All visitors together reached the daily cap.</summary>
		Daily
	}

	/// <summary>
	/// The result of asking for a fit check. When allowed it holds one of this instance's model slots until disposed, so dispose
	/// it (a using block) once the model call has finished.
	/// </summary>
	public sealed class FitCheckRateLimitDecision : IDisposable
	{
		private SemaphoreSlim _slot;

		private FitCheckRateLimitDecision(bool allowed, FitCheckLimit? limit, int retryAfterSeconds, SemaphoreSlim slot)
		{
			Allowed = allowed;
			Limit = limit;
			RetryAfterSeconds = retryAfterSeconds;
			_slot = slot;
		}

		/// <summary>Whether the fit check may run.</summary>
		public bool Allowed { get; }

		/// <summary>The limit that refused it, when refused.</summary>
		public FitCheckLimit? Limit { get; }

		/// <summary>Seconds until the refusing limit's window resets, for the Retry-After header.</summary>
		public int RetryAfterSeconds { get; }

		/// <summary>An allowed decision, holding a model slot when the concurrency cap is on.</summary>
		public static FitCheckRateLimitDecision Allow(SemaphoreSlim slot) => new FitCheckRateLimitDecision(true, null, 0, slot);

		/// <summary>A refused decision.</summary>
		public static FitCheckRateLimitDecision Refuse(FitCheckLimit limit, int retryAfterSeconds) =>
			new FitCheckRateLimitDecision(false, limit, Math.Max(1, retryAfterSeconds), null);

		/// <summary>Gives the model slot back; safe to call more than once.</summary>
		public void Dispose() => Interlocked.Exchange(ref _slot, null)?.Release();
	}

	/// <summary>
	/// Rate limits for the anonymous public fit check, which spends a call on the operator model that departments' own AI features
	/// share. In order: a cap on fit checks waiting on the model from this instance, an hourly allowance per caller network, and
	/// per-minute and per-day caps across every visitor. The address and global counters live in the shared cache so every instance
	/// counts together. Unlike the account-form limits, these never fail open: when the shared cache is disabled, down or erroring
	/// (the Redis provider answers 0 rather than throwing), counting continues in this instance's memory, so each instance still
	/// enforces every cap on its own.
	/// </summary>
	/// <remarks>
	/// What an instance let through on its own while the shared cache was unavailable is not added to the shared counters when the
	/// cache comes back, and each count is the higher of the shared and this instance's own. So for the rest of a window that saw an
	/// outage, a cap holds per instance rather than across all of them: together they can let through up to the cap once per
	/// instance (two instances that each let 4 through during an outage can reach 18 for the day against a daily cap of 10). Once
	/// the window rolls over, the shared count is whole again.
	/// </remarks>
	public class FitCheckRateLimiter
	{
		private const string Prefix = "fitcheck:limit:";
		private const int ConcurrencyRetrySeconds = 15;
		private static long _lastFallbackLogTicks;
		private readonly ICacheProvider _sharedCache;
		private readonly IMemoryCache _localCache;
		private readonly SemaphoreSlim _modelSlots;
		private readonly object _localLock = new object();

		/// <summary>Creates the limiter; the model slot count is read from <see cref="FitCheckConfig.MaxConcurrentRequests"/> once.</summary>
		public FitCheckRateLimiter(ICacheProvider sharedCache, IMemoryCache localCache)
		{
			_sharedCache = sharedCache;
			_localCache = localCache;
			var slots = FitCheckConfig.MaxConcurrentRequests;
			_modelSlots = slots > 0 ? new SemaphoreSlim(slots, slots) : null;
		}

		/// <summary>
		/// Counts one fit check from <paramref name="ipAddress"/> against every limit and decides whether it may run. A caller whose
		/// address cannot be determined is refused.
		/// </summary>
		public virtual async Task<FitCheckRateLimitDecision> TryAcquireAsync(string ipAddress, DateTime utcNow)
		{
			var bucket = AddressBucket(ipAddress);
			if (bucket == null)
				return FitCheckRateLimitDecision.Refuse(FitCheckLimit.Address, 60);

			// The model slot is taken first and costs nothing to refuse, so a visitor who arrives while this instance is busy keeps
			// their hourly allowance for the retry.
			SemaphoreSlim slot = null;
			if (_modelSlots != null)
			{
				if (!await _modelSlots.WaitAsync(0))
					return FitCheckRateLimitDecision.Refuse(FitCheckLimit.Concurrency, ConcurrencyRetrySeconds);
				slot = _modelSlots;
			}

			var decision = FitCheckRateLimitDecision.Allow(slot);

			// The counts this request has made so far. When a later limit refuses it, the earlier ones are given back: a request
			// that never reaches the model must not use up the visitor's hourly allowance (or the minute's) because the day's cap
			// was hit. The limit that refuses keeps its own count, like any over-the-limit attempt in a fixed window.
			var counted = new List<Counted>(3);
			try
			{
				if (FitCheckConfig.IpRequestsPerHour > 0)
				{
					var hour = utcNow.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
					var count = await CountAsync($"{Prefix}ip:{AddressKey(bucket)}:{hour}", TimeSpan.FromMinutes(65));
					if (count.Value > FitCheckConfig.IpRequestsPerHour)
					{
						decision.Dispose();
						return FitCheckRateLimitDecision.Refuse(FitCheckLimit.Address, SecondsUntil(utcNow, TruncateToHour(utcNow).AddHours(1)));
					}
					counted.Add(count);
				}

				if (FitCheckConfig.GlobalRequestsPerMinute > 0)
				{
					var minute = utcNow.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
					var count = await CountAsync($"{Prefix}min:{minute}", TimeSpan.FromMinutes(2));
					if (count.Value > FitCheckConfig.GlobalRequestsPerMinute)
					{
						decision.Dispose();
						await GiveBackAsync(counted);
						return FitCheckRateLimitDecision.Refuse(FitCheckLimit.Burst, SecondsUntil(utcNow, TruncateToMinute(utcNow).AddMinutes(1)));
					}
					counted.Add(count);
				}

				if (FitCheckConfig.DailyRequestLimit > 0)
				{
					var day = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
					var count = await CountAsync($"{Prefix}day:{day}", TimeSpan.FromHours(25));
					if (count.Value > FitCheckConfig.DailyRequestLimit)
					{
						decision.Dispose();
						await GiveBackAsync(counted);
						return FitCheckRateLimitDecision.Refuse(FitCheckLimit.Daily, SecondsUntil(utcNow, utcNow.Date.AddDays(1)));
					}
				}
			}
			catch
			{
				decision.Dispose();
				throw;
			}

			return decision;
		}

		/// <summary>One count taken for a request: the key, its window, the count it reached, and whether the shared cache took it.</summary>
		private readonly record struct Counted(string Key, TimeSpan Window, long Value, bool Shared);

		/// <summary>
		/// The unit an hourly allowance belongs to: the IPv4 address, or the /64 network of an IPv6 address (one host or customer
		/// usually holds a whole /64, so per-address IPv6 limits are trivial to rotate around). Null when there is no usable address.
		/// </summary>
		public static string AddressBucket(string ipAddress)
		{
			if (string.IsNullOrWhiteSpace(ipAddress) || !IPAddress.TryParse(ipAddress.Trim(), out var address))
				return null;

			if (address.IsIPv4MappedToIPv6)
				address = address.MapToIPv4();

			if (address.AddressFamily == AddressFamily.InterNetworkV6)
			{
				var bytes = address.GetAddressBytes();
				Array.Clear(bytes, 8, 8);
				return new IPAddress(bytes) + "/64";
			}

			return address.ToString();
		}

		/// <summary>
		/// Counts one use in the shared cache and in this instance's memory, and answers the higher of the two. The local count is kept
		/// on every attempt, not only once the shared cache fails, so a shared cache that stops counting mid-window (or comes back
		/// empty) cannot hand this instance a fresh allowance: the local count still holds what this instance already let through.
		/// </summary>
		private async Task<Counted> CountAsync(string key, TimeSpan window)
		{
			long shared;
			try
			{
				shared = await _sharedCache.IncrementAsync(key, window);
				if (shared <= 0)
					LogFallback(null);
			}
			catch (Exception ex)
			{
				LogFallback(ex);
				shared = 0;
			}

			var local = CountLocally(key, window, 1);
			return new Counted(key, window, Math.Max(shared, local), shared > 0);
		}

		/// <summary>Takes back the counts a refused request made, from the shared cache where it took them and from memory.</summary>
		private async Task GiveBackAsync(List<Counted> counted)
		{
			foreach (var count in counted)
			{
				CountLocally(count.Key, count.Window, -1);

				if (!count.Shared)
					continue;

				try
				{
					await _sharedCache.IncrementByAsync(count.Key, -1, count.Window);
				}
				catch (Exception ex)
				{
					// Best effort: the visitor loses one use of the window, as before this was given back.
					LogFallback(ex);
				}
			}
		}

		private long CountLocally(string key, TimeSpan window, long delta)
		{
			lock (_localLock)
			{
				var count = Math.Max(0, (_localCache.TryGetValue(key, out long current) ? current : 0) + delta);
				_localCache.Set(key, count, window);
				return count;
			}
		}

		private static void LogFallback(Exception ex)
		{
			var now = DateTime.UtcNow.Ticks;
			var last = Interlocked.Read(ref _lastFallbackLogTicks);
			if (now - last < TimeSpan.TicksPerMinute || Interlocked.CompareExchange(ref _lastFallbackLogTicks, now, last) != last)
				return;

			const string message = "The shared cache could not count fit check requests; limits are being enforced per instance.";
			if (ex != null)
				Logging.LogException(ex, message);
			else
				Logging.LogWarning(message);
		}

		/// <summary>
		/// The shared-cache key part for an address bucket: an HMAC keyed by a secret derived from
		/// <see cref="SecurityConfig.EncryptionKey"/>, so a copy of the cache cannot be reversed into addresses by hashing the
		/// small IPv4 space (a plain SHA-256 could). Derived like the department API key pepper, with its own label.
		/// </summary>
		public static string AddressKey(string bucket)
		{
			var pepper = HMACSHA256.HashData(Encoding.UTF8.GetBytes(SecurityConfig.EncryptionKey ?? string.Empty),
				Encoding.UTF8.GetBytes("resgrid-fit-check-address-v1"));
			return Convert.ToHexString(HMACSHA256.HashData(pepper, Encoding.UTF8.GetBytes(bucket))).ToLowerInvariant();
		}

		private static DateTime TruncateToHour(DateTime value) => new DateTime(value.Year, value.Month, value.Day, value.Hour, 0, 0, DateTimeKind.Utc);

		private static DateTime TruncateToMinute(DateTime value) => new DateTime(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0, DateTimeKind.Utc);

		private static int SecondsUntil(DateTime now, DateTime next) => Math.Max(1, (int)Math.Ceiling((next - now).TotalSeconds));
	}
}
