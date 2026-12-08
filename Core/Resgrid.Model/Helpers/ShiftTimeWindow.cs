using System;
using System.Globalization;

namespace Resgrid.Model.Helpers
{
	/// <summary>
	/// Works out when a shift day actually runs from the shift's StartTime/EndTime strings, in the
	/// department's local time. Shifts store times as free text ("7:00 AM", "19:00"); an overnight
	/// shift ends on the day after its ShiftDay. Pure: no I/O and no department lookup.
	/// </summary>
	public static class ShiftTimeWindow
	{
		private static readonly string[] TimeFormats =
		{
			"h:mm tt", "hh:mm tt", "h:mmtt", "hh:mmtt", "h tt", "htt",
			"H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss", "HHmm"
		};

		/// <summary>Time of day from a shift time string, or null when it can't be read.</summary>
		public static TimeSpan? TryParseTimeOfDay(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return null;

			var trimmed = value.Trim().ToUpperInvariant();

			if (DateTime.TryParseExact(trimmed, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
				return parsed.TimeOfDay;

			return null;
		}

		/// <summary>
		/// The local [start, end) window of one shift day. A missing or unreadable start time means
		/// midnight (matching the shift notification logic). The end comes from EndTime, rolling to
		/// the next day when it is not after the start; failing that from <paramref name="hours"/>;
		/// failing both the shift is taken to run a full day.
		/// </summary>
		public static (DateTime Start, DateTime End) GetWindow(DateTime shiftDay, string startTime, string endTime, int? hours)
		{
			var start = shiftDay.Date + (TryParseTimeOfDay(startTime) ?? TimeSpan.Zero);
			var endOfDay = TryParseTimeOfDay(endTime);

			DateTime end;
			if (endOfDay.HasValue)
			{
				end = shiftDay.Date + endOfDay.Value;

				if (end <= start)
					end = end.AddDays(1);
			}
			else if (hours.HasValue && hours.Value > 0)
			{
				end = start.AddHours(hours.Value);
			}
			else
			{
				end = start.AddDays(1);
			}

			return (start, end);
		}

		/// <summary>
		/// The local [start, end) window of one shift day from the shift itself: its start minute and duration when it has them (shifts plan
		/// §4.2, so a day can run longer than 24 hours), else its StartTime/EndTime text as <see cref="GetWindow(DateTime, string, string, int?)"/>.
		/// A null shift runs a full day from midnight.
		/// </summary>
		public static (DateTime Start, DateTime End) GetWindow(DateTime shiftDay, Shift shift)
		{
			if (shift == null)
				return (shiftDay.Date, shiftDay.Date.AddDays(1));

			return GetWindow(shiftDay, shift.StartTime, shift.EndTime, shift.Hours, shift.StartMinuteOfDay, shift.DurationMinutes);
		}

		/// <summary>
		/// <see cref="GetWindow(DateTime, string, string, int?)"/>, preferring a stored start minute and duration (both needed) over the text.
		/// The end is the wall-clock start plus the duration; elapsed time comes from converting both ends to UTC.
		/// </summary>
		public static (DateTime Start, DateTime End) GetWindow(DateTime shiftDay, string startTime, string endTime, int? hours, int? startMinuteOfDay, int? durationMinutes)
		{
			if (startMinuteOfDay.HasValue && durationMinutes.HasValue && startMinuteOfDay.Value >= 0 && startMinuteOfDay.Value < 1440 && durationMinutes.Value > 0)
			{
				var start = shiftDay.Date.AddMinutes(startMinuteOfDay.Value);
				return (start, start.AddMinutes(durationMinutes.Value));
			}

			return GetWindow(shiftDay, startTime, endTime, hours);
		}

		/// <summary>Whether <paramref name="localNow"/> falls inside the day's window (<see cref="GetWindow(DateTime, Shift)"/>).</summary>
		public static bool IsActive(DateTime localNow, DateTime shiftDay, Shift shift)
		{
			var window = GetWindow(shiftDay, shift);

			return localNow >= window.Start && localNow < window.End;
		}

		/// <summary>
		/// The [start, end) window of one day of a static shift (workshift). A workshift covers one continuous period and
		/// its days are that period cut into 24-hour pieces from its start, so a day runs from its own Day for 24 hours,
		/// cut short by the workshift's End. Times are as the workshift stores them (UTC); convert the result for display.
		/// </summary>
		public static (DateTime Start, DateTime End) GetWorkshiftDayWindow(DateTime workshiftEnd, DateTime day)
		{
			var end = day.AddDays(1);

			if (workshiftEnd > day && workshiftEnd < end)
				end = workshiftEnd;

			return (day, end);
		}

		/// <summary>Whether <paramref name="localNow"/> falls inside the shift day's window.</summary>
		public static bool IsActive(DateTime localNow, DateTime shiftDay, string startTime, string endTime, int? hours)
		{
			var window = GetWindow(shiftDay, startTime, endTime, hours);

			return localNow >= window.Start && localNow < window.End;
		}
	}
}
