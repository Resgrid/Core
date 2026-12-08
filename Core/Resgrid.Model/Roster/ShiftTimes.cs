using System;
using System.Globalization;
using Resgrid.Model.Helpers;

namespace Resgrid.Model.Roster
{
	/// <summary>Why a shift's times were refused (shifts plan §4.2 server validation). Persisted nowhere; the web and v4 map these to text.</summary>
	public enum ShiftTimeErrors
	{
		None = 0,

		/// <summary>The start time is missing or cannot be read.</summary>
		StartTimeInvalid = 1,

		/// <summary>The end time is set but cannot be read.</summary>
		EndTimeInvalid = 2,

		/// <summary>The length is under one minute or over <see cref="ShiftTimes.MaxDurationMinutes"/>.</summary>
		DurationOutOfRange = 3
	}

	/// <summary>
	/// The SM1 time model (shifts plan §4.2, SF-16, SF-18, D9), pure: a shift runs from a start minute of the department-local day for a
	/// wall-clock duration, and each day's instants come from converting both ends with the department's zone. Elapsed hours are the
	/// difference of the instants, so a 24-hour tour over the spring clock change is 23 hours and over the fall change 25.
	/// </summary>
	public static class ShiftTimes
	{
		public const int MinutesPerDay = 1440;

		/// <summary>The longest day a shift can have: 14 days (a 96-hour tour fits with room to spare).</summary>
		public const int MaxDurationMinutes = 14 * MinutesPerDay;

		public static bool IsValidStartMinute(int minute) => minute >= 0 && minute < MinutesPerDay;

		public static bool IsValidDuration(int minutes) => minutes >= 1 && minutes <= MaxDurationMinutes;

		/// <summary>
		/// The shift's effective start minute and duration: the stored columns when both are set and valid, else read from the StartTime and
		/// EndTime text exactly as <see cref="ShiftTimeWindow.GetWindow(DateTime, string, string, int?)"/> does (rows saved before SM1).
		/// </summary>
		public static (int StartMinute, int DurationMinutes) Resolve(Shift shift)
		{
			if (shift == null)
				return (0, MinutesPerDay);

			if (shift.StartMinuteOfDay.HasValue && shift.DurationMinutes.HasValue &&
			    IsValidStartMinute(shift.StartMinuteOfDay.Value) && IsValidDuration(shift.DurationMinutes.Value))
				return (shift.StartMinuteOfDay.Value, shift.DurationMinutes.Value);

			return FromText(shift.StartTime, shift.EndTime, shift.Hours);
		}

		/// <summary>Start minute and duration from the legacy text fields (an end at or before the start rolls a day; Hours; else a full day).</summary>
		public static (int StartMinute, int DurationMinutes) FromText(string startTime, string endTime, int? hours)
		{
			var (start, end) = ShiftTimeWindow.GetWindow(new DateTime(2000, 1, 3), startTime, endTime, hours);
			var startMinute = (int)Math.Round((start - start.Date).TotalMinutes);
			var duration = (int)Math.Round((end - start).TotalMinutes);
			return (Math.Max(0, Math.Min(MinutesPerDay - 1, startMinute)), Math.Max(1, Math.Min(MaxDurationMinutes, duration)));
		}

		/// <summary>
		/// Validates and normalizes posted times. <paramref name="durationMinutes"/>, when given, wins over the end time (a shift longer than
		/// a day has no end time of day that says so). Returns the start minute and duration to store.
		/// </summary>
		public static ShiftTimeErrors TryNormalize(string startTime, string endTime, int? durationMinutes, out int startMinute, out int duration)
		{
			startMinute = 0;
			duration = MinutesPerDay;

			var start = ShiftTimeWindow.TryParseTimeOfDay(startTime);
			if (!start.HasValue)
				return ShiftTimeErrors.StartTimeInvalid;

			startMinute = (int)start.Value.TotalMinutes;

			if (durationMinutes.HasValue)
			{
				if (!IsValidDuration(durationMinutes.Value))
					return ShiftTimeErrors.DurationOutOfRange;

				duration = durationMinutes.Value;
				return ShiftTimeErrors.None;
			}

			if (string.IsNullOrWhiteSpace(endTime))
			{
				duration = MinutesPerDay;
				return ShiftTimeErrors.None;
			}

			var end = ShiftTimeWindow.TryParseTimeOfDay(endTime);
			if (!end.HasValue)
				return ShiftTimeErrors.EndTimeInvalid;

			var endMinute = (int)end.Value.TotalMinutes;
			duration = endMinute > startMinute ? endMinute - startMinute : endMinute + MinutesPerDay - startMinute;
			return ShiftTimeErrors.None;
		}

