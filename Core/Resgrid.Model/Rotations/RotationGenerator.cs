using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.Rotations
{
	/// <summary>
	/// Which shift days a rotation binding should have (shifts plan SM3). Pure; the generation worker and the "apply pattern" page both read
	/// it. All dates are department-local calendar dates. Days before <c>todayLocal</c> are never added or removed: the past is a record.
	/// </summary>
	public static class RotationGenerator
	{
		/// <summary>
		/// The days the binding works in [fromLocal, toLocal] after exceptions: a skipped or holiday day drops out; a moved day drops out and
		/// its target date comes in (when the target is in range).
		/// </summary>
		public static SortedSet<DateTime> ExpectedDays(RotationGrid grid, ShiftRotation binding, DateTime fromLocal, DateTime toLocal,
			IEnumerable<ShiftDayException> exceptions)
		{
			var days = new SortedSet<DateTime>();
			if (grid == null || binding == null || toLocal.Date < fromLocal.Date)
				return days;

			var byDay = Exceptions(exceptions);
			foreach (var day in grid.WorkDays(binding.Crew, binding.ShiftCode, binding.AnchorDate, fromLocal, toLocal))
			{
				if (!byDay.TryGetValue(day, out var exception))
				{
					days.Add(day);
					continue;
				}

				if (exception.Kind == (int)ShiftDayExceptionKinds.Moved && exception.MovedToDay.HasValue)
				{
					var moved = exception.MovedToDay.Value.Date;
					if (moved >= fromLocal.Date && moved <= toLocal.Date)
						days.Add(moved);
				}
			}

			// A day moved in from outside the range (worked late in the cycle, moved earlier into it).
			foreach (var exception in byDay.Values.Where(e => e.Kind == (int)ShiftDayExceptionKinds.Moved && e.MovedToDay.HasValue))
			{
				var moved = exception.MovedToDay.Value.Date;
				if (moved >= fromLocal.Date && moved <= toLocal.Date && (exception.Day.Date < fromLocal.Date || exception.Day.Date > toLocal.Date) &&
				    grid.Works(binding.Crew, binding.ShiftCode, binding.AnchorDate, exception.Day.Date))
					days.Add(moved);
			}

			return days;
		}

		/// <summary>Days to create: expected from max(today, from) through <paramref name="throughLocal"/> that the shift does not have yet.</summary>
		public static List<DateTime> DaysToAdd(RotationGrid grid, ShiftRotation binding, DateTime todayLocal, DateTime throughLocal,
			IEnumerable<DateTime> existingLocalDays, IEnumerable<ShiftDayException> exceptions)
		{
			var existing = new HashSet<DateTime>((existingLocalDays ?? Enumerable.Empty<DateTime>()).Select(d => d.Date));
			var from = todayLocal.Date;
			return ExpectedDays(grid, binding, from, throughLocal, exceptions).Where(d => !existing.Contains(d)).ToList();
		}

		/// <summary>
		/// Existing days after today that the binding no longer works (the pattern, crew, anchor or an exception changed). Today is left
		/// alone: it may already be running.
		/// </summary>
		public static List<DateTime> OffPatternDays(RotationGrid grid, ShiftRotation binding, DateTime todayLocal, IEnumerable<DateTime> existingLocalDays,
			IEnumerable<ShiftDayException> exceptions)
		{
			var future = (existingLocalDays ?? Enumerable.Empty<DateTime>()).Select(d => d.Date).Where(d => d > todayLocal.Date).Distinct().OrderBy(d => d).ToList();
			if (future.Count == 0 || grid == null || binding == null)
				return new List<DateTime>();
			var expected = ExpectedDays(grid, binding, future.First(), future.Last(), exceptions);
			return future.Where(d => !expected.Contains(d)).ToList();
		}

		/// <summary>
		/// The horizon a binding generates to from today. Zero or less is the default horizon, as saving a binding stores it, so a preview
		/// and the save of the same input plan the same days.
		/// </summary>
		public static DateTime Horizon(ShiftRotation binding, DateTime todayLocal) =>
			todayLocal.Date.AddDays(Math.Min(ShiftRotation.MaxDaysAhead, DaysAhead(binding)));

		/// <summary>The binding's horizon in days: <see cref="ShiftRotation.DefaultDaysAhead"/> when unset (zero or less).</summary>
		public static int DaysAhead(ShiftRotation binding) =>
			binding == null || binding.GenerateDaysAhead <= 0 ? ShiftRotation.DefaultDaysAhead : binding.GenerateDaysAhead;

		private static Dictionary<DateTime, ShiftDayException> Exceptions(IEnumerable<ShiftDayException> exceptions)
		{
			var byDay = new Dictionary<DateTime, ShiftDayException>();
			foreach (var e in (exceptions ?? Enumerable.Empty<ShiftDayException>()).Where(e => e != null).OrderBy(e => e.ShiftDayExceptionId))
				byDay[e.Day.Date] = e;
			return byDay;
		}
	}

	/// <summary>Relief (Kelly) stagger (R02). Pure.</summary>
	public static class ReliefCalculator
	{
		/// <summary>
		/// A member in relief group g (1..N) is off on tour k when (k - (g - 1)) mod N = 0: group 1 takes tours 0, N, 2N…, group 2 tours 1,
		/// N+1…, so one group is off on every tour.
		/// </summary>
		public static bool IsReliefTour(long tourIndex, int everyNthTour, int reliefGroup)
		{
			if (everyNthTour < ReliefRule.MinEveryNthTour || reliefGroup < 1 || reliefGroup > everyNthTour)
				return false;
			var n = (long)everyNthTour;
			return (((tourIndex - (reliefGroup - 1)) % n) + n) % n == 0;
		}

		/// <summary>
		/// The relief days in [fromLocal, toLocal] for the rule's members. A relief day lands on the date the tour is worked (a moved tour
		/// moves its relief with it); skipped and holiday tours grant none. Members with no group or a group outside 1..N get none.
		/// </summary>
		public static List<(string UserId, DateTime Day)> ReliefDays(RotationGrid grid, ShiftRotation binding, ReliefRule rule,
			IEnumerable<ReliefRuleMember> members, DateTime fromLocal, DateTime toLocal, IEnumerable<ShiftDayException> exceptions)
		{
			var result = new List<(string, DateTime)>();
			if (grid == null || binding == null || rule == null || !rule.IsActive || toLocal.Date < fromLocal.Date)
				return result;

			var list = (members ?? Enumerable.Empty<ReliefRuleMember>()).Where(m => m != null && !String.IsNullOrWhiteSpace(m.UserId) && m.ReliefGroup >= 1 &&
			                                                                        m.ReliefGroup <= rule.EveryNthTour).ToList();
			if (list.Count == 0)
				return result;

			var byDay = new Dictionary<DateTime, ShiftDayException>();
			foreach (var e in (exceptions ?? Enumerable.Empty<ShiftDayException>()).Where(e => e != null).OrderBy(e => e.ShiftDayExceptionId))
				byDay[e.Day.Date] = e;

			// Look a cycle either side so tours moved into or out of the range are found.
			var scanFrom = fromLocal.Date.AddDays(-grid.CycleDays);
			var scanTo = toLocal.Date.AddDays(grid.CycleDays);
			foreach (var tourDay in grid.WorkDays(binding.Crew, binding.ShiftCode, binding.AnchorDate, scanFrom, scanTo))
			{
				var worked = tourDay;
				if (byDay.TryGetValue(tourDay, out var exception))
				{
					if (exception.Kind != (int)ShiftDayExceptionKinds.Moved || !exception.MovedToDay.HasValue)
						continue;
					worked = exception.MovedToDay.Value.Date;
				}

				if (worked < fromLocal.Date || worked > toLocal.Date)
					continue;

				var tour = grid.TourIndex(binding.Crew, binding.ShiftCode, binding.AnchorDate, tourDay);
				if (!tour.HasValue)
					continue;

				foreach (var member in list)
					if (IsReliefTour(tour.Value, rule.EveryNthTour, member.ReliefGroup))
						result.Add((member.UserId, worked));
			}

			return result.OrderBy(r => r.Item2).ThenBy(r => r.Item1, StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>Spreads members over groups 1..N round-robin in the order given (a starting point the scheduler can edit).</summary>
		public static Dictionary<string, int> SuggestGroups(IEnumerable<string> userIds, int everyNthTour)
		{
			var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			if (everyNthTour < ReliefRule.MinEveryNthTour)
				return groups;
			var i = 0;
			foreach (var userId in (userIds ?? Enumerable.Empty<string>()).Where(u => !String.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
				groups[userId] = (i++ % everyNthTour) + 1;
			return groups;
		}
	}
}
