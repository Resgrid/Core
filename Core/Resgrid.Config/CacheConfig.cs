namespace Resgrid.Config
{
	public static class CacheConfig
	{
		public static string RedisConnectionString = "rgdevinfaserver,abortConnect=false,syncTimeout=10000";
		public static string ApiBearerTokenKeyName = "_ApiBarerToken";
		public static string WebsiteSessionKeyNamePrefix = $"RGWebAuthSession-";

		/// <summary>
		/// Longest one attempt to open the SignalR Redis backplane connection may take. Bounds startup and
		/// reconnect waits when Redis is unreachable or accepts TCP without answering.
		/// </summary>
		public static int SignalRRedisConnectTimeoutSeconds = 3;

		/// <summary>
		/// After a SignalR Redis backplane connection attempt fails, callers fail fast for this many seconds
		/// instead of retrying on every hub call or broadcast. 0 turns the pause off.
		/// </summary>
		public static int SignalRRedisUnavailableBackoffSeconds = 15;
	}
}