		/// <summary>
		/// Applies a validated start and duration to the shift: the columns, and the StartTime/EndTime text kept for display and older clients
		/// in the department's 12- or 24-hour style. A day longer than 24 hours keeps its end time of day (the text cannot say "two days later");
		/// <see cref="DescribeLength"/> labels it.
		/// </summary>
		public static void Apply(Shift shift, int startMinute, int durationMinutes, bool use24HourTime)
		{
			if (shift == null)
				return;

			shift.StartMinuteOfDay = startMinute;
			shift.DurationMinutes = durationMinutes;
			shift.StartTime = FormatMinute(startMinute, use24HourTime);
			shift.EndTime = FormatMinute((startMinute + durationMinutes) % MinutesPerDay, use24HourTime);
		}

		/// <summary>"07:00" or "7:00 AM" for a minute of the day.</summary>
		public static string FormatMinute(int minute, bool use24HourTime)
		{
			minute = ((minute % MinutesPerDay) + MinutesPerDay) % MinutesPerDay;
			var time = new DateTime(2000, 1, 1).AddMinutes(minute);
			return time.ToString(use24HourTime ? "HH:mm" : "h:mm tt", CultureInfo.InvariantCulture);
		}

		/// <summary>The local [start, end) window of a day from a start minute and wall-clock duration.</summary>
		public static (DateTime Start, DateTime End) LocalWindow(DateTime day, int startMinute, int durationMinutes)
		{
			var start = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified).AddMinutes(startMinute);
			return (start, start.AddMinutes(durationMinutes));
		}

		/// <summary>The day's instants computed from the shift's current times in the department's zone (ignores any stored instants).</summary>
		public static (DateTime StartUtc, DateTime EndUtc) ComputeUtcWindow(DateTime day, Shift shift, Department department)
		{
			var (startMinute, duration) = Resolve(shift);
			var (start, end) = LocalWindow(day, startMinute, duration);
			return (ToUtc(start, department), ToUtc(end, department));
		}

		/// <summary>
		/// The day's instants: the stored ones when the day has them (frozen past days, days written since SM1), else computed from the shift.
		/// </summary>
		public static (DateTime StartUtc, DateTime EndUtc) UtcWindow(ShiftDay day, Shift shift, Department department)
		{
			if (day == null)
				throw new ArgumentNullException(nameof(day));

			if (day.StartsOnUtc.HasValue && day.EndsOnUtc.HasValue && day.EndsOnUtc.Value > day.StartsOnUtc.Value)
				return (DateTime.SpecifyKind(day.StartsOnUtc.Value, DateTimeKind.Utc), DateTime.SpecifyKind(day.EndsOnUtc.Value, DateTimeKind.Utc));

			return ComputeUtcWindow(day.Day, shift ?? day.Shift, department);
		}

		/// <summary>
		/// <see cref="UtcWindow(ShiftDay, Shift, Department)"/> for callers that convert local times with their own zone (a checklist recurrence or a
		/// shift-log anchor keeps its own zone id): the stored instants when the day has a valid pair, else the shift's start minute and duration
		/// (<see cref="Resolve"/>, which reads the legacy text exactly as <see cref="ShiftTimeWindow.GetWindow(DateTime, string, string, int?)"/> did
		/// for rows saved before SM1) converted with <paramref name="localToUtc"/>.
		/// </summary>
		public static (DateTime StartUtc, DateTime EndUtc) UtcWindowIn(ShiftDay day, Shift shift, Func<DateTime, DateTime> localToUtc)
		{
			if (day == null)
				throw new ArgumentNullException(nameof(day));
			if (localToUtc == null)
				throw new ArgumentNullException(nameof(localToUtc));

			if (day.StartsOnUtc.HasValue && day.EndsOnUtc.HasValue && day.EndsOnUtc.Value > day.StartsOnUtc.Value)
				return (DateTime.SpecifyKind(day.StartsOnUtc.Value, DateTimeKind.Utc), DateTime.SpecifyKind(day.EndsOnUtc.Value, DateTimeKind.Utc));

			var (startMinute, duration) = Resolve(shift ?? day.Shift);
			var (start, end) = LocalWindow(day.Day, startMinute, duration);
			return (DateTime.SpecifyKind(localToUtc(start), DateTimeKind.Utc), DateTime.SpecifyKind(localToUtc(end), DateTimeKind.Utc));
		}

