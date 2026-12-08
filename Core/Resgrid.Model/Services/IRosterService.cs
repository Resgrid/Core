using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Roster;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// The one roster read model (shifts plan §4.1 principle 1, §4.3, SM1). Loads date-bounded data and resolves it with
	/// <see cref="RosterResolver"/>: shift days (standing roster, sign-ups, supervisor assignments, trades) with deleted and disabled members
	/// removed and leave marked, static (unit) crews per the department's policy (D6) and Dispatcher Desk rows (D7). Every "who is on"
	/// question goes through here. A failed read throws <see cref="RosterUnavailableException"/> (SF-13).
	/// </summary>
	public interface IRosterService
	{
		/// <summary>The department's roster options (<see cref="DepartmentSettingTypes.ShiftRosterPolicy"/>).</summary>
		Task<ShiftRosterPolicy> GetPolicyAsync(int departmentId, bool bypassCache = false);

		/// <summary>Saves the roster options and moves every cached on-duty read to a new version.</summary>
		Task<ShiftRosterPolicy> SavePolicyAsync(int departmentId, ShiftRosterPolicy policy, CancellationToken cancellationToken = default);

		/// <summary>Shift days whose local date is in [fromLocalDate, toLocalDate], resolved.</summary>
		Task<List<ShiftDaySchedule>> GetSchedulesForLocalDatesAsync(int departmentId, DateTime fromLocalDate, DateTime toLocalDate, int? shiftId = null,
			RosterChecks checks = RosterChecks.None, CancellationToken cancellationToken = default);

		/// <summary>Shift days running at some moment of [fromUtc, toUtc) (a zero-length range means the instant fromUtc).</summary>
		Task<List<ShiftDaySchedule>> GetSchedulesOverlappingAsync(int departmentId, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);

		/// <summary>One shift day, resolved; null when the day or its shift is gone.</summary>
		Task<ShiftDaySchedule> GetScheduleForDayAsync(int shiftDayId, RosterChecks checks = RosterChecks.None, CancellationToken cancellationToken = default);

		/// <summary>One already-loaded shift day, resolved (the cross-department upcoming-day notifier).</summary>
		Task<ShiftDaySchedule> BuildScheduleAsync(Shift shift, ShiftDay day, CancellationToken cancellationToken = default);

		/// <summary>Everything running in [fromUtc, toUtc): shift days and segments from every requested source.</summary>
		Task<RosterWindow> ResolveAsync(int departmentId, DateTime fromUtc, DateTime toUtc, RosterResolveOptions options = null,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// The segments that count for dispatch at <paramref name="atUtc"/> (<see cref="RosterResolver.CountsForDispatch"/>): shift-day sources,
		/// and static crews when the department chose it. Cached per department in five-minute buckets near now; roster edits invalidate.
		/// </summary>
		Task<List<RosterSegment>> GetOnDutyAtAsync(int departmentId, DateTime atUtc, CancellationToken cancellationToken = default);

		/// <summary>On-duty members per department group at an instant (<see cref="RosterResolver.OnDutyForGroup"/>).</summary>
		Task<Dictionary<int, List<string>>> GetOnDutyUserIdsForGroupsAsync(int departmentId, IEnumerable<int> departmentGroupIds, DateTime atUtc,
			CancellationToken cancellationToken = default);

		/// <summary>How many days back a day of the department's shifts can have started and still run (the longest shift, at least two; SF-25).</summary>
		Task<int> GetLookBackDaysAsync(int departmentId);

		/// <summary>Moves the department's cached on-duty reads to a new version (call after any roster write).</summary>
		Task InvalidateAsync(int departmentId);
	}
}
