using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;

namespace Resgrid.Web.Areas.User.Models.ShiftSchedule
{
	/// <summary>
	/// Shapes shift days for the Shifts workspace pages (calendar, sign-up board, coverage strip; shifts plan §5.3, SM2). Pure: the controller
	/// loads, this decides fill state, the caller's own state and the department wall-clock strings, so the browser never reads a shift time
	/// in its own zone (SF-17).
	/// </summary>
	public static class ShiftScheduleDays
	{
		/// <summary>The widest range one call reads, in days (inclusive): a month view with its leading and trailing weeks is 42.</summary>
		public const int MaxRangeDays = 62;

		/// <summary>Without a start, the feed opens on a week back.</summary>
		public const int DefaultDaysBack = 7;

		/// <summary>Without an end, the feed reads this many days from the start (a month view).</summary>
		public const int DefaultDays = 42;

		public const string Filled = "filled";
		public const string Short = "short";
		public const string Open = "open";
		public const string NoNeeds = "none";

		private const string LocalFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss";
		private const string DayFormat = "yyyy'-'MM'-'dd";
		private const string UtcFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'";

		public static string LocalText(DateTime value) => value.ToString(LocalFormat, CultureInfo.InvariantCulture);

		public static string DayText(DateTime value) => value.ToString(DayFormat, CultureInfo.InvariantCulture);

