using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ContentNotices;
using Resgrid.Model;
using Resgrid.Model.Coverage;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM4 look-ahead coverage analyzer and shortfall alerts (free; shifts plan SM4, SF-11, VS17, VS18; §12.2 F3). Reads the roster's
	/// resolved shift days for the look-ahead (date-bounded), the SM3 seat fill when rotations are on and the members available for each day
	/// when availability is on, and turns them into needs with <see cref="ShiftCoverageAnalyzer"/>. Worker 105 stores them as alerts (one per
	/// department and fingerprint), tells the schedulers once about each new one in one digest per department and raises ShiftUnderstaffed /
	/// ShiftCoverageRestored. Days that have started are never analyzed and their alerts are left as they are.
	/// </summary>
	public class ShiftCoverageService : IShiftCoverageService
	{
		/// <summary>The worker's look-ahead: department-local dates from today through today + 7.</summary>
		public const int LookAheadDays = 7;

		/// <summary>The most days the look-ahead page and the v4 route read.</summary>
		public const int MaxPageDays = 31;

		/// <summary>The most days one <see cref="AnalyzeAsync"/> call reads.</summary>
		public const int MaxAnalyzeDays = 92;

		private readonly IShiftCoverageAlertsRepository _alerts;
		private readonly IRosterReadRepository _definitions;
		private readonly Lazy<IRosterService> _roster;
		private readonly Lazy<IShiftPositionsService> _positions;
		private readonly Lazy<IShiftRotationService> _rotations;
		private readonly Lazy<IMemberAvailabilityService> _availability;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IDepartmentSettingsService _settings;
		private readonly IFeatureToggleService _flags;
		private readonly Lazy<IAuthorizationService> _authorization;
		private readonly Lazy<ICommunicationService> _communication;
		private readonly IUserProfileService _profiles;
		private readonly IEventAggregator _events;

		public ShiftCoverageService(IShiftCoverageAlertsRepository alerts, IRosterReadRepository definitions, Lazy<IRosterService> roster,
			Lazy<IShiftPositionsService> positions, Lazy<IShiftRotationService> rotations, Lazy<IMemberAvailabilityService> availability,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IDepartmentSettingsService settings,
			IFeatureToggleService flags, Lazy<IAuthorizationService> authorization, Lazy<ICommunicationService> communication, IUserProfileService profiles,
			IEventAggregator events)
		{
			_alerts = alerts;
			_definitions = definitions;
			_roster = roster;
			_positions = positions;
			_rotations = rotations;
			_availability = availability;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_settings = settings;
			_flags = flags;
			_authorization = authorization;
			_communication = communication;
			_profiles = profiles;
			_events = events;
		}

		/// <summary>One department's analyzed days: the needs, the days that could not be read in full and the names and groups the pages use.</summary>
		private sealed class Scan
		{
			public List<ShiftDaySchedule> Schedules { get; set; } = new List<ShiftDaySchedule>();
			public List<ShiftCoverageNeed> Needs { get; set; } = new List<ShiftCoverageNeed>();
			public HashSet<int> Uncertain { get; } = new HashSet<int>();
			public List<DepartmentGroup> Groups { get; set; } = new List<DepartmentGroup>();
			public Dictionary<int, string> RoleNames { get; set; } = new Dictionary<int, string>();
			public Dictionary<int, string> GroupNames { get; set; } = new Dictionary<int, string>();
			public Dictionary<int, string> PositionNames { get; } = new Dictionary<int, string>();

			/// <summary>Shift id to its groups' department group ids (shift-wide needs are seen by those groups' admins).</summary>
			public Dictionary<int, List<int>> ShiftGroupIds { get; } = new Dictionary<int, List<int>>();
		}

		#region Flag and access

		public async Task<bool> IsEnabledAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				var modules = await _settings.GetDepartmentModuleSettingsAsync(departmentId);
				if (modules?.ShiftsDisabled == true)
					return false;
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsCoverage, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts coverage: the module setting or the feature flag could not be read; coverage stays off.");
				return false;
			}
		}

		public async Task<ShiftCoverageAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new ShiftCoverageAccess { Enabled = await IsEnabledAsync(departmentId) };
			if (!access.Enabled || string.IsNullOrWhiteSpace(userId))
				return access;

			// The shift management scope: department admins and Create Shift role holders see every group; group admins their own (and
			// child) groups. Deleted and disabled members supervise nothing.
			var scope = await _authorization.Value.GetShiftManagementScopeAsync(userId, departmentId) ?? ShiftManagementScope.None();
			access.AllGroups = scope.AllGroups;
			access.GroupIds = new HashSet<int>(scope.GroupIds ?? new HashSet<int>());
			return access;
		}

		#endregion Flag and access

		#region Reads

		public async Task<List<ShiftCoverageNeed>> AnalyzeAsync(int departmentId, DateTime fromLocal, DateTime toLocal, CancellationToken cancellationToken = default)
		{
			if (!await IsEnabledAsync(departmentId))
				return new List<ShiftCoverageNeed>();
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return new List<ShiftCoverageNeed>();

			var (from, to) = Range(fromLocal, toLocal, MaxAnalyzeDays);
			return (await ScanAsync(department, from, to, DateTime.UtcNow, cancellationToken)).Needs;
		}

		public async Task<List<ShiftCoverageAlert>> GetOpenAlertsAsync(int departmentId, int daysAhead)
		{
			if (!await IsEnabledAsync(departmentId))
				return new List<ShiftCoverageAlert>();
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return new List<ShiftCoverageAlert>();

			var nowUtc = DateTime.UtcNow;
			var today = LocalToday(department, nowUtc);
			return await OpenAlertsAsync(departmentId, today, today.AddDays(Math.Max(0, Math.Min(daysAhead, MaxAnalyzeDays))), nowUtc);
		}

		public async Task<ShiftCoverageLookAhead> GetOpenAlertsForUserAsync(int departmentId, string userId, int daysAhead, CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.CanView)
				return null;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return null;

			var nowUtc = DateTime.UtcNow;
			var today = LocalToday(department, nowUtc);
			var result = new ShiftCoverageLookAhead { FromLocal = today, ToLocal = today.AddDays(Math.Max(0, Math.Min(daysAhead, MaxPageDays))) };
			var alerts = await OpenAlertsAsync(departmentId, result.FromLocal, result.ToLocal, nowUtc);
			if (alerts.Count == 0)
				return result;

			var shiftGroups = await ShiftGroupIdsAsync(departmentId, cancellationToken);
			result.OpenAlerts = alerts.Where(a => access.Sees(a.DepartmentGroupId, shiftGroups.TryGetValue(a.ShiftId, out var ids) ? ids : null)).ToList();
			try
			{
				foreach (var group in await _groups.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>())
					if (group != null)
						result.GroupNames.TryAdd(group.DepartmentGroupId, group.Name);
				foreach (var role in await _roles.GetRolesForDepartmentAsync(departmentId) ?? new List<PersonnelRole>())
					if (role != null)
						result.RoleNames.TryAdd(role.PersonnelRoleId, role.Name);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts coverage: group and role names could not be read.");
			}
			await AddAlertNamesAsync(departmentId, result, cancellationToken);
			return result;
		}

		public async Task<ShiftCoverageLookAhead> GetLookAheadAsync(int departmentId, string userId, int days, int? groupId = null,
			CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.CanView)
				return null;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return null;

			var nowUtc = DateTime.UtcNow;
			var today = LocalToday(department, nowUtc);
			var last = today.AddDays(Math.Max(1, Math.Min(days, MaxPageDays)) - 1);
			var scan = await ScanAsync(department, today, last, nowUtc, cancellationToken);

			bool Visible(int? needGroupId, int shiftId)
			{
				if (groupId.HasValue && needGroupId != groupId)
				{
					// A group filter keeps the group's needs and the shift-wide needs of shifts that have the group.
					if (needGroupId.HasValue || !(scan.ShiftGroupIds.TryGetValue(shiftId, out var onShift) && onShift.Contains(groupId.Value)))
						return false;
				}
				return access.Sees(needGroupId, scan.ShiftGroupIds.TryGetValue(shiftId, out var ids) ? ids : null);
			}

			var alerts = await OpenAlertsAsync(departmentId, today, last, nowUtc);
			var result = new ShiftCoverageLookAhead
			{
				FromLocal = today,
				ToLocal = last,
				Needs = scan.Needs.Where(n => Visible(n.GroupId, n.ShiftId)).ToList(),
				RoleNames = scan.RoleNames,
				GroupNames = scan.GroupNames
			};

			// Alerts on shifts the scan did not see (a day that started, a shift since removed) still need their shift's groups.
			if (alerts.Any(a => !scan.ShiftGroupIds.ContainsKey(a.ShiftId)))
				foreach (var pair in await ShiftGroupIdsAsync(departmentId, cancellationToken))
					scan.ShiftGroupIds.TryAdd(pair.Key, pair.Value);
			result.OpenAlerts = alerts.Where(a => Visible(a.DepartmentGroupId, a.ShiftId)).ToList();

			foreach (var schedule in scan.Schedules)
				result.ShiftNames[schedule.Shift.ShiftId] = schedule.Shift.Name;
			foreach (var pair in scan.PositionNames)
				result.PositionNames[pair.Key] = pair.Value;
			if (result.OpenAlerts.Any(a => !result.ShiftNames.ContainsKey(a.ShiftId) || (a.ShiftPositionId.HasValue && !result.PositionNames.ContainsKey(a.ShiftPositionId.Value))))
				await AddAlertNamesAsync(departmentId, result, cancellationToken);
			return result;
		}

		private async Task<List<ShiftCoverageAlert>> OpenAlertsAsync(int departmentId, DateTime fromLocal, DateTime toLocal, DateTime nowUtc) =>
			((await _alerts.GetOpenAsync(departmentId, fromLocal, toLocal)) ?? new List<ShiftCoverageAlert>())
			.Where(a => a != null && a.EndsOnUtc > nowUtc).OrderBy(a => a.StartsOnUtc).ThenBy(a => a.ShiftCoverageAlertId).ToList();

		private async Task<Dictionary<int, List<int>>> ShiftGroupIdsAsync(int departmentId, CancellationToken cancellationToken)
		{
			var shifts = await _definitions.GetShiftDefinitionsAsync(departmentId, cancellationToken) ?? new List<Shift>();
			return shifts.Where(s => s != null).GroupBy(s => s.ShiftId).ToDictionary(g => g.Key,
				g => (g.First().Groups ?? new List<ShiftGroup>()).Where(x => x != null).Select(x => x.DepartmentGroupId).Distinct().ToList());
		}

		private async Task AddAlertNamesAsync(int departmentId, ShiftCoverageLookAhead result, CancellationToken cancellationToken)
		{
			try
			{
				foreach (var shift in await _definitions.GetShiftDefinitionsAsync(departmentId, cancellationToken) ?? new List<Shift>())
					if (shift != null)
						result.ShiftNames.TryAdd(shift.ShiftId, shift.Name);
				foreach (var shiftId in result.OpenAlerts.Where(a => a.ShiftPositionId.HasValue && !result.PositionNames.ContainsKey(a.ShiftPositionId.Value))
					         .Select(a => a.ShiftId).Distinct())
					foreach (var position in await _positions.Value.GetPositionsAsync(departmentId, shiftId) ?? new List<ShiftPosition>())
						if (position != null)
							result.PositionNames.TryAdd(position.ShiftPositionId, position.Name);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				// Names only: the page shows the ids instead.
				Logging.LogException(ex, "Shifts coverage: alert names could not be read.");
			}
		}

		#endregion Reads

		#region Analysis

		private async Task<Scan> ScanAsync(Department department, DateTime fromLocal, DateTime toLocal, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var departmentId = department.DepartmentId;
			var scan = new Scan();
			// A failed roster read throws (RosterUnavailableException): no alert is ever resolved from a read that did not happen.
			scan.Schedules = ((await _roster.Value.GetSchedulesForLocalDatesAsync(departmentId, fromLocal, toLocal, null, RosterChecks.None, cancellationToken))
					?? new List<ShiftDaySchedule>())
				.Where(s => ShiftCoverageAnalyzer.IsAhead(s, nowUtc)).OrderBy(s => s.StartsOnUtc).ToList();

			scan.Groups = (await _groups.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>()).Where(g => g != null).ToList();
			scan.GroupNames = scan.Groups.GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First().Name);
			scan.RoleNames = (await _roles.GetRolesForDepartmentAsync(departmentId) ?? new List<PersonnelRole>()).Where(r => r != null)
				.GroupBy(r => r.PersonnelRoleId).ToDictionary(g => g.Key, g => g.First().Name);
			foreach (var schedule in scan.Schedules)
			{
				scan.ShiftGroupIds[schedule.Shift.ShiftId] = (schedule.Shift.Groups ?? new List<ShiftGroup>()).Where(g => g != null)
					.Select(g => g.DepartmentGroupId).Distinct().ToList();
				// Leave could not be read: someone on leave may look on duty, so a need may look filled. Its alerts are not resolved from it.
				if (schedule.LeaveUnavailable)
					scan.Uncertain.Add(schedule.Day.ShiftDayId);
			}

			if (scan.Schedules.Count == 0)
				return scan;

			var fills = await PositionFillsAsync(departmentId, scan, cancellationToken);
			var available = await AvailableCountsAsync(departmentId, scan.Schedules);
			foreach (var schedule in scan.Schedules)
			{
				fills.TryGetValue(schedule.Day.ShiftDayId, out var dayFills);
				available.TryGetValue(schedule.Day.ShiftDayId, out var count);
				scan.Needs.AddRange(ShiftCoverageAnalyzer.Analyze(schedule, dayFills, scan.RoleNames, scan.GroupNames, count));
			}

			return scan;
		}

		/// <summary>
		/// The SM3 seat fill of each day whose shift has required positions (only while Shifts.Rotations is on), from
		/// <see cref="IShiftPositionsService.EvaluateDayAsync"/>: seats without a time window at the day's start, windowed seats at the minute
		/// their window opens. A day whose seats could not be read is uncertain.
		/// </summary>
		private async Task<Dictionary<int, List<PositionFill>>> PositionFillsAsync(int departmentId, Scan scan, CancellationToken cancellationToken)
		{
			var result = new Dictionary<int, List<PositionFill>>();
			bool rotationsOn;
			try
			{
				rotationsOn = await _rotations.Value.IsEnabledAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts coverage: the rotations flag could not be read; seats are not analyzed.");
				rotationsOn = false;
			}
			if (!rotationsOn)
				return result;

			foreach (var shiftDays in scan.Schedules.GroupBy(s => s.Shift.ShiftId))
			{
				cancellationToken.ThrowIfCancellationRequested();
				List<ShiftPosition> positions;
				try
				{
					positions = (await _positions.Value.GetPositionsAsync(departmentId, shiftDays.Key) ?? new List<ShiftPosition>()).Where(p => p != null && !p.IsDeleted).ToList();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts coverage: the positions of shift {shiftDays.Key} could not be read.");
					foreach (var schedule in shiftDays)
						scan.Uncertain.Add(schedule.Day.ShiftDayId);
					continue;
				}

				foreach (var position in positions)
					scan.PositionNames[position.ShiftPositionId] = position.Name;
				var required = positions.Where(p => p.IsRequired && p.MinimumCount > 0).ToList();
				if (required.Count == 0)
					continue;
				var minutes = required.Select(WindowStart).Distinct().ToList();

				foreach (var schedule in shiftDays)
				{
					var dayId = schedule.Day.ShiftDayId;
					try
					{
						var fills = new List<PositionFill>();
						foreach (var minute in minutes)
						{
							DateTime? at = null;
							if (minute.HasValue)
							{
								at = schedule.StartsOnUtc.AddMinutes(minute.Value);
								// The seat's window never opens during this day.
								if (at.Value >= schedule.EndsOnUtc)
									continue;
							}

							var day = await _positions.Value.EvaluateDayAsync(departmentId, dayId, at);
							if (day == null)
								throw new InvalidOperationException($"The seats of shift day {dayId} could not be evaluated.");
							var ids = new HashSet<int>(required.Where(p => WindowStart(p) == minute).Select(p => p.ShiftPositionId));
							fills.AddRange((day.Positions ?? new List<PositionFill>()).Where(f => f?.Position != null && ids.Contains(f.Position.ShiftPositionId)));
						}

						result[dayId] = fills;
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Shifts coverage: the seats of shift day {dayId} could not be read; its alerts stay as they are.");
						scan.Uncertain.Add(dayId);
					}
				}
			}

			return result;
		}

		private static int? WindowStart(ShiftPosition position) =>
			position.ActiveFromMinute.HasValue && position.ActiveToMinute.HasValue ? position.ActiveFromMinute : null;

		/// <summary>
		/// Members available for the whole of each day and not already on it (availability, SM4), only while availability is on. A failed read
		/// counts nobody: the count is a hint, never a reason to fail the pass.
		/// </summary>
		private async Task<Dictionary<int, int>> AvailableCountsAsync(int departmentId, List<ShiftDaySchedule> schedules)
		{
			var result = new Dictionary<int, int>();
			IMemberAvailabilityService availability;
			try
			{
				availability = _availability.Value;
				if (availability == null || !await availability.IsEnabledAsync(departmentId))
					return result;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts coverage: availability could not be read; nobody is counted as available.");
				return result;
			}

			foreach (var window in schedules.GroupBy(s => (s.StartsOnUtc, s.EndsOnUtc)))
			{
				List<string> userIds = null;
				try
				{
					userIds = (await availability.GetAvailableForAsync(departmentId, window.Key.StartsOnUtc, window.Key.EndsOnUtc) ?? new List<AvailabilityWindow>())
						.Where(w => w != null).Select(w => w.UserId).ToList();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "Shifts coverage: available members could not be read; nobody is counted as available.");
				}

				foreach (var schedule in window)
					result[schedule.Day.ShiftDayId] = userIds == null ? 0 : ShiftCoverageAnalyzer.AvailableCount(userIds, schedule);
			}

			return result;
		}

		#endregion Analysis

		#region Worker pass

		public async Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
			// Department-local dates run up to a day either side of UTC.
			var from = nowUtc.Date.AddDays(-1);
			var to = nowUtc.Date.AddDays(LookAheadDays + 1);
			var departmentIds = new SortedSet<int>((await _alerts.GetDepartmentIdsWithShiftDaysAsync(from, to, cancellationToken)) ?? new List<int>());
			departmentIds.UnionWith((await _alerts.GetDepartmentIdsWithOpenAlertsAsync(from, cancellationToken)) ?? new List<int>());

			var changed = 0;
			foreach (var departmentId in departmentIds.Where(id => id > 0))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					changed += await RunDepartmentAsync(departmentId, nowUtc, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts coverage: the analyzer pass failed for department {departmentId}; it retries on the next pass.");
				}
			}

			return changed;
		}

		/// <summary>One department's pass: analyze, write the plan, tell the schedulers about the new alerts. Returns the alerts changed.</summary>
		internal async Task<int> RunDepartmentAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync(departmentId))
				return 0;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return 0;

			var today = LocalToday(department, nowUtc);
			var last = today.AddDays(LookAheadDays);
			var scan = await ScanAsync(department, today, last, nowUtc, cancellationToken);
			var existing = (await _alerts.GetForDaysAsync(departmentId, today, last)) ?? new List<ShiftCoverageAlert>();
			var plan = ShiftCoverageAnalyzer.Plan(existing, scan.Needs, scan.Uncertain, nowUtc);

			var changed = 0;
			var open = new List<ShiftCoverageAlert>();
			foreach (var need in plan.Inserts)
			{
				ShiftCoverageAlert row;
				try
				{
					row = await _alerts.InsertAsync(ShiftCoverageAnalyzer.NewAlert(departmentId, need, nowUtc), cancellationToken);
					changed++;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception)
				{
					// The unique department + fingerprint index: another host wrote the same need first, or the shift day moved to a date outside
					// the read range. The stored row is the alert; it is updated instead.
					var stored = await _alerts.GetByFingerprintAsync(departmentId, need.Fingerprint);
					if (stored == null)
						throw;
					var reopened = stored.ResolvedOn.HasValue;
					var countsChanged = ShiftCoverageAnalyzer.Apply(stored, need, nowUtc);
					stored.ResolvedOn = null;
					await _alerts.UpdateAsync(stored, cancellationToken);
					row = stored;
					if (reopened || countsChanged)
						changed++;
					if (reopened && stored.NotifiedOn.HasValue)
						Raise(stored, ShiftCoverageWorkflowChanges.Understaffed, nowUtc);
				}

				open.Add(row ?? ShiftCoverageAnalyzer.NewAlert(departmentId, need, nowUtc));
			}

			foreach (var (alert, need) in plan.Updates)
			{
				if (ShiftCoverageAnalyzer.Apply(alert, need, nowUtc))
					changed++;
				await _alerts.UpdateAsync(alert, cancellationToken);
				open.Add(alert);
			}

			foreach (var (alert, need) in plan.Reopens)
			{
				ShiftCoverageAnalyzer.Apply(alert, need, nowUtc);
				alert.ResolvedOn = null;
				await _alerts.UpdateAsync(alert, cancellationToken);
				changed++;
				open.Add(alert);
				// Told before (NotifiedOn is kept, so no second digest): workflows still see it go short again.
				if (alert.NotifiedOn.HasValue)
					Raise(alert, ShiftCoverageWorkflowChanges.Understaffed, nowUtc);
			}

			foreach (var alert in plan.Resolves)
			{
				alert.ResolvedOn = nowUtc;
				await _alerts.UpdateAsync(alert, cancellationToken);
				changed++;
				if (alert.NotifiedOn.HasValue)
					Raise(alert, ShiftCoverageWorkflowChanges.Restored, nowUtc);
			}

			var unnotified = open.Where(a => !a.NotifiedOn.HasValue).ToList();
			if (unnotified.Count > 0)
			{
				foreach (var alert in await NotifyAsync(department, unnotified, scan, cancellationToken))
				{
					alert.NotifiedOn = nowUtc;
					await _alerts.UpdateAsync(alert, cancellationToken);
					Raise(alert, ShiftCoverageWorkflowChanges.Understaffed, nowUtc);
				}
			}

			return changed;
		}

		private void Raise(ShiftCoverageAlert alert, ShiftCoverageWorkflowChanges change, DateTime nowUtc)
		{
			try
			{
				_events?.SendMessage(new ShiftCoverageWorkflowEvent
				{
					DepartmentId = alert.DepartmentId,
					Change = change,
					AlertId = alert.ShiftCoverageAlertId,
					ShiftId = alert.ShiftId,
					ShiftDayId = alert.ShiftDayId,
					Kind = alert.Kind,
					GroupId = alert.DepartmentGroupId,
					PositionId = alert.ShiftPositionId,
					RoleId = alert.RoleId,
					StartsOn = alert.StartsOnUtc,
					EndsOn = alert.EndsOnUtc,
					Required = alert.Required,
					Filled = alert.Filled,
					HoursAhead = ShiftCoverageAnalyzer.HoursAhead(alert.StartsOnUtc, nowUtc),
					OccurredOn = nowUtc
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts coverage: a coverage workflow event could not be raised.");
			}
		}

		/// <summary>
		/// The scheduler digest for the new alerts: department admins read all of them, group admins those of their groups; one notice per
		/// reader set, each reader in their own language (inactive members are never addressed). Returns the alerts that count as told: those
		/// a notice reached, and those nobody could be told about (no reader, or a host that does not transmit: a retry would deliver nothing).
		/// An alert whose every notice failed stays untold for the next pass.
		/// </summary>
		private async Task<List<ShiftCoverageAlert>> NotifyAsync(Department department, List<ShiftCoverageAlert> alerts, Scan scan, CancellationToken cancellationToken)
		{
			var departmentId = department.DepartmentId;
			Dictionary<string, List<ShiftCoverageAlert>> readers;
			try
			{
				var admins = ((await _departments.GetActiveAdminsForDepartmentAsync(departmentId)) ?? new List<Model.Identity.IdentityUser>())
					.Where(u => u != null).Select(u => u.Id).ToList();
				var groupAdmins = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
					.Where(a => a != null && a.DepartmentId == departmentId).ToList();
				readers = ShiftCoverageAnalyzer.Recipients(alerts, admins, groupAdmins, scan.Groups, scan.ShiftGroupIds);

				var active = await _departments.GetActiveMemberUserIdsAsync(departmentId);
				if (active != null)
				{
					var current = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
					foreach (var userId in readers.Keys.Where(id => !current.Contains(id)).ToList())
						readers.Remove(userId);
				}
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				Logging.LogException(ex, "Shifts coverage: the schedulers could not be read; the digest is sent on the next pass.");
				return new List<ShiftCoverageAlert>();
			}

			if (readers.Count == 0 || !ConfigHelper.CanTransmit(departmentId))
				return alerts;

			var told = new HashSet<ShiftCoverageAlert>();
			foreach (var set in readers.GroupBy(r => string.Join(",", r.Value.Select(a => a.Fingerprint))))
			{
				var list = set.First().Value;
				int sent;
				try
				{
					sent = await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, departmentId, set.Select(r => r.Key).ToList(),
						(culture, dept) => Digest(list, scan, dept ?? department, culture), EventCode(departmentId), "Coverage digest", cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "Shifts coverage: a coverage digest could not be sent.");
					sent = 0;
				}

				if (sent > 0)
					told.UnionWith(list);
			}

			var reached = new HashSet<ShiftCoverageAlert>(readers.Values.SelectMany(v => v));
			return alerts.Where(a => told.Contains(a) || !reached.Contains(a)).ToList();
		}

		/// <summary>The digest in one culture: the shift, its local date and start, the need and the shortfall per alert. Ids, names and counts only.</summary>
		public static ContentNoticeDelivery.Notice Digest(IReadOnlyList<ShiftCoverageAlert> alerts, IReadOnlyDictionary<int, string> shiftNames,
			IReadOnlyDictionary<int, string> groupNames, IReadOnlyDictionary<int, string> roleNames, IReadOnlyDictionary<int, string> positionNames,
			Department department, CultureInfo culture)
		{
			culture ??= ContentNoticeText.English;
			string ShiftName(ShiftCoverageAlert a) => Lookup(shiftNames, a.ShiftId) ?? "#" + a.ShiftId.ToString(CultureInfo.InvariantCulture);
			string When(ShiftCoverageAlert a)
			{
				var start = department == null ? a.StartsOnUtc : DateTime.SpecifyKind(a.StartsOnUtc, DateTimeKind.Utc).TimeConverter(department);
				return a.Day.ToString("d", culture) + " " + start.ToString("t", culture);
			}

			var first = alerts[0];
			var title = alerts.Count == 1
				? ContentNoticeText.Format("ShiftCoverage.Digest.TitleOne", culture, ShiftName(first), first.Day.ToString("d", culture))
				: ContentNoticeText.Format("ShiftCoverage.Digest.Title", culture, alerts.Count);
			var lines = alerts.Take(ShiftCoverageAnalyzer.MaxDigestLines)
				.Select(a => ContentNoticeText.Format("ShiftCoverage.Digest.Line", culture, ShiftName(a), When(a), NeedText(a, groupNames, roleNames, positionNames, culture),
					a.Shortfall, a.Required))
				.ToList();
			if (alerts.Count > ShiftCoverageAnalyzer.MaxDigestLines)
				lines.Add(ContentNoticeText.Format("ShiftCoverage.Digest.More", culture, alerts.Count - ShiftCoverageAnalyzer.MaxDigestLines));
			lines.Add(ContentNoticeText.Format("ShiftCoverage.Digest.Footer", culture, Link()));
			return new ContentNoticeDelivery.Notice(title, string.Join("\n", lines));
		}

		private static ContentNoticeDelivery.Notice Digest(IReadOnlyList<ShiftCoverageAlert> alerts, Scan scan, Department department, CultureInfo culture)
		{
			var shiftNames = scan.Schedules.GroupBy(s => s.Shift.ShiftId).ToDictionary(g => g.Key, g => g.First().Shift.Name);
			return Digest(alerts, shiftNames, scan.GroupNames, scan.RoleNames, scan.PositionNames, department, culture);
		}

		/// <summary>"Engineer in Station 1", "position Captain", "minimum complement Crew" in the reader's language.</summary>
		public static string NeedText(ShiftCoverageAlert alert, IReadOnlyDictionary<int, string> groupNames, IReadOnlyDictionary<int, string> roleNames,
			IReadOnlyDictionary<int, string> positionNames, CultureInfo culture)
		{
			string need;
			switch ((ShiftCoverageAlertKinds)alert.Kind)
			{
				case ShiftCoverageAlertKinds.GroupRole:
					need = (alert.RoleId.HasValue ? Lookup(roleNames, alert.RoleId.Value) : null) ?? "#" + (alert.RoleId ?? 0).ToString(CultureInfo.InvariantCulture);
					break;
				case ShiftCoverageAlertKinds.Position:
					need = ContentNoticeText.Format("ShiftCoverage.Need.Position", culture, PositionName(alert, positionNames));
					break;
				default:
					need = ContentNoticeText.Format("ShiftCoverage.Need.Complement", culture, PositionName(alert, positionNames));
					break;
			}

			if (!alert.DepartmentGroupId.HasValue)
				return need;
			var group = Lookup(groupNames, alert.DepartmentGroupId.Value) ?? "#" + alert.DepartmentGroupId.Value.ToString(CultureInfo.InvariantCulture);
			return ContentNoticeText.Format("ShiftCoverage.Need.InGroup", culture, need, group);
		}

		private static string PositionName(ShiftCoverageAlert alert, IReadOnlyDictionary<int, string> positionNames) =>
			(alert.ShiftPositionId.HasValue ? Lookup(positionNames, alert.ShiftPositionId.Value) : null) ??
			"#" + (alert.ShiftPositionId ?? 0).ToString(CultureInfo.InvariantCulture);

		private static string Lookup(IReadOnlyDictionary<int, string> names, int id) =>
			names != null && names.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;

		/// <summary>The look-ahead page.</summary>
		public static string Link() => (Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/') + "/User/ShiftCoverage";

		/// <summary>"N" codes go to the notifications channel (<c>NovuProvider.GetAndroidChannelName</c>).</summary>
		public static string EventCode(int departmentId) => "NSC:" + departmentId.ToString(CultureInfo.InvariantCulture);

		#endregion Worker pass

		#region Helpers

		private static DateTime LocalToday(Department department, DateTime nowUtc) =>
			DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).TimeConverter(department).Date;

		private static (DateTime From, DateTime To) Range(DateTime fromLocal, DateTime toLocal, int maxDays)
		{
			var from = fromLocal.Date;
			var to = toLocal.Date;
			if (to < from)
				(from, to) = (to, from);
			if ((to - from).TotalDays >= maxDays)
				to = from.AddDays(maxDays - 1);
			return (from, to);
		}

		#endregion Helpers
	}
}
