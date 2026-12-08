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

		/// <summary>Seated in Warn mode with a qualification problem (or in Block mode through an override).</summary>
		public bool QualificationWarning { get; set; }

		/// <summary>Seated in Block mode only because a supervisor overrode the qualification for the day (§12.3 SeatQualificationOverridden).</summary>
		public bool Overridden { get; set; }

		/// <summary>The override row that seated the member; null when not overridden.</summary>
		public int? ShiftSeatOverrideId { get; set; }

		/// <summary>Seated as the seat's standing holder (a Workforce Pro SM8 position bid), ahead of the usual order.</summary>
		public bool Holder { get; set; }
	}

	/// <summary>What a seat suggestion proposes (§4.5: move-up and backfill follow the coverage hierarchy).</summary>
	public enum SeatSuggestionKinds
	{
		/// <summary>An on-duty member seated elsewhere moves to the short seat (often acting up); their own seat may need a backfill.</summary>
		MoveUp = 0,

		/// <summary>An off-duty member could be brought in to fill the short seat.</summary>
		Backfill = 1
	}

	/// <summary>One suggestion for a short seat. Suggestions only: nothing is assigned.</summary>
	public sealed class SeatSuggestion
	{
		public int ShiftPositionId { get; set; }

		public SeatSuggestionKinds Kind { get; set; }

		public string UserId { get; set; }

		/// <summary>The role the member holds that lets them sit (the seat's role, or one that covers it).</summary>
		public int? ViaRoleId { get; set; }

		public bool Acting { get; set; }

		public string PayCode { get; set; }

		/// <summary>Would sit with a qualification warning (Warn mode).</summary>
		public bool QualificationWarning { get; set; }

		/// <summary>Backfill: the member is marked available (stand-by) for the whole day.</summary>
		public bool StandBy { get; set; }

		/// <summary>Move-up: the seat the member leaves.</summary>
		public int? FromShiftPositionId { get; set; }

		/// <summary>Move-up: who could take the seat the member leaves (an unseated on-duty member first, then an off-duty one); null for none.</summary>
		public string BackfillUserId { get; set; }

		/// <summary>Move-up: the backfill is already on duty (no call-in).</summary>
		public bool BackfillOnDuty { get; set; }

		/// <summary>Move-up: the seat the member leaves is optional, so the move costs no required seat even without a backfill.</summary>
		public bool FromOptionalSeat { get; set; }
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

		/// <summary>Move-up and backfill suggestions for a short seat; empty unless suggestions were asked for (<see cref="ShiftPositionEvaluator.Suggest"/>).</summary>
		public List<SeatSuggestion> Suggestions { get; set; } = new List<SeatSuggestion>();
	}

	/// <summary>
	/// Seats members in a shift day's positions (SM3: R09, R10, R22, VS16). Pure. Holders of a seat's role sit first; then members whose
	/// role covers it through the coverage hierarchy (transitively; acting when any link in the chain is acting). Each member sits once.
	/// Scarce seats (fewest eligible members) are filled first so a member who holds two roles is not spent on the easy one. In Block mode
	/// a member whose qualification is not current cannot sit; in Warn mode they sit with a warning. Standing seat holders (SM8 position
	/// bids) on the day's roster sit in their seat before anyone else, when they are eligible for it under the same rules.
	/// </summary>
	public static class ShiftPositionEvaluator
	{
		/// <summary>Move-up and backfill suggestions listed per short seat, each.</summary>
		public const int MaxSuggestionsPerSeat = 5;

		private sealed class Route
		{
			public int ViaRoleId;
			public bool Acting;
			public string PayCode;
			public int Depth;
		}

		public static List<PositionFill> Evaluate(IEnumerable<ShiftPosition> positions, IEnumerable<SeatCandidate> candidates,
			IEnumerable<PersonnelRoleCoverage> coverages, Func<string, int, SeatQualification> qualification = null, int? minuteOfShiftDay = null,
			IEnumerable<ShiftSeatOverride> overrides = null, IEnumerable<(int ShiftPositionId, string UserId)> holders = null)
		{
			var list = (positions ?? Enumerable.Empty<ShiftPosition>()).Where(p => p != null && !p.IsDeleted).ToList();
			var people = (candidates ?? Enumerable.Empty<SeatCandidate>()).Where(c => c != null && !String.IsNullOrWhiteSpace(c.UserId))
				.GroupBy(c => c.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).OrderBy(c => c.UserId, StringComparer.Ordinal).ToList();
			var routesTo = Routes(coverages);
			var fills = list.ToDictionary(p => p, p => new PositionFill { Position = p, Active = IsActive(p, minuteOfShiftDay) });
			var seated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var overrideIds = new Dictionary<(int, string), int>();
			foreach (var o in (overrides ?? Enumerable.Empty<ShiftSeatOverride>()).Where(o => o != null && !String.IsNullOrWhiteSpace(o.UserId)))
				overrideIds.TryAdd((o.ShiftPositionId, o.UserId.ToUpperInvariant()), o.ShiftSeatOverrideId);

			List<(SeatCandidate Person, Route Route)> Eligible(ShiftPosition position)
			{
				var eligible = new List<(SeatCandidate, Route)>();
				foreach (var person in people)
				{
					var route = RouteFor(position, person, routesTo, false);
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
				.ThenBy(p => p.ShiftPositionId)
				.ToList();

			int Needed(ShiftPosition position) => Math.Max(0, Math.Min(ShiftPosition.MaxMinimumCount, position.MinimumCount));

			void TrySeat(ShiftPosition position, PositionFill fill, SeatCandidate person, Route route, bool holder)
			{
				var state = position.RequiredRoleId.HasValue && qualification != null
					? qualification(person.UserId, route.ViaRoleId)
					: SeatQualification.Qualified;
				int? overrideId = null;
				if (state == SeatQualification.Unqualified && position.QualificationMode == (int)SeatQualificationModes.Block)
				{
					if (!overrideIds.TryGetValue((position.ShiftPositionId, person.UserId.ToUpperInvariant()), out var id))
					{
						if (!fill.BlockedUserIds.Contains(person.UserId, StringComparer.OrdinalIgnoreCase))
							fill.BlockedUserIds.Add(person.UserId);
						return;
					}
					overrideId = id;
				}

				fill.Seats.Add(new SeatAssignment
				{
					UserId = person.UserId,
					ViaRoleId = position.RequiredRoleId.HasValue ? route.ViaRoleId : (int?)null,
					Acting = route.Acting,
					PayCode = route.Acting ? route.PayCode : null,
					QualificationWarning = state != SeatQualification.Qualified,
					Overridden = overrideId.HasValue,
					ShiftSeatOverrideId = overrideId,
					Holder = holder
				});
				seated.Add(person.UserId);
			}

			// Standing seat holders first (SM8 position bids): each sits in the seat they hold when they are on the roster and eligible.
			var held = new HashSet<(int, string)>();
			foreach (var h in holders ?? Enumerable.Empty<(int ShiftPositionId, string UserId)>())
				if (!String.IsNullOrWhiteSpace(h.UserId))
					held.Add((h.ShiftPositionId, h.UserId.ToUpperInvariant()));
			if (held.Count > 0)
			{
				foreach (var position in order)
				{
					var fill = fills[position];
					foreach (var (person, route) in eligibleByPosition[position])
					{
						if (fill.Seats.Count >= Needed(position))
							break;
						if (!seated.Contains(person.UserId) && held.Contains((position.ShiftPositionId, person.UserId.ToUpperInvariant())))
							TrySeat(position, fill, person, route, true);
					}
				}
			}

			foreach (var position in order)
			{
				var fill = fills[position];
				var needed = Needed(position);
				foreach (var (person, route) in eligibleByPosition[position])
				{
					if (fill.Seats.Count >= needed)
						break;
					if (seated.Contains(person.UserId))
						continue;
					TrySeat(position, fill, person, route, false);
				}

				fill.Shortfall = Math.Max(0, needed - fill.Seats.Count);
			}

			return list.OrderBy(p => p.SortOrder).ThenBy(p => p.ShiftPositionId).Select(p => fills[p]).ToList();
		}

		/// <summary>
		/// Move-up and backfill suggestions for every active seat still short after <see cref="Evaluate"/> (§4.5), written to each fill's
		/// <see cref="PositionFill.Suggestions"/> and returned. <paramref name="onDuty"/> is the roster the fills were seated from;
		/// <paramref name="offDuty"/> is who could be brought in (the caller removes members on leave, rostered elsewhere or unavailable).
		/// A move-up is an on-duty member seated in another seat who can fill the short one, with who could take the seat they leave (an
		/// unseated on-duty member first, then an off-duty one). A backfill is an off-duty member who can fill the short seat: stand-by first,
		/// then members of the seat's group, then direct holders before acting. In Block mode an unqualified member is never suggested.
		/// </summary>
		public static List<SeatSuggestion> Suggest(IList<PositionFill> fills, IEnumerable<SeatCandidate> onDuty, IEnumerable<SeatCandidate> offDuty,
			IEnumerable<PersonnelRoleCoverage> coverages, Func<string, int, SeatQualification> qualification = null, ISet<string> standBy = null,
			int perSeat = MaxSuggestionsPerSeat)
		{
			var result = new List<SeatSuggestion>();
			var list = (fills ?? new List<PositionFill>()).Where(f => f?.Position != null).ToList();
			if (list.Count == 0 || perSeat <= 0)
				return result;

			var routesTo = Routes(coverages);
			var standBySet = standBy ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			static List<SeatCandidate> Distinct(IEnumerable<SeatCandidate> people) =>
				(people ?? Enumerable.Empty<SeatCandidate>()).Where(c => c != null && !String.IsNullOrWhiteSpace(c.UserId))
				.GroupBy(c => c.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).OrderBy(c => c.UserId, StringComparer.Ordinal).ToList();
			var present = Distinct(onDuty);
			var presentIds = new HashSet<string>(present.Select(p => p.UserId), StringComparer.OrdinalIgnoreCase);
			var away = Distinct(offDuty).Where(c => !presentIds.Contains(c.UserId)).ToList();
			var byId = present.ToDictionary(p => p.UserId, StringComparer.OrdinalIgnoreCase);
			var seatedIds = new HashSet<string>(list.SelectMany(f => f.Seats).Select(s => s.UserId), StringComparer.OrdinalIgnoreCase);
			var unseated = present.Where(p => !seatedIds.Contains(p.UserId)).ToList();

			// The member can sit in the seat, and Block mode does not keep them out. Null when not.
			(Route Route, SeatQualification State)? Fit(ShiftPosition position, SeatCandidate person, bool anyGroup)
			{
				var route = RouteFor(position, person, routesTo, anyGroup);
				if (route == null)
					return null;
				var state = position.RequiredRoleId.HasValue && qualification != null ? qualification(person.UserId, route.ViaRoleId) : SeatQualification.Qualified;
				if (state == SeatQualification.Unqualified && position.QualificationMode == (int)SeatQualificationModes.Block)
					return null;
				return (route, state);
			}

			// Who takes a seat a move-up leaves: an unseated on-duty member of the seat's group first, then an off-duty member.
			(string UserId, bool OnDuty)? BackfillFor(ShiftPosition seat, string leaving)
			{
				var onDutyFit = unseated.Where(p => !String.Equals(p.UserId, leaving, StringComparison.OrdinalIgnoreCase))
					.Select(p => (Person: p, Fit: Fit(seat, p, false))).Where(x => x.Fit != null)
					.OrderBy(x => x.Fit.Value.Route.Depth).ThenBy(x => x.Fit.Value.Route.Acting).ThenBy(x => x.Person.UserId, StringComparer.Ordinal).FirstOrDefault();
				if (onDutyFit.Person != null)
					return (onDutyFit.Person.UserId, true);
				var offDutyFit = Ranked(seat, leaving).FirstOrDefault();
				return offDutyFit.Person != null ? (offDutyFit.Person.UserId, false) : ((string, bool)?)null;
			}

			IEnumerable<(SeatCandidate Person, Route Route, SeatQualification State)> Ranked(ShiftPosition seat, string except) =>
				away.Where(p => !String.Equals(p.UserId, except, StringComparison.OrdinalIgnoreCase))
					.Select(p => (Person: p, Fit: Fit(seat, p, true))).Where(x => x.Fit != null)
					.OrderByDescending(x => standBySet.Contains(x.Person.UserId))
					.ThenByDescending(x => seat.DepartmentGroupId.HasValue && x.Person.GroupId == seat.DepartmentGroupId)
					.ThenBy(x => x.Fit.Value.Route.Acting).ThenBy(x => x.Fit.Value.Route.Depth)
					.ThenBy(x => x.Fit.Value.State).ThenBy(x => x.Person.UserId, StringComparer.Ordinal)
					.Select(x => (x.Person, x.Fit.Value.Route, x.Fit.Value.State));

			foreach (var fill in list.Where(f => f.Active && f.Shortfall > 0))
			{
				var position = fill.Position;
				var moveUps = new List<(SeatSuggestion Suggestion, int Depth)>();
				foreach (var other in list.Where(f => !ReferenceEquals(f, fill) && f.Active))
				{
					foreach (var seat in other.Seats)
					{
						if (!byId.TryGetValue(seat.UserId, out var person))
							continue;
						var fit = Fit(position, person, false);
						if (fit == null)
							continue;
						var backfill = BackfillFor(other.Position, person.UserId);
						moveUps.Add((new SeatSuggestion
						{
							ShiftPositionId = position.ShiftPositionId,
							Kind = SeatSuggestionKinds.MoveUp,
							UserId = person.UserId,
							ViaRoleId = position.RequiredRoleId.HasValue ? fit.Value.Route.ViaRoleId : (int?)null,
							Acting = fit.Value.Route.Acting,
							PayCode = fit.Value.Route.Acting ? fit.Value.Route.PayCode : null,
							QualificationWarning = fit.Value.State != SeatQualification.Qualified,
							FromShiftPositionId = other.Position.ShiftPositionId,
							FromOptionalSeat = !other.Position.IsRequired,
							BackfillUserId = backfill?.UserId,
							BackfillOnDuty = backfill?.OnDuty ?? false
						}, fit.Value.Route.Depth));
					}
				}

				// A move-up worth making first: from an optional seat, or with an on-duty backfill; then any backfill; then not acting.
				foreach (var (suggestion, _) in moveUps
					         .OrderByDescending(m => m.Suggestion.FromOptionalSeat || m.Suggestion.BackfillOnDuty)
					         .ThenByDescending(m => m.Suggestion.BackfillUserId != null)
					         .ThenBy(m => m.Suggestion.Acting).ThenBy(m => m.Depth).ThenBy(m => m.Suggestion.QualificationWarning)
					         .ThenBy(m => m.Suggestion.UserId, StringComparer.Ordinal).Take(perSeat))
					fill.Suggestions.Add(suggestion);

				foreach (var (person, route, state) in Ranked(position, null).Take(perSeat))
				{
					fill.Suggestions.Add(new SeatSuggestion
					{
						ShiftPositionId = position.ShiftPositionId,
						Kind = SeatSuggestionKinds.Backfill,
						UserId = person.UserId,
						ViaRoleId = position.RequiredRoleId.HasValue ? route.ViaRoleId : (int?)null,
						Acting = route.Acting,
						PayCode = route.Acting ? route.PayCode : null,
						QualificationWarning = state != SeatQualification.Qualified,
						StandBy = standBySet.Contains(person.UserId)
					});
				}

				result.AddRange(fill.Suggestions);
			}

			return result;
		}

		/// <summary>
		/// Members who could sit in <paramref name="position"/> through their roles and the coverage hierarchy, ignoring the seat's group, in
		/// route order (direct holders, then non-acting, then shortest chain). Pure; qualification is not read. Used to choose whose
		/// certifications to read before <see cref="Suggest"/>.
		/// </summary>
		public static List<string> Eligible(ShiftPosition position, IEnumerable<SeatCandidate> people, IEnumerable<PersonnelRoleCoverage> coverages)
		{
			if (position == null)
				return new List<string>();
			var routesTo = Routes(coverages);
			return (people ?? Enumerable.Empty<SeatCandidate>()).Where(c => c != null && !String.IsNullOrWhiteSpace(c.UserId))
				.Select(c => (Person: c, Route: RouteFor(position, c, routesTo, true))).Where(x => x.Route != null)
				.OrderBy(x => x.Route.Depth).ThenBy(x => x.Route.Acting).ThenBy(x => x.Person.UserId, StringComparer.Ordinal)
				.Select(x => x.Person.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>The role a member would sit in the seat through (the seat's role or the best covering role); null when they cannot.</summary>
		public static int? ViaRole(ShiftPosition position, SeatCandidate person, IEnumerable<PersonnelRoleCoverage> coverages) =>
			position == null || person == null ? null : RouteFor(position, person, Routes(coverages), true)?.ViaRoleId;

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

		/// <summary>The member's best route into the seat; a seat of a group takes only members of that group unless <paramref name="anyGroup"/>.</summary>
		private static Route RouteFor(ShiftPosition position, SeatCandidate person, Dictionary<int, List<Route>> routesTo, bool anyGroup)
		{
			if (!anyGroup && position.DepartmentGroupId.HasValue && person.GroupId != position.DepartmentGroupId)
				return null;
			return BestRoute(position.RequiredRoleId, person.RoleIds, routesTo);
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
