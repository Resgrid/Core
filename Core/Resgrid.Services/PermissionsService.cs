using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class PermissionsService : IPermissionsService
	{
		private readonly IUsersService _usersService;
		private readonly IPermissionsRepository _permissionsRepository;
		private readonly IDepartmentGroupsService _departmentGroupsService;

		// The chat realtime refresh after a dispatch-login permission change. Chat permissions depend on this service,
		// so they come in lazily (a direct dependency would close a DI cycle) and resolve from this service's own
		// lifetime scope; the service locator they replace resolved from the root scope. Left null outside the
		// container, where the refresh is skipped.
		private readonly Lazy<IChatChannelRepository> _chatChannelRepository;
		private readonly Lazy<IChatPermissionService> _chatPermissionService;
		private readonly IEventAggregator _eventAggregator;

		public PermissionsService(IPermissionsRepository permissionsRepository, IUsersService usersService, IDepartmentGroupsService departmentGroupsService,
			Lazy<IChatChannelRepository> chatChannelRepository = null, Lazy<IChatPermissionService> chatPermissionService = null, IEventAggregator eventAggregator = null)
		{
			_permissionsRepository = permissionsRepository;
			_usersService = usersService;
			_departmentGroupsService = departmentGroupsService;
			_chatChannelRepository = chatChannelRepository;
			_chatPermissionService = chatPermissionService;
			_eventAggregator = eventAggregator;
		}

		public async Task<List<Permission>> GetAllPermissionsForDepartmentAsync(int departmentId)
		{
			var items = await _permissionsRepository.GetAllByDepartmentIdAsync(departmentId);

			if (items != null && items.Any())
				return items.ToList();

			return new List<Permission>();
		}

		public async Task<Permission> GetPermissionByDepartmentTypeAsync(int departmentId, PermissionTypes type)
		{
			return await _permissionsRepository.GetPermissionByDepartmentTypeAsync(departmentId, (int)type);
		}

		public async Task<Permission> SetPermissionForDepartmentAsync(int departmentId, string userId,
			PermissionTypes type, PermissionActions action,
			string data, bool lockToGroup, CancellationToken cancellationToken = default(CancellationToken))
		{
			var permission = await GetPermissionByDepartmentTypeAsync(departmentId, type) ?? new Permission();

			permission.DepartmentId = departmentId;
			permission.PermissionType = (int)type;
			permission.Action = (int)action;
			permission.Data = data;
			permission.LockToGroup = lockToGroup;
			permission.UpdatedBy = userId;
			permission.UpdatedOn = DateTime.UtcNow;

			var saved = await _permissionsRepository.SaveOrUpdateAsync(permission, cancellationToken);

			if (saved != null && type == PermissionTypes.DispatchAppLogin)
				await RotateDispatchChatAccessAsync(departmentId);

			return saved;
		}

		public Task<Permission> SetPermissionActionAsync(int departmentId, string userId, PermissionTypes type, PermissionActions action, string dataIfNew, bool? lockToGroup,
			bool lockIfNew, CancellationToken cancellationToken = default(CancellationToken))
		{
			// The action and the roles have separate controls and endpoints; a whole-row save from either would put back the value of the
			// other it read before a concurrent save of that control committed. An existing row changes only its own column here (and the
			// group lock only when the request sets it).
			return ScopedSaveAsync(departmentId, type,
				() => _permissionsRepository.UpdatePermissionActionAsync(departmentId, (int)type, (int)action, lockToGroup, userId, DateTime.UtcNow),
				() => NewPermission(departmentId, userId, type, action, dataIfNew, lockToGroup ?? lockIfNew), cancellationToken);
		}

		public Task<Permission> SetPermissionRolesAsync(int departmentId, string userId, PermissionTypes type, PermissionActions actionIfNew, string data, bool? lockToGroup,
			bool lockIfNew, CancellationToken cancellationToken = default(CancellationToken))
		{
			return ScopedSaveAsync(departmentId, type,
				() => _permissionsRepository.UpdatePermissionDataAsync(departmentId, (int)type, data, lockToGroup, userId, DateTime.UtcNow),
				() => NewPermission(departmentId, userId, type, actionIfNew, data, lockToGroup ?? lockIfNew), cancellationToken);
		}

		/// <summary>
		/// A column-scoped save: the scoped update of an existing row, or a new row when the department has none yet. A first save that
		/// finds the row inserted by a concurrent first save (between its scoped update and its read) changes only its own column too,
		/// rather than writing the whole row with this request's defaults for the other control. The new-row path inserts without reading
		/// again: a read there could find a row a concurrent first save inserted a moment later and overwrite that row's other column
		/// with this request's default. Two first saves that both still find no row can each insert one (no unique key on department and
		/// type yet); later scoped updates then match both rows, so they stay alike.
		/// </summary>
		private async Task<Permission> ScopedSaveAsync(int departmentId, PermissionTypes type, Func<Task<int>> scopedUpdate, Func<Permission> newRow,
			CancellationToken cancellationToken)
		{
			if (await scopedUpdate() > 0 || await GetPermissionByDepartmentTypeAsync(departmentId, type) != null && await scopedUpdate() > 0)
				return await ScopedSavedAsync(departmentId, type);

			var saved = await _permissionsRepository.SaveOrUpdateAsync(newRow(), cancellationToken);

			if (saved != null && type == PermissionTypes.DispatchAppLogin)
				await RotateDispatchChatAccessAsync(departmentId);

			return saved;
		}

		/// <summary>A permission row for a department that has none of this type yet (PermissionId 0, so the save inserts it).</summary>
		private static Permission NewPermission(int departmentId, string userId, PermissionTypes type, PermissionActions action, string data, bool lockToGroup) => new Permission
		{
			DepartmentId = departmentId,
			PermissionType = (int)type,
			Action = (int)action,
			Data = data,
			LockToGroup = lockToGroup,
			UpdatedBy = userId,
			UpdatedOn = DateTime.UtcNow
		};

		/// <summary>The row as stored after a column-scoped update (both columns current), with the same side effect a whole-row save has.</summary>
		private async Task<Permission> ScopedSavedAsync(int departmentId, PermissionTypes type)
		{
			// The scoped update has committed: refresh dispatch chat access first, so a failed reload of the row cannot leave the chat
			// authorization caches stale (the refresh does not use the reloaded row).
			if (type == PermissionTypes.DispatchAppLogin)
				await RotateDispatchChatAccessAsync(departmentId);

			return await GetPermissionByDepartmentTypeAsync(departmentId, type);
		}

		private async Task RotateDispatchChatAccessAsync(int departmentId)
		{
			if (departmentId <= 0 || _chatChannelRepository == null || _chatPermissionService == null || _eventAggregator == null)
				return;

			try
			{
				var channelRepository = _chatChannelRepository.Value;
				var permissionService = _chatPermissionService.Value;
				var channels = await channelRepository.GetAllByDepartmentIdAsync(departmentId, true);

				if (channels != null)
				{
					foreach (var channel in channels.Where(c => c != null && IsDispatchVisibleChannel((ChatChannelType)c.ChannelType)))
						await permissionService.InvalidateChannelCacheAsync(channel.ChatChannelId);
				}

				_eventAggregator.SendMessage<ChatEventRaised>(new ChatEventRaised
				{
					DepartmentId = departmentId,
					Kind = ChatEventKinds.ChannelUpdated,
					PayloadJson = Newtonsoft.Json.JsonConvert.SerializeObject(new { DepartmentId = departmentId, AuthorizationChanged = true })
				});
			}
			catch (Exception ex)
			{
				// The permission write is authoritative and must not be rolled back by a realtime refresh
				// failure. REST authorization already evaluates the new row live; log and let clients
				// reconnect if eventing/cache infrastructure is unavailable.
				Logging.LogException(ex);
			}
		}

		private static bool IsDispatchVisibleChannel(ChatChannelType channelType)
		{
			return channelType == ChatChannelType.DepartmentDefault || channelType == ChatChannelType.GroupDefault ||
				channelType == ChatChannelType.Incident || channelType == ChatChannelType.IncidentLane ||
				channelType == ChatChannelType.IncidentCommand || channelType == ChatChannelType.IncidentLeads ||
				channelType == ChatChannelType.IncidentDispatch || channelType == ChatChannelType.UnitDispatch;
		}

		public bool IsUserAllowed(Permission permission, bool isUserDepartmentAdmin, bool isUserGroupAdmin,
			List<PersonnelRole> roles)
		{
			if (permission == null)
				return true;

			if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isUserDepartmentAdmin)
			{
				return true;
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins &&
			         (isUserDepartmentAdmin || isUserGroupAdmin))
			{
				return true;
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles &&
			         isUserDepartmentAdmin)
			{
				return true;
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles &&
			         !isUserDepartmentAdmin)
			{
				if (!String.IsNullOrWhiteSpace(permission.Data))
				{
					var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
					var role = from r in roles
						where roleIds.Contains(r.PersonnelRoleId)
						select r;

					if (role.Any())
					{
						return true;
					}
				}
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
			{
				if (isUserDepartmentAdmin || isUserGroupAdmin || HasSelectedRole(permission.Data, roles))
					return true;
			}
			else if (permission.Action == (int)PermissionActions.Everyone)
			{
				return true;
			}

			return false;
		}

		public bool IsUserAllowed(Permission permission, int departmentId, int? sourceGroupId, int? userGroupId,
			bool isUserDepartmentAdmin, bool isUserGroupAdmin, List<PersonnelRole> roles)
		{
			if (permission == null)
				return true;

			if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isUserDepartmentAdmin)
			{
				return true;
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && isUserDepartmentAdmin)
			{
				return true;
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles &&
			         isUserDepartmentAdmin)
			{
				return true;
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles && isUserDepartmentAdmin)
			{
				return true;
			}
			else if (permission.Action == (int)PermissionActions.Everyone && (!permission.LockToGroup || isUserDepartmentAdmin))
			{
				return true;
			}

			if (permission.LockToGroup)
			{
				if (permission.Action == (int)PermissionActions.Everyone)
				{
					// Everyone in the source's group. Callers pass a source group the user's group cannot match (-1) when the
					// user's group is not on the call, and a user in no group shares a group with nobody.
					if (sourceGroupId.HasValue && sourceGroupId == userGroupId)
						return true;
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
				{
					if (sourceGroupId == userGroupId && (isUserGroupAdmin || HasSelectedRole(permission.Data, roles)))
						return true;
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && isUserGroupAdmin)
				{
					if (sourceGroupId == userGroupId)
					{
						return true;
					}
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles)
				{
					if (sourceGroupId == userGroupId)
					{
						if (!String.IsNullOrWhiteSpace(permission.Data))
						{
							var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
							var role = from r in roles
								where roleIds.Contains(r.PersonnelRoleId)
								select r;

							if (role.Any())
							{
								return true;
							}
						}
					}
				}
			}
			else
			{
				if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
				{
					if (isUserGroupAdmin || HasSelectedRole(permission.Data, roles))
						return true;
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && isUserGroupAdmin)
				{
					return true;
				}
				else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles)
				{
					if (!String.IsNullOrWhiteSpace(permission.Data))
					{
						var roleIds = permission.Data.Split(char.Parse(",")).Select(int.Parse);
						var role = from r in roles
							where roleIds.Contains(r.PersonnelRoleId)
							select r;

						if (role.Any())
						{
							return true;
						}
					}
				}
			}

			return false;
		}

		public async Task<List<string>> GetAllowedUsersAsync(Permission permission, int departmentId,
			int? sourceGroupId, bool isUserDepartmentAdmin, bool isUserGroupAdmin, List<PersonnelRole> roles)
		{
			var allUsers =
				await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(departmentId, true, false, false);

			if (permission == null)
				return allUsers.Select(x => x.UserId).ToList();

			if (permission.Action == (int)PermissionActions.DepartmentAdminsOnly && isUserDepartmentAdmin)
			{
				return allUsers.Select(x => x.UserId).ToList();
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && isUserDepartmentAdmin)
			{
				return allUsers.Select(x => x.UserId).ToList();
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdmins && isUserGroupAdmin)
			{
				// Locked: the admin's group and every group beneath it, the same reach the visibility matrices give.
				if (permission.LockToGroup)
					return await UsersInGroupAndBelowAsync(allUsers, departmentId, sourceGroupId);

				return allUsers.Select(x => x.UserId).ToList();
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles &&
			         isUserDepartmentAdmin)
			{
				return allUsers.Select(x => x.UserId).ToList();
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles &&
			         !isUserDepartmentAdmin)
			{
				if (HasSelectedRole(permission.Data, roles))
				{
					if (permission.LockToGroup)
						return UsersInGroup(allUsers, sourceGroupId);

					return allUsers.Select(x => x.UserId).ToList();
				}
			}
			else if (permission.Action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
			{
				if (isUserDepartmentAdmin || isUserGroupAdmin || HasSelectedRole(permission.Data, roles))
				{
					if (permission.LockToGroup && !isUserDepartmentAdmin)
						return UsersInGroup(allUsers, sourceGroupId);

					return allUsers.Select(x => x.UserId).ToList();
				}
			}
			else if (permission.Action == (int)PermissionActions.Everyone)
			{
				if (permission.LockToGroup && !isUserDepartmentAdmin)
					return UsersInGroup(allUsers, sourceGroupId);

				return allUsers.Select(x => x.UserId).ToList();
			}

			return new List<string>();
		}

		/// <summary>
		/// The members of the caller's group, for a permission locked to group. A caller in no group shares a
		/// group with nobody, so gets nobody -- not every other ungrouped member.
		/// </summary>
		private static List<string> UsersInGroup(List<UserGroupRole> allUsers, int? sourceGroupId)
		{
			if (!sourceGroupId.HasValue)
				return new List<string>();

			return allUsers.Where(x => x.DepartmentGroupId == sourceGroupId).Select(x => x.UserId).ToList();
		}

		/// <summary>Members of the caller's group and of every group beneath it; nobody when the caller is in no group.</summary>
		private async Task<List<string>> UsersInGroupAndBelowAsync(List<UserGroupRole> allUsers, int departmentId, int? sourceGroupId)
		{
			if (!sourceGroupId.HasValue)
				return new List<string>();

			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentUnlimitedAsync(departmentId) ?? new List<DepartmentGroup>();
			var groupIds = DepartmentGroupHierarchy.GetSelfAndDescendantIds(groups, sourceGroupId.Value);
			groupIds.Add(sourceGroupId.Value);

			return allUsers.Where(x => x.DepartmentGroupId.HasValue && groupIds.Contains(x.DepartmentGroupId.Value)).Select(x => x.UserId).ToList();
		}

		/// <summary>Null-safe role-CSV membership check used by the DepartmentAndGroupAdminsAndSelectRoles (4) branches.</summary>
		private static bool HasSelectedRole(string roleIdCsv, List<PersonnelRole> roles)
		{
			if (String.IsNullOrWhiteSpace(roleIdCsv) || roles == null || roles.Count == 0)
				return false;

			foreach (var part in roleIdCsv.Split(','))
			{
				if (int.TryParse(part.Trim(), out var roleId) && roles.Any(r => r.PersonnelRoleId == roleId))
					return true;
			}

			return false;
		}
	}
}
