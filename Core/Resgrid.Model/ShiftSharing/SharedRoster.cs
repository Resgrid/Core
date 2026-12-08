using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;

namespace Resgrid.Model.ShiftSharing
{
	/// <summary>
	/// A read-only roster as a share token, a linked department or a printout sees it (shifts plan SM2 VS5, VS6, VS7, station display; §8, §12.5):
	/// shift names, times, groups, role names, member names (when the scope allows) and open counts. Never contact data, user ids, notes or the
	/// reason someone is off. Built by <see cref="SharedRosterProjection"/> from the resolver's window.
	/// </summary>
	public sealed class SharedRosterView
	{
		public string DepartmentName { get; set; }

		public string TimeZone { get; set; }

		public DateTime GeneratedOnUtc { get; set; }

		public DateTime GeneratedOnLocal { get; set; }

		public bool IncludeNames { get; set; }

		public bool ShowMap { get; set; }

		/// <summary>Pending members and members who are off are listed (internal printouts only; shared views list who is on duty).</summary>
		public bool Internal { get; set; }

		public List<SharedRosterDay> Days { get; set; } = new List<SharedRosterDay>();

		/// <summary>Every shift in <see cref="Days"/>, in order.</summary>
		public IEnumerable<SharedRosterShift> Shifts => Days.SelectMany(d => d.Shifts);
	}

	public sealed class SharedRosterDay
	{
		/// <summary>The department-local date the shifts start on.</summary>
		public DateTime LocalDate { get; set; }

		public List<SharedRosterShift> Shifts { get; set; } = new List<SharedRosterShift>();
	}

