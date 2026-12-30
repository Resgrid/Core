using System;

namespace Resgrid.Config
{
	/// <summary>
	/// How the worker delivers a call's pages. Every limit exists so that one provider that stops answering cannot hold up
	/// the other channels, the other recipients or the next call.
	/// </summary>
	public static class DispatchDeliveryConfig
	{
		/// <summary>Longest one request to a push, text or voice provider may take.</summary>
		public static int ProviderTimeoutSeconds = 10;

		/// <summary>Longest one email may take. Longer than the rest: reports with attachments go through the same sender.</summary>
		public static int EmailTimeoutSeconds = 30;

		/// <summary>
		/// Longest one recipient's page on one channel may take in all, lookups and provider failover included. Must leave room
		/// for a text's two carriers. A page over the limit gives up its place in line.
		/// </summary>
		public static int SendLimitSeconds = 35;

		/// <summary>How many calls one worker pages at the same time.</summary>
		public static int CallsInParallel = 3;

		/// <summary>How many recipients of one call are paged at the same time, by channel. No channel waits for another.</summary>
		public static int PushInParallel = 10;
		public static int SmsInParallel = 8;
		public static int VoiceInParallel = 8;
		public static int EmailInParallel = 4;
		public static int ChatInParallel = 4;

		/// <summary>How often a call broadcast that reached nobody goes back to the queue, waiting longer each time (5 seconds up to a minute).</summary>
		public static int MaxBroadcastRetries = 8;

		public static TimeSpan ProviderTimeout => TimeSpan.FromSeconds(Math.Max(1, ProviderTimeoutSeconds));

		public static TimeSpan EmailTimeout => TimeSpan.FromSeconds(Math.Max(1, EmailTimeoutSeconds));

		public static TimeSpan SendLimit => TimeSpan.FromSeconds(Math.Max(1, SendLimitSeconds));
	}
}
