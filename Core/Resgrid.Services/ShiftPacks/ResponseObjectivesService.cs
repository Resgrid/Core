using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ResponseObjectives;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Reporting;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM9 response objectives (see <see cref="IResponseObjectivesService"/>). Each call in the range becomes one
	/// <see cref="ResponseCallSample"/> built the way the Reports → Unit times report reads a call: the units' times from
	/// <see cref="CallUnitTimesCalculator"/> over the call status attribution (linked and inferred statuses, custom statuses through their base
	/// type), the first dispatch of any kind (unit, member, group, role), and each member's first on-scene status on the call's record. A time
	/// that cannot be measured is left empty and the evaluator counts the call as no data for that objective.
	/// </summary>
	public sealed class ResponseObjectivesService : IResponseObjectivesService
	{
		/// <summary>Calls per status-history read (the attribution service reads one window per batch).</summary>
		internal const int CallBatch = 500;

		/// <summary>A dispatch stamped this little before the call's received time is the same moment (one save writes both).</summary>
		private static readonly TimeSpan SameMoment = TimeSpan.FromSeconds(60);

		private readonly IShiftPacksService _packs;
		private readonly IDepartmentsService _departments;
		private readonly ICallsRepository _calls;
		private readonly ICallDispatchesRepository _personDispatches;
		private readonly ICallDispatchGroupRepository _groupDispatches;
		private readonly ICallDispatchRoleRepository _roleDispatches;
		private readonly ICallStatusAttributionService _attribution;
		private readonly IUnitsService _units;
		private readonly ICustomStateService _customStates;
		private readonly TimeProvider _clock;

		public ResponseObjectivesService(IShiftPacksService packs, IDepartmentsService departments, ICallsRepository calls, ICallDispatchesRepository personDispatches,
			ICallDispatchGroupRepository groupDispatches, ICallDispatchRoleRepository roleDispatches, ICallStatusAttributionService attribution, IUnitsService units,
			ICustomStateService customStates, TimeProvider clock = null)
		{
			_packs = packs;
			_departments = departments;
			_calls = calls;
			_personDispatches = personDispatches;
			_groupDispatches = groupDispatches;
			_roleDispatches = roleDispatches;
			_attribution = attribution;
			_units = units;
			_customStates = customStates;
			_clock = clock ?? TimeProvider.System;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		private static ShiftPackException Fail(int status, string code, IReadOnlyList<string> errors = null) => new ShiftPackException(status, code, errors);

		private async Task<(Department Department, ResponseObjectiveSet Set, int Revision)> GateAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || !await _packs.IsPackEnabledAsync(departmentId, ShiftPackKeys.ResponseObjectives))
				throw Fail(404, "PackDisabled");
			var access = await _packs.GetAccessAsync(departmentId, userId);
			if (access == null || !access.IsDepartmentAdmin || !access.ResponseObjectives)
				throw Fail(403, "PermissionRequired");
			return await LoadAsync(departmentId);
		}

		private async Task<(Department Department, ResponseObjectiveSet Set, int Revision)> LoadAsync(int departmentId)
		{
			var (set, revision) = await _packs.GetSettingsAsync<ResponseObjectiveSet>(departmentId, ShiftPackKeys.ResponseObjectives);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			return (department, set, revision);
		}

		private DateTime TodayLocal(Department department) => ActivityPointsService.Local(department, Now).Date;

		public async Task<ResponseObjectivesContext> GetContextAsync(int departmentId, string userId)
		{
			try
			{
				var (department, set, revision) = await GateAsync(departmentId, userId);
				return new ResponseObjectivesContext { Enabled = true, Set = set, Revision = revision, TodayLocal = TodayLocal(department) };
			}
			catch (ShiftPackException)
			{
				return new ResponseObjectivesContext { Enabled = false };
			}
		}

		public ResponseObjectiveSet BuildPreset(string presetKey, CultureInfo culture = null)
		{
			var set = ResponseObjectivePresets.Build(presetKey);
			set.Name = ResponseObjectivesText.Get("Preset." + set.PresetKey + ".Name", culture, set.Name);
			foreach (var objective in set.Objectives.Where(o => o != null))
				objective.Name = ResponseObjectivesText.Get("Preset." + set.PresetKey + "." + objective.Key, culture, objective.Name);
			return set;
		}

		/// <summary>Trims keys and names, drops blank and repeated scope values, clears the staff minimum on objectives that do not count staff.</summary>
		public static ResponseObjectiveSet Normalize(ResponseObjectiveSet set)
		{
			if (set == null) return null;
			set.Name = set.Name?.Trim();
			set.PresetKey = ResponseObjectivePresets.All.Contains(set.PresetKey) ? set.PresetKey : ResponseObjectivePresets.Custom;
			set.Objectives = (set.Objectives ?? new List<ResponseObjective>()).Where(o => o != null).ToList();
			foreach (var objective in set.Objectives)
			{
				objective.Key = objective.Key?.Trim().ToLowerInvariant();
				objective.Name = objective.Name?.Trim();
				objective.CallTypes = (objective.CallTypes ?? new List<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim())
					.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				objective.Priorities = (objective.Priorities ?? new List<int>()).Distinct().OrderBy(p => p).ToList();
				objective.GroupIds = (objective.GroupIds ?? new List<int>()).Where(g => g > 0).Distinct().OrderBy(g => g).ToList();
				if (objective.Metric != (int)ResponseObjectiveMetrics.StaffAssembled) objective.MinimumStaff = 0;
			}
			return set;
		}

		public static List<string> ExtraValidation(ResponseObjectiveSet set)
		{
			var errors = new List<string>();
			foreach (var objective in set?.Objectives ?? new List<ResponseObjective>())
			{
				if (objective?.Key != null && !Regex.IsMatch(objective.Key, "^[a-z0-9][a-z0-9-_]*$")) errors.Add("ObjectiveKeyFormat:" + objective.Key);
				if (objective != null && ((objective.CallTypes?.Count ?? 0) > 100 || (objective.Priorities?.Count ?? 0) > 100 || (objective.GroupIds?.Count ?? 0) > 200))
					errors.Add("ObjectiveScope:" + objective.Key);
			}
			return errors;
		}

		public async Task<int> SaveSettingsAsync(int departmentId, string userId, ResponseObjectiveSet set, int? expectedRevision, string ipAddress = null, string userAgent = null)
		{
			await GateAsync(departmentId, userId);
			if (set == null) throw Fail(400, "InvalidSettings", new[] { "Settings" });
			Normalize(set);
			var errors = set.Validate().Concat(ExtraValidation(set)).Distinct().ToList();
			if (errors.Count > 0) throw Fail(400, "InvalidSettings", errors);
			return await _packs.SaveSettingsAsync(departmentId, userId, ShiftPackKeys.ResponseObjectives, set, expectedRevision, ipAddress, userAgent);
		}

		public async Task<ResponseObjectivesReport> GetReportAsync(int departmentId, string userId, DateTime fromLocal, DateTime toLocal, CancellationToken cancellationToken = default)
		{
			var (department, set, _) = await GateAsync(departmentId, userId);
			var from = fromLocal.Date;
			var to = toLocal.Date;
			// Both ends inside the supported years before any day arithmetic (the report reads to the day after the last one).
			if (from.Year < ResponseObjectivesLimits.MinYear || to.Year > ResponseObjectivesLimits.MaxYear || to < from
			    || (to - from).TotalDays + 1 > ResponseObjectivesLimits.MaxRangeDays)
				throw Fail(400, "InvalidRange");
			return await BuildReportAsync(departmentId, department, set, from, to, cancellationToken);
		}

		public async Task<ResponseObjectivesReport> GetReportForDeliveryAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || !await _packs.IsPackEnabledAsync(departmentId, ShiftPackKeys.ResponseObjectives))
				throw Fail(404, "PackDisabled");
			var (department, set, _) = await LoadAsync(departmentId);
			var to = TodayLocal(department);
			return await BuildReportAsync(departmentId, department, set, to.AddDays(1 - ResponseObjectivesLimits.ScheduledRangeDays), to, cancellationToken);
		}

		private async Task<ResponseObjectivesReport> BuildReportAsync(int departmentId, Department department, ResponseObjectiveSet set, DateTime from, DateTime to,
			CancellationToken cancellationToken)
		{
			var report = new ResponseObjectivesReport { From = from, To = to, SetName = set?.Name, PresetKey = set?.PresetKey };
			if (set == null) return report;
			var fromUtc = ActivityPointsService.ToUtc(department, from);
			var untilUtc = ActivityPointsService.ToUtc(department, to.AddDays(1));
			if (untilUtc > Now) untilUtc = Now;
			if (untilUtc <= fromUtc) return report;

			var (samples, truncated, notRead) = await BuildSamplesAsync(departmentId, fromUtc, untilUtc, cancellationToken);
			report.Calls = samples.Count;
			report.Truncated = truncated;
			report.NotRead = notRead;
			foreach (var objective in (set.Objectives ?? new List<ResponseObjective>()).Where(o => o != null && o.Enabled))
				report.Results.Add(ResponseObjectiveEvaluator.Evaluate(objective, samples));
			return report;
		}

		public async Task<(List<ResponseCallSample> Samples, bool Truncated, List<string> NotRead)> BuildSamplesAsync(int departmentId, DateTime fromUtc, DateTime toUtc,
			CancellationToken cancellationToken = default)
		{
			var notRead = new List<string>();
			var calls = ((await _calls.GetAllCallsByDepartmentDateRangeAsync(departmentId, fromUtc, toUtc)) ?? Enumerable.Empty<Call>())
				.Where(c => c != null && c.DepartmentId == departmentId && !c.IsDeleted && c.LoggedOn >= fromUtc && c.LoggedOn < toUtc)
				.OrderBy(c => c.LoggedOn).ThenBy(c => c.CallId).ToList();
			var truncated = calls.Count > ResponseObjectivesLimits.MaxCalls;
			if (truncated) calls = calls.Take(ResponseObjectivesLimits.MaxCalls).ToList();
			if (calls.Count == 0) return (new List<ResponseCallSample>(), false, notRead);

			async Task<List<T>> Optional<T>(string source, Func<Task<IEnumerable<T>>> read)
			{
				try { return ((await read()) ?? Enumerable.Empty<T>()).Where(x => x != null).ToList(); }
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Logging.LogException(ex, "Response objectives: the " + source + " could not be read.");
					notRead.Add(source);
					return new List<T>();
				}
			}

			// The dispatch reads cover only the calls kept (the repositories read by the call's logged time, both ends inclusive), not the whole range.
			var readFrom = calls[0].LoggedOn;
			var readUntil = calls[calls.Count - 1].LoggedOn;
			var personDispatches = (await Optional("personnel dispatches", () => _personDispatches.GetCallDispatchesForCallsInRangeAsync(departmentId, readFrom, readUntil)))
				.ToLookup(d => d.CallId);
			var groupDispatches = (await Optional("group dispatches", () => _groupDispatches.GetCallDispatchGroupsForCallsInRangeAsync(departmentId, readFrom, readUntil)))
				.ToLookup(d => d.CallId);
			var roleDispatches = (await Optional("role dispatches", () => _roleDispatches.GetCallDispatchRolesForCallsInRangeAsync(departmentId, readFrom, readUntil)))
				.ToLookup(d => d.CallId);
			var units = (await Optional("units", async () => (IEnumerable<Unit>)await _units.GetUnitsForDepartmentIncludingDeletedAsync(departmentId)))
				.GroupBy(u => u.UnitId).ToDictionary(g => g.Key, g => g.First());
			var unitBaseTypes = await _units.GetCustomUnitStateBaseTypesAsync(departmentId) ?? new Dictionary<int, int>();
			var personnelBaseTypes = CallStatusLinkage.BuildBaseTypeMap(await _customStates.GetAllCustomStatesForDepartmentAsync(departmentId), CustomStateTypes.Personnel);

			// A source that could not be read leaves what depends on it unknown on every call (the evaluator counts it as no data, never a result).
			var dispatchUnknown = notRead.Contains("personnel dispatches") || notRead.Contains("group dispatches") || notRead.Contains("role dispatches");
			var groupsUnknown = notRead.Contains("group dispatches") || notRead.Contains("units");

			var samples = new List<ResponseCallSample>(calls.Count);
			foreach (var batch in calls.Chunk(CallBatch))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var batchCalls = batch.ToList();
				var timelines = await _attribution.GetUnitTimelinesForCallsAsync(departmentId, batchCalls) ?? new Dictionary<int, List<UnitState>>();
				var unitDispatches = await _attribution.GetUnitDispatchesForCallsAsync(departmentId, batchCalls) ?? new Dictionary<int, List<CallDispatchUnit>>();
				var (logs, logsRead) = await _attribution.GetActionLogsForCallsWithStatusAsync(departmentId, batchCalls);
				logs ??= new Dictionary<int, List<ActionLog>>();
				if (!logsRead && !notRead.Contains("personnel statuses"))
				{
					Logging.LogError("Response objectives: the personnel statuses could not be read for department " + departmentId.ToString(CultureInfo.InvariantCulture) + ".");
					notRead.Add("personnel statuses");
				}
				foreach (var call in batchCalls)
				{
					timelines.TryGetValue(call.CallId, out var timeline);
					unitDispatches.TryGetValue(call.CallId, out var dispatches);
					logs.TryGetValue(call.CallId, out var callLogs);
					var rows = CallUnitTimesCalculator.Compute(dispatches, null, unitBaseTypes, timeline ?? new List<UnitState>()) ?? new List<CallUnitTimesRow>();
					var sample = Sample(call, rows, units, personDispatches[call.CallId].Select(d => d.DispatchedOn),
						groupDispatches[call.CallId].ToList(), roleDispatches[call.CallId].Select(d => d.DispatchedOn), callLogs, personnelBaseTypes);
					sample.DispatchUnknown = dispatchUnknown;
					sample.GroupsUnknown = groupsUnknown;
					sample.StaffUnknown = !logsRead;
					samples.Add(sample);
				}
			}
			return (samples, truncated, notRead);
		}

		/// <summary>One call's times (pure; the tests build calls through it).</summary>
		public static ResponseCallSample Sample(Call call, IReadOnlyCollection<CallUnitTimesRow> rows, IReadOnlyDictionary<int, Unit> units,
			IEnumerable<DateTime> personDispatchTimes, IReadOnlyCollection<CallDispatchGroup> groupDispatches, IEnumerable<DateTime> roleDispatchTimes,
			IEnumerable<ActionLog> logs, IReadOnlyDictionary<int, int> personnelBaseTypes)
		{
			var received = call.DispatchOn.HasValue && call.DispatchOn.Value > call.LoggedOn ? call.DispatchOn.Value : call.LoggedOn;
			var sample = new ResponseCallSample
			{
				CallId = call.CallId, Number = call.Number, Type = ProtectedDataEnvelope.SafeDisplay(call.Type), Priority = call.Priority, LoggedOnUtc = received
			};

			static bool Real(DateTime value) => value.Year >= 2000;
			var dispatchTimes = (rows ?? Array.Empty<CallUnitTimesRow>()).Where(r => r.DispatchedOn.HasValue).Select(r => r.DispatchedOn.Value)
				.Concat(personDispatchTimes ?? Enumerable.Empty<DateTime>())
				.Concat((groupDispatches ?? Array.Empty<CallDispatchGroup>()).Select(g => g.DispatchedOn))
				.Concat(roleDispatchTimes ?? Enumerable.Empty<DateTime>())
				.Where(Real).ToList();
			if (dispatchTimes.Count > 0)
			{
				var first = dispatchTimes.Min();
				// Dispatched in the same save that logged the call (a few seconds' clock skew between the rows): no alarm handling time.
				if (first < received && received - first <= SameMoment) first = received;
				sample.FirstDispatchUtc = first;
			}
			var enroute = (rows ?? Array.Empty<CallUnitTimesRow>()).Where(r => r.EnrouteOn.HasValue && Real(r.EnrouteOn.Value)).Select(r => r.EnrouteOn.Value).ToList();
			if (enroute.Count > 0) sample.FirstEnrouteUtc = enroute.Min();
			var onScene = (rows ?? Array.Empty<CallUnitTimesRow>()).Where(r => r.OnSceneOn.HasValue && Real(r.OnSceneOn.Value)).Select(r => r.OnSceneOn.Value).ToList();
			if (onScene.Count > 0) sample.FirstOnSceneUtc = onScene.Min();

			foreach (var row in rows ?? Array.Empty<CallUnitTimesRow>())
				if (units != null && units.TryGetValue(row.UnitId, out var unit) && unit?.StationGroupId is int station && station > 0)
					sample.GroupIds.Add(station);
			foreach (var group in groupDispatches ?? Array.Empty<CallDispatchGroup>())
				if (group.DepartmentGroupId > 0)
					sample.GroupIds.Add(group.DepartmentGroupId);

			// Each member's first on-scene status on the call's record (custom statuses through their base type).
			foreach (var member in (logs ?? Enumerable.Empty<ActionLog>()).Where(l => l != null && !string.IsNullOrWhiteSpace(l.UserId) && Real(l.Timestamp))
				         .GroupBy(l => l.UserId, StringComparer.OrdinalIgnoreCase))
			{
				var first = member.Where(l => ActivityPointsService.OnSceneBaseTypes.Contains(PersonnelBaseType(l.ActionTypeId, personnelBaseTypes)))
					.Select(l => (DateTime?)l.Timestamp).OrderBy(t => t).FirstOrDefault();
				if (first.HasValue) sample.StaffOnSceneUtc.Add(first.Value);
			}
			sample.StaffOnSceneUtc.Sort();
			return sample;
		}

		internal static int PersonnelBaseType(int actionTypeId, IReadOnlyDictionary<int, int> personnelBaseTypes) =>
			personnelBaseTypes != null && personnelBaseTypes.TryGetValue(actionTypeId, out var custom) ? custom : (int)BuiltInStatusBaseTypes.ForPersonnelStatus(actionTypeId);
	}
}
