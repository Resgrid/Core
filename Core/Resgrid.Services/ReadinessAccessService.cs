using System;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class ReadinessAccessService : IReadinessAccessService
	{
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentSettingsService _settings;
		private readonly IAddonEntitlementService _entitlements;

		public ReadinessAccessService(IFeatureToggleService flags, IDepartmentSettingsService settings,
			IAddonEntitlementService entitlements)
		{
			_flags = flags;
			_settings = settings;
			_entitlements = entitlements;
		}

		public async Task<bool> CanUseChecklistsAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;

			try
			{
				if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.ChecklistsSystem, departmentId))?.IsEnabled != true)
					return false;

				var settings = await _settings.GetDepartmentModuleSettingsAsync(departmentId, bypassCache: true);
				return settings != null && !settings.ChecklistsDisabled;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> CanUseFireProtectionAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;

			try
			{
				// The flag first: it is cheap, and an install that never turned fire protection on makes no billing call for it.
				if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, departmentId))?.IsEnabled != true)
					return false;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}

			return await CanUseMaintenanceAsync(departmentId);
		}

		public async Task<bool> CanUseMaintenanceAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;

			try
			{
				if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.MaintenanceWorkOrders, departmentId))?.IsEnabled != true)
					return false;

				var settings = await _settings.GetDepartmentModuleSettingsAsync(departmentId, bypassCache: true);
				if (settings == null || settings.MaintenanceDisabled)
					return false;

				// A live billing window, or self-hosted entitlement mode (G2). Unknown billing is not entitled. No entitlement cache:
				// cancellation and renewal take effect on the next write. The synthesized free-forever billing row never grants it.
				return (await _entitlements.GetAsync(departmentId, PlanAddonTypes.ReadinessPro))?.IsEntitled == true;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}
	}
}
