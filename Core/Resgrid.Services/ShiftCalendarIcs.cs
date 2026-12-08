using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using NodaTime;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.ShiftSharing;
using Calendar = Ical.Net.Calendar;

namespace Resgrid.Services
{
	/// <summary>
	/// iCal (RFC 5545) for the shift calendar feeds (shifts plan SM1 VS49). Every time is a UTC instant taken from the roster read model, so a
	/// calendar shows the right wall clock on both sides of a DST change without a VTIMEZONE; X-WR-TIMEZONE names the department's zone for
	/// clients that display it. One VEVENT per shift day (per member in the member feed) with a UID that stays the same for that day, so a
	/// calendar updates an event in place when the roster changes. Pure: tested without a database.
	/// </summary>
	public static class ShiftCalendarIcs
	{
		/// <summary>
		/// The member's shift days in <paramref name="window"/>: standing roster, sign-ups (a pending one is TENTATIVE), supervisor assignments,
		/// trades in, SM4/SM5 segments and static crews. A day the member is off for (leave) is left out; a traded-away slot is already gone from
		/// the resolved roster.
		/// </summary>
		public static string Member(RosterWindow window, string userId, Department department, IReadOnlyDictionary<int, DepartmentGroup> groups,
			string calendarName)
		{
			var calendar = NewCalendar(calendarName, department);
			if (window?.Segments == null || String.IsNullOrWhiteSpace(userId))
				return Serialize(calendar);

			var scheduleNames = (window.Schedules ?? new List<ShiftDaySchedule>())
				.Where(s => s?.Day != null && s.Shift != null)
				.GroupBy(s => s.Day.ShiftDayId)
				.ToDictionary(g => g.Key, g => g.First().Shift.Name);

			var mine = window.Segments
				.Where(s => s != null && String.Equals(s.UserId, userId, StringComparison.OrdinalIgnoreCase) && s.Source != RosterSegmentSources.Dispatcher)
				.Select(s => new { Segment = s, Key = DayKey(s) })
				.Where(x => x.Key != null)
				.GroupBy(x => x.Key, StringComparer.Ordinal);

			foreach (var day in mine.OrderBy(d => d.Min(x => x.Segment.StartsOnUtc)).ThenBy(d => d.Key, StringComparer.Ordinal))
			{
				var rows = day.Select(x => x.Segment).Where(s => !s.OnLeave).ToList();
				if (rows.Count == 0)
					continue;

				var confirmed = rows.Where(r => r.State == RosterSegmentStates.Confirmed).ToList();
				var shown = confirmed.Count > 0 ? confirmed : rows;
				var first = shown.OrderBy(r => r.StartsOnUtc).First();

				string name = first.ShiftName;
				if (first.ShiftDayId.HasValue && scheduleNames.TryGetValue(first.ShiftDayId.Value, out var scheduleName) && !String.IsNullOrWhiteSpace(scheduleName))
					name = scheduleName;

				var groupNames = shown.Where(r => r.GroupId.HasValue).Select(r => GroupName(r.GroupId.Value, groups)).Where(n => n != null)
					.Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();

				var lines = new List<string>();
				if (groupNames.Count > 0)
					lines.Add(String.Join(", ", groupNames));
				if (shown.Any(r => r.Source == RosterSegmentSources.Trade))
					lines.Add("Traded shift");
				if (confirmed.Count == 0)
					lines.Add("Pending approval");

				var ev = new CalendarEvent
				{
					Uid = MemberUid(day.Key, userId),
					Summary = Safe(name) ?? "Shift",
					Description = String.Join("\n", lines),
					Location = groupNames.Count > 0 ? String.Join(", ", groupNames) : String.Empty,
					DtStart = Utc(shown.Min(r => r.StartsOnUtc)),
					DtEnd = Utc(shown.Max(r => r.EndsOnUtc)),
					Status = confirmed.Count > 0 ? EventStatus.Confirmed : EventStatus.Tentative,
					Transparency = TransparencyType.Opaque
				};
				calendar.Events.Add(ev);
			}

			return Serialize(calendar);
		}

		/// <summary>
		/// A department feed: one VEVENT per shift day of the projected (already scoped) roster. The description lists each group's on-duty
		/// members (names only, never contact data) or just counts when the feed hides names, and the open positions.
		/// </summary>
		public static string Department(SharedRosterView view, Department department, string calendarName)
		{
			var calendar = NewCalendar(calendarName, department);
			if (view == null)
				return Serialize(calendar);

			foreach (var shift in view.Shifts.OrderBy(s => s.StartsOnUtc).ThenBy(s => s.Key, StringComparer.Ordinal))
			{
				var lines = new List<string>();
				foreach (var group in shift.Groups)
				{
					var label = Safe(group.Name) ?? (group.GroupId == 0 ? "Unassigned" : "Group");
					var text = new StringBuilder(label).Append(": ");
					if (view.IncludeNames && group.Members.Count > 0)
						text.Append(String.Join(", ", group.Members.Where(m => m.State == SharedRosterMemberStates.OnDuty).Select(m => Safe(m.Name) ?? "—")));
					else
						text.Append(group.OnDutyCount.ToString(CultureInfo.InvariantCulture)).Append(" on duty");

					var open = group.Needs.Where(n => n.Open > 0).Select(n => (Safe(n.RoleName) ?? "Position") + " x" + n.Open.ToString(CultureInfo.InvariantCulture)).ToList();
					if (open.Count > 0)
						text.Append(" (open: ").Append(String.Join(", ", open)).Append(')');
					lines.Add(text.ToString());
				}

				var groupNames = shift.Groups.Where(g => g.GroupId > 0).Select(g => Safe(g.Name)).Where(n => n != null).ToList();
				var ev = new CalendarEvent
				{
					Uid = DayUid(shift.Key),
					Summary = Safe(shift.Name) ?? "Shift",
					Description = String.Join("\n", lines),
					Location = groupNames.Count == 1 ? groupNames[0] : String.Empty,
					DtStart = Utc(shift.StartsOnUtc),
					DtEnd = Utc(shift.EndsOnUtc),
					Status = EventStatus.Confirmed,
					Transparency = TransparencyType.Transparent
				};
				calendar.Events.Add(ev);
			}

			return Serialize(calendar);
		}

