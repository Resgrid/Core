using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <inheritdoc cref="ICalendarRsvpLinkService"/>
	public class CalendarRsvpLinkService : ICalendarRsvpLinkService
	{
		private readonly ICalendarService _calendarService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IEmailService _emailService;
		private readonly ICalendarExportService _calendarExportService;

		public CalendarRsvpLinkService(ICalendarService calendarService, IDepartmentsService departmentsService, IEmailService emailService,
			ICalendarExportService calendarExportService)
		{
			_calendarService = calendarService;
			_departmentsService = departmentsService;
			_emailService = emailService;
			_calendarExportService = calendarExportService;
		}

		public async Task<CalendarRsvpPageModel> GetPageAsync(string token, CalendarRsvpChoices choice)
		{
			var resolved = await ResolveAsync(token, choice);
			return resolved.Page;
		}

		public async Task<CalendarRsvpPageModel> RespondAsync(string token, CalendarRsvpChoices choice, CancellationToken cancellationToken = default)
		{
			var resolved = await ResolveAsync(token, choice);
			var page = resolved.Page;
			if (!page.Available)
				return page;

			// A second press of the same answer (a double click, a reload of the POST) records nothing new and must not
			// send a second confirmation.
			if (page.CurrentChoice == choice)
			{
				page.Recorded = true;
				return page;
			}

			await _calendarService.SignupForEvent(resolved.Item.CalendarItemId, resolved.UserId, choice.ToNote(), choice.ToAttendeeType(), cancellationToken);
			page.Recorded = true;
			page.CurrentChoice = choice;

			// The answer is recorded either way; a confirmation that cannot be built or sent is logged, never surfaced as a
			// failed RSVP.
			try
			{
				var iCal = choice == CalendarRsvpChoices.No ? null : _calendarExportService.GenerateICalForMember(resolved.Item, resolved.Department);
				page.ConfirmationEmailSent = await _emailService.SendCalendarRsvpConfirmationEmailAsync(resolved.UserId, resolved.Item, choice, iCal);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Calendar RSVP confirmation email failed for item {resolved.Item.CalendarItemId}.");
			}

			return page;
		}

		private async Task<(CalendarRsvpPageModel Page, CalendarItem Item, string UserId, Department Department)> ResolveAsync(string token, CalendarRsvpChoices choice)
		{
			var page = new CalendarRsvpPageModel { Token = token, Choice = choice };

			if (!CalendarRsvpLinks.TryRead(token, out var calendarItemId, out var userId))
				return (Unavailable(page, CalendarRsvpPageModel.ReasonInvalid), null, null, null);

			var item = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);
			if (item == null)
				return (Unavailable(page, CalendarRsvpPageModel.ReasonInvalid), null, null, null);

			if (item.SignupType != (int)CalendarItemSignupTypes.RSVP)
				return (Unavailable(page, CalendarRsvpPageModel.ReasonNotRsvp), null, null, null);

			// The token lives until the event ended when it was signed; an event moved earlier since then ends sooner.
			if (CalendarRsvpLinks.ExpiresOn(item) <= DateTime.UtcNow)
				return (Unavailable(page, CalendarRsvpPageModel.ReasonEnded), null, null, null);

			// Removed, disabled and hidden members are not notified, and cannot answer from an old email either.
			var activeMembers = await _departmentsService.GetActiveMemberUserIdsAsync(item.DepartmentId);
			if (activeMembers == null || !activeMembers.Contains(userId))
				return (Unavailable(page, CalendarRsvpPageModel.ReasonNotMember), null, null, null);

			var department = await _departmentsService.GetDepartmentByIdAsync(item.DepartmentId, false);

			page.Available = true;
			page.Title = CalendarRsvpEmailComposer.SafeTitle(item);
			page.Location = CalendarRsvpEmailComposer.SafeLocation(item);
			page.DepartmentName = department?.Name;
			page.IsAllDay = item.IsAllDay;
			page.StartLocal = department != null ? item.Start.TimeConverter(department) : item.Start;
			page.EndLocal = department != null ? item.End.TimeConverter(department) : item.End;

			var attendee = await _calendarService.GetCalendarItemAttendeeByUserAsync(item.CalendarItemId, userId);
			page.CurrentChoice = attendee != null ? CalendarRsvpChoiceMapping.FromAttendeeType(attendee.AttendeeType) : null;

			return (page, item, userId, department);
		}

		private static CalendarRsvpPageModel Unavailable(CalendarRsvpPageModel page, string reason)
		{
			page.Available = false;
			page.UnavailableReason = reason;
			return page;
		}
	}
}
