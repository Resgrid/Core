using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Framework
{
	/// <summary>
	/// Guards against Server-Side Request Forgery (SSRF) wherever a department, or anyone, chooses where Resgrid connects (workflow
	/// steps, SSO identity providers): only public internet addresses, never
	/// loopback, private, link-local, carrier-grade NAT, cloud-metadata, multicast, reserved or tunnelled forms of them.
	/// <para>
	/// Checking a name and then letting a client look it up again is not enough: a DNS server the attacker runs can answer the
	/// check with a public address and the connection a moment later with a private one (DNS rebinding), and an HTTP redirect
	/// can send the client somewhere never checked. <see cref="ConnectAsync"/> closes both: it resolves once, checks every
	/// address, and opens the socket to an address it checked. Callers connect through it (HTTP through
	/// <see cref="HttpConnectCallback"/>, which also covers every redirect hop), not through the client library's own lookup.
	/// </para>
	/// </summary>
	public static class PublicNetworkGuard
	{
		/// <summary>How long a guarded connection may take to open.</summary>
		public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

		/// <summary>
		/// Validates a URL string for SSRF risks.
		/// For HTTP/HTTPS executors also enforces that the scheme is https.
		/// </summary>
		/// <param name="url">Full absolute URL to validate.</param>
		/// <param name="requireHttps">When true, rejects http:// URLs.</param>
		/// <returns>(IsAllowed: true, Reason: null) on success; (false, reason) when blocked.</returns>
		public static async Task<(bool IsAllowed, string Reason)> ValidateUrlAsync(string url, bool requireHttps = true)
		{
			if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
				return (false, $"'{url}' is not a valid absolute URL.");

			if (requireHttps && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
				return (false, "Only HTTPS URLs are permitted.");

			if (!string.IsNullOrEmpty(uri.UserInfo))
				return (false, "URLs with embedded credentials are not permitted; use a credential instead.");

			return await ValidateHostAsync(uri.Host);
		}

		/// <summary>
		/// Validates a raw hostname (e.g. from an FTP/SFTP/SMTP credential) for SSRF risks.
		/// </summary>
		public static async Task<(bool IsAllowed, string Reason)> ValidateHostAsync(string host)
		{
			var (addresses, reason) = await ResolveAllowedAsync(host, CancellationToken.None);
			return addresses != null ? (true, null) : (false, reason);
		}

		/// <summary>
		/// Resolves <paramref name="host"/> (a name or an address literal) and returns its addresses only when every one of them
		/// is public; otherwise null and the reason. A name with any blocked address is refused outright, so a DNS answer mixing
		/// public and private addresses cannot be used to pick the private one.
		/// </summary>
		public static async Task<(IPAddress[] Addresses, string Reason)> ResolveAllowedAsync(string host, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(host))
				return (null, "Host is empty.");

			host = host.Trim().TrimEnd('.');
			if (host.StartsWith("[", StringComparison.Ordinal) && host.EndsWith("]", StringComparison.Ordinal))
				host = host.Substring(1, host.Length - 2);

			if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
			    host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
			    host.Equals("ip6-localhost", StringComparison.OrdinalIgnoreCase) ||
			    host.Equals("ip6-loopback", StringComparison.OrdinalIgnoreCase))
				return (null, $"Connections to '{host}' are not permitted.");

			IPAddress[] addresses;
			if (IPAddress.TryParse(host, out var literal))
			{
				addresses = new[] { literal };
			}
			else
			{
				try
				{
					addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
				}
				catch (SocketException)
				{
					// If DNS resolution fails, block the request — don't allow unresolvable hosts.
					return (null, $"Could not resolve hostname '{host}'. Only resolvable, non-private hosts are permitted.");
				}
				catch (ArgumentException)
				{
					return (null, $"'{host}' is not a valid hostname.");
				}
			}

			if (addresses == null || addresses.Length == 0)
				return (null, $"Could not resolve hostname '{host}'. Only resolvable, non-private hosts are permitted.");

			foreach (var addr in addresses)
			{
				var reason = GetBlockedReason(addr);
				if (reason != null)
					return (null, $"Host '{host}' resolves to a blocked address ({addr}): {reason}");
			}

			return (addresses, null);
		}

		/// <summary>
		/// Opens a TCP connection to <paramref name="host"/>:<paramref name="port"/> on an address that passed the check, trying
		/// each in turn. Throws <see cref="PublicNetworkBlockedException"/> when the host is not allowed, or the last socket error when none
		/// of its addresses answered.
		/// </summary>
		public static async Task<Socket> ConnectAsync(string host, int port, CancellationToken cancellationToken)
		{
			if (port <= 0 || port > 65535)
				throw new PublicNetworkBlockedException($"Port {port} is not a valid TCP port.");

			var (addresses, reason) = await ResolveAllowedAsync(host, cancellationToken);
			if (addresses == null)
				throw new PublicNetworkBlockedException(reason);

			Exception last = null;
			foreach (var address in addresses)
			{
				var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
				try
				{
					using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
					timeout.CancelAfter(ConnectTimeout);
					await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
					return socket;
				}
				catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
				{
					socket.Dispose();
					last = ex is OperationCanceledException ? new TimeoutException($"Connecting to '{host}' on port {port} timed out.") : ex;
				}
				catch
				{
					socket.Dispose();
					throw;
				}
			}

			throw last ?? new SocketException((int)SocketError.HostNotFound);
		}

		/// <summary>
		/// A <see cref="System.Net.Http.SocketsHttpHandler.ConnectCallback"/>: every connection the handler
		/// opens, the first and each redirect hop, goes through <see cref="ConnectAsync"/>.
		/// </summary>
		public static async ValueTask<System.IO.Stream> HttpConnectCallback(System.Net.Http.SocketsHttpConnectionContext context, CancellationToken cancellationToken)
		{
			var socket = await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken);
			return new NetworkStream(socket, ownsSocket: true);
		}

		/// <summary>
		/// <see cref="HttpConnectCallback(System.Net.Http.SocketsHttpConnectionContext, CancellationToken)"/>, unless the
		/// installation allows private networks for this use (read on every connection, so a configuration change applies at once):
		/// then an ordinary connection. For self-hosted installations whose services live on their own network.
		/// </summary>
		public static async ValueTask<System.IO.Stream> HttpConnectCallback(System.Net.Http.SocketsHttpConnectionContext context, CancellationToken cancellationToken,
			bool allowPrivateNetworks)
		{
			if (!allowPrivateNetworks)
				return await HttpConnectCallback(context, cancellationToken);

			var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
			try
			{
				await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
				return new NetworkStream(socket, ownsSocket: true);
			}
			catch
			{
				socket.Dispose();
				throw;
			}
		}

		/// <summary>Why <paramref name="address"/> may not be reached, or null when it is a public address.</summary>
		public static string GetBlockedReason(IPAddress address)
		{
			if (address == null)
				return "no address";

			// Normalize IPv4-mapped IPv6 addresses (::ffff:10.x.x.x) to IPv4
			if (address.IsIPv4MappedToIPv6)
				address = address.MapToIPv4();

			if (IPAddress.IsLoopback(address))
				return "loopback address";

			if (address.AddressFamily == AddressFamily.InterNetwork)
				return GetBlockedIPv4Reason(address.GetAddressBytes());

			if (address.AddressFamily == AddressFamily.InterNetworkV6)
			{
				var bytes = address.GetAddressBytes();

				if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6None))
					return "unspecified address (::)";

				// ::/96 — IPv4-compatible addresses (deprecated): the last four bytes are an IPv4 address.
				if (bytes.Take(12).All(b => b == 0))
					return "IPv4-compatible IPv6 address";

				// 64:ff9b::/96 and 64:ff9b:1::/48 — NAT64: a gateway translates these to the embedded IPv4 address.
				if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b)
					return "NAT64 address (64:ff9b::/32)";

				// 2002::/16 — 6to4: bytes 2-5 are an IPv4 address, which is what the relay ends up reaching.
				if (bytes[0] == 0x20 && bytes[1] == 0x02)
				{
					var embedded = GetBlockedIPv4Reason(new[] { bytes[2], bytes[3], bytes[4], bytes[5] });
					if (embedded != null)
						return $"6to4 address embedding a blocked IPv4 address ({embedded})";
				}

				// 2001::/32 — Teredo tunnelling.
				if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
					return "Teredo address (2001::/32)";

				// 2001:db8::/32 — documentation.
				if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
					return "documentation address (2001:db8::/32)";

				// fc00::/7 — unique local
				if ((bytes[0] & 0xFE) == 0xFC)
					return "IPv6 unique-local address (fc00::/7)";

				// fe80::/10 — link-local
				if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
					return "IPv6 link-local address (fe80::/10)";

				// fec0::/10 — site-local (deprecated, still routed internally by some networks)
				if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0xC0)
					return "IPv6 site-local address (fec0::/10)";

				// ff00::/8 — multicast
				if (bytes[0] == 0xFF)
					return "IPv6 multicast address";

				// fd00:ec2::254 (AWS IMDS over IPv6) is inside fc00::/7 above.
				return null;
			}

			return "unsupported address family";
		}

		private static string GetBlockedIPv4Reason(IReadOnlyList<byte> bytes)
		{
			// 0.0.0.0/8 — "this network"; 0.0.0.0 reaches the local host on many systems.
			if (bytes[0] == 0)
				return "unspecified address (0.x.x.x)";
			// 127.0.0.0/8
			if (bytes[0] == 127)
				return "loopback address";
			// 10.0.0.0/8
			if (bytes[0] == 10)
				return "RFC-1918 private range (10.x.x.x)";
			// 172.16.0.0/12
			if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
				return "RFC-1918 private range (172.16-31.x.x)";
			// 192.168.0.0/16
			if (bytes[0] == 192 && bytes[1] == 168)
				return "RFC-1918 private range (192.168.x.x)";
			// 169.254.0.0/16 (link-local, including the 169.254.169.254 cloud metadata service)
			if (bytes[0] == 169 && bytes[1] == 254)
				return "link-local address";
			// 100.64.0.0/10 (CGNAT shared space — often used for cloud internal, including 100.100.100.200 metadata)
			if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
				return "CGNAT shared address space";
			// 192.0.0.0/24 (IETF protocol assignments) and 192.0.2.0/24 (documentation)
			if (bytes[0] == 192 && bytes[1] == 0 && (bytes[2] == 0 || bytes[2] == 2))
				return "reserved address (192.0.0.0/24, 192.0.2.0/24)";
			// 198.18.0.0/15 (benchmarking, used for internal networks)
			if (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))
				return "benchmarking range (198.18.0.0/15)";
			// 198.51.100.0/24 and 203.0.113.0/24 (documentation)
			if ((bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) || (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113))
				return "documentation range";
			// 224.0.0.0/4 multicast, 240.0.0.0/4 reserved (and 255.255.255.255 broadcast)
			if (bytes[0] >= 224)
				return "multicast, reserved or broadcast address";

			return null;
		}
	}

	/// <summary>A connection <see cref="PublicNetworkGuard"/> refused: the host is not, or does not resolve only to, public addresses.</summary>
	public sealed class PublicNetworkBlockedException : Exception
	{
		public PublicNetworkBlockedException(string message) : base(message)
		{
		}
	}
}