		/// <summary>Stable per shift day and member; the member id is hashed so a shared calendar file does not carry it.</summary>
		public static string MemberUid(string dayKey, string userId)
		{
			using var sha = SHA256.Create();
			var hash = sha.ComputeHash(Encoding.UTF8.GetBytes((userId ?? String.Empty).Trim().ToUpperInvariant()));
			var shortHash = String.Concat(hash.Take(6).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
			return $"resgrid-shift-{DayToken(dayKey)}-{shortHash}@resgrid";
		}

		/// <summary>Stable per shift day (department feeds).</summary>
		public static string DayUid(string dayKey) => $"resgrid-shiftday-{DayToken(dayKey)}@resgrid";

		/// <summary>The department's zone as an IANA id (X-WR-TIMEZONE), "UTC" when it cannot be mapped.</summary>
		public static string IanaZone(Department department)
		{
			try
			{
				var timeZone = String.IsNullOrWhiteSpace(department?.TimeZone) ? "Pacific Standard Time" : department.TimeZone;
				var id = DateTimeHelpers.ConvertTimeZoneString(timeZone);
				if (DateTimeZoneProviders.Tzdb.GetZoneOrNull(id) != null)
					return id;
				var iana = DateTimeHelpers.WindowsToIana(id);
				return String.IsNullOrWhiteSpace(iana) ? "UTC" : iana;
			}
			catch (Exception)
			{
				return "UTC";
			}
		}

		/// <summary>"s:12" / "w:abc" (the roster's day key) for a segment, or null when it is not on a shift day.</summary>
		public static string DayKey(RosterSegment segment)
		{
			if (segment == null)
				return null;
			if (segment.ShiftDayId.HasValue && segment.ShiftDayId.Value > 0)
				return "s:" + segment.ShiftDayId.Value.ToString(CultureInfo.InvariantCulture);
			if (!String.IsNullOrWhiteSpace(segment.WorkshiftDayId))
				return "w:" + segment.WorkshiftDayId.Trim();
			return null;
		}

		private static Calendar NewCalendar(string calendarName, Department department)
		{
			var calendar = new Calendar();
			calendar.AddProperty("X-WR-CALNAME", Safe(calendarName) ?? "Resgrid Shifts");
			calendar.AddProperty("X-WR-TIMEZONE", IanaZone(department));
			calendar.AddProperty("X-WR-CACHETIME", $"PT{Math.Max(1, CalendarConfig.ICalFeedCacheDurationMinutes)}M");
			calendar.AddProperty("X-PUBLISHED-TTL", $"PT{Math.Max(1, CalendarConfig.ICalFeedCacheDurationMinutes)}M");
			return calendar;
		}

		private static string DayToken(string dayKey)
		{
			var key = (dayKey ?? String.Empty).Replace(":", String.Empty);
			var safe = new StringBuilder(key.Length);
			foreach (var c in key)
				safe.Append(Char.IsLetterOrDigit(c) || c == '-' ? Char.ToLowerInvariant(c) : '-');
			return safe.ToString();
		}

		private static string GroupName(int groupId, IReadOnlyDictionary<int, DepartmentGroup> groups) =>
			groups != null && groups.TryGetValue(groupId, out var group) ? Safe(group?.Name) : null;

		/// <summary>A feed is read with a bearer token and no Protected Data Grant: protected (enveloped) text never goes out.</summary>
		private static string Safe(string value)
		{
			if (String.IsNullOrWhiteSpace(value))
				return null;
			if (ProtectedDataEnvelope.HasEnvelopePrefix(value) || value == ProtectedDataEnvelope.RedactionValue)
				return null;
			return value.Trim();
		}

		// HasTime is set explicitly: Ical.Net writes a midnight value as an all-day DATE otherwise (a shift starting 00:00 UTC would lose its time).
		private static CalDateTime Utc(DateTime value) => new CalDateTime(DateTime.SpecifyKind(value, DateTimeKind.Utc), "UTC") { HasTime = true };

		private static string Serialize(Calendar calendar) => new CalendarSerializer().SerializeToString(calendar);
	}
}
