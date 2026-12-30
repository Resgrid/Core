using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Custom;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Search;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Model.Identity;
using Resgrid.Repositories.DataRepository.Queries.ActionLogs;
using System.Text;
using static Resgrid.Framework.Testing.TestData;

namespace Resgrid.Services
{
	public class DepartmentsService : IDepartmentsService
	{
		#region Private Members and Constructors
		private static string CacheKey = "Department_{0}";
		private static string PersonnelNamesCacheKey = "DepartmentPersonnelNames_{0}";
		private static string DepartmentMemberCacheKey = "DepartmentMember_{0}_{1}";
		private static string ValidateUserInfoCacheKey = "ValidateUserInfo_{0}";
		private static string DepartmentUsersCacheKey = "DepartmentUsersV2_{0}_{1}";
		private static string AllDepartmentMembersCacheKey = "AllDepartmentMembers";
		private static TimeSpan CacheLength = TimeSpan.FromDays(14);

		private readonly IDepartmentsRepository _departmentRepository;
		private readonly IDepartmentMembersRepository _departmentMembersRepository;
		private readonly IUserProfileService _userProfileRepository;
		private readonly IUsersService _usersService;
		private readonly ISubscriptionsService _subscriptionsService;
		private readonly IDepartmentCallEmailsRepository _departmentCallEmailsRepository;
		private readonly IDepartmentCallPruningRepository _departmentCallPruningRepository;
		private readonly ICacheProvider _cacheProvider;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IIdentityRepository _identityRepository;
		private readonly IDepartmentCallPruningRepository _departmentCallPruningDapperRepository;
		private readonly ILimitsService _limitsService;


		private readonly Lazy<ISearchProjectionService> _searchProjections;
		private readonly IEmailMarketingService _emailMarketingService;
		private readonly IContentAudienceChangeQueue _audienceChanges;

		public DepartmentsService(IDepartmentsRepository departmentRepository, IDepartmentMembersRepository departmentMembersRepository,
			ISubscriptionsService subscriptionsService, IDepartmentCallEmailsRepository departmentCallEmailsRepository,
			IDepartmentCallPruningRepository departmentCallPruningRepository, ICacheProvider cacheProvider, IUsersService usersService,
			IDepartmentSettingsService departmentSettingsService, IUserProfileService userProfileRepository, ILimitsService limitsService,
			IEventAggregator eventAggregator, IIdentityRepository identityRepository, IDepartmentCallPruningRepository departmentCallPruningDapperRepository, Lazy<ISearchProjectionService> searchProjections = null,
			IEmailMarketingService emailMarketingService = null, IContentAudienceChangeQueue audienceChanges = null)
		{
			_audienceChanges = audienceChanges;
			_emailMarketingService = emailMarketingService;
			_departmentRepository = departmentRepository;
			_departmentMembersRepository = departmentMembersRepository;
			_subscriptionsService = subscriptionsService;
			_departmentCallEmailsRepository = departmentCallEmailsRepository;
			_departmentCallPruningRepository = departmentCallPruningRepository;
			_cacheProvider = cacheProvider;
			_usersService = usersService;
			_departmentSettingsService = departmentSettingsService;
			_userProfileRepository = userProfileRepository;
			_eventAggregator = eventAggregator;
			_identityRepository = identityRepository;
			_departmentCallPruningDapperRepository = departmentCallPruningDapperRepository;
			_limitsService = limitsService;
			_searchProjections = searchProjections;
		}
		#endregion Private Members and Constructors

		public async Task<List<Department>> GetAllAsync()
		{
			var list = await _departmentRepository.GetAllAsync();
			return list.ToList();
		}

		public async Task<bool> DoesDepartmentExistAsync(string name)
		{
			var values = from d in await GetAllAsync()
						 where d.Name.Equals(name, StringComparison.InvariantCultureIgnoreCase)
						 select d;

			if (values.Any())
				return true;

			return false;
		}

		public async Task<Department> GetDepartmentByNameAsync(string name)
		{
			var department = await _departmentRepository.GetDepartmentWithMembersByNameAsync(name.Trim());

			if (department != null)
				return await FillAdminUsersAsync(department);

			return department;
		}

		public async Task<Department> GetDepartmentByIdAsync(int departmentId, bool bypassCache = true)
		{
			async Task<Department> getDepartment()
			{
				var department = await _departmentRepository.GetDepartmentWithMembersByIdAsync(departmentId);

				if (department == null && departmentId > 0)
				{
					// Warning, not error: the id is caller-supplied (SCIM/API requests probe with
					// arbitrary values), so a miss is a normal not-found, not a system fault.
					Logging.LogWarning($"GetDepartmentById(): Did not pull department info back for id {departmentId}");
				}

				return department;
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				var cached = await _cacheProvider.RetrieveAsync<Department>(string.Format(CacheKey, departmentId), getDepartment, CacheLength);

				// Identity check: anything that comes back as a different department is a poisoned entry, not
				// this department. Billing writes payment rows straight off this object (DepartmentId and
				// ManagingUserId), so a blank record would be persisted as real data. Drop it and re-read.
				if (cached != null && cached.DepartmentId != departmentId)
				{
					Logging.LogWarning($"GetDepartmentById(): cached entry for id {departmentId} came back as id {cached.DepartmentId}; discarding it and re-reading from the database.");
					await _cacheProvider.RemoveAsync(string.Format(CacheKey, departmentId));

					return await getDepartment();
				}

				return cached;
			}
			else
				return await getDepartment();
		}

