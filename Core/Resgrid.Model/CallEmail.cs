using System.Collections.Generic;

namespace Resgrid.Model
{
	public class CallEmail
	{
		public string MessageId { get; set; }
		/// <summary>Sender address when the inbound path knows it; used for the AI dispatch sender allowlist.</summary>
		public string From { get; set; }
		public string Subject { get; set; }

		/// <summary>
		/// The message's HTML part when it has one, otherwise its text part (the same string as <see cref="TextBody"/>).
		/// Templates rely on this: a Body that is not the text part is read as HTML (ResgridEmailTemplate strips its markup
		/// before splitting), so a caller with only text must set TextBody to it too, or text that looks like a tag
		/// ("&lt;head&gt; injury") is stripped as one.
		/// </summary>
		public string Body { get; set; }

		/// <summary>The message's text part; null or empty only when the message had nothing but an HTML part.</summary>
		public string TextBody { get; set; }
		public string DispatchAudioFileName { get; set; }
		public byte[] DispatchAudio { get; set; }

		/// <summary>
		/// The email's Date header (UTC) when it had a readable one. Orders CAD updates that arrive out of order
		/// (cad-email-call-updates-plan.md D9): an email older than one already applied to the call only adds a note.
		/// </summary>
		public System.DateTime? SentOn { get; set; }

		/// <summary>
		/// Reads an RFC 5322 Date header (Postmark passes it as text) into UTC; null when it is missing or unreadable.
		/// </summary>
		public static System.DateTime? ParseSentOn(string dateHeader)
		{
			if (string.IsNullOrWhiteSpace(dateHeader))
				return null;

			if (MimeKit.Utils.DateUtils.TryParse(dateHeader.Trim(), out System.DateTimeOffset parsed))
				return parsed.UtcDateTime;

			if (System.DateTimeOffset.TryParse(dateHeader.Trim(), System.Globalization.CultureInfo.InvariantCulture,
				System.Globalization.DateTimeStyles.AssumeUniversal, out parsed))
				return parsed.UtcDateTime;

			return null;
		}
	}
}