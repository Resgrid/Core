using System.Collections.Generic;
using System.Diagnostics;

namespace Resgrid.Model
{
	public class Email
	{
		[DebuggerStepThrough]
		public Email()
		{
			To = new List<string>();
			ReplyTo = new List<string>();
			CC = new List<string>();
			Bcc = new List<string>();
			Headers = new Dictionary<string, string>();
		}

		public string From { get; set; }

		public string Sender { get; set; }

		public ICollection<string> To { get; private set; }

		public ICollection<string> ReplyTo { get; private set; }

		public ICollection<string> CC { get; private set; }

		public ICollection<string> Bcc { get; private set; }

		public IDictionary<string, string> Headers { get; private set; }

		private string _subject;

		/// <summary>
		/// One line: a line break in a call name or other user text would make the mail message throw, and the e-mail would never go out.
		/// </summary>
		public string Subject
		{
			get => _subject;
			set => _subject = value?.ReplaceLineEndings(" ");
		}

		public string HtmlBody { get; set; }

		public string TextBody { get; set; }

		public string AttachmentName { get; set; }

		public byte[] AttachmentData { get; set; }

		public string AttachmentContentType { get; set; }
	}
}
