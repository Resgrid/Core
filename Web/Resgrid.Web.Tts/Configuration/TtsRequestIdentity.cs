using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Resgrid.Config;
using Resgrid.Web.Helpers;
using Sentry;

namespace Resgrid.Web.Tts.Configuration
{
	public static class TtsRequestIdentity
	{
		public static void ConfigureForwardedHeaders(ForwardedHeadersOptions options)
		{
			ForwardedHeadersSetup.Configure(options, WebConfig.IngressProxyNetwork, WebConfig.IngressProxyNetworkCidr);
		}

		/// <summary>
		/// Resolves the caller's address the same way as the other hosts (see
		/// <see cref="ResgridForwardedHeadersExtensions.UseResgridForwardedHeaders"/>); the rate limiter partitions on it.
		/// </summary>
		public static IApplicationBuilder UseForwardedHeaders(IApplicationBuilder app)
		{
			ArgumentNullException.ThrowIfNull(app);

			var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TtsRequestIdentity).FullName!);

			return app.UseResgridForwardedHeaders(WebConfig.IngressProxyNetwork, WebConfig.IngressProxyNetworkCidr,
				WebConfig.TrustedClientIpHeaders, message => ReportLostClientIp(logger, message));
		}

		public static string ResolveRateLimitPartitionKey(HttpContext httpContext)
		{
			ArgumentNullException.ThrowIfNull(httpContext);

			var remoteIpAddress = httpContext.Connection.RemoteIpAddress;
			if (remoteIpAddress is null)
			{
				return "unknown";
			}

			return remoteIpAddress.AddressFamily == AddressFamily.InterNetworkV6 && remoteIpAddress.IsIPv4MappedToIPv6
				? remoteIpAddress.MapToIPv4().ToString()
				: remoteIpAddress.ToString();
		}

		private static void ReportLostClientIp(ILogger logger, string message)
		{
			// This host does not use Resgrid.Framework.Logging (whose Sentry sink is the API's project). Program.cs clears
			// the logging providers after UseSentry, so an ILogger error may never reach Sentry here; capture the message
			// directly as well. It is a no-op when Sentry is not configured, and happens at most once per process.
			logger.LogError("{Message}", message);
			SentrySdk.CaptureMessage(message, SentryLevel.Error);
		}
	}
}
