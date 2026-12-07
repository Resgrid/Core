using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.Rotations
{
	/// <summary>Whether a member's qualification for a role is current on the day (SF-21).</summary>
	public enum SeatQualification
	{
		Qualified = 0,

		/// <summary>Qualified with warnings (a certification in its grace period, expiring soon).</summary>
		Warning = 1,

		/// <summary>The role's certification requirements are not met (lapsed, missing).</summary>
		Unqualified = 2
	}

	/// <summary>A member who could sit in a seat on the day: on the roster, with their roles.</summary>
	public sealed class SeatCandidate
	{
		public string UserId { get; set; }

		/// <summary>The shift group the member is on for the day; null when they are on the shift as a whole.</summary>
		public int? GroupId { get; set; }

		public ICollection<int> RoleIds { get; set; } = new List<int>();
	}

	/// <summary>One member in one seat.</summary>
	public sealed class SeatAssignment
	{
		public string UserId { get; set; }

		/// <summary>The role the member holds that let them sit (the seat's role, or one that covers it).</summary>
		public int? ViaRoleId { get; set; }

		/// <summary>Filling a higher seat through an acting coverage (shown with the acting badge).</summary>
		public bool Acting { get; set; }

		/// <summary>The acting coverage's pay code (read by SM7 timecards).</summary>
		public string PayCode { get; set; }

		/// <summary>Seated in Warn mode with a qualification problem.</summary>
		public bool QualificationWarning { get; set; }
	}

	/// <summary>A position with who fills it on the day and how many are missing.</summary>
	public sealed class PositionFill
	{
		public ShiftPosition Position { get; set; }

		public List<SeatAssignment> Seats { get; set; } = new List<SeatAssignment>();

		/// <summary>Seats still empty; 0 for an inactive or satisfied position.</summary>
		public int Shortfall { get; set; }

		/// <summary>False when the seat's time window does not include the evaluated minute.</summary>
		public bool Active { get; set; } = true;

		/// <summary>Block mode: members who hold the role but whose qualification is not current.</summary>
		public List<string> BlockedUserIds { get; set; } = new List<string>();
	}

	/// <summary>
	/// Seats members in a shift day's positions (SM3: R09, R10, R22, VS16). Pure. Holders of a seat's role sit first; then members whose
	/// role covers it through the coverage hierarchy (transitively; acting when any link in the chain is acting). Each member sits once.
	/// Scarce seats (fewest eligible members) are filled first so a member who holds two roles is not spent on the easy one. In Block mode
	/// a member whose qualification is not current cannot sit; in Warn mode they sit with a warning.
	/// </summary>
	public static class ShiftPositionEvaluator
	{
		private sealed class Route
		{
			public int ViaRoleId;
			public bool Acting;
			public string PayCode;
			public int Depth;
		}

		public static List<PositionFill> Evaluate(IEnumerable<ShiftPosition> positions, IEnumerable<SeatCandidate> candidates,
			IEnumerable<PersonnelRoleCoverage> coverages, Func<string, int, SeatQualification> qualification = null, int? minuteOfShiftDay = null)
		{
			var list = (positions ?? Enumerable.Empty<ShiftPosition>()).Where(p => p != null && !p.IsDeleted).ToList();
			var people = (candidates ?? Enumerable.Empty<SeatCandidate>()).Where(c => c != null && !String.IsNullOrWhiteSpace(c.UserId))
				.GroupBy(c => c.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).OrderBy(c => c.UserId, StringComparer.Ordinal).ToList();
			var routesTo = Routes(coverages);
			var fills = list.ToDictionary(p => p, p => new PositionFill { Position = p, Active = IsActive(p, minuteOfShiftDay) });
			var seated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			List<(SeatCandidate Person, Route Route)> Eligible(ShiftPosition position)
			{
				var eligible = new List<(SeatCandidate, Route)>();
				foreach (var person in people)
				{
					if (position.DepartmentGroupId.HasValue && person.GroupId.HasValue && person.GroupId != position.DepartmentGroupId)
						continue;
					if (position.DepartmentGroupId.HasValue && !person.GroupId.HasValue)
						continue;
					var route = BestRoute(position.RequiredRoleId, person.RoleIds, routesTo);
					if (route != null)
						eligible.Add((person, route));
				}

				return eligible.OrderBy(e => e.Item2.Depth).ThenBy(e => e.Item2.Acting).ThenBy(e => e.Item1.UserId, StringComparer.Ordinal).ToList();
			}

			var eligibleByPosition = list.ToDictionary(p => p, Eligible);
			var order = list.Where(p => fills[p].Active)
				.OrderByDescending(p => p.IsRequired)
				.ThenBy(p => p.RequiredRoleId.HasValue ? 0 : 1)
				.ThenBy(p => eligibleByPosition[p].Count - Math.Max(1, p.MinimumCount))
				.ThenBy(p => p.SortOrder)
				.ThenBy(p => p.ShiftPositionId);

			foreach (var position in order)
			{
				var fill = fills[position];
				var needed = Math.Max(0, Math.Min(ShiftPosition.MaxMinimumCount, position.MinimumCount));
				foreach (var (person, route) in eligibleByPosition[position])
				{
					if (fill.Seats.Count >= needed)
						break;
					if (seated.Contains(person.UserId))
						continue;

					var state = position.RequiredRoleId.HasValue && qualification != null
						? qualification(person.UserId, route.ViaRoleId)
						: SeatQualification.Qualified;
					if (state == SeatQualification.Unqualified && position.QualificationMode == (int)SeatQualificationModes.Block)
					{
						fill.BlockedUserIds.Add(person.UserId);
						continue;
					}

					fill.Seats.Add(new SeatAssignment
					{
						UserId = person.UserId,
						ViaRoleId = position.RequiredRoleId.HasValue ? route.ViaRoleId : (int?)null,
						Acting = route.Acting,
						PayCode = route.Acting ? route.PayCode : null,
						QualificationWarning = state != SeatQualification.Qualified
					});
					seated.Add(person.UserId);
				}

				fill.Shortfall = Math.Max(0, needed - fill.Seats.Count);
			}

			return list.OrderBy(p => p.SortOrder).ThenBy(p => p.ShiftPositionId).Select(p => fills[p]).ToList();
		}

		/// <summary>Required, active seats still short.</summary>
		public static int RequiredShortfall(IEnumerable<PositionFill> fills) =>
			(fills ?? Enumerable.Empty<PositionFill>()).Where(f => f.Active && f.Position.IsRequired).Sum(f => f.Shortfall);

		private static bool IsActive(ShiftPosition position, int? minute)
		{
			if (!minute.HasValue || !position.ActiveFromMinute.HasValue || !position.ActiveToMinute.HasValue)
				return true;
			var from = position.ActiveFromMinute.Value;
			var to = position.ActiveToMinute.Value;
			var m = minute.Value;
			return from <= to ? m >= from && m < to : m >= from || m < to;
		}

		private static Route BestRoute(int? requiredRoleId, ICollection<int> roleIds, Dictionary<int, List<Route>> routesTo)
		{
			var held = roleIds ?? new List<int>();
			if (!requiredRoleId.HasValue)
				return new Route { ViaRoleId = held.FirstOrDefault(), Depth = 0 };
			if (held.Contains(requiredRoleId.Value))
				return new Route { ViaRoleId = requiredRoleId.Value, Depth = 0 };
			if (!routesTo.TryGetValue(requiredRoleId.Value, out var routes))
				return null;
			return routes.Where(r => held.Contains(r.ViaRoleId)).OrderBy(r => r.Acting).ThenBy(r => r.Depth).ThenBy(r => r.ViaRoleId).FirstOrDefault();
		}

		/// <summary>For each covered role, every role that reaches it through the hierarchy, with the best (least acting, shortest) route.</summary>
		private static Dictionary<int, List<Route>> Routes(IEnumerable<PersonnelRoleCoverage> coverages)
		{
			var edges = (coverages ?? Enumerable.Empty<PersonnelRoleCoverage>()).Where(c => c != null && c.RoleId != c.CoversRoleId)
				.GroupBy(c => c.CoversRoleId).ToDictionary(g => g.Key, g => g.ToList());
			var result = new Dictionary<int, List<Route>>();
			foreach (var target in edges.Keys)
			{
				var best = new Dictionary<int, Route>();
				var queue = new Queue<(int Role, bool Acting, string PayCode, int Depth)>();
				queue.Enqueue((target, false, null, 0));
				while (queue.Count > 0)
				{
					var (role, acting, payCode, depth) = queue.Dequeue();
					if (!edges.TryGetValue(role, out var coverers) || depth >= 8)
						continue;
					foreach (var edge in coverers)
					{
						if (edge.RoleId == target)
							continue;
						var route = new Route
						{
							ViaRoleId = edge.RoleId,
							Acting = acting || edge.IsActing,
							PayCode = edge.IsActing ? edge.PayCode : payCode,
							Depth = depth + 1
						};
						if (best.TryGetValue(edge.RoleId, out var existing) &&
						    (existing.Acting.CompareTo(route.Acting) < 0 || (existing.Acting == route.Acting && existing.Depth <= route.Depth)))
							continue;
						best[edge.RoleId] = route;
						queue.Enqueue((edge.RoleId, route.Acting, route.PayCode, route.Depth));
					}
				}

				result[target] = best.Values.ToList();
			}

			return result;
		}
	}
}
