using System;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>Plan decision 42 entitlement gate, cloned from ReadinessAccessService. Fails closed on any error, except CanUseWorkforceOrThrowAsync, which throws it.</summary>
	public class BusinessOperationsAccessService : IBusinessOperationsAccessService
	{
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentSettingsService _settings;
		private readonly IAddonEntitlementService _entitlements;
		private readonly IDepartmentDataProtectionService _dataProtection;

		public BusinessOperationsAccessService(IFeatureToggleService flags, IDepartmentSettingsService settings, IAddonEntitlementService entitlements, IDepartmentDataProtectionService dataProtection = null)
		{
			_flags = flags;
			_settings = settings;
			_entitlements = entitlements;
			_dataProtection = dataProtection;
		}

		public Task<bool> CanUseInvoicingAsync(int departmentId) => CanUseAsync(departmentId, FeatureFlagKeys.CustomerInvoicing);

		public async Task<bool> IsEnabledAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.BusinessOperations, departmentId))?.IsEnabled != true)
					return false;
				var settings = await _settings.GetDepartmentModuleSettingsAsync(departmentId, bypassCache: true);
				return settings != null && !settings.BusinessOperationsDisabled;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		public Task<bool> CanUseContractorBillingAsync(int departmentId) => CanUseAsync(departmentId, FeatureFlagKeys.ContractorBilling);
		public Task<bool> CanUseCostRecoveryAsync(int departmentId) => CanUseAsync(departmentId, FeatureFlagKeys.CalOesMars);
		public Task<bool> CanUseWorkforceAsync(int departmentId) => CanUseAsync(departmentId, FeatureFlagKeys.WorkforceInternalCosting);
		public Task<bool> CanUseWorkforceOrThrowAsync(int departmentId) => EvaluateAsync(departmentId, FeatureFlagKeys.WorkforceInternalCosting);

		/// <summary>Phase E reporting: the capability flag plus an Enabled ADP state — the report's inputs and outputs only exist as protected data.</summary>
		public async Task<bool> CanUsePayDataReportingAsync(int departmentId)
		{
			if (!await CanUseAsync(departmentId, FeatureFlagKeys.CaliforniaPayDataReporting))
				return false;
			try
			{
				if (_dataProtection == null)
					return false;
				return await _dataProtection.GetStateAsync(departmentId, bypassCache: true) == DepartmentDataProtectionState.Enabled;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		private async Task<bool> CanUseAsync(int departmentId, string capabilityFlag)
		{
			try
			{
				return await EvaluateAsync(departmentId, capabilityFlag);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		/// <summary>The entitlement decision; throws when a check cannot be evaluated (the public checks catch that and fail closed).</summary>
		private async Task<bool> EvaluateAsync(int departmentId, string capabilityFlag)
		{
			if (departmentId <= 0)
				return false;

			// The capability flag carries a FeatureFlagPrerequisite on Business.Operations (plan decision 11), so a
			// fresh evaluation of the child already covers the master; the explicit master check keeps the kill
			// switch effective even where a prerequisite row was never seeded.
			if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.BusinessOperations, departmentId))?.IsEnabled != true)
				return false;
			if ((await _flags.EvaluateFreshAsync(capabilityFlag, departmentId))?.IsEnabled != true)
				return false;

			var settings = await _settings.GetDepartmentModuleSettingsAsync(departmentId, bypassCache: true);
			if (settings == null || settings.BusinessOperationsDisabled)
				return false;

			return await ActiveAddonAsync(departmentId);
		}

		public async Task<bool> HasActiveAddonAsync(int departmentId)
		{
			try
			{
				return await ActiveAddonAsync(departmentId);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		private async Task<bool> ActiveAddonAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;

			// A live billing window, or self-hosted entitlement mode (G2); unknown billing is not entitled. A billing exception
			// propagates, so CanUseWorkforceOrThrowAsync still throws it. No entitlement cache: cancellation and renewal take effect
			// on the next write (plan decision 42). Stripe Connect pay links are a separate flag and stay off on self-hosted.
			return (await _entitlements.GetAsync(departmentId, PlanAddonTypes.BusinessOperations))?.IsEntitled == true;
		}
	}
}
