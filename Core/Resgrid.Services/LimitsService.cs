using System;
using System.Threading.Tasks;
using Google.Protobuf.Collections;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class LimitsService : ILimitsService
	{
		// V2: entries under the old key can hold the free-plan stand-in a Billing API failure used to leave behind for 14 days.
		private static string PlanLimitsForDepartmentCacheKey = "DepartmentPlanLimitsV2_{0}";
		private static string PlanLimitsUnknownCacheKey = "DepartmentPlanLimitsUnknown_{0}";
		private static string PlanLimitsRecentCacheKey = "DepartmentPlanLimitsRecent_{0}";
		private static TimeSpan UnknownLimitsRetryAfter = TimeSpan.FromMinutes(1);
		private static TimeSpan RecentLimitsLength = TimeSpan.FromMinutes(10);
		private static TimeSpan CacheLength = TimeSpan.FromDays(14);

		private readonly ISubscriptionsService _subscriptionsService;

		private readonly ICacheProvider _cacheProvider;

		public LimitsService(ISubscriptionsService subscriptionsService, ICacheProvider cacheProvider)
		{
			_subscriptionsService = subscriptionsService;
			_cacheProvider = cacheProvider;
		}

		/// <summary>
		/// Validates that a department is within the limits for their subscription plan.
		/// </summary>
		/// <param name="departmentId">DepartmentId to check the limits for</param>
		/// <returns>Return true if the department is within limits and false if they have exceeded them</returns>
		public async Task<bool> ValidateDepartmentIsWithinLimitsAsync(int departmentId)
		{
			var departmentCount = await _subscriptionsService.GetPlanCountsForDepartmentAsync(departmentId);
			var plan = await _subscriptionsService.GetCurrentPlanForDepartmentAsync(departmentId);

			// GetPlanCountsForDepartmentAsync can return null (e.g. Billing API unavailable). Without counts
			// we cannot confirm the department is within limits; treat as NOT within limits rather than
			// failing open, so missing billing data can't be used to bypass plan caps.
			if (departmentCount == null)
				return false;

			if (departmentCount.UsersCount > await GetPersonnelLimitForDepartmentAsync(departmentId, plan))
				return false;

			if (departmentCount.GroupsCount > await GetGroupsLimitForDepartmentAsync(departmentId, plan))
				return false;

			if (departmentCount.UnitsCount > await GetUnitsLimitForDepartmentAsync(departmentId, plan))
				return false;

			return true;
		}

		public async Task<bool> CanDepartmentAddNewUserAsync(int departmentId, bool bypassCache = false)
		{
			//int userCount = (await _departmentsService.GetAllUsersForDepartmentUnlimitedMinusDisabledAsync(departmentId)).Count;

			//if (userCount >= await GetPersonnelLimitForDepartmentAsync(departmentId))
			//	return false;

			//return true;

			var limits = await GetLimitsForEntityPlanWithFallbackAsync(departmentId, bypassCache);

			if (limits.EntityTotal == 0 && limits.PersonnelCount >= limits.PersonnelLimit)
				return false;
			else if (limits.EntityTotal != 0 && limits.GetCurrentEntityTotal() >= limits.EntityTotal)
				return false;

			return true;
		}

		public async Task<bool> CanDepartmentAddNewGroup(int departmentId)
		{
			// As of 1/1/2024, all plans have unlimited groups
			return true;
		}

		public bool CanDepartmentAddNewRole(int departmentId)
		{
			return true;
		}

		public async Task<bool> CanDepartmentAddNewUnit(int departmentId)
		{
			// Fresh, as for a member. Without counts (Billing API unavailable) the limits read as full, so the add is refused.
			var limits = await GetLimitsForEntityPlanWithFallbackAsync(departmentId, true);

			// On an entity plan members and units share one total.
			if (limits.EntityTotal != 0)
				return limits.GetCurrentEntityTotal() < limits.EntityTotal;

			return limits.UnitsCount < limits.UnitsLimit;
		}

		public async Task<int> GetPersonnelLimitForDepartmentAsync(int departmentId, Plan plan = null)
		{
			//if (plan == null)
			//	plan = await _subscriptionsService.GetCurrentPlanForDepartmentAsync(departmentId);

			//return plan.GetLimitForTypeAsInt(PlanLimitTypes.Personnel);

			var limits = await GetLimitsForEntityPlanWithFallbackAsync(departmentId);
			return limits.PersonnelLimit;
		}

		public async Task<int> GetEntityLimitForDepartmentAsync(int departmentId, Plan plan = null)
		{
			if (plan == null)
				plan = await _subscriptionsService.GetCurrentPlanForDepartmentAsync(departmentId);

			// The fetched plan can still be null (e.g. Billing API unavailable). Default to the free-plan
			// limit (10, matching the plan==null fallback in GetLimitsForEntityPlanWithFallbackAsync) rather
			// than granting an unlimited cap — never fail open on missing billing data.
			if (plan == null)
				return 10;

			return plan.GetLimitForTypeAsInt(PlanLimitTypes.Entities);
		}

		public async Task<int> GetGroupsLimitForDepartmentAsync(int departmentId, Plan plan = null)
		{
			// As of 1/1/2024, all plans have unlimited groups
			return int.MaxValue;
		}

		public int GetRolesLimitForDepartment(int departmentId)
		{
			return int.MaxValue;
		}

		public async Task<int> GetUnitsLimitForDepartmentAsync(int departmentId, Plan plan = null)
		{
			//if (plan == null)
			//	plan = await _subscriptionsService.GetCurrentPlanForDepartmentAsync(departmentId);

			//return plan.GetLimitForTypeAsInt(PlanLimitTypes.Units);
			var limits = await GetLimitsForEntityPlanWithFallbackAsync(departmentId);
			return limits.UnitsLimit;
		}

		public async Task<bool> CanDepartmentProvisionNumberAsync(int departmentId)
		{
			var plan = await _subscriptionsService.GetCurrentPlanForDepartmentAsync(departmentId);

			// GetCurrentPlanForDepartmentAsync can return null (e.g. Billing API unavailable). Guard before
			// accessing plan.PlanId to avoid a NullReferenceException; treat an unknown plan as not allowed.
			if (plan == null)
			{
				Resgrid.Framework.Logging.LogInfo($"[Twilio SMS] CanDepartmentProvisionNumber=false for DepartmentId={departmentId} — plan is null (billing unavailable / no current plan), so no SMS reply will be generated.");
				return false;
			}

			// SMS/text features are included on every non-free plan (since the move to Entity-based plans SMS
			// was removed from the free tiers and all non-free plans carry the full feature set). Use a
			// non-free check rather than a hardcoded plan-id allow-list so new plans (e.g. Entity 36/37) work
			// automatically without having to be added here.
			if (!_subscriptionsService.IsPlanRestrictedOrFree(plan.PlanId))
				return true;

			// Diagnostic: this gate silently blocks the inbound-SMS text-command reply path. Log the
			// resolved plan so it is clear *why* a department gets no reply (free/restricted plan).
			Resgrid.Framework.Logging.LogInfo($"[Twilio SMS] CanDepartmentProvisionNumber=false for DepartmentId={departmentId} PlanId={plan.PlanId} — plan is a free/restricted tier without SMS/text features, so no SMS reply will be generated.");
			return false;
		}

		public async Task<bool> CanDepartmentUseVoiceAsync(int departmentId)
		{
			var plan = await _subscriptionsService.GetCurrentPlanForDepartmentAsync(departmentId);

			// GetCurrentPlanForDepartmentAsync can return null (e.g. Billing API unavailable); guard before
			// accessing plan.PlanId and treat an unknown plan as not allowed.
			if (plan == null)
				return false;

			if (plan.PlanId == 5 || plan.PlanId == 10 || plan.PlanId == 15 || plan.PlanId == 16 || plan.PlanId == 17 || plan.PlanId == 18 || plan.PlanId == 19 ||
				  plan.PlanId == 20 || plan.PlanId == 21 || plan.PlanId == 28 || plan.PlanId == 29 || plan.PlanId == 30 || plan.PlanId == 31 || plan.PlanId == 32 || plan.PlanId == 33
				  || plan.PlanId == 36 || plan.PlanId == 37)
				return true;

			return false;
		}

		public async Task<bool> CanDepartmentUseLinksAsync(int departmentId)
		{
			var plan = await _subscriptionsService.GetCurrentPlanForDepartmentAsync(departmentId);

			// GetCurrentPlanForDepartmentAsync can return null (e.g. Billing API unavailable); guard before
			// accessing plan.PlanId and treat an unknown plan as not allowed.
			if (plan == null)
				return false;

			if (plan.PlanId > 1)
				return true;

			return false;
		}

		public async Task<bool> CanDepartmentCreateOrdersAsync(int departmentId)
		{
			var plan = await _subscriptionsService.GetCurrentPlanForDepartmentAsync(departmentId);

			// GetCurrentPlanForDepartmentAsync can return null (e.g. Billing API unavailable); guard before
			// accessing plan.PlanId and treat an unknown plan as not allowed.
			if (plan == null)
				return false;

			if (plan.PlanId > 1)
				return true;

			return false;
		}

		public async Task<DepartmentLimits> GetLimitsForEntityPlanWithFallbackAsync(int departmentId, bool bypassCache = false)
		{
			DepartmentPlanCount unknownCounts = null;

			// Null when billing did not answer: a null is never cached, so a paying department is not held to the stand-in below.
			async Task<DepartmentLimits> getCurrentPlanForDepartmentAsync()
			{
				if (!bypassCache && await IsRecentlyUnknownAsync(departmentId))
					return null;

				var limits = new DepartmentLimits();
				var departmentCount = await _subscriptionsService.GetPlanCountsForDepartmentAsync(departmentId);
				var plan = departmentCount == null ? null : await _subscriptionsService.GetCurrentPlanForDepartmentIfKnownAsync(departmentId);

				if (plan == null)
				{
					unknownCounts = departmentCount;
					await RememberUnknownAsync(departmentId);
					return null;
				}

				limits.PersonnelCount = departmentCount.UsersCount;
				limits.UnitsCount = departmentCount.UnitsCount;

				if (plan.PlanId >= 36)
				{
					limits.EntityTotal = plan.GetLimitForTypeAsInt(PlanLimitTypes.Entities);
					limits.IsEntityPlan = true;

					if ((departmentCount.UsersCount + departmentCount.UnitsCount) <= plan.GetLimitForTypeAsInt(PlanLimitTypes.Entities))
					{
						limits.PersonnelLimit = plan.GetLimitForTypeAsInt(PlanLimitTypes.Entities);
						limits.UnitsLimit = plan.GetLimitForTypeAsInt(PlanLimitTypes.Entities);

						return limits;
					}
					else
					{
						/* If we are over limit, we need to figure out the percent of users and units we are over the limit by
						 * and then return the % of the limit for each. This allows an more even cap on users and units based
						 * on how many they have of each, instead of just capping the users and units at the same number.
						 */
						var personnelPrecent = Math.Round((double)departmentCount.UsersCount / (departmentCount.UsersCount + departmentCount.UnitsCount), 2);
						var unitsPrecent = Math.Round((double)departmentCount.UnitsCount / (departmentCount.UsersCount + departmentCount.UnitsCount), 2);
						var total = plan.GetLimitForTypeAsInt(PlanLimitTypes.Entities);

						limits.PersonnelLimit = (int)(total * personnelPrecent);
						limits.UnitsLimit = (int)(total * unitsPrecent);

						return limits;
					}
				}

				limits.PersonnelLimit = plan.GetLimitForTypeAsInt(PlanLimitTypes.Personnel);
				limits.UnitsLimit = plan.GetLimitForTypeAsInt(PlanLimitTypes.Units);

				return limits;
			}

			DepartmentLimits known;
			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				// Limits that cut the department's lists short are kept for minutes only: the Billing API also answers the free plan when its
				// own payment lookup fails, and an upgrade must show without waiting out the long cache.
				DepartmentLimits overLimit = null;
				known = await _cacheProvider.RetrieveAsync<DepartmentLimits>(string.Format(PlanLimitsForDepartmentCacheKey, departmentId), async () =>
				{
					var recent = await _cacheProvider.RetrieveAsync<DepartmentLimits>(string.Format(PlanLimitsRecentCacheKey, departmentId), getCurrentPlanForDepartmentAsync, RecentLimitsLength);
					if (recent == null || !recent.IsOverLimit())
						return recent;

					overLimit = recent;
					return null;
				}, CacheLength) ?? overLimit;
			}
			else
				known = await getCurrentPlanForDepartmentAsync();

			// Without billing data: the free-plan limits, with usage assumed at the cap when that is unknown too, so an add is never
			// allowed on capacity that cannot be verified.
			return known ?? new DepartmentLimits
			{
				PersonnelLimit = 10,
				UnitsLimit = 10,
				PersonnelCount = unknownCounts?.UsersCount ?? 10,
				UnitsCount = unknownCounts?.UnitsCount ?? 10,
				IsUnknown = true
			};
		}

		/// <summary>True for a minute after billing failed to answer, so each page during an outage does not wait on it again.</summary>
		private async Task<bool> IsRecentlyUnknownAsync(int departmentId) =>
			Config.SystemBehaviorConfig.CacheEnabled && !String.IsNullOrEmpty(await _cacheProvider.GetStringAsync(string.Format(PlanLimitsUnknownCacheKey, departmentId)));

		private async Task RememberUnknownAsync(int departmentId)
		{
			if (Config.SystemBehaviorConfig.CacheEnabled)
				await _cacheProvider.SetStringAsync(string.Format(PlanLimitsUnknownCacheKey, departmentId), "1", UnknownLimitsRetryAfter);
		}

		public async Task<bool> InvalidateDepartmentsEntityLimitsCache(int departmentId)
		{
			await _cacheProvider.RemoveAsync(string.Format(PlanLimitsRecentCacheKey, departmentId));
			return await _cacheProvider.RemoveAsync(string.Format(PlanLimitsForDepartmentCacheKey, departmentId));
		}
	}
}
