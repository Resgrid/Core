using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Helpers;

namespace Resgrid.Model.Roster
{
	/// <summary>Department membership state the resolver applies (SF-02): deleted, disabled and import-dormant members are off every roster.</summary>
	public sealed class RosterMembers
	{
		private readonly Dictionary<string, DepartmentMember> _members;

		public RosterMembers(IEnumerable<DepartmentMember> members)
		{
			_members = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in members ?? Enumerable.Empty<DepartmentMember>())
			{
				if (member == null || string.IsNullOrWhiteSpace(member.UserId))
					continue;

				// A member who rejoined has a current row beside the deleted one: the current row decides.
				if (!_members.TryGetValue(member.UserId, out var existing) || (existing.IsDeleted && !member.IsDeleted))
					_members[member.UserId] = member;
			}
		}

		/// <summary>
		/// False only for a member the department knows and who is deleted, disabled or import-dormant. A user with no membership row is kept
		/// (the roster never drops someone on missing evidence).
		/// </summary>
		public bool IsCurrent(string userId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return false;

			return !_members.TryGetValue(userId, out var member) || DepartmentMemberStateHelper.IsCurrentMember(member, member.DepartmentId);
		}

		public bool IsHidden(string userId) =>
			!string.IsNullOrWhiteSpace(userId) && _members.TryGetValue(userId, out var member) && member.IsHidden.GetValueOrDefault();
	}

	/// <summary>
	/// The one roster truth (shifts plan §4.1 principle 1, §4.3), pure: turns loaded shift days, sign-ups, trades, leave, static-shift crews
	/// and Dispatcher Desk rows into <see cref="ShiftDaySchedule"/>s (for day views and needs) and <see cref="RosterSegment"/>s (for every
	/// "who is on" question). <c>IRosterService</c> loads the data date-bounded and calls this; nothing here does I/O.
	/// </summary>
	public static class RosterResolver
	{
		/// <summary>
		/// One shift day: the resolved roster (<see cref="ShiftRosterBuilder.Build"/>), with deleted and disabled members removed and hidden
		/// ones flagged (SF-02), off-duty leave marked as <see cref="MarkOnLeave"/> describes (D45), the day's
		/// instants, whether it runs at <paramref name="nowUtc"/>, and the open needs.
		/// </summary>
		public static ShiftDaySchedule BuildDay(Shift shift, ShiftDay day, IEnumerable<ShiftSignup> signups, IEnumerable<ShiftSignupTrade> trades,
			IDictionary<string, List<PersonnelRole>> rolesByUser, IReadOnlyCollection<MemberLeavePeriod> leave, Department department, DateTime? nowUtc,
			RosterMembers members)
		{
			if (shift == null)
				throw new ArgumentNullException(nameof(shift));
			if (day == null)
				throw new ArgumentNullException(nameof(day));

			day.Shift = shift;
			shift.Department = shift.Department ?? department;

			var date = day.Day.Date;
			var daySignups = (signups ?? Enumerable.Empty<ShiftSignup>()).Where(x => x != null && x.ShiftId == shift.ShiftId && x.ShiftDay.Date == date).ToList();
			var signupIds = new HashSet<int>(daySignups.Select(x => x.ShiftSignupId));
			var dayTrades = (trades ?? Enumerable.Empty<ShiftSignupTrade>()).Where(x => x != null &&
				((x.SourceShiftSignupId.HasValue && signupIds.Contains(x.SourceShiftSignupId.Value)) ||
				 (x.TargetShiftSignupId.HasValue && signupIds.Contains(x.TargetShiftSignupId.Value)))).ToList();

			var roster = ShiftRosterBuilder.Build(shift, date, daySignups, dayTrades);
			ApplyMembers(roster, members);

			var (startUtc, endUtc) = ShiftTimes.UtcWindow(day, shift, department);
			var isActive = nowUtc.HasValue && startUtc <= nowUtc.Value && nowUtc.Value < endUtc;
			MarkOnLeave(roster, leave, startUtc, endUtc, nowUtc);

			return new ShiftDaySchedule
			{
				Day = day,
				Shift = shift,
				Signups = daySignups,
				Trades = dayTrades,
				Roster = roster,
				Needs = ShiftRosterBuilder.CalculateNeeds(shift, roster, rolesByUser),
				IsActive = isActive,
				StartsOnUtc = startUtc,
				EndsOnUtc = endUtc
			};
		}

		/// <summary>Removes deleted, disabled and import-dormant members from a roster and flags hidden ones (SF-02). No-op without member data.</summary>
		public static void ApplyMembers(List<ShiftDayRosterEntry> roster, RosterMembers members)
		{
			if (roster == null || members == null)
				return;

			roster.RemoveAll(x => x == null || !members.IsCurrent(x.UserId));
			foreach (var entry in roster)
				entry.IsHiddenMember = members.IsHidden(entry.UserId);
		}

		/// <summary>
		/// Marks entries whose member is on off-duty leave (approved time off or a leave of absence, D45): still listed as "Off", not on
		/// duty, not filling needs. The rule is <see cref="MemberLeaveRules.IsOffDutyForWindow"/> (shared with the dispatcher desk): a day
		/// not started at <paramref name="nowUtc"/> when leave covers any part of it, a running day at its start or now, an ended day at its start.
		/// </summary>
		public static void MarkOnLeave(List<ShiftDayRosterEntry> roster, IReadOnlyCollection<MemberLeavePeriod> leave, DateTime startUtc, DateTime endUtc, DateTime? nowUtc)
		{
			if (roster == null || roster.Count == 0 || leave == null || leave.Count == 0)
				return;

			var offDuty = MemberLeaveRules.OffDutyPeriods(leave).ToList();
			foreach (var entry in roster.Where(x => x != null && !string.IsNullOrWhiteSpace(x.UserId)))
				entry.OnLeave = MemberLeaveRules.IsOffDutyForWindow(offDuty, entry.UserId,
					entry.AssignedStartsOnUtc ?? startUtc, entry.AssignedEndsOnUtc ?? endUtc, nowUtc);
		}

		/// <summary>The day's roster as segments, using each assignment's accepted window when it has one.</summary>
		public static List<RosterSegment> SegmentsOf(ShiftDaySchedule schedule, int departmentId)
		{
			var segments = new List<RosterSegment>();
			if (schedule?.Day == null || schedule.Shift == null)
				return segments;

			foreach (var entry in (schedule.Roster ?? new List<ShiftDayRosterEntry>()).Where(x => x != null && !string.IsNullOrWhiteSpace(x.UserId)))
			{
				segments.Add(new RosterSegment
				{
					DepartmentId = departmentId,
					UserId = entry.UserId,
					ShiftId = schedule.Shift.ShiftId,
					ShiftDayId = schedule.Day.ShiftDayId,
					ShiftName = schedule.Shift.Name,
					GroupId = entry.DepartmentGroupId,
					StartsOnUtc = DateTime.SpecifyKind(entry.AssignedStartsOnUtc ?? schedule.StartsOnUtc, DateTimeKind.Utc),
					EndsOnUtc = DateTime.SpecifyKind(entry.AssignedEndsOnUtc ?? schedule.EndsOnUtc, DateTimeKind.Utc),
					Source = (RosterSegmentSources)(int)entry.Source,
					State = entry.ApprovalPending ? RosterSegmentStates.Pending : RosterSegmentStates.Confirmed,
					ShiftSignupId = entry.ShiftSignupId,
					TradeId = entry.ShiftSignupTradeId,
					TradedFromUserId = entry.TradedFromUserId,
					OnLeave = entry.OnLeave,
					IsHiddenMember = entry.IsHiddenMember,
					CertificationWarnings = entry.CertificationWarnings ?? new List<RosterCertificationWarning>(),
					Conflicts = entry.Conflicts ?? new List<RosterConflict>()
				});
			}

			return segments;
		}

		/// <summary>
		/// Static (unit) shift crews (D6) as segments: each day's crew from <c>IShiftStaffingService</c> (approved fills, else the units' current
		/// seats, with workshift trades applied), the day's local window converted to UTC, member state and leave applied
		/// (<see cref="MemberLeaveRules.IsOffDutyForWindow"/>, as for shift days).
		/// </summary>
		public static List<RosterSegment> StaticSegments(IEnumerable<ShiftDayStaffing> staffing, Department department, RosterMembers members,
			IReadOnlyCollection<MemberLeavePeriod> leave, DateTime? nowUtc)
		{
			var segments = new List<RosterSegment>();

			foreach (var day in (staffing ?? Enumerable.Empty<ShiftDayStaffing>()).Where(x => x != null && x.ShiftType == StaffedShiftTypes.Workshift))
			{
				var startUtc = ToUtc(day.Start, department);
				var endUtc = ToUtc(day.End, department);
				if (endUtc <= startUtc)
					continue;

				foreach (var person in (day.Personnel ?? new List<ShiftDayStaffingPerson>())
					         .Where(x => x != null && !string.IsNullOrWhiteSpace(x.UserId))
					         .GroupBy(x => (x.UserId.ToUpperInvariant(), x.UnitId)).Select(g => g.First()))
				{
					if (members != null && !members.IsCurrent(person.UserId))
						continue;

					segments.Add(new RosterSegment
					{
						DepartmentId = department?.DepartmentId ?? 0,
						UserId = person.UserId,
						WorkshiftId = day.WorkshiftId,
						WorkshiftDayId = day.WorkshiftDayId,
						ShiftName = day.Name,
						GroupId = person.DepartmentGroupId,
						UnitId = person.UnitId,
						StartsOnUtc = startUtc,
						EndsOnUtc = endUtc,
						Source = RosterSegmentSources.Static,
						State = RosterSegmentStates.Confirmed,
						TradeId = person.ShiftSignupTradeId,
						TradedFromUserId = person.TradedFromUserId,
						IsHiddenMember = members != null && members.IsHidden(person.UserId),
						// The shift roster's and dispatcher desk's rule (an upcoming day is off when leave covers any part of it).
						OnLeave = leave != null && leave.Count > 0 && MemberLeaveRules.IsOffDutyForWindow(leave, person.UserId, startUtc, endUtc, nowUtc)
					});
				}
			}

			return segments;
		}

		/// <summary>Dispatcher Desk rows (D7) as segments: windows are already UTC and already carry pending and leave.</summary>
		public static List<RosterSegment> DispatcherSegments(IEnumerable<DispatcherDutyWindow> windows, int departmentId, RosterMembers members)
		{
			var segments = new List<RosterSegment>();

			foreach (var window in (windows ?? Enumerable.Empty<DispatcherDutyWindow>()).Where(x => x != null && !string.IsNullOrWhiteSpace(x.UserId)))
			{
				if (members != null && !members.IsCurrent(window.UserId))
					continue;

				segments.Add(new RosterSegment
				{
					DepartmentId = departmentId,
					UserId = window.UserId,
					ShiftId = window.ShiftId,
					ShiftDayId = window.ShiftDayId,
					ShiftName = window.ShiftName,
					StartsOnUtc = window.StartUtc,
					EndsOnUtc = window.EndUtc,
					Source = RosterSegmentSources.Dispatcher,
					State = window.IsPending ? RosterSegmentStates.Pending : RosterSegmentStates.Confirmed,
					OnLeave = window.OnLeave,
					IsHiddenMember = members != null && members.IsHidden(window.UserId)
				});
			}

			return segments;
		}

		/// <summary>
		/// Whether a segment counts for "who is on duty" in dispatch (paging, recommendations, nearest unit, dispatch status): shift-day sources
		/// always, static crews when the department chose it (D6), and later SM4/SM5 sources. Dispatcher Desk rows are listed on duty but never
		/// paged as station crews.
		/// </summary>
		public static bool CountsForDispatch(RosterSegment segment, ShiftRosterPolicy policy)
		{
			if (segment == null || !segment.IsOnDuty)
				return false;

			switch (segment.Source)
			{
				case RosterSegmentSources.Dispatcher:
					return false;
				case RosterSegmentSources.Static:
					return (policy ?? new ShiftRosterPolicy()).StaticCrewsOnDuty;
				// SM4 segment adjustments (SF-35) are shift-day work: a holdover or early relief is on duty for its window, a partial for its part.
				case RosterSegmentSources.Holdover:
				case RosterSegmentSources.EarlyRelief:
				case RosterSegmentSources.Partial:
					return true;
				default:
					return true;
			}
		}

		/// <summary>
		/// Applies a shift day's supervisor-recorded segment adjustments (SF-35, VS40) to resolved segments, pure. A Partial narrows the
		/// member's shift-day segment for that day (the slot of the adjustment's group when it names one) to the adjustment's window and marks
		/// it <see cref="RosterSegmentSources.Partial"/>; a Holdover or EarlyRelief adds a segment for its window with that source, copied from
		/// the member's segment for the day (same shift day, group, position, role and state), or built from the adjustment when the day's
		/// segment is not in the list (a day outside the read). A partial whose member is not on the day changes nothing. Deleted adjustments
		/// are ignored. Returns <paramref name="segments"/> (changed in place).
		/// </summary>
		public static List<RosterSegment> ApplyAdjustments(List<RosterSegment> segments, IEnumerable<ShiftSegmentAdjustment> adjustments)
		{
			segments = segments ?? new List<RosterSegment>();

			foreach (var adjustment in (adjustments ?? Enumerable.Empty<ShiftSegmentAdjustment>())
				         .Where(a => a != null && !a.IsDeleted && !string.IsNullOrWhiteSpace(a.UserId) && a.EndsOnUtc > a.StartsOnUtc)
				         .OrderBy(a => a.ShiftDayId).ThenBy(a => a.ShiftSegmentAdjustmentId))
			{
				var startUtc = DateTime.SpecifyKind(adjustment.StartsOnUtc, DateTimeKind.Utc);
				var endUtc = DateTime.SpecifyKind(adjustment.EndsOnUtc, DateTimeKind.Utc);
				var daySegments = segments.Where(s => s != null && s.ShiftDayId == adjustment.ShiftDayId &&
				                                      string.Equals(s.UserId, adjustment.UserId, StringComparison.OrdinalIgnoreCase) &&
				                                      (s.IsShiftDaySource || s.Source == RosterSegmentSources.Partial)).ToList();
				var own = (adjustment.DepartmentGroupId.HasValue ? daySegments.FirstOrDefault(s => s.GroupId == adjustment.DepartmentGroupId) : null)
				          ?? daySegments.FirstOrDefault();

				switch ((ShiftSegmentAdjustmentKinds)adjustment.Kind)
				{
					case ShiftSegmentAdjustmentKinds.Partial:
						if (own == null)
							break;
						own.StartsOnUtc = own.StartsOnUtc > startUtc ? own.StartsOnUtc : startUtc;
						own.EndsOnUtc = own.EndsOnUtc < endUtc ? own.EndsOnUtc : endUtc;
						if (own.EndsOnUtc <= own.StartsOnUtc)
							segments.Remove(own);
						else
							own.Source = RosterSegmentSources.Partial;
						break;

					case ShiftSegmentAdjustmentKinds.Holdover:
					case ShiftSegmentAdjustmentKinds.EarlyRelief:
						var source = adjustment.Kind == (int)ShiftSegmentAdjustmentKinds.Holdover ? RosterSegmentSources.Holdover : RosterSegmentSources.EarlyRelief;
						segments.Add(new RosterSegment
						{
							DepartmentId = own?.DepartmentId ?? adjustment.DepartmentId,
							UserId = own?.UserId ?? adjustment.UserId,
							ShiftId = own?.ShiftId ?? adjustment.ShiftId,
							ShiftDayId = adjustment.ShiftDayId,
							ShiftName = own?.ShiftName,
							GroupId = adjustment.DepartmentGroupId ?? own?.GroupId,
							PositionId = own?.PositionId,
							RoleId = own?.RoleId,
							StartsOnUtc = startUtc,
							EndsOnUtc = endUtc,
							Source = source,
							State = own?.State ?? RosterSegmentStates.Confirmed,
							ShiftSignupId = own?.ShiftSignupId,
							TradeId = own?.TradeId,
							TradedFromUserId = own?.TradedFromUserId,
							OnLeave = own?.OnLeave ?? false,
							IsHiddenMember = own?.IsHiddenMember ?? false
						});
						break;
				}
			}

			return segments;
		}

		/// <summary>
		/// On-duty members per group from segments that count for dispatch at an instant (the rule of <see cref="ShiftRosterGroups.Select"/>):
		/// a segment for the group, or a segment with no group whose member belongs to the group.
		/// </summary>
		public static List<string> OnDutyForGroup(int groupId, IEnumerable<RosterSegment> onDuty, IEnumerable<string> groupMembers)
		{
			var entries = (onDuty ?? Enumerable.Empty<RosterSegment>()).Where(x => x != null).ToList();
			var people = new HashSet<string>(entries.Where(x => x.GroupId == groupId).Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);
			var members = new HashSet<string>(groupMembers ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

			foreach (var entry in entries.Where(x => !x.GroupId.HasValue && members.Contains(x.UserId)))
				people.Add(entry.UserId);

			return people.ToList();
		}

		/// <summary>
		/// Overlap detection (SF-22, warn only): for each member, a segment overlapping another of their segments from a different shift day,
		/// static day or desk row, or one of the external items (deployments, calendar items, class sessions), gets a conflict.
		/// </summary>
		public static void DetectConflicts(IList<RosterSegment> segments, IEnumerable<(string UserId, RosterConflict Item)> external)
		{
			if (segments == null || segments.Count == 0)
				return;

			var byUser = segments.Where(x => x != null && !string.IsNullOrWhiteSpace(x.UserId) && x.State == RosterSegmentStates.Confirmed)
				.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.OrderBy(x => x.StartsOnUtc).ToList(), StringComparer.OrdinalIgnoreCase);

			foreach (var list in byUser.Values)
			{
				for (var i = 0; i < list.Count; i++)
				{
					for (var j = i + 1; j < list.Count && list[j].StartsOnUtc < list[i].EndsOnUtc; j++)
					{
						if (SameSlot(list[i], list[j]))
							continue;

						Add(list[i], SegmentConflict(list[j]));
						Add(list[j], SegmentConflict(list[i]));
					}
				}
			}

			foreach (var (userId, item) in external ?? Enumerable.Empty<(string, RosterConflict)>())
			{
				if (item == null || string.IsNullOrWhiteSpace(userId) || !byUser.TryGetValue(userId, out var list))
					continue;

				foreach (var segment in list.Where(x => x.Overlaps(item.StartsOnUtc, item.EndsOnUtc)))
					Add(segment, item);
			}
		}

		/// <summary>Copies a day's segment conflicts back onto its roster entries (same member and group) for day views.</summary>
		public static void CopyConflicts(ShiftDaySchedule schedule, IEnumerable<RosterSegment> segments)
		{
			if (schedule?.Roster == null || schedule.Day == null)
				return;

			foreach (var segment in (segments ?? Enumerable.Empty<RosterSegment>()).Where(x => x != null && x.ShiftDayId == schedule.Day.ShiftDayId &&
				         (x.IsShiftDaySource || x.Source == RosterSegmentSources.Partial) && x.Conflicts.Count > 0))
			{
				var entry = schedule.Roster.FirstOrDefault(x => string.Equals(x.UserId, segment.UserId, StringComparison.OrdinalIgnoreCase) && x.DepartmentGroupId == segment.GroupId);
				if (entry != null)
					entry.Conflicts = segment.Conflicts;
			}
		}

		private static bool SameSlot(RosterSegment a, RosterSegment b)
		{
			if (a.ShiftDayId.HasValue && a.ShiftDayId == b.ShiftDayId)
				return true;
			if (!string.IsNullOrWhiteSpace(a.WorkshiftDayId) && string.Equals(a.WorkshiftDayId, b.WorkshiftDayId, StringComparison.OrdinalIgnoreCase))
				return true;
			return false;
		}

		private static RosterConflict SegmentConflict(RosterSegment other) => new RosterConflict
		{
			Kind = RosterConflictKinds.Segment,
			SubjectId = other.ShiftDayId?.ToString() ?? other.WorkshiftDayId,
			Label = other.ShiftName,
			StartsOnUtc = other.StartsOnUtc,
			EndsOnUtc = other.EndsOnUtc
		};

		private static void Add(RosterSegment segment, RosterConflict conflict)
		{
			if (segment.Conflicts.Any(x => x.Kind == conflict.Kind && string.Equals(x.SubjectId, conflict.SubjectId, StringComparison.OrdinalIgnoreCase)))
				return;

			segment.Conflicts.Add(conflict);
		}

		private static DateTime ToUtc(DateTime local, Department department) =>
			DateTime.SpecifyKind(DateTime.SpecifyKind(local, DateTimeKind.Unspecified).DepartmentLocalToUtc(department), DateTimeKind.Utc);
	}
}
