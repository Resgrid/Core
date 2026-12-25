using System;
using Resgrid.Services;

namespace Resgrid.Web.Helpers
{
	public static class LinkHelper
	{
		private const int CallImageTokenLifetimeHours = 24;

		public static string GenerateCallImageToken(int callId, int attachmentId)
		{
			return SignedLinkTokens.CreateForIds(SignedLinkTokens.CallImage, callId, attachmentId, DateTime.UtcNow.AddHours(CallImageTokenLifetimeHours));
		}

		public static string ExtratHref(string url)
		{
			int start = url.IndexOf("href=\"") + 6;
			int end = url.IndexOf("\"", start);

			string fullUrl = url.Substring(start, end - start);

			return fullUrl;
		}
	}
}