using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Subscription;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>What a pack add-on's Subscription page card draws in its price row: the Billing API's schedule, or none.</summary>
	public sealed class PackAddonCardPriceView
	{
		public AddonDefinition Definition { get; init; }

		/// <summary>The schedule the Billing API's status sent for the department; null while billing cannot answer (no price is shown).</summary>
		public AddonPackPricing Pricing { get; init; }
	}

	/// <summary>
	/// The price row of a pack add-on's card on the Subscription page (the LMS, Workforce Pro). Pricing is the Billing API's alone (owner,
	/// 2026-11-29): the first pack's price and the later tiers come from the add-on's status for the department, exactly as its billing page
	/// shows them; without a status the card shows the unit only, never a price of its own.
	/// </summary>
	public sealed class PackAddonPriceViewComponent(ILmsBillingService lms, IWorkforceProBillingService workforcePro) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync(PlanAddonTypes type)
		{
			AddonPackPricing pricing = null;
			try
			{
				var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
				var status = type switch
				{
					PlanAddonTypes.Lms => await lms.GetAsync(departmentId),
					PlanAddonTypes.WorkforcePro => await workforcePro.GetAsync(departmentId),
					_ => null
				};
				pricing = AddonPackPricing.From(status);
			}
			catch (Exception ex)
			{
				// The card must still render (without a price) when billing cannot answer.
				Logging.LogException(ex);
			}

			return View("~/Areas/User/Views/Shared/_PackAddonCardPrice.cshtml", new PackAddonCardPriceView { Definition = AddonCatalog.Get(type), Pricing = pricing });
		}
	}
}
