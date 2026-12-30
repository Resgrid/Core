using System;
using System.ComponentModel.DataAnnotations;

namespace Resgrid.Web.Services.Models.v4.Intake
{
	/// <summary>An email received for an intake channel's address.</summary>
	public class EmailIntakeInput
	{
		/// <summary>The part of the recipient address before the @, on the dispatch domain.</summary>
		[Required]
		public string Code { get; set; }

		/// <summary>The email's stable id (its Message-Id). The same id never creates a second call in the same channel.</summary>
		[Required]
		public string MessageId { get; set; }

		/// <summary>The From address.</summary>
		public string Sender { get; set; }

		/// <summary>The From display name.</summary>
		public string SenderName { get; set; }

		/// <summary>The subject.</summary>
		public string Subject { get; set; }

		/// <summary>The body as plain text.</summary>
		public string Body { get; set; }

		/// <summary>The Date header in UTC, when the email has a readable one.</summary>
		public DateTime? SentOnUtc { get; set; }

		/// <summary>The Auto-Submitted header: an automatic email gets no acknowledgement.</summary>
		public string AutoSubmitted { get; set; }

		/// <summary>The Precedence header: bulk and list email gets no acknowledgement.</summary>
		public string Precedence { get; set; }
	}

	/// <summary>The email intake channel an address belongs to.</summary>
	public class EmailIntakeChannelResult : StandardApiResponseV4Base
	{
		/// <summary>Response Data</summary>
		public EmailIntakeChannelResultData Data { get; set; } = new EmailIntakeChannelResultData();
	}

	/// <summary>The email intake channel an address belongs to.</summary>
	public class EmailIntakeChannelResultData
	{
		/// <summary>Id of the intake channel</summary>
		public string IntakeChannelId { get; set; }

		/// <summary>Id of the department that owns the channel</summary>
		public string DepartmentId { get; set; }
	}

	/// <summary>What the intake channel did with an email.</summary>
	public class EmailIntakeResult : StandardApiResponseV4Base
	{
		/// <summary>Response Data</summary>
		public EmailIntakeResultData Data { get; set; } = new EmailIntakeResultData();
	}

	/// <summary>What the intake channel did with an email.</summary>
	public class EmailIntakeResultData
	{
		/// <summary>The outcome: CallCreated, AddedToCall, Duplicate, SenderNotAllowed, Refused and the other intake log states</summary>
		public string State { get; set; }

		/// <summary>Id of the call the email made or was added to, when there is one</summary>
		public string CallId { get; set; }

		/// <summary>Why the email was refused, when it was</summary>
		public string Reason { get; set; }
	}
}
