using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Answers a calendar RSVP from the signed Yes / No / Maybe links in a calendar email (CalendarRsvpLinks). The link
	/// opens a page (<see cref="GetPageAsync"/>) that records nothing; the page's POST (<see cref="RespondAsync"/>)
	/// records the answer and emails a confirmation, with the event attached as an .ics file for Yes and Maybe.
	/// </summary>
	public interface ICalendarRsvpLinkService
	{
		/// <summary>The page for a link: the event, the member's current answer, and the clicked choice to confirm.</summary>
		Task<CalendarRsvpPageModel> GetPageAsync(string token, CalendarRsvpChoices choice);

		/// <summary>
		/// Records the answer (the same attendee row the web signup and the text-message RSVP write) and sends the
		/// confirmation email. Answering again with the answer already on record changes nothing and sends no email.
		/// </summary>
		Task<CalendarRsvpPageModel> RespondAsync(string token, CalendarRsvpChoices choice, CancellationToken cancellationToken = default);
	}
}
