using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Reporting;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM9 EMS demand pack (see <see cref="IEmsDemandService"/>): call starts per hour of the week in department-local time, and each
	/// dispatched unit's committed time worked out the way the Reports call unit times report does (<see cref="ICallStatusAttributionService"/>
	/// unit timelines and dispatches → <see cref="CallUnitTimesCalculator"/>), into <see cref="DemandCurveCalculator"/>. The calls are read without
	/// their dispatch lists (the attribution service reads the unit dispatches of the whole range at once), from <see cref="MaxCommitment"/> before
	/// the window so a commitment that crosses its start still counts its in-window time (its call start does not). Committed time is elapsed time,
	/// split into local hours from its instants, so a daylight-saving change neither drops nor adds an hour.
	/// </summary>
	public class EmsDemandService : IEmsDemandService
	{
		/// <summary>A commitment longer than this (a unit never put back in service) counts only this long.</summary>
		public static readonly TimeSpan MaxCommitment = TimeSpan.FromHours(24);

		public const int MaxTypeLength = 100;

		private readonly IShiftPacksService _packs;
		private readonly IDepartmentsService _departments;
		private readonly ICallsService _calls;
		private readonly IUnitsService _units;
		private readonly ICallStatusAttributionService _attribution;
		private readonly ICallsRepository _callRows;

		public EmsDemandService(IShiftPacksService packs, IDepartmentsService departments, ICallsService calls, IUnitsService units,
			ICallStatusAttributionService attribution, ICallsRepository callRows)
		{
			_packs = packs;
			_departments = departments;
			_calls = calls;
			_units = units;
			_attribution = attribution;
			_callRows = callRows;
		}

		public async Task<EmsDemandView> GetAsync(int departmentId, string userId)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.EmsDemand);
			var (settings, revision) = await _packs.GetSettingsAsync<EmsDemandSettings>(departmentId, ShiftPackKeys.EmsDemand);
			return new EmsDemandView
			{
				Settings = Normalize(settings), Revision = revision,
				CallTypes = (await _calls.GetCallTypesForDepartmentAsync(departmentId) ?? new List<CallType>()).Where(t => t != null && !string.IsNullOrWhiteSpace(t.Type))
					.Select(t => ProtectedDataEnvelope.SafeDisplay(t.Type.Trim())).Distinct(StringComparer.CurrentCultureIgnoreCase)
					.OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase).ToList(),
				UnitTypes = (await _units.GetUnitTypesForDepartmentAsync(departmentId) ?? new List<UnitType>()).Where(t => t != null && !string.IsNullOrWhiteSpace(t.Type))
					.Select(t => t.Type.Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase).ToList()
			};
		}

		public async Task<int> SaveSettingsAsync(int departmentId, string userId, EmsDemandSettings settings, int? expectedRevision, string ipAddress = null,
			string userAgent = null)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.EmsDemand);
			if (settings == null)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "Settings" });
			settings = Normalize(settings);
			var errors = settings.Validate();
			if (settings.CallTypes.Concat(settings.UnitTypes).Any(t => t.Length > MaxTypeLength))
				errors.Add("TypeName");
			OperationalPackGate.ThrowIfInvalid(errors);
			return await _packs.SaveSettingsAsync(departmentId, userId, ShiftPackKeys.EmsDemand, settings, expectedRevision, ipAddress, userAgent);
		}

		public async Task<EmsDemandCurveView> BuildCurveAsync(int departmentId, string userId, CancellationToken cancellationToken = default)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.EmsDemand);
			var (saved, _) = await _packs.GetSettingsAsync<EmsDemandSettings>(departmentId, ShiftPackKeys.EmsDemand);
			var settings = Normalize(saved);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var nowUtc = DateTime.UtcNow;
			// Whole weeks ending at the start of today (department local), so every hour of the week is counted the same number of times.
			var toLocal = nowUtc.TimeConverter(department).Date;
			var fromLocal = toLocal.AddDays(-7 * settings.Weeks);
			var fromUtc = fromLocal.DepartmentLocalToUtc(department);
			var toUtc = toLocal.DepartmentLocalToUtc(department);

			// The call rows only (no per-call dispatch reads), from one commitment's length before the window: a unit committed across the window's
			// start counts its in-window time, while only calls logged inside the window count as call starts.
			var calls = ((await _callRows.GetAllCallsByDepartmentDateRangeAsync(departmentId, fromUtc - MaxCommitment, toUtc))?.ToList() ?? new List<Call>())
				.Where(c => c != null && !c.IsDeleted && c.DepartmentId == departmentId && TypeMatches(c.Type, settings.CallTypes)).ToList();
			var starts = calls.Where(c => c.LoggedOn >= fromUtc && c.LoggedOn < toUtc).Select(c => c.LoggedOn.TimeConverter(department)).ToList();
			cancellationToken.ThrowIfCancellationRequested();

			var commitments = new List<UnitCommitment>();
			if (calls.Count > 0)
			{
				var timelines = await _attribution.GetUnitTimelinesForCallsAsync(departmentId, calls) ?? new Dictionary<int, List<UnitState>>();
				var dispatches = await _attribution.GetUnitDispatchesForCallsAsync(departmentId, calls) ?? new Dictionary<int, List<CallDispatchUnit>>();
				var baseTypes = await _units.GetCustomUnitStateBaseTypesAsync(departmentId) ?? new Dictionary<int, int>();
				var units = (await _units.GetUnitsForDepartmentIncludingDeletedAsync(departmentId) ?? new List<Unit>()).Where(u => u != null)
					.GroupBy(u => u.UnitId).ToDictionary(g => g.Key, g => g.First());
				foreach (var call in calls)
				{
					cancellationToken.ThrowIfCancellationRequested();
					timelines.TryGetValue(call.CallId, out var timeline);
					dispatches.TryGetValue(call.CallId, out var callDispatches);
					foreach (var row in CallUnitTimesCalculator.Compute(callDispatches, null, baseTypes, timeline ?? new List<UnitState>()))
					{
						units.TryGetValue(row.UnitId, out var unit);
						if (!TypeMatches(unit?.Type, settings.UnitTypes))
							continue;
						var span = Commitment(row, call, nowUtc);
						// A commitment of a call before the window that ended before it starts is not part of the curve.
						if (span == null || span.Value.EndUtc <= fromUtc || span.Value.StartUtc >= toUtc)
							continue;
						commitments.Add(new UnitCommitment
						{
							UnitId = row.UnitId, StartLocal = span.Value.StartUtc.TimeConverter(department), EndLocal = span.Value.EndUtc.TimeConverter(department),
							StartUtc = span.Value.StartUtc, EndUtc = span.Value.EndUtc
						});
					}
				}
			}

			return new EmsDemandCurveView
			{
				Settings = settings, Curve = DemandCurveCalculator.Build(settings, fromLocal, toLocal, starts, commitments, fromUtc, toUtc, u => u.TimeConverter(department)),
				Commitments = commitments.Count,
				TimeZone = department?.TimeZone
			};
		}

		// ---------------------------------------------------------------- helpers (public static so the tests reach them)

		public static EmsDemandSettings Normalize(EmsDemandSettings settings)
		{
			settings ??= new EmsDemandSettings();
			settings.CallTypes = Clean(settings.CallTypes);
			settings.UnitTypes = Clean(settings.UnitTypes);
			settings.PlannedUnits ??= new List<int>();
			return settings;
		}

		private static List<string> Clean(IEnumerable<string> values) =>
			(values ?? Enumerable.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();

		/// <summary>True when the filter is empty or holds the value (any case). A protected (enveloped) value never matches a filter.</summary>
		public static bool TypeMatches(string value, IReadOnlyCollection<string> filter)
		{
			if (filter == null || filter.Count == 0)
				return true;
			if (string.IsNullOrWhiteSpace(value) || ProtectedDataEnvelope.HasEnvelopePrefix(value))
				return false;
			var trimmed = value.Trim();
			return filter.Any(f => string.Equals(f, trimmed, StringComparison.CurrentCultureIgnoreCase));
		}

		/// <summary>
		/// A unit's commitment to a call in UTC: from dispatch (else its first engaged status) until back in service (else cleared, released, the
		/// call's close, or now for a call still open), at most <see cref="MaxCommitment"/>. Null when the row has no start or no positive span.
		/// </summary>
		public static (DateTime StartUtc, DateTime EndUtc)? Commitment(CallUnitTimesRow row, Call call, DateTime nowUtc)
		{
			if (row == null)
				return null;
			var start = row.DispatchedOn ?? row.EnrouteOn ?? row.OnSceneOn ?? row.StagingOn ?? row.Timeline?.OrderBy(t => t.Timestamp).Select(t => (DateTime?)t.Timestamp).FirstOrDefault();
			if (!start.HasValue)
				return null;
			var end = row.InServiceOn ?? row.ClearedOn ?? row.ReleasedOn ?? call?.ClosedOn ?? nowUtc;
			if (end > start.Value + MaxCommitment)
				end = start.Value + MaxCommitment;
			if (end <= start.Value)
				return null;
			return (start.Value, end);
		}
	}
}
