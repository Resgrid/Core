using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// <see cref="IDepartmentActivationService"/>: the pending mark is a department setting, and its state is cached ("1" pending, "0"
	/// active) so the per-request check costs one cache read for an active department. A pending department is re-checked against its
	/// managing member's profile on each request (uncached), so it activates on the first request after they verify, whichever app
	/// they verified in.
	/// </summary>
	public class DepartmentActivationService : IDepartmentActivationService
	{
		private const string CacheKey = "security:dept-activation:{0}";
		private const string Pending = "1";
		private const string Active = "0";
		private static readonly TimeSpan CacheLength = TimeSpan.FromDays(1);

		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUserProfileService _userProfileService;
		private readonly IUsersService _usersService;
		private readonly IEmailService _emailService;
		private readonly ICacheProvider _cacheProvider;

		public DepartmentActivationService(IDepartmentSettingsService departmentSettingsService, IDepartmentsService departmentsService,
			IUserProfileService userProfileService, IUsersService usersService, IEmailService emailService, ICacheProvider cacheProvider)
		{
			_departmentSettingsService = departmentSettingsService;
			_departmentsService = departmentsService;
			_userProfileService = userProfileService;
			_usersService = usersService;
			_emailService = emailService;
			_cacheProvider = cacheProvider;
		}

		public async Task MarkPendingAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			if (!VerificationConfig.RequireVerifiedEmailToActivateNewDepartments || departmentId <= 0)
				return;

			await _departmentSettingsService.SaveOrUpdateSettingAsync(departmentId, Pending, DepartmentSettingTypes.PendingEmailActivation, cancellationToken);
			await SetCachedAsync(departmentId, Pending);
		}

		public async Task<bool> IsPendingAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			if (!VerificationConfig.RequireVerifiedEmailToActivateNewDepartments || departmentId <= 0)
				return false;

			var cached = await GetCachedAsync(departmentId);
			if (cached == Active)
				return false;

			if (cached != Pending)
			{
				var setting = await _departmentSettingsService.GetSettingByTypeAsync(departmentId, DepartmentSettingTypes.PendingEmailActivation);
				if (setting == null)
				{
					await SetCachedAsync(departmentId, Active);
					return false;
				}
			}

			// Pending: has the member who registered the department verified their address since?
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return false;

			var profile = string.IsNullOrWhiteSpace(department.ManagingUserId)
				? null
				: await _userProfileService.GetProfileByUserIdAsync(department.ManagingUserId, true);

			// Only an explicit verification counts, whatever the legacy rollback flag says about never-verified addresses.
			if (profile?.EmailVerified == true)
			{
				await ActivateAsync(department, profile, cancellationToken);
				return false;
			}

			await SetCachedAsync(departmentId, Pending);
			return true;
		}

		private async Task ActivateAsync(Department department, UserProfile profile, CancellationToken cancellationToken)
		{
			// Only the request that removes the mark sends the welcome email, so concurrent requests never send two.
			var removed = await _departmentSettingsService.DeleteSettingAsync(department.DepartmentId, DepartmentSettingTypes.PendingEmailActivation, cancellationToken);
			await SetCachedAsync(department.DepartmentId, Active);

			if (!removed)
				return;

			Logging.LogInfo($"Department {department.DepartmentId} was activated: its registering member verified their email address.");

			// Sent now rather than at sign up: until the address was proven, a Resgrid email to it could have gone to anyone.
			try
			{
				var user = _usersService.GetUserById(department.ManagingUserId);
				var email = !string.IsNullOrWhiteSpace(profile.MembershipEmail) ? profile.MembershipEmail : user?.Email;
				if (!string.IsNullOrWhiteSpace(email))
					await _emailService.SendWelcomeEmail(department.Name, $"{profile.FirstName} {profile.LastName}".Trim(), email, user?.UserName,
						department.DepartmentId);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, $"The welcome email for activated department {department.DepartmentId} could not be sent.");
			}
		}

		private async Task<string> GetCachedAsync(int departmentId)
		{
			try
			{
				return await _cacheProvider.GetStringAsync(string.Format(CacheKey, departmentId));
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Department {departmentId}'s activation state could not be read from the cache.");
				return null;
			}
		}

		private async Task SetCachedAsync(int departmentId, string state)
		{
			try
			{
				await _cacheProvider.SetStringAsync(string.Format(CacheKey, departmentId), state, CacheLength);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Department {departmentId}'s activation state could not be cached.");
			}
		}
	}
}
