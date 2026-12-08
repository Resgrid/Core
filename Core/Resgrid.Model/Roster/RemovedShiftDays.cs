using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.Roster
{
	/// <summary>
	/// The shift days a member was taken off or turned down for (classic Your shifts and the workspace My schedule, shifts plan §5.3). One rule
	/// for both pages: a denied row of the member on the day that is not a waitlist row (SM2 waitlist rows are stored denied too, but are
	/// neither a removal nor a refusal), on a day whose resolved roster no longer lists the member (someone put back on the day is on its roster
	/// again and is not listed), the latest decision per day. Pure: the caller reads the department's schedules for <see cref="Window"/>.
	/// </summary>
	public static class RemovedShiftDays
	{
		/// <summary>How many days back the list starts (department-local).</summary>
		public const int DaysBack = 7;

		/// <summary>How many days ahead the list reaches (department-local).</summary>
		public const int DaysAhead = 90;

		/// <summary>The department-local dates to read schedules for (inclusive).</summary>
		public static (DateTime Start, DateTime End) Window(DateTime localToday) =>
			(localToday.Date.AddDays(-DaysBack), localToday.Date.AddDays(DaysAhead));

		/// <summary>
		/// The member's removed or refused days among <paramref name="schedules"/> of <paramref name="departmentId"/>, in day order. A schedule
		/// of another department is never listed.
		/// </summary>
		public static List<RemovedShiftDay> ForMember(IEnumerable<ShiftDaySchedule> schedules, string userId, int departmentId)
		{
			var result = new List<RemovedShiftDay>();

			if (string.IsNullOrWhiteSpace(userId))
				return result;

			foreach (var schedule in (schedules ?? Enumerable.Empty<ShiftDaySchedule>())
				         .Where(x => x?.Shift != null && x.Day != null && x.Shift.DepartmentId == departmentId))
			{
				if ((schedule.Roster ?? new List<ShiftDayRosterEntry>()).Any(x => x != null && SameUser(x.UserId, userId)))
					continue;

				var denied = (schedule.Signups ?? new List<ShiftSignup>())
					.Where(x => x != null && SameUser(x.UserId, userId) && x.Denied && x.Kind != (int)ShiftSignupKinds.Waitlist)
					.OrderByDescending(x => x.ReviewedOn)
					.FirstOrDefault();

				if (denied == null)
					continue;

				result.Add(new RemovedShiftDay { Schedule = schedule, Signup = denied });
			}

			return result
				.OrderBy(x => x.Schedule.Day.Day.Date)
				.ThenBy(x => x.Schedule.StartsOnUtc)
				.ThenBy(x => x.Schedule.Day.ShiftDayId)
				.ToList();
		}

		private static bool SameUser(string a, string b) =>
			a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>One day of <see cref="RemovedShiftDays.ForMember"/>: the day's schedule and the member's latest denied row on it.</summary>
	public sealed class RemovedShiftDay
	{
		public ShiftDaySchedule Schedule { get; set; }

		public ShiftSignup Signup { get; set; }

		/// <summary>A supervisor took the member off the day (a Removal row); otherwise the member's request was turned down.</summary>
		public bool Removed => Signup != null && Signup.Kind == (int)ShiftSignupKinds.Removal;
	}
}
