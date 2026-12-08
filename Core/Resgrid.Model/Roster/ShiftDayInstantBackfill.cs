using System;

namespace Resgrid.Model.Roster
{
	/// <summary>What the shift day instants backfill does with one day.</summary>
	public enum ShiftDayBackfillActions
	{
		None = 0,

		/// <summary>The day has no instants yet (or a pair that cannot be a window: the end is not after the start).</summary>
		Stamp = 1,

		/// <summary>RecomputeFuture: the day has not started and its stored instants differ from the shift's current window.</summary>
		Restamp = 2
	}

	/// <summary>
	/// The decisions of the one-off shift day instants backfill (shifts plan §4.2, SM1; Tools BackfillShiftDayInstantsCommand), pure. Days saved
	/// before M0445 get <see cref="ShiftDay.StartsOnUtc"/> and <see cref="ShiftDay.EndsOnUtc"/> from the shift's times in the department's zone;
	/// with RecomputeFuture, days that have not started are re-stamped when the shift's current window differs (the job after a department
	/// changes its time zone). A day that already started keeps the instants it has (SF-18: frozen past). Idempotent: a stamped day plans None.
	/// </summary>
	public static class ShiftDayInstantBackfill
	{
		/// <summary>Decides what to do with one day.</summary>
		public static ShiftDayBackfillActions Plan(ShiftDay day, Shift shift, Department department, DateTime nowUtc, bool recomputeFuture)
		{
			if (day == null || shift == null || department == null)
				return ShiftDayBackfillActions.None;

			// The same test UtcWindow uses: without a valid pair every read computes the window, so the day is stamped.
			if (!day.StartsOnUtc.HasValue || !day.EndsOnUtc.HasValue || day.EndsOnUtc.Value <= day.StartsOnUtc.Value)
				return ShiftDayBackfillActions.Stamp;

			if (!recomputeFuture || day.StartsOnUtc.Value <= nowUtc)
				return ShiftDayBackfillActions.None;

			var (startUtc, endUtc) = ShiftTimes.ComputeUtcWindow(day.Day, shift, department);
			return startUtc == day.StartsOnUtc.Value && endUtc == day.EndsOnUtc.Value ? ShiftDayBackfillActions.None : ShiftDayBackfillActions.Restamp;
		}

		/// <summary>Writes the shift's current window onto the day (both Stamp and Restamp).</summary>
		public static void Apply(ShiftDay day, Shift shift, Department department)
		{
			if (day == null || shift == null || department == null)
				return;

			day.StartsOnUtc = null;
			day.EndsOnUtc = null;
			ShiftTimes.Stamp(day, shift, department);
		}
	}
}
