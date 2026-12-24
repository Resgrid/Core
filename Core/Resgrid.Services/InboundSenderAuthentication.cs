using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Resgrid.Services
{
	/// <summary>
	/// Whether an inbound email's From address can be answered. Anyone can write any From, so a reply to an unauthenticated one would
	/// mail whoever the sender chose to name. Judged from what the inbound mail service adds to a message's headers: its SPF result
	/// (Received-SPF, for the envelope sender) and its DKIM tests (X-Spam-Tests, DKIM_VALID_AU: signed by the From domain itself).
	/// </summary>
	public static class InboundSenderAuthentication
	{
		private const string SpfHeader = "Received-SPF";
		private const string TestsHeader = "X-Spam-Tests";
		private const string AuthorSignedTest = "DKIM_VALID_AU";
		private const string UnverifiedSuffix = " (sender not verified)";

		private static readonly Regex EnvelopeFrom = new Regex(@"envelope-from=[""<]*([^\s;"">]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

		/// <summary>
		/// True when the From address is backed by the sending domain, false when it is not (including when the checks found nothing),
		/// null when the message carries neither result. A sender can add either header to their own message, but not take away the
		/// mail service's, so every one present has to agree. The mail service sometimes skips its spam scan and then adds no tests of its
		/// own, so tests count only where it puts them: ahead of its SPF result. A sender's own headers all come after that.
		/// </summary>
		public static bool? IsAuthenticated(string from, IEnumerable<KeyValuePair<string, string>> headers)
		{
			var list = (headers ?? Enumerable.Empty<KeyValuePair<string, string>>()).ToList();
			var spf = Values(list, SpfHeader);
			var tests = Values(list, TestsHeader);

			if (spf.Count == 0 && tests.Count == 0)
				return null;

			var domain = DomainOf(from);
			if (domain == null)
				return false;

			if (HasServiceTests(list) && tests.All(x => x.Split(',', ' ').Any(t => t.Trim().Equals(AuthorSignedTest, StringComparison.OrdinalIgnoreCase))))
				return true;

			return spf.Count > 0 && spf.All(x => x.TrimStart().StartsWith("pass", StringComparison.OrdinalIgnoreCase) && IsAligned(EnvelopeDomain(x), domain));
		}

		/// <summary>
		/// The address to keep as the sender of a desk item: as received when it can be answered, else in a form that still shows the
		/// dispatcher who the email claims to be from but is not an address, so the desk offers no reply to it.
		/// </summary>
		public static string ReplyableSender(string from, IEnumerable<KeyValuePair<string, string>> headers)
		{
			if (string.IsNullOrWhiteSpace(from) || IsAuthenticated(from, headers) != false)
				return from;

			return from.Trim().Replace("@", " at ") + UnverifiedSuffix;
		}

		private static bool HasServiceTests(List<KeyValuePair<string, string>> headers)
		{
			var tests = headers.FindIndex(x => string.Equals(x.Key, TestsHeader, StringComparison.OrdinalIgnoreCase));
			return tests >= 0 && tests < headers.FindIndex(x => string.Equals(x.Key, SpfHeader, StringComparison.OrdinalIgnoreCase));
		}

		private static List<string> Values(List<KeyValuePair<string, string>> headers, string name) =>
			headers.Where(x => string.Equals(x.Key, name, StringComparison.OrdinalIgnoreCase)).Select(x => x.Value ?? string.Empty).ToList();

		private static string EnvelopeDomain(string spf)
		{
			try
			{
				var match = EnvelopeFrom.Match(spf);
				return match.Success ? DomainOf(match.Groups[1].Value) : null;
			}
			catch (RegexMatchTimeoutException)
			{
				return null;
			}
		}

		private static string DomainOf(string address)
		{
			var at = address?.LastIndexOf('@') ?? -1;
			var domain = at >= 0 ? address.Substring(at + 1).Trim().TrimEnd('.', '>') : null;

			return string.IsNullOrWhiteSpace(domain) ? null : domain;
		}

		// The same domain, or one a subdomain of the other (mail.county.example sends for county.example). A bare top-level domain is neither.
		private static bool IsAligned(string envelope, string from) =>
			envelope != null && (envelope.Equals(from, StringComparison.OrdinalIgnoreCase) || IsSubdomain(envelope, from) || IsSubdomain(from, envelope));

		private static bool IsSubdomain(string candidate, string parent) =>
			parent.Contains('.') && candidate.EndsWith("." + parent, StringComparison.OrdinalIgnoreCase);
	}
}
