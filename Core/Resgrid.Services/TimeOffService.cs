using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM4 time off (free tier; shifts plan §4.7, §12.4, §12.5, D14, D45). Types and policies are department settings; requests are
	/// decided by the member's policy approvers (Supervisors mode) or the department's approval chain for time off, and Approve Time Off (142)
	/// holders decide outside the chain (audited). Approval claims slot places, writes the shared leave record and lets the roster, staffing
	/// automation, approvals and training follow it. The reason, decision notes and documents are private (ADP catalog 41).
	/// </summary>
	public partial class TimeOffService : ITimeOffService
	{
		/// <summary>The sweep looks back this far for rows it still has to finish.</summary>
		public static readonly TimeSpan SweepLookback = TimeSpan.FromDays(14);

		public const int SweepBatch = 200;

		/// <summary>Pages one sweep pass reads at most (each after the last id of the one before), so skipped rows cannot hold back later ones.</summary>
		public const int SweepPages = 50;

		private readonly ITimeOffTypesRepository _types;
		private readonly ITimeOffPoliciesRepository _policies;
		private readonly ITimeOffBlackoutsRepository _blackouts;
		private readonly ITimeOffRequestsRepository _requests;
		private readonly ITimeOffDecisionsRepository _decisions;
		private readonly ITimeOffRequestFilesRepository _files;
		private readonly ITimeOffSlotClaimsRepository _slots;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IShiftsService _shifts;
		private readonly IMemberLeaveService _leave;
		private readonly IUserStateService _userStates;
		private readonly IFeatureToggleService _flags;
		private readonly IApprovalGateService _gate;
		private readonly Lazy<IApprovalChainService> _chains;
		private readonly Lazy<IProtectedWriteService> _protectedWrite;
		private readonly Lazy<IProtectedReadService> _protectedRead;
		private readonly IProtectedGrantContext _grant;
		private readonly Lazy<ICommunicationService> _communication;
		private readonly IDepartmentSettingsService _settings;
		private readonly IUserProfileService _profiles;
		private readonly IEventAggregator _events;
		private readonly Lazy<IAuthorizationService> _authorization;
		private readonly IUnitOfWork _unitOfWork;
		/// <summary>Workforce Pro's leave balance check (SM7 leave banks), lazily: the pay service reads time off, so it is resolved on use.</summary>
		private readonly Lazy<ILeaveBalanceCheck> _balances;

		public TimeOffService(ITimeOffTypesRepository types, ITimeOffPoliciesRepository policies, ITimeOffBlackoutsRepository blackouts, ITimeOffRequestsRepository requests,
			ITimeOffDecisionsRepository decisions, ITimeOffRequestFilesRepository files, ITimeOffSlotClaimsRepository slots, IDepartmentsService departments,
			IDepartmentGroupsService groups, IPersonnelRolesService roles, IPermissionsService permissions, IShiftsService shifts, IMemberLeaveService leave,
			IUserStateService userStates, IFeatureToggleService flags, IApprovalGateService gate, Lazy<IApprovalChainService> chains,
			Lazy<IProtectedWriteService> protectedWrite, Lazy<IProtectedReadService> protectedRead, IProtectedGrantContext grant, Lazy<ICommunicationService> communication,
			IDepartmentSettingsService settings, IUserProfileService profiles, IEventAggregator events, Lazy<IAuthorizationService> authorization, IUnitOfWork unitOfWork,
			Lazy<ILeaveBalanceCheck> balances = null)
		{
			_types = types;
			_policies = policies;
			_blackouts = blackouts;
			_requests = requests;
			_decisions = decisions;
			_files = files;
			_slots = slots;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_shifts = shifts;
			_leave = leave;
			_userStates = userStates;
			_flags = flags;
			_gate = gate;
			_chains = chains;
			_protectedWrite = protectedWrite;
			_protectedRead = protectedRead;
			_grant = grant;
			_communication = communication;
			_settings = settings;
			_profiles = profiles;
			_events = events;
			_authorization = authorization;
			_unitOfWork = unitOfWork;
			_balances = balances;
		}

		/// <summary>
		/// Runs <paramref name="work"/> in the unit of work's transaction (joining the caller's, or owning one): the repositories enlist in it,
		/// so the writes inside commit together. An exception rolls an owned transaction back and is rethrown.
		/// </summary>
		private async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
		{
			var owns = _unitOfWork.Transaction == null;
			await _unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				var result = await work();
				if (owns)
					_unitOfWork.CommitChanges();
				return result;
			}
			catch
			{
				if (owns)
					_unitOfWork.DiscardChanges();
				throw;
			}
		}

		public async Task<bool> IsEnabledAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsTimeOff, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: the feature flag could not be read; time off stays off.");
				return false;
			}
		}

		#region Types

		public async Task<List<TimeOffType>> GetTypesAsync(int departmentId, bool includeArchived = false)
		{
			if (departmentId <= 0)
				return new List<TimeOffType>();
			var types = await _types.GetForDepartmentAsync(departmentId) ?? new List<TimeOffType>();
			return types.Where(t => t.DepartmentId == departmentId && (includeArchived || !t.IsArchived)).ToList();
		}

		public async Task<TimeOffType> GetTypeAsync(int departmentId, int timeOffTypeId) =>
			(await GetTypesAsync(departmentId, true)).FirstOrDefault(t => t.TimeOffTypeId == timeOffTypeId);

		public async Task<TimeOffType> SaveTypeAsync(TimeOffType type, string userId, CancellationToken cancellationToken = default)
		{
			if (type == null || type.DepartmentId <= 0 || string.IsNullOrWhiteSpace(type.Name))
				return null;

			var now = DateTime.UtcNow;
			TimeOffType existing = null;
			if (type.TimeOffTypeId > 0)
			{
				existing = await GetTypeAsync(type.DepartmentId, type.TimeOffTypeId);
				if (existing == null)
					return null;
			}

			var before = existing == null ? null : JsonConvert.SerializeObject(existing);
			var row = existing ?? new TimeOffType { DepartmentId = type.DepartmentId, CreatedOn = now, CreatedByUserId = userId };
			row.Name = Trim(type.Name, TimeOffType.MaxNameLength);
			row.Code = Trim(type.Code, TimeOffType.MaxCodeLength);
			row.Color = NormalizeColor(type.Color);
			row.Category = Enum.IsDefined(typeof(TimeOffCategories), type.Category) ? type.Category : (int)TimeOffCategories.Other;
			row.IsPaid = type.IsPaid;
			row.CountsAsHoursWorked = type.CountsAsHoursWorked;
			row.RequiresApproval = type.RequiresApproval;
			row.MinNoticeHours = Math.Max(0, Math.Min(type.MinNoticeHours, 24 * 366));
			row.RequiresDocumentation = type.RequiresDocumentation;
			row.RequiresReason = type.RequiresReason;
			row.PausesTraining = type.PausesTraining;
			row.ExemptFromLimits = type.ExemptFromLimits;
			row.AllowPartialDay = type.AllowPartialDay;
			row.StaffingLevel = type.StaffingLevel;
			row.ReturnStaffingLevel = type.ReturnStaffingLevel;
			row.SortOrder = type.SortOrder;
			// Archive and restore belong to SetTypeArchivedAsync: an edit keeps the stored state (a stale form cannot restore an archived type).
			if (existing == null)
				row.IsArchived = type.IsArchived;
			// PayCodeId and AccrualBankTypeId belong to Workforce Pro SM7: kept as stored here.
			if (existing != null)
			{
				row.UpdatedOn = now;
				row.UpdatedByUserId = userId;
			}

			if (existing == null)
			{
				var created = await _types.SaveOrUpdateAsync(row, cancellationToken);
				Audit(type.DepartmentId, userId, AuditLogTypes.TimeOffTypeChanged, before, JsonConvert.SerializeObject(created));
				return created;
			}

			// Only the edited fields are written: an archive (or restore) saved after this edit read the type is not reversed by it.
			if (!await _types.UpdateEditableAsync(row, cancellationToken))
				return null;
			// The audit records what this edit wrote, before the refresh: a later writer's values are not attributed to this administrator, and a
			// failed refresh does not lose the entry for an edit that committed.
			Audit(type.DepartmentId, userId, AuditLogTypes.TimeOffTypeChanged, before, JsonConvert.SerializeObject(row));
			try
			{
				return await GetTypeAsync(type.DepartmentId, type.TimeOffTypeId) ?? row;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Reading time off type {type.TimeOffTypeId} back after an edit failed; the edit is saved.");
				return row;
			}
		}

		public async Task<bool> SetTypeArchivedAsync(int departmentId, int timeOffTypeId, bool archived, string userId, CancellationToken cancellationToken = default)
		{
			var type = await GetTypeAsync(departmentId, timeOffTypeId);
			if (type == null)
				return false;
			if (type.IsArchived == archived)
				return true;
			var before = JsonConvert.SerializeObject(type);
			type.IsArchived = archived;
			type.UpdatedOn = DateTime.UtcNow;
			type.UpdatedByUserId = userId;
			// Only the archived flag: an edit saved meanwhile keeps its fields.
			if (!await _types.SetArchivedAsync(departmentId, timeOffTypeId, archived, userId, type.UpdatedOn.Value, cancellationToken))
				return false;
			Audit(departmentId, userId, AuditLogTypes.TimeOffTypeChanged, before, JsonConvert.SerializeObject(type));
			return true;
		}

		public async Task<List<TimeOffType>> EnsureDefaultTypesAsync(int departmentId, string userId, CancellationToken cancellationToken = default)
		{
			var all = await GetTypesAsync(departmentId, true);
			if (all.Count > 0)
				return all.Where(t => !t.IsArchived).ToList();

			if (departmentId <= 0)
				return new List<TimeOffType>();

			var seeds = new[] { (TimeOffCategories.Vacation, "Vacation", "VAC", "#2e86de"), (TimeOffCategories.Sick, "Sick", "SICK", "#e17055"), (TimeOffCategories.Personal, "Personal", "PERS", "#6c5ce7") };
			var now = DateTime.UtcNow;
			var order = 0;
			var defaults = new List<TimeOffType>();
			foreach (var (category, name, code, color) in seeds)
			{
				var type = TimeOffType.Defaults(category);
				type.DepartmentId = departmentId;
				type.Name = name;
				type.Code = code;
				type.Color = NormalizeColor(color);
				type.SortOrder = order++;
				type.CreatedOn = now;
				type.CreatedByUserId = userId;
				defaults.Add(type);
			}

			// The whole set in one transaction under the department's lock, and only into a department with no type at all: two first visits
			// at once seed one set, and a failure part way seeds none (the next visit seeds again).
			var inserted = await _types.InsertDefaultsIfEmptyAsync(departmentId, defaults, cancellationToken) ?? new List<TimeOffType>();
			foreach (var row in inserted)
				Audit(departmentId, userId, AuditLogTypes.TimeOffTypeChanged, null, JsonConvert.SerializeObject(row));

			return await GetTypesAsync(departmentId);
		}

		#endregion Types

		#region Policies

		public async Task<List<TimeOffPolicy>> GetPoliciesAsync(int departmentId) =>
			departmentId <= 0 ? new List<TimeOffPolicy>() : ((await _policies.GetForDepartmentAsync(departmentId)) ?? new List<TimeOffPolicy>()).Where(p => p.DepartmentId == departmentId).ToList();

		public async Task<TimeOffPolicy> GetPolicyForMemberAsync(int departmentId, string userId)
		{
			var context = await LoadContextAsync(departmentId);
			return context.PolicyFor(userId);
		}

		public async Task<TimeOffPolicy> SavePolicyAsync(TimeOffPolicy policy, string userId, CancellationToken cancellationToken = default)
		{
			if (policy == null || policy.DepartmentId <= 0)
				return null;

			var all = await GetPoliciesAsync(policy.DepartmentId);
			var existing = policy.TimeOffPolicyId > 0 ? all.FirstOrDefault(p => p.TimeOffPolicyId == policy.TimeOffPolicyId) : null;
			if (policy.TimeOffPolicyId > 0 && existing == null)
				return null;

			// One policy per (department, group), and a saved policy keeps its scope: a new policy for a scope another policy already holds is
			// refused (the unique index refuses a racing insert the same way, below), never turned into an edit of that policy.
			if (existing == null)
			{
				if (all.Any(p => p.DepartmentGroupId == policy.DepartmentGroupId))
					return null;
				if (policy.DepartmentGroupId.HasValue)
				{
					var group = await _groups.GetGroupByIdAsync(policy.DepartmentGroupId.Value, false);
					if (group == null || group.DepartmentId != policy.DepartmentId)
						return null;
				}
			}

			var now = DateTime.UtcNow;
			var before = existing == null ? null : JsonConvert.SerializeObject(existing);
			var row = existing ?? new TimeOffPolicy { DepartmentId = policy.DepartmentId, CreatedOn = now, CreatedByUserId = userId };
			row.DepartmentGroupId = existing != null ? existing.DepartmentGroupId : policy.DepartmentGroupId;
			row.ApprovalMode = Enum.IsDefined(typeof(TimeOffApprovalModes), policy.ApprovalMode) ? policy.ApprovalMode : (int)TimeOffApprovalModes.Supervisors;
			row.GroupAdminsApprove = policy.GroupAdminsApprove;
			row.SetApproverRoleIds(policy.GetApproverRoleIds());
			row.EscalateAfterHours = Positive(policy.EscalateAfterHours);
			row.MaxOffPerDay = Positive(policy.MaxOffPerDay);
			row.MaxOffPerShiftDay = Positive(policy.MaxOffPerShiftDay);
			row.MaxAdvanceDays = Positive(policy.MaxAdvanceDays);
			row.MaxRequestDays = policy.MaxRequestDays.HasValue ? Math.Min(Math.Max(1, policy.MaxRequestDays.Value), TimeOffRules.MaxRequestDaysCap) : (int?)null;
			row.AutoApproveMaxHours = policy.AutoApproveMaxHours is decimal hours && hours > 0 ? Math.Round(hours, 2) : (decimal?)null;
			row.MemberCancelUntilHours = policy.MemberCancelUntilHours.HasValue ? Math.Max(0, policy.MemberCancelUntilHours.Value) : (int?)null;
			if (existing != null)
			{
				row.UpdatedOn = now;
				row.UpdatedByUserId = userId;
			}

			TimeOffPolicy saved;
			try
			{
				saved = await _policies.SaveOrUpdateAsync(row, cancellationToken);
			}
			catch (Exception ex) when (existing == null && IsUniqueViolation(ex))
			{
				// UX_TimeOffPolicies_Department_Group / _Default: another save created the scope's policy first.
				return null;
			}
			Audit(policy.DepartmentId, userId, AuditLogTypes.TimeOffPolicyChanged, before, JsonConvert.SerializeObject(saved));
			return saved;
		}

		public async Task<bool> DeletePolicyAsync(int departmentId, int timeOffPolicyId, string userId, CancellationToken cancellationToken = default)
		{
			var policy = (await GetPoliciesAsync(departmentId)).FirstOrDefault(p => p.TimeOffPolicyId == timeOffPolicyId);
			if (policy == null)
				return false;
			// The policy and its blackout rules go together: a failure part way leaves both, never a policy without its blackouts.
			var deleted = await InTransactionAsync(async () =>
			{
				await _blackouts.DeleteForPolicyAsync(departmentId, timeOffPolicyId, cancellationToken);
				return await _policies.DeleteForDepartmentAsync(departmentId, timeOffPolicyId, cancellationToken);
			}, cancellationToken);
			if (deleted)
				Audit(departmentId, userId, AuditLogTypes.TimeOffPolicyChanged, JsonConvert.SerializeObject(policy), null);
			return deleted;
		}

		public async Task<List<TimeOffBlackout>> GetBlackoutsAsync(int departmentId) =>
			departmentId <= 0 ? new List<TimeOffBlackout>() : ((await _blackouts.GetForDepartmentAsync(departmentId)) ?? new List<TimeOffBlackout>()).Where(b => b.DepartmentId == departmentId).ToList();

		public async Task<TimeOffBlackout> SaveBlackoutAsync(TimeOffBlackout blackout, string userId, CancellationToken cancellationToken = default)
		{
			if (blackout == null || blackout.DepartmentId <= 0 || blackout.EndDate.Date < blackout.StartDate.Date || (blackout.EndDate.Date - blackout.StartDate.Date).TotalDays > TimeOffRules.MaxRequestDaysCap)
				return null;
			if (!(await GetPoliciesAsync(blackout.DepartmentId)).Any(p => p.TimeOffPolicyId == blackout.TimeOffPolicyId))
				return null;

			TimeOffBlackout existing = null;
			if (blackout.TimeOffBlackoutId > 0)
			{
				existing = (await GetBlackoutsAsync(blackout.DepartmentId)).FirstOrDefault(b => b.TimeOffBlackoutId == blackout.TimeOffBlackoutId);
				if (existing == null)
					return null;
			}

			var before = existing == null ? null : JsonConvert.SerializeObject(existing);
			var row = existing ?? new TimeOffBlackout { DepartmentId = blackout.DepartmentId, CreatedOn = DateTime.UtcNow, CreatedByUserId = userId };
			row.TimeOffPolicyId = blackout.TimeOffPolicyId;
			row.StartDate = DateTime.SpecifyKind(blackout.StartDate.Date, DateTimeKind.Unspecified);
			row.EndDate = DateTime.SpecifyKind(blackout.EndDate.Date, DateTimeKind.Unspecified);
			row.Label = Trim(blackout.Label, 200);
			var saved = await _blackouts.SaveOrUpdateAsync(row, cancellationToken);
			Audit(blackout.DepartmentId, userId, AuditLogTypes.TimeOffPolicyChanged, before, JsonConvert.SerializeObject(saved));
			return saved;
		}

		public async Task<bool> DeleteBlackoutAsync(int departmentId, int timeOffBlackoutId, string userId, CancellationToken cancellationToken = default)
		{
			var blackout = (await GetBlackoutsAsync(departmentId)).FirstOrDefault(b => b.TimeOffBlackoutId == timeOffBlackoutId);
			if (blackout == null)
				return false;
			var deleted = await _blackouts.DeleteForDepartmentAsync(departmentId, timeOffBlackoutId, cancellationToken);
			if (deleted)
				Audit(departmentId, userId, AuditLogTypes.TimeOffPolicyChanged, JsonConvert.SerializeObject(blackout), null);
			return deleted;
		}

		#endregion Policies

		#region Who

		public async Task<TimeOffActor> GetActorAsync(int departmentId, string userId)
		{
			var context = await LoadContextAsync(departmentId);
			return await context.ActorAsync(userId);
		}

		public async Task<bool> CanApproveAnyAsync(int departmentId, string userId)
		{
			if (!await IsEnabledAsync(departmentId))
				return false;
			var actor = await GetActorAsync(departmentId, userId);
			if (actor.IsDepartmentAdmin || actor.HoldsApproveTimeOff)
				return true;
			var context = await LoadContextAsync(departmentId);
			// A group admin of a group whose policy lets group admins approve, or a member of any policy's approver role.
			if (actor.AdminOfGroupIds.Any(g => context.PolicyForGroup(g).GroupAdminsApprove))
				return true;
			return context.Policies.Any(p => p.GetApproverRoleIds().Any(actor.RoleIds.Contains));
		}

		/// <summary>Everything a department-wide decision reads once per call.</summary>
		internal sealed class TimeOffContext
		{
			private readonly TimeOffService _service;
			private readonly Dictionary<string, TimeOffActor> _actors = new Dictionary<string, TimeOffActor>(StringComparer.OrdinalIgnoreCase);
			private Permission _approvePermission;
			private bool _permissionLoaded;

			public TimeOffContext(TimeOffService service) => _service = service;

			public int DepartmentId { get; set; }
			public Department Department { get; set; }
			public List<TimeOffPolicy> Policies { get; set; } = new List<TimeOffPolicy>();
			public Dictionary<string, int> GroupOfUser { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			public List<DepartmentGroupMember> GroupAdmins { get; set; } = new List<DepartmentGroupMember>();

			public int? GroupOf(string userId) => !string.IsNullOrWhiteSpace(userId) && GroupOfUser.TryGetValue(userId, out var g) && g > 0 ? g : (int?)null;

			public TimeOffPolicy PolicyForGroup(int? groupId) =>
				(groupId.HasValue ? Policies.FirstOrDefault(p => p.DepartmentGroupId == groupId) : null)
				?? Policies.FirstOrDefault(p => !p.DepartmentGroupId.HasValue)
				?? TimeOffPolicy.BuiltIn(DepartmentId);

			public TimeOffPolicy PolicyFor(string userId) => PolicyForGroup(GroupOf(userId));

			public async Task<Permission> ApprovePermissionAsync()
			{
				if (!_permissionLoaded)
				{
					_approvePermission = await _service._permissions.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.ApproveTimeOff);
					_permissionLoaded = true;
				}
				return _approvePermission;
			}

			public async Task<TimeOffActor> ActorAsync(string userId)
			{
				if (string.IsNullOrWhiteSpace(userId))
					return new TimeOffActor();
				if (_actors.TryGetValue(userId, out var cached))
					return cached;

				var actor = new TimeOffActor { UserId = userId };
				_actors[userId] = actor;
				var member = await _service._departments.GetDepartmentMemberAsync(userId, DepartmentId, false);
				if (!DepartmentMemberStateHelper.IsActiveMember(member, DepartmentId))
					return actor;

				actor.IsDepartmentAdmin = member.IsAdmin == true || Department?.IsUserAnAdmin(userId) == true;
				actor.GroupId = GroupOf(userId);
				foreach (var admin in GroupAdmins.Where(a => Same(a.UserId, userId)))
					actor.AdminOfGroupIds.Add(admin.DepartmentGroupId);
				var roles = await _service._roles.GetRolesForUserAsync(userId, DepartmentId) ?? new List<PersonnelRole>();
				foreach (var role in roles.Where(r => r != null && r.DepartmentId == DepartmentId))
					actor.RoleIds.Add(role.PersonnelRoleId);

				var permission = await ApprovePermissionAsync();
				// The Security screen's descriptor (TimeOffPermissionCatalog): no row means department admins; action 4 (group admins and roles)
				// is offered there, so the full ladder applies rather than PermissionRights.Holds.
				actor.HoldsApproveTimeOff = RecordPermissionEvaluation.IsSatisfied(
					permission?.Action ?? (int)TimeOffPermissionCatalog.Get(PermissionTypes.ApproveTimeOff).NoRowDefault, permission?.Data,
					actor.IsDepartmentAdmin, actor.AdminOfGroupIds.Count > 0, roles);
				actor.ApproveTimeOffLockedToGroup = permission?.LockToGroup ?? false;
				return actor;
			}
		}

		internal async Task<TimeOffContext> LoadContextAsync(int departmentId)
		{
			var context = new TimeOffContext(this) { DepartmentId = departmentId };
			if (departmentId <= 0)
				return context;
			context.Department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			context.Policies = await GetPoliciesAsync(departmentId);
			context.GroupOfUser = new Dictionary<string, int>(await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>(), StringComparer.OrdinalIgnoreCase);
			context.GroupAdmins = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
				.Where(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true).ToList();
			return context;
		}

		#endregion Who

		#region Helpers

		internal static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		internal static string Trim(string value, int max)
		{
			var v = value?.Trim();
			if (string.IsNullOrEmpty(v))
				return null;
			return v.Length > max ? v.Substring(0, max) : v;
		}

		private static int? Positive(int? value) => value.HasValue && value.Value > 0 ? value : null;

		/// <summary>PostgreSQL 23505 or SQL Server 2601/2627 (also when wrapped).</summary>
		private static bool IsUniqueViolation(Exception ex)
		{
			for (var e = ex; e != null; e = e.InnerException)
			{
				if (e is Npgsql.PostgresException postgres && postgres.SqlState == "23505")
					return true;
				if (e is Microsoft.Data.SqlClient.SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
					return true;
			}
			return false;
		}

		private static string NormalizeColor(string color)
		{
			var c = color?.Trim();
			if (string.IsNullOrEmpty(c))
				return null;
			if (!c.StartsWith("#"))
				c = "#" + c;
			return c.Length == 7 && c.Skip(1).All(Uri.IsHexDigit) ? c.ToLowerInvariant() : null;
		}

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
