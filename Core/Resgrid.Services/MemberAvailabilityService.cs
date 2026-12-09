using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Availability;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM4 availability, stand-by, member labor classes and partial/holdover/early-relief segments (shifts plan §4.3, §4.6, SF-35,
	/// R13, R14, R28; free). Members keep their own windows; a department admin, or a group admin of a group the member is in, keeps a
	/// member's (audited as AvailabilitySetBySupervisor). Every window write raises AvailabilityChanged. Staffing Schedules convert into
	/// availability rows carrying their staffing level, which the staffing worker pass writes at each occurrence. Segment adjustments are
	/// recorded by the people who may add and remove members on the day and applied by the roster resolver. Everything is off (empty reads,
	/// Disabled refusals) while the Shifts module or the Shifts.Availability flag is off.
	/// </summary>
	public class MemberAvailabilityService : IMemberAvailabilityService
	{
		/// <summary>The staffing scheduler's look-ahead (a pass every 5 minutes picks up anything due before the next one).</summary>
		public static readonly TimeSpan StaffingLookAhead = new TimeSpan(0, 5, 30);

		private const string StaffingNote = "Availability";

		private readonly IMemberAvailabilitiesRepository _windows;
		private readonly IMemberLaborClassesRepository _laborClasses;
		private readonly IShiftSegmentAdjustmentsRepository _adjustments;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IDepartmentSettingsService _settings;
		private readonly IFeatureToggleService _flags;
		private readonly ICustomStateService _customStates;
		private readonly IDepartmentLockService _locks;
		private readonly IEventAggregator _events;
		// Lazy: these read shifts, staffing and authorization, whose services may in turn read availability (labor rules, coverage).
		private readonly Lazy<IUserStateService> _userStates;
		private readonly Lazy<IScheduledTasksService> _scheduledTasks;
		private readonly Lazy<IAuthorizationService> _authorization;
		private readonly Lazy<IRosterService> _roster;
		private readonly IUnitOfWork _unitOfWork;

		public MemberAvailabilityService(IMemberAvailabilitiesRepository windows, IMemberLaborClassesRepository laborClasses,
			IShiftSegmentAdjustmentsRepository adjustments, IDepartmentsService departments, IDepartmentGroupsService groups, IDepartmentSettingsService settings,
			IFeatureToggleService flags, ICustomStateService customStates, IDepartmentLockService locks, IEventAggregator events,
			Lazy<IUserStateService> userStates, Lazy<IScheduledTasksService> scheduledTasks, Lazy<IAuthorizationService> authorization, Lazy<IRosterService> roster,
			IUnitOfWork unitOfWork = null)
		{
			_windows = windows;
			_laborClasses = laborClasses;
			_adjustments = adjustments;
			_departments = departments;
			_groups = groups;
			_settings = settings;
			_flags = flags;
			_customStates = customStates;
			_locks = locks;
			_events = events;
			_userStates = userStates;
			_scheduledTasks = scheduledTasks;
			_authorization = authorization;
			_roster = roster;
			_unitOfWork = unitOfWork;
		}

		#region Flag and access

		public async Task<bool> IsEnabledAsync(int departmentId) => await GetEnabledStateAsync(departmentId) == true;

		public async Task<bool?> GetEnabledStateAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				var modules = await _settings.GetDepartmentModuleSettingsAsync(departmentId);
				if (modules != null && modules.ShiftsDisabled)
					return false;
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsAvailability, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts availability: the module setting or feature flag could not be read; availability stays off.");
				return null;
			}
		}

		public async Task<AvailabilityAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new AvailabilityAccess { Enabled = await IsEnabledAsync(departmentId) };
			if (!access.Enabled || string.IsNullOrWhiteSpace(userId))
				return access;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return access;

			access.IsMember = true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			access.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;

			foreach (var admin in (await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId) ?? new List<DepartmentGroupMember>())
				         .Where(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId)))
				access.AdminOfGroupIds.Add(admin.DepartmentGroupId);
			return access;
		}

		public async Task<bool> CanSuperviseMemberAsync(int departmentId, string actorUserId, string memberUserId)
		{
			if (string.IsNullOrWhiteSpace(actorUserId) || string.IsNullOrWhiteSpace(memberUserId))
				return false;
			var access = await GetAccessAsync(departmentId, actorUserId);
			return await CanSuperviseAsync(access, departmentId, actorUserId, memberUserId);
		}

		private async Task<bool> CanSuperviseAsync(AvailabilityAccess access, int departmentId, string actorUserId, string memberUserId)
		{
			if (access == null || !access.Enabled || !access.IsMember)
				return false;
			if (Same(actorUserId, memberUserId))
				return true;
			if (!access.CanSupervise || !(await CurrentMemberIdsAsync(departmentId)).Contains(memberUserId))
				return false;
			if (access.IsDepartmentAdmin)
				return true;
			return (await SupervisedUserIdsAsync(access, departmentId, null)).Contains(memberUserId);
		}

		/// <summary>The current members a supervisor sees: every member for a department admin, the members of their groups for a group admin.</summary>
		private async Task<HashSet<string>> SupervisedUserIdsAsync(AvailabilityAccess access, int departmentId, int? groupId)
		{
			var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (access == null || !access.CanSupervise)
				return result;

			var current = await CurrentMemberIdsAsync(departmentId);
			IEnumerable<int> groups;
			if (groupId.HasValue && groupId.Value > 0)
			{
				if (!access.IsDepartmentAdmin && !access.AdminOfGroupIds.Contains(groupId.Value))
					return result;
				groups = new[] { groupId.Value };
			}
			else if (access.IsDepartmentAdmin)
			{
				result.UnionWith(current);
				return result;
			}
			else
			{
				groups = access.AdminOfGroupIds;
			}

			foreach (var group in groups)
			{
				foreach (var member in await _groups.GetAllMembersForGroupAsync(group) ?? new List<DepartmentGroupMember>())
					if (member?.UserId != null && current.Contains(member.UserId))
						result.Add(member.UserId);
			}
			return result;
		}

		/// <summary>Current (not deleted, disabled or import-dormant) members; hidden members stay.</summary>
		private async Task<HashSet<string>> CurrentMemberIdsAsync(int departmentId)
		{
			var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in await _departments.GetAllMembersForDepartmentIncludingDeletedAsync(departmentId) ?? new List<DepartmentMember>())
				if (DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
					ids.Add(member.UserId);
			return ids;
		}

		public async Task<bool> IsValidStaffingLevelAsync(int departmentId, int staffingLevel)
		{
			var set = await _customStates.GetActiveStaffingLevelsForDepartmentAsync(departmentId);
			if (set == null)
				return Enum.IsDefined(typeof(UserStateTypes), staffingLevel);
			return set.GetActiveDetails().Any(d => d.CustomStateDetailId == staffingLevel);
		}

		#endregion Flag and access

		#region Windows

		public async Task<List<AvailabilityWindow>> GetWindowsAsync(int departmentId, DateTime fromUtc, DateTime toUtc, string userId = null)
		{
			if (!await IsEnabledAsync(departmentId))
				return new List<AvailabilityWindow>();
			if (toUtc < fromUtc)
				(fromUtc, toUtc) = (toUtc, fromUtc);
			var (department, rows) = await LoadRowsAsync(departmentId, fromUtc, toUtc, userId);
			return AvailabilityExpander.Clip(AvailabilityExpander.Expand(rows, department, fromUtc, toUtc), fromUtc, toUtc);
		}

		public async Task<List<AvailabilityWindow>> GetAvailableForAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			if (!await IsEnabledAsync(departmentId))
				return new List<AvailabilityWindow>();
			if (toUtc < fromUtc)
				(fromUtc, toUtc) = (toUtc, fromUtc);
			var (department, rows) = await LoadRowsAsync(departmentId, fromUtc, toUtc, null);
			return AvailabilityExpander.AvailableFor(AvailabilityExpander.Expand(rows, department, fromUtc, toUtc), fromUtc, toUtc);
		}

		private async Task<(Department Department, List<MemberAvailability> Rows)> LoadRowsAsync(int departmentId, DateTime fromUtc, DateTime toUtc, string userId)
		{
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var rows = string.IsNullOrWhiteSpace(userId)
				? await _windows.GetForDepartmentAsync(departmentId, fromUtc, toUtc)
				: await _windows.GetForUserAsync(departmentId, userId);
			var current = await CurrentMemberIdsAsync(departmentId);
			return (department, (rows ?? new List<MemberAvailability>())
				.Where(r => r != null && r.DepartmentId == departmentId && !r.IsDeleted && r.UserId != null && current.Contains(r.UserId)).ToList());
		}

		public async Task<List<MemberAvailability>> GetMyAvailabilityAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return new List<MemberAvailability>();
			// A removed, disabled or import-dormant member reads nothing, as on every other read (LoadRowsAsync, GetAccessAsync).
			if (!DepartmentMemberStateHelper.IsCurrentMember(await _departments.GetDepartmentMemberAsync(userId, departmentId, false), departmentId))
				return new List<MemberAvailability>();
			return Order(await _windows.GetForUserAsync(departmentId, userId), departmentId);
		}

		public async Task<AvailabilityOutcome<List<MemberAvailability>>> GetMemberAvailabilityAsync(int departmentId, string memberUserId, string actorUserId)
		{
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<List<MemberAvailability>>.Fail(AvailabilityErrors.Disabled);
			if (string.IsNullOrWhiteSpace(memberUserId) || !await CanSuperviseAsync(access, departmentId, actorUserId, memberUserId))
				return AvailabilityOutcome<List<MemberAvailability>>.Fail(AvailabilityErrors.NotAllowed);
			return AvailabilityOutcome<List<MemberAvailability>>.Ok(Order(await _windows.GetForUserAsync(departmentId, memberUserId), departmentId));
		}

		private static List<MemberAvailability> Order(IEnumerable<MemberAvailability> rows, int departmentId) =>
			(rows ?? Enumerable.Empty<MemberAvailability>()).Where(r => r != null && r.DepartmentId == departmentId && !r.IsDeleted)
				.OrderBy(r => r.DaysOfWeek == 0 ? 1 : 0).ThenBy(r => r.StartsOnUtc).ThenBy(r => r.StartMinuteOfDay).ThenBy(r => r.MemberAvailabilityId).ToList();

		public Task<AvailabilityOutcome<MemberAvailability>> SaveMyAvailabilityAsync(MemberAvailability window, string userId, CancellationToken cancellationToken = default)
		{
			if (window != null)
				window.UserId = userId;
			return SaveWindowAsync(window, userId, cancellationToken);
		}

		public Task<AvailabilityOutcome<MemberAvailability>> SaveMemberAvailabilityAsync(MemberAvailability window, string actorUserId, CancellationToken cancellationToken = default) =>
			SaveWindowAsync(window, actorUserId, cancellationToken);

		private async Task<AvailabilityOutcome<MemberAvailability>> SaveWindowAsync(MemberAvailability window, string actorUserId, CancellationToken cancellationToken)
		{
			if (window == null)
				return AvailabilityOutcome<MemberAvailability>.Fail(AvailabilityErrors.NotFound);
			var departmentId = window.DepartmentId;
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<MemberAvailability>.Fail(AvailabilityErrors.Disabled);
			if (!access.IsMember || string.IsNullOrWhiteSpace(window.UserId))
				return AvailabilityOutcome<MemberAvailability>.Fail(AvailabilityErrors.NotAllowed);

			var self = Same(window.UserId, actorUserId);
			if (!self && !await CanSuperviseAsync(access, departmentId, actorUserId, window.UserId))
				return AvailabilityOutcome<MemberAvailability>.Fail(AvailabilityErrors.NotAllowed);
			if (!(await CurrentMemberIdsAsync(departmentId)).Contains(window.UserId))
				return AvailabilityOutcome<MemberAvailability>.Fail(AvailabilityErrors.NotAMember);

			AvailabilityRules.Normalize(window);
			var levelValid = !window.StaffingLevel.HasValue || await IsValidStaffingLevelAsync(departmentId, window.StaffingLevel.Value);
			var error = AvailabilityRules.Validate(window, _ => levelValid);
			if (error != AvailabilityErrors.None)
				return AvailabilityOutcome<MemberAvailability>.Fail(error);

			var source = self ? MemberAvailabilitySources.Member : MemberAvailabilitySources.Supervisor;
			var now = DateTime.UtcNow;
			MemberAvailability saved;
			string before = null;
			string action;
			if (window.MemberAvailabilityId > 0)
			{
				var existing = await _windows.GetByIdForDepartmentAsync(departmentId, window.MemberAvailabilityId);
				if (existing == null || existing.IsDeleted || !Same(existing.UserId, window.UserId))
					return AvailabilityOutcome<MemberAvailability>.Fail(AvailabilityErrors.NotFound);
				before = JsonConvert.SerializeObject(Snapshot(existing));
				existing.Kind = window.Kind;
				existing.DaysOfWeek = window.DaysOfWeek;
				existing.StartMinuteOfDay = window.StartMinuteOfDay;
				existing.DurationMinutes = window.DurationMinutes;
				existing.EffectiveFrom = window.EffectiveFrom;
				existing.EffectiveTo = window.EffectiveTo;
				existing.StartsOnUtc = window.StartsOnUtc;
				existing.EndsOnUtc = window.EndsOnUtc;
				existing.ResponseMinutes = window.ResponseMinutes;
				existing.StaffingLevel = window.StaffingLevel;
				existing.Source = (int)source;
				existing.UpdatedOn = now;
				existing.UpdatedByUserId = actorUserId;
				saved = await _windows.UpdateAsync(existing, cancellationToken);
				action = "Changed";
			}
			else
			{
				saved = await _windows.InsertAsync(new MemberAvailability
				{
					DepartmentId = departmentId,
					UserId = window.UserId,
					Kind = window.Kind,
					DaysOfWeek = window.DaysOfWeek,
					StartMinuteOfDay = window.StartMinuteOfDay,
					DurationMinutes = window.DurationMinutes,
					EffectiveFrom = window.EffectiveFrom,
					EffectiveTo = window.EffectiveTo,
					StartsOnUtc = window.StartsOnUtc,
					EndsOnUtc = window.EndsOnUtc,
					ResponseMinutes = window.ResponseMinutes,
					StaffingLevel = window.StaffingLevel,
					Source = (int)source,
					CreatedOn = now,
					CreatedByUserId = actorUserId
				}, cancellationToken);
				action = "Added";
			}

			if (!self)
				Audit(departmentId, actorUserId, AuditLogTypes.AvailabilitySetBySupervisor, before, JsonConvert.SerializeObject(Snapshot(saved)));
			PublishChanged(saved, action, source, actorUserId, now);
			return AvailabilityOutcome<MemberAvailability>.Ok(saved);
		}

		public Task<AvailabilityOutcome<bool>> DeleteMyAvailabilityAsync(int departmentId, int memberAvailabilityId, string userId, CancellationToken cancellationToken = default) =>
			DeleteWindowAsync(departmentId, memberAvailabilityId, userId, null, true, cancellationToken);

		public Task<AvailabilityOutcome<bool>> DeleteMemberAvailabilityAsync(int departmentId, int memberAvailabilityId, string actorUserId, string memberUserId,
			CancellationToken cancellationToken = default) =>
			DeleteWindowAsync(departmentId, memberAvailabilityId, actorUserId, memberUserId, false, cancellationToken);

		private async Task<AvailabilityOutcome<bool>> DeleteWindowAsync(int departmentId, int memberAvailabilityId, string actorUserId, string memberUserId, bool ownOnly,
			CancellationToken cancellationToken)
		{
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.Disabled);
			if (!access.IsMember)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotAllowed);

			var existing = memberAvailabilityId > 0 ? await _windows.GetByIdForDepartmentAsync(departmentId, memberAvailabilityId) : null;
			if (existing == null || existing.IsDeleted)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotFound);
			// The window must be the member the request names: an id typed against the wrong member removes nothing.
			if (!string.IsNullOrWhiteSpace(memberUserId) && !Same(existing.UserId, memberUserId.Trim()))
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotFound);
			var self = Same(existing.UserId, actorUserId);
			if (ownOnly && !self)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotFound);
			if (!self && !await CanSuperviseAsync(access, departmentId, actorUserId, existing.UserId))
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotAllowed);

			var before = JsonConvert.SerializeObject(Snapshot(existing));
			var now = DateTime.UtcNow;
			existing.IsDeleted = true;
			existing.UpdatedOn = now;
			existing.UpdatedByUserId = actorUserId;
			await _windows.UpdateAsync(existing, cancellationToken);

			var source = self ? MemberAvailabilitySources.Member : MemberAvailabilitySources.Supervisor;
			if (!self)
				Audit(departmentId, actorUserId, AuditLogTypes.AvailabilitySetBySupervisor, before, JsonConvert.SerializeObject(Snapshot(existing)));
			PublishChanged(existing, "Removed", source, actorUserId, now);
			return AvailabilityOutcome<bool>.Ok(true);
		}

		private void PublishChanged(MemberAvailability window, string action, MemberAvailabilitySources source, string actorUserId, DateTime now)
		{
			if (window == null)
				return;
			ContentWorkflowContext.Publish(_events, new AvailabilityWorkflowEvent
			{
				DepartmentId = window.DepartmentId,
				AvailabilityId = window.MemberAvailabilityId,
				MemberUserId = window.UserId,
				Kind = window.Kind,
				StartsOn = window.DaysOfWeek == 0 ? window.StartsOnUtc : window.EffectiveFrom,
				EndsOn = window.DaysOfWeek == 0 ? window.EndsOnUtc : window.EffectiveTo,
				IsRecurring = window.DaysOfWeek != 0,
				ResponseMinutes = window.ResponseMinutes,
				Action = action,
				ChangedBy = source.ToString(),
				ActorUserId = actorUserId,
				OccurredOn = now
			});
		}

		#endregion Windows

		#region Team and usage

		public async Task<AvailabilityOutcome<List<AvailabilityTeamDay>>> GetTeamAvailabilityAsync(int departmentId, string actorUserId, DateTime fromLocal, DateTime toLocal,
			int? groupId = null)
		{
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<List<AvailabilityTeamDay>>.Fail(AvailabilityErrors.Disabled);
			if (!access.CanSupervise)
				return AvailabilityOutcome<List<AvailabilityTeamDay>>.Fail(AvailabilityErrors.NotAllowed);
			// The read runs to the midnight after the last day, so the last day must have one (9999-12-31 has none).
			if (toLocal.Date < fromLocal.Date || (toLocal.Date - fromLocal.Date).TotalDays + 1 > AvailabilityRules.MaxTeamDays || toLocal.Date >= DateTime.MaxValue.Date)
				return AvailabilityOutcome<List<AvailabilityTeamDay>>.Fail(AvailabilityErrors.InvalidRange);

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var fromUtc = AvailabilityExpander.ToUtc(fromLocal.Date, department);
			var toUtc = AvailabilityExpander.ToUtc(toLocal.Date.AddDays(1), department);
			var people = await SupervisedUserIdsAsync(access, departmentId, groupId);
			var rows = (await _windows.GetForDepartmentAsync(departmentId, fromUtc, toUtc) ?? new List<MemberAvailability>())
				.Where(r => r != null && r.DepartmentId == departmentId && !r.IsDeleted && r.UserId != null && people.Contains(r.UserId)).ToList();
			return AvailabilityOutcome<List<AvailabilityTeamDay>>.Ok(
				AvailabilityExpander.TeamDays(AvailabilityExpander.Expand(rows, department, fromUtc, toUtc), department, fromLocal, toLocal));
		}

		public async Task<AvailabilityUsage> GetUsageAsync(int departmentId)
		{
			var usage = new AvailabilityUsage();
			if (departmentId <= 0)
				return usage;

			var now = DateTime.UtcNow;
			var current = await CurrentMemberIdsAsync(departmentId);
			var rows = (await _windows.GetForDepartmentAsync(departmentId, now, now.AddYears(1)) ?? new List<MemberAvailability>())
				.Where(r => r != null && !r.IsDeleted && r.UserId != null && current.Contains(r.UserId) && (r.DaysOfWeek != 0 || r.EndsOnUtc > now)).ToList();
			usage.MembersWithWindows = rows.Select(r => r.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			usage.MembersWithStandby = rows.Where(r => r.Kind == (int)MemberAvailabilityKinds.Standby).Select(r => r.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			usage.WindowsWithStaffingLevel = rows.Count(r => r.StaffingLevel.HasValue);
			usage.ConvertedWindows = rows.Count(r => r.Source == (int)MemberAvailabilitySources.Converted);

			try
			{
				usage.MembersWithStaffingSchedules = (await _scheduledTasks.Value.GetAllScheduledTasksAsync() ?? new List<ScheduledTask>())
					.Where(t => t != null && t.Active && t.DepartmentId == departmentId && t.TaskType == (int)TaskTypes.UserStaffingLevel && t.UserId != null && current.Contains(t.UserId))
					.Select(t => t.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts availability: staffing schedules could not be counted.");
			}

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var today = AvailabilityExpander.LocalDate(now, department);
			usage.MembersWithLaborClass = (await _laborClasses.GetForDepartmentAsync(departmentId) ?? new List<MemberLaborClass>())
				.Where(c => c?.UserId != null && current.Contains(c.UserId) && AvailabilityRules.LaborClassAppliesOn(c, today))
				.Select(c => c.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			return usage;
		}

		#endregion Team and usage

		#region Labor classes

		public async Task<List<MemberLaborClass>> GetLaborClassesAsync(int departmentId, string userId = null)
		{
			if (departmentId <= 0 || !await IsEnabledAsync(departmentId))
				return new List<MemberLaborClass>();
			var rows = string.IsNullOrWhiteSpace(userId) ? await _laborClasses.GetForDepartmentAsync(departmentId) : await _laborClasses.GetForUserAsync(departmentId, userId);
			return (rows ?? new List<MemberLaborClass>()).Where(c => c != null && c.DepartmentId == departmentId).ToList();
		}

		public async Task<List<MemberLaborClass>> GetLaborClassesOnAsync(int departmentId, DateTime localDate, string userId = null)
		{
			var rows = await GetLaborClassesAsync(departmentId, userId);
			if (string.IsNullOrWhiteSpace(userId) && rows.Count > 0)
			{
				var current = await CurrentMemberIdsAsync(departmentId);
				rows = rows.Where(c => c.UserId != null && current.Contains(c.UserId)).ToList();
			}
			return rows.Where(c => AvailabilityRules.LaborClassAppliesOn(c, localDate)).ToList();
		}

		public async Task<AvailabilityOutcome<MemberLaborClass>> SaveLaborClassAsync(MemberLaborClass laborClass, string actorUserId, CancellationToken cancellationToken = default)
		{
			if (laborClass == null)
				return AvailabilityOutcome<MemberLaborClass>.Fail(AvailabilityErrors.NotFound);
			var departmentId = laborClass.DepartmentId;
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<MemberLaborClass>.Fail(AvailabilityErrors.Disabled);
			if (!access.CanManageLaborClasses)
				return AvailabilityOutcome<MemberLaborClass>.Fail(AvailabilityErrors.NotAllowed);
			var error = AvailabilityRules.ValidateLaborClass(laborClass);
			if (error != AvailabilityErrors.None)
				return AvailabilityOutcome<MemberLaborClass>.Fail(error);
			if (string.IsNullOrWhiteSpace(laborClass.UserId) || !(await CurrentMemberIdsAsync(departmentId)).Contains(laborClass.UserId))
				return AvailabilityOutcome<MemberLaborClass>.Fail(AvailabilityErrors.NotAMember);

			var name = laborClass.ClassKind == (int)MemberLaborClassKinds.Custom ? laborClass.CustomName.Trim() : null;
			MemberLaborClass saved;
			string before = null;
			if (laborClass.MemberLaborClassId > 0)
			{
				var existing = await _laborClasses.GetByIdForDepartmentAsync(departmentId, laborClass.MemberLaborClassId);
				if (existing == null || !Same(existing.UserId, laborClass.UserId))
					return AvailabilityOutcome<MemberLaborClass>.Fail(AvailabilityErrors.NotFound);
				before = JsonConvert.SerializeObject(LaborClassSnapshot(existing));
				existing.ClassKind = laborClass.ClassKind;
				existing.CustomName = name;
				existing.EffectiveFrom = laborClass.EffectiveFrom?.Date;
				existing.EffectiveTo = laborClass.EffectiveTo?.Date;
				saved = await _laborClasses.UpdateAsync(existing, cancellationToken);
			}
			else
			{
				saved = await _laborClasses.InsertAsync(new MemberLaborClass
				{
					DepartmentId = departmentId,
					UserId = laborClass.UserId,
					ClassKind = laborClass.ClassKind,
					CustomName = name,
					EffectiveFrom = laborClass.EffectiveFrom?.Date,
					EffectiveTo = laborClass.EffectiveTo?.Date,
					CreatedOn = DateTime.UtcNow,
					CreatedByUserId = actorUserId
				}, cancellationToken);
			}

			Audit(departmentId, actorUserId, AuditLogTypes.MemberLaborClassChanged, before, JsonConvert.SerializeObject(LaborClassSnapshot(saved)));
			return AvailabilityOutcome<MemberLaborClass>.Ok(saved);
		}

		public async Task<AvailabilityOutcome<bool>> DeleteLaborClassAsync(int departmentId, int memberLaborClassId, string actorUserId, CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.Disabled);
			if (!access.CanManageLaborClasses)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotAllowed);
			var existing = memberLaborClassId > 0 ? await _laborClasses.GetByIdForDepartmentAsync(departmentId, memberLaborClassId) : null;
			if (existing == null)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotFound);

			var before = JsonConvert.SerializeObject(LaborClassSnapshot(existing));
			await _laborClasses.DeleteAsync(existing, cancellationToken);
			Audit(departmentId, actorUserId, AuditLogTypes.MemberLaborClassChanged, before, null);
			return AvailabilityOutcome<bool>.Ok(true);
		}

		#endregion Labor classes

		#region Staffing schedules

		public async Task<List<ScheduledTask>> GetStaffingSchedulesAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return new List<ScheduledTask>();
			return (await _scheduledTasks.Value.GetScheduledTasksByUserTypeAsync(userId, (int)TaskTypes.UserStaffingLevel) ?? new List<ScheduledTask>())
				.Where(t => StaffingScheduleConversion.IsStaffingSchedule(t, departmentId, userId)).OrderBy(t => t.ScheduledTaskId).ToList();
		}

		public async Task<AvailabilityOutcome<List<MemberAvailability>>> ConvertStaffingSchedulesAsync(int departmentId, string userId, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<List<MemberAvailability>>.Fail(AvailabilityErrors.Disabled);
			if (!access.IsMember || string.IsNullOrWhiteSpace(userId))
				return AvailabilityOutcome<List<MemberAvailability>>.Fail(AvailabilityErrors.NotAllowed);
			var self = Same(userId, actorUserId);
			if (!self && !access.IsDepartmentAdmin)
				return AvailabilityOutcome<List<MemberAvailability>>.Fail(AvailabilityErrors.NotAllowed);
			if (!(await CurrentMemberIdsAsync(departmentId)).Contains(userId))
				return AvailabilityOutcome<List<MemberAvailability>>.Fail(AvailabilityErrors.NotAMember);

			var tasks = await GetStaffingSchedulesAsync(departmentId, userId);
			if (tasks.Count == 0)
				return AvailabilityOutcome<List<MemberAvailability>>.Fail(AvailabilityErrors.NothingToConvert);

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var now = DateTime.UtcNow;
			var conversion = StaffingScheduleConversion.Convert(tasks, departmentId, userId, now, department, await ConvertedKindsAsync(departmentId), StaffingCatchUp());
			if (conversion.ConvertedTaskIds.Count == 0)
				return AvailabilityOutcome<List<MemberAvailability>>.Fail(AvailabilityErrors.NothingToConvert);

			// One transaction: the rows and the deactivation of the schedules they replace commit together or not at all. A failure part
			// way leaves the schedules running and no rows (the request fails; a retry converts them again from the start), never rows beside
			// a schedule that still runs, a duplicate row on retry, or a success reported while a schedule is still active. Tasks are
			// deactivated, never deleted.
			var owns = _unitOfWork != null && _unitOfWork.Transaction == null;
			if (_unitOfWork != null)
				await _unitOfWork.CreateOrGetConnectionAsync(cancellationToken);

			var written = new List<MemberAvailability>();
			try
			{
				foreach (var row in conversion.Rows)
				{
					row.CreatedOn = now;
					row.CreatedByUserId = actorUserId;
					written.Add(await _windows.InsertAsync(row, cancellationToken));
				}

				foreach (var taskId in conversion.ConvertedTaskIds)
					await _scheduledTasks.Value.DisabledScheduledTaskByIdAsync(taskId, cancellationToken);

				if (owns)
					_unitOfWork.CommitChanges();
			}
			catch
			{
				if (owns)
					_unitOfWork.DiscardChanges();
				throw;
			}

			// After the commit: a read during the transaction may have cached the schedules as still active.
			try
			{
				_scheduledTasks.Value.InvalidateScheduledTasksCache();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts availability: the scheduled tasks cache could not be cleared after a conversion.");
			}

			foreach (var saved in written)
			{
				if (!self)
					Audit(departmentId, actorUserId, AuditLogTypes.AvailabilitySetBySupervisor, null, JsonConvert.SerializeObject(Snapshot(saved)));
				PublishChanged(saved, "Added", MemberAvailabilitySources.Converted, actorUserId, now);
			}

			return AvailabilityOutcome<List<MemberAvailability>>.Ok(written);
		}

		/// <summary>The staffing scheduler's catch-up interval (WorkerConfig.ScheduledTaskCatchUpMinutes), which the staffing pass shares.</summary>
		private static TimeSpan StaffingCatchUp() => TimeSpan.FromMinutes(Math.Max(0, Config.WorkerConfig.ScheduledTaskCatchUpMinutes));

		/// <summary>
		/// The kind a converted row gets for its staffing level: Unavailable when the level means unavailable (a custom level's meaning, or
		/// the built-in Unavailable), else Available — a schedule that turns a member unavailable at night must not read as available.
		/// </summary>
		public static int ConvertedKind(int? staffingMeaning) =>
			staffingMeaning == (int)StaffingBaseTypes.Unavailable ? (int)MemberAvailabilityKinds.Unavailable : (int)MemberAvailabilityKinds.Available;

		private async Task<Func<int, int>> ConvertedKindsAsync(int departmentId)
		{
			CustomState set = null;
			try
			{
				set = await _customStates.GetActiveStaffingLevelsForDepartmentAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts availability: staffing levels could not be read for the conversion; converted rows read as Available.");
			}
			var details = set?.GetActiveDetails() ?? new List<CustomStateDetail>();
			return level =>
			{
				var detail = details.FirstOrDefault(d => d.CustomStateDetailId == level);
				int? meaning = detail != null ? detail.BaseType : set == null || Enum.IsDefined(typeof(UserStateTypes), level) ? (int)BuiltInStatusBaseTypes.ForStaffing(level) : (int?)null;
				return ConvertedKind(meaning);
			};
		}

		public async Task<int> ApplyStaffingLevelsAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
			var catchUp = StaffingCatchUp();
			var from = nowUtc - catchUp;
			var to = nowUtc + StaffingLookAhead;
			var applied = 0;

			var rows = await _windows.GetWithStaffingLevelAsync(cancellationToken) ?? new List<MemberAvailability>();
			foreach (var department in rows.Where(r => r != null && !r.IsDeleted && r.StaffingLevel.HasValue && r.UserId != null).GroupBy(r => r.DepartmentId))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					if (!await IsEnabledAsync(department.Key))
						continue;
					var dept = await _departments.GetDepartmentByIdAsync(department.Key, false);
					if (dept == null)
						continue;

					var rowsById = department.GroupBy(r => r.MemberAvailabilityId).ToDictionary(g => g.Key, g => g.First());
					var occurrences = AvailabilityExpander.Expand(department, dept, from, to)
						.Where(w => w.StartsOnUtc >= from && w.StartsOnUtc <= to && !StartsBeforeItApplies(w, rowsById)).ToList();
					if (occurrences.Count == 0)
						continue;

					// ADP department operation lock: deferred, not dropped; the catch-up interval runs it on a later pass.
					if (await _locks.IsDepartmentLockedAsync(department.Key))
						continue;

					var active = new HashSet<string>(await _departments.GetActiveMemberUserIdsAsync(department.Key) ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
					var last = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
					foreach (var state in await _userStates.Value.GetLatestStatesForDepartmentAsync(department.Key, true) ?? new List<UserState>())
						if (state?.UserId != null && (!last.TryGetValue(state.UserId, out var at) || state.Timestamp > at))
							last[state.UserId] = state.Timestamp;

					foreach (var due in AvailabilityExpander.DueStaffing(occurrences.Where(o => active.Contains(o.UserId)), nowUtc, StaffingLookAhead, catchUp, last))
					{
						// A staffing set since the read above (the member's own change, say) wins as it would have had it been read: the
						// DueStaffing check is made again on the member's latest staffing right before the write.
						if (await StaffingSetSinceStartAsync(department.Key, due))
							continue;

						var state = new UserState
						{
							UserId = due.UserId,
							DepartmentId = department.Key,
							State = due.StaffingLevel.Value,
							Timestamp = DateTime.UtcNow,
							Note = StaffingNote
						};
						try
						{
							await _userStates.Value.CreateUserStateAsync(state, true, cancellationToken);
							applied++;
						}
						catch (Exception ex)
						{
							var cancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
							// Saved, but its protected-data step or its announcement did not run: both run again now, so the note is
							// protected and the change announced (still as automatic), rather than leaving it plaintext and unannounced.
							if (state.UserStateId > 0 && await FinishStaffingAsync(department.Key, state.UserStateId))
								applied++;
							else if (!cancelled)
								Logging.LogException(ex, $"Shifts availability: staffing level from availability {due.MemberAvailabilityId} could not be written.");
							if (cancelled)
								throw;
						}
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts availability: the staffing pass failed for department {department.Key}.");
				}
			}

			return applied;
		}

		/// <summary>
		/// A recurring window with no effective date applies from when it was saved ("from now"): a start before that is not caught up.
		/// Converted rows keep the catch-up (they continue a Staffing Schedule the scheduler would still have run late), and one-off rows
		/// and explicit effective dates are taken as written.
		/// </summary>
		public static bool StartsBeforeItApplies(AvailabilityWindow occurrence, IDictionary<int, MemberAvailability> rows) =>
			occurrence != null && rows != null && rows.TryGetValue(occurrence.MemberAvailabilityId, out var row) && row != null && row.DaysOfWeek != 0 &&
			!row.EffectiveFrom.HasValue && row.Source != (int)MemberAvailabilitySources.Converted && row.CreatedOn > DateTime.MinValue &&
			occurrence.StartsOnUtc < DateTime.SpecifyKind(row.CreatedOn, DateTimeKind.Utc);

		/// <summary>
		/// The member's latest staffing (read now, in this department) was written at or after the start's look-ahead: the rule
		/// <see cref="AvailabilityExpander.DueStaffing"/> applies to the pass's read, applied again to what is there now.
		/// </summary>
		private async Task<bool> StaffingSetSinceStartAsync(int departmentId, AvailabilityWindow due)
		{
			var latest = await _userStates.Value.GetLastUserStateByUserIdAsync(due.UserId);
			if (latest == null || latest.UserStateId <= 0 || latest.DepartmentId != departmentId)
				return false;
			return DateTime.SpecifyKind(latest.Timestamp, DateTimeKind.Utc) >= due.StartsOnUtc - StaffingLookAhead;
		}

		/// <summary>
		/// Runs the protected-data step and the announcement again for a staffing this pass saved whose save then failed (the step is
		/// idempotent; the announcement only goes out while it is still the member's latest). False when the protected write is still
		/// refused: the staffing stays unannounced, as an unprotected staffing is on the API's resume path.
		/// </summary>
		private async Task<bool> FinishStaffingAsync(int departmentId, int userStateId)
		{
			try
			{
				await _userStates.Value.ProtectUserStateAsync(departmentId, userStateId, CancellationToken.None);
				await _userStates.Value.AnnounceUserStateAsync(departmentId, userStateId, true);
				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts availability: staffing {userStateId} was saved but could not be protected and announced.");
				return false;
			}
		}

		#endregion Staffing schedules

		#region Segments

		public async Task<AvailabilityOutcome<SegmentDay>> GetSegmentDayAsync(int departmentId, int shiftDayId, string actorUserId)
		{
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<SegmentDay>.Fail(AvailabilityErrors.Disabled);
			if (!access.IsMember)
				return AvailabilityOutcome<SegmentDay>.Fail(AvailabilityErrors.NotAllowed);

			var schedule = shiftDayId > 0 ? await _roster.Value.GetScheduleForDayAsync(shiftDayId) : null;
			if (schedule?.Shift == null || schedule.Day == null || schedule.Shift.DepartmentId != departmentId)
				return AvailabilityOutcome<SegmentDay>.Fail(AvailabilityErrors.NotFound);

			var scope = await ScopeAsync(departmentId, actorUserId);
			var day = new SegmentDay
			{
				ShiftId = schedule.Shift.ShiftId,
				ShiftDayId = shiftDayId,
				ShiftName = schedule.Shift.Name,
				Day = schedule.Day.Day.Date,
				StartsOnUtc = schedule.StartsOnUtc,
				EndsOnUtc = schedule.EndsOnUtc
			};
			foreach (var entry in (schedule.Roster ?? new List<ShiftDayRosterEntry>()).Where(e => e != null && !string.IsNullOrWhiteSpace(e.UserId))
				         .GroupBy(e => (e.UserId.ToUpperInvariant(), e.DepartmentGroupId)).Select(g => g.First()))
			{
				day.Members.Add(new SegmentDayMember
				{
					UserId = entry.UserId,
					GroupId = entry.DepartmentGroupId,
					CanAdjust = scope.CanManageShiftGroup(schedule.Shift, entry.DepartmentGroupId)
				});
			}
			day.CanAdjust = day.Members.Any(m => m.CanAdjust);
			day.Adjustments = (await _adjustments.GetForShiftDaysAsync(departmentId, new[] { shiftDayId }) ?? new List<ShiftSegmentAdjustment>())
				.Where(a => a != null && !a.IsDeleted && a.DepartmentId == departmentId && a.ShiftDayId == shiftDayId)
				.OrderBy(a => a.StartsOnUtc).ThenBy(a => a.ShiftSegmentAdjustmentId).ToList();
			foreach (var adjustment in day.Adjustments)
				if (scope.CanManageShiftGroup(schedule.Shift, AdjustmentGroup(schedule, adjustment)))
					day.DeletableAdjustmentIds.Add(adjustment.ShiftSegmentAdjustmentId);
			return AvailabilityOutcome<SegmentDay>.Ok(day);
		}

		public async Task<AvailabilityOutcome<ShiftSegmentAdjustment>> SaveSegmentAdjustmentAsync(ShiftSegmentAdjustment adjustment, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			if (adjustment == null)
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.NotFound);
			var departmentId = adjustment.DepartmentId;
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.Disabled);
			if (!access.IsMember)
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.NotAllowed);
			if (!Enum.IsDefined(typeof(ShiftSegmentAdjustmentKinds), adjustment.Kind))
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.InvalidSegmentKind);

			var schedule = adjustment.ShiftDayId > 0 ? await _roster.Value.GetScheduleForDayAsync(adjustment.ShiftDayId) : null;
			if (schedule?.Shift == null || schedule.Day == null || schedule.Shift.DepartmentId != departmentId)
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.NotFound);

			var slots = (schedule.Roster ?? new List<ShiftDayRosterEntry>()).Where(e => e != null && Same(e.UserId, adjustment.UserId)).ToList();
			if (slots.Count == 0)
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.NotOnShiftDay);
			// The roster slot the adjustment is for (the one RosterResolver.ApplyAdjustments applies it to): the slot of the group it names,
			// which the member must have on the day, else the member's first slot.
			var slot = adjustment.DepartmentGroupId.HasValue ? slots.FirstOrDefault(s => s.DepartmentGroupId == adjustment.DepartmentGroupId) : slots[0];
			if (slot == null)
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.NotOnShiftDay);

			// The check the day's add and remove use (ShiftManagementScope), for the slot's group.
			var scope = await ScopeAsync(departmentId, actorUserId);
			if (!scope.CanManageShiftGroup(schedule.Shift, slot.DepartmentGroupId))
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.NotAllowed);

			AvailabilityRules.AnchorSegment(adjustment, schedule.StartsOnUtc, schedule.EndsOnUtc);
			var error = AvailabilityRules.ValidateSegment(adjustment.Kind, adjustment.StartsOnUtc, adjustment.EndsOnUtc, schedule.StartsOnUtc, schedule.EndsOnUtc);
			if (error != AvailabilityErrors.None)
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(error);

			var live = (await _adjustments.GetForShiftDaysAsync(departmentId, new[] { adjustment.ShiftDayId }) ?? new List<ShiftSegmentAdjustment>())
				.Where(a => a != null && !a.IsDeleted && a.DepartmentId == departmentId && a.ShiftDayId == adjustment.ShiftDayId).ToList();
			// Without an id, the member's adjustment of that kind for the same slot is changed (another slot's is its own row). With one, the
			// stored adjustment must be the member's and in a slot the caller manages too: one they cannot see as theirs to change is NotFound.
			var existing = adjustment.ShiftSegmentAdjustmentId > 0
				? live.FirstOrDefault(a => a.ShiftSegmentAdjustmentId == adjustment.ShiftSegmentAdjustmentId)
				: live.FirstOrDefault(a => Same(a.UserId, adjustment.UserId) && a.Kind == adjustment.Kind && AdjustmentGroup(schedule, a) == slot.DepartmentGroupId);
			if (adjustment.ShiftSegmentAdjustmentId > 0 &&
			    (existing == null || !Same(existing.UserId, adjustment.UserId) || !scope.CanManageShiftGroup(schedule.Shift, AdjustmentGroup(schedule, existing))))
				return AvailabilityOutcome<ShiftSegmentAdjustment>.Fail(AvailabilityErrors.NotFound);

			var now = DateTime.UtcNow;
			ShiftSegmentAdjustment saved;
			string before = null;
			if (existing != null)
			{
				before = JsonConvert.SerializeObject(SegmentSnapshot(existing));
				existing.Kind = adjustment.Kind;
				existing.DepartmentGroupId = adjustment.DepartmentGroupId;
				existing.StartsOnUtc = adjustment.StartsOnUtc;
				existing.EndsOnUtc = adjustment.EndsOnUtc;
				existing.UpdatedOn = now;
				existing.UpdatedByUserId = actorUserId;
				saved = await _adjustments.UpdateAsync(existing, cancellationToken);
			}
			else
			{
				saved = await _adjustments.InsertAsync(new ShiftSegmentAdjustment
				{
					DepartmentId = departmentId,
					ShiftId = schedule.Shift.ShiftId,
					ShiftDayId = adjustment.ShiftDayId,
					UserId = slot.UserId,
					Kind = adjustment.Kind,
					DepartmentGroupId = adjustment.DepartmentGroupId,
					StartsOnUtc = adjustment.StartsOnUtc,
					EndsOnUtc = adjustment.EndsOnUtc,
					CreatedOn = now,
					CreatedByUserId = actorUserId
				}, cancellationToken);
			}

			Audit(departmentId, actorUserId, AuditLogTypes.ShiftSegmentAdjusted, before, JsonConvert.SerializeObject(SegmentSnapshot(saved)));
			await InvalidateRosterAsync(departmentId);
			return AvailabilityOutcome<ShiftSegmentAdjustment>.Ok(saved);
		}

		public async Task<AvailabilityOutcome<bool>> DeleteSegmentAdjustmentAsync(int departmentId, int shiftSegmentAdjustmentId, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.Disabled);
			if (!access.IsMember)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotAllowed);
			var existing = shiftSegmentAdjustmentId > 0 ? await _adjustments.GetByIdForDepartmentAsync(departmentId, shiftSegmentAdjustmentId) : null;
			if (existing == null || existing.IsDeleted)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotFound);

			var scope = await ScopeAsync(departmentId, actorUserId);
			var schedule = await _roster.Value.GetScheduleForDayAsync(existing.ShiftDayId);
			bool allowed;
			if (schedule?.Shift != null && schedule.Shift.DepartmentId == departmentId)
				allowed = scope.CanManageShiftGroup(schedule.Shift, AdjustmentGroup(schedule, existing));
			else
			{
				allowed = scope.AllGroups; // the day is gone: department-wide supervisors only
			}
			if (!allowed)
				return AvailabilityOutcome<bool>.Fail(AvailabilityErrors.NotAllowed);

			var before = JsonConvert.SerializeObject(SegmentSnapshot(existing));
			existing.IsDeleted = true;
			existing.UpdatedOn = DateTime.UtcNow;
			existing.UpdatedByUserId = actorUserId;
			await _adjustments.UpdateAsync(existing, cancellationToken);
			Audit(departmentId, actorUserId, AuditLogTypes.ShiftSegmentAdjusted, before, JsonConvert.SerializeObject(SegmentSnapshot(existing)));
			await InvalidateRosterAsync(departmentId);
			return AvailabilityOutcome<bool>.Ok(true);
		}

		/// <summary>The group an adjustment is checked against: the group it names, else its member's first slot's group on the day.</summary>
		private static int? AdjustmentGroup(ShiftDaySchedule schedule, ShiftSegmentAdjustment adjustment) =>
			adjustment.DepartmentGroupId ??
			(schedule?.Roster ?? new List<ShiftDayRosterEntry>()).FirstOrDefault(e => e != null && Same(e.UserId, adjustment.UserId))?.DepartmentGroupId;

		private async Task<ShiftManagementScope> ScopeAsync(int departmentId, string userId) =>
			await _authorization.Value.GetShiftManagementScopeAsync(userId, departmentId) ?? ShiftManagementScope.None();

		private async Task InvalidateRosterAsync(int departmentId)
		{
			try
			{
				await _roster.Value.InvalidateAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts availability: the roster cache could not be cleared.");
			}
		}

		#endregion Segments

		#region Helpers

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static object Snapshot(MemberAvailability w) =>
			new
			{
				w.MemberAvailabilityId, w.UserId, w.Kind, w.DaysOfWeek, w.StartMinuteOfDay, w.DurationMinutes, w.EffectiveFrom, w.EffectiveTo, w.StartsOnUtc,
				w.EndsOnUtc, w.ResponseMinutes, w.StaffingLevel, w.Source, w.ScheduledTaskId, w.IsDeleted
			};

		private static object LaborClassSnapshot(MemberLaborClass c) =>
			new { c.MemberLaborClassId, c.UserId, c.ClassKind, c.CustomName, c.EffectiveFrom, c.EffectiveTo };

		private static object SegmentSnapshot(ShiftSegmentAdjustment a) =>
			new { a.ShiftSegmentAdjustmentId, a.ShiftId, a.ShiftDayId, a.UserId, a.Kind, a.DepartmentGroupId, a.StartsOnUtc, a.EndsOnUtc, a.IsDeleted };

		private void Audit(int departmentId, string userId, AuditLogTypes type, string before, string after)
		{
			_events?.SendMessage(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = userId,
				Type = type,
				Before = before,
				After = after,
				Successful = true
			});
		}

		#endregion Helpers
	}
}
