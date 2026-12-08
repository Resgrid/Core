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
using Resgrid.Model.Services;
using Resgrid.Model.ShiftSharing;

namespace Resgrid.Services
{
	/// <inheritdoc />
	public class RosterShareService : IRosterShareService
	{
		public const int MaxNameLength = 100;
		public const int MaxExpiryDays = 365;

		/// <summary>A member's own calendar looks this far ahead and back (the member feed has no scope of its own to choose).</summary>
		public const int MemberCalendarDaysAhead = RosterShareScope.MaxDaysAhead;
		public const int MemberCalendarDaysBack = 14;

		private readonly IRosterShareTokensRepository _tokens;
		private readonly IRosterShareViewsRepository _views;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentSettingsService _settings;
		private readonly IFeatureToggleService _flags;
		private readonly IEventAggregator _events;

		public RosterShareService(IRosterShareTokensRepository tokens, IRosterShareViewsRepository views, IDepartmentsService departments,
			IDepartmentGroupsService groups, IPersonnelRolesService roles, IPermissionsService permissions, IDepartmentSettingsService settings,
			IFeatureToggleService flags, IEventAggregator events)
		{
			_tokens = tokens;
			_views = views;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_settings = settings;
			_flags = flags;
			_events = events;
		}

		#region Access

		public async Task<RosterShareAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new RosterShareAccess();
			if (departmentId <= 0 || String.IsNullOrWhiteSpace(userId))
				return access;

			access.Enabled = await ShiftsEnabledAsync(departmentId);
			if (!access.Enabled)
				return access;
			access.WorkspaceEnabled = await WorkspaceEnabledAsync(departmentId);

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return access;

			access.IsMember = true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			access.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;
			if (access.IsDepartmentAdmin)
			{
				access.CanShare = true;
				return access;
			}

			var groupOfUser = await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>();
			foreach (var pair in groupOfUser)
				if (Same(pair.Key, userId) && pair.Value > 0)
					access.GroupIds.Add(pair.Value);
			var adminOf = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
				.Where(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId))
				.Select(a => a.DepartmentGroupId).Distinct().ToList();
			foreach (var group in adminOf)
				access.GroupIds.Add(group);

