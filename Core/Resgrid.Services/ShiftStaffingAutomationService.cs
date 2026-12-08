using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shift-driven staffing (shifts plan §13, slice SA). Each pass loads the department's on-duty windows (running now or starting
	/// within the look-ahead), its open windows, each member's latest staffing and status, and applies what
	/// <see cref="ShiftDutyStaffingPlanner"/> decides. Staffing is written as an automated change (no member or supervisor push; screens
	/// still refresh). One member's failure never stops the others; a failed change is retried on later passes, and the member's other
	/// starts and ends wait for that pass too (they were planned on the failed change). A member whose staffing changed since the pass
	/// read it is decided again on the next pass, and an ADP lock taken during the pass stops it before the next staffing write.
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
		private readonly IDepartmentLockService _departmentLockService;
		// Lazy: the roster reads shifts, and shifts reach this service.
		private readonly Lazy<IRosterService> _roster;

		/// <summary>What applying one action leaves for the rest of the pass.</summary>
		private enum ActionResults
		{
			/// <summary>Done (or nothing to do); carry on.</summary>
			Done,

			/// <summary>The member's remaining starts and ends wait for the next pass (failed write, lost claim, staffing changed since read).</summary>
			HoldMember,

			/// <summary>An ADP department lock was taken during the pass: stop before writing.</summary>
			Locked
		}

		public ShiftStaffingAutomationService(IDepartmentSettingsService departmentSettingsService, IShiftDutyStaffingChangesRepository changesRepository,
			IShiftsService shiftsService, IDepartmentsService departmentsService, IUserStateService userStateService, IActionLogsService actionLogsService,
			ICustomStateService customStateService, IScheduledTasksService scheduledTasksService, IMemberLeaveService memberLeaveService,
			IDepartmentLockService departmentLockService, Lazy<IRosterService> roster)
		{
			_roster = roster;
			_memberLeaveService = memberLeaveService;
			_departmentLockService = departmentLockService;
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

		public Task<(ShiftStaffingAutomationConfig Config, string Revision)> GetConfigWithRevisionAsync(int departmentId) =>
			_departmentSettingsService.GetShiftStaffingAutomationConfigWithRevisionAsync(departmentId);

		public async Task<ShiftStaffingAutomationConfig> SaveConfigAsync(int departmentId, ShiftStaffingAutomationConfig config, string expectedRevision,
			CancellationToken cancellationToken = default)
		{
			var stored = (config ?? new ShiftStaffingAutomationConfig()).Normalized();
			var changedSinceRead = false;

			// Checked and written under the department lock: a change saved since the page was read (another admin, a shift's own
			// checkbox) is never overwritten.
			await _departmentSettingsService.UpdateShiftStaffingAutomationConfigAsync(departmentId, (current, revision) =>
			{
				if (!String.Equals(revision, expectedRevision, StringComparison.Ordinal))
				{
					changedSinceRead = true;
					return null;
				}

				return stored;
			}, cancellationToken);

			return changedSinceRead ? null : stored;
		}

		public Task<ShiftStaffingAutomationConfig> SetShiftCoveredAsync(int departmentId, int shiftId, bool covered, CancellationToken cancellationToken = default) =>
			// Applied to the stored setting under the department lock, so two shifts changed at once both keep.
			_departmentSettingsService.UpdateShiftStaffingAutomationConfigAsync(departmentId,
				(current, revision) => current.SetShiftCovered(shiftId, covered) ? current : null, cancellationToken);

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
				var windows = await BuildRunningWindowsAsync(department, utcNow, ShiftDutyStaffingPlanner.LookAhead(config), config.IncludeStaticShifts);
				input.Windows = windows;
				input.StartStaffing = await _customStateService.ResolveStaffingResetAsync(departmentId, config.GetStartTarget());
				input.EndStaffing = await _customStateService.ResolveStaffingResetAsync(departmentId, config.GetEndTarget());
				input.Members = await BuildMembersAsync(departmentId, windows.Select(x => x.UserId).Concat(rows.Select(x => x.UserId)), config.HoldoverMaxMinutes > 0,
					utcNow.AddDays(-RecentWindowDays), utcNow + ShiftDutyStaffingPlanner.LookAhead(config) + TimeSpan.FromDays(1), cancellationToken);
			}

			var actions = ShiftDutyStaffingPlanner.Plan(input);
			if (!actions.Any())
				return result;

			var shiftNames = input.Windows.GroupBy(x => NameKeyOf(x.SourceKind, x.ShiftId, x.SourceKey), StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First().ShiftName, StringComparer.OrdinalIgnoreCase);

			// Each member's latest staffing row as the plan read it (moved on by this pass's own writes), and the members whose remaining
			// starts and ends wait for the next pass: they were planned on a change that did not happen.
			var seen = (input.Members ?? new Dictionary<string, DutyStaffingMember>())
				.Where(x => x.Value != null)
				.ToDictionary(x => x.Key, x => x.Value.StaffingRowId ?? 0, StringComparer.OrdinalIgnoreCase);
			var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var action in actions)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var settles = action.Kind == DutyStaffingActionKinds.Start || action.Kind == DutyStaffingActionKinds.End;
				if (settles && action.UserId != null && held.Contains(action.UserId))
					continue;

				try
				{
					var applied = await ApplyAsync(departmentId, action, utcNow, shiftNames, seen, result, cancellationToken);
					if (applied == ActionResults.Locked)
					{
						result.Locked = true;
						break;
					}

					if (applied == ActionResults.HoldMember && action.UserId != null)
						held.Add(action.UserId);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					result.Failed++;
					if (action.UserId != null)
						held.Add(action.UserId);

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
			// Through the local date a start lead reaches past the horizon: a start due before the preview ends can belong to a day after it.
			var schedules = await _shiftsService.GetShiftDaySchedulesForDateRangeAsync(departmentId,
				localNow.Date.AddDays(-ShiftsService.ActiveShiftLookBackDays), localNow.Add(horizon).AddMinutes(config.StartLeadMinutes).Date);
			var windows = WindowsOf(department, schedules);

			// The windows already recorded: an end follows the start the pass recorded (on leave or not), and a window already closed
			// (cut short by leave, removed) has no end left to preview.
			var rows = (await _changesRepository.GetOpenAndRecentAsync(departmentId, utcNow.AddDays(-RecentWindowDays)) ?? new List<ShiftDutyStaffingChange>())
				.Where(x => x != null)
				.GroupBy(ShiftDutyStaffingPlanner.KeyOf)
				.ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.ShiftDutyStaffingChangeId).First());

			var start = await _customStateService.ResolveStaffingResetAsync(departmentId, config.GetStartTarget());
			var end = await _customStateService.ResolveStaffingResetAsync(departmentId, config.GetEndTarget());
			var until = utcNow.Add(horizon);
			var members = await BuildMembersAsync(departmentId, windows.Select(x => x.UserId), true, utcNow.AddDays(-RecentWindowDays), until.AddDays(1), CancellationToken.None);
			// Off-duty leave (D45): a window that starts on leave keeps nobody on duty.
			var working = ShiftDutyStaffingPlanner.WorkingWindows(windows, members);
			var lead = TimeSpan.FromMinutes(config.StartLeadMinutes);
			var lag = TimeSpan.FromMinutes(config.EndLagMinutes);

			var due = new List<(DutyWindow Window, bool IsStart, DateTime DueUtc)>();
			foreach (var window in windows.Where(x => config.CoversWindow(x.SourceKind, x.ShiftId)))
			{
				var startDue = window.StartsOnUtc - lead;
				if (startDue > utcNow && startDue <= until)
					due.Add((window, true, startDue));

				var endDue = window.EndsOnUtc + lag;
				if (endDue > utcNow && endDue <= until && !(rows.TryGetValue(window.Key, out var recorded) && !recorded.IsOpen))
					due.Add((window, false, endDue));
			}

			// Decided in due order as the pass would decide them, from each member's staffing and status now: a change the preview
			// expects to write is carried into the member's staffing for the changes after it (tonight's end makes tomorrow's start a
			// change again). A member on a call now (a status set during the day) shows the end waiting; a later change can change it.
			foreach (var (window, isStart, dueUtc) in due.OrderBy(x => x.DueUtc).ThenBy(x => x.IsStart).ThenBy(x => x.Window.ShiftName).Take(500))
			{
				members.TryGetValue(window.UserId, out var member);
				var target = isStart ? start : end;

				// The start the pass recorded for this window; derived from leave only while none is recorded yet.
				var startOutcome = rows.TryGetValue(window.Key, out var row) && row.StartOutcome != (int)ShiftDutyStaffingOutcomes.Pending
					? row.StartOutcome
					: member != null && member.IsOnLeaveAt(window.StartsOnUtc) ? (int)ShiftDutyStaffingOutcomes.OnLeave : (int)ShiftDutyStaffingOutcomes.Applied;
				var outcome = isStart
					? ShiftDutyStaffingPlanner.DecideStart(config, target, member, dueUtc, window.StartsOnUtc)
					: ShiftDutyStaffingPlanner.DecideEnd(config, target, member, new ShiftDutyStaffingChange
					{
						SourceKind = window.SourceKind, SourceId = window.SourceId, SourceKey = window.SourceKey ?? String.Empty, ShiftId = window.ShiftId, UserId = window.UserId,
						WindowStartsOnUtc = window.StartsOnUtc, WindowEndsOnUtc = window.EndsOnUtc, StartOutcome = startOutcome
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

		public Task<List<ShiftDutyStaffingChange>> GetHistoryAsync(int departmentId, DateTime fromUtc, DateTime toUtc, int take = 500, string userId = null,
			int? shiftId = null) =>
			_changesRepository.GetHistoryAsync(departmentId, fromUtc, toUtc, take, userId, shiftId);

		public Task<(List<string> UserIds, List<int> ShiftIds)> GetHistoryFiltersAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
			_changesRepository.GetHistoryFiltersAsync(departmentId, fromUtc, toUtc);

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

		/// <summary>Deletes in batches until a batch comes back short, so a backlog is cleared in one run rather than one batch a day.</summary>
		public async Task<int> PruneAsync(DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var cutoff = utcNow.AddDays(-RetentionDays);
			var pruned = 0;

			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var deleted = await _changesRepository.DeleteClosedBeforeAsync(cutoff, PruneBatch, cancellationToken);
				pruned += deleted;

				if (deleted < PruneBatch)
					return pruned;
			}
		}

		private async Task<ActionResults> ApplyAsync(int departmentId, DutyStaffingAction action, DateTime now, Dictionary<string, string> shiftNames,
			Dictionary<string, int> seen, ShiftStaffingAutomationRunResult result, CancellationToken cancellationToken)
		{
			switch (action.Kind)
			{
				case DutyStaffingActionKinds.Start:
					return await ApplyStartAsync(departmentId, action, now, shiftNames, seen, result, cancellationToken);
				case DutyStaffingActionKinds.End:
					return await ApplyEndAsync(departmentId, action, now, shiftNames, seen, result, cancellationToken);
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

			return ActionResults.Done;
		}

		/// <summary>
		/// The member's staffing changed in this department since the pass read it (their own change, an admin's, another automation's):
		/// the planned change is stale and is decided again on the next pass, from the new staffing.
		/// </summary>
		private async Task<bool> StaffingChangedSinceReadAsync(int departmentId, string userId, Dictionary<string, int> seen)
		{
			var latest = await _userStateService.GetLastUserStateByUserIdAsync(userId);
			if (latest == null || latest.UserStateId <= 0 || latest.DepartmentId != departmentId)
				return false;

			seen.TryGetValue(userId, out var read);
			return latest.UserStateId > read;
		}

		private async Task<ActionResults> ApplyStartAsync(int departmentId, DutyStaffingAction action, DateTime now, Dictionary<string, string> shiftNames,
			Dictionary<string, int> seen, ShiftStaffingAutomationRunResult result, CancellationToken cancellationToken)
		{
			// The lock is checked again right before each write: the pass's own check came before it started.
			if (action.WritesStaffing && await _departmentLockService.IsDepartmentLockedAsync(departmentId))
				return ActionResults.Locked;

			var row = action.Row;
			if (row == null)
			{
				row = await _changesRepository.TryInsertAsync(new ShiftDutyStaffingChange
				{
					DepartmentId = departmentId,
					SourceKind = action.Window.SourceKind,
					SourceId = action.Window.SourceId,
					SourceKey = action.Window.SourceKey ?? String.Empty,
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
					return ActionResults.HoldMember;

				if (!action.WritesStaffing)
				{
					result.Skipped++;
					return ActionResults.Done;
				}
			}
			else if (!action.WritesStaffing)
			{
				// A linked start records the staffing row a stopped pass wrote (see ShiftDutyStaffingPlanner.LinkUnrecordedWrite).
				var linked = action.LinkedStaffingRowId.HasValue;
				await _changesRepository.UpdateStartAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)action.Outcome, linked ? action.LinkedStaffingOnUtc ?? now : now,
					action.LinkedStaffingRowId, linked ? 0 : row.Attempts, now, cancellationToken);
				if (linked)
					result.Applied++;
				else
					result.Skipped++;
				return ActionResults.Done;
			}

			if (await StaffingChangedSinceReadAsync(departmentId, row.UserId, seen))
			{
				// Left pending without counting an attempt: the next pass decides it from the member's new staffing.
				await _changesRepository.UpdateStartAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)ShiftDutyStaffingOutcomes.Pending, null, null,
					row.Attempts, now, CancellationToken.None);
				return ActionResults.HoldMember;
			}

			UserState written;
			try
			{
				written = await _userStateService.CreateUserState(row.UserId, departmentId, action.TargetStaffing.Value,
					ShiftDutyStaffingPlanner.AutomationNote(DutyStaffingActionKinds.Start, ShiftName(shiftNames, row)), cancellationToken, autoGenerated: true);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				// Left pending with the attempt counted: a later pass decides it again (and gives up after MaxAttempts).
				await _changesRepository.UpdateStartAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)ShiftDutyStaffingOutcomes.Pending, null, null,
					row.Attempts + 1, now, CancellationToken.None);
				throw;
			}

			if (written != null && written.UserStateId > 0)
				seen[row.UserId] = written.UserStateId;

			await _changesRepository.UpdateStartAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)ShiftDutyStaffingOutcomes.Applied, now,
				written?.UserStateId, 0, now, CancellationToken.None);
			result.Applied++;
			return ActionResults.Done;
		}

		private async Task<ActionResults> ApplyEndAsync(int departmentId, DutyStaffingAction action, DateTime now, Dictionary<string, string> shiftNames,
			Dictionary<string, int> seen, ShiftStaffingAutomationRunResult result, CancellationToken cancellationToken)
		{
			if (action.WritesStaffing && await _departmentLockService.IsDepartmentLockedAsync(departmentId))
				return ActionResults.Locked;

			var row = action.Row;
			if (!await _changesRepository.TryClaimEndAsync(departmentId, row.ShiftDutyStaffingChangeId, action.DueUtc, now, now - ShiftDutyStaffingPlanner.PendingRetryAfter, cancellationToken))
				return ActionResults.HoldMember;

			if (!action.WritesStaffing)
			{
				var linked = action.LinkedStaffingRowId.HasValue;
				await _changesRepository.CompleteEndAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)action.Outcome, linked ? action.LinkedStaffingOnUtc ?? now : now,
					action.LinkedStaffingRowId, now, CancellationToken.None);
				if (linked)
					result.Applied++;
				else
					result.Skipped++;
				return ActionResults.Done;
			}

			if (await StaffingChangedSinceReadAsync(departmentId, row.UserId, seen))
			{
				// Given back without counting an attempt: the next pass decides it from the member's new staffing.
				await _changesRepository.ReleaseEndAsync(departmentId, row.ShiftDutyStaffingChangeId, row.Attempts, now, CancellationToken.None);
				return ActionResults.HoldMember;
			}

			UserState written;
			try
			{
				written = await _userStateService.CreateUserState(row.UserId, departmentId, action.TargetStaffing.Value,
					ShiftDutyStaffingPlanner.AutomationNote(DutyStaffingActionKinds.End, ShiftName(shiftNames, row)), cancellationToken, autoGenerated: true);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				await _changesRepository.ReleaseEndAsync(departmentId, row.ShiftDutyStaffingChangeId, row.Attempts + 1, now, CancellationToken.None);
				throw;
			}

			if (written != null && written.UserStateId > 0)
				seen[row.UserId] = written.UserStateId;

			await _changesRepository.CompleteEndAsync(departmentId, row.ShiftDutyStaffingChangeId, (int)ShiftDutyStaffingOutcomes.Applied, now,
				written?.UserStateId, now, CancellationToken.None);
			result.Applied++;
			return ActionResults.Done;
		}

		/// <summary>The key of a window's display name: its shift, or for a static shift day its WorkshiftDayId.</summary>
		private static string NameKeyOf(int sourceKind, int shiftId, string sourceKey) =>
			sourceKind == (int)DutyWindowSourceKinds.StaticShiftDay ? "d:" + (sourceKey ?? String.Empty) : "s:" + shiftId;

		private string ShiftName(Dictionary<string, string> shiftNames, ShiftDutyStaffingChange row)
		{
			if (shiftNames.TryGetValue(NameKeyOf(row.SourceKind, row.ShiftId, row.SourceKey), out var name) && !String.IsNullOrWhiteSpace(name))
				return name;

			return row.SourceKind == (int)DutyWindowSourceKinds.StaticShiftDay ? String.Empty : $"#{row.ShiftId}";
		}

		/// <summary>
		/// The on-duty windows running at any moment from <paramref name="utcNow"/> through <paramref name="utcNow"/> + <paramref name="lookAhead"/>
		/// (a short day between the two is on duty too); the planner's due times decide which of them act now. Built from the resolved
		/// roster's segments, so supervisor-recorded partial, holdover and early-relief windows (SF-35) move the staffing writes with them.
		/// </summary>
		private async Task<List<DutyWindow>> BuildRunningWindowsAsync(Department department, DateTime utcNow, TimeSpan lookAhead, bool includeStatic)
		{
			var window = await _roster.Value.ResolveAsync(department.DepartmentId, utcNow, utcNow + lookAhead,
				new RosterResolveOptions { IncludeStatic = includeStatic, NowUtc = utcNow });
			return WindowsOf(window?.Segments);
		}

		/// <summary>
		/// The windows of the resolved shift days (SM1): the resolver's instants (stored for frozen days, else the shift's start minute and
		/// duration in the department's zone), with removed members and pending sign-ups already left out. Segment adjustments are not in
		/// schedules: the pass reads them through <see cref="WindowsOf(IEnumerable{RosterSegment})"/> on the resolved segments.
		/// </summary>
		public static List<DutyWindow> WindowsOf(Department department, IEnumerable<ShiftDaySchedule> schedules)
		{
			var segments = new List<RosterSegment>();

			foreach (var schedule in (schedules ?? Enumerable.Empty<ShiftDaySchedule>()).Where(x => x?.Day != null && x.Shift != null))
			{
				schedule.Day.Shift = schedule.Day.Shift ?? schedule.Shift;
				if (schedule.EndsOnUtc <= schedule.StartsOnUtc)
				{
					var (startUtc, endUtc) = ShiftTimes.UtcWindow(schedule.Day, schedule.Shift, department);
					schedule.StartsOnUtc = startUtc;
					schedule.EndsOnUtc = endUtc;
				}

				segments.AddRange(RosterResolver.SegmentsOf(schedule, department?.DepartmentId ?? schedule.Shift.DepartmentId));
			}

			return WindowsOf(segments);
		}

		/// <summary>
		/// One window per effective duty interval of a member on a shift day: the day's own segment as adjusted (a partial narrows it), joined
		/// with a holdover after it or an early relief before it where they touch, so the staffing changes once for the whole stretch. Disjoint
		/// intervals stay separate windows with their own keys. Confirmed segments only; leave is not applied here: the planner judges it at
		/// the window's start (DecideStart) and ends a window early when leave begins inside it, so leave later in the hours never stops the
		/// start. Static (unit) crews (SM1, D6) are windows of <see cref="DutyWindowSourceKinds.StaticShiftDay"/> keyed by the WorkshiftDayId
		/// (<see cref="DutyWindow.SourceKey"/>); they are only in the input when the department included static shifts.
		/// </summary>
		public static List<DutyWindow> WindowsOf(IEnumerable<RosterSegment> segments)
		{
			var windows = new List<DutyWindow>();
			var dutySegments = (segments ?? Enumerable.Empty<RosterSegment>())
				.Where(x => x != null && x.ShiftDayId.HasValue && x.State == RosterSegmentStates.Confirmed && !String.IsNullOrWhiteSpace(x.UserId) &&
				            x.EndsOnUtc > x.StartsOnUtc &&
				            (x.IsShiftDaySource || x.Source == RosterSegmentSources.Partial || x.Source == RosterSegmentSources.Holdover ||
				             x.Source == RosterSegmentSources.EarlyRelief));

			foreach (var member in dutySegments.GroupBy(x => (DayId: x.ShiftDayId.Value, UserId: x.UserId.ToUpperInvariant())))
			{
				var shiftName = member.Select(x => x.ShiftName).FirstOrDefault(x => !String.IsNullOrWhiteSpace(x));
				var shiftId = member.Select(x => x.ShiftId).FirstOrDefault(x => x.HasValue) ?? 0;
				DutyWindow current = null;
				foreach (var segment in member.OrderBy(x => x.StartsOnUtc).ThenByDescending(x => x.EndsOnUtc))
				{
					if (current != null && segment.StartsOnUtc <= current.EndsOnUtc)
					{
						if (segment.EndsOnUtc > current.EndsOnUtc)
							current.EndsOnUtc = segment.EndsOnUtc;
						continue;
					}

					current = new DutyWindow
					{
						SourceKind = (int)DutyWindowSourceKinds.ShiftDay,
						SourceId = member.Key.DayId,
						ShiftId = shiftId,
						ShiftName = shiftName,
						UserId = segment.UserId,
						StartsOnUtc = segment.StartsOnUtc,
						EndsOnUtc = segment.EndsOnUtc
					};
					windows.Add(current);
				}
			}

			// Static (unit) crews: one window per member and static shift day. The resolver lists only confirmed crew members and leaves
			// leave to the planner, as for shift days.
			var staticSegments = (segments ?? Enumerable.Empty<RosterSegment>())
				.Where(x => x != null && x.Source == RosterSegmentSources.Static && !String.IsNullOrWhiteSpace(x.WorkshiftDayId) &&
				            x.State == RosterSegmentStates.Confirmed && !String.IsNullOrWhiteSpace(x.UserId) && x.EndsOnUtc > x.StartsOnUtc);
			foreach (var member in staticSegments.GroupBy(x => (DayId: x.WorkshiftDayId.ToUpperInvariant(), UserId: x.UserId.ToUpperInvariant())))
			{
				var first = member.OrderBy(x => x.StartsOnUtc).First();
				windows.Add(new DutyWindow
				{
					SourceKind = (int)DutyWindowSourceKinds.StaticShiftDay,
					SourceId = 0,
					SourceKey = first.WorkshiftDayId,
					ShiftId = 0,
					ShiftName = member.Select(x => x.ShiftName).FirstOrDefault(x => !String.IsNullOrWhiteSpace(x)),
					UserId = first.UserId,
					StartsOnUtc = member.Min(x => x.StartsOnUtc),
					EndsOnUtc = member.Max(x => x.EndsOnUtc)
				});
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
					member.StaffingNote = state.Note;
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
