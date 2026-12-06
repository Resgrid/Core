using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <inheritdoc />
	public class EmailCallUnitDispatchService : IEmailCallUnitDispatchService
	{
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IUnitsService _unitsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly ICustomStateService _customStateService;
		private readonly ICallsService _callsService;

		public EmailCallUnitDispatchService(IDepartmentSettingsService departmentSettingsService, IUnitsService unitsService,
			IDepartmentGroupsService departmentGroupsService, ICustomStateService customStateService, ICallsService callsService)
		{
			_departmentSettingsService = departmentSettingsService;
			_unitsService = unitsService;
			_departmentGroupsService = departmentGroupsService;
			_customStateService = customStateService;
			_callsService = callsService;
		}

		public async Task<Call> FillAsync(Call call, int? departmentGroupId, CancellationToken cancellationToken = default)
		{
			if (call == null || call.CallId <= 0 || call.DepartmentId <= 0 || call.State != (int)CallStates.Active)
				return call;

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

				if (!candidates.Any())
					return call;

				var available = await FilterAvailableAsync(call.DepartmentId, candidates);
				if (!available.Any())
				{
					Logging.LogInfo($"Email call {call.CallId} (department {call.DepartmentId}): no unit to add; every unit the setting covers is out of service or on another call.");
					return call;
				}

				var now = DateTime.UtcNow;
				call.UnitDispatches = call.UnitDispatches ?? new List<CallDispatchUnit>();

				foreach (var unit in available)
					call.UnitDispatches.Add(new CallDispatchUnit { CallId = call.CallId, UnitId = unit.UnitId, LastDispatchedOn = now });

				return await _callsService.SaveCallAsync(call, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// Adding units must never block the email-originated dispatch itself: the members are still paged.
				Logging.LogException(ex, $"Email call {call?.CallId} (department {call?.DepartmentId}): units could not be added; the call is paged without them.");
				return call;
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

		/// <summary>Units whose latest status is neither unavailable nor committed (RecurringCallResourceAvailability, by BaseType).</summary>
		private async Task<List<Unit>> FilterAvailableAsync(int departmentId, List<Unit> units)
		{
			var states = await _customStateService.GetAllCustomStatesForDepartmentAsync(departmentId) ?? new List<CustomState>();
			var unitBaseTypes = RecurringCallResourceAvailability.CustomBaseTypes(states, CustomStateTypes.Unit);
			var latest = (await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(departmentId) ?? new List<UnitState>())
				.Where(x => x != null)
				.GroupBy(x => x.UnitId)
				.ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Timestamp).First());

			return units.Where(x => RecurringCallResourceAvailability.IsUnitAvailable(latest.TryGetValue(x.UnitId, out var state) ? state : null, unitBaseTypes)).ToList();
		}
	}
}
