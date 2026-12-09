using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Ties unit states and personnel statuses to calls when the client didn't say which call they were for, and finds the
	/// statuses a call's dispatched units and personnel set while working it. See <see cref="CallStatusAttribution"/> for
	/// the rules.
	/// </summary>
	public interface ICallStatusAttributionService
	{
		/// <summary>
		/// Before a unit state is saved: marks a sent destination as explicit, or links the state to the previous state's
		/// still-open call or to the one open call the unit is dispatched to that its previous, clearing state did not already
		/// end (<see cref="CallStatusAttribution.ClearedByPrevious"/>); a state replayed from an offline queue is left
		/// unlinked for the read-time walk. Never throws; a failure saves the state as sent.
		/// </summary>
		Task AttributeUnitStateAsync(UnitState state, UnitState previousState, int departmentId);

		/// <summary>
		/// Before a personnel status is saved: marks a sent destination as explicit, or links the status to the call of the
		/// unit state that placed the person on a unit, the previous status's still-open call, or the one open call the
		/// person is dispatched to (directly, by group or by role) that their previous, clearing status did not already end;
		/// a status replayed from an offline queue is only linked through its unit state. Never
		/// throws; a failure saves the status as sent.
		/// </summary>
		Task AttributeActionLogAsync(ActionLog actionLog, ActionLog previousActionLog);

		/// <summary>
		/// Statuses with no destination that the call's dispatched units set while working it, as inferred copies linked
		/// to the call (<see cref="StatusDestinationSources.Inferred"/>).
		/// </summary>
		Task<List<UnitState>> GetInferredUnitStatesForCallAsync(int departmentId, int callId);

		/// <summary>
		/// Statuses with no destination that the call's dispatched personnel (directly, or through a dispatched group or
		/// role once they engaged) set while working it, as inferred copies linked to the call.
		/// </summary>
		Task<List<ActionLog>> GetInferredActionLogsForCallAsync(int departmentId, int callId);

		/// <summary>
		/// For reports over many calls: each call's unit states, linked and inferred, from one read of each department
		/// unit's history instead of per-call queries. Units are populated on every row.
		/// </summary>
		Task<Dictionary<int, List<UnitState>>> GetUnitStatesForCallsAsync(int departmentId, IReadOnlyCollection<Call> calls);

		/// <summary>
		/// For unit time reports: each call's unit timelines (<see cref="Reporting.CallUnitTimeline"/>), every status a
		/// dispatched unit set from its dispatch until it was back in service. That is the call's record (as
		/// <see cref="GetUnitStatesForCallsAsync"/>) plus FollowOn copies of what the unit set after leaving it. Read the same
		/// way, in one pass over each unit's history.
		/// </summary>
		Task<Dictionary<int, List<UnitState>>> GetUnitTimelinesForCallsAsync(int departmentId, IReadOnlyCollection<Call> calls);

		/// <summary>
		/// For reports over many calls: each call's personnel statuses, linked and inferred, from one read of the
		/// department's statuses and dispatches for the period instead of per-call queries.
		/// </summary>
		Task<Dictionary<int, List<ActionLog>>> GetActionLogsForCallsAsync(int departmentId, IReadOnlyCollection<Call> calls);

		/// <summary>
		/// <see cref="GetActionLogsForCallsAsync"/> that also says whether the department's statuses were read: Complete is false when the status
		/// read failed, so an empty list is unknown rather than "nobody set a status" (a report marks those measurements unavailable). The default
		/// body keeps test doubles compiling (it reports a complete read).
		/// </summary>
		async Task<(Dictionary<int, List<ActionLog>> Logs, bool Complete)> GetActionLogsForCallsWithStatusAsync(int departmentId, IReadOnlyCollection<Call> calls) =>
			(await GetActionLogsForCallsAsync(departmentId, calls), true);

		/// <summary>
		/// The unit dispatches of the given calls (all logged in one department), keyed by call.
		/// </summary>
		Task<Dictionary<int, List<CallDispatchUnit>>> GetUnitDispatchesForCallsAsync(int departmentId, IReadOnlyCollection<Call> calls);

		/// <summary>
		/// For each unit's latest status, the open call the unit is working: the call a new status sent without a destination
		/// would be linked to (<see cref="UnitCallInvolvement.ResolveWorkingCallId"/>). Units with none are left out. Two
		/// queries for the department, plus one per call a status points at that the unit is not dispatched to.
		/// </summary>
		Task<Dictionary<int, int>> GetWorkingCallIdsForUnitsAsync(int departmentId, IReadOnlyCollection<UnitState> latestStates);

		/// <summary>
		/// One unit's working call, as <see cref="GetWorkingCallIdsForUnitsAsync"/> resolves it from the given status (or no
		/// status), reading only that unit's open dispatches. Null when there is none or more than one to choose from.
		/// </summary>
		/// <param name="departmentId">The unit's department.</param>
		/// <param name="unitId">The unit.</param>
		/// <param name="state">The status to resolve from (e.g. the one before a transport status), or null.</param>
		Task<int?> GetWorkingCallIdForUnitAsync(int departmentId, int unitId, UnitState state);
	}
}
