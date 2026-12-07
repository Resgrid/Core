using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model
{
	/// <summary>What saving Edit Shift Days does to a shift's days (SF-03 guard, shifts plan D44).</summary>
	public sealed class ShiftDayEditPlan
	{
		/// <summary>The days to save: the posted ones plus every kept one.</summary>
		public List<ShiftDay> Days { get; set; } = new List<ShiftDay>();

		/// <summary>Days the post left out that were kept because they have started or been processed.</summary>
		public int KeptCount { get; set; }

		/// <summary>The post removes every upcoming day and was not confirmed: nothing is saved.</summary>
		public bool NeedsConfirmation { get; set; }
	}

	/// <summary>
	/// The SF-03 guard (shifts plan D44). Edit Shift Days posts only the dates its picker returns, and the picker leaves out processed
	/// days, so a save used to delete every processed or past day; an empty or still-loading picker deleted the whole schedule. With
	/// shift-driven staffing on, that ends a running crew's shift. Days that have started or been processed are never removed from
	/// this page, and a post that would remove every upcoming day needs the page's confirmation.
	/// </summary>
	public static class ShiftDayEditGuard
	{
		public static ShiftDayEditPlan Plan(Shift shift, IEnumerable<ShiftDay> existingDays, IEnumerable<ShiftDay> postedDays, DateTime departmentLocalNow,
			bool confirmRemoveAll)
		{
			var plan = new ShiftDayEditPlan();
			var existing = (existingDays ?? Enumerable.Empty<ShiftDay>()).Where(x => x != null).ToList();
			var posted = (postedDays ?? Enumerable.Empty<ShiftDay>()).Where(x => x != null).ToList();
			var postedDates = new HashSet<DateTime>(posted.Select(x => x.Day.Date));

			plan.Days.AddRange(posted);

			var removable = new List<ShiftDay>();
			foreach (var day in existing)
			{
				if (HasStarted(shift, day, departmentLocalNow))
				{
					if (!postedDates.Contains(day.Day.Date))
					{
						plan.Days.Add(new ShiftDay { ShiftId = day.ShiftId, Day = day.Day });
						postedDates.Add(day.Day.Date);
						plan.KeptCount++;
					}
				}
				else
				{
					removable.Add(day);
				}
			}

			plan.NeedsConfirmation = !confirmRemoveAll && !posted.Any() && removable.Any();
			return plan;
		}

		/// <summary>The day was processed, or its window (department-local) has started.</summary>
		public static bool HasStarted(Shift shift, ShiftDay day, DateTime departmentLocalNow)
		{
			if (day == null)
				return false;

			if (day.Processed == true)
				return true;

			var withShift = day.Shift != null ? day : new ShiftDay { Day = day.Day, Shift = shift };
			return withShift.Start <= departmentLocalNow;
		}
	}
}
