using System;

namespace Resgrid.Model
{
	/// <summary>
	/// What the anonymous RSVP page (opened from the Yes / No / Maybe buttons in a calendar email) shows: the event's
	/// title, when and where, and the member's current answer. Nothing else about the event or the department.
	/// </summary>
	public class CalendarRsvpPageModel
	{
		public const string ReasonInvalid = "invalid";
		public const string ReasonEnded = "ended";
		public const string ReasonNotRsvp = "not_rsvp";
		public const string ReasonNotMember = "not_member";

		/// <summary>False when the link cannot be used; <see cref="UnavailableReason"/> says why.</summary>
		public bool Available { get; set; }

		public string UnavailableReason { get; set; }

		public string Token { get; set; }

		/// <summary>The answer the clicked button stands for; the page asks to confirm it.</summary>
		public CalendarRsvpChoices Choice { get; set; }

		/// <summary>The member's answer on record, if any.</summary>
		public CalendarRsvpChoices? CurrentChoice { get; set; }

		public string Title { get; set; }

		public string DepartmentName { get; set; }

		/// <summary>Start and end in the department's time zone.</summary>
		public DateTime StartLocal { get; set; }

		public DateTime EndLocal { get; set; }

		public bool IsAllDay { get; set; }

		public string Location { get; set; }

		/// <summary>True after the page's POST recorded the answer.</summary>
		public bool Recorded { get; set; }

		/// <summary>True when the confirmation email went out.</summary>
		public bool ConfirmationEmailSent { get; set; }
	}
}
