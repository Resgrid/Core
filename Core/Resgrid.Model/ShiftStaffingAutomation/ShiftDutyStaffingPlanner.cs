using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model
{
	/// <summary>
	/// One member on duty for one stretch of time: today a rostered (approved, not pending) entry on a shift day. SM1's roster
	/// segments map onto the same shape, so they replace the input without touching the planner (shifts plan §13.6).
	/// </summary>
	public sealed class DutyWindow
	{
		public int SourceKind { get; set; } = (int)DutyWindowSourceKinds.ShiftDay;

		public int SourceId { get; set; }

		/// <summary>The text source id: a static shift day's WorkshiftDayId (<see cref="DutyWindowSourceKinds.StaticShiftDay"/>), else empty.</summary>
		public string SourceKey { get; set; } = String.Empty;

		/// <summary>The shift; 0 for a static shift day.</summary>
		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public string UserId { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public string Key => ShiftDutyStaffingPlanner.KeyOf(SourceKind, SourceId, SourceKey, UserId, StartsOnUtc);
	}

	/// <summary>What the planner knows about one member when a pass runs.</summary>
	public sealed class DutyStaffingMember
	{
		public string UserId { get; set; }

		/// <summary>Not deleted, disabled or hidden (the inactive-member automation policy).</summary>
		public bool IsActive { get; set; }

		/// <summary>The member's latest staffing row; null when they have none.</summary>
		public int? StaffingRowId { get; set; }

		/// <summary>The latest staffing value (a built-in level or a custom option id).</summary>
		public int? Staffing { get; set; }

		/// <summary>The latest staffing's meaning (<see cref="StaffingBaseTypes"/>).</summary>
		public int StaffingMeaning { get; set; } = (int)StaffingBaseTypes.None;

		public DateTime? StaffingOnUtc { get; set; }

		/// <summary>True when shift-driven staffing wrote the latest staffing row.</summary>
		public bool StaffingWrittenByAutomation { get; set; }

		/// <summary>The latest staffing row's note: the automation's own writes carry <see cref="ShiftDutyStaffingPlanner.AutomationNote"/>.</summary>
		public string StaffingNote { get; set; }

		/// <summary>The latest personnel status's meaning (<see cref="ActionBaseTypes"/>); null when none.</summary>
		public int? StatusMeaning { get; set; }

		public DateTime? StatusOnUtc { get; set; }

		/// <summary>The member's off-duty leave (leave of absence or approved time off) around the pass; empty when none.</summary>
		public IReadOnlyList<DutyLeave> Leaves { get; set; } = Array.Empty<DutyLeave>();

		/// <summary>The off-duty leave covering <paramref name="utc"/> (start inclusive, end exclusive); null when none.</summary>
		public DutyLeave LeaveAt(DateTime utc) =>
			(Leaves ?? Array.Empty<DutyLeave>()).Where(x => x != null && x.StartsOnUtc <= utc && x.EndsOnUtc > utc).OrderBy(x => x.StartsOnUtc).FirstOrDefault();

		public bool IsOnLeaveAt(DateTime utc) => LeaveAt(utc) != null;
	}

	/// <summary>One stretch of off-duty leave (a <see cref="MemberLeavePeriod"/> with OffDuty set).</summary>
	public sealed class DutyLeave
	{
		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }
	}

	public enum DutyStaffingActionKinds
	{
		/// <summary>Decide a window's start: insert its row (or finish a pending one), writing staffing when the outcome is Applied.</summary>
		Start,

		/// <summary>Decide a window's end, writing staffing when the outcome is Applied.</summary>
		End,

		/// <summary>The end waits for the member to come off a call: record when the wait began.</summary>
		Defer,

		/// <summary>Close an open window without writing staffing (the automation was switched off or the shift taken out of it).</summary>
		Close,

		/// <summary>Keep an open window's end current (the shift's end time was edited) and clear a removal seen earlier.</summary>
		Refresh,

		/// <summary>The roster stopped listing the member while the window was running: confirmed, and ended, on a later pass.</summary>
		MarkRemoved
	}

	public sealed class DutyStaffingAction
	{
		public DutyStaffingActionKinds Kind { get; set; }

		/// <summary>The window being started (Start only).</summary>
		public DutyWindow Window { get; set; }

		/// <summary>The existing row (every kind but a first Start).</summary>
		public ShiftDutyStaffingChange Row { get; set; }

		public ShiftDutyStaffingOutcomes Outcome { get; set; }

		/// <summary>The staffing to write when <see cref="Outcome"/> is Applied.</summary>
		public int? TargetStaffing { get; set; }

		public DateTime DueUtc { get; set; }

		/// <summary>Refresh: the window's current end.</summary>
		public DateTime? WindowEndsOnUtc { get; set; }

		/// <summary>
		/// An Applied start or end a stopped pass already wrote (the staffing row is in place, its link is not): the row records this
		/// staffing row instead of writing another one.
		/// </summary>
		public int? LinkedStaffingRowId { get; set; }

		/// <summary>When the linked staffing row was written.</summary>
		public DateTime? LinkedStaffingOnUtc { get; set; }

		public bool WritesStaffing => (Kind == DutyStaffingActionKinds.Start || Kind == DutyStaffingActionKinds.End) && Outcome == ShiftDutyStaffingOutcomes.Applied
			&& !LinkedStaffingRowId.HasValue;

		public string UserId => Window?.UserId ?? Row?.UserId;
	}

	public sealed class DutyStaffingPlanInput
	{
		public DateTime UtcNow { get; set; }

		public ShiftStaffingAutomationConfig Config { get; set; }

		/// <summary>The department's own staffing for the start target; null when the target matches none of its levels.</summary>
		public int? StartStaffing { get; set; }

		/// <summary>The department's own staffing for the end target; null when the target matches none of its levels.</summary>
		public int? EndStaffing { get; set; }

		/// <summary>
		/// Every on-duty window running at UtcNow or starting by UtcNow + <see cref="ShiftDutyStaffingPlanner.LookAhead"/>, from every
		/// shift (not only the covered ones: a member on another shift is still on duty when one ends).
		/// </summary>
		public IReadOnlyList<DutyWindow> Windows { get; set; } = Array.Empty<DutyWindow>();

		/// <summary>The department's open rows plus the rows of the windows above.</summary>
		public IReadOnlyList<ShiftDutyStaffingChange> Rows { get; set; } = Array.Empty<ShiftDutyStaffingChange>();

		/// <summary>The members of the windows and rows, by user id (case-insensitive).</summary>
		public IReadOnlyDictionary<string, DutyStaffingMember> Members { get; set; } = new Dictionary<string, DutyStaffingMember>(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Shift-driven staffing's rules (shifts plan §13.3), with no I/O: given the time, the department's choices, the running duty
	/// windows, the rows already written and each member's latest staffing and status, the starts and ends due now and what each one
	/// does. Ends are decided before starts, and every staffing the plan writes is fed back into the member it changes, so two
	/// windows of one member decided in the same pass see each other's change.
	/// Off-duty leave (D45): a window that starts while the member is on leave is skipped (OnLeave, start and end), never keeps another
	/// window "still on duty", and leave that begins while a window runs cuts the window: it ends at the leave's start.
	/// </summary>
	public static class ShiftDutyStaffingPlanner
	{
		/// <summary>A gap shorter than this between two of a member's shifts never sets them off duty in between.</summary>
		public const int BackToBackGapMinutes = 30;

		/// <summary>Passes that may fail to change a window's staffing before it is given up as Failed.</summary>
		public const int MaxAttempts = 5;

		/// <summary>A claim older than this was left by a pass that stopped part-way; the next pass decides the window again.</summary>
		public static readonly TimeSpan PendingRetryAfter = TimeSpan.FromMinutes(4);

		/// <summary>A running window the roster stopped listing ends only when a pass at least this much later still misses it.</summary>
		public static readonly TimeSpan RemovalConfirmAfter = TimeSpan.FromMinutes(4);

		/// <summary>Personnel status meanings that put a member on a call; the end waits for these when a holdover is set.</summary>
		public static readonly IReadOnlyCollection<int> OnCallMeanings = new HashSet<int>
		{
			(int)ActionBaseTypes.Responding, (int)ActionBaseTypes.OnScene, (int)ActionBaseTypes.MadeContact, (int)ActionBaseTypes.Investigating,
			(int)ActionBaseTypes.Dispatched, (int)ActionBaseTypes.Staging, (int)ActionBaseTypes.Enroute, (int)ActionBaseTypes.Transporting,
			(int)ActionBaseTypes.Delivering, (int)ActionBaseTypes.AtPatient, (int)ActionBaseTypes.AtHospital, (int)ActionBaseTypes.Searching,
			(int)ActionBaseTypes.Loading
		};

		/// <summary>The note every staffing row a start writes begins with (the writer's identity for <see cref="LinkUnrecordedWrite"/>).</summary>
		public const string StartNotePrefix = "Shift start: ";

		/// <summary>The note every staffing row an end writes begins with.</summary>
		public const string EndNotePrefix = "Shift end: ";

		/// <summary>The note the automation writes on the staffing row of a start or an end of <paramref name="shiftName"/>.</summary>
		public static string AutomationNote(DutyStaffingActionKinds kind, string shiftName) =>
			(kind == DutyStaffingActionKinds.End ? EndNotePrefix : StartNotePrefix) + shiftName;

		/// <summary>The note is one the automation writes for <paramref name="kind"/> (a start's or an end's); a person's own staffing never is.</summary>
		public static bool IsAutomationNote(DutyStaffingActionKinds kind, string note) =>
			note != null && note.StartsWith(kind == DutyStaffingActionKinds.End ? EndNotePrefix : StartNotePrefix, StringComparison.Ordinal);

		public static string KeyOf(int sourceKind, int sourceId, string userId, DateTime startsOnUtc) =>
			KeyOf(sourceKind, sourceId, null, userId, startsOnUtc);

		/// <summary>The window key: source kind, int id, text id (static shift days, SM1), member and window start.</summary>
		public static string KeyOf(int sourceKind, int sourceId, string sourceKey, string userId, DateTime startsOnUtc) =>
			String.IsNullOrEmpty(sourceKey)
				? $"{sourceKind}:{sourceId}:{(userId ?? String.Empty).ToUpperInvariant()}:{startsOnUtc.Ticks}"
				: $"{sourceKind}:{sourceId}:{sourceKey.ToUpperInvariant()}:{(userId ?? String.Empty).ToUpperInvariant()}:{startsOnUtc.Ticks}";

		public static string KeyOf(ShiftDutyStaffingChange row) => KeyOf(row.SourceKind, row.SourceId, row.SourceKey, row.UserId, row.WindowStartsOnUtc);

		/// <summary>How far ahead of now the windows must be loaded: the start lead or the back-to-back gap, whichever is longer.</summary>
		public static TimeSpan LookAhead(ShiftStaffingAutomationConfig config) =>
			TimeSpan.FromMinutes(Math.Max(config?.StartLeadMinutes ?? 0, BackToBackGapMinutes));

		public static List<DutyStaffingAction> Plan(DutyStaffingPlanInput input)
		{
			var actions = new List<DutyStaffingAction>();
			if (input?.Config == null)
				return actions;

			var config = input.Config;
			var now = input.UtcNow;
			var rows = (input.Rows ?? Array.Empty<ShiftDutyStaffingChange>()).Where(x => x != null).ToList();
			var openRows = rows.Where(x => x.IsOpen).ToList();

			// Off: every open window closes without a change (a member already set On Duty keeps it, as after any manual change).
			if (!config.Enabled)
			{
				foreach (var row in openRows)
					actions.Add(new DutyStaffingAction { Kind = DutyStaffingActionKinds.Close, Row = row, Outcome = ShiftDutyStaffingOutcomes.Disabled, DueUtc = now });
				return actions;
			}

			var lead = TimeSpan.FromMinutes(config.StartLeadMinutes);
			var lag = TimeSpan.FromMinutes(config.EndLagMinutes);
			var windows = (input.Windows ?? Array.Empty<DutyWindow>())
				.Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId) && x.EndsOnUtc > x.StartsOnUtc)
				.GroupBy(x => x.Key).Select(g => g.OrderByDescending(x => x.EndsOnUtc).First()).ToList();
			var windowsByKey = windows.ToDictionary(x => x.Key);
			var rowsByKey = rows.GroupBy(KeyOf).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.ShiftDutyStaffingChangeId).First());
			var members = new Dictionary<string, DutyStaffingMember>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in (input.Members ?? new Dictionary<string, DutyStaffingMember>()).Values.Where(x => x?.UserId != null))
				members[member.UserId] = Copy(member);

			DutyStaffingMember MemberOf(string userId) => userId != null && members.TryGetValue(userId, out var member) ? member : null;

			// The windows the member will actually work: a window that starts on leave keeps nobody on duty.
			var working = WorkingWindows(windows, input.Members);

			void Wrote(string userId, int staffing)
			{
				var member = MemberOf(userId);
				if (member == null)
					return;
				member.Staffing = staffing;
				member.StaffingWrittenByAutomation = true;
				member.StaffingOnUtc = now;
			}

			// Ends first, so a start decided in the same pass sees the end's change.
			foreach (var row in openRows)
			{
				if (!config.CoversWindow(row.SourceKind, row.ShiftId))
				{
					actions.Add(new DutyStaffingAction { Kind = DutyStaffingActionKinds.Close, Row = row, Outcome = ShiftDutyStaffingOutcomes.Disabled, DueUtc = now });
					continue;
				}

				// A start still being decided is the start loop's (below); its end comes once the start is settled.
				if (row.StartOutcome == (int)ShiftDutyStaffingOutcomes.Pending)
					continue;

				// A pass that claimed this end and is still working (or stopped moments ago) is left alone.
				if (row.EndOutcome == (int)ShiftDutyStaffingOutcomes.Pending && row.UpdatedOnUtc > now - PendingRetryAfter)
					continue;

				DateTime endDue;
				var key = KeyOf(row);
				var leaveNow = row.StartOutcome == (int)ShiftDutyStaffingOutcomes.OnLeave ? null : MemberOf(row.UserId)?.LeaveAt(now);
				if (leaveNow != null && row.WindowEndsOnUtc > now && leaveNow.StartsOnUtc < row.WindowEndsOnUtc)
				{
					// Leave began while the window runs (an injury on shift, an emergency): the window ends at the leave's start, no lag.
					endDue = leaveNow.StartsOnUtc > row.WindowStartsOnUtc ? leaveNow.StartsOnUtc : row.WindowStartsOnUtc;
				}
				else if (windowsByKey.TryGetValue(key, out var current))
				{
					if (current.EndsOnUtc != row.WindowEndsOnUtc || row.EndDueOnUtc.HasValue)
						actions.Add(new DutyStaffingAction { Kind = DutyStaffingActionKinds.Refresh, Row = row, WindowEndsOnUtc = current.EndsOnUtc, DueUtc = now });

					endDue = current.EndsOnUtc + lag;
					if (endDue > now)
						continue;
				}
				else if (row.WindowEndsOnUtc > now)
				{
					// Still running by the row, but the roster no longer lists the member (removed, day deleted, times edited). A pass
					// that found no windows at all proves nothing (a failed read looks the same), and a removal is only acted on when
					// a later pass still misses it.
					if (windows.Count == 0)
						continue;

					if (!row.EndDueOnUtc.HasValue)
					{
						actions.Add(new DutyStaffingAction { Kind = DutyStaffingActionKinds.MarkRemoved, Row = row, DueUtc = now });
						continue;
					}

					if (now - row.EndDueOnUtc.Value < RemovalConfirmAfter)
						continue;

					endDue = row.EndDueOnUtc.Value;
				}
				else
				{
					endDue = row.WindowEndsOnUtc + lag;
					if (endDue > now)
						continue;
				}

				var outcome = row.Attempts >= MaxAttempts
					? ShiftDutyStaffingOutcomes.Failed
					: DecideEnd(config, input.EndStaffing, MemberOf(row.UserId), row, endDue, now, working);

				if (outcome == ShiftDutyStaffingOutcomes.Deferred)
				{
					if (!row.DeferredSinceUtc.HasValue)
						actions.Add(new DutyStaffingAction { Kind = DutyStaffingActionKinds.Defer, Row = row, Outcome = outcome, DueUtc = endDue });
					continue;
				}

				var end = new DutyStaffingAction { Kind = DutyStaffingActionKinds.End, Row = row, Outcome = outcome, TargetStaffing = input.EndStaffing, DueUtc = endDue };
				// A pass that claimed this end may have written it and stopped before recording it.
				if (row.EndOutcome == (int)ShiftDutyStaffingOutcomes.Pending)
					LinkUnrecordedWrite(end, MemberOf(row.UserId));
				actions.Add(end);
				if (end.WritesStaffing)
					Wrote(row.UserId, input.EndStaffing.Value);
			}

			foreach (var window in windows.OrderBy(x => x.StartsOnUtc).ThenBy(x => x.SourceId))
			{
				if (!config.CoversWindow(window.SourceKind, window.ShiftId))
					continue;

				var due = window.StartsOnUtc - lead;
				if (due > now || window.EndsOnUtc <= now)
					continue;

				rowsByKey.TryGetValue(window.Key, out var row);
				if (row != null)
				{
					if (row.StartOutcome != (int)ShiftDutyStaffingOutcomes.Pending || row.UpdatedOnUtc > now - PendingRetryAfter)
						continue;
				}

				var outcome = row != null && row.Attempts >= MaxAttempts
					? ShiftDutyStaffingOutcomes.Failed
					: DecideStart(config, input.StartStaffing, MemberOf(window.UserId), due, window.StartsOnUtc);

				var start = new DutyStaffingAction { Kind = DutyStaffingActionKinds.Start, Window = window, Row = row, Outcome = outcome, TargetStaffing = input.StartStaffing, DueUtc = due };
				// A pass that claimed this start may have written it and stopped before recording it.
				if (row != null)
					LinkUnrecordedWrite(start, MemberOf(window.UserId));
				actions.Add(start);
				if (start.WritesStaffing)
					Wrote(window.UserId, input.StartStaffing.Value);
			}

			// A start left pending by a pass that stopped part-way, whose window is no longer listed, can never be decided: give it up so
			// its end can be settled.
			foreach (var row in openRows.Where(x => x.StartOutcome == (int)ShiftDutyStaffingOutcomes.Pending && config.CoversWindow(x.SourceKind, x.ShiftId)
				&& !windowsByKey.ContainsKey(KeyOf(x)) && x.UpdatedOnUtc <= now - PendingRetryAfter))
			{
				actions.Add(new DutyStaffingAction { Kind = DutyStaffingActionKinds.Start, Row = row, Outcome = ShiftDutyStaffingOutcomes.Failed, DueUtc = row.StartDueOnUtc,
					Window = new DutyWindow { SourceKind = row.SourceKind, SourceId = row.SourceId, SourceKey = row.SourceKey ?? String.Empty, ShiftId = row.ShiftId, UserId = row.UserId,
						StartsOnUtc = row.WindowStartsOnUtc, EndsOnUtc = row.WindowEndsOnUtc } });
			}

			return actions;
		}

		/// <summary>
		/// What a start due at <paramref name="due"/> does for <paramref name="member"/> (§13.3). Leave is checked at the window's own start
		/// (<paramref name="windowStartsOnUtc"/>, defaulting to the due moment), so a start lead never reaches back into the last day of leave.
		/// </summary>
		public static ShiftDutyStaffingOutcomes DecideStart(ShiftStaffingAutomationConfig config, int? target, DutyStaffingMember member, DateTime due,
			DateTime? windowStartsOnUtc = null)
		{
			if (member == null || !member.IsActive)
				return ShiftDutyStaffingOutcomes.Inactive;

			if (member.IsOnLeaveAt(windowStartsOnUtc ?? due))
				return ShiftDutyStaffingOutcomes.OnLeave;

			if (!target.HasValue)
				return ShiftDutyStaffingOutcomes.NoTarget;

			return Settle(config, target.Value, member, due);
		}

		/// <summary>What the end of <paramref name="row"/>'s window, due at <paramref name="due"/>, does for <paramref name="member"/> (§13.3).</summary>
		public static ShiftDutyStaffingOutcomes DecideEnd(ShiftStaffingAutomationConfig config, int? target, DutyStaffingMember member, ShiftDutyStaffingChange row,
			DateTime due, DateTime now, IEnumerable<DutyWindow> windows)
		{
			if (member == null || !member.IsActive)
				return ShiftDutyStaffingOutcomes.Inactive;

			// A window skipped for leave never set the member on duty, so its end sets nothing either.
			if (row.StartOutcome == (int)ShiftDutyStaffingOutcomes.OnLeave)
				return ShiftDutyStaffingOutcomes.OnLeave;

			if (IsStillOnDuty(config, row, due, windows))
				return ShiftDutyStaffingOutcomes.StillOnDuty;

			if (IsHeldOver(config, member, row, due, now))
				return ShiftDutyStaffingOutcomes.Deferred;

			if (!target.HasValue)
				return ShiftDutyStaffingOutcomes.NoTarget;

			return Settle(config, target.Value, member, due);
		}

		/// <summary>The windows the member will work: those that do not start while the member is on off-duty leave.</summary>
		public static List<DutyWindow> WorkingWindows(IEnumerable<DutyWindow> windows, IReadOnlyDictionary<string, DutyStaffingMember> members)
		{
			return (windows ?? Enumerable.Empty<DutyWindow>()).Where(w => w != null
				&& !(w.UserId != null && members != null && members.TryGetValue(w.UserId, out var member) && member != null && member.IsOnLeaveAt(w.StartsOnUtc)))
				.ToList();
		}

		/// <summary>
		/// The member is on, or within the back-to-back gap (or the start lead, if longer) of, another window covering
		/// <paramref name="due"/>: any shift, covered or not, because they are on duty either way. Pass <see cref="WorkingWindows"/>: a
		/// window that starts on leave keeps nobody on duty.
		/// </summary>
		public static bool IsStillOnDuty(ShiftStaffingAutomationConfig config, ShiftDutyStaffingChange row, DateTime due, IEnumerable<DutyWindow> windows)
		{
			var gap = LookAhead(config);
			var key = KeyOf(row);

			return (windows ?? Enumerable.Empty<DutyWindow>()).Any(w => w != null && w.Key != key
				&& String.Equals(w.UserId, row.UserId, StringComparison.OrdinalIgnoreCase)
				&& w.StartsOnUtc - gap <= due && w.EndsOnUtc > due);
		}

		/// <summary>
		/// A holdover is set, the member's latest status (set during this window) puts them on a call, and the holdover has not run out.
		/// </summary>
		public static bool IsHeldOver(ShiftStaffingAutomationConfig config, DutyStaffingMember member, ShiftDutyStaffingChange row, DateTime due, DateTime now)
		{
			if (config.HoldoverMaxMinutes <= 0 || member?.StatusMeaning == null || !member.StatusOnUtc.HasValue)
				return false;

			if (!OnCallMeanings.Contains(member.StatusMeaning.Value))
				return false;

			// A status left over from before the shift does not hold it.
			if (member.StatusOnUtc.Value < row.WindowStartsOnUtc - TimeSpan.FromMinutes(config.StartLeadMinutes))
				return false;

			return now < due + TimeSpan.FromMinutes(config.HoldoverMaxMinutes);
		}

		private static ShiftDutyStaffingOutcomes Settle(ShiftStaffingAutomationConfig config, int target, DutyStaffingMember member, DateTime due)
		{
			if (member.Staffing.HasValue && member.Staffing.Value == target)
				return ShiftDutyStaffingOutcomes.AlreadyAtTarget;

			// The member's own (or an admin's, or another automation's) staffing: a protected meaning stays, and a change made after
			// this one was due wins.
			if (member.Staffing.HasValue && !member.StaffingWrittenByAutomation)
			{
				if (config.ProtectedMeanings != null && config.ProtectedMeanings.Contains(member.StaffingMeaning))
					return ShiftDutyStaffingOutcomes.Protected;

				if (member.StaffingOnUtc.HasValue && member.StaffingOnUtc.Value > due)
					return ShiftDutyStaffingOutcomes.Superseded;
			}

			return ShiftDutyStaffingOutcomes.Applied;
		}

		/// <summary>
		/// A claimed start or end decided again (the pass that claimed it stopped): when the member's latest staffing is the target,
		/// written at or after the due moment, not linked to any window and carrying the automation's own note for this kind of change,
		/// it is the write that pass made before it could record it. The action records that staffing row (Applied) instead of settling as
		/// AlreadyAtTarget, so later decisions still know the automation wrote it. The note is the writer's identity: a supervisor (or the
		/// member) who sets the same staffing in that window wrote a row of their own, which is never adopted, so a protected choice of
		/// theirs is never later treated as the automation's and overwritten.
		/// </summary>
		private static void LinkUnrecordedWrite(DutyStaffingAction action, DutyStaffingMember member)
		{
			if (action.Outcome != ShiftDutyStaffingOutcomes.AlreadyAtTarget || member?.StaffingRowId == null || member.StaffingRowId.Value <= 0
				|| member.StaffingWrittenByAutomation || !member.StaffingOnUtc.HasValue || member.StaffingOnUtc.Value < action.DueUtc
				|| !action.TargetStaffing.HasValue || member.Staffing != action.TargetStaffing || !IsAutomationNote(action.Kind, member.StaffingNote))
				return;

			action.Outcome = ShiftDutyStaffingOutcomes.Applied;
			action.LinkedStaffingRowId = member.StaffingRowId;
			action.LinkedStaffingOnUtc = member.StaffingOnUtc;
			member.StaffingWrittenByAutomation = true;
		}

		private static DutyStaffingMember Copy(DutyStaffingMember member) => new DutyStaffingMember
		{
			UserId = member.UserId,
			IsActive = member.IsActive,
			StaffingRowId = member.StaffingRowId,
			Staffing = member.Staffing,
			StaffingMeaning = member.StaffingMeaning,
			StaffingOnUtc = member.StaffingOnUtc,
			StaffingWrittenByAutomation = member.StaffingWrittenByAutomation,
			StaffingNote = member.StaffingNote,
			StatusMeaning = member.StatusMeaning,
			StatusOnUtc = member.StatusOnUtc,
			Leaves = member.Leaves ?? Array.Empty<DutyLeave>()
		};
	}
}
