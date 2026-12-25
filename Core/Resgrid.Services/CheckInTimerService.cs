using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class CheckInTimerService : ICheckInTimerService
	{
		private readonly ICheckInTimerConfigRepository _configRepository;
		private readonly ICheckInTimerOverrideRepository _overrideRepository;
		private readonly ICheckInRecordRepository _recordRepository;
		private readonly IActionLogsService _actionLogsService;
		private readonly IUnitsService _unitsService;
		private readonly ICallsService _callsService;
		private readonly ICoreEventService _coreEventService;
		private readonly ICustomStateService _customStateService;

		public CheckInTimerService(
			ICheckInTimerConfigRepository configRepository,
			ICheckInTimerOverrideRepository overrideRepository,
			ICheckInRecordRepository recordRepository,
			IActionLogsService actionLogsService,
			IUnitsService unitsService,
			ICallsService callsService,
			ICoreEventService coreEventService,
			ICustomStateService customStateService = null)
		{
			_configRepository = configRepository;
			_overrideRepository = overrideRepository;
			_recordRepository = recordRepository;
			_actionLogsService = actionLogsService;
			_unitsService = unitsService;
			_callsService = callsService;
			_coreEventService = coreEventService;
			_customStateService = customStateService;
		}
		#region Configuration CRUD

		public async Task<List<CheckInTimerConfig>> GetTimerConfigsForDepartmentAsync(int departmentId)
		{
			var configs = await _configRepository.GetByDepartmentIdAsync(departmentId);
			return configs?.ToList() ?? new List<CheckInTimerConfig>();
		}

		public async Task<CheckInTimerConfig> SaveTimerConfigAsync(CheckInTimerConfig config, CancellationToken cancellationToken = default)
		{
			ValidateTimerValues(config.TimerTargetType, config.DurationMinutes, config.WarningThresholdMinutes);

			// Unit type only applies to unit-type timers; clear it for other targets so it
			// can't create per-unit-type rows the resolver and unique-target lookup would mismatch
			if (config.TimerTargetType != (int)CheckInTimerTargetType.UnitType)
				config.UnitTypeId = null;

			// Only one config may exist per (department, target type, unit type) —
			// enforced by the UQ_CheckInTimerConfigs_Dept_Target_Unit unique index
			var existingForTarget = await _configRepository.GetByDepartmentAndTargetAsync(
				config.DepartmentId, config.TimerTargetType, config.UnitTypeId);

			if (string.IsNullOrWhiteSpace(config.CheckInTimerConfigId))
			{
				if (existingForTarget != null)
				{
					// Saving a "new" config for a target that already has one — update the
					// existing row instead of inserting a duplicate
					config.CheckInTimerConfigId = existingForTarget.CheckInTimerConfigId;
					config.CreatedOn = existingForTarget.CreatedOn;
					config.CreatedByUserId = existingForTarget.CreatedByUserId;
					config.UpdatedOn = DateTime.UtcNow;
				}
				else
				{
					config.CreatedOn = DateTime.UtcNow;
				}
			}
			else
			{
				var existing = await _configRepository.GetByIdAsync(config.CheckInTimerConfigId);
				if (existing != null && existing.DepartmentId != config.DepartmentId)
					throw new UnauthorizedAccessException("Cannot modify a timer config belonging to another department.");

				if (existingForTarget != null && existingForTarget.CheckInTimerConfigId != config.CheckInTimerConfigId)
					throw new InvalidOperationException("A check-in timer configuration already exists for this target type and unit type.");

				if (existing != null)
					config.CreatedOn = existing.CreatedOn;

				config.UpdatedOn = DateTime.UtcNow;
			}

			var isInsert = string.IsNullOrWhiteSpace(config.CheckInTimerConfigId);

			try
			{
				return await _configRepository.SaveOrUpdateAsync(config, cancellationToken);
			}
			catch (Exception) when (isInsert)
			{
				// Two concurrent saves can both pass the lookup above and race the unique
				// target index; the loser lands here — adopt the winner's row and update it
				var winner = await _configRepository.GetByDepartmentAndTargetAsync(
					config.DepartmentId, config.TimerTargetType, config.UnitTypeId);
				if (winner == null)
					throw;

				config.CheckInTimerConfigId = winner.CheckInTimerConfigId;
				config.CreatedOn = winner.CreatedOn;
				config.CreatedByUserId = winner.CreatedByUserId;
				config.UpdatedOn = DateTime.UtcNow;
				return await _configRepository.SaveOrUpdateAsync(config, cancellationToken);
			}
		}

		public async Task<bool> DeleteTimerConfigAsync(string configId, int departmentId, CancellationToken cancellationToken = default)
		{
			var config = await _configRepository.GetByIdAsync(configId);
			if (config == null)
				return false;

			if (config.DepartmentId != departmentId)
				throw new UnauthorizedAccessException("Cannot delete a timer config belonging to another department.");

			return await _configRepository.DeleteAsync(config, cancellationToken);
		}

		#endregion Configuration CRUD

		#region Override CRUD

		public async Task<List<CheckInTimerOverride>> GetTimerOverridesForDepartmentAsync(int departmentId)
		{
			var overrides = await _overrideRepository.GetByDepartmentIdAsync(departmentId);
			return overrides?.ToList() ?? new List<CheckInTimerOverride>();
		}

		public async Task<CheckInTimerOverride> SaveTimerOverrideAsync(CheckInTimerOverride ovr, CancellationToken cancellationToken = default)
		{
			ValidateTimerValues(ovr.TimerTargetType, ovr.DurationMinutes, ovr.WarningThresholdMinutes);

			// Unit type only applies to unit-type timers; clear it for other targets so it
			// can't create per-unit-type rows the resolver and unique-target lookup would mismatch
			if (ovr.TimerTargetType != (int)CheckInTimerTargetType.UnitType)
				ovr.UnitTypeId = null;

			// Only one override may exist per (department, call type, call priority, target type,
			// unit type) — enforced by the UQ_CheckInTimerOverrides_Dept_Call_Target_Unit unique index
			var departmentOverrides = await _overrideRepository.GetByDepartmentIdAsync(ovr.DepartmentId);
			var existingForTarget = departmentOverrides?.FirstOrDefault(o =>
				o.CallTypeId == ovr.CallTypeId &&
				o.CallPriority == ovr.CallPriority &&
				o.TimerTargetType == ovr.TimerTargetType &&
				o.UnitTypeId == ovr.UnitTypeId);

			if (string.IsNullOrWhiteSpace(ovr.CheckInTimerOverrideId))
			{
				if (existingForTarget != null)
				{
					// Saving a "new" override for a target that already has one — update the
					// existing row instead of inserting a duplicate
					ovr.CheckInTimerOverrideId = existingForTarget.CheckInTimerOverrideId;
					ovr.CreatedOn = existingForTarget.CreatedOn;
					ovr.CreatedByUserId = existingForTarget.CreatedByUserId;
					ovr.UpdatedOn = DateTime.UtcNow;
				}
				else
				{
					ovr.CreatedOn = DateTime.UtcNow;
				}
			}
			else
			{
				var existing = await _overrideRepository.GetByIdAsync(ovr.CheckInTimerOverrideId);
				if (existing != null && existing.DepartmentId != ovr.DepartmentId)
					throw new UnauthorizedAccessException("Cannot modify a timer override belonging to another department.");

				if (existingForTarget != null && existingForTarget.CheckInTimerOverrideId != ovr.CheckInTimerOverrideId)
					throw new InvalidOperationException("A check-in timer override already exists for this call type, priority, target type and unit type.");

				if (existing != null)
					ovr.CreatedOn = existing.CreatedOn;

				ovr.UpdatedOn = DateTime.UtcNow;
			}

			var isInsert = string.IsNullOrWhiteSpace(ovr.CheckInTimerOverrideId);

			try
			{
				return await _overrideRepository.SaveOrUpdateAsync(ovr, cancellationToken);
			}
			catch (Exception) when (isInsert)
			{
				// Two concurrent saves can both pass the lookup above and race the unique
				// target index; the loser lands here — adopt the winner's row and update it
				var currentOverrides = await _overrideRepository.GetByDepartmentIdAsync(ovr.DepartmentId);
				var winner = currentOverrides?.FirstOrDefault(o =>
					o.CallTypeId == ovr.CallTypeId &&
					o.CallPriority == ovr.CallPriority &&
					o.TimerTargetType == ovr.TimerTargetType &&
					o.UnitTypeId == ovr.UnitTypeId);
				if (winner == null)
					throw;

				ovr.CheckInTimerOverrideId = winner.CheckInTimerOverrideId;
				ovr.CreatedOn = winner.CreatedOn;
				ovr.CreatedByUserId = winner.CreatedByUserId;
				ovr.UpdatedOn = DateTime.UtcNow;
				return await _overrideRepository.SaveOrUpdateAsync(ovr, cancellationToken);
			}
		}

		public async Task<bool> DeleteTimerOverrideAsync(string overrideId, int departmentId, CancellationToken cancellationToken = default)
		{
			var ovr = await _overrideRepository.GetByIdAsync(overrideId);
			if (ovr == null)
				return false;

			if (ovr.DepartmentId != departmentId)
				throw new UnauthorizedAccessException("Cannot delete a timer override belonging to another department.");

			return await _overrideRepository.DeleteAsync(ovr, cancellationToken);
		}

		#endregion Override CRUD

		#region Timer Resolution

		public async Task<List<ResolvedCheckInTimer>> ResolveAllTimersForCallAsync(Call call)
		{
			if (call == null || !call.CheckInTimersEnabled)
				return new List<ResolvedCheckInTimer>();

			return await ResolveAllTimersForCallAsync(call, new DepartmentTimerReads(this, call.DepartmentId));
		}

		private async Task<List<ResolvedCheckInTimer>> ResolveAllTimersForCallAsync(Call call, DepartmentTimerReads reads)
		{
			var defaultList = await reads.EnabledConfigsAsync();

			// Resolve the call's type to a CallTypeId for override matching. Call.Type stores
			// the type NAME (see call creation in CallsController), so a numeric parse only
			// covers legacy data — otherwise look the id up from the department's call types.
			// A linked call (Call.CallTypeId) keeps its type through a rename.
			int? callTypeId = call.CallTypeId;
			if (!callTypeId.HasValue && !string.IsNullOrWhiteSpace(call.Type))
			{
				if (int.TryParse(call.Type, out int parsedType))
				{
					callTypeId = parsedType;
				}
				else
				{
					var callTypes = await reads.CallTypesAsync();
					callTypeId = CallTypeLink.FindByName(callTypes, call.Type)?.CallTypeId;
				}
			}

			var overrideList = await reads.MatchingOverridesAsync(callTypeId, call.Priority);

			var resolved = new Dictionary<string, ResolvedCheckInTimer>();

			// First, populate from defaults
			foreach (var def in defaultList)
			{
				var targetId = def.UnitTypeId?.ToString();
				var key = $"{def.TimerTargetType}_{def.UnitTypeId}_{targetId}";
				resolved[key] = new ResolvedCheckInTimer
				{
					TargetType = def.TimerTargetType,
					UnitTypeId = def.UnitTypeId,
					TargetEntityId = targetId,
					DurationMinutes = def.DurationMinutes,
					WarningThresholdMinutes = def.WarningThresholdMinutes,
					IsFromOverride = false,
					ActiveForStates = def.ActiveForStates
				};
			}

			// Then, apply overrides with scoring: type+priority=3, type-only=2, priority-only=1
			var scoredOverrides = overrideList
				.Select(o => new
				{
					Override = o,
					Score = (o.CallTypeId.HasValue && o.CallPriority.HasValue) ? 3
						: o.CallTypeId.HasValue ? 2
						: o.CallPriority.HasValue ? 1
						: 0
				})
				.OrderByDescending(x => x.Score)
				.ToList();

			foreach (var scored in scoredOverrides)
			{
				var o = scored.Override;
				if (!o.IsEnabled)
					continue;

				var targetId = o.UnitTypeId?.ToString();
				var key = $"{o.TimerTargetType}_{o.UnitTypeId}_{targetId}";

				// Only apply if this is the best scoring override for this key
				if (!resolved.ContainsKey(key) || !resolved[key].IsFromOverride)
				{
					resolved[key] = new ResolvedCheckInTimer
					{
						TargetType = o.TimerTargetType,
						UnitTypeId = o.UnitTypeId,
						TargetEntityId = targetId,
						DurationMinutes = o.DurationMinutes,
						WarningThresholdMinutes = o.WarningThresholdMinutes,
						IsFromOverride = true,
						ActiveForStates = o.ActiveForStates
					};
				}
			}

			return resolved.Values.ToList();
		}

		#endregion Timer Resolution

		#region Check-in Operations

		public async Task<CheckInRecord> PerformCheckInAsync(CheckInRecord record, CancellationToken cancellationToken = default)
		{
			// Offline idempotency: when the client supplies its outbox event id, a replayed check-in returns the
			// original record instead of inserting a duplicate. Dedup is in-memory over the call's (small) check-in
			// set, so only replayed events — which carry a key — pay the extra read; live UI check-ins skip it.
			if (!string.IsNullOrWhiteSpace(record.IdempotencyKey))
			{
				var existing = await _recordRepository.GetByCallIdAsync(record.CallId);
				var duplicate = existing?.FirstOrDefault(r => r.IdempotencyKey == record.IdempotencyKey);
				if (duplicate != null)
					return duplicate;
			}

			record.Timestamp = DateTime.UtcNow;

			CheckInRecord saved;
			try
			{
				saved = await _recordRepository.SaveOrUpdateAsync(record, cancellationToken);
			}
			catch (DbException) when (!string.IsNullOrWhiteSpace(record.IdempotencyKey))
			{
				// The in-memory pre-check above is check-then-insert and races under concurrent replays; the filtered
				// unique index (UX_CheckInRecords_Department_IdempotencyKey on SQL Server / ux_..._idempotencykey on
				// PostgreSQL) is the real guard. On that race, adopt the winner — same idempotent result as the
				// pre-check — rather than 500ing (which would just trigger another retry). Scope is DbException only
				// (covers PG 23505 + SQL Server 2601/2627, both derive from it); any non-DB failure, or a DbException
				// with no matching winner, propagates below instead of being masked as a replay.
				var existing = await _recordRepository.GetByCallIdAsync(record.CallId);
				var winner = existing?.FirstOrDefault(r => r.IdempotencyKey == record.IdempotencyKey);
				if (winner != null)
					return winner;
				throw;
			}

			// Real-time board refresh is best-effort: the check-in is already persisted, so a CQRS/Redis
			// publish failure must not fail the check-in — that would 500 the caller and a retry would
			// duplicate the record. Log and move on; the worker/board sweep reconciles the PAR view anyway.
			try
			{
				await _coreEventService.IncidentCommandUpdatedAsync(record.DepartmentId, record.CallId);
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
			}

			return saved;
		}

		public async Task<List<CheckInRecord>> GetCheckInsForCallAsync(int callId)
		{
			var records = await _recordRepository.GetByCallIdAsync(callId);
			return records?.ToList() ?? new List<CheckInRecord>();
		}

		public async Task<CheckInRecord> GetLastCheckInAsync(int callId, string userId, int? unitId)
		{
			if (unitId.HasValue)
				return await _recordRepository.GetLastCheckInForUnitOnCallAsync(callId, unitId.Value);

			return await _recordRepository.GetLastCheckInForUserOnCallAsync(callId, userId);
		}

		#endregion Check-in Operations

		#region Timer Status Computation

		/// <summary>A scheduled call nobody has been sent to yet: no check-in is due on it.</summary>
		private static bool IsAwaitingDispatch(Call call, DateTime utcNow) =>
			call.DispatchOn.HasValue && !call.HasBeenDispatched.GetValueOrDefault() && call.DispatchOn.Value > utcNow;

		/// <summary>When a call's timers start: its dispatch time for a scheduled call (typed in earlier), else when it was logged.</summary>
		private static DateTime TimersStartedOn(Call call, DateTime utcNow) =>
			call.DispatchOn.HasValue && call.DispatchOn.Value > call.LoggedOn && call.DispatchOn.Value <= utcNow ? call.DispatchOn.Value : call.LoggedOn;

		public async Task<List<CheckInTimerStatus>> GetActiveTimerStatusesForCallAsync(Call call)
		{
			if (call == null || !call.CheckInTimersEnabled || call.State != (int)CallStates.Active || IsAwaitingDispatch(call, DateTime.UtcNow))
				return new List<CheckInTimerStatus>();

			return await GetActiveTimerStatusesForCallAsync(call, new DepartmentTimerReads(this, call.DepartmentId));
		}

		/// <inheritdoc/>
		public async Task<Dictionary<int, List<CheckInTimerStatus>>> GetActiveTimerStatusesForCallsAsync(IEnumerable<Call> calls)
		{
			var statusesByCall = new Dictionary<int, List<CheckInTimerStatus>>();
			var readsByDepartment = new Dictionary<int, DepartmentTimerReads>();

			foreach (var call in calls ?? Enumerable.Empty<Call>())
			{
				if (call == null || statusesByCall.ContainsKey(call.CallId))
					continue;

				if (!call.CheckInTimersEnabled || call.State != (int)CallStates.Active || IsAwaitingDispatch(call, DateTime.UtcNow))
				{
					statusesByCall[call.CallId] = new List<CheckInTimerStatus>();
					continue;
				}

				if (!readsByDepartment.TryGetValue(call.DepartmentId, out var reads))
					readsByDepartment[call.DepartmentId] = reads = new DepartmentTimerReads(this, call.DepartmentId);

				statusesByCall[call.CallId] = await GetActiveTimerStatusesForCallAsync(call, reads);
			}

			return statusesByCall;
		}

		private async Task<List<CheckInTimerStatus>> GetActiveTimerStatusesForCallAsync(Call call, DepartmentTimerReads reads)
		{
			var resolvedTimers = await ResolveAllTimersForCallAsync(call, reads);
			if (!resolvedTimers.Any())
				return new List<CheckInTimerStatus>();

			// Unit-type-scoped timers match check-ins and unit states by the unit's TYPE, but
			// check-ins and dispatches carry UnitIds. Unit.Type stores the type name, so build
			// a UnitId -> UnitTypeId map once when any timer is unit-type-scoped.
			Dictionary<int, int?> unitTypeIdByUnitId = null;
			if (resolvedTimers.Any(t => t.UnitTypeId.HasValue))
				unitTypeIdByUnitId = await reads.UnitTypeIdByUnitIdAsync();

			// Filter timers by ActiveForStates against current dispatched entity states
			resolvedTimers = await FilterTimersByActiveStatesAsync(resolvedTimers, call, unitTypeIdByUnitId, reads);
			if (!resolvedTimers.Any())
				return new List<CheckInTimerStatus>();

			var checkIns = await _recordRepository.GetByCallIdAsync(call.CallId);
			var checkInList = checkIns?.ToList() ?? new List<CheckInRecord>();

			var statuses = new List<CheckInTimerStatus>();
			var now = DateTime.UtcNow;

			foreach (var timer in resolvedTimers)
			{
				// Find the latest check-in matching this timer's type and concrete target
				var matchingCheckIns = checkInList
					.Where(c => c.CheckInType == timer.TargetType);

				if (timer.UnitTypeId.HasValue)
					matchingCheckIns = matchingCheckIns.Where(c =>
						c.UnitId.HasValue &&
						unitTypeIdByUnitId != null &&
						unitTypeIdByUnitId.TryGetValue(c.UnitId.Value, out var checkInUnitTypeId) &&
						checkInUnitTypeId == timer.UnitTypeId);

				var latestCheckIn = matchingCheckIns
					.OrderByDescending(c => c.Timestamp)
					.FirstOrDefault();

				var baseTime = latestCheckIn?.Timestamp ?? TimersStartedOn(call, now);
				var elapsed = (now - baseTime).TotalMinutes;
				var minutesRemaining = timer.DurationMinutes - elapsed;

				// Same semantics as the per-user and per-personnel endpoints: warn when within
				// the threshold of the deadline, critical once the check-in is due
				string status;
				if (minutesRemaining > timer.WarningThresholdMinutes)
					status = "Green";
				else if (minutesRemaining > 0)
					status = "Warning";
				else
					status = "Critical";

				statuses.Add(new CheckInTimerStatus
				{
					TargetType = timer.TargetType,
					TargetEntityId = timer.TargetEntityId,
					TargetName = timer.TargetName ?? ((CheckInTimerTargetType)timer.TargetType).ToString(),
					UnitId = latestCheckIn?.UnitId,
					LastCheckIn = latestCheckIn?.Timestamp,
					DurationMinutes = timer.DurationMinutes,
					WarningThresholdMinutes = timer.WarningThresholdMinutes,
					ElapsedMinutes = elapsed,
					Status = status
				});
			}

			return statuses;
		}

		#endregion Timer Status Computation

		#region State Filtering

		private async Task<List<ResolvedCheckInTimer>> FilterTimersByActiveStatesAsync(List<ResolvedCheckInTimer> timers, Call call, Dictionary<int, int?> unitTypeIdByUnitId, DepartmentTimerReads reads)
		{
			var timersWithStateFilter = timers.Where(t => !string.IsNullOrWhiteSpace(t.ActiveForStates)).ToList();
			if (!timersWithStateFilter.Any())
				return timers; // No filtering needed

			// Populate call dispatches if not already loaded; the releases too, or a released member's timers would stay active
			// (IsUserReleased reads false while PersonnelReleases is not loaded), as the PAR roster already checks.
			if (call.Dispatches == null || call.UnitDispatches == null || call.PersonnelReleases == null)
				call = await _callsService.PopulateCallData(call, true, false, false, false, true, false, false, false, false) ?? call;

			// Build a set of current personnel action type IDs (one batch query instead of
			// one last-action query per dispatched user)
			var personnelStates = new Dictionary<string, int>();
			if (call.Dispatches != null && call.Dispatches.Any())
			{
				var lastActionByUser = await reads.LastActionByUserAsync();

				// A member released from the call no longer keeps its timers going.
				foreach (var dispatch in call.Dispatches.Where(d => !call.IsUserReleased(d.UserId)))
				{
					lastActionByUser.TryGetValue(dispatch.UserId, out var lastAction);
					personnelStates[dispatch.UserId] = lastAction?.ActionTypeId ?? (int)ActionTypes.StandingBy;
				}
			}

			// Build a set of current unit state IDs keyed by UnitId (one batch query instead
			// of one last-state query per dispatched unit)
			// A unit released from the call no longer keeps its timers going, whatever it is doing on its next call.
			var unitStates = new Dictionary<int, int>();
			var liveUnitDispatches = call.GetActiveUnitDispatches();
			if (liveUnitDispatches.Any())
			{
				var lastStateByUnit = await reads.LastStateByUnitAsync();

				foreach (var unitDispatch in liveUnitDispatches)
				{
					lastStateByUnit.TryGetValue(unitDispatch.UnitId, out var lastState);
					unitStates[unitDispatch.UnitId] = lastState?.State ?? (int)UnitStateTypes.Available;
				}
			}

			// A "b{n}" entry is every status meaning n, built-in or the department's own (StatusMatch); the base types are only
			// loaded when a timer uses one.
			Func<int, int> unitBaseTypes = null;
			Func<int, int> personnelBaseTypes = null;
			if (_customStateService != null && timersWithStateFilter.Any(t => StatusMatch.Tokens(t.ActiveForStates).Any(x => StatusMatch.BaseTypeOf(x).HasValue)))
			{
				var customStates = await reads.CustomStatesAsync();
				unitBaseTypes = StatusMatch.UnitBaseTypes(customStates);
				personnelBaseTypes = StatusMatch.PersonnelBaseTypes(customStates);
			}
			else
			{
				unitBaseTypes = raw => (int)BuiltInStatusBaseTypes.ForUnitState(raw);
				personnelBaseTypes = raw => (int)BuiltInStatusBaseTypes.ForPersonnelStatus(raw);
			}

			var result = new List<ResolvedCheckInTimer>();
			foreach (var timer in timers)
			{
				if (string.IsNullOrWhiteSpace(timer.ActiveForStates))
				{
					result.Add(timer); // No filter = always active
					continue;
				}

				bool anyEntityMatches = false;

				if (timer.TargetType == (int)CheckInTimerTargetType.UnitType)
				{
					// Check unit states; a timer scoped to a specific unit type only considers
					// dispatched units of that type
					foreach (var kvp in unitStates)
					{
						if (timer.UnitTypeId.HasValue &&
							(unitTypeIdByUnitId == null ||
							 !unitTypeIdByUnitId.TryGetValue(kvp.Key, out var dispatchedUnitTypeId) ||
							 dispatchedUnitTypeId != timer.UnitTypeId))
							continue;

						if (StatusMatch.MatchesAny(timer.ActiveForStates, kvp.Value, unitBaseTypes))
						{
							anyEntityMatches = true;
							break;
						}
					}
				}
				else
				{
					// Personnel-based timers (Personnel, IC, PAR, Hazmat, SectorRotation, Rehab)
					foreach (var kvp in personnelStates)
					{
						if (StatusMatch.MatchesAny(timer.ActiveForStates, kvp.Value, personnelBaseTypes))
						{
							anyEntityMatches = true;
							break;
						}
					}
				}

				if (anyEntityMatches)
					result.Add(timer);
			}

			return result;
		}

		/// <summary>
		/// Maps every unit in the department to its UnitTypeId. Unit.Type stores the unit
		/// type NAME, so the id is resolved against the department's unit types; units with
		/// no (or an unknown) type map to null.
		/// </summary>
		private async Task<Dictionary<int, int?>> GetUnitTypeIdsByUnitIdAsync(int departmentId)
		{
			var units = await _unitsService.GetUnitsForDepartmentAsync(departmentId) ?? new List<Unit>();
			var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(departmentId) ?? new List<UnitType>();

			var typeIdByName = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
			foreach (var unitType in unitTypes)
			{
				if (!string.IsNullOrWhiteSpace(unitType.Type) && !typeIdByName.ContainsKey(unitType.Type))
					typeIdByName.Add(unitType.Type, unitType.UnitTypeId);
			}

			var map = new Dictionary<int, int?>();
			foreach (var unit in units)
			{
				int? unitTypeId = null;
				if (!string.IsNullOrWhiteSpace(unit.Type) && typeIdByName.TryGetValue(unit.Type, out var resolved))
					unitTypeId = resolved;

				map[unit.UnitId] = unitTypeId;
			}

			return map;
		}

		private static void ValidateTimerValues(int timerTargetType, int durationMinutes, int warningThresholdMinutes)
		{
			if (!Enum.IsDefined(typeof(CheckInTimerTargetType), timerTargetType))
				throw new InvalidOperationException("Invalid check-in timer target type.");

			if (durationMinutes < 1)
				throw new InvalidOperationException("Check-in timer duration must be at least 1 minute.");

			if (warningThresholdMinutes < 1)
				throw new InvalidOperationException("Check-in timer warning threshold must be at least 1 minute.");

			if (warningThresholdMinutes >= durationMinutes)
				throw new InvalidOperationException("Check-in timer warning threshold must be less than the duration.");
		}


		#endregion State Filtering

		#region Department Reads

		/// <summary>
		/// The department-wide reads behind a call's timer statuses (timer settings, call types, unit types, the members' and
		/// units' latest states, custom statuses), each made at most once. <see cref="GetActiveTimerStatusesForCallsAsync"/>
		/// shares one across a department's calls; the single-call methods use a fresh one. Overrides are kept per call type
		/// and priority, so calls that share both share one read. The results are only read, never changed.
		/// </summary>
		private sealed class DepartmentTimerReads
		{
			private readonly CheckInTimerService _service;
			private readonly int _departmentId;
			private readonly Dictionary<(int? CallTypeId, int Priority), Task<List<CheckInTimerOverride>>> _overrides = new Dictionary<(int? CallTypeId, int Priority), Task<List<CheckInTimerOverride>>>();
			private Task<List<CheckInTimerConfig>> _enabledConfigs;
			private Task<List<CallType>> _callTypes;
			private Task<Dictionary<int, int?>> _unitTypeIdByUnitId;
			private Task<Dictionary<string, ActionLog>> _lastActionByUser;
			private Task<Dictionary<int, UnitState>> _lastStateByUnit;
			private Task<List<CustomState>> _customStates;

			public DepartmentTimerReads(CheckInTimerService service, int departmentId)
			{
				_service = service;
				_departmentId = departmentId;
			}

			/// <summary>The department's enabled default timers.</summary>
			public Task<List<CheckInTimerConfig>> EnabledConfigsAsync() => _enabledConfigs ??= LoadEnabledConfigsAsync();

			public Task<List<CallType>> CallTypesAsync() => _callTypes ??= _service._callsService.GetCallTypesForDepartmentAsync(_departmentId);

			public Task<List<CheckInTimerOverride>> MatchingOverridesAsync(int? callTypeId, int priority)
			{
				if (!_overrides.TryGetValue((callTypeId, priority), out var overrides))
					_overrides[(callTypeId, priority)] = overrides = LoadMatchingOverridesAsync(callTypeId, priority);

				return overrides;
			}

			public Task<Dictionary<int, int?>> UnitTypeIdByUnitIdAsync() => _unitTypeIdByUnitId ??= _service.GetUnitTypeIdsByUnitIdAsync(_departmentId);

			/// <summary>Each member's latest action log, by user id.</summary>
			public Task<Dictionary<string, ActionLog>> LastActionByUserAsync() => _lastActionByUser ??= LoadLastActionByUserAsync();

			/// <summary>Each unit's latest state, by unit id.</summary>
			public Task<Dictionary<int, UnitState>> LastStateByUnitAsync() => _lastStateByUnit ??= LoadLastStateByUnitAsync();

			public Task<List<CustomState>> CustomStatesAsync() => _customStates ??= _service._customStateService.GetAllCustomStatesForDepartmentAsync(_departmentId);

			private async Task<List<CheckInTimerConfig>> LoadEnabledConfigsAsync()
			{
				var defaults = await _service._configRepository.GetByDepartmentIdAsync(_departmentId);
				return defaults?.Where(c => c.IsEnabled).ToList() ?? new List<CheckInTimerConfig>();
			}

			private async Task<List<CheckInTimerOverride>> LoadMatchingOverridesAsync(int? callTypeId, int priority)
			{
				var overrides = await _service._overrideRepository.GetMatchingOverridesAsync(_departmentId, callTypeId, priority);
				return overrides?.ToList() ?? new List<CheckInTimerOverride>();
			}

			private async Task<Dictionary<string, ActionLog>> LoadLastActionByUserAsync()
			{
				var lastActionLogs = await _service._actionLogsService.GetLastActionLogsForDepartmentAsync(_departmentId);
				return (lastActionLogs ?? new List<ActionLog>())
					.GroupBy(a => a.UserId)
					.ToDictionary(g => g.Key, g => g.First());
			}

			private async Task<Dictionary<int, UnitState>> LoadLastStateByUnitAsync()
			{
				var latestUnitStates = await _service._unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(_departmentId);
				return (latestUnitStates ?? new List<UnitState>())
					.GroupBy(s => s.UnitId)
					.ToDictionary(g => g.Key, g => g.First());
			}
		}

		#endregion Department Reads

		#region Per-User Active Call Check-In Summaries (Endpoint 1)

		/// <inheritdoc/>
		public async Task<List<UserCallCheckInSummary>> GetUserActiveCallCheckInSummariesAsync(string userId, int departmentId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return new List<UserCallCheckInSummary>();

			// Single optimised query: joins Calls + CallDispatches, filtered by
			// user, department, CheckInTimersEnabled=true, State=Active (0).
			var activeCalls = await _callsService.GetActiveCallsWithCheckInTimersForUserAsync(userId, departmentId);
			if (activeCalls == null || !activeCalls.Any())
				return new List<UserCallCheckInSummary>();

			var summaries = new List<UserCallCheckInSummary>();
			var now = DateTime.UtcNow;

			foreach (var call in activeCalls)
			{
				if (IsAwaitingDispatch(call, now))
					continue;

				// Resolve the configured timers for this call (handles overrides).
				var resolvedTimers = await ResolveAllTimersForCallAsync(call);

				// Find the first personnel-type timer (TargetType == Personnel = 0).
				var personnelTimer = resolvedTimers
					.FirstOrDefault(t => t.TargetType == (int)CheckInTimerTargetType.Personnel);

				if (personnelTimer == null)
				{
					// No personnel timer active for this call – include the call but
					// mark it clearly so the client can inform the user.
					summaries.Add(new UserCallCheckInSummary
					{
						CallId = call.CallId,
						CallName = ProtectedDataEnvelope.SafeDisplay(call.Name),
						CallNumber = call.Number,
						CallStartedOn = call.LoggedOn,
						HasPersonnelTimer = false,
						Status = "NoTimer"
					});
					continue;
				}

				// Only personnel-type check-ins reset the personnel timer — same semantics as
				// GetCallPersonnelCheckInStatusesAsync. The raw last-check-in query is
				// type-agnostic, so filter the call's records here.
				var callCheckIns = (await _recordRepository.GetByCallIdAsync(call.CallId))?.ToList()
								   ?? new List<CheckInRecord>();
				var lastCheckIn = callCheckIns
					.Where(r => r.CheckInType == (int)CheckInTimerTargetType.Personnel && r.UserId == userId)
					.OrderByDescending(r => r.Timestamp)
					.FirstOrDefault();

				// Baseline is the last check-in timestamp OR the call start time if
				// the user has never checked in.
				var baseTime = lastCheckIn?.Timestamp ?? TimersStartedOn(call, now);
				var elapsed = (now - baseTime).TotalMinutes;
				var minutesRemaining = personnelTimer.DurationMinutes - elapsed;

				string status;
				if (minutesRemaining > personnelTimer.WarningThresholdMinutes)
					status = "Green";
				else if (minutesRemaining > 0)
					status = "Warning";
				else
					status = "Critical";

				summaries.Add(new UserCallCheckInSummary
				{
					CallId = call.CallId,
					CallName = ProtectedDataEnvelope.SafeDisplay(call.Name),
					CallNumber = call.Number,
					CallStartedOn = call.LoggedOn,
					HasPersonnelTimer = true,
					DurationMinutes = personnelTimer.DurationMinutes,
					WarningThresholdMinutes = personnelTimer.WarningThresholdMinutes,
					LastCheckIn = lastCheckIn?.Timestamp,
					NeedsCheckIn = minutesRemaining <= 0,
					MinutesRemaining = Math.Round(minutesRemaining, 1),
					Status = status
				});
			}

			return summaries;
		}

		#endregion Per-User Active Call Check-In Summaries

		#region Call Personnel Check-In Statuses (Endpoint 2)

		/// <inheritdoc/>
		public async Task<List<PersonnelCallCheckInStatus>> GetCallPersonnelCheckInStatusesAsync(Call call)
		{
			if (call == null || !call.CheckInTimersEnabled || call.State != (int)CallStates.Active || IsAwaitingDispatch(call, DateTime.UtcNow))
				return new List<PersonnelCallCheckInStatus>();

			// Resolve the personnel timer for this call.
			var resolvedTimers = await ResolveAllTimersForCallAsync(call);
			var personnelTimer = resolvedTimers
				.FirstOrDefault(t => t.TargetType == (int)CheckInTimerTargetType.Personnel);

			// If no personnel timer is configured there's nothing to report.
			if (personnelTimer == null)
				return new List<PersonnelCallCheckInStatus>();

			// Load dispatched personnel and the call's releases (PopulateCallData reads only what is not loaded yet).
			if (call.Dispatches == null || call.PersonnelReleases == null)
				call = await _callsService.PopulateCallData(call, true, false, false, false, false, false, false, false, false) ?? call;

			// A member released (stood down) from the call is off its roster: no PAR is due from them. Their check-ins stay on
			// the call's history.
			var dispatches = call.Dispatches?.Where(d => d != null && !call.IsUserReleased(d.UserId)).ToList() ?? new List<CallDispatch>();
			if (!dispatches.Any())
				return new List<PersonnelCallCheckInStatus>();

			// Load ALL check-in records for the call at once (single query), then
			// keep only the most-recent personnel-type record per user in memory.
			// This avoids N separate "last check-in" queries.
			var allCheckIns = (await _recordRepository.GetByCallIdAsync(call.CallId))?.ToList()
							  ?? new List<CheckInRecord>();

			var latestByUser = allCheckIns
				.Where(r => r.CheckInType == (int)CheckInTimerTargetType.Personnel)
				.GroupBy(r => r.UserId)
				.ToDictionary(
					g => g.Key,
					g => g.OrderByDescending(r => r.Timestamp).First());

			var now = DateTime.UtcNow;
			var statuses = new List<PersonnelCallCheckInStatus>();

			// A member can hold more than one CallDispatch row on a call (re-dispatched, dispatched
			// directly and via a group, etc.). PAR is per person, so emit exactly one row per user —
			// duplicates would double-count PAR and double-fire Critical PAR alerts.
			var dispatchedUserIds = dispatches
				.Where(d => !string.IsNullOrWhiteSpace(d.UserId))
				.Select(d => d.UserId)
				.Distinct();

			foreach (var userId in dispatchedUserIds)
			{
				latestByUser.TryGetValue(userId, out var lastRecord);

				var baseTime = lastRecord?.Timestamp ?? TimersStartedOn(call, now);
				var elapsed = (now - baseTime).TotalMinutes;
				var minutesRemaining = personnelTimer.DurationMinutes - elapsed;

				string status;
				if (minutesRemaining > personnelTimer.WarningThresholdMinutes)
					status = "Green";
				else if (minutesRemaining > 0)
					status = "Warning";
				else
					status = "Critical";

				statuses.Add(new PersonnelCallCheckInStatus
				{
					UserId = userId,
					// FullName is intentionally left null here; the controller enriches
					// it from IUserProfileService to avoid pulling that dependency into
					// this service.
					FullName = null,
					LastCheckIn = lastRecord?.Timestamp,
					NeedsCheckIn = minutesRemaining <= 0,
					MinutesRemaining = Math.Round(minutesRemaining, 1),
					Status = status,
					DurationMinutes = personnelTimer.DurationMinutes,
					WarningThresholdMinutes = personnelTimer.WarningThresholdMinutes
				});
			}

			return statuses;
		}

		#endregion Call Personnel Check-In Statuses
	}
}
