using System;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>Enhanced AI add-on entitlement gate (enhanced-ai-addon-plan.md §5), cloned from BusinessOperationsAccessService. Fails closed on any error.</summary>
	public class EnhancedAiAccessService : IEnhancedAiAccessService
	{
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentSettingsService _settings;
		private readonly IAddonEntitlementService _entitlements;
		private readonly IDepartmentDataProtectionService _protection;

		public EnhancedAiAccessService(IFeatureToggleService flags, IDepartmentSettingsService settings, IAddonEntitlementService entitlements,
			IDepartmentDataProtectionService protection)
		{
			_flags = flags;
			_settings = settings;
			_entitlements = entitlements;
			_protection = protection;
		}

		public async Task<bool> IsEnabledAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.AiEnhanced, departmentId))?.IsEnabled != true)
					return false;
				var settings = await _settings.GetDepartmentModuleSettingsAsync(departmentId, bypassCache: true);
				return settings != null && !settings.AiDisabled;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> CanUseAsync(int departmentId, string capabilityFlag)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(capabilityFlag))
				return false;

			try
			{
				// Each capability flag carries a FeatureFlagPrerequisite on Ai.Enhanced (M0238), so a fresh evaluation of
				// the child already covers the master; the explicit master check keeps the kill switch effective even
				// where a prerequisite row was never seeded.
				if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.AiEnhanced, departmentId))?.IsEnabled != true)
					return false;
				if ((await _flags.EvaluateFreshAsync(capabilityFlag, departmentId))?.IsEnabled != true)
					return false;

				var settings = await _settings.GetDepartmentModuleSettingsAsync(departmentId, bypassCache: true);
				if (settings == null || settings.AiDisabled)
					return false;

				return await HasActiveAddonAsync(departmentId);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> HasActiveAddonAsync(int departmentId) => await GetActiveAddonStateAsync(departmentId) == true;

		public async Task<OwnLlmProviderStatus> GetOwnLlmProviderStatusAsync(int departmentId)
		{
			if (departmentId <= 0)
				return OwnLlmProviderStatus.Unknown;

			// Advanced Data Protection keeps protected fields inside Resgrid, and a department's own provider is outside it.
			// Any state but Disabled blocks: a queued enrollment is a decision to protect, and the offboarding decrypt still
			// holds protected data. This applies on open-source installs too.
			try
			{
				if (await _protection.GetStateAsync(departmentId, bypassCache: true) != DepartmentDataProtectionState.Disabled)
					return OwnLlmProviderStatus.DataProtectionEnabled;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return OwnLlmProviderStatus.Unknown;
			}

			// SystemBehaviorConfig.BillingApiBaseUrl is documented as never set on an open-source install (self-hosted mode included).
			if (!Config.SelfHostedMode.IsBillingConfigured)
				return OwnLlmProviderStatus.Allowed;

			return await GetActiveAddonStateAsync(departmentId) switch
			{
				true => OwnLlmProviderStatus.Allowed,
				false => OwnLlmProviderStatus.AddonRequired,
				null => OwnLlmProviderStatus.Unknown
			};
		}

		public async Task<bool?> GetActiveAddonStateAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;

			try
			{
				// A live billing window, or self-hosted mode on the operator's own model (G2, ERT-D16: every department unless
				// AiConfig.SelfHostedDepartmentIds lists others). Billing unconfigured without self-hosted mode is false, never the
				// synthesized free-forever row; billing that cannot answer is null. No entitlement cache.
				return (await _entitlements.GetAsync(departmentId, PlanAddonTypes.EnhancedAi))?.AsTriState;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return null;
			}
		}
	}
}