	public sealed class SharedRosterShift
	{
		/// <summary>"s:{shiftDayId}" for a shift day, "w:{workshiftDayId}" for a static (unit) shift day.</summary>
		public string Key { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		public string WorkshiftDayId { get; set; }

		public string Name { get; set; }

		public string Color { get; set; }

		public bool IsStatic { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public DateTime StartsLocal { get; set; }

		public DateTime EndsLocal { get; set; }

		/// <summary>Running at the moment the view was built.</summary>
		public bool IsActive { get; set; }

		public List<SharedRosterGroup> Groups { get; set; } = new List<SharedRosterGroup>();

		public int OnDutyCount => Groups.Sum(g => g.OnDutyCount);

		public int OpenCount => Groups.Sum(g => g.OpenCount);
	}

	public sealed class SharedRosterGroup
	{
		/// <summary>The department group (station or team); 0 for members on the shift without a group.</summary>
		public int GroupId { get; set; }

		public string Name { get; set; }

		public double? Latitude { get; set; }

		public double? Longitude { get; set; }

		/// <summary>Empty when the scope hides names (<see cref="OnDutyCount"/> still counts them).</summary>
		public List<SharedRosterMember> Members { get; set; } = new List<SharedRosterMember>();

		public List<SharedRosterNeed> Needs { get; set; } = new List<SharedRosterNeed>();

		public int OnDutyCount { get; set; }

		public int OpenCount => Needs.Sum(n => Math.Max(0, n.Open));
	}

	public enum SharedRosterMemberStates
	{
		OnDuty = 0,

		/// <summary>Waiting for approval (internal views only).</summary>
		Pending = 1,

		/// <summary>Off (time off or leave; never the type). Internal views only.</summary>
		Off = 2
	}

	public sealed class SharedRosterMember
	{
		public string Name { get; set; }

		/// <summary>The member's personnel roles that the group asks for on this shift (else none).</summary>
		public List<string> Roles { get; set; } = new List<string>();

		public SharedRosterMemberStates State { get; set; }

		/// <summary>Works part of the shift (partial, holdover or early relief): <see cref="StartsLocal"/> and <see cref="EndsLocal"/> differ from the shift's.</summary>
		public bool Partial { get; set; }

		public DateTime StartsLocal { get; set; }

		public DateTime EndsLocal { get; set; }

		/// <summary>On the shift through a trade.</summary>
		public bool Traded { get; set; }
	}

	public sealed class SharedRosterNeed
	{
		public int RoleId { get; set; }

		public string RoleName { get; set; }

		public int Required { get; set; }

		/// <summary>People still needed (never below 0).</summary>
		public int Open { get; set; }
	}

	/// <summary>A station display: the shift on now and the next one for one station (group).</summary>
	public sealed class StationDisplayView
	{
		public string DepartmentName { get; set; }

		public string StationName { get; set; }

		public int StationGroupId { get; set; }

		public bool IncludeNames { get; set; }

		public DateTime GeneratedOnUtc { get; set; }

		public DateTime GeneratedOnLocal { get; set; }

		public List<SharedRosterShift> Current { get; set; } = new List<SharedRosterShift>();

		public List<SharedRosterShift> Next { get; set; } = new List<SharedRosterShift>();
	}

	/// <summary>The names and labels a projection needs, read once per request.</summary>
	public sealed class SharedRosterLookups
	{
		public Department Department { get; set; }

		public IReadOnlyDictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		public IReadOnlyDictionary<int, DepartmentGroup> Groups { get; set; } = new Dictionary<int, DepartmentGroup>();

		public IReadOnlyDictionary<int, string> RoleNames { get; set; } = new Dictionary<int, string>();

		/// <summary>Personnel role ids per member (user id, any case).</summary>
		public IReadOnlyDictionary<string, List<int>> MemberRoles { get; set; } = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

		public string NameOf(string userId) =>
			!String.IsNullOrWhiteSpace(userId) && Names != null && Names.TryGetValue(userId, out var name) && !String.IsNullOrWhiteSpace(name) ? name.Trim() : null;
	}

	/// <summary>
	/// Pure projection of a resolved <see cref="RosterWindow"/> onto what a scope may show (shifts plan SM2; tested without a database). The scope's
	/// group and shift filters apply to every row; names are dropped when the scope hides them; shared (non-internal) views list only members who
	/// are on duty (confirmed and not off), so a pending sign-up or someone's time off never leaves the department.
	/// </summary>
	public static class SharedRosterProjection
	{
		public static SharedRosterView Build(RosterWindow window, RosterShareScope scope, SharedRosterLookups lookups, DateTime nowUtc, bool internalView = false)
		{
			scope = (scope ?? new RosterShareScope()).Normalized();
			lookups ??= new SharedRosterLookups();
			var department = lookups.Department;
			nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);

			var view = new SharedRosterView
			{
				DepartmentName = department?.Name,
				TimeZone = department?.TimeZone,
				GeneratedOnUtc = nowUtc,
				GeneratedOnLocal = Local(nowUtc, department),
				IncludeNames = scope.IncludeNames,
				ShowMap = scope.ShowMap,
				Internal = internalView
			};

			if (window == null)
				return view;

			var segments = (window.Segments ?? new List<RosterSegment>()).Where(s => s != null && !String.IsNullOrWhiteSpace(s.UserId)).ToList();
			var shifts = new List<SharedRosterShift>();

			foreach (var schedule in (window.Schedules ?? new List<ShiftDaySchedule>()).Where(s => s?.Day != null && s.Shift != null))
			{
				if (!scope.CoversShift(schedule.Shift.ShiftId))
					continue;

				var shift = new SharedRosterShift
				{
					Key = "s:" + schedule.Day.ShiftDayId.ToString(CultureInfo.InvariantCulture),
					ShiftId = schedule.Shift.ShiftId,
					ShiftDayId = schedule.Day.ShiftDayId,
					Name = schedule.Shift.Name,
					Color = schedule.Shift.Color,
					StartsOnUtc = Utc(schedule.StartsOnUtc),
					EndsOnUtc = Utc(schedule.EndsOnUtc)
				};
				Finish(shift, department, nowUtc);

				var roleNeeds = (schedule.Shift.Groups ?? new List<ShiftGroup>()).Where(g => g != null)
					.GroupBy(g => g.DepartmentGroupId)
					.ToDictionary(g => g.Key, g => g.SelectMany(x => x.Roles ?? new List<ShiftGroupRole>()).Where(r => r != null && r.Required > 0)
						.GroupBy(r => r.PersonnelRoleId).ToDictionary(r => r.Key, r => r.Sum(x => x.Required)));

				var daySegments = segments.Where(s => s.ShiftDayId == schedule.Day.ShiftDayId).ToList();
				var groupIds = roleNeeds.Keys.Concat(daySegments.Select(s => s.GroupId ?? 0)).Distinct();

				foreach (var groupId in groupIds)
				{
					if (!scope.CoversGroup(groupId == 0 ? (int?)null : groupId))
						continue;

					var group = NewGroup(groupId, lookups);
					roleNeeds.TryGetValue(groupId, out var needs);
					var neededRoles = needs?.Keys.ToHashSet() ?? new HashSet<int>();
					AddMembers(group, daySegments.Where(s => (s.GroupId ?? 0) == groupId), shift, neededRoles, scope, lookups, internalView);

					if (needs != null)
					{
						Dictionary<int, int> open = null;
						if (schedule.Needs != null)
							schedule.Needs.TryGetValue(groupId, out open);
						foreach (var need in needs.OrderBy(n => RoleName(n.Key, lookups), StringComparer.CurrentCultureIgnoreCase))
						{
							var remaining = open != null && open.TryGetValue(need.Key, out var left) ? Math.Max(0, left) : 0;
							group.Needs.Add(new SharedRosterNeed { RoleId = need.Key, RoleName = RoleName(need.Key, lookups), Required = need.Value, Open = remaining });
						}
					}

					if (group.OnDutyCount > 0 || group.Members.Count > 0 || group.Needs.Count > 0)
						shift.Groups.Add(group);
				}

				if (shift.Groups.Count > 0 || scope.GroupIds.Count == 0)
				{
					shift.Groups = shift.Groups.OrderBy(g => g.GroupId == 0 ? 1 : 0).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
					shifts.Add(shift);
				}
			}

			// Static (unit) crews: one entry per static shift day, its members under the units' station groups.
			if (scope.IncludeStatic && scope.ShiftIds.Count == 0)
			{
				foreach (var day in segments.Where(s => s.Source == RosterSegmentSources.Static && !String.IsNullOrWhiteSpace(s.WorkshiftDayId)).GroupBy(s => s.WorkshiftDayId))
				{
					var first = day.First();
					var shift = new SharedRosterShift
					{
						Key = "w:" + day.Key,
						WorkshiftDayId = day.Key,
						Name = first.ShiftName,
						IsStatic = true,
						StartsOnUtc = Utc(day.Min(s => s.StartsOnUtc)),
						EndsOnUtc = Utc(day.Max(s => s.EndsOnUtc))
					};
					Finish(shift, department, nowUtc);

					foreach (var byGroup in day.GroupBy(s => s.GroupId ?? 0))
					{
						if (!scope.CoversGroup(byGroup.Key == 0 ? (int?)null : byGroup.Key))
							continue;
						var group = NewGroup(byGroup.Key, lookups);
						AddMembers(group, byGroup, shift, new HashSet<int>(), scope, lookups, internalView);
						if (group.OnDutyCount > 0 || group.Members.Count > 0)
							shift.Groups.Add(group);
					}

					if (shift.Groups.Count > 0)
					{
						shift.Groups = shift.Groups.OrderBy(g => g.GroupId == 0 ? 1 : 0).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
						shifts.Add(shift);
					}
				}
			}

			view.Days = shifts
				.OrderBy(s => s.StartsOnUtc).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Key, StringComparer.Ordinal)
				.GroupBy(s => s.StartsLocal.Date)
				.Select(g => new SharedRosterDay { LocalDate = g.Key, Shifts = g.ToList() })
				.OrderBy(d => d.LocalDate)
				.ToList();
			return view;
		}

