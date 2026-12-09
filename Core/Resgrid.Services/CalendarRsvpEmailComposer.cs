using System;
using System.Globalization;
using System.Text;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using SystemMessagesResources = Resgrid.Localization.Areas.User.SystemMessages.SystemMessagesResources;

namespace Resgrid.Services
{
	/// <summary>
	/// Builds the wording of the calendar RSVP email (Yes / No / Maybe buttons) and of the confirmation that follows an
	/// answer. English, like the calendar notice and reminder text it replaces. The emails are written without a
	/// Protected Data Grant (a worker sends the reminders, an anonymous page sends the confirmation), so an enveloped
	/// title or location becomes a generic phrase, the same rule the reminders and the iCal feed follow.
	/// </summary>
	public static class CalendarRsvpEmailComposer
	{
		private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

		public static string SafeTitle(CalendarItem calendarItem)
		{
			var title = calendarItem?.Title;
			if (string.IsNullOrWhiteSpace(title))
				return "Calendar event";

			return IsProtected(title) ? SystemMessagesResources.Get("AdpProtectedCalendarTitle", null) : title.Trim();
		}

		public static string SafeLocation(CalendarItem calendarItem)
		{
			var location = calendarItem?.Location;
			return string.IsNullOrWhiteSpace(location) || IsProtected(location) ? null : location.Trim();
		}

		/// <summary>"Thursday, December 10, 2026 7:00 PM - 9:00 PM at Station 1", in the department's time zone.</summary>
		public static string FormatWhen(CalendarItem calendarItem, Department department)
		{
			var start = department != null ? calendarItem.Start.TimeConverter(department) : calendarItem.Start;
			var end = department != null ? calendarItem.End.TimeConverter(department) : calendarItem.End;

			string when;
			if (calendarItem.IsAllDay)
				when = end.Date > start.Date
					? $"{start.ToString("dddd, MMMM d, yyyy", English)} - {end.ToString("dddd, MMMM d, yyyy", English)}"
					: start.ToString("dddd, MMMM d, yyyy", English);
			else if (end > start && end.Date == start.Date)
				when = $"{start.ToString("dddd, MMMM d, yyyy h:mm tt", English)} - {end.ToString("h:mm tt", English)}";
			else if (end > start)
				when = $"{start.ToString("dddd, MMMM d, yyyy h:mm tt", English)} - {end.ToString("dddd, MMMM d, yyyy h:mm tt", English)}";
			else
				when = start.ToString("dddd, MMMM d, yyyy h:mm tt", English);

			var location = SafeLocation(calendarItem);
			return location == null ? when : $"{when} at {location}";
		}

		/// <summary>The notice or reminder text without the "Reply YES or NO." line, which only a text message can act on.</summary>
		public static string StripReplyLine(string message)
		{
			if (string.IsNullOrWhiteSpace(message))
				return string.Empty;

			var trimmed = message.TrimEnd();
			var suffix = CalendarRsvpLinks.TextReplySuffix.Trim();
			return trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
				? trimmed.Substring(0, trimmed.Length - suffix.Length).TrimEnd()
				: trimmed;
		}

		public static CalendarRsvpEmailContent BuildRsvpContent(CalendarItem calendarItem, string title, string message, string departmentName, string token)
		{
			var safeTitle = SafeTitle(calendarItem);
			var heading = string.IsNullOrWhiteSpace(title) || string.Equals(title.Trim(), "Notification", StringComparison.OrdinalIgnoreCase)
				? safeTitle
				: title.Trim();
			var intro = StripReplyLine(message);
			var yesUrl = CalendarRsvpLinks.BuildUrl(token, CalendarRsvpChoices.Yes);
			var maybeUrl = CalendarRsvpLinks.BuildUrl(token, CalendarRsvpChoices.Maybe);
			var noUrl = CalendarRsvpLinks.BuildUrl(token, CalendarRsvpChoices.No);
			const string question = "Will you attend?";

			var text = new StringBuilder();
			text.AppendLine(heading);
			if (!string.IsNullOrWhiteSpace(intro))
				text.AppendLine(intro);
			if (!string.IsNullOrWhiteSpace(departmentName))
				text.AppendLine(departmentName);
			text.AppendLine();
			text.AppendLine(question);
			text.AppendLine($"Yes: {yesUrl}");
			text.AppendLine($"Maybe: {maybeUrl}");
			text.AppendLine($"No: {noUrl}");

			return new CalendarRsvpEmailContent
			{
				Subject = $"RSVP: {safeTitle}",
				Preheader = $"{question} Answer with one click.",
				Heading = heading,
				Intro = intro,
				DepartmentName = departmentName ?? string.Empty,
				Question = question,
				YesUrl = yesUrl,
				MaybeUrl = maybeUrl,
				NoUrl = noUrl,
				TroubleText = "If the buttons don't work, open one of these links:",
				TextBody = text.ToString()
			};
		}

		public static CalendarRsvpConfirmationEmailContent BuildConfirmationContent(CalendarItem calendarItem, CalendarRsvpChoices choice, Department department,
			string iCal)
		{
			var safeTitle = SafeTitle(calendarItem);
			var when = FormatWhen(calendarItem, department);
			var hasICal = !string.IsNullOrWhiteSpace(iCal);

			string subject, heading;
			switch (choice)
			{
				case CalendarRsvpChoices.No:
					subject = $"Not attending: {safeTitle}";
					heading = "You're not attending";
					break;
				case CalendarRsvpChoices.Maybe:
					subject = $"Maybe: {safeTitle}";
					heading = "You answered Maybe";
					break;
				default:
					subject = $"You're going: {safeTitle}";
					heading = "You're attending";
					break;
			}

			var intro = $"Your RSVP for {safeTitle} is recorded."
				+ (hasICal ? " The event is attached so you can add it to your calendar." : string.Empty);
			const string changeText = "Changed your mind? Use the buttons in the original email again, or answer in Resgrid, any time before the event ends.";
			var viewUrl = $"{Config.SystemBehaviorConfig.ResgridBaseUrl?.TrimEnd('/')}/User/Calendar/View?calendarItemId={calendarItem.CalendarItemId.ToString(CultureInfo.InvariantCulture)}";
			var departmentName = department?.Name ?? string.Empty;

			var text = new StringBuilder();
			text.AppendLine(heading);
			text.AppendLine(intro);
			if (!string.IsNullOrWhiteSpace(departmentName))
				text.AppendLine(departmentName);
			text.AppendLine(when);
			text.AppendLine();
			text.AppendLine($"View event: {viewUrl}");
			text.AppendLine(changeText);

			return new CalendarRsvpConfirmationEmailContent
			{
				Subject = subject,
				Preheader = intro,
				Heading = heading,
				Intro = intro,
				DepartmentName = departmentName,
				When = when,
				ChangeText = changeText,
				ViewUrl = viewUrl,
				TextBody = text.ToString(),
				ICal = hasICal ? iCal : null,
				ICalFileName = hasICal ? $"resgrid-event-{calendarItem.CalendarItemId.ToString(CultureInfo.InvariantCulture)}.ics" : null
			};
		}

		private static bool IsProtected(string value)
			=> ProtectedDataEnvelope.HasEnvelopePrefix(value) || value == ProtectedDataEnvelope.RedactionValue;
	}
}