		public async Task<Department> SaveDepartmentAsync(Department department, CancellationToken cancellationToken = default(CancellationToken))
		{
			department.Name = department.Name.Trim();
			department.UpdatedOn = DateTime.UtcNow;

			var managingUserChanged = await IsManagingUserChangingAsync(department);

			var dep = await _departmentRepository.SaveOrUpdateAsync(department, cancellationToken);
			await _cacheProvider.RemoveAsync(string.Format(CacheKey, department.DepartmentId));

			_eventAggregator.SendMessage<DepartmentSettingsUpdateEvent>(new DepartmentSettingsUpdateEvent()
			{
				DepartmentId = department.DepartmentId
			});

			if (managingUserChanged)
				await _emailMarketingService.SyncDepartmentAdministratorAsync(department, department.ManagingUserId, cancellationToken);

			return dep;
		}

		public async Task<bool> InvalidateAllDepartmentsCache(int departmentId)
		{
			await _cacheProvider.RemoveAsync(string.Format(CacheKey, departmentId));
			InvalidateDepartmentUsersInCache(departmentId);
			InvalidateDepartmentInCache(departmentId);
			InvalidatePersonnelNamesInCache(departmentId);
			InvalidateDepartmentMembers();
			_usersService.ClearCacheForDepartment(departmentId);
			await _limitsService.InvalidateDepartmentsEntityLimitsCache(departmentId);

			return true;
		}

		public void InvalidateDepartmentInCache(int departmentId)
		{
			_cacheProvider.Remove(string.Format(CacheKey, departmentId));
		}

		public void InvalidateDepartmentMemberInCache(string userId, int departmentId)
		{
			_cacheProvider.Remove(string.Format(DepartmentMemberCacheKey, userId, departmentId));
		}

		public void InvalidateDepartmentUsersInCache(int departmentId)
		{
			_cacheProvider.Remove(string.Format(DepartmentUsersCacheKey, departmentId, true));
			_cacheProvider.Remove(string.Format(DepartmentUsersCacheKey, departmentId, false));

			InvalidatePersonnelNamesInCache(departmentId);
			_usersService.ClearCacheForDepartment(departmentId);
		}

		public void InvalidateDepartmentMembers()
		{
			_cacheProvider.Remove(AllDepartmentMembersCacheKey);
		}

		public void InvalidatePersonnelNamesInCache(int departmentId)
		{
			_cacheProvider.Remove(string.Format(PersonnelNamesCacheKey, departmentId));
		}

		public void InvalidateDepartmentUserInCache(string userId, IdentityUser user = null)
		{
			if (user == null)
				user = _usersService.GetUserById(userId, false);

			if (user != null)
			{
				_cacheProvider.Remove(string.Format(ValidateUserInfoCacheKey, user.UserName));
			}
		}

		public async Task<Department> CreateDepartmentAsync(string name, string userId, string type, string affiliateCode, CancellationToken cancellationToken = default(CancellationToken))
		{
			var d = new Department();
			d.Name = name.Trim();
			d.Code = CreateCode(4);
			d.ManagingUserId = userId;
			d.ShowWelcome = true;
			d.CreatedOn = DateTime.UtcNow;
			d.UpdatedOn = DateTime.UtcNow;
			d.DepartmentType = type;
			d.AffiliateCode = affiliateCode;

			var dep = await SaveDepartmentAsync(d, cancellationToken);
			var email = await _departmentSettingsService.GetDispatchEmailForDepartmentAsync(d.DepartmentId);

			if (String.IsNullOrWhiteSpace(email))
			{
				var dispatchCode = RandomGenerator.GenerateRandomString(6, 6, false, true, false, true, true, false, null);

				while (await _departmentSettingsService.GetDepartmentIdForDispatchEmailAsync(dispatchCode) != null)
				{
					dispatchCode = RandomGenerator.GenerateRandomString(6, 6, false, true, false, true, true, false, null);
				}

				await _departmentSettingsService.SaveOrUpdateSettingAsync(d.DepartmentId, dispatchCode, DepartmentSettingTypes.InternalDispatchEmail, cancellationToken);
			}

			return d;
		}

		public async Task<Department> UpdateDepartmentAsync(Department department, CancellationToken cancellationToken = default(CancellationToken))
		{
			department.UpdatedOn = DateTime.UtcNow;

			return await SaveDepartmentAsync(department, cancellationToken);
		}

		public async Task<string> GetUserIdForDeletedUserInDepartmentAsync(int departmentId, string email)
		{
			var identity = _usersService.GetUserByEmail(email);

			if (identity == null)
				return null;

			var dm = (from x in await _departmentMembersRepository.GetAllDepartmentMembersUnlimitedIncDelAsync(departmentId)
					  where x.UserId == identity.Id
					  select x).FirstOrDefault();

			if (dm == null)
				return null;

			if (dm.IsDeleted)
				return identity.Id;

			return null;
		}

		public async Task<DepartmentMember> ReactivateUserAsync(int departmentId, string userId, string reactivatingUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var dm = await _departmentMembersRepository.GetDepartmentMemberByDepartmentIdAndUserIdAsync(departmentId, userId);
			if (dm == null)
				return null;

			var before = dm.CloneJsonToString();
			dm.IsDeleted = false;
			dm.IsHidden = false;
			dm.IsDisabled = false;
			// Removal clears admin standing, but a row removed before it did may still carry it: a returning member comes
			// back as a regular member either way, and an admin grants admin again on purpose.
			dm.IsAdmin = false;

			// The row still carries the standing it had when the member was removed. The department they are in now stays theirs.
			var others = (await _departmentMembersRepository.GetAllDepartmentMemberByUserIdAsync(userId))?
				.Where(x => x.DepartmentId != departmentId && !x.IsDeleted).ToList() ?? new List<DepartmentMember>();
			if (others.Any(x => x.IsActive))
				dm.IsActive = false;
			if (others.Any(x => x.IsDefault))
				dm.IsDefault = false;

			var saved = await _departmentMembersRepository.SaveOrUpdateAsync(dm, cancellationToken);
			await QueueMembershipChangeAsync(saved, cancellationToken);
			_eventAggregator.SendMessage<AuditEvent>(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = reactivatingUserId,
				Type = AuditLogTypes.UserReactivated,
				Before = before,
				After = saved.CloneJsonToString(),
				Successful = true,
				ServerName = Environment.MachineName
			});

