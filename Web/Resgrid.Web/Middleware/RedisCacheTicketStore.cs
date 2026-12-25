using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Resgrid.Config;

namespace Resgrid.WebCore.Middleware
{
	public class RedisCacheTicketStore : ITicketStore
	{
		private IDistributedCache _cache;

		public RedisCacheTicketStore(RedisCacheOptions options)
		{
			_cache = new RedisCache(options);
		}

		public async Task<string> StoreAsync(AuthenticationTicket ticket)
		{
			var guid = Guid.NewGuid();
			var key = $"{SystemBehaviorConfig.GetEnvPrefix()}{CacheConfig.WebsiteSessionKeyNamePrefix}" + guid.ToString();
			await RenewAsync(key, ticket);
			return key;
		}

		public async Task RenewAsync(string key, AuthenticationTicket ticket)
		{
			var options = new DistributedCacheEntryOptions();
			var expiresUtc = ticket.Properties.ExpiresUtc;
			if (expiresUtc.HasValue)
			{
				options.SetAbsoluteExpiration(expiresUtc.Value);
			}
			byte[] val = SerializeToBytes(ticket);
			await _cache.SetAsync(key, val, options);
		}

		public async Task<AuthenticationTicket> RetrieveAsync(string key)
		{
			return DeserializeFromBytes(await _cache.GetAsync(key));
		}

		public Task RemoveAsync(string key)
		{
			return _cache.RemoveAsync(key);
		}

		private static byte[] SerializeToBytes(AuthenticationTicket source)
		{
			return TicketSerializer.Default.Serialize(source);
		}

		private static AuthenticationTicket DeserializeFromBytes(byte[] source)
		{
			return source == null ? null : TicketSerializer.Default.Deserialize(source);
		}
	}
}