		public static string UtcText(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString(UtcFormat, CultureInfo.InvariantCulture);

		/// <summary>yyyy-MM-dd only (department-local); anything else is no date.</summary>
		public static bool TryParseDay(string value, out DateTime day)
		{
			return DateTime.TryParseExact((value ?? string.Empty).Trim(), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day)
			       && day.Year > 1900 && day.Year < 9999;
		}

		/// <summary>
		/// The department-local dates to read: both given (in order) as asked, a start alone opens <see cref="DefaultDays"/> days, neither opens a
		/// week back; never more than <see cref="MaxRangeDays"/> days, and an end before the start reads the start day only.
		/// </summary>
		public static (DateTime Start, DateTime End) Range(string start, string end, DateTime today)
		{
			var hasStart = TryParseDay(start, out var first);
			var hasEnd = TryParseDay(end, out var last);

			if (!hasStart)
				first = hasEnd ? last.AddDays(-(DefaultDays - 1)) : today.Date.AddDays(-DefaultDaysBack);
			if (!hasEnd)
				last = first.AddDays(DefaultDays - 1);
			if (last < first)
				last = first;
			if ((last - first).TotalDays + 1 > MaxRangeDays)
				last = first.AddDays(MaxRangeDays - 1);

			return (first.Date, last.Date);
		}

		/// <summary>My schedule history: department-local days per page.</summary>
		public const int HistoryPageDays = 30;

		/// <summary>My schedule history reaches back at most this many days before today (older shifts: the shift reports).</summary>
		public const int HistoryMaxDaysBack = 365;

		/// <summary>
		/// One page of the member's history, paged backwards: the <see cref="HistoryPageDays"/> department-local days ending on
		/// <paramref name="end"/> (yyyy-MM-dd; default today, never after today, never before the oldest day kept), and the end of the next
		/// older page (null when this page reaches the oldest day, today − <see cref="HistoryMaxDaysBack"/>).
		/// </summary>
		public static (DateTime From, DateTime To, DateTime? Older) HistoryPage(string end, DateTime today)
		{
			var floor = today.Date.AddDays(-HistoryMaxDaysBack);
			var to = TryParseDay(end, out var asked) ? asked.Date : today.Date;

			if (to > today.Date)
				to = today.Date;
			if (to < floor)
				to = floor;

			var from = to.AddDays(-(HistoryPageDays - 1));
			if (from < floor)
				from = floor;

			return (from, to, from > floor ? from.AddDays(-1) : (DateTime?)null);
		}

		/// <summary>
		/// A day of the member's history: it is over, and the member was on it (on duty, or on the roster but off on leave) or staffed it as a
		/// static crew. Pending, waitlisted and denied days never became duty and are not history.
		/// </summary>
		public static bool InHistory(ShiftScheduleDayJson day) =>
			day != null && day.IsOver && (day.Kind == 2 ? day.Mine : day.MyState == 1 || day.MyState == 5);

		/// <summary>A removed or refused day (<see cref="RemovedShiftDays"/>) as My schedule lists it; the note is the reviewer's note to the member.</summary>
		public static ShiftScheduleRemovedDayJson FromRemoved(RemovedShiftDay removed, DateTime localNow, IReadOnlyDictionary<int, string> groupNames)
		{
			var shift = removed.Schedule.Shift;
			var day = removed.Schedule.Day;
			var signup = removed.Signup;
			var groupId = signup.DepartmentGroupId;

			return new ShiftScheduleRemovedDayJson
			{
				Key = "s:" + day.ShiftDayId.ToString(CultureInfo.InvariantCulture),
				ShiftDayId = day.ShiftDayId,
				ShiftId = shift.ShiftId,
				ShiftSignupId = signup.ShiftSignupId,
				Name = shift.Name,
				Color = shift.Color,
				LocalDay = DayText(day.Day),
				Start = LocalText(day.Start),
				End = LocalText(day.End),
				AllDay = IsAllDay(shift),
				GroupId = groupId,
				GroupName = groupId.HasValue && groupNames != null && groupNames.TryGetValue(groupId.Value, out var name) ? name : string.Empty,
				Removed = removed.Removed,
				Note = signup.ReviewNote?.Trim() ?? string.Empty,
				IsOver = localNow >= day.End
			};
		}

		private static bool IsAllDay(Shift shift) =>
			ShiftTimeWindow.TryParseTimeOfDay(shift.StartTime) == null && ShiftTimeWindow.TryParseTimeOfDay(shift.EndTime) == null && !(shift.Hours > 0);

		/// <summary>filled when nothing is still needed, open when nobody counts yet, short in between, none when the day asks for no roles.</summary>
		public static string FillOf(int required, int needed)
		{
			if (required <= 0)
				return needed > 0 ? Short : NoNeeds;
			if (needed <= 0)
				return Filled;
			return needed >= required ? Open : Short;
		}

		private static bool SameUser(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		// Waitlist rows are stored Denied = true (agent B, like Removal rows), so they match on Kind alone.
		private static bool IsWaitlist(ShiftSignup signup) => signup != null && signup.Kind == (int)ShiftSignupKinds.Waitlist;

		/// <summary>One shift day as the caller sees it.</summary>
		public static ShiftScheduleDayJson FromSchedule(ShiftDaySchedule schedule, string userId, DateTime localNow,
			IReadOnlyDictionary<int, string> groupNames, IReadOnlyDictionary<int, string> roleNames)
		{
			var shift = schedule.Shift;
			var day = schedule.Day;
			var roster = schedule.Roster ?? new List<ShiftDayRosterEntry>();
			var signups = schedule.Signups ?? new List<ShiftSignup>();
			var needs = schedule.Needs ?? new Dictionary<int, Dictionary<int, int>>();

			var item = new ShiftScheduleDayJson
			{
				Key = "s:" + day.ShiftDayId.ToString(CultureInfo.InvariantCulture),
				ShiftDayId = day.ShiftDayId,
				ShiftId = shift.ShiftId,
				Name = shift.Name,
				Color = shift.Color,
				Kind = shift.AssignmentType == (int)ShiftAssignmentTypes.Signup ? 1 : 0,
				LocalDay = DayText(day.Day),
				Start = LocalText(day.Start),
				End = LocalText(day.End),
				StartUtc = schedule.StartsOnUtc > DateTime.MinValue ? UtcText(schedule.StartsOnUtc) : null,
				EndUtc = schedule.EndsOnUtc > DateTime.MinValue ? UtcText(schedule.EndsOnUtc) : null,
				AllDay = IsAllDay(shift),
				RequireApproval = shift.RequireApproval == true,
				Started = localNow >= day.Start,
				IsOver = localNow >= day.End,
				OnDuty = roster.Where(x => x.IsOnDuty() && !string.IsNullOrWhiteSpace(x.UserId)).Select(x => x.UserId.ToLowerInvariant()).Distinct().Count()
			};

			// Groups the shift asks for, with their role minimums, then whatever the needs name beyond them.
			var groups = new Dictionary<int, ShiftScheduleGroupJson>();
			foreach (var shiftGroup in (shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null))
			{
				if (!groups.TryGetValue(shiftGroup.DepartmentGroupId, out var group))
				{
					group = new ShiftScheduleGroupJson
					{
						GroupId = shiftGroup.DepartmentGroupId,
						Name = groupNames != null && groupNames.TryGetValue(shiftGroup.DepartmentGroupId, out var groupName) ? groupName : string.Empty
					};
					groups[shiftGroup.DepartmentGroupId] = group;
				}

				foreach (var role in (shiftGroup.Roles ?? new List<ShiftGroupRole>()).Where(x => x != null && x.Required > 0))
				{
					var need = group.Needs.FirstOrDefault(x => x.RoleId == role.PersonnelRoleId);
					if (need == null)
					{
						need = new ShiftScheduleNeedJson
						{
							RoleId = role.PersonnelRoleId,
							Name = roleNames != null && roleNames.TryGetValue(role.PersonnelRoleId, out var roleName) ? roleName : string.Empty
						};
						group.Needs.Add(need);
					}

					need.Required += role.Required;
				}
			}

			foreach (var groupNeeds in needs)
			{
				if (!groups.TryGetValue(groupNeeds.Key, out var group))
				{
					group = new ShiftScheduleGroupJson
					{
						GroupId = groupNeeds.Key,
						Name = groupNames != null && groupNames.TryGetValue(groupNeeds.Key, out var groupName) ? groupName : string.Empty
					};
					groups[groupNeeds.Key] = group;
				}

				foreach (var roleNeed in groupNeeds.Value ?? new Dictionary<int, int>())
				{
					var need = group.Needs.FirstOrDefault(x => x.RoleId == roleNeed.Key);
					if (need == null)
					{
						need = new ShiftScheduleNeedJson
						{
							RoleId = roleNeed.Key,
							Name = roleNames != null && roleNames.TryGetValue(roleNeed.Key, out var roleName) ? roleName : string.Empty,
							Required = Math.Max(roleNeed.Value, 0)
						};
						group.Needs.Add(need);
					}

					need.Needed = Math.Max(roleNeed.Value, 0);
				}
			}

			foreach (var signup in signups.Where(IsWaitlist))
			{
				if (signup.DepartmentGroupId.HasValue && groups.TryGetValue(signup.DepartmentGroupId.Value, out var group))
					group.Waitlisted++;
				item.Waitlisted++;
			}

			foreach (var group in groups.Values.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.GroupId))
			{
				group.Needs = group.Needs.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => x.RoleId).ToList();
				group.Required = group.Needs.Sum(x => x.Required);
				group.Needed = group.Needs.Sum(x => x.Needed);
				item.Groups.Add(group);
				item.GroupIds.Add(group.GroupId);
			}

			item.Required = item.Groups.Sum(x => x.Required);
			item.Needed = item.Groups.Sum(x => x.Needed);
			item.Fill = FillOf(item.Required, item.Needed);

			// The caller's own state: on duty, then pending or on leave, then waitlisted, then a denied request.
			var mine = roster.Where(x => SameUser(x.UserId, userId)).ToList();
			var myActive = mine.FirstOrDefault(x => x.IsOnDuty());
			var myEntry = myActive ?? mine.FirstOrDefault();
			var myWaitlist = signups.Where(x => IsWaitlist(x) && SameUser(x.UserId, userId)).OrderByDescending(x => x.SignupTimestamp).FirstOrDefault();

			if (myActive != null)
				item.MyState = 1;
			else if (myEntry != null)
				item.MyState = myEntry.OnLeave ? 5 : 2;
			else if (myWaitlist != null)
				item.MyState = 4;
			else if (signups.Any(x => SameUser(x.UserId, userId) && x.Denied && x.Kind == (int)ShiftSignupKinds.Signup))
				item.MyState = 3;

			item.Mine = item.MyState == 1 || item.MyState == 2 || item.MyState == 4 || item.MyState == 5;

			if (myEntry != null)
			{
				item.MySource = (int)myEntry.Source;
				item.MyGroupId = myEntry.DepartmentGroupId;
				// A trade replacement entry is backed by someone else's sign-up; a standing slot has none.
				if (myEntry.Source == ShiftRosterSources.Signup && myEntry.ShiftSignupId.HasValue)
					item.MySignupId = myEntry.ShiftSignupId;
			}
			else if (myWaitlist != null)
			{
				item.MyGroupId = myWaitlist.DepartmentGroupId;
			}

			item.MyWaitlistId = myWaitlist?.ShiftSignupId;
			item.CanSignup = !item.IsOver && myEntry == null && myWaitlist == null &&
			                 (item.Groups.Count > 0 || shift.AssignmentType == (int)ShiftAssignmentTypes.Signup);

			return item;
		}