			// The member row just changed its deleted/hidden/disabled flags and the department's user
			// list gained a name back -- both are cached reads that would otherwise serve the old answer.
			InvalidateDepartmentUsersInCache(departmentId);
			InvalidateDepartmentMemberInCache(userId, departmentId);
			SendMembershipVisibilityRefresh(departmentId);
			// The returning member takes a personnel seat again, so the cached plan counts are stale.
			await _limitsService.InvalidateDepartmentsEntityLimitsCache(departmentId);

			return saved;
		}

		public async Task<DepartmentMember> AddExistingUserAsync(int departmentId, string userId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var dms = await _departmentMembersRepository.GetAllDepartmentMemberByUserIdAsync(userId);
			var defaultDm = dms.FirstOrDefault(x => x.IsDefault);
			var activeDm = dms.FirstOrDefault(x => x.IsActive);
			var existingDepDm = dms.FirstOrDefault(x => x.DepartmentId == departmentId);

			if (existingDepDm != null)
				return null; // User already is in department

			DepartmentMember dm = new DepartmentMember();
			dm.DepartmentId = departmentId;
			dm.UserId = userId;

			if (defaultDm == null || defaultDm.IsDeleted)
				dm.IsDefault = true;

			if (activeDm == null || activeDm.IsDeleted)
				dm.IsActive = true;

			dm.IsAdmin = false;
			dm.IsDisabled = false;
			dm.IsHidden = false;

			await _limitsService.InvalidateDepartmentsEntityLimitsCache(departmentId);

			var saved = await _departmentMembersRepository.SaveOrUpdateAsync(dm, cancellationToken);
			await QueueMembershipChangeAsync(saved, cancellationToken);

			// A lookup for this user/department pair may already have been cached as "not a member",
			// and the department's user list does not have the new name on it yet.
			InvalidateDepartmentUsersInCache(departmentId);
			InvalidateDepartmentMemberInCache(userId, departmentId);
			SendMembershipVisibilityRefresh(departmentId);

			return saved;
		}

		/// <summary>
		/// Department membership and admin standing feed every visibility matrix (admins are always in
		/// the allow list). Without a rebuild, a user added or removed today keeps yesterday's answer.
		/// </summary>
		private void SendMembershipVisibilityRefresh(int departmentId)
		{
			if (departmentId <= 0)
				return;

			_eventAggregator.SendMessage<SecurityRefreshEvent>(new SecurityRefreshEvent() { DepartmentId = departmentId, Type = SecurityCacheTypes.WhoCanViewUnits });
			_eventAggregator.SendMessage<SecurityRefreshEvent>(new SecurityRefreshEvent() { DepartmentId = departmentId, Type = SecurityCacheTypes.WhoCanViewUnitLocations });
			_eventAggregator.SendMessage<SecurityRefreshEvent>(new SecurityRefreshEvent() { DepartmentId = departmentId, Type = SecurityCacheTypes.WhoCanViewPersonnel });
			_eventAggregator.SendMessage<SecurityRefreshEvent>(new SecurityRefreshEvent() { DepartmentId = departmentId, Type = SecurityCacheTypes.WhoCanViewPersonnelLocations });
		}

		public async Task<DepartmentMember> DeleteUserAsync(int departmentId, string userIdToDelete, string deletingUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var member = await _departmentMembersRepository.GetDepartmentMemberByDepartmentIdAndUserIdAsync(departmentId, userIdToDelete);
			var auditEvent = new AuditEvent();
			auditEvent.Before = member.CloneJsonToString();

			if (member != null)
			{
				member.IsDeleted = true;
				// A removed member is not an admin of anything: clear the standing with the removal (the UserRemoved audit
				// records it before and after) so a later reactivation cannot bring it back silently.
				member.IsAdmin = false;
				await _departmentMembersRepository.SaveOrUpdateAsync(member, cancellationToken);
				await QueueMembershipChangeAsync(member, cancellationToken);
				if (_searchProjections != null) await _searchProjections.Value.RemoveAsync(departmentId, SearchEntityTypes.Personnel, userIdToDelete, cancellationToken);

				var member2 = await _departmentMembersRepository.GetDepartmentMemberByDepartmentIdAndUserIdAsync(departmentId, userIdToDelete);

				if (member2 != null && member2.IsDeleted)
				{
					auditEvent.DepartmentId = departmentId;
					auditEvent.UserId = deletingUserId;
					auditEvent.Type = AuditLogTypes.UserRemoved;
					auditEvent.After = member2.CloneJsonToString();
					_eventAggregator.SendMessage<AuditEvent>(auditEvent);

					await InvalidateAllDepartmentsCache(departmentId);
					InvalidateDepartmentUsersInCache(departmentId);
					InvalidatePersonnelNamesInCache(departmentId);
					_usersService.ClearCacheForDepartment(departmentId);
					InvalidateDepartmentMembers();
					SendMembershipVisibilityRefresh(departmentId);

					return member2;
				}
			}

			return null;
		}

		public async Task<DepartmentMember> JoinDepartmentAsync(int departmentId, string userId, CancellationToken cancellationToken = default(CancellationToken))
		{
			Department d = await GetDepartmentByIdAsync(departmentId);

			if (d != null)
			{
				// Check to see if we are already part of this department
				var currentDepartments = await GetAllDepartmentsForUserAsync(userId);
				foreach (var department in currentDepartments)
				{
					if (department.DepartmentId == departmentId)
						return department;
				}

				// Someone who was in this department before comes back on their own row; a second row would leave the removed one
				// to be found by the member lookups.
				if (await GetDepartmentMemberAsync(userId, departmentId, true) is { IsDeleted: true })
					return await ReactivateUserAsync(departmentId, userId, userId, cancellationToken);

				var dm = new DepartmentMember();
				dm.DepartmentId = departmentId;
				dm.UserId = userId;
				dm.IsAdmin = false;
				dm.IsDisabled = false;
				dm.IsHidden = false;
				dm.IsActive = false;
				dm.IsDefault = false;

				var saved = await _departmentMembersRepository.SaveOrUpdateAsync(dm, cancellationToken);
				await QueueMembershipChangeAsync(saved, cancellationToken);
				_eventAggregator.SendMessage<DepartmentSettingsUpdateEvent>(new DepartmentSettingsUpdateEvent()
				{
					DepartmentId = d.DepartmentId
				});

				InvalidateDepartmentUsersInCache(d.DepartmentId);
				InvalidateDepartmentMemberInCache(userId, d.DepartmentId);
				SendMembershipVisibilityRefresh(d.DepartmentId);

				return saved;
			}

			return null;
		}

