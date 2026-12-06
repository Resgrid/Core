using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.Providers;
using Resgrid.Web.Services.ApplicationCore.FitCheck;

namespace Resgrid.Tests.FitCheck
{
	[TestFixture]
	[NonParallelizable]
	public class FitCheckRateLimiterTests
	{
		private static readonly DateTime Now = new DateTime(2026, 11, 13, 18, 42, 30, DateTimeKind.Utc);
		private (int Ip, int Minute, int Day, int Concurrent) _saved;
		private ConcurrentDictionary<string, long> _shared;
		private Mock<ICacheProvider> _cache;

		[SetUp]
		public void SetUp()
		{
			_saved = (FitCheckConfig.IpRequestsPerHour, FitCheckConfig.GlobalRequestsPerMinute, FitCheckConfig.DailyRequestLimit, FitCheckConfig.MaxConcurrentRequests);
			FitCheckConfig.IpRequestsPerHour = 3;
			FitCheckConfig.GlobalRequestsPerMinute = 100;
			FitCheckConfig.DailyRequestLimit = 1000;
			FitCheckConfig.MaxConcurrentRequests = 0;

			// A working shared cache: an atomic counter per key, like the Redis provider's INCR script.
			_shared = new ConcurrentDictionary<string, long>();
			_cache = new Mock<ICacheProvider>();
			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, TimeSpan _) => _shared.AddOrUpdate(key, 1, (_, v) => v + 1));
			_cache.Setup(c => c.IncrementByAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, long amount, TimeSpan _) => _shared.AddOrUpdate(key, amount, (_, v) => v + amount));
		}

		[TearDown]
		public void TearDown()
		{
			(FitCheckConfig.IpRequestsPerHour, FitCheckConfig.GlobalRequestsPerMinute, FitCheckConfig.DailyRequestLimit, FitCheckConfig.MaxConcurrentRequests) = _saved;
		}

		private FitCheckRateLimiter Limiter() => new FitCheckRateLimiter(_cache.Object, new MemoryCache(new MemoryCacheOptions()));

		private static async Task<List<FitCheckRateLimitDecision>> Run(FitCheckRateLimiter limiter, string ip, int times, DateTime? at = null)
		{
			var decisions = new List<FitCheckRateLimitDecision>();
			for (var i = 0; i < times; i++)
			{
				var decision = await limiter.TryAcquireAsync(ip, at ?? Now);
				decision.Dispose();
				decisions.Add(decision);
			}
			return decisions;
		}

		[Test]
		public async Task Refuses_an_address_past_its_hourly_allowance_until_the_next_hour()
		{
			var decisions = await Run(Limiter(), "203.0.113.7", 4);

			decisions.Take(3).Should().OnlyContain(d => d.Allowed);
			decisions[3].Allowed.Should().BeFalse();
			decisions[3].Limit.Should().Be(FitCheckLimit.Address);
			decisions[3].RetryAfterSeconds.Should().Be(17 * 60 + 30);
		}

		[Test]
		public async Task Counts_each_address_separately_and_resets_each_hour()
		{
			var limiter = Limiter();
			await Run(limiter, "203.0.113.7", 3);

			(await limiter.TryAcquireAsync("198.51.100.20", Now)).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("203.0.113.7", Now.AddHours(1))).Allowed.Should().BeTrue();
		}

		[Test]
		public async Task Treats_an_ipv6_slash_64_as_one_caller()
		{
			var limiter = Limiter();
			(await limiter.TryAcquireAsync("2001:db8:1:2::1", Now)).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("2001:db8:1:2:aaaa::9", Now)).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("2001:db8:1:2:ffff:ffff:ffff:ffff", Now)).Allowed.Should().BeTrue();

			var fourth = await limiter.TryAcquireAsync("2001:db8:1:2:1234::77", Now);

			fourth.Allowed.Should().BeFalse();
			fourth.Limit.Should().Be(FitCheckLimit.Address);
			(await limiter.TryAcquireAsync("2001:db8:1:3::1", Now)).Allowed.Should().BeTrue();
		}

		[TestCase("::ffff:203.0.113.7", "203.0.113.7")]
		[TestCase(" 203.0.113.7 ", "203.0.113.7")]
		[TestCase("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
		[TestCase("not an ip", null)]
		[TestCase("", null)]
		[TestCase(null, null)]
		public void Address_buckets_normalize_mapped_and_ipv6_addresses(string ip, string expected)
		{
			FitCheckRateLimiter.AddressBucket(ip).Should().Be(expected);
		}

		[TestCase(null)]
		[TestCase("garbage")]
		public async Task Refuses_a_caller_whose_address_is_unknown(string ip)
		{
			var decision = await Limiter().TryAcquireAsync(ip, Now);

			decision.Allowed.Should().BeFalse();
			decision.Limit.Should().Be(FitCheckLimit.Address);
		}

		[Test]
		public async Task Refuses_bursts_across_all_visitors_until_the_next_minute()
		{
			FitCheckConfig.GlobalRequestsPerMinute = 5;
			var limiter = Limiter();
			var decisions = new List<FitCheckRateLimitDecision>();
			for (var i = 0; i < 6; i++)
				decisions.Add(await limiter.TryAcquireAsync($"203.0.113.{i + 1}", Now));

			decisions.Take(5).Should().OnlyContain(d => d.Allowed);
			decisions[5].Limit.Should().Be(FitCheckLimit.Burst);
			decisions[5].RetryAfterSeconds.Should().Be(30);
			(await limiter.TryAcquireAsync("203.0.113.99", Now.AddMinutes(1))).Allowed.Should().BeTrue();
		}

		[Test]
		public async Task Refuses_past_the_daily_cap_until_utc_midnight()
		{
			FitCheckConfig.DailyRequestLimit = 4;
			var limiter = Limiter();
			for (var i = 0; i < 4; i++)
				(await limiter.TryAcquireAsync($"203.0.113.{i + 1}", Now.AddMinutes(i))).Allowed.Should().BeTrue();

			var refused = await limiter.TryAcquireAsync("203.0.113.50", Now.AddMinutes(5));

			refused.Limit.Should().Be(FitCheckLimit.Daily);
			refused.RetryAfterSeconds.Should().Be((int)Math.Ceiling((Now.Date.AddDays(1) - Now.AddMinutes(5)).TotalSeconds));
		}

		// PR #598: a request refused by a global cap never reaches the model, so it gives back the caller's hourly count.
		[Test]
		public async Task A_burst_refusal_gives_the_callers_hourly_allowance_back()
		{
			FitCheckConfig.IpRequestsPerHour = 2;
			FitCheckConfig.GlobalRequestsPerMinute = 1;
			var limiter = Limiter();

			(await limiter.TryAcquireAsync("203.0.113.7", Now)).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("203.0.113.7", Now)).Limit.Should().Be(FitCheckLimit.Burst);

			// Only the first request counts against the hour, so the caller still has its second one.
			(await limiter.TryAcquireAsync("203.0.113.7", Now.AddMinutes(1))).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("203.0.113.7", Now.AddMinutes(2))).Limit.Should().Be(FitCheckLimit.Address);
		}

		[Test]
		public async Task A_daily_refusal_gives_back_the_hourly_and_minute_counts()
		{
			FitCheckConfig.DailyRequestLimit = 1;
			var limiter = Limiter();

			(await limiter.TryAcquireAsync("203.0.113.7", Now)).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("203.0.113.7", Now)).Limit.Should().Be(FitCheckLimit.Daily);

			var minute = Now.ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture);
			_shared.Single(x => x.Key.Contains(":ip:")).Value.Should().Be(1);
			_shared[$"fitcheck:limit:min:{minute}"].Should().Be(1);
			_shared.Single(x => x.Key.Contains(":day:")).Value.Should().Be(2, "the refusing limit keeps its own count");
		}

		// PR #598: the local count runs alongside the shared one, so a shared cache that stops counting mid-hour cannot hand this
		// instance a fresh allowance.
		[Test]
		public async Task A_shared_cache_that_stops_counting_mid_window_does_not_reset_the_allowance()
		{
			FitCheckConfig.IpRequestsPerHour = 2;
			var limiter = Limiter();

			(await Run(limiter, "203.0.113.7", 2)).Should().OnlyContain(d => d.Allowed);

			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(0);

			var third = await limiter.TryAcquireAsync("203.0.113.7", Now);
			third.Allowed.Should().BeFalse();
			third.Limit.Should().Be(FitCheckLimit.Address);
		}

		[Test]
		public async Task Caps_fit_checks_waiting_on_the_model_and_frees_the_slot_on_dispose()
		{
			FitCheckConfig.MaxConcurrentRequests = 2;
			var limiter = Limiter();

			var first = await limiter.TryAcquireAsync("203.0.113.1", Now);
			var second = await limiter.TryAcquireAsync("203.0.113.2", Now);
			var third = await limiter.TryAcquireAsync("203.0.113.3", Now);

			first.Allowed.Should().BeTrue();
			second.Allowed.Should().BeTrue();
			third.Allowed.Should().BeFalse();
			third.Limit.Should().Be(FitCheckLimit.Concurrency);

			first.Dispose();
			first.Dispose(); // a second dispose must not release a slot it no longer holds
			(await limiter.TryAcquireAsync("203.0.113.4", Now)).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("203.0.113.5", Now)).Allowed.Should().BeFalse();
		}

		[Test]
		public async Task A_busy_refusal_does_not_spend_the_callers_hourly_allowance()
		{
			FitCheckConfig.MaxConcurrentRequests = 1;
			FitCheckConfig.IpRequestsPerHour = 1;
			var limiter = Limiter();
			var holding = await limiter.TryAcquireAsync("198.51.100.1", Now);

			for (var i = 0; i < 5; i++)
				(await limiter.TryAcquireAsync("203.0.113.7", Now)).Limit.Should().Be(FitCheckLimit.Concurrency);

			holding.Dispose();
			(await limiter.TryAcquireAsync("203.0.113.7", Now)).Allowed.Should().BeTrue();
		}

		[Test]
		public async Task A_refusal_after_taking_a_slot_gives_the_slot_back()
		{
			FitCheckConfig.MaxConcurrentRequests = 1;
			FitCheckConfig.GlobalRequestsPerMinute = 1;
			var limiter = Limiter();
			(await limiter.TryAcquireAsync("203.0.113.1", Now)).Dispose();

			var burst = await limiter.TryAcquireAsync("203.0.113.2", Now);
			burst.Limit.Should().Be(FitCheckLimit.Burst);

			// The burst refusal must not have kept the only slot.
			(await limiter.TryAcquireAsync("203.0.113.3", Now.AddMinutes(1))).Allowed.Should().BeTrue();
		}

		[Test]
		public async Task Keeps_limiting_when_the_shared_cache_answers_zero()
		{
			// The Redis provider returns 0 instead of throwing when the cache is disabled or unreachable.
			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(0);

			var decisions = await Run(Limiter(), "203.0.113.7", 5);

			decisions.Count(d => d.Allowed).Should().Be(3);
			decisions.Last().Limit.Should().Be(FitCheckLimit.Address);
		}

		[Test]
		public async Task Keeps_limiting_when_the_shared_cache_throws()
		{
			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ThrowsAsync(new InvalidOperationException("redis down"));
			FitCheckConfig.DailyRequestLimit = 2;
			var limiter = Limiter();

			(await limiter.TryAcquireAsync("203.0.113.1", Now)).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("203.0.113.2", Now)).Allowed.Should().BeTrue();
			(await limiter.TryAcquireAsync("203.0.113.3", Now)).Limit.Should().Be(FitCheckLimit.Daily);
		}

		[Test]
		public async Task Never_stores_raw_addresses_in_the_shared_cache()
		{
			await Limiter().TryAcquireAsync("203.0.113.7", Now);

			_shared.Keys.Should().NotContain(k => k.Contains("203.0.113.7"));
			_shared.Keys.Should().Contain(k => k.StartsWith("fitcheck:limit:ip:"));
		}

		[Test]
		public async Task Keys_addresses_with_an_hmac_of_the_server_secret_not_a_plain_hash()
		{
			var savedKey = SecurityConfig.EncryptionKey;
			try
			{
				SecurityConfig.EncryptionKey = "fit-check-test-key-one-32-chars!";
				await Limiter().TryAcquireAsync("203.0.113.7", Now);
				var keyed = FitCheckRateLimiter.AddressKey("203.0.113.7");

				_shared.Keys.Should().Contain(k => k.StartsWith("fitcheck:limit:ip:" + keyed + ":"));
				// A plain SHA-256 of the address could be reversed by hashing all of IPv4.
				var plain = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("203.0.113.7"))).ToLowerInvariant();
				_shared.Keys.Should().NotContain(k => k.Contains(plain));
				keyed.Should().MatchRegex("^[0-9a-f]{64}$");

				SecurityConfig.EncryptionKey = "fit-check-test-key-two-32-chars!";
				FitCheckRateLimiter.AddressKey("203.0.113.7").Should().NotBe(keyed);
			}
			finally
			{
				SecurityConfig.EncryptionKey = savedKey;
			}
		}

		[Test]
		public async Task A_cap_of_zero_turns_that_limit_off()
		{
			FitCheckConfig.IpRequestsPerHour = 0;
			FitCheckConfig.GlobalRequestsPerMinute = 0;
			FitCheckConfig.DailyRequestLimit = 0;

			var decisions = await Run(Limiter(), "203.0.113.7", 20);

			decisions.Should().OnlyContain(d => d.Allowed);
			_cache.Verify(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
		}
	}
}
