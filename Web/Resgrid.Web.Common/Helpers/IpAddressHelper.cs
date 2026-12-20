using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// Shared by every ASP.NET host so the recorded caller IP cannot drift between them. Lives in
	/// Resgrid.Web.Common rather than Resgrid.Framework because it takes an <see cref="HttpRequest"/>,
	/// and Framework is referenced by the console and worker hosts that must not pull in ASP.NET Core.
	/// </summary>
	public static class IpAddressHelper
	{
		public static string GetRequestIP(HttpRequest request, bool tryUseXForwardHeader = true)
		{
			// The caller's address is resolved once, by UseResgridForwardedHeaders at the top of every host's pipeline:
			// ForwardedHeadersMiddleware walks X-Forwarded-For right to left through the trusted proxy network
			// (ForwardedHeadersSetup), then TrustedClientIpHeaderMiddleware falls back to a header such as
			// CF-Connecting-IP only when the address is still a proxy's. Never read a request header here: every
			// header, X-Forwarded-For and REMOTE_ADDR included, is whatever the client chose to send. A REMOTE_ADDR
			// header fallback used to live here and let any client write the audit log's IP when the connection had
			// no address.
			string ip = request.HttpContext?.Connection?.RemoteIpAddress?.ToString();

			if (ip.IsNullOrWhitespace())
				throw new Exception("Unable to determine caller's IP.");

			return ip;
		}

		public static List<string> SplitCsv(this string csvList, bool nullOrWhitespaceInputReturnsNull = false)
		{
			if (string.IsNullOrWhiteSpace(csvList))
				return nullOrWhitespaceInputReturnsNull ? null : new List<string>();

			return csvList
				.TrimEnd(',')
				.Split(',')
				.AsEnumerable<string>()
				.Select(s => s.Trim())
				.ToList();
		}

		public static bool IsNullOrWhitespace(this string s)
		{
			return String.IsNullOrWhiteSpace(s);
		}
	}
}
