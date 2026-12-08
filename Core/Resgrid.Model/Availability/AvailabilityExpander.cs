using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Model.Availability
{
	/// <summary>
	/// Member availability windows in UTC (shifts plan §4.6, R13, R14), pure. A weekly row runs on its day bits (bit 0 Sunday … bit 6
	/// Saturday) from a department-local start minute for a wall-clock length, between optional department-local dates; each occurrence's
	/// instants come from converting both ends with the department's zone, so a 10-hour night over the spring clock change is 9 elapsed
	/// hours (the <see cref="Roster.ShiftTimes"/> rule). A one-off row is its UTC instants.
	/// </summary>
	public static class AvailabilityExpander
	{
		public const int MinutesPerDay = 1440;

		/// <summary>Every day of the week (bits 0–6).</summary>
		public const int AllDays = 127;

		/// <summary>The shortest weekly window.</summary>
		public const int MinDurationMinutes = 15;

		public static int DayBit(DayOfWeek day) => 1 << (int)day;

		public static bool RunsOn(int daysOfWeek, DayOfWeek day) => (daysOfWeek & DayBit(day)) != 0;

		/// <summary>The day bits for a set of days.</summary>
		public static int DaysOf(IEnumerable<DayOfWeek> days) => (days ?? Enumerable.Empty<DayOfWeek>()).Aggregate(0, (bits, day) => bits | DayBit(day));

		/// <summary>The days a bit set runs on, Sunday first.</summary>
		public static List<DayOfWeek> DaysIn(int daysOfWeek) =>
			Enum.GetValues(typeof(DayOfWeek)).Cast<DayOfWeek>().Where(d => RunsOn(daysOfWeek, d)).ToList();

		/// <summary>Available, Preferred and Standby say the member can work; Unavailable says they cannot.</summary>
		public static bool CountsAsAvailable(int kind) =>
			kind == (int)MemberAvailabilityKinds.Available || kind == (int)MemberAvailabilityKinds.Preferred || kind == (int)MemberAvailabilityKinds.Standby;

		/// <summary>A weekly row applies on a department-local date: its day bit is set and the date is inside its effective dates.</summary>
		public static bool AppliesOn(MemberAvailability row, DateTime localDate)
		{
			if (row == null || row.DaysOfWeek == 0)
				return false;
			var date = localDate.Date;
			if (!RunsOn(row.DaysOfWeek, date.DayOfWeek))
				return false;
			if (row.EffectiveFrom.HasValue && date < row.EffectiveFrom.Value.Date)
				return false;
			if (row.EffectiveTo.HasValue && date > row.EffectiveTo.Value.Date)
				return false;
			return true;
		}

		/// <summary>
		/// A weekly row's occurrence that starts on <paramref name="localDate"/> (department-local), in UTC; null when the row is not weekly,
		/// does not apply that day, or its times are out of range.
		/// </summary>
		public static (DateTime StartUtc, DateTime EndUtc)? Occurrence(MemberAvailability row, DateTime localDate, Department department)
		{
			if (!AppliesOn(row, localDate) || !row.StartMinuteOfDay.HasValue || !row.DurationMinutes.HasValue)
				return null;
			var minute = row.StartMinuteOfDay.Value;
			var duration = row.DurationMinutes.Value;
			if (minute < 0 || minute >= MinutesPerDay || duration < 1 || duration > MemberAvailability.MaxDurationMinutes)
				return null;

			var startLocal = DateTime.SpecifyKind(localDate.Date, DateTimeKind.Unspecified).AddMinutes(minute);
			var startUtc = ToUtc(startLocal, department);
			var endUtc = ToUtc(startLocal.AddMinutes(duration), department);
			if (endUtc <= startUtc)
				return null;
			return (startUtc, endUtc);
		}

		/// <summary>
		/// Every window of <paramref name="rows"/> that overlaps [fromUtc, toUtc] (an instant when they are equal), weekly rows expanded in the
		/// department's zone; unclipped, ordered by start, then row id. Deleted rows are skipped.
		/// </summary>
		public static List<AvailabilityWindow> Expand(IEnumerable<MemberAvailability> rows, Department department, DateTime fromUtc, DateTime toUtc)
		{
			if (toUtc < fromUtc)
				(fromUtc, toUtc) = (toUtc, fromUtc);
			fromUtc = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
			toUtc = DateTime.SpecifyKind(toUtc, DateTimeKind.Utc);

			var windows = new List<AvailabilityWindow>();
			var localFrom = LocalDate(fromUtc, department);
			var localTo = LocalDate(toUtc, department);

			foreach (var row in (rows ?? Enumerable.Empty<MemberAvailability>()).Where(r => r != null && !r.IsDeleted))
			{
				if (row.DaysOfWeek == 0)
				{
					if (!row.StartsOnUtc.HasValue || !row.EndsOnUtc.HasValue)
						continue;
					var start = DateTime.SpecifyKind(row.StartsOnUtc.Value, DateTimeKind.Utc);
					var end = DateTime.SpecifyKind(row.EndsOnUtc.Value, DateTimeKind.Utc);
					if (end > start && Overlaps(start, end, fromUtc, toUtc))
						windows.Add(Window(row, start, end));
					continue;
				}

				if (!row.StartMinuteOfDay.HasValue || !row.DurationMinutes.HasValue)
					continue;

				// An occurrence that started on an earlier local day can still run: look back as many days as the row can span.
				var spanDays = (int)Math.Ceiling((row.StartMinuteOfDay.Value + (double)row.DurationMinutes.Value) / MinutesPerDay);
				for (var date = localFrom.AddDays(-spanDays); date <= localTo; date = date.AddDays(1))
				{
					var occurrence = Occurrence(row, date, department);
					if (occurrence.HasValue && Overlaps(occurrence.Value.StartUtc, occurrence.Value.EndUtc, fromUtc, toUtc))
						windows.Add(Window(row, occurrence.Value.StartUtc, occurrence.Value.EndUtc));
				}
			}

			return windows.OrderBy(w => w.StartsOnUtc).ThenBy(w => w.MemberAvailabilityId).ToList();
		}

		/// <summary>The windows cut to [fromUtc, toUtc] (windows that end up empty are dropped; an instant range keeps windows running then).</summary>
		public static List<AvailabilityWindow> Clip(IEnumerable<AvailabilityWindow> windows, DateTime fromUtc, DateTime toUtc)
		{
			if (toUtc < fromUtc)
				(fromUtc, toUtc) = (toUtc, fromUtc);
			var clipped = new List<AvailabilityWindow>();
			foreach (var w in (windows ?? Enumerable.Empty<AvailabilityWindow>()).Where(x => x != null))
			{
				if (!Overlaps(w.StartsOnUtc, w.EndsOnUtc, fromUtc, toUtc))
					continue;
				var copy = Copy(w);
				if (fromUtc < toUtc)
				{
					copy.StartsOnUtc = w.StartsOnUtc < fromUtc ? fromUtc : w.StartsOnUtc;
					copy.EndsOnUtc = w.EndsOnUtc > toUtc ? toUtc : w.EndsOnUtc;
				}
				clipped.Add(copy);
			}
			return clipped.OrderBy(w => w.StartsOnUtc).ThenBy(w => w.MemberAvailabilityId).ToList();
		}

		/// <summary>
		/// A window [startUtc, endUtc) overlaps [fromUtc, toUtc): it runs at some moment of the range, or, for an instant range
		/// (from = to), it runs at that instant.
		/// </summary>
		public static bool Overlaps(DateTime startUtc, DateTime endUtc, DateTime fromUtc, DateTime toUtc) =>
			fromUtc >= toUtc ? startUtc <= fromUtc && fromUtc < endUtc : startUtc < toUtc && endUtc > fromUtc;

		/// <summary>The window runs for the whole of [fromUtc, toUtc] (for an instant range: runs at that instant).</summary>
		public static bool CoversWholly(AvailabilityWindow window, DateTime fromUtc, DateTime toUtc) =>
			window != null && (fromUtc >= toUtc ? window.StartsOnUtc <= fromUtc && fromUtc < window.EndsOnUtc : window.StartsOnUtc <= fromUtc && window.EndsOnUtc >= toUtc);

		/// <summary>
		/// Members who can work the whole of [fromUtc, toUtc] (shifts plan §4.6): no Unavailable window overlapping it, and either one
		/// Available, Preferred or Standby window covering it (stand-by first, shortest response first, then Preferred, then Available) or a
		/// chain of them that touch or overlap and cover it together (Mon 00:00–24:00 and Tue 00:00–24:00 cover a 07:00–07:00 tour); a chain
		/// reads as Standby only when every link is stand-by (its longest response), as Preferred when every link is preferred, else
		/// Available. One entry per member, ordered by member.
		/// </summary>
		public static List<AvailabilityWindow> AvailableFor(IEnumerable<AvailabilityWindow> windows, DateTime fromUtc, DateTime toUtc)
		{
			if (toUtc < fromUtc)
				(fromUtc, toUtc) = (toUtc, fromUtc);
			var result = new List<AvailabilityWindow>();

			foreach (var member in (windows ?? Enumerable.Empty<AvailabilityWindow>()).Where(w => w != null && !string.IsNullOrWhiteSpace(w.UserId))
				         .GroupBy(w => w.UserId, StringComparer.OrdinalIgnoreCase))
			{
				var list = member.Where(w => w.EndsOnUtc > w.StartsOnUtc).ToList();
				if (list.Any(w => w.Kind == (int)MemberAvailabilityKinds.Unavailable && Overlaps(w.StartsOnUtc, w.EndsOnUtc, fromUtc, toUtc)))
					continue;

				var eligible = list.Where(w => CountsAsAvailable(w.Kind)).ToList();
				var single = eligible.Where(w => CoversWholly(w, fromUtc, toUtc))
					.OrderBy(Rank).ThenBy(w => w.ResponseMinutes ?? int.MaxValue).ThenBy(w => w.StartsOnUtc).ThenBy(w => w.MemberAvailabilityId)
					.FirstOrDefault();
				if (single != null)
				{
					result.Add(Copy(single));
					continue;
				}

				var chain = CoveringChain(eligible, fromUtc, toUtc);
				if (chain != null)
					result.Add(Merge(chain));
			}

			return result.OrderBy(w => w.UserId, StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>
		/// One entry per department-local date in [fromLocal, toLocal]: each kind's count of distinct members with a window overlapping that
		/// local day, and the windows themselves (unclipped).
		/// </summary>
		public static List<AvailabilityTeamDay> TeamDays(IEnumerable<AvailabilityWindow> windows, Department department, DateTime fromLocal, DateTime toLocal)
		{
			if (toLocal.Date < fromLocal.Date)
				(fromLocal, toLocal) = (toLocal, fromLocal);
			var all = (windows ?? Enumerable.Empty<AvailabilityWindow>()).Where(w => w != null && !string.IsNullOrWhiteSpace(w.UserId) && w.EndsOnUtc > w.StartsOnUtc).ToList();
			var days = new List<AvailabilityTeamDay>();
			for (var date = fromLocal.Date; date <= toLocal.Date; date = date.AddDays(1))
			{
				var dayStart = ToUtc(DateTime.SpecifyKind(date, DateTimeKind.Unspecified), department);
				var dayEnd = ToUtc(DateTime.SpecifyKind(date.AddDays(1), DateTimeKind.Unspecified), department);
				var on = all.Where(w => Overlaps(w.StartsOnUtc, w.EndsOnUtc, dayStart, dayEnd)).ToList();
				var day = new AvailabilityTeamDay { Date = date, StartsOnUtc = dayStart, EndsOnUtc = dayEnd, Windows = on };
				foreach (MemberAvailabilityKinds kind in Enum.GetValues(typeof(MemberAvailabilityKinds)))
					day.Counts[(int)kind] = on.Where(w => w.Kind == (int)kind).Select(w => w.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
				days.Add(day);
			}
			return days;
		}

		/// <summary>
		/// The staffing changes the worker pass should write (shifts plan §4.6 staffing-level automation): per member, the latest occurrence
		/// carrying a staffing level whose start is in [nowUtc − catchUp, nowUtc + lookAhead] (the staffing schedule scheduler's look-ahead
		/// and catch-up), unless the member's staffing was already written at or after that start less the look-ahead (by an earlier pass,
		/// or by the member since: never undone). Ordered by start, then row id.
		/// </summary>
		public static List<AvailabilityWindow> DueStaffing(IEnumerable<AvailabilityWindow> occurrences, DateTime nowUtc, TimeSpan lookAhead, TimeSpan catchUp,
			IDictionary<string, DateTime> lastStaffingUtc)
		{
			var from = nowUtc - (catchUp < TimeSpan.Zero ? TimeSpan.Zero : catchUp);
			var to = nowUtc + (lookAhead < TimeSpan.Zero ? TimeSpan.Zero : lookAhead);
			var due = new List<AvailabilityWindow>();
			foreach (var member in (occurrences ?? Enumerable.Empty<AvailabilityWindow>())
				         .Where(w => w != null && w.StaffingLevel.HasValue && !string.IsNullOrWhiteSpace(w.UserId) && w.StartsOnUtc >= from && w.StartsOnUtc <= to)
				         .GroupBy(w => w.UserId, StringComparer.OrdinalIgnoreCase))
			{
				var latest = member.OrderBy(w => w.StartsOnUtc).ThenBy(w => w.MemberAvailabilityId).Last();
				if (lastStaffingUtc != null && lastStaffingUtc.TryGetValue(latest.UserId, out var last) &&
				    DateTime.SpecifyKind(last, DateTimeKind.Utc) >= latest.StartsOnUtc - lookAhead)
					continue;
				due.Add(latest);
			}
			return due.OrderBy(w => w.StartsOnUtc).ThenBy(w => w.MemberAvailabilityId).ToList();
		}

		public static AvailabilityWindow Copy(AvailabilityWindow w) => new AvailabilityWindow
		{
			MemberAvailabilityId = w.MemberAvailabilityId,
			UserId = w.UserId,
			Kind = w.Kind,
			StartsOnUtc = w.StartsOnUtc,
			EndsOnUtc = w.EndsOnUtc,
			ResponseMinutes = w.ResponseMinutes,
			StaffingLevel = w.StaffingLevel,
			IsRecurring = w.IsRecurring
		};

		/// <summary>Department-local wall clock to UTC (the department's zone; Pacific when it has none).</summary>
		public static DateTime ToUtc(DateTime local, Department department) =>
			DateTime.SpecifyKind(DateTime.SpecifyKind(local, DateTimeKind.Unspecified).DepartmentLocalToUtc(department), DateTimeKind.Utc);

		/// <summary>The department-local date of an instant.</summary>
		public static DateTime LocalDate(DateTime utc, Department department) =>
			department == null ? utc.Date : DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department).Date;

		private static AvailabilityWindow Window(MemberAvailability row, DateTime startUtc, DateTime endUtc) => new AvailabilityWindow
		{
			MemberAvailabilityId = row.MemberAvailabilityId,
			UserId = row.UserId,
			Kind = row.Kind,
			StartsOnUtc = startUtc,
			EndsOnUtc = endUtc,
			ResponseMinutes = row.Kind == (int)MemberAvailabilityKinds.Standby ? row.ResponseMinutes : null,
			StaffingLevel = row.StaffingLevel,
			IsRecurring = row.DaysOfWeek != 0
		};

		private static int Rank(AvailabilityWindow w) =>
			w.Kind == (int)MemberAvailabilityKinds.Standby ? 0 : w.Kind == (int)MemberAvailabilityKinds.Preferred ? 1 : 2;

		private static List<AvailabilityWindow> CoveringChain(List<AvailabilityWindow> eligible, DateTime fromUtc, DateTime toUtc)
		{
			if (fromUtc >= toUtc || eligible.Count < 2)
				return null;
			var chain = new List<AvailabilityWindow>();
			var cursor = fromUtc;
			while (cursor < toUtc)
			{
				var next = eligible.Where(w => w.StartsOnUtc <= cursor && w.EndsOnUtc > cursor)
					.OrderByDescending(w => w.EndsOnUtc).ThenBy(Rank).ThenBy(w => w.MemberAvailabilityId).FirstOrDefault();
				if (next == null)
					return null;
				chain.Add(next);
				cursor = next.EndsOnUtc;
			}
			return chain;
		}

		private static AvailabilityWindow Merge(List<AvailabilityWindow> chain)
		{
			var first = chain[0];
			var kind = chain.All(w => w.Kind == (int)MemberAvailabilityKinds.Standby) ? (int)MemberAvailabilityKinds.Standby
				: chain.All(w => w.Kind == (int)MemberAvailabilityKinds.Preferred) ? (int)MemberAvailabilityKinds.Preferred
				: (int)MemberAvailabilityKinds.Available;
			return new AvailabilityWindow
			{
				MemberAvailabilityId = first.MemberAvailabilityId,
				UserId = first.UserId,
				Kind = kind,
				StartsOnUtc = first.StartsOnUtc,
				EndsOnUtc = chain.Max(w => w.EndsOnUtc),
				ResponseMinutes = kind == (int)MemberAvailabilityKinds.Standby ? chain.Max(w => w.ResponseMinutes) : null,
				IsRecurring = chain.Any(w => w.IsRecurring)
			};
		}
	}

	/// <summary>One department-local day of the team availability view.</summary>
	public sealed class AvailabilityTeamDay
	{
		public DateTime Date { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary>Distinct members per <see cref="MemberAvailabilityKinds"/> value with a window overlapping the day.</summary>
		public Dictionary<int, int> Counts { get; set; } = new Dictionary<int, int>();

		public List<AvailabilityWindow> Windows { get; set; } = new List<AvailabilityWindow>();
	}
}
