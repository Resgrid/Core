using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;

namespace Resgrid.Model.Coverage
{
	/// <summary>
	/// What a member may see of the coverage look-ahead (Shifts SM4): the shift management scope (<see cref="ShiftManagementScope"/>):
	/// department admins and Create Shift holders see every need; group admins see the needs of their groups (and child groups) and the
	/// shift-wide needs of shifts that have one of their groups.
	/// </summary>
	public sealed class ShiftCoverageAccess
	{
		/// <summary>The Shifts module and the Shifts.Coverage flag are on.</summary>
		public bool Enabled { get; set; }

		public bool AllGroups { get; set; }

		public HashSet<int> GroupIds { get; set; } = new HashSet<int>();

		public bool CanView => Enabled && (AllGroups || GroupIds.Count > 0);

		/// <summary>A need on a shift with <paramref name="shiftGroupIds"/>: its group in scope, or a shift-wide need on a shift with a group in scope.</summary>
		public bool Sees(int? groupId, IEnumerable<int> shiftGroupIds)
		{
			if (!CanView)
				return false;
			if (AllGroups)
				return true;
			if (groupId.HasValue)
				return GroupIds.Contains(groupId.Value);
			return (shiftGroupIds ?? Enumerable.Empty<int>()).Any(GroupIds.Contains);
		}
	}

	/// <summary>The look-ahead page: the needs short on the days ahead and the open alerts, with display names (ids to names).</summary>
	public sealed class ShiftCoverageLookAhead
	{
		/// <summary>The first and last department-local dates analyzed.</summary>
		public DateTime FromLocal { get; set; }

		public DateTime ToLocal { get; set; }

		public List<ShiftCoverageNeed> Needs { get; set; } = new List<ShiftCoverageNeed>();

		public List<ShiftCoverageAlert> OpenAlerts { get; set; } = new List<ShiftCoverageAlert>();

		public Dictionary<int, string> ShiftNames { get; set; } = new Dictionary<int, string>();

		public Dictionary<int, string> GroupNames { get; set; } = new Dictionary<int, string>();

		public Dictionary<int, string> RoleNames { get; set; } = new Dictionary<int, string>();

		public Dictionary<int, string> PositionNames { get; set; } = new Dictionary<int, string>();
	}

	/// <summary>How one analyzer pass changes the stored alerts (<see cref="ShiftCoverageAnalyzer.Plan"/>).</summary>
	public sealed class ShiftCoveragePlan
	{
		/// <summary>Needs with no alert yet.</summary>
		public List<ShiftCoverageNeed> Inserts { get; } = new List<ShiftCoverageNeed>();

		/// <summary>Open alerts still short (counts and last seen refreshed).</summary>
		public List<(ShiftCoverageAlert Alert, ShiftCoverageNeed Need)> Updates { get; } = new List<(ShiftCoverageAlert, ShiftCoverageNeed)>();

		/// <summary>Resolved alerts short again.</summary>
		public List<(ShiftCoverageAlert Alert, ShiftCoverageNeed Need)> Reopens { get; } = new List<(ShiftCoverageAlert, ShiftCoverageNeed)>();

		/// <summary>Open alerts on days not started that are no longer short.</summary>
		public List<ShiftCoverageAlert> Resolves { get; } = new List<ShiftCoverageAlert>();
	}

	/// <summary>
	/// The look-ahead coverage analyzer (Shifts SM4, shifts plan SF-11, VS17, VS18). Pure: turns resolved shift days and their seat fill into
	/// the needs still short, and plans the alert writes. Group role needs are the roster resolver's own open needs
	/// (<see cref="RosterResolver.BuildDay"/> → <see cref="ShiftRosterBuilder.CalculateNeeds"/>): only on-duty entries fill them, so pending
	/// sign-ups and members on leave never do. Position and minimum complement needs are the SM3 seat evaluator's shortfall
	/// (<see cref="ShiftPositionEvaluator"/>, seated from the same on-duty roster): required, active seats still empty.
	/// </summary>
	public static class ShiftCoverageAnalyzer
	{
		/// <summary>Lines listed in one digest; the rest are counted.</summary>
		public const int MaxDigestLines = 12;

		/// <summary>True when the day has not started at <paramref name="nowUtc"/> (started days are never analyzed).</summary>
		public static bool IsAhead(ShiftDaySchedule schedule, DateTime nowUtc) =>
			schedule?.Day != null && schedule.Shift != null && schedule.StartsOnUtc > nowUtc;

		/// <summary>
		/// The shift groups' required personnel role counts still open on the day: required is the sum of the group's
		/// <see cref="ShiftGroupRole.Required"/> per role (as <see cref="ShiftRosterBuilder.CalculateNeeds"/> sums it), open is
		/// <see cref="ShiftDaySchedule.Needs"/>.
		/// </summary>
		public static List<ShiftCoverageNeed> GroupRoleNeeds(ShiftDaySchedule schedule, IReadOnlyDictionary<int, string> roleNames = null,
			IReadOnlyDictionary<int, string> groupNames = null)
		{
			var needs = new List<ShiftCoverageNeed>();
			if (schedule?.Day == null || schedule.Shift?.Groups == null || schedule.Needs == null)
				return needs;

			var required = new Dictionary<(int GroupId, int RoleId), int>();
			var names = new Dictionary<int, string>();
			foreach (var group in schedule.Shift.Groups.Where(g => g != null))
			{
				if (!string.IsNullOrWhiteSpace(group.DepartmentGroup?.Name))
					names[group.DepartmentGroupId] = group.DepartmentGroup.Name;
				foreach (var role in (group.Roles ?? new List<ShiftGroupRole>()).Where(r => r != null))
				{
					required.TryGetValue((group.DepartmentGroupId, role.PersonnelRoleId), out var sum);
					required[(group.DepartmentGroupId, role.PersonnelRoleId)] = sum + Math.Max(role.Required, 0);
				}
			}

			foreach (var pair in required.Where(p => p.Value > 0))
			{
				if (!schedule.Needs.TryGetValue(pair.Key.GroupId, out var open) || open == null || !open.TryGetValue(pair.Key.RoleId, out var stillNeeded) || stillNeeded <= 0)
					continue;

				var need = Base(schedule, ShiftCoverageAlertKinds.GroupRole);
				need.GroupId = pair.Key.GroupId;
				need.GroupName = names.TryGetValue(pair.Key.GroupId, out var name) ? name : Name(groupNames, pair.Key.GroupId);
				need.RoleId = pair.Key.RoleId;
				need.RoleName = Name(roleNames, pair.Key.RoleId);
				need.Required = pair.Value;
				need.Filled = Math.Max(0, pair.Value - Math.Min(stillNeeded, pair.Value));
				needs.Add(need);
			}

			return Order(needs);
		}

		/// <summary>
		/// The SM3 seats short on the day: required, active positions with a shortfall. A seat needing a role is a
		/// <see cref="ShiftCoverageAlertKinds.Position"/>, one without is a <see cref="ShiftCoverageAlertKinds.Complement"/> (D28).
		/// </summary>
		public static List<ShiftCoverageNeed> PositionNeeds(ShiftDaySchedule schedule, IEnumerable<PositionFill> fills, IReadOnlyDictionary<int, string> roleNames = null,
			IReadOnlyDictionary<int, string> groupNames = null)
		{
			var needs = new List<ShiftCoverageNeed>();
			if (schedule?.Day == null || schedule.Shift == null)
				return needs;

			foreach (var fill in (fills ?? Enumerable.Empty<PositionFill>()).Where(f => f?.Position != null && !f.Position.IsDeleted && f.Active && f.Position.IsRequired && f.Shortfall > 0))
			{
				var position = fill.Position;
				var required = Math.Max(0, Math.Min(ShiftPosition.MaxMinimumCount, position.MinimumCount));
				if (required <= 0)
					continue;

				var need = Base(schedule, position.RequiredRoleId.HasValue ? ShiftCoverageAlertKinds.Position : ShiftCoverageAlertKinds.Complement);
				need.GroupId = position.DepartmentGroupId;
				need.GroupName = position.DepartmentGroupId.HasValue ? GroupName(schedule, position.DepartmentGroupId.Value, groupNames) : null;
				need.RoleId = position.RequiredRoleId;
				need.RoleName = position.RequiredRoleId.HasValue ? Name(roleNames, position.RequiredRoleId.Value) : null;
				need.ShiftPositionId = position.ShiftPositionId;
				need.PositionName = position.Name;
				need.Required = required;
				need.Filled = Math.Max(0, required - Math.Min(fill.Shortfall, required));
				needs.Add(need);
			}

			return Order(needs);
		}

		/// <summary>Every need short on the day (group roles, then positions and complements), each with the day's available count.</summary>
		public static List<ShiftCoverageNeed> Analyze(ShiftDaySchedule schedule, IEnumerable<PositionFill> fills, IReadOnlyDictionary<int, string> roleNames = null,
			IReadOnlyDictionary<int, string> groupNames = null, int availableCount = 0)
		{
			var needs = GroupRoleNeeds(schedule, roleNames, groupNames).Concat(PositionNeeds(schedule, fills, roleNames, groupNames)).ToList();
			foreach (var need in needs)
				need.AvailableCount = Math.Max(0, availableCount);
			return needs;
		}

