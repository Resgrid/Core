using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using ProxyNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// Second step of caller-IP resolution, run straight after ForwardedHeadersMiddleware by
	/// <see cref="ResgridForwardedHeadersExtensions.UseResgridForwardedHeaders"/>. When X-Forwarded-For did not lead out of
	/// the ingress proxy network (the header was missing, or held only proxy addresses), the address is still a proxy's,
	/// such as the 10.42.x.0 a kube-proxy SNAT hop leaves. Then, and only then, the configured client IP headers
	/// (WebConfig.TrustedClientIpHeaders, CF-Connecting-IP by default, which Cloudflare overwrites on every request) are
	/// read in order and the first holding exactly one valid address outside the proxy network becomes the caller's (one
	/// naming a proxy address, such as an X-Real-IP a hop filled in with its peer, is passed over for the next header).
	/// A request whose address is outside the proxy network, a real client or an untrusted peer, is never touched, so a
	/// client that reaches the app directly cannot choose its address with these headers either.
	/// </summary>
	public sealed class TrustedClientIpHeaderMiddleware
	{
		/// <summary>
		/// Turns the client IP headers off. The config loader skips empty values, so an env or JSON file cannot set
		/// WebConfig.TrustedClientIpHeaders to empty; it sets this instead.
		/// </summary>
		public const string DisabledValue = "none";

		// Headers whose presence says the request came through a proxy chain. Only their names are ever reported, never
		// their values. X-Original-For/-Proto are where ForwardedHeadersMiddleware moves the values it consumed.
		private static readonly string[] ForwardingHeaderNames =
		{
			"X-Forwarded-For", "X-Original-For", "X-Forwarded-Proto", "X-Original-Proto", "X-Forwarded-Host", "Forwarded",
			"X-Real-IP", "True-Client-IP", "CF-Connecting-IP"
		};

		private readonly RequestDelegate _next;
		private readonly IReadOnlyList<ProxyNetwork> _proxyNetworks;
		private readonly IReadOnlyList<string> _clientIpHeaders;
		private readonly string _proxyNetworkText;
		private readonly Action<string> _reportLostClientIp;
		private int _lostClientIpReported;

		/// <param name="next">The rest of the pipeline.</param>
		/// <param name="proxyNetwork">WebConfig.IngressProxyNetwork: the same network ForwardedHeadersSetup trusts.</param>
		/// <param name="proxyNetworkCidr">WebConfig.IngressProxyNetworkCidr.</param>
		/// <param name="trustedClientIpHeaders">WebConfig.TrustedClientIpHeaders: comma-separated, in order; empty or
		/// <see cref="DisabledValue"/> reads none.</param>
		/// <param name="reportLostClientIp">Called once, with a message naming the forwarding headers present (never
		/// their values), the first time a request from the proxy network carries forwarding headers and still ends with
		/// a proxy address. Null reports nothing.</param>
		public TrustedClientIpHeaderMiddleware(RequestDelegate next, string proxyNetwork, int proxyNetworkCidr,
			string trustedClientIpHeaders, Action<string> reportLostClientIp)
		{
			_next = next ?? throw new ArgumentNullException(nameof(next));
			_proxyNetworks = ForwardedHeadersSetup.ParseProxyNetworks(proxyNetwork, proxyNetworkCidr);
			_clientIpHeaders = ParseHeaderNames(trustedClientIpHeaders);
			_proxyNetworkText = $"{proxyNetwork}/{proxyNetworkCidr}";
			_reportLostClientIp = reportLostClientIp;
		}

		public Task Invoke(HttpContext context)
		{
			ResolveClientAddress(context);
			return _next(context);
		}

		/// <summary>
		/// Applies the client IP headers to <paramref name="context"/> when its address is still inside the proxy network,
		/// and reports (once) when no client address could be found.
		/// </summary>
		public void ResolveClientAddress(HttpContext context)
		{
			var connection = context.Connection;

			if (!ForwardedHeadersSetup.IsInProxyNetwork(connection.RemoteIpAddress, _proxyNetworks))
				return;

			var headers = context.Request.Headers;
			foreach (var headerName in _clientIpHeaders)
			{
				if (headers.TryGetValue(headerName, out var values) && TryParseSingleAddress(values, out var clientAddress) &&
				    !ForwardedHeadersSetup.IsInProxyNetwork(clientAddress, _proxyNetworks))
				{
					connection.RemoteIpAddress = clientAddress;
					// The port was the proxy's; the header carries none for the client.
					connection.RemotePort = 0;
					return;
				}
			}

			ReportLostClientIp(headers);
		}

		/// <summary>
		/// The header names to read, in order: trimmed, blanks dropped, duplicates removed. Empty or
		/// <see cref="DisabledValue"/> yields none.
		/// </summary>
		public static IReadOnlyList<string> ParseHeaderNames(string trustedClientIpHeaders)
		{
			if (string.IsNullOrWhiteSpace(trustedClientIpHeaders) ||
			    string.Equals(trustedClientIpHeaders.Trim(), DisabledValue, StringComparison.OrdinalIgnoreCase))
				return Array.Empty<string>();

			return trustedClientIpHeaders
				.Split(',')
				.Select(x => x.Trim())
				.Where(x => x.Length > 0)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray();
		}

		/// <summary>
		/// Exactly one value holding exactly one address. A list ("a, b"), a repeated header, a port or zone suffix, an
		/// unspecified address and IPv4 shorthand that IPAddress.TryParse would still accept ("10", "0x0a.1", "010.0.0.1")
		/// are all refused: the header names one client or it is ignored.
		/// </summary>
		public static bool TryParseSingleAddress(StringValues values, out IPAddress address)
		{
			address = null;

			if (values.Count != 1)
				return false;

			var raw = values[0]?.Trim();
			if (string.IsNullOrEmpty(raw) || raw.Any(c => c == ',' || c == '[' || c == ']' || c == '%' || char.IsWhiteSpace(c)))
				return false;

			if (!IPAddress.TryParse(raw, out var parsed))
				return false;

			// IPv4 must be in canonical dotted-quad form; TryParse also accepts the inet_aton shorthands.
			if (parsed.AddressFamily == AddressFamily.InterNetwork && !string.Equals(parsed.ToString(), raw, StringComparison.Ordinal))
				return false;

			// The unspecified and broadcast addresses, in their IPv4-mapped IPv6 forms (::ffff:0.0.0.0) too.
			var plain = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
			if (plain.Equals(IPAddress.Any) || plain.Equals(IPAddress.IPv6Any) || plain.Equals(IPAddress.None))
				return false;

			address = parsed;
			return true;
		}

		private void ReportLostClientIp(IHeaderDictionary headers)
		{
			if (_reportLostClientIp == null)
				return;

			// A request with no forwarding header at all came from inside the network on its own, a kubelet probe or a
			// service calling another directly, not through the proxy chain. Reporting those would spend the one report
			// on noise and hide the real misconfiguration.
			var present = ForwardingHeaderNames
				.Concat(_clientIpHeaders)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.Where(headers.ContainsKey)
				.ToList();

			if (present.Count == 0)
				return;

			if (Interlocked.Exchange(ref _lostClientIpReported, 1) != 0)
				return;

			var configured = _clientIpHeaders.Count > 0 ? string.Join(", ", _clientIpHeaders) : "none configured";
			var message =
				$"Caller IP not resolved: a request from the trusted proxy network {_proxyNetworkText} carried forwarding headers " +
				$"[{string.Join(", ", present)}], but neither X-Forwarded-For nor the trusted client IP headers ({configured}) named an " +
				"address outside that network, so audit logs, sessions and per-IP limits are recording a proxy's address. Either a " +
				"proxy in the chain does not pass the client address on (check WebConfig.IngressProxyNetwork and " +
				"WebConfig.TrustedClientIpHeaders against the proxy chain), or the client itself is inside the proxy network. " +
				"Reported once per process.";

			try
			{
				_reportLostClientIp(message);
			}
			catch
			{
				// Reporting must never fail the request it is reporting on.
			}
		}
	}
}
