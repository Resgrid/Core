using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using Resgrid.Config;
using Resgrid.Localization.Areas.User.SystemMessages;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Resgrid.Services
{
	/// <summary>
	/// Generates RFC 5545 iCal content from Resgrid CalendarItems.
	/// Each materialized occurrence is emitted as its own VEVENT — no RRULE is used
	/// since the system pre-expands recurrences into individual database rows.
	/// </summary>
	public class CalendarExportService : ICalendarExportService
	{
		private readonly ICalendarService _calendarService;
		private readonly IDepartmentsService _departments;

		public CalendarExportService(ICalendarService calendarService, IDepartmentsService departments)
		{
			_calendarService = calendarService;
			_departments = departments;
		}

		/// <inheritdoc/>
		public async Task<string> GenerateICalForItemAsync(int calendarItemId)
		{
			var item = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);
			if (item == null)
				return null;

			var calendar = CreateBaseCalendar();
			var department = item.IsAllDay ? await _departments.GetDepartmentByIdAsync(item.DepartmentId, false) : null;
			calendar.Events.Add(MapToCalendarEvent(item, department));

			return SerializeCalendar(calendar);
		}

		/// <inheritdoc/>
		public async Task<string> GenerateICalForDepartmentAsync(int departmentId)
		{
			var items = await _calendarService.GetAllCalendarItemsForDepartmentAsync(departmentId);

			var calendar = CreateBaseCalendar();

			if (items != null)
			{
				var department = items.Any(item => item.IsAllDay) ? await _departments.GetDepartmentByIdAsync(departmentId, false) : null;
				foreach (var item in items.OrderBy(x => x.Start))
					calendar.Events.Add(MapToCalendarEvent(item, department));
			}

			return SerializeCalendar(calendar);
		}

		/// <inheritdoc/>
		public string GenerateICalForMember(CalendarItem calendarItem, Department department = null)
		{
			if (calendarItem == null)
				return null;

			var calendar = CreateBaseCalendar();
			calendar.Events.Add(MapToCalendarEvent(calendarItem, department, includeAttendees: false));

			return SerializeCalendar(calendar);
		}

		// ── Helpers ──────────────────────────────────────────────────────────────────

		private static Calendar CreateBaseCalendar()
		{
			var calendar = new Calendar();
			// Note: Ical.Net v4 manages PRODID internally; CalendarConfig.ICalProductId is
			// retained for documentation and future use if the serializer is replaced.
			calendar.AddProperty("X-WR-CALNAME", "Resgrid Calendar");
			calendar.AddProperty("X-WR-TIMEZONE", "UTC");
			calendar.AddProperty("X-WR-CACHETIME", $"PT{CalendarConfig.ICalFeedCacheDurationMinutes}M");
			return calendar;
		}

		/// <summary>
		/// The iCal feed is fetched by a calendar application with a revocable token and NO Protected
		/// Data Grant — there is no step-up available to it and never will be. So for a protected
		/// department the entry keeps its shape (when it starts, how long, its reminder) and loses
		/// its content: the member sees that something is scheduled and opens Resgrid to find out
		/// what. This is the same rule the RSS feed follows for dispatches (plan 5.5).
		/// </summary>
		private static string SafeFeedText(string value, string generic)
			=> ProtectedDataEnvelope.HasEnvelopePrefix(value) || value == ProtectedDataEnvelope.RedactionValue
				? generic
				: value;

		private static CalendarEvent MapToCalendarEvent(CalendarItem item, Department department, bool includeAttendees = true)
		{
			var summary = SafeFeedText(item.Title,
				SystemMessagesResources.Get("AdpProtectedCalendarTitle", null));

			var ev = new CalendarEvent
			{
				Uid = $"resgrid-cal-{item.CalendarItemId}@resgrid",
				Summary = summary ?? string.Empty,
				Description = StripHtml(SafeFeedText(item.Description, string.Empty)),
				Location = SafeFeedText(item.Location, string.Empty),
				IsAllDay = item.IsAllDay
			};

			if (item.IsAllDay)
			{
				// iCal all-day events use DATE (not DATE-TIME).
				// DTEND is exclusive per RFC 5545 §3.6.1, so add one day.
				// Older generated occurrences were truncated to UTC day boundaries.
				var legacyOccurrence = !string.IsNullOrEmpty(item.RecurrenceId) && item.LockEditing
					&& item.Start.TimeOfDay == TimeSpan.Zero
					&& (item.End.TimeOfDay >= TimeSpan.FromDays(1) - TimeSpan.FromMilliseconds(1) || item.End.TimeOfDay == TimeSpan.Zero);
				// Recover the local dates containing the midnight and end-of-day instants that were
				// truncated. Local midnight is in the last local date touched by its UTC day, and
				// local end of day is in the first local date touched by its UTC day.
				var localStart = legacyOccurrence
					? item.Start.Date.AddDays(1).AddSeconds(-1).TimeConverter(department).Date
					: item.Start.TimeConverter(department).Date;
				var localEnd = item.End.TimeConverter(department).Date;
				if (legacyOccurrence)
				{
					// Some database types round the previous day's final tick to midnight.
					var utcEndDay = item.End.TimeOfDay == TimeSpan.Zero ? item.End.Date.AddDays(-1) : item.End.Date;
					localEnd = utcEndDay.TimeConverter(department).Date;
					if (localEnd < localStart)
						localEnd = localStart;
				}
				ev.DtStart = new CalDateTime(localStart.Year, localStart.Month, localStart.Day);
				ev.DtStart.HasTime = false;

				var exclusiveEnd = localEnd.AddDays(1);
				ev.DtEnd = new CalDateTime(exclusiveEnd.Year, exclusiveEnd.Month, exclusiveEnd.Day);
				ev.DtEnd.HasTime = false;
			}
			else
			{
				ev.DtStart = new CalDateTime(item.Start, "UTC");
				ev.DtEnd = new CalDateTime(item.End, "UTC");
			}

			// Map reminder to VALARM.
			var reminderMinutes = item.GetMinutesForReminder();
			if (reminderMinutes >= 0)
			{
				var alarm = new Alarm
				{
					Action = AlarmAction.Display,
					Description = summary ?? "Reminder",
					Trigger = new Trigger(TimeSpan.FromMinutes(-reminderMinutes))
				};
				ev.Alarms.Add(alarm);
			}

			// Map attendees if loaded.
			if (includeAttendees && item.Attendees != null)
			{
				foreach (var attendee in item.Attendees)
				{
					ev.Attendees.Add(new Attendee
					{
						Value = new Uri($"mailto:resgrid-user-{attendee.UserId}@resgrid.invalid"),
						CommonName = attendee.UserId
					});
				}
			}

			return ev;
		}

		private static string SerializeCalendar(Calendar calendar)
		{
			var serializer = new CalendarSerializer();
			return serializer.SerializeToString(calendar);
		}

		private static string StripHtml(string html)
		{
			if (string.IsNullOrWhiteSpace(html))
				return string.Empty;

			// Simple tag stripper — sufficient for DESCRIPTION content.
			return System.Text.RegularExpressions.Regex.Replace(html, "<[^>]*>", string.Empty);
		}
	}
}




