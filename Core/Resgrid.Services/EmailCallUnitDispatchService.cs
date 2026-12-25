using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <inheritdoc />
	public class EmailCallUnitDispatchService : IEmailCallUnitDispatchService
	{
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IUnitsService _unitsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly ICustomStateRepository _customStateRepository;
		private readonly ICallsService _callsService;
		private readonly ICallDispatchUnitRepository _callDispatchUnitRepository;
		private readonly IExternalResourcePagingService _externalPaging;

		public EmailCallUnitDispatchService(IDepartmentSettingsService departmentSettingsService, IUnitsService unitsService,
			IDepartmentGroupsService departmentGroupsService, ICustomStateRepository customStateRepository, ICallsService callsService,
			ICallDispatchUnitRepository callDispatchUnitRepository, IExternalResourcePagingService externalPaging)
		{
			_externalPaging = externalPaging;
			_departmentSettingsService = departmentSettingsService;
			_unitsService = unitsService;
			_departmentGroupsService = departmentGroupsService;
			_customStateRepository = customStateRepository;
			_callsService = callsService;
			_callDispatchUnitRepository = callDispatchUnitRepository;
		}

		public async Task<Call> FillAsync(Call call, int? departmentGroupId, CancellationToken cancellationToken = default)
		{
			if (call == null || call.CallId <= 0 || call.DepartmentId <= 0 || call.State != (int)CallStates.Active)
				return call;

			var departmentId = call.DepartmentId;
			var wroteDispatch = false;

			try
			{
				var config = await _departmentSettingsService.GetEmailCallUnitDispatchConfigAsync(call.DepartmentId);
				if (config == null || !config.IsOn())
					return call;

				if (call.UnitDispatches == null)
					call = await _callsService.PopulateCallData(call, false, false, false, false, true, false, false, false, false);

				// Fallback only: the units the email named or a run card picked keep their choice, and a call that already had units
				// (a redelivery finishing an earlier attempt, or one a dispatcher has since released) is never filled again.
				if (call.UnitDispatches != null && call.UnitDispatches.Any())
					return call;

				var candidates = await GetUnitsInScopeAsync(call.DepartmentId, departmentGroupId);

				if (config.GetMode() == EmailCallUnitDispatchModes.SelectedUnits)
				{
					var chosen = new HashSet<int>(config.UnitIds ?? new List<int>());
					candidates = candidates.Where(x => chosen.Contains(x.UnitId)).ToList();
				}

				// A unit put on the call here is one this setting pages. Another organization's unit that is not paged would only look
				// as if it had been sent, so it is left for a dispatcher to add.
				var heldBackGroupIds = await _externalPaging.GetHeldBackGroupIdsAsync(call.DepartmentId);
				if (heldBackGroupIds.Any())
					candidates = candidates.Where(x => !x.StationGroupId.HasValue || !heldBackGroupIds.Contains(x.StationGroupId.Value)).ToList();

				if (!candidates.Any())
					return call;

				var available = await FilterAvailableAsync(call.DepartmentId, candidates);
				if (available == null)
				{
					Logging.LogError($"Email call {call.CallId} (department {call.DepartmentId}): the department's unit statuses could not be read, so no unit is added; the call is paged without them.");
					return call;
				}

				if (!available.Any())
				{
					Logging.LogInfo($"Email call {call.CallId} (department {call.DepartmentId}): no unit to add; every unit the setting covers is out of service or on another call.");
					return call;
				}

				var now = DateTime.UtcNow;
				call.UnitDispatches = call.UnitDispatches ?? new List<CallDispatchUnit>();

				// Only the dispatch rows are written, never the call row: saving the whole call here would write back the Active state
				// and fields read before these awaits, over a close or edit a dispatcher made since. A unit joins the call in memory
				// once its own row is written, so when an insert fails part way the units already written stay on the call and are
				// paged, and the rest get no dispatch status or page without a dispatch row behind them.
				foreach (var unit in available)
				{
					var dispatch = new CallDispatchUnit { CallId = call.CallId, UnitId = unit.UnitId, DispatchedOn = now, LastDispatchedOn = now };
					await _callDispatchUnitRepository.InsertAsync(dispatch, cancellationToken, true);
					wroteDispatch = true;
					call.UnitDispatches.Add(dispatch);
				}

				return call;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// Adding units must never block the email-originated dispatch itself: the members are still paged, with only the units
				// whose dispatch row was written before the failure.
				Logging.LogException(ex, $"Email call {call?.CallId} (department {call?.DepartmentId}): units could not all be added; the call is paged with only those already written.");
				return call;
			}
			finally
			{
				// The call row is not saved here, so the save's own badge roll does not run: a unit crew member's "calls I'm on" count
				// read while the units were being chosen would leave this call out until it expires. Rolled whenever a row was written,
				// a partial fill included. Never thrown: the badge is not worth the dispatch.
				if (wroteDispatch)
				{
					try
					{
						await _callsService.InvalidateOpenCallCountsAsync(departmentId);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Email call units were added to a call of department {departmentId}, but its badge counts could not be refreshed.");
					}
				}
			}
		}

		/// <summary>The department's current units, or those stationed in the group and its child groups (any depth).</summary>
		private async Task<List<Unit>> GetUnitsInScopeAsync(int departmentId, int? departmentGroupId)
		{
			var units = (await _unitsService.GetUnitsForDepartmentAsync(departmentId) ?? new List<Unit>())
				.Where(x => x != null && !x.IsDeleted && x.DepartmentId == departmentId)
				.ToList();

			if (!departmentGroupId.HasValue)
				return units;

			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>();
			var scope = GroupAndDescendants(departmentGroupId.Value, groups);

			return units.Where(x => x.StationGroupId.HasValue && scope.Contains(x.StationGroupId.Value)).ToList();
		}

		/// <summary>The group and every group below it, following ParentDepartmentGroupId; safe against a cycle in bad data.</summary>
		public static HashSet<int> GroupAndDescendants(int groupId, IEnumerable<DepartmentGroup> groups)
		{
			var byParent = (groups ?? Enumerable.Empty<DepartmentGroup>())
				.Where(x => x != null && x.ParentDepartmentGroupId.HasValue)
				.GroupBy(x => x.ParentDepartmentGroupId.Value)
				.ToDictionary(g => g.Key, g => g.Select(x => x.DepartmentGroupId).ToList());

			var result = new HashSet<int> { groupId };
			var pending = new Queue<int>();
			pending.Enqueue(groupId);

			while (pending.Count > 0)
			{
				if (!byParent.TryGetValue(pending.Dequeue(), out var children))
					continue;

				foreach (var child in children)
				{
					if (result.Add(child))
						pending.Enqueue(child);
				}
			}

			return result;
		}

		/// <summary>
		/// Units whose latest status is neither unavailable nor committed (RecurringCallResourceAvailability, by BaseType); null when
		/// the department's custom statuses could not be read.
		/// </summary>
		private async Task<List<Unit>> FilterAvailableAsync(int departmentId, List<Unit> units)
		{
			// Read from the repository, which answers null when the query failed: CustomStateService turns that into an empty list,
			// the same as a department with no custom statuses. A unit whose latest status is a custom one (out of service, say)
			// would then have no base type, read as Unknown and count as available, and be paged and given a dispatch status. Every
			// unit added here is optional, so without the definitions none is.
			var states = await _customStateRepository.GetCustomStatesByDepartmentIdAsync(departmentId);
			if (states == null)
				return null;

			var unitBaseTypes = RecurringCallResourceAvailability.CustomBaseTypes(states, CustomStateTypes.Unit);
			var latest = (await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(departmentId) ?? new List<UnitState>())
				.Where(x => x != null)
				.GroupBy(x => x.UnitId)
				.ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Timestamp).First());

			return units.Where(x => RecurringCallResourceAvailability.IsUnitAvailable(latest.TryGetValue(x.UnitId, out var state) ? state : null, unitBaseTypes)).ToList();
		}
	}
}