		/// <summary>
		/// The day's department-local [start, end): its stored instants converted with the department's zone when it has a valid pair (a day that
		/// had started when the shift's times were edited keeps the window it runs with), else the shift's current times
		/// (<see cref="ShiftTimeWindow.GetWindow(DateTime, Shift)"/>). Without a department (none given, none on the shift) the shift's times are used.
		/// </summary>
		public static (DateTime Start, DateTime End) OccurrenceLocalWindow(ShiftDay day, Shift shift, Department department)
		{
			if (day == null)
				throw new ArgumentNullException(nameof(day));

			shift ??= day.Shift;
			department ??= shift?.Department;

			if (department != null && day.StartsOnUtc.HasValue && day.EndsOnUtc.HasValue && day.EndsOnUtc.Value > day.StartsOnUtc.Value)
				return (DateTime.SpecifyKind(day.StartsOnUtc.Value, DateTimeKind.Utc).TimeConverter(department),
					DateTime.SpecifyKind(day.EndsOnUtc.Value, DateTimeKind.Utc).TimeConverter(department));

			return ShiftTimeWindow.GetWindow(day.Day, shift);
		}

		/// <summary>Writes the computed instants onto the day (used when a day is added and when future days are recomputed).</summary>
		public static void Stamp(ShiftDay day, Shift shift, Department department)
		{
			if (day == null)
				return;

			var (startUtc, endUtc) = ComputeUtcWindow(day.Day, shift, department);
			day.StartsOnUtc = startUtc;
			day.EndsOnUtc = endUtc;
		}

		/// <summary>Elapsed hours between two instants (DST-correct, D9).</summary>
		public static decimal ElapsedHours(DateTime startUtc, DateTime endUtc) =>
			endUtc <= startUtc ? 0m : Math.Round((decimal)(endUtc - startUtc).TotalMinutes / 60m, 2);

		/// <summary>True when the clocks change inside the window: its elapsed length differs from its wall-clock length.</summary>
		public static bool CrossesClockChange(DateTime startUtc, DateTime endUtc, int durationMinutes) =>
			Math.Abs((endUtc - startUtc).TotalMinutes - durationMinutes) >= 1;

		/// <summary>A length for display, "24 h", "48 h", "10 h 30 m" (English; pages localize the unit words).</summary>
		public static string DescribeLength(int durationMinutes)
		{
			var hours = durationMinutes / 60;
			var minutes = durationMinutes % 60;
			return minutes == 0 ? $"{hours} h" : $"{hours} h {minutes} m";
		}

		/// <summary>
		/// How far back a day can have started and still run at an instant: the longest duration among the shifts, at least one day (replaces
		/// the fixed 3- and 7-day look-backs, SF-25).
		/// </summary>
		public static int LookBackDays(System.Collections.Generic.IEnumerable<Shift> shifts)
		{
			var longest = MinutesPerDay;
			foreach (var shift in shifts ?? System.Linq.Enumerable.Empty<Shift>())
			{
				if (shift == null)
					continue;
				var (startMinute, duration) = Resolve(shift);
				longest = Math.Max(longest, startMinute + duration);
			}

			return (int)Math.Ceiling(longest / (double)MinutesPerDay) + 1;
		}

		private static DateTime ToUtc(DateTime local, Department department) =>
			DateTime.SpecifyKind(DateTime.SpecifyKind(local, DateTimeKind.Unspecified).DepartmentLocalToUtc(department), DateTimeKind.Utc);
	}
}
