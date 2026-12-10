namespace Resgrid.Model
{
	/// <summary>
	/// The wording of a calendar RSVP email (an event notice or reminder carrying Yes / No / Maybe buttons), handed to
	/// the email provider so it can drop the text into the Resgrid HTML template. Every string arrives ready to show.
	/// </summary>
	public class CalendarRsvpEmailContent
	{
		public string Subject { get; set; }

		/// <summary>Short summary email clients show next to the subject in the inbox list.</summary>
		public string Preheader { get; set; }

		public string Heading { get; set; }

		/// <summary>The notice or reminder text itself ("on 12/10/2026 - 7:00 PM at Station 1").</summary>
		public string Intro { get; set; }

		public string DepartmentName { get; set; }

		public string Question { get; set; }

		public string YesUrl { get; set; }

		public string NoUrl { get; set; }

		public string MaybeUrl { get; set; }

		public string TroubleText { get; set; }

		/// <summary>The plain-text part, with the three links written out.</summary>
		public string TextBody { get; set; }
	}

	/// <summary>
	/// The wording of the email confirming a member's RSVP answer. For Yes and Maybe it carries the event as an .ics
	/// attachment so the member can add it to their own calendar.
	/// </summary>
	public class CalendarRsvpConfirmationEmailContent
	{
		public string Subject { get; set; }

		public string Preheader { get; set; }

		public string Heading { get; set; }

		public string Intro { get; set; }

		public string DepartmentName { get; set; }

		/// <summary>When and where, in the department's time zone ("Thursday, December 10, 2026 7:00 PM at Station 1").</summary>
		public string When { get; set; }

		/// <summary>How to change the answer (the original email's buttons still work until the event ends).</summary>
		public string ChangeText { get; set; }

		public string ViewUrl { get; set; }

		public string TextBody { get; set; }

		/// <summary>The event as iCalendar text; null when nothing is attached (a No answer).</summary>
		public string ICal { get; set; }

		public string ICalFileName { get; set; }
	}
}
