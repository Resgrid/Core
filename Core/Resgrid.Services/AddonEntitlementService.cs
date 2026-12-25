using System;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// <see cref="IAddonEntitlementService"/>. The billing source is the add-on gates' former shared logic, moved here unchanged: the
	/// add-on's plan rows, then the department's current PaymentAddons inside their window, never the synthesized SYSTEM row or a
	/// "forever" EndingOn (both mean billing is not configured, and PTT alone relies on them). No cache: a purchase, cancellation or
	/// renewal takes effect on the next request.
	/// </summary>
	public sealed class AddonEntitlementService : IAddonEntitlementService
	{
		private readonly ISubscriptionsService _subscriptions;

		public AddonEntitlementService(ISubscriptionsService subscriptions)
		{
			_subscriptions = subscriptions;
		}

		public async Task<AddonEntitlement> GetAsync(int departmentId, PlanAddonTypes addon)
		{
			if (departmentId <= 0)
				return AddonEntitlement.NotEntitled(addon, AddonEntitlementReasons.NoDepartment);

			// Self-hosted mode is only ever on with no Billing API URL (SelfHostedMode.IsActive), so the two sources never mix.
			if (SelfHostedMode.IsActive)
				return SelfHosted(departmentId, addon);

			// Generic billing helpers synthesize free forever payments when billing is unconfigured; a paid add-on must never be
			// granted through that fallback (the Readiness Pro precedent every gate copied).
			if (!SelfHostedMode.IsBillingConfigured)
				return AddonEntitlement.NotEntitled(addon, AddonEntitlementReasons.BillingUnconfigured);

			var plans = await _subscriptions.GetAllAddonPlansByTypeAsync(addon);
			var ids = plans?.Where(x => x != null && x.AddonType == (int)addon && !string.IsNullOrWhiteSpace(x.PlanAddonId))
				.Select(x => x.PlanAddonId).Distinct().ToList();
			if (ids == null || ids.Count == 0)
				return AddonEntitlement.Unknown(addon, AddonEntitlementReasons.NoAddonPlans);

			var payments = await _subscriptions.GetCurrentPaymentAddonsForDepartmentAsync(departmentId, ids);
			if (payments == null)
				return AddonEntitlement.Unknown(addon, AddonEntitlementReasons.BillingUnavailable);

			var now = DateTime.UtcNow;
			var current = payments.Where(x => x != null && x.DepartmentId == departmentId && ids.Contains(x.PlanAddonId) &&
					x.EffectiveOn != default && x.EffectiveOn <= now && x.EndingOn > now &&
					!string.Equals(x.TransactionId, "SYSTEM", StringComparison.OrdinalIgnoreCase) && x.EndingOn != DateTime.MaxValue)
				.OrderByDescending(x => x.EndingOn).ThenByDescending(x => x.PurchaseOn).FirstOrDefault();
			// IsCancelled is renewal cancellation in the shared model; access lasts through EndingOn.

			return current == null
				? AddonEntitlement.NotEntitled(addon, AddonEntitlementReasons.NoActivePayment, AddonEntitlementSources.Billing)
				: AddonEntitlement.FromBilling(addon, current);
		}

		private static AddonEntitlement SelfHosted(int departmentId, PlanAddonTypes addon)
		{
			switch (SelfHostedAddonEligibility.For(addon))
			{
				case SelfHostedAddonAvailability.Included:
					return AddonEntitlement.IncludedOnThisServer(addon);

				case SelfHostedAddonAvailability.IncludedWithPrerequisite:
					// Enhanced AI: every department unless the operator's AiConfig.SelfHostedDepartmentIds lists others (ERT-D16). Whether
					// the operator's model is configured is each AI feature's own check ("Unconfigured"), not entitlement.
					if (addon == PlanAddonTypes.EnhancedAi && !SelfHostedMode.IsOperatorModelDepartment(departmentId))
						return AddonEntitlement.NotEntitled(addon, AddonEntitlementReasons.DepartmentNotListed, AddonEntitlementSources.SelfHosted);
					return AddonEntitlement.IncludedOnThisServer(addon);

				case SelfHostedAddonAvailability.NotYetAvailable:
					return AddonEntitlement.NotEntitled(addon, AddonEntitlementReasons.NotYetAvailable, AddonEntitlementSources.SelfHosted);

				default:
					return AddonEntitlement.NotEntitled(addon, AddonEntitlementReasons.HostedOnly, AddonEntitlementSources.SelfHosted);
			}
		}
	}
}