		/// <summary>
		/// Members available for the whole day who are not already on it: every member listed on the day's roster (on duty, pending or on
		/// leave) is left out, each member counted once.
		/// </summary>
		public static int AvailableCount(IEnumerable<string> availableUserIds, ShiftDaySchedule schedule)
		{
			var listed = new HashSet<string>((schedule?.Roster ?? new List<ShiftDayRosterEntry>()).Where(r => r != null && !string.IsNullOrWhiteSpace(r.UserId))
				.Select(r => r.UserId), StringComparer.OrdinalIgnoreCase);
			return (availableUserIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id) && !listed.Contains(id))
				.Distinct(StringComparer.OrdinalIgnoreCase).Count();
		}

		/// <summary>
		/// Plans one pass over the stored alerts of the analyzed days: a need without an alert is inserted; an open alert still short is
		/// refreshed; a resolved one short again reopens; an open alert on a day not started that is no longer short resolves, unless its day
		/// is in <paramref name="uncertainShiftDayIds"/> (the day could not be read in full: leave or seats unknown). Alerts on days that have
		/// started are left as they are. Whether a day has started is decided on its current start in <paramref name="currentStartsOnUtc"/>
		/// (every day the roster read returned, started ones too) when the day is there, else on the alert's stored start (a day since removed).
		/// </summary>
		public static ShiftCoveragePlan Plan(IEnumerable<ShiftCoverageAlert> existing, IEnumerable<ShiftCoverageNeed> needs, ISet<int> uncertainShiftDayIds, DateTime nowUtc,
			IReadOnlyDictionary<int, DateTime> currentStartsOnUtc = null)
		{
			var plan = new ShiftCoveragePlan();
			var byFingerprint = new Dictionary<string, ShiftCoverageAlert>(StringComparer.Ordinal);
			foreach (var alert in (existing ?? Enumerable.Empty<ShiftCoverageAlert>()).Where(a => a != null && !string.IsNullOrWhiteSpace(a.Fingerprint)))
				byFingerprint.TryAdd(alert.Fingerprint, alert);

			var seen = new HashSet<string>(StringComparer.Ordinal);
			foreach (var need in (needs ?? Enumerable.Empty<ShiftCoverageNeed>()).Where(n => n != null && n.Shortfall > 0))
			{
				if (!seen.Add(need.Fingerprint))
					continue;
				if (!byFingerprint.TryGetValue(need.Fingerprint, out var alert))
					plan.Inserts.Add(need);
				else if (alert.ResolvedOn.HasValue)
					plan.Reopens.Add((alert, need));
				else
					plan.Updates.Add((alert, need));
			}

			DateTime StartsOn(ShiftCoverageAlert a) =>
				currentStartsOnUtc != null && currentStartsOnUtc.TryGetValue(a.ShiftDayId, out var start) ? start : a.StartsOnUtc;

			foreach (var alert in byFingerprint.Values.Where(a => !a.ResolvedOn.HasValue && !seen.Contains(a.Fingerprint) && StartsOn(a) > nowUtc))
			{
				if (uncertainShiftDayIds != null && uncertainShiftDayIds.Contains(alert.ShiftDayId))
					continue;
				plan.Resolves.Add(alert);
			}

			return plan;
		}

		/// <summary>A new alert for a need, first and last seen now.</summary>
		public static ShiftCoverageAlert NewAlert(int departmentId, ShiftCoverageNeed need, DateTime nowUtc)
		{
			var alert = new ShiftCoverageAlert { DepartmentId = departmentId, FirstSeenOn = nowUtc };
			Apply(alert, need, nowUtc);
			return alert;
		}

		/// <summary>Copies a need's day, ids and counts onto its alert and marks it seen now. True when the counts or the day changed.</summary>
		public static bool Apply(ShiftCoverageAlert alert, ShiftCoverageNeed need, DateTime nowUtc)
		{
			var changed = alert.Required != need.Required || alert.Filled != need.Filled || alert.Day != need.Day.Date || alert.StartsOnUtc != need.StartsOnUtc ||
			              alert.EndsOnUtc != need.EndsOnUtc;
			alert.ShiftId = need.ShiftId;
			alert.ShiftDayId = need.ShiftDayId;
			alert.Day = need.Day.Date;
			alert.StartsOnUtc = need.StartsOnUtc;
			alert.EndsOnUtc = need.EndsOnUtc;
			alert.Kind = need.Kind;
			alert.DepartmentGroupId = need.GroupId;
			alert.RoleId = need.RoleId;
			alert.ShiftPositionId = need.ShiftPositionId;
			alert.Required = need.Required;
			alert.Filled = need.Filled;
			alert.Fingerprint = need.Fingerprint;
			alert.LastSeenOn = nowUtc;
			return changed;
		}