		public async Task<bool> SetActiveDepartmentForUserAsync(string userId, int departmentId, IdentityUser user, CancellationToken cancellationToken = default(CancellationToken))
		{
			var currentDepartments = await GetAllDepartmentsForUserAsync(userId);
			foreach (var department in currentDepartments)
			{
				if (department.DepartmentId == departmentId)
					department.IsActive = true;
				else
					department.IsActive = false;

				await _departmentMembersRepository.SaveOrUpdateAsync(department, cancellationToken);
			}

			InvalidateDepartmentMemberInCache(userId, departmentId);
			InvalidateDepartmentUserInCache(userId, user);

			return true;
		}

		public async Task<bool> SetDefaultDepartmentForUserAsync(string userId, int departmentId, IdentityUser user, CancellationToken cancellationToken = default(CancellationToken))
		{
			var currentDepartments = await GetAllDepartmentsForUserAsync(userId);
			foreach (var department in currentDepartments)
			{
				if (department.DepartmentId == departmentId)
					department.IsDefault = true;
				else
					department.IsDefault = false;

				await _departmentMembersRepository.SaveOrUpdateAsync(department, cancellationToken);
			}

			InvalidateDepartmentUserInCache(userId, user);
			return true;
		}

		public async Task<bool> IsAccountSharedOutsideDepartmentAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return true;

			if ((await GetAllDepartmentsForUserAsync(userId)).Any(membership => membership.DepartmentId != departmentId))
				return true;

