using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shift-driven staffing (shifts plan §13, slice SA). Each pass loads the department's on-duty windows (running now or starting
	/// within the look-ahead), its open windows, each member's latest staffing and status, and applies what
	/// <see cref="ShiftDutyStaffingPlanner"/> decides. Staffing is written as an automated change (no member or supervisor push; screens
	/// still refresh). One member's failure never stops the others; a failed change is retried on later passes.
	/// </summary>
	public class ShiftStaffingAutomationService : IShiftStaffingAutomationService
	{
		/// <summary>Rows of windows that started this many days ago are still loaded (the longest shift the on-duty read looks back for, plus one).</summary>
		public const int RecentWindowDays = ShiftsService.ActiveShiftLookBackDays + 1;

		public const int RetentionDays = 180;

		private const int PruneBatch = 5000;

		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IShiftDutyStaffingChangesRepository _changesRepository;
		private readonly IShiftsService _shiftsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUserStateService _userStateService;
		private readonly IActionLogsService _actionLogsService;
		private readonly ICustomStateService _customStateService;
		private readonly IScheduledTasksService _scheduledTasksService;
		private readonly IMemberLeaveService _memberLeaveService;

		public ShiftStaffingAutomationService(IDepartmentSettingsService departmentSettingsService, IShiftDutyStaffingChangesRepository changesRepository,
			IShiftsService shiftsService, IDepartmentsService departmentsService, IUserStateService userStateService, IActionLogsService actionLogsService,
			ICustomStateService customStateService, IScheduledTasksService scheduledTasksService, IMemberLeaveService memberLeaveService)
		{
			_memberLeaveService = memberLeaveService;
			_departmentSettingsService = departmentSettingsService;
			_changesRepository = changesRepository;
			_shiftsService = shiftsService;
			_departmentsService = departmentsService;
			_userStateService = userStateService;
			_actionLogsService = actionLogsService;
			_customStateService = customStateService;
			_scheduledTasksService = scheduledTasksService;
		}

		public Task<ShiftStaffingAutomationConfig> GetConfigAsync(int departmentId, bool bypassCache = false) =>
			_departmentSettingsService.GetShiftStaffingAutomationConfigAsync(departmentId, bypassCache);

		public async Task<ShiftStaffingAutomationConfig> SaveConfigAsync(int departmentId, ShiftStaffingAutomationConfig config, CancellationToken cancellationToken = default)
		{
			var stored = (config ?? new ShiftStaffingAutomationConfig()).Normalized();
			await _departmentSettingsService.SetShiftStaffingAutomationConfigAsync(departmentId, stored, cancellationToken);
			return stored;
		}

		public async Task<ShiftStaffingAutomationConfig> SetShiftCoveredAsync(int departmentId, int shiftId, bool covered, CancellationToken cancellationToken = default)
		{
			var config = await GetConfigAsync(departmentId, true);
			if (!config.SetShiftCovered(shiftId, covered))
				return config;

			return await SaveConfigAsync(departmentId, config, cancellationToken);
		}

		public Task<List<int>> GetDepartmentIdsToRunAsync(CancellationToken cancellationToken = default) =>
			_changesRepository.GetDepartmentIdsWithSettingAsync(cancellationToken);

		public async Task<ShiftStaffingAutomationRunResult> RunDepartmentAsync(int departmentId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var result = new ShiftStaffingAutomationRunResult { DepartmentId = departmentId };
			utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);

			var config = await GetConfigAsync(departmentId, true);
			var rows = await _changesRepository.GetOpenAndRecentAsync(departmentId, utcNow.AddDays(-RecentWindowDays), cancellationToken);

			// Off with nothing open: nothing to do (an off department with open windows still closes them).
			if (!config.Enabled && !rows.Any(x => x.IsOpen))
				return result;

			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return result;

			var input = new DutyStaffingPlanInput { UtcNow = utcNow, Config = config, Rows = rows };

			if (config.Enabled)
			{
				var windows = await BuildRunningWindowsAsync(department, utcNow, ShiftDutyStaffingPlanner.LookAhead(config));
				input.Windows = windows;
				input.StartStaffing = await _customStateService.ResolveStaffingResetAsync(departmentId, config.GetStartTarget());
				input.EndStaffing = await _customStateService.ResolveStaffingResetAsync(departmentId, config.GetEndTarget());
				input.Members = await BuildMembersAsync(departmentId, windows.Select(x => x.UserId).Concat(rows.Select(x => x.UserId)), config.HoldoverMaxMinutes > 0,
					utcNow.AddDays(-RecentWindowDays), utcNow + ShiftDutyStaffingPlanner.LookAhead(config) + TimeSpan.FromDays(1), cancellationToken);
			}

			var actions = ShiftDutyStaffingPlanner.Plan(input);
			if (!actions.Any())
				return result;

			var shiftNames = input.Windows.GroupBy(x => x.ShiftId).ToDictionary(g => g.Key, g => g.First().ShiftName);

			foreach (var action in actions)
			{
				cancellationToken.ThrowIfCancellationRequested();

				try
				{
					await ApplyAsync(departmentId, action, utcNow, shiftNames, result, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					result.Failed++;
					Logging.LogException(ex, $"Shift staffing automation: department {departmentId}, {action.Kind} for window {action.Row?.ShiftDutyStaffingChangeId ?? 0} ({action.Window?.SourceId ?? action.Row?.SourceId})");
				}
			}

			return result;
		}

		public async Task<List<ShiftStaffingPreviewItem>> PreviewAsync(int departmentId, DateTime utcNow, TimeSpan horizon)
		{
			var items = new List<ShiftStaffingPreviewItem>();
			utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);

			var config = await GetConfigAsync(departmentId, true);
			if (!config.IsOn())
				return items;

			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return items;

			var localNow = utcNow.TimeConverter(department);
			var schedules = await _shiftsService.GetShiftDaySchedulesForDateRangeAsync(departmentId,
				localNow.Date.AddDays(-ShiftsService.ActiveShiftLookBackDays), localNow.Add(horizon).Date);
			var windows = WindowsOf(department, schedules);

			var start = await _customStateService.ResolveStaffingResetAsync(departmentId, config.GetStartTarget());
			var end = await _customStateService.ResolveStaffingResetAsync(departmentId, config.GetEndTarget());
			var until = utcNow.Add(horizon);
			var members = await BuildMembersAsync(departmentId, windows.Select(x => x.UserId), true, utcNow.AddDays(-RecentWindowDays), until.AddDays(1), CancellationToken.None);
			// Off-duty leave (D45): a window that starts on leave keeps nobody on duty.
			var working = ShiftDutyStaffingPlanner.WorkingWindows(windows, members);
			var lead = TimeSpan.FromMinutes(config.StartLeadMinutes);
			var lag = TimeSpan.FromMinutes(config.EndLagMinutes);

			var due = new List<(DutyWindow Window, bool IsStart, DateTime DueUtc)>();
			foreach (var window in windows.Where(x => config.CoversShift(x.ShiftId)))
			{
				var startDue = window.StartsOnUtc - lead;
				if (startDue > utcNow && startDue <= until)
					due.Add((window, true, startDue));

				var endDue = window.EndsOnUtc + lag;
				if (endDue > utcNow && endDue <= until)
					due.Add((window, false, endDue));
			}

			// Decided in due order as the pass would decide them, from each member's staffing and status now: a change the preview
			// expects to write is carried into the member's staffing for the changes after it (tonight's end makes tomorrow's start a
			// change again). A member on a call now (a status set during the day) shows the end waiting; a later change can change it.
			foreach (var (window, isStart, dueUtc) in due.OrderBy(x => x.DueUtc).ThenBy(x => x.IsStart).ThenBy(x => x.Window.ShiftName).Take(500))
			{
				members.TryGetValue(window.UserId, out var member);
				var target = isStart ? start : end;

				var startsOnLeave = member != null && member.IsOnLeaveAt(window.StartsOnUtc);
				var outcome = isStart
					? ShiftDutyStaffingPlanner.DecideStart(config, target, member, dueUtc, window.StartsOnUtc)
					: ShiftDutyStaffingPlanner.DecideEnd(config, target, member, new ShiftDutyStaffingChange
					{
						SourceKind = window.SourceKind, SourceId = window.SourceId, ShiftId = window.ShiftId, UserId = window.UserId,
						WindowStartsOnUtc = window.StartsOnUtc, WindowEndsOnUtc = window.EndsOnUtc,
						StartOutcome = startsOnLeave ? (int)ShiftDutyStaffingOutcomes.OnLeave : (int)ShiftDutyStaffingOutcomes.Applied
					}, dueUtc, utcNow, working);

				if (outcome == ShiftDutyStaffingOutcomes.Applied && member != null && target.HasValue)
					members[window.UserId] = new DutyStaffingMember
					{
						UserId = member.UserId, IsActive = member.IsActive, Staffing = target.Value, StaffingOnUtc = dueUtc, StaffingWrittenByAutomation = true,
						StatusMeaning = member.StatusMeaning, StatusOnUtc = member.StatusOnUtc, Leaves = member.Leaves
					};

				items.Add(new ShiftStaffingPreviewItem
				{
					DueUtc = dueUtc, IsStart = isStart, UserId = window.UserId, ShiftId = window.ShiftId, ShiftName = window.ShiftName, TargetStaffing = target,
					ExpectedOutcome = outcome
				});
			}

			return items;
		}

		public Task<List<ShiftDutyStaffingChange>> GetHistoryAsync(int departmentId, DateTime fromUtc, DateTime toUtc, int take = 500) =>
			_changesRepository.GetHistoryAsync(departmentId, fromUtc, toUtc, take);

		public async Task<ShiftStaffingAutomationConflicts> GetConflictsAsync(int departmentId)
		{
			var conflicts = new ShiftStaffingAutomationConflicts();
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);

			if (department != null && !String.IsNullOrWhiteSpace(department.ManagingUserId))
			{
				var resets = await _scheduledTasksService.GetScheduledTasksByUserTypeAsync(department.ManagingUserId, (int)TaskTypes.DepartmentStaffingReset);
				conflicts.DepartmentStaffingResetOn = resets != null && resets.Any(x => x.Active);
			}

			var tasks = await _scheduledTasksService.GetAllScheduledTasksAsync();
			conflicts.MemberStaffingSchedules = (tasks ?? new List<ScheduledTask>())
				.Count(x => x.DepartmentId == departmentId && x.TaskType == (int)TaskTypes.UserStaffingLevel && x.Active);

			return conflicts;
		}

		public Task<int> PruneAsync(DateTime utcNow, CancellationToken cancellationToken = default) =>
			_changesRepository.DeleteClosedBeforeAsync(utcNow.AddDays(-RetentionDays), PruneBatch, cancellationToken);

		private async Task ApplyAsync(int departmentId, DutyStaffingAction action, DateTime now, Dictionary<int, string> shiftNames,
			ShiftStaffingAutomationRunResult result, CancellationToken cancellationToken)
		{
			switch (action.Kind)
			{
				case DutyStaffingActionKinds.Start:
					await ApplyStartAsync(departmentId, action, now, shiftNames, result, cancellationToken);
					break;
				case DutyStaffingActionKinds.End:
					await ApplyEndAsync(departmentId, action, now, shiftNames, result, cancellationToken);
					break;
				case DutyStaffingActionKinds.Defer:
					if (await _changesRepository.SetDeferredAsync(departmentId, action.Row.ShiftDutyStaffingChangeId, now, now, cancellationToken))
						result.Deferred++;
					break;
				case DutyStaffingActionKinds.Close:
					if (await _changesRepository.CloseAsync(departmentId, action.Row.ShiftDutyStaffingChangeId, (int)action.Outcome, now, cancellationToken))
						result.Skipped++;
					break;
				case DutyStaffingActionKinds.Refresh:
					await _changesRepository.RefreshAsync(departmentId, action.Row.ShiftDutyStaffingChangeId, action.WindowEndsOnUtc ?? action.Row.WindowEndsOnUtc, now, cancellationToken);
					break;
				case DutyStaffingActionKinds.MarkRemoved:
					await _changesRepository.MarkRemovedAsync(departmentId, action.Row.ShiftDutyStaffingChangeId, now, cancellationToken);
					break;
			}
		}

		private async Task ApplyStartAsync(int departmentId, DutyStaffingAction action, DateTime now, Dictionary<int, string> shiftNames,
			ShiftStaffingAutomationRunResult result, CancellationToken cancellationToken)
		{
			var row = action.Row;
			if (row == null)
			{
				row = await _changesRepository.TryInsertAsync(new ShiftDutyStaffingChange
				{
					DepartmentId = departmentId,
					SourceKind = action.Window.SourceKind,
					SourceId = action.Window.SourceId,
					ShiftId = action.Window.ShiftId,
					UserId = action.Window.UserId,
					WindowStartsOnUtc = action.Window.StartsOnUtc,
					WindowEndsOnUtc = action.Window.EndsOnUtc,
					StartDueOnUtc = action.DueUtc,
					// The claim first when staffing is written; a decided skip is recorded in one step.
					StartOutcome = action.WritesStaffing ? (int)ShiftDutyStaffingOutcomes.Pending : (int)action.Outcome,
					StartedOnUtc = action.WritesStaffing ? (DateTime?)null : now,
					UpdatedOnUtc = now
				}, cancellationToken);

				// Another pass has this window.
				if (row == null)
					return;

				if (!action.WritesStaffing)
				{
					result.Skipped++;
					return;
				}
			}
			else if (!action.WritesStaffing)
			{
				await _changesRepository.UpdateStartAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)action.Outcome, now, null, row.Attempts, now, cancellationToken);
				result.Skipped++;
				return;
			}

			UserState written;
			try
			{
				written = await _userStateService.CreateUserState(row.UserId, departmentId, action.TargetStaffing.Value,
					$"Shift start: {ShiftName(shiftNames, row.ShiftId)}", cancellationToken, autoGenerated: true);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				// Left pending with the attempt counted: a later pass decides it again (and gives up after MaxAttempts).
				await _changesRepository.UpdateStartAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)ShiftDutyStaffingOutcomes.Pending, null, null,
					row.Attempts + 1, now, CancellationToken.None);
				throw;
			}

			await _changesRepository.UpdateStartAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)ShiftDutyStaffingOutcomes.Applied, now,
				written?.UserStateId, 0, now, CancellationToken.None);
			result.Applied++;
		}

		private async Task ApplyEndAsync(int departmentId, DutyStaffingAction action, DateTime now, Dictionary<int, string> shiftNames,
			ShiftStaffingAutomationRunResult result, CancellationToken cancellationToken)
		{
			var row = action.Row;
			if (!await _changesRepository.TryClaimEndAsync(departmentId, row.ShiftDutyStaffingChangeId, action.DueUtc, now, now - ShiftDutyStaffingPlanner.PendingRetryAfter, cancellationToken))
				return;

			if (!action.WritesStaffing)
			{
				await _changesRepository.CompleteEndAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)action.Outcome, now, null, now, CancellationToken.None);
				result.Skipped++;
				return;
			}

			UserState written;
			try
			{
				written = await _userStateService.CreateUserState(row.UserId, departmentId, action.TargetStaffing.Value,
					$"Shift end: {ShiftName(shiftNames, row.ShiftId)}", cancellationToken, autoGenerated: true);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				await _changesRepository.ReleaseEndAsync(departmentId, row.ShiftDutyStaffingChangeId, row.Attempts + 1, now, CancellationToken.None);
				throw;
			}

			await _changesRepository.CompleteEndAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)ShiftDutyStaffingOutcomes.Applied, now,
				written?.UserStateId, now, CancellationToken.None);
			result.Applied++;
		}

		private string ShiftName(Dictionary<int, string> shiftNames, int shiftId)
		{
			if (shiftNames.TryGetValue(shiftId, out var name) && !String.IsNullOrWhiteSpace(name))
				return name;

			return $"#{shiftId}";
		}

		/// <summary>The on-duty windows running at <paramref name="utcNow"/> or at <paramref name="utcNow"/> + <paramref name="lookAhead"/>.</summary>
		private async Task<List<DutyWindow>> BuildRunningWindowsAsync(Department department, DateTime utcNow, TimeSpan lookAhead)
		{
			var schedules = await _shiftsService.GetActiveShiftDaySchedulesAsync(department.DepartmentId, new[] { utcNow, utcNow + lookAhead });
			return WindowsOf(department, schedules);
		}

		/// <summary>One window per on-duty (approved) roster entry, its shift day's local start and end resolved to UTC in the department's zone.</summary>
		public static List<DutyWindow> WindowsOf(Department department, IEnumerable<ShiftDaySchedule> schedules)
		{
			var windows = new List<DutyWindow>();

			foreach (var schedule in (schedules ?? Enumerable.Empty<ShiftDaySchedule>()).Where(x => x?.Day != null && x.Shift != null))
			{
				schedule.Day.Shift = schedule.Day.Shift ?? schedule.Shift;
				var startsOnUtc = DateTime.SpecifyKind(schedule.Day.Start, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
				var endsOnUtc = DateTime.SpecifyKind(schedule.Day.End, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);

				foreach (var userId in (schedule.Roster ?? new List<ShiftDayRosterEntry>())
					.Where(x => x != null && x.IsOnDuty() && !String.IsNullOrWhiteSpace(x.UserId))
					.Select(x => x.UserId).Distinct(StringComparer.OrdinalIgnoreCase))
				{
					windows.Add(new DutyWindow
					{
						SourceKind = (int)DutyWindowSourceKinds.ShiftDay,
						SourceId = schedule.Day.ShiftDayId,
						ShiftId = schedule.Shift.ShiftId,
						ShiftName = schedule.Shift.Name,
						UserId = userId,
						StartsOnUtc = startsOnUtc,
						EndsOnUtc = endsOnUtc
					});
				}
			}

			return windows;
		}

		private async Task<Dictionary<string, DutyStaffingMember>> BuildMembersAsync(int departmentId, IEnumerable<string> userIds, bool withStatuses,
			DateTime leaveFromUtc, DateTime leaveToUtc, CancellationToken cancellationToken)
		{
			var members = new Dictionary<string, DutyStaffingMember>(StringComparer.OrdinalIgnoreCase);
			var ids = (userIds ?? Enumerable.Empty<string>()).Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (!ids.Any())
				return members;

			var active = await _departmentsService.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var activeIds = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
			var customStates = await _customStateService.GetAllCustomStatesForDepartmentAsync(departmentId);
			var staffingMeaning = StatusMatch.StaffingBaseTypes(customStates);
			var statusMeaning = StatusMatch.PersonnelBaseTypes(customStates);

			var states = ((await _userStateService.GetLatestStatesForDepartmentAsync(departmentId, true)) ?? new List<UserState>())
				.Where(x => x?.UserId != null)
				.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UserStateId).First(), StringComparer.OrdinalIgnoreCase);

			var written = new HashSet<int>(await _changesRepository.GetWrittenUserStateIdsAsync(departmentId,
				ids.Where(states.ContainsKey).Select(x => states[x].UserStateId), cancellationToken));

			// Off-duty leave (D45): leave of absence and approved time off. A failed read stops the pass rather than staffing members on leave.
			var leaves = ((await _memberLeaveService.GetOffDutyOverlappingAsync(departmentId, leaveFromUtc, leaveToUtc)) ?? new List<MemberLeavePeriod>())
				.Where(x => x?.UserId != null && x.OffDuty && x.EndsOn > x.StartsOn)
				.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => (IReadOnlyList<DutyLeave>)g.Select(x => new DutyLeave
				{
					StartsOnUtc = DateTime.SpecifyKind(x.StartsOn, DateTimeKind.Utc),
					EndsOnUtc = DateTime.SpecifyKind(x.EndsOn, DateTimeKind.Utc)
				}).OrderBy(x => x.StartsOnUtc).ToList(), StringComparer.OrdinalIgnoreCase);

			var statuses = new Dictionary<string, ActionLog>(StringComparer.OrdinalIgnoreCase);
			if (withStatuses)
			{
				foreach (var log in (await _actionLogsService.GetLastActionLogsForDepartmentAsync(departmentId, false, true)) ?? new List<ActionLog>())
				{
					if (log?.UserId != null && (!statuses.TryGetValue(log.UserId, out var seen) || seen.Timestamp < log.Timestamp))
						statuses[log.UserId] = log;
				}
			}

			foreach (var userId in ids)
			{
				var member = new DutyStaffingMember { UserId = userId, IsActive = activeIds.Contains(userId) };
				if (leaves.TryGetValue(userId, out var memberLeaves))
					member.Leaves = memberLeaves;

				if (states.TryGetValue(userId, out var state))
				{
					member.StaffingRowId = state.UserStateId;
					member.Staffing = state.State;
					member.StaffingMeaning = staffingMeaning(state.State);
					member.StaffingOnUtc = DateTime.SpecifyKind(state.Timestamp, DateTimeKind.Utc);
					member.StaffingWrittenByAutomation = written.Contains(state.UserStateId);
				}

				if (statuses.TryGetValue(userId, out var status))
				{
					member.StatusMeaning = statusMeaning(status.ActionTypeId);
					member.StatusOnUtc = DateTime.SpecifyKind(status.Timestamp, DateTimeKind.Utc);
				}

				members[userId] = member;
			}

			return members;
		}
	}
}
