using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// The one decision of whether a department holds an add-on (industrial-ert-self-hosted-gap-plan.md G2, REQ-G2-06). Every add-on
	/// gate asks this instead of reading billing itself; the gates keep their own feature-flag and module-switch checks and their own
	/// reading of an unknown answer. Sources: the live PaymentAddons window from the Billing API (hosted, no entitlement cache), or
	/// self-hosted entitlement mode (<c>SelfHostedMode.IsActive</c>), which includes every add-on that
	/// <see cref="SelfHostedAddonEligibility"/> includes, with no pack or seat limit.
	/// <para>
	/// Billing exceptions propagate: each gate already catches them in the way its callers expect (most fail closed; Business
	/// Operations' throwing check re-throws).
	/// </para>
	/// </summary>
	public interface IAddonEntitlementService
	{
		Task<AddonEntitlement> GetAsync(int departmentId, PlanAddonTypes addon);
	}
}
