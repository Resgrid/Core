using System;
using Microsoft.AspNetCore.Builder;

namespace Resgrid.Web.Helpers
{
	public static class ResgridForwardedHeadersExtensions
	{
		/// <summary>
		/// Resolves the caller's address for every host the same way; use it in place of UseForwardedHeaders(), first in
		/// the pipeline. Runs ForwardedHeadersMiddleware with the ForwardedHeadersOptions the host registered through
		/// <see cref="ForwardedHeadersSetup.Configure"/> (X-Forwarded-For walked through every trusted hop), then
		/// <see cref="TrustedClientIpHeaderMiddleware"/> (a header such as CF-Connecting-IP, only while the address is
		/// still a proxy's). Pass the same network the options were configured with. The pipeline is built once per
		/// process, so <paramref name="reportLostClientIp"/> is called at most once per process.
		/// </summary>
		public static IApplicationBuilder UseResgridForwardedHeaders(this IApplicationBuilder app, string proxyNetwork,
			int proxyNetworkCidr, string trustedClientIpHeaders, Action<string> reportLostClientIp)
		{
			ArgumentNullException.ThrowIfNull(app);

			app.UseForwardedHeaders();
			app.Use(next => new TrustedClientIpHeaderMiddleware(next, proxyNetwork, proxyNetworkCidr, trustedClientIpHeaders,
				reportLostClientIp).Invoke);

			return app;
		}
	}
}