			return _usersService.IsUserInRole(userId, _usersService.AdminRoleId) ||
				_usersService.IsUserInRole(userId, _usersService.AffiliateRoleId);
		}

		public async Task<bool> IsMemberOfDepartmentAsync(int departmentId, string userId)
		{
			var currentDepartments = await GetAllDepartmentsForUserAsync(userId);
			foreach (var department in currentDepartments)
			{
				if (department.DepartmentId == departmentId)
					return true;
			}

			return false;
		}

		public async Task<DepartmentMember> AddUserToDepartmentAsync(int departmentId, string userId, bool isAdmin = false, CancellationToken cancellationToken = default(CancellationToken))
		{
			var currentDm = await GetDepartmentMemberAsync(userId, departmentId, true);
			if (currentDm == null)
			{
				var dm = new DepartmentMember();
				dm.DepartmentId = departmentId;
				dm.UserId = userId;
				dm.IsAdmin = isAdmin;
				dm.IsDisabled = false;
				dm.IsHidden = false;
				dm.IsDefault = true;
				dm.IsActive = true;

				var saved = await _departmentMembersRepository.SaveOrUpdateAsync(dm, cancellationToken);
				await QueueMembershipChangeAsync(saved, cancellationToken);
				_eventAggregator.SendMessage<DepartmentSettingsUpdateEvent>(new DepartmentSettingsUpdateEvent()
				{
					DepartmentId = departmentId
				});

				InvalidateDepartmentUsersInCache(departmentId);
				SendMembershipVisibilityRefresh(departmentId);

				// Covers sign-up: the founder is added here as an admin of the department they now manage.
				if (isAdmin)
					await SyncAdministratorToEmailMarketingAsync(departmentId, userId, cancellationToken);

				return saved;
			}

			return null;
		}

		public async Task<DepartmentMember> AddMemberAsync(DepartmentMember member, Model.Onboarding.ImportEffectPolicy effects, CancellationToken cancellationToken = default)
		{
			var current = await GetDepartmentMemberAsync(member.UserId, member.DepartmentId, true);
			if (current != null)
				return current;

			var saved = await _departmentMembersRepository.SaveOrUpdateAsync(member, cancellationToken);
			await QueueMembershipChangeAsync(saved, cancellationToken);
			InvalidateDepartmentUsersInCache(member.DepartmentId);

			if (effects.RaiseDomainEvents)
				_eventAggregator.SendMessage<DepartmentSettingsUpdateEvent>(new DepartmentSettingsUpdateEvent() { DepartmentId = member.DepartmentId });
			if (effects.ImmediateSecurityRefresh)
				SendMembershipVisibilityRefresh(member.DepartmentId);
			// The marketing sync waits until an imported administrator is real (activation, section 12.3).
			if (effects.ExternalCalls && member.IsAdmin == true && !member.IsImportDormant)
				await SyncAdministratorToEmailMarketingAsync(member.DepartmentId, member.UserId, cancellationToken);

			return saved;
		}

		public async Task<Department> GetDepartmentForUserAsync(string userName)
		{
			return await _departmentRepository.GetDepartmentForUserByUsernameAsync(userName);
		}

		public async Task<Department> GetDepartmentByUserIdAsync(string userId, bool bypassCache = false)
		{
			return await _departmentRepository.GetDepartmentForUserByUserIdAsync(userId);
		}

		public async Task<Department> GetActiveSmsDepartmentForUserAsync(string userId, bool bypassCache = false)
		{
			var allMembers = await GetAllDepartmentsForUserAsync(userId);
			if (allMembers == null || allMembers.Count == 0)
				return null;

			// The user's ACTIVE department (IsActive, then IsDefault, then first) — no plan-based
			// auto-picking. If the active department's plan doesn't support SMS the caller's plan gate
			// handles it (offering a switch when the user has other supported departments) rather than
			// this resolver silently acting in a department the user didn't select.
			var preferred = allMembers
				.Where(m => !m.IsDeleted)
				.OrderByDescending(m => m.IsActive)
				.ThenByDescending(m => m.IsDefault)
				.FirstOrDefault();

			if (preferred == null)
				return null;

			return await GetDepartmentByIdAsync(preferred.DepartmentId, bypassCache);
		}

		public async Task<List<DepartmentMember>> GetSmsSupportedMembershipsForUserAsync(string userId)
		{
			var allMembers = await GetAllDepartmentsForUserAsync(userId);
			if (allMembers == null || allMembers.Count == 0)
				return new List<DepartmentMember>();

			// Stable order (active first, then by id) so a numeric pick from a displayed list maps to the
			// same membership when the follow-up "switch N" message arrives in a later, stateless request.
			// Disabled memberships (IsDisabled is nullable; null means not disabled) are excluded — a user
			// deactivated in a department must not be offered it as a switch target.
			var candidates = allMembers
				.Where(m => !m.IsDeleted && m.IsDisabled != true)
				.OrderByDescending(m => m.IsActive)
				.ThenBy(m => m.DepartmentId)
				.ToList();

			var supported = new List<DepartmentMember>();
			foreach (var membership in candidates)
			{
				if (await _limitsService.CanDepartmentProvisionNumberAsync(membership.DepartmentId))
					supported.Add(membership);
			}

			return supported;
		}


		public async Task<ValidateUserForDepartmentResult> GetValidateUserForDepartmentInfoAsync(string userName, bool bypassCache = true)
		{
			async Task<ValidateUserForDepartmentResult> validateForDepartment()
			{
				return await _departmentRepository.GetValidateUserForDepartmentDataAsync(userName);
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				return await _cacheProvider.RetrieveAsync<ValidateUserForDepartmentResult>(string.Format(ValidateUserInfoCacheKey, userName), validateForDepartment, CacheLength);
			}

			return await validateForDepartment();

		}

		public async Task<bool> ValidateUserAndDepartmentByUserAsync(string userName, int departmentId, string departmentCode)
		{
			var data = await GetValidateUserForDepartmentInfoAsync(userName);

			if (data == null)
				return false;

			if (data.DepartmentId != departmentId)
				return false;

			if (data.IsDisabled.GetValueOrDefault())
				return false;

			if (!data.Code.Equals(departmentCode, StringComparison.InvariantCultureIgnoreCase))
				return false;

			return true;
		}

		/// <summary>
		/// Deprecated, use GetAllUsersForDepartmentAsync instead
		/// </summary>
		/// <param name="departmentId"></param>
		/// <param name="retrieveHidden"></param>
		/// <param name="bypassCache"></param>
		/// <returns></returns>
		public async Task<List<IdentityUser>> GetAllUsersForDepartment(int departmentId, bool retrieveHidden = false, bool bypassCache = false)
		{
			// A list built without the department's real limits, or cut short by them, is returned but not cached: a billing outage must
			// not decide who can be dispatched for the rest of the day.
			List<IdentityUser> uncached = null;

			async Task<List<IdentityUser>> getUsersForDepartment()
			{
				var users = _identityRepository.GetAllUsersForDepartmentWithinLimits(departmentId, retrieveHidden);

				var limit = await _limitsService.GetLimitsForEntityPlanWithFallbackAsync(departmentId);

				if (users != null && (limit.IsUnknown || users.Count > limit.PersonnelLimit))
				{
					uncached = limit.IsUnknown ? users : users.Take(limit.PersonnelLimit).ToList();
					return null;
				}

				return users;
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
				return await _cacheProvider.RetrieveAsync<List<IdentityUser>>(string.Format(DepartmentUsersCacheKey, departmentId, retrieveHidden), getUsersForDepartment, CacheLength) ?? uncached;
			else
				return await getUsersForDepartment() ?? uncached;
		}

		public async Task<List<IdentityUser>> GetAllUsersForDepartmentAsync(int departmentId, bool retrieveHidden = false, bool bypassCache = false)
		{
			// A list built without the department's real limits, or cut short by them, is returned but not cached: a billing outage must
			// not decide who can be dispatched for the rest of the day.
			List<IdentityUser> uncached = null;

			async Task<List<IdentityUser>> getUsersForDepartment()
			{
				var users = await _identityRepository.GetAllUsersForDepartmentWithinLimitsAsync(departmentId, retrieveHidden);

				var limit = await _limitsService.GetLimitsForEntityPlanWithFallbackAsync(departmentId);

				if (users != null && (limit.IsUnknown || users.Count > limit.PersonnelLimit))
				{
					uncached = limit.IsUnknown ? users : users.Take(limit.PersonnelLimit).ToList();
					return null;
				}

				return users;
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
				return await _cacheProvider.RetrieveAsync<List<IdentityUser>>(string.Format(DepartmentUsersCacheKey, departmentId, retrieveHidden), getUsersForDepartment, CacheLength) ?? uncached;
			else
				return await getUsersForDepartment() ?? uncached;
		}

		public async Task<List<PersonName>> GetAllPersonnelNamesForDepartmentAsync(int departmentId)
		{
			async Task<List<PersonName>> getDepartmentPersonnelNames()
			{
				return (from i in await _userProfileRepository.GetAllProfilesForDepartmentAsync(departmentId)
						select new PersonName { UserId = i.Value.UserId, FirstName = i.Value.FirstName, LastName = i.Value.LastName }).ToList();
			}

			if (Config.SystemBehaviorConfig.CacheEnabled)
				return await _cacheProvider.RetrieveAsync(string.Format(PersonnelNamesCacheKey, departmentId), getDepartmentPersonnelNames,
					CacheLength);
			else
				return await getDepartmentPersonnelNames();
		}

		public async Task<List<PersonName>> GetSelectablePersonnelNamesAsync(int departmentId)
		{
			var active = await GetActiveMemberUserIdsAsync(departmentId);
			return (await GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				.Where(n => n != null && active.Contains(n.UserId))
				.GroupBy(n => n.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
				.OrderBy(n => n.LastName, StringComparer.CurrentCultureIgnoreCase).ThenBy(n => n.FirstName, StringComparer.CurrentCultureIgnoreCase)
				.ToList();
		}

		public async Task<List<IdentityUser>> GetAllAdminsForDepartmentAsync(int departmentId)
		{
			// department.Members carries every membership row, removed ones included, and removal (DeleteUserAsync) leaves
			// IsAdmin set: a removed or disabled member is not an admin of anything.
			var department = await GetDepartmentByIdAsync(departmentId);
			return (department?.Members ?? Enumerable.Empty<DepartmentMember>())
				.Where(x => (x.IsAdmin.GetValueOrDefault() || x.UserId == department.ManagingUserId) && DepartmentMemberStateHelper.IsCurrentMember(x, departmentId))
				.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
				.Select(g => new IdentityUser() { UserId = g.First().UserId }).ToList();
		}

		public async Task<List<IdentityUser>> GetActiveAdminsForDepartmentAsync(int departmentId)
		{
			var department = await GetDepartmentByIdAsync(departmentId);
			return (department?.Members ?? Enumerable.Empty<DepartmentMember>())
				.Where(x => (x.IsAdmin.GetValueOrDefault() || x.UserId == department.ManagingUserId) && DepartmentMemberStateHelper.IsActiveMember(x, departmentId))
				.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
				.Select(g => new IdentityUser() { UserId = g.First().UserId }).ToList();
		}

		public async Task<List<DepartmentMember>> GetAllMembersForDepartmentAsync(int departmentId)
		{
			var members = await _departmentMembersRepository.GetAllDepartmentMembersWithinLimitsAsync(departmentId);

			var limit = await _limitsService.GetLimitsForEntityPlanWithFallbackAsync(departmentId);

			if (members != null && members.Any())
			{
				// Unknown limits (billing did not answer) refuse adds, not members who are already here.
				if (!limit.IsUnknown && members.Count() > limit.PersonnelLimit)
					members = members.Take(limit.PersonnelLimit).ToList();

				foreach (var member in members)
				{
					if (member.User == null)
						member.User = _usersService.GetUserById(member.UserId);
				}
			}

			return members.ToList();
		}

		public async Task<List<IdentityUser>> GetAllUsersForDepartmentUnlimitedAsync(int departmentId, bool bypassCache = false)
		{
			var members = await GetAllMembersForDepartmentUnlimitedAsync(departmentId);
			return members.Select(x => x.User).ToList();
		}

		public async Task<List<IdentityUser>> GetAllUsersForDepartmentUnlimitedMinusDisabledAsync(int departmentId, bool bypassCache = false)
		{
			var dms = await GetAllMembersForDepartmentUnlimitedAsync(departmentId);
			var filteredUsers = from dm in dms
								where !dm.IsDisabled.GetValueOrDefault()
								select dm;

			return filteredUsers.Select(x => x.User).ToList();
		}

		public async Task<List<DepartmentMember>> GetAllMembersForDepartmentUnlimitedAsync(int departmentId, bool bypassCache = false)
		{
			var dms = await _departmentMembersRepository.GetAllDepartmentMembersUnlimitedAsync(departmentId);

			foreach (var dm in dms)
			{
				if (dm.User == null)
					dm.User = _identityRepository.GetUserById(dm.UserId.ToString());
			}

			return dms.ToList();
		}

		public async Task<List<DepartmentMember>> GetAllMembersForDepartmentIncludingDeletedAsync(int departmentId)
		{
			return (await _departmentMembersRepository.GetAllDepartmentMembersUnlimitedIncDelAsync(departmentId))?.ToList() ?? new List<DepartmentMember>();
		}

		public async Task<DepartmentMember> GetDepartmentMemberAsync(string userId, int departmentId, bool bypassCache = true)
		{
			async Task<DepartmentMember> getDepartmentMember()
			{
				return await _departmentMembersRepository.GetDepartmentMemberByDepartmentIdAndUserIdAsync(departmentId, userId);
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				return await _cacheProvider.RetrieveAsync<DepartmentMember>(string.Format(DepartmentMemberCacheKey, userId, departmentId),
					getDepartmentMember, CacheLength);
			}

			return await getDepartmentMember();

		}

		public async Task<DepartmentMember> SaveDepartmentMemberAsync(DepartmentMember departmentMember, CancellationToken cancellationToken = default(CancellationToken))
		{
			var becameAdministrator = await IsBecomingActiveAdministratorAsync(departmentMember);

			var saved = await _departmentMembersRepository.SaveOrUpdateAsync(departmentMember, cancellationToken);
			await ProjectMembershipAsync(saved, cancellationToken);
			await QueueMembershipChangeAsync(saved, cancellationToken);

			InvalidateDepartmentMemberInCache(departmentMember.UserId, departmentMember.DepartmentId);
			InvalidateDepartmentUserInCache(departmentMember.UserId, departmentMember.User);
			await InvalidateAllDepartmentsCache(departmentMember.DepartmentId);
			SendMembershipVisibilityRefresh(departmentMember.DepartmentId);

			if (becameAdministrator)
				await SyncAdministratorToEmailMarketingAsync(departmentMember.DepartmentId, departmentMember.UserId, cancellationToken);

			return saved;
		}

		/// <summary>
		/// True when this save turns the member into an active admin: promoted, or an admin re-enabled or un-hidden.
		/// Reads the stored row, so it only runs when email marketing is on and the member being saved is an active admin.
		/// </summary>
		private async Task<bool> IsBecomingActiveAdministratorAsync(DepartmentMember departmentMember)
		{
			if (_emailMarketingService == null || !_emailMarketingService.IsEnabled || departmentMember == null)
				return false;

			if (departmentMember.IsAdmin != true || !DepartmentMemberStateHelper.IsActiveMember(departmentMember, departmentMember.DepartmentId))
				return false;

			if (departmentMember.DepartmentMemberId <= 0)
				return true;

			try
			{
				var stored = await _departmentMembersRepository.GetByIdAsync(departmentMember.DepartmentMemberId);

				return stored == null || stored.IsAdmin != true || !DepartmentMemberStateHelper.IsActiveMember(stored, stored.DepartmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Could not read member {departmentMember.DepartmentMemberId} to detect an admin change for email marketing");
				return false;
			}
		}

		/// <summary>True when an existing department is being handed to a different managing member.</summary>
		private async Task<bool> IsManagingUserChangingAsync(Department department)
		{
			if (_emailMarketingService == null || !_emailMarketingService.IsEnabled)
				return false;

			// A new department's founder is synced when AddUserToDepartmentAsync makes them its admin.
			if (department.DepartmentId <= 0 || string.IsNullOrWhiteSpace(department.ManagingUserId))
				return false;

			try
			{
				var stored = await _departmentRepository.GetByIdAsync(department.DepartmentId);

				return stored != null && !string.Equals(stored.ManagingUserId, department.ManagingUserId, StringComparison.OrdinalIgnoreCase);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Could not read department {department.DepartmentId} to detect a managing member change for email marketing");
				return false;
			}
		}

		private async Task SyncAdministratorToEmailMarketingAsync(int departmentId, string userId, CancellationToken cancellationToken)
		{
			if (_emailMarketingService == null || !_emailMarketingService.IsEnabled)
				return;

			try
			{
				var department = await _departmentRepository.GetByIdAsync(departmentId);
				if (department != null)
					await _emailMarketingService.SyncDepartmentAdministratorAsync(department, userId, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Email marketing sync failed for administrator {userId} of department {departmentId}");
			}
		}

		/// <summary>
		/// Keeps the personnel search projection in step with the membership row. IsActive only marks the user's
		/// currently selected department (a multi-department user has exactly one), so it is projected as metadata
		/// rather than treated as a removal; only a deleted, disabled or hidden membership leaves the index, matching
		/// the personnel list and the rebuild sweep. A live membership is re-projected so un-hiding or re-enabling a
		/// member does not wait for the next rebuild.
		/// </summary>
		/// <summary>Joining, leaving, hiding or disabling a member: worker 83 re-evaluates their dynamic training (and protocol) audiences.</summary>
		private Task QueueMembershipChangeAsync(DepartmentMember member, CancellationToken cancellationToken)
		{
			return _audienceChanges == null || member == null || member.DepartmentId <= 0 || string.IsNullOrWhiteSpace(member.UserId)
				? Task.CompletedTask
				: _audienceChanges.EnqueueAsync(member.DepartmentId, member.UserId, ContentAudienceChangeSources.Membership, cancellationToken);
		}

		private async Task ProjectMembershipAsync(DepartmentMember saved, CancellationToken cancellationToken)
		{
			if (_searchProjections == null || saved == null || saved.DepartmentId <= 0 || string.IsNullOrWhiteSpace(saved.UserId))
				return;

			if (saved.IsDeleted || saved.IsDisabled.GetValueOrDefault() || saved.IsHidden.GetValueOrDefault())
			{
				await _searchProjections.Value.RemoveAsync(saved.DepartmentId, SearchEntityTypes.Personnel, saved.UserId, cancellationToken);
				return;
			}

			UserProfile profile = null;
			try { profile = await _userProfileRepository.GetProfileByUserIdAsync(saved.UserId); }
			catch (Exception ex) { Logging.LogException(ex, $"Search projection skipped for member {saved.UserId} in department {saved.DepartmentId}: profile could not be loaded."); }
			if (profile != null)
				await _searchProjections.Value.ProjectPersonnelAsync(saved.DepartmentId, profile, null, saved.IsActive, cancellationToken);
		}

		public async Task<DepartmentCallEmail> GetDepartmentEmailSettingsAsync(int departmentId)
		{
			var settings = await _departmentCallEmailsRepository.GetAllByDepartmentIdAsync(departmentId);

			return settings.FirstOrDefault();
		}

		public async Task<DepartmentCallEmail> SaveDepartmentEmailSettingsAsync(DepartmentCallEmail emailSettings, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await _departmentCallEmailsRepository.SaveOrUpdateAsync(emailSettings, cancellationToken);
		}

		public async Task<bool> DeleteDepartmentEmailSettingsAsync(int departmentId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var settings = await GetDepartmentEmailSettingsAsync(departmentId);

			if (settings != null)
			{
				await _departmentCallEmailsRepository.DeleteAsync(settings, cancellationToken);
			}

			return true;
		}

		public async Task<List<DepartmentCallEmail>> GetAllDepartmentEmailSettingsAsync()
		{
			var items = await _departmentCallEmailsRepository.GetAllAsync();

			if (items != null && items.Any())
				return items.ToList();

			return new List<DepartmentCallEmail>();
		}

		public async Task<DepartmentCallPruning> GetDepartmentCallPruningSettingsAsync(int departmentId)
		{
			return await _departmentCallPruningDapperRepository.GetDepartmentCallPruningSettingsAsync(departmentId);
		}

		public async Task<List<DepartmentCallPruning>> GetAllDepartmentCallPruningsAsync()
		{
			var items = await _departmentCallPruningDapperRepository.GetAllAsync();

			if (items != null && items.Any())
				return items.ToList();

			return new List<DepartmentCallPruning>();
		}

		public async Task<DepartmentCallPruning> SaveDepartmentCallPruningAsync(DepartmentCallPruning callPruning, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await _departmentCallPruningRepository.SaveOrUpdateAsync(callPruning, cancellationToken);
		}

		public async Task<List<string>> GetAllDisabledOrHiddenUsersAsync(int departmentId)
		{
			var members = await GetAllMembersForDepartmentAsync(departmentId);

			return (from departmentMember in members where departmentMember.IsDisabled.GetValueOrDefault() || departmentMember.IsHidden.GetValueOrDefault() select departmentMember.UserId).ToList();
		}

		public async Task<bool> IsUserDisabledAsync(string userId, int departmentId)
		{
			var dm = await GetDepartmentMemberAsync(userId, departmentId, false);

			if (dm != null)
				return dm.IsDisabled.GetValueOrDefault();

			return false;
		}

		public async Task<bool> IsUserHiddenAsync(string userId, int departmentId)
		{
			var dm = await GetDepartmentMemberAsync(userId, departmentId, false);

			if (dm != null)
				return dm.IsHidden.GetValueOrDefault();

			return false;
		}

		public async Task<bool> IsUserInDepartmentAsync(int departmentId, string userId)
		{
			var dm = await GetDepartmentMemberAsync(userId, departmentId, false);

			if (dm != null)
				if (dm.DepartmentId == departmentId)
					return true;

			return false;
		}

		public async Task<HashSet<string>> GetMemberUserIdsInDepartmentAsync(int departmentId, IEnumerable<string> userIds)
		{
			var candidates = userIds?
				.Where(id => !string.IsNullOrWhiteSpace(id))
				.ToHashSet(StringComparer.Ordinal);

			var result = new HashSet<string>(StringComparer.Ordinal);
			if (candidates == null || candidates.Count == 0)
				return result;

			// One query for the department's members (no per-user round trips), filtered to the candidates.
			var members = await _departmentMembersRepository.GetAllDepartmentMembersUnlimitedAsync(departmentId);
			if (members != null)
			{
				foreach (var member in members)
				{
					if (member?.UserId != null && candidates.Contains(member.UserId))
						result.Add(member.UserId);
				}
			}

			return result;
		}

		public async Task<HashSet<string>> GetActiveMemberUserIdsAsync(int departmentId)
		{
			var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var members = await _departmentMembersRepository.GetAllDepartmentMembersUnlimitedAsync(departmentId);
			if (members == null)
				return result;

			foreach (var member in members)
			{
				if (DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
					result.Add(member.UserId);
			}

			return result;
		}

		public async Task<List<string>> GetAllDepartmentNamesAsync()
		{
			return (from d in await _departmentRepository.GetAllAsync()
					select d.Name).ToList();
		}

		public async Task<List<DepartmentMember>> GetAllDepartmentsForUserAsync(string userId)
		{
			return (from dm in await _departmentMembersRepository.GetAllDepartmentMemberByUserIdAsync(userId)
					where dm.IsDeleted == false
					select dm).ToList();
		}

		public async Task<DepartmentReport> GetDepartmentSetupReportAsync(int departmentId)
		{
			return await _departmentRepository.GetDepartmentReportAsync(departmentId);
		}

		public async Task<DepartmentStats> GetDepartmentStatsByDepartmentUserIdAsync(int departmentId, string userId)
		{
			return await _departmentRepository.GetDepartmentStatsByDepartmentUserIdAsync(departmentId, userId);
		}

		public string ConvertDepartmentCodeToDigitPin(string departmentCode)
		{
			if (String.IsNullOrWhiteSpace(departmentCode))
				return null;

			char[] characters = departmentCode.ToCharArray();
			StringBuilder result = new StringBuilder();

			foreach (var c in characters)
			{
				if (char.IsNumber(c))
					result.Append(c);

				switch (char.ToLower(c))
				{
					case 'a':
						result.Append(0);
						break;
					case 'b':
						result.Append(1);
						break;
					case 'c':
						result.Append(2);
						break;
					case 'd':
						result.Append(3);
						break;
					case 'e':
						result.Append(4);
						break;
					case 'f':
						result.Append(5);
						break;
					case 'g':
						result.Append(6);
						break;
					case 'h':
						result.Append(7);
						break;
					case 'i':
						result.Append(8);
						break;
					case 'j':
						result.Append(9);
						break;
					case 'k':
						result.Append(0);
						break;
					case 'l':
						result.Append(1);
						break;
					case 'm':
						result.Append(2);
						break;
					case 'n':
						result.Append(3);
						break;
					case 'o':
						result.Append(4);
						break;
					case 'p':
						result.Append(5);
						break;
					case 'q':
						result.Append(6);
						break;
					case 'r':
						result.Append(7);
						break;
					case 's':
						result.Append(8);
						break;
					case 't':
						result.Append(9);
						break;
					case 'u':
						result.Append(0);
						break;
					case 'v':
						result.Append(1);
						break;
					case 'w':
						result.Append(2);
						break;
					case 'x':
						result.Append(3);
						break;
					case 'y':
						result.Append(4);
						break;
					case 'z':
						result.Append(5);
						break;
					default:
						break;
				}
			}

			return result.ToString();
		}

		#region Private Methods
		private static string CreateCode(int passwordLength)
		{
			string allowedChars = "ABCDEFGHJKLMNOPQRSTUVWXYZ0123456789";
			char[] chars = new char[passwordLength];

			for (int i = 0; i < passwordLength; i++)
			{
				chars[i] = allowedChars[RandomNumberGenerator.GetInt32(allowedChars.Length)];
			}

			return new string(chars);
		}

		private async Task<Department> FillAdminUsersAsync(Department department)
		{
			if (department != null)
			{
				if (!department.Use24HourTime.HasValue)
					department.Use24HourTime = false;


				if (department.AdminUsers.Count <= 0)
				{
					department.AdminUsers.AddRange((from dm in await _departmentMembersRepository.GetAllByDepartmentIdAsync(department.DepartmentId)
													where dm.IsAdmin.GetValueOrDefault()
													select dm.UserId));
				}
			}

			return department;
		}
		#endregion Private Methods
	}
}