		/// <summary>
		/// Who is told about which new alerts (the scheduler digest): department admins about all of them; a group admin about the alerts of
		/// their groups (and child groups) and the shift-wide alerts of shifts that have one of those groups. Ordered by start.
		/// </summary>
		public static Dictionary<string, List<ShiftCoverageAlert>> Recipients(IEnumerable<ShiftCoverageAlert> alerts, IEnumerable<string> departmentAdmins,
			IEnumerable<DepartmentGroupMember> groupAdmins, IEnumerable<DepartmentGroup> groups, IReadOnlyDictionary<int, List<int>> shiftGroupIds)
		{
			var list = (alerts ?? Enumerable.Empty<ShiftCoverageAlert>()).Where(a => a != null).OrderBy(a => a.StartsOnUtc).ThenBy(a => a.ShiftCoverageAlertId).ToList();
			var result = new Dictionary<string, List<ShiftCoverageAlert>>(StringComparer.OrdinalIgnoreCase);
			if (list.Count == 0)
				return result;

			foreach (var admin in (departmentAdmins ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)))
				result[admin] = list.ToList();

			var groupList = (groups ?? Enumerable.Empty<DepartmentGroup>()).Where(g => g != null).ToList();
			foreach (var byUser in (groupAdmins ?? Enumerable.Empty<DepartmentGroupMember>())
				         .Where(a => a != null && a.IsAdmin == true && !string.IsNullOrWhiteSpace(a.UserId))
				         .GroupBy(a => a.UserId, StringComparer.OrdinalIgnoreCase))
			{
				if (result.ContainsKey(byUser.Key))
					continue;

				var scope = new HashSet<int>();
				foreach (var groupId in byUser.Select(a => a.DepartmentGroupId).Distinct())
				{
					var below = DepartmentGroupHierarchy.GetSelfAndDescendantIds(groupList, groupId);
					scope.UnionWith(below.Count > 0 ? below : new HashSet<int> { groupId });
				}

				var access = new ShiftCoverageAccess { Enabled = true, GroupIds = scope };
				var visible = list.Where(a => access.Sees(a.DepartmentGroupId,
					shiftGroupIds != null && shiftGroupIds.TryGetValue(a.ShiftId, out var ids) ? ids : null)).ToList();
				if (visible.Count > 0)
					result[byUser.Key] = visible;
			}

			return result;
		}

		/// <summary>Whole hours from <paramref name="nowUtc"/> to the start (never negative).</summary>
		public static int HoursAhead(DateTime startsOnUtc, DateTime nowUtc) => Math.Max(0, (int)Math.Floor((startsOnUtc - nowUtc).TotalHours));

		private static ShiftCoverageNeed Base(ShiftDaySchedule schedule, ShiftCoverageAlertKinds kind) => new ShiftCoverageNeed
		{
			ShiftId = schedule.Shift.ShiftId,
			ShiftName = schedule.Shift.Name,
			ShiftDayId = schedule.Day.ShiftDayId,
			Day = schedule.Day.Day.Date,
			StartsOnUtc = schedule.StartsOnUtc,
			EndsOnUtc = schedule.EndsOnUtc,
			Kind = (int)kind
		};

		private static string GroupName(ShiftDaySchedule schedule, int groupId, IReadOnlyDictionary<int, string> groupNames)
		{
			var group = schedule.Shift?.Groups?.FirstOrDefault(g => g != null && g.DepartmentGroupId == groupId && !string.IsNullOrWhiteSpace(g.DepartmentGroup?.Name));
			return group?.DepartmentGroup?.Name ?? Name(groupNames, groupId);
		}

		private static string Name(IReadOnlyDictionary<int, string> names, int id) => names != null && names.TryGetValue(id, out var name) ? name : null;

		private static List<ShiftCoverageNeed> Order(IEnumerable<ShiftCoverageNeed> needs) =>
			needs.OrderBy(n => n.StartsOnUtc).ThenBy(n => n.ShiftName, StringComparer.CurrentCultureIgnoreCase).ThenBy(n => n.Kind)
				.ThenBy(n => n.GroupName ?? string.Empty, StringComparer.CurrentCultureIgnoreCase).ThenBy(n => n.PositionName ?? n.RoleName ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
				.ThenBy(n => n.Fingerprint, StringComparer.Ordinal).ToList();
	}
}
