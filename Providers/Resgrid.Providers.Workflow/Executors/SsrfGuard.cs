using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;

namespace Resgrid.Providers.Workflow.Executors
{
	/// <summary>
	/// The workflow executors' use of <see cref="PublicNetworkGuard"/>: a step may only reach public internet addresses, checked
	/// when the connection is opened (so neither DNS rebinding nor a redirect reaches a private address).
	/// </summary>
	internal static class SsrfGuard
	{
		internal static TimeSpan ConnectTimeout => PublicNetworkGuard.ConnectTimeout;

		public static Task<(bool IsAllowed, string Reason)> ValidateUrlAsync(string url, bool requireHttps = true) =>
			PublicNetworkGuard.ValidateUrlAsync(url, requireHttps);

		public static Task<(bool IsAllowed, string Reason)> ValidateHostAsync(string host) => PublicNetworkGuard.ValidateHostAsync(host);

		public static Task<(IPAddress[] Addresses, string Reason)> ResolveAllowedAsync(string host, CancellationToken cancellationToken) =>
			PublicNetworkGuard.ResolveAllowedAsync(host, cancellationToken);

		public static Task<System.Net.Sockets.Socket> ConnectAsync(string host, int port, CancellationToken cancellationToken) =>
			PublicNetworkGuard.ConnectAsync(host, port, cancellationToken);

		public static ValueTask<System.IO.Stream> HttpConnectCallback(SocketsHttpConnectionContext context, CancellationToken cancellationToken) =>
			PublicNetworkGuard.HttpConnectCallback(context, cancellationToken);

		internal static string GetBlockedReason(IPAddress address) => PublicNetworkGuard.GetBlockedReason(address);

		/// <summary>
		/// Connects a client library to the first of <paramref name="addresses"/> (each already checked by
		/// <see cref="ResolveAllowedAsync"/>) that answers, in order, as <see cref="ConnectAsync"/> does for a raw socket. A client
		/// given a single address cannot fall back across the host's others itself: an IPv6 address listed first on an IPv4-only
		/// worker, or one server of several that is down, would otherwise fail the step. Only a failure to reach an address
		/// (<paramref name="isUnreachable"/>) moves on to the next; any other error, a refused login say, is thrown at once.
		/// <paramref name="connect"/> disposes its own client when it throws.
		/// </summary>
		internal static async Task<T> ConnectFirstReachableAsync<T>(IPAddress[] addresses, Func<IPAddress, Task<T>> connect,
			Func<Exception, bool> isUnreachable, CancellationToken cancellationToken)
		{
			Exception last = null;
			foreach (var address in addresses ?? Array.Empty<IPAddress>())
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					return await connect(address);
				}
				catch (Exception ex) when (!cancellationToken.IsCancellationRequested && isUnreachable(ex))
				{
					last = ex;
				}
			}

			throw last ?? new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
		}

		/// <summary>A failure to reach an address at all (no route, refused, timed out), as opposed to an answer the server gave.</summary>
		internal static bool IsUnreachable(Exception ex) =>
			ex is System.Net.Sockets.SocketException || ex is TimeoutException ||
			ex?.GetBaseException() is System.Net.Sockets.SocketException || ex?.GetBaseException() is TimeoutException;
	}
}
