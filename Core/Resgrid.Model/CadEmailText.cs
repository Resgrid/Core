using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Resgrid.Model
{
	/// <summary>What a CAD email asks for besides its content: nothing, closing the call, or cancelling it.</summary>
	public enum CadEmailCloseKinds
	{
		None = 0,
		Close = 1,
		Cancel = 2
	}

	/// <summary>
	/// Pure text rules of CAD email updates (cad-email-call-updates-plan.md §4.2, §4.8): reading the CAD call ID, spotting a close
	/// or cancel phrase, normalising IDs and values for comparison, and the value hashes kept in the update ledger.
	/// </summary>
	public static class CadEmailText
	{
		/// <summary>Patterns get this long to match, so a pattern that backtracks badly cannot hold up an inbound email.</summary>
		public static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);

		private static readonly Regex Whitespace = new Regex(@"\s+", RegexOptions.Compiled);
		// "<" cannot sit inside a tag: an email body full of unclosed "<" is scanned once, not once per "<" (which was quadratic).
		private static readonly Regex Tags = new Regex(@"<[^<>]*>", RegexOptions.Compiled);
		// What a reader never sees: comments (an unclosed one hides the rest, as it does in a mail client), scripts, styles, the
		// title and Office XML. "<" cannot sit inside the opening tag and an unclosed block runs to the end, so the body is
		// scanned once however many of them it holds. A self-closing one ("<title/>", as XHTML and XSLT tools write an empty
		// element) holds nothing: it is left to Tags, not read as an unclosed block that hides the rest of the body.
		private static readonly Regex NonTextBlocks = new Regex(@"<!--[\s\S]*?(?:-->|$)|<(script|style|title|xml)\b[^<>]*(?<!/)>[\s\S]*?(?:</\1\s*>|$)",
			RegexOptions.Compiled | RegexOptions.IgnoreCase);
		private const string TableTagNames = "table|caption|colgroup|col|thead|tbody|tfoot|tr|td|th";
		// Whitespace between two table tags is the source's indentation, which a mail client does not show: dropping it keeps a
		// pretty-printed row on one line.
		private static readonly Regex TableLayoutWhitespace = new Regex(@"(</?(?:" + TableTagNames + @")\b[^<>]*>)\s+(?=</?(?:" + TableTagNames + @")\b)",
			RegexOptions.Compiled | RegexOptions.IgnoreCase);
		// A cell starts with a space, so "<td>Call:</td><td>Fire</td>" reads "Call: Fire" on the row's line.
		private static readonly Regex CellTags = new Regex(@"<(?:td|th)\b[^<>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
		private static readonly Regex BreakTags = new Regex(@"</?(?:br|hr|p|div|tr|li|ul|ol|table|pre|blockquote|h[1-6])\b[^<>]*>",
			RegexOptions.Compiled | RegexOptions.IgnoreCase);
		private static readonly Regex LineBreaks = new Regex(@"\r\n|\r|\n", RegexOptions.Compiled);

		/// <summary>
		/// The CAD call ID an email carries under <paramref name="config"/>, normalised, or null. <paramref name="formatKey"/> is the
		/// format's own key (<see cref="CallEmailParseResult.MatchKey"/>) for <see cref="CadCallIdSources.FromFormat"/>.
		/// </summary>
		public static string ExtractCallId(EmailCallUpdateConfig config, CallEmail email, string formatKey)
		{
			if (config == null)
				return null;

			switch (config.GetIdSource())
			{
				case CadCallIdSources.FromFormat:
					return NormalizeId(formatKey);
				case CadCallIdSources.Label:
					return NormalizeId(SearchAreas(config, email).Select(text => AfterLabel(text, config.IdLabel)).FirstOrDefault(v => v != null));
				case CadCallIdSources.Pattern:
					return NormalizeId(SearchAreas(config, email).Select(text => FirstGroup(text, config.IdPattern)).FirstOrDefault(v => v != null));
				default:
					return null;
			}
		}

		/// <summary>
		/// What the update engine gets for an email the department's format read as no call: when the CAD update settings read it as a
		/// close or cancel carrying a CAD call ID they find without the format (an Active911 "CLOSED …" page has no "active" in its
		/// subject), a stand-in call (subject and text) for the engine to close or note the matched call with; otherwise null. The
		/// caller never lets the engine create a call from it.
		/// </summary>
		public static CallEmailParseResult CloseOnlyParse(EmailCallUpdateConfig config, CallEmail email, int departmentId, int priority)
		{
			if (config == null || !config.Enabled || email == null || DetectClose(config, email) == CadEmailCloseKinds.None)
				return null;

			// An ID the format reads (FromFormat) is not there: the format found nothing in this email.
			if (ExtractCallId(config, email, null) == null)
				return null;

			return new CallEmailParseResult
			{
				Call = new Call { DepartmentId = departmentId, Name = email.Subject, NatureOfCall = BodyText(email), Priority = priority }
			};
		}

		/// <summary>Whether the email is the CAD closing or cancelling the call (cancel phrases are checked first).</summary>
		public static CadEmailCloseKinds DetectClose(EmailCallUpdateConfig config, CallEmail email)
		{
			if (config == null || email == null)
				return CadEmailCloseKinds.None;

			var cancel = config.GetCancelPhrases();
			var close = config.GetClosePhrases();
			if (cancel.Count == 0 && close.Count == 0)
				return CadEmailCloseKinds.None;

			var texts = new[] { email.Subject, BodyText(email) };
			if (cancel.Any(p => texts.Any(t => ContainsPhrase(t, p))))
				return CadEmailCloseKinds.Cancel;
			if (close.Any(p => texts.Any(t => ContainsPhrase(t, p))))
				return CadEmailCloseKinds.Close;

			return CadEmailCloseKinds.None;
		}

		/// <summary>An ID as compared and stored: trimmed, inner whitespace collapsed, null when empty or longer than 100 characters.</summary>
		public static string NormalizeId(string id)
		{
			if (string.IsNullOrWhiteSpace(id))
				return null;

			var normalized = Whitespace.Replace(id.Trim(), " ");
			return normalized.Length > CallEmailUpdate.MaxCadCallIdLength ? null : normalized;
		}

		/// <summary>True when two IDs are the same CAD call (normalised, case ignored).</summary>
		public static bool SameId(string a, string b)
		{
			var x = NormalizeId(a);
			var y = NormalizeId(b);
			return x != null && y != null && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>A value as compared for "did it change": trimmed, inner whitespace collapsed, case ignored by <see cref="SameValue"/>.</summary>
		public static string NormalizeValue(string value)
		{
			return string.IsNullOrWhiteSpace(value) ? string.Empty : Whitespace.Replace(value.Trim(), " ");
		}

		public static bool SameValue(string a, string b)
		{
			return string.Equals(NormalizeValue(a), NormalizeValue(b), StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>SHA-256 (lower-case hex) of a normalised, upper-cased value: the ledger's record of what the CAD set.</summary>
		public static string Hash(string value)
		{
			using (var sha = SHA256.Create())
			{
				var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(NormalizeValue(value).ToUpperInvariant()));
				var sb = new StringBuilder(bytes.Length * 2);
				foreach (var b in bytes)
					sb.Append(b.ToString("x2"));
				return sb.ToString();
			}
		}

		/// <summary>
		/// The email's body as plain text: the text part as the sender wrote it, else the HTML part read as text
		/// (<see cref="HtmlToText"/>). The text part comes first because the inbound endpoint has already decoded the HTML part's
		/// entities, so text the sender escaped ("&amp;lt;head&amp;gt; injury") reads as markup there.
		/// </summary>
		public static string BodyText(CallEmail email)
		{
			if (email == null)
				return null;

			if (!string.IsNullOrWhiteSpace(email.TextBody))
				return email.TextBody;

			return HtmlToText(email.Body);
		}

		/// <summary>
		/// An HTML body as the lines a CAD page shows, for the line-by-line readers (labels, "Call:" lines, the call ID). The title,
		/// styles, scripts and comments are dropped; block tags and table rows start lines; a row's cells share its line, a space
		/// apart, so "&lt;tr&gt;&lt;td&gt;ID:&lt;/td&gt;&lt;td&gt;26-1&lt;/td&gt;&lt;/tr&gt;" is the line "ID: 26-1". Line breaks in the text itself are kept (a
		/// CAD's &lt;pre&gt; block), each line is trimmed and blank lines are dropped.
		/// </summary>
		public static string HtmlToText(string html)
		{
			if (string.IsNullOrWhiteSpace(html))
				return html;

			var text = NonTextBlocks.Replace(html, string.Empty);
			text = TableLayoutWhitespace.Replace(text, "$1");
			text = CellTags.Replace(text, " ");
			text = BreakTags.Replace(text, "\n");
			text = WebUtility.HtmlDecode(Tags.Replace(text, string.Empty));

			var lines = LineBreaks.Split(text).Select(line => line.Trim()).Where(line => line.Length > 0);
			return string.Join("\n", lines);
		}

		/// <summary>
		/// The first word after <paramref name="label"/> on the same line, ignoring case; separators such as ":", "#" or "-" right
		/// after the label are skipped. The label is a whole word: "ID" does not match inside "VALID" or "IDENT". Null when the label
		/// is not there or nothing follows it.
		/// </summary>
		public static string AfterLabel(string text, string label)
		{
			if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(label))
				return null;

			var trimmedLabel = label.Trim();
			var index = text.IndexOf(trimmedLabel, StringComparison.OrdinalIgnoreCase);
			while (index >= 0)
			{
				var end = index + trimmedLabel.Length;
				// A label that starts or ends with a letter or digit must not run into one ("Call #" may be followed by "123" directly).
				var startsWord = index == 0 || !char.IsLetterOrDigit(text[index - 1]) || !char.IsLetterOrDigit(trimmedLabel[0]);
				var endsWord = end >= text.Length || !char.IsLetterOrDigit(text[end]) || !char.IsLetterOrDigit(trimmedLabel[trimmedLabel.Length - 1]);
				if (startsWord && endsWord)
				{
					var rest = text.Substring(end);
					var lineEnd = rest.IndexOfAny(new[] { '\r', '\n' });
					var line = (lineEnd >= 0 ? rest.Substring(0, lineEnd) : rest).TrimStart(' ', '\t', ':', '#', '-', '=', '.');
					var word = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
					if (!string.IsNullOrWhiteSpace(word))
						return word.Trim().TrimEnd(',', ';', '.');
				}

				index = text.IndexOf(trimmedLabel, end, StringComparison.OrdinalIgnoreCase);
			}

			return null;
		}

		/// <summary>The first capture group of <paramref name="pattern"/> in <paramref name="text"/>; null on no match, a bad pattern or a timeout.</summary>
		public static string FirstGroup(string text, string pattern)
		{
			if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(pattern))
				return null;

			try
			{
				var match = Regex.Match(text, pattern.Trim(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout);
				if (!match.Success)
					return null;

				return match.Groups.Count > 1 && match.Groups[1].Success ? match.Groups[1].Value : null;
			}
			catch (RegexMatchTimeoutException)
			{
				return null;
			}
			catch (ArgumentException)
			{
				return null;
			}
		}

		/// <summary>Whole-phrase, case-insensitive: "closed" does not match inside "disclosed".</summary>
		public static bool ContainsPhrase(string text, string phrase)
		{
			if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(phrase))
				return false;

			var pattern = @"(?<![\p{L}\p{N}])" + Regex.Escape(phrase.Trim()) + @"(?![\p{L}\p{N}])";
			try
			{
				return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout);
			}
			catch (RegexMatchTimeoutException)
			{
				return false;
			}
		}

		private static IEnumerable<string> SearchAreas(EmailCallUpdateConfig config, CallEmail email)
		{
			if (email == null)
				yield break;

			switch (config.GetIdSearchIn())
			{
				case CadCallIdSearchAreas.Subject:
					yield return email.Subject;
					break;
				case CadCallIdSearchAreas.Body:
					yield return BodyText(email);
					break;
				default:
					yield return email.Subject;
					yield return BodyText(email);
					break;
			}
		}
	}
}