			var roles = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ShareShiftRosters);
			var descriptor = ShiftSharingPermissionCatalog.Get(PermissionTypes.ShareShiftRosters);
			access.CanShare = RecordPermissionEvaluation.IsSatisfied(permission?.Action ?? (int)descriptor.NoRowDefault, permission?.Data, false, adminOf.Count > 0, roles);
			access.LockedToGroup = permission?.LockToGroup ?? descriptor.NoRowLockToGroup;
			return access;
		}

		private async Task<bool> ShiftsEnabledAsync(int departmentId)
		{
			try
			{
				var modules = await _settings.GetDepartmentModuleSettingsAsync(departmentId);
				return modules == null || !modules.ShiftsDisabled;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Roster sharing: the department's module settings could not be read; sharing stays off.");
				return false;
			}
		}

		private async Task<bool> WorkspaceEnabledAsync(int departmentId)
		{
			try
			{
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Roster sharing: the Shifts.Workspace flag could not be read; links and displays stay off.");
				return false;
			}
		}

		#endregion Access

		#region Reads

		public async Task<List<RosterShareToken>> GetTokensAsync(int departmentId, RosterShareKinds kind) =>
			departmentId <= 0 ? new List<RosterShareToken>() : await _tokens.GetForDepartmentAsync(departmentId, (int)kind) ?? new List<RosterShareToken>();

		public async Task<RosterShareToken> GetMemberCalendarAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || String.IsNullOrWhiteSpace(userId))
				return null;
			var now = DateTime.UtcNow;
			return (await _tokens.GetForUserAsync(departmentId, userId, (int)RosterShareKinds.MemberCalendar) ?? new List<RosterShareToken>())
				.FirstOrDefault(t => t.IsActiveAt(now));
		}

		public async Task<Dictionary<int, int>> GetViewCountsAsync(int departmentId, int days)
		{
			var counts = new Dictionary<int, int>();
			if (departmentId <= 0)
				return counts;

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var today = LocalDay(DateTime.UtcNow, department);
			var rows = await _views.GetForDepartmentAsync(departmentId, today.AddDays(-Math.Max(0, days - 1))) ?? new List<Model.ShiftWorkspace.RosterShareView>();
			foreach (var row in rows.Where(r => r.DepartmentId == departmentId))
				counts[row.RosterShareTokenId] = (counts.TryGetValue(row.RosterShareTokenId, out var count) ? count : 0) + row.Views;
			return counts;
		}

		#endregion Reads

		#region Changes

		public async Task<RosterShareOutcome> IssueAsync(RosterShareRequest request, string userId, CancellationToken cancellationToken = default)
		{
			if (request == null || request.DepartmentId <= 0 || String.IsNullOrWhiteSpace(userId))
				return RosterShareOutcome.Fail(RosterShareErrors.NotAllowed);
			if (!Enum.IsDefined(typeof(RosterShareKinds), request.Kind))
				return RosterShareOutcome.Fail(RosterShareErrors.InvalidKind);

			var access = await GetAccessAsync(request.DepartmentId, userId);
			if (!access.Enabled)
				return RosterShareOutcome.Fail(RosterShareErrors.Disabled);
			if (!access.IsMember)
				return RosterShareOutcome.Fail(RosterShareErrors.NotMember);

			var now = DateTime.UtcNow;
			var token = new RosterShareToken
			{
				DepartmentId = request.DepartmentId,
				Kind = (int)request.Kind,
				CreatedByUserId = userId,
				CreatedOnUtc = now
			};

			if (request.Kind == RosterShareKinds.MemberCalendar)
			{
				token.UserId = userId;
				token.Name = null;
				token.ScopeJson = new RosterShareScope
				{
					DaysAhead = MemberCalendarDaysAhead, DaysBack = MemberCalendarDaysBack, IncludeNames = true, IncludeStatic = true
				}.ToJson();
				token.ExpiresOnUtc = null;

				// One active calendar per member: issuing again replaces the old one.
				foreach (var old in (await _tokens.GetForUserAsync(request.DepartmentId, userId, (int)RosterShareKinds.MemberCalendar) ?? new List<RosterShareToken>())
					         .Where(t => !t.RevokedOnUtc.HasValue))
					await RevokeRowAsync(old, userId, now, "Replaced", cancellationToken);
			}
			else
			{
				if ((request.Kind == RosterShareKinds.RosterLink || request.Kind == RosterShareKinds.StationDisplay) && !access.WorkspaceEnabled)
					return RosterShareOutcome.Fail(RosterShareErrors.Disabled);
				if (!access.CanShareAny)
					return RosterShareOutcome.Fail(RosterShareErrors.NotAllowed);

				var name = (request.Name ?? String.Empty).Trim();
				if (name.Length == 0 || name.Length > MaxNameLength)
					return RosterShareOutcome.Fail(RosterShareErrors.InvalidName);

				var scope = (request.Scope ?? new RosterShareScope()).Normalized();
				var departmentGroups = (await _groups.GetAllGroupsForDepartmentAsync(request.DepartmentId) ?? new List<DepartmentGroup>())
					.Where(g => g != null && g.DepartmentId == request.DepartmentId).Select(g => g.DepartmentGroupId).ToHashSet();

				if (request.Kind == RosterShareKinds.StationDisplay)
				{
					if (!scope.StationGroupId.HasValue || !departmentGroups.Contains(scope.StationGroupId.Value))
						return RosterShareOutcome.Fail(RosterShareErrors.InvalidStation);
					scope.GroupIds = new List<int> { scope.StationGroupId.Value };
					scope.ShiftIds = new List<int>();
					scope.ShowMap = false;
				}
				else
				{
					scope.StationGroupId = null;
					if (request.Kind == RosterShareKinds.DepartmentCalendar)
						scope.ShowMap = false;
				}

				if (scope.GroupIds.Any(id => !departmentGroups.Contains(id)))
					return RosterShareOutcome.Fail(RosterShareErrors.InvalidScope);
				if (!access.CanShareGroups(scope.GroupIds))
					return RosterShareOutcome.Fail(RosterShareErrors.GroupNotAllowed);

				if (request.Kind == RosterShareKinds.RosterLink)
				{
					if (request.ExpiresInDays.HasValue && (request.ExpiresInDays.Value < 1 || request.ExpiresInDays.Value > MaxExpiryDays))
						return RosterShareOutcome.Fail(RosterShareErrors.InvalidExpiry);
					token.ExpiresOnUtc = request.ExpiresInDays.HasValue ? now.AddDays(request.ExpiresInDays.Value) : RosterShareTokens.DefaultExpiry(request.Kind, now);
				}
				else
				{
					token.ExpiresOnUtc = RosterShareTokens.DefaultExpiry(request.Kind, now);
				}

				token.Name = name;
				token.ScopeJson = scope.ToJson();
			}

			var plain = RosterShareTokens.NewToken();
			token.TokenHash = RosterShareTokens.Hash(plain);
			token.TokenPrefix = RosterShareTokens.PrefixOf(plain);
			var saved = await _tokens.InsertAsync(token, cancellationToken) ?? token;

			Audit(saved, userId, "Created", null, Snapshot(saved, "Created"));
			return RosterShareOutcome.Ok(saved, plain);
		}

		public async Task<RosterShareOutcome> RotateAsync(int departmentId, int rosterShareTokenId, string userId, CancellationToken cancellationToken = default)
		{
			var (token, error) = await ManagedTokenAsync(departmentId, rosterShareTokenId, userId);
			if (error != RosterShareErrors.None)
				return RosterShareOutcome.Fail(error);

			var now = DateTime.UtcNow;
			if (!token.IsActiveAt(now))
				return RosterShareOutcome.Fail(RosterShareErrors.NotFound);

			var before = Snapshot(token, "Rotated");
			var plain = RosterShareTokens.NewToken();
			token.TokenHash = RosterShareTokens.Hash(plain);
			token.TokenPrefix = RosterShareTokens.PrefixOf(plain);
			token.LastUsedOnUtc = null;
			var saved = await _tokens.UpdateAsync(token, cancellationToken) ?? token;

			Audit(saved, userId, "Rotated", before, Snapshot(saved, "Rotated"));
			return RosterShareOutcome.Ok(saved, plain);
		}

		public async Task<RosterShareOutcome> RevokeAsync(int departmentId, int rosterShareTokenId, string userId, CancellationToken cancellationToken = default)
		{
			var (token, error) = await ManagedTokenAsync(departmentId, rosterShareTokenId, userId);
			if (error != RosterShareErrors.None)
				return RosterShareOutcome.Fail(error);
			if (token.RevokedOnUtc.HasValue)
				return RosterShareOutcome.Ok(token);

			await RevokeRowAsync(token, userId, DateTime.UtcNow, "Revoked", cancellationToken);
			return RosterShareOutcome.Ok(token);
		}

		public async Task<int> RevokeForMemberAsync(int departmentId, string userId, string actorUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || String.IsNullOrWhiteSpace(userId))
				return 0;

			var now = DateTime.UtcNow;
			var revoked = 0;
			foreach (var token in (await _tokens.GetForUserAsync(departmentId, userId, (int)RosterShareKinds.MemberCalendar) ?? new List<RosterShareToken>())
				         .Where(t => !t.RevokedOnUtc.HasValue))
			{
				await RevokeRowAsync(token, actorUserId ?? userId, now, "MemberRemoved", cancellationToken);
				revoked++;
			}

			return revoked;
		}

		/// <summary>The token, when the caller may rotate or revoke it: the owner for a member calendar, a sharer with its groups otherwise.</summary>
		private async Task<(RosterShareToken Token, RosterShareErrors Error)> ManagedTokenAsync(int departmentId, int rosterShareTokenId, string userId)
		{
			if (departmentId <= 0 || rosterShareTokenId <= 0 || String.IsNullOrWhiteSpace(userId))
				return (null, RosterShareErrors.NotFound);

			var token = await _tokens.GetByIdForDepartmentAsync(departmentId, rosterShareTokenId);
			if (token == null || token.DepartmentId != departmentId)
				return (null, RosterShareErrors.NotFound);

			var access = await GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return (null, RosterShareErrors.Disabled);
			if (!access.IsMember)
				return (null, RosterShareErrors.NotMember);

			if (token.Kind == (int)RosterShareKinds.MemberCalendar)
				return Same(token.UserId, userId) ? (token, RosterShareErrors.None) : (null, RosterShareErrors.NotFound);

			return access.CanManage(token) ? (token, RosterShareErrors.None) : (null, RosterShareErrors.NotAllowed);
		}

		private async Task RevokeRowAsync(RosterShareToken token, string userId, DateTime nowUtc, string action, CancellationToken cancellationToken)
		{
			var before = Snapshot(token, action);
			token.RevokedOnUtc = nowUtc;
			token.RevokedByUserId = userId;
			await _tokens.UpdateAsync(token, cancellationToken);
			Audit(token, userId, action, before, Snapshot(token, action));
		}

		#endregion Changes

		#region Anonymous

		public async Task<RosterShareResolution> ResolveAsync(string token, RosterShareKinds kind, CancellationToken cancellationToken = default)
		{
			if (!RosterShareUrls.IsTokenShape(token))
				return null;

			try
			{
				var row = await _tokens.GetByHashAsync(RosterShareTokens.Hash(token));
				var now = DateTime.UtcNow;
				if (!RosterShareTokens.Opens(row, kind, now))
					return null;

				var department = await _departments.GetDepartmentByIdAsync(row.DepartmentId, false);
				if (department == null || department.DepartmentId != row.DepartmentId)
					return null;
				if (!await ShiftsEnabledAsync(row.DepartmentId))
					return null;
				if ((kind == RosterShareKinds.RosterLink || kind == RosterShareKinds.StationDisplay) && !await WorkspaceEnabledAsync(row.DepartmentId))
					return null;

				if (kind == RosterShareKinds.MemberCalendar)
				{
					// A member who left keeps no feed, even if the removal's revoke did not run (defence in depth).
					var member = await _departments.GetDepartmentMemberAsync(row.UserId, row.DepartmentId, false);
					if (!DepartmentMemberStateHelper.IsCurrentMember(member, row.DepartmentId))
						return null;
				}

				try
				{
					await _tokens.TouchAsync(row.RosterShareTokenId, now, cancellationToken);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Roster sharing: the use of token {row.RosterShareTokenId} could not be counted.");
				}

				return new RosterShareResolution { Token = row, Department = department, Scope = row.Scope };
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Roster sharing: a share token could not be resolved.");
				return null;
			}
		}

		public async Task RecordViewAsync(RosterShareToken token, Department department, CancellationToken cancellationToken = default)
		{
			if (token == null || token.RosterShareTokenId <= 0)
				return;
			try
			{
				await _views.IncrementAsync(token.RosterShareTokenId, token.DepartmentId, LocalDay(DateTime.UtcNow, department), cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Roster sharing: a view of token {token.RosterShareTokenId} could not be counted.");
			}
		}

		#endregion Anonymous

		#region Helpers

		private static DateTime LocalDay(DateTime utc, Department department) =>
			department == null ? utc.Date : DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department).Date;

		private static bool Same(string a, string b) => String.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

		/// <summary>The audit type of a change to a token of this kind (§12.3): calendar feeds, links (created/rotated vs revoked), displays.</summary>
		public static AuditLogTypes AuditTypeFor(RosterShareKinds kind, string action)
		{
			switch (kind)
			{
				case RosterShareKinds.MemberCalendar:
				case RosterShareKinds.DepartmentCalendar:
					return AuditLogTypes.ShiftCalendarFeedTokenChanged;
				case RosterShareKinds.StationDisplay:
					return AuditLogTypes.StationDisplayChanged;
				default:
					return action == "Created" || action == "Rotated" ? AuditLogTypes.RosterShareLinkCreated : AuditLogTypes.RosterShareLinkRevoked;
			}
		}

		/// <summary>What an audit row keeps of a token: ids, kind, name, scope and dates. Never the token, its hash or its prefix.</summary>
		public static string Snapshot(RosterShareToken token, string action) =>
			token == null
				? null
				: JsonConvert.SerializeObject(new
				{
					token.RosterShareTokenId,
					Kind = ((RosterShareKinds)token.Kind).ToString(),
					Action = action,
					token.Name,
					token.UserId,
					Scope = token.Scope,
					token.ExpiresOnUtc,
					token.RevokedOnUtc
				});

		private void Audit(RosterShareToken token, string userId, string action, string before, string after)
		{
			try
			{
				_events?.SendMessage(new AuditEvent
				{
					DepartmentId = token.DepartmentId,
					UserId = userId,
					Type = AuditTypeFor((RosterShareKinds)token.Kind, action),
					Before = before,
					After = after,
					Successful = true
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Roster sharing: the audit of token {token.RosterShareTokenId} could not be queued.");
			}
		}

		#endregion Helpers
	}
}