		/// <summary>One static shift (workshift) day: no needs, the caller's own when the caller staffs it.</summary>
		public static ShiftScheduleDayJson FromStatic(ShiftDayStaffing day, string userId, DateTime localNow)
		{
			var personnel = day.Personnel ?? new List<ShiftDayStaffingPerson>();
			var mine = personnel.Any(x => SameUser(x.UserId, userId));

			return new ShiftScheduleDayJson
			{
				Key = "w:" + day.WorkshiftDayId,
				WorkshiftId = day.WorkshiftId,
				WorkshiftDayId = day.WorkshiftDayId,
				Name = day.Name,
				Color = day.Color,
				Kind = 2,
				LocalDay = DayText(day.Day),
				Start = LocalText(day.Start),
				End = LocalText(day.End),
				StartUtc = day.StartUtc.HasValue ? UtcText(day.StartUtc.Value) : null,
				EndUtc = day.EndUtc.HasValue ? UtcText(day.EndUtc.Value) : null,
				AllDay = day.End <= day.Start,
				Fill = NoNeeds,
				OnDuty = personnel.Where(x => !string.IsNullOrWhiteSpace(x.UserId)).Select(x => x.UserId.ToLowerInvariant()).Distinct().Count(),
				Mine = mine,
				MyState = mine ? 1 : 0,
				Started = localNow >= day.Start,
				IsOver = day.IsOver || localNow >= day.End
			};
		}
	}
}
