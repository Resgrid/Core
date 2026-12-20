using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using ProxyNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// Decides which proxies may set the caller's address through X-Forwarded-For. Shared by every ASP.NET host so the
	/// trust boundary cannot drift between them: whatever ForwardedHeadersMiddleware accepts becomes
	/// HttpContext.Connection.RemoteIpAddress, which audit logs, session tracking and per-IP limits all record.
	/// </summary>
	public static class ForwardedHeadersSetup
	{
		private const int Ipv4MappedPrefixBits = 96;

		/// <summary>
		/// Trusts X-Forwarded-For and X-Forwarded-Proto only from the configured proxy network (see
		/// <see cref="ParseProxyNetworks"/>). ForwardLimit is lifted so the middleware walks X-Forwarded-For right to left
		/// through every trusted hop and stops at the first address outside the network: with the default limit of 1 a
		/// chain of two trusted hops (Cloudflare tunnel, then a kube-proxy SNAT hop) recorded the inner hop, a 10.42.x
		/// address, instead of the client. Lifting it does not let a client spoof: entries left of the first untrusted
		/// address are never read, and an untrusted peer's header is not read at all.
		/// </summary>
		public static void Configure(ForwardedHeadersOptions options, string proxyNetwork, int proxyNetworkCidr)
		{
			options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
			options.ForwardLimit = null;

			foreach (var network in ParseProxyNetworks(proxyNetwork, proxyNetworkCidr))
				options.KnownNetworks.Add(network);
		}

		/// <summary>
		/// The configured proxy network in the forms a peer address can arrive in. An IPv4 network is also returned in
		/// IPv4-mapped IPv6 form, because Kestrel on a dual-stack socket reports IPv4 peers as ::ffff:a.b.c.d.
		/// The mapped form's prefix length is offset by the 96 bits of ::ffff:0:0/96: keeping the IPv4 length there would
		/// describe ::/n, which contains every IPv4-mapped address and so trusts any IPv4 client as a proxy.
		/// A network or prefix that does not parse yields nothing, so nothing beyond the framework's loopback defaults is
		/// trusted.
		/// </summary>
		public static IReadOnlyList<ProxyNetwork> ParseProxyNetworks(string proxyNetwork, int proxyNetworkCidr)
		{
			var networks = new List<ProxyNetwork>();

			if (string.IsNullOrWhiteSpace(proxyNetwork) || !IPAddress.TryParse(proxyNetwork, out var network))
				return networks;

			if (network.IsIPv4MappedToIPv6)
			{
				// Configured in mapped form (::ffff:a.b.c.d): accept the IPv4 prefix length or the full IPv6 one.
				network = network.MapToIPv4();
				if (proxyNetworkCidr > 32)
					proxyNetworkCidr -= Ipv4MappedPrefixBits;
			}

			if (network.AddressFamily == AddressFamily.InterNetwork)
			{
				if (proxyNetworkCidr < 0 || proxyNetworkCidr > 32)
					return networks;

				networks.Add(new ProxyNetwork(network, proxyNetworkCidr));
				networks.Add(new ProxyNetwork(network.MapToIPv6(), Ipv4MappedPrefixBits + proxyNetworkCidr));
			}
			else if (network.AddressFamily == AddressFamily.InterNetworkV6)
			{
				if (proxyNetworkCidr < 0 || proxyNetworkCidr > 128)
					return networks;

				networks.Add(new ProxyNetwork(network, proxyNetworkCidr));
			}

			return networks;
		}

		/// <summary>
		/// True when <paramref name="address"/> lies inside one of <paramref name="networks"/> (from
		/// <see cref="ParseProxyNetworks"/>). An IPv4-mapped address is also checked in its IPv4 form, the way
		/// ForwardedHeadersMiddleware checks a peer, so ::ffff:10.42.3.4 and 10.42.3.4 always get the same answer.
		/// The framework's loopback defaults are deliberately not included: this answers "is it our ingress proxy".
		/// </summary>
		public static bool IsInProxyNetwork(IPAddress address, IReadOnlyList<ProxyNetwork> networks)
		{
			if (address == null || networks == null || networks.Count == 0)
				return false;

			var ipv4Form = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : null;

			foreach (var network in networks)
			{
				if (network.Contains(address) || (ipv4Form != null && network.Contains(ipv4Form)))
					return true;
			}

			return false;
		}
	}
}