		/// <summary>
		/// A live view (a roster link, its JSON feed, a linked department's roster) lists only the tours that have not ended. Its window starts at
		/// department-local midnight, so last night's tour that ended this morning would otherwise still lead the page. Calendars and the printed
		/// day roster keep the full window.
		/// </summary>
		public static SharedRosterView WithoutEnded(SharedRosterView view, DateTime nowUtc)
		{
			if (view?.Days == null)
				return view;

			nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
			foreach (var day in view.Days)
				day.Shifts = (day.Shifts ?? new List<SharedRosterShift>()).Where(s => s != null && s.EndsOnUtc > nowUtc).ToList();
			view.Days = view.Days.Where(d => d.Shifts.Count > 0).ToList();
			return view;
		}

		/// <summary>
		/// A station display from a view over the station's group: the shifts running now and the shifts that start next (all that start at the
		/// earliest future start), each reduced to the station's group.
		/// </summary>
		public static StationDisplayView Station(SharedRosterView view, int stationGroupId, SharedRosterLookups lookups, DateTime nowUtc)
		{
			nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
			var display = new StationDisplayView
			{
				DepartmentName = view?.DepartmentName,
				StationGroupId = stationGroupId,
				StationName = lookups?.Groups != null && lookups.Groups.TryGetValue(stationGroupId, out var station) ? station?.Name : null,
				IncludeNames = view?.IncludeNames ?? false,
				GeneratedOnUtc = nowUtc,
				GeneratedOnLocal = view?.GeneratedOnLocal ?? nowUtc
			};
			if (view == null)
				return display;

			var atStation = view.Shifts
				.Select(s => Only(s, stationGroupId))
				.Where(s => s != null)
				.ToList();

			display.Current = atStation.Where(s => s.StartsOnUtc <= nowUtc && nowUtc < s.EndsOnUtc).ToList();
			var upcoming = atStation.Where(s => s.StartsOnUtc > nowUtc).ToList();
			if (upcoming.Count > 0)
			{
				var nextStart = upcoming.Min(s => s.StartsOnUtc);
				display.Next = upcoming.Where(s => s.StartsOnUtc == nextStart).ToList();
			}

			return display;
		}

