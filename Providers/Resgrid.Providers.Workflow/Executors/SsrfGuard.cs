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
	}
}