		private static SharedRosterShift Only(SharedRosterShift shift, int groupId)
		{
			var groups = shift.Groups.Where(g => g.GroupId == groupId).ToList();
			if (groups.Count == 0)
				return null;
			return new SharedRosterShift
			{
				Key = shift.Key, ShiftId = shift.ShiftId, ShiftDayId = shift.ShiftDayId, WorkshiftDayId = shift.WorkshiftDayId, Name = shift.Name,
				Color = shift.Color, IsStatic = shift.IsStatic, StartsOnUtc = shift.StartsOnUtc, EndsOnUtc = shift.EndsOnUtc, StartsLocal = shift.StartsLocal,
				EndsLocal = shift.EndsLocal, IsActive = shift.IsActive, Groups = groups
			};
		}

		private static void Finish(SharedRosterShift shift, Department department, DateTime nowUtc)
		{
			shift.StartsLocal = Local(shift.StartsOnUtc, department);
			shift.EndsLocal = Local(shift.EndsOnUtc, department);
			shift.IsActive = shift.StartsOnUtc <= nowUtc && nowUtc < shift.EndsOnUtc;
		}

		private static SharedRosterGroup NewGroup(int groupId, SharedRosterLookups lookups)
		{
			var group = new SharedRosterGroup { GroupId = groupId };
			if (groupId > 0 && lookups.Groups != null && lookups.Groups.TryGetValue(groupId, out var departmentGroup) && departmentGroup != null)
			{
				group.Name = departmentGroup.Name;
				group.Latitude = Coordinate(departmentGroup.Latitude, 90);
				group.Longitude = Coordinate(departmentGroup.Longitude, 180);
				if (!group.Latitude.HasValue || !group.Longitude.HasValue)
					group.Latitude = group.Longitude = null;
			}
			return group;
		}

		private static void AddMembers(SharedRosterGroup group, IEnumerable<RosterSegment> segments, SharedRosterShift shift, HashSet<int> neededRoles,
			RosterShareScope scope, SharedRosterLookups lookups, bool internalView)
		{
			var members = new List<SharedRosterMember>();
			foreach (var person in segments.GroupBy(s => s.UserId.ToUpperInvariant()))
			{
				var rows = person.ToList();
				var onDuty = rows.Where(r => r.IsOnDuty).ToList();
				SharedRosterMemberStates state;
				if (onDuty.Count > 0)
					state = SharedRosterMemberStates.OnDuty;
				else if (rows.Any(r => r.OnLeave))
					state = SharedRosterMemberStates.Off;
				else
					state = SharedRosterMemberStates.Pending;

				if (state == SharedRosterMemberStates.OnDuty)
					group.OnDutyCount++;
				else if (!internalView)
					continue;

				// A member hidden in the department (SF-02) still counts, but a shared view never names them.
				if (!scope.IncludeNames || (!internalView && rows.Any(r => r.IsHiddenMember)))
					continue;

				var shown = onDuty.Count > 0 ? onDuty : rows;
				var start = Utc(shown.Min(r => r.StartsOnUtc));
				var end = Utc(shown.Max(r => r.EndsOnUtc));
				var roleIds = lookups.MemberRoles != null && lookups.MemberRoles.TryGetValue(person.First().UserId, out var held) ? held : new List<int>();
				members.Add(new SharedRosterMember
				{
					Name = lookups.NameOf(person.First().UserId) ?? "—",
					Roles = roleIds.Where(neededRoles.Contains).Select(id => RoleName(id, lookups)).Where(n => !String.IsNullOrWhiteSpace(n))
						.Distinct().OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList(),
					State = state,
					Partial = start != shift.StartsOnUtc || end != shift.EndsOnUtc,
					StartsLocal = Local(start, lookups.Department),
					EndsLocal = Local(end, lookups.Department),
					Traded = shown.Any(r => r.Source == RosterSegmentSources.Trade)
				});
			}

			group.Members = members.OrderBy(m => m.State).ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		private static string RoleName(int roleId, SharedRosterLookups lookups) =>
			lookups.RoleNames != null && lookups.RoleNames.TryGetValue(roleId, out var name) ? name : null;

		private static double? Coordinate(string value, double limit)
		{
			if (String.IsNullOrWhiteSpace(value) || !Double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
				return null;
			return Double.IsFinite(number) && Math.Abs(number) <= limit ? number : (double?)null;
		}

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		private static DateTime Local(DateTime utc, Department department) =>
			department == null ? DateTime.SpecifyKind(utc, DateTimeKind.Unspecified) : DateTime.SpecifyKind(Utc(utc).TimeConverter(department), DateTimeKind.Unspecified);
	}
}
