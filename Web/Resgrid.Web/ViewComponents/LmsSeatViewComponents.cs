using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Subscription;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>What the LMS seat panels draw: the seat summary, the outcome of the last seat change, and (settings section) next month's price.</summary>
	public sealed class LmsSeatPanelView
	{
		public LmsSeatSummary Summary { get; init; }

		/// <summary>The currency of <see cref="NextMonthly"/>, from the Billing API's status.</summary>
		public string CurrencySymbol { get; init; }

		/// <summary>The member the switch is for (the personnel page), or null for the department panels.</summary>
		public string UserId { get; init; }
		public bool MemberEnabled { get; init; }
		public bool MemberLicensed { get; init; }

		public IReadOnlyList<DepartmentGroup> Groups { get; init; } = Array.Empty<DepartmentGroup>();

		/// <summary>Packs from the next billing date when a decrease is scheduled (the LMS settings section).</summary>
		public int? ScheduledPacks { get; init; }

		public string Message { get; init; }
		public string MessageKind { get; init; }
		public bool OfferPack { get; init; }

		public bool Entitled => Summary != null && (Summary.State == LmsSubscriptionStates.Active || Summary.State == LmsSubscriptionStates.DunningGrace);
		public int BillingPacks => ScheduledPacks ?? Summary?.PurchasedPacks ?? 0;

		/// <summary>
		/// What the next renewal bills, as the Billing API's status sent it (NextMonthlyAmount); null when billing could not answer or no
		/// interval is running, and the price is then not shown. Core prices nothing.
		/// </summary>
		public decimal? NextMonthly { get; init; }
	}

	/// <summary>
	/// The per-member LMS switch on the personnel page (§17.4: "where the switch lives"), beside where the Shifts plan puts the
	/// Workforce Pro switch. Department admins only, and only while the LMS is on for the department; one gate read per request.
	/// </summary>
	public sealed class LmsSeatSwitchViewComponent(ILmsAccessService access, ILmsSeatService seats) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync(string userId)
		{
			try
			{
				if (string.IsNullOrWhiteSpace(userId) || !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
					return Content(string.Empty);

				var summary = await LmsRequestGate.GetSummaryAsync(HttpContext, access, seats, ClaimsAuthorizationHelper.GetDepartmentId());
				// Self-hosted (G2): every active member is seated; there is no switch to show.
				if (summary == null || summary.SelfHosted)
					return Content(string.Empty);

				return View("~/Areas/User/Views/Shared/_LmsSeatSwitch.cshtml", new LmsSeatPanelView
				{
					Summary = summary,
					UserId = userId,
					MemberEnabled = summary.EnabledUserIds.Contains(userId),
					MemberLicensed = summary.LicensedUserIds.Contains(userId),
					Message = TempData[LmsSeatsController.MessageKey] as string,
					MessageKind = TempData[LmsSeatsController.MessageKindKey] as string,
					OfferPack = TempData[LmsSeatsController.OfferPackKey] as bool? == true
				});
			}
			catch (Exception ex)
			{
				// An optional panel must not take down the personnel page.
				Logging.LogException(ex);
				return Content(string.Empty);
			}
		}
	}

	/// <summary>The seat counter and the bulk switch by group on the personnel list (§17.4). Department admins only, LMS on.</summary>
	public sealed class LmsSeatSummaryViewComponent(ILmsAccessService access, ILmsSeatService seats, IDepartmentGroupsService groups) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync()
		{
			try
			{
				if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
					return Content(string.Empty);

				var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
				var summary = await LmsRequestGate.GetSummaryAsync(HttpContext, access, seats, departmentId);
				// Self-hosted (G2): every active member is seated; no counter or bulk switch.
				if (summary == null || summary.SelfHosted)
					return Content(string.Empty);

				var list = (await groups.GetAllGroupsForDepartmentUnlimitedThinAsync(departmentId) ?? new List<DepartmentGroup>())
					.Where(g => g != null && g.DepartmentId == departmentId)
					.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
					.ToList();

				return View("~/Areas/User/Views/Shared/_LmsSeatSummary.cshtml", new LmsSeatPanelView
				{
					Summary = summary,
					Groups = list,
					Message = TempData[LmsSeatsController.MessageKey] as string,
					MessageKind = TempData[LmsSeatsController.MessageKindKey] as string,
					OfferPack = TempData[LmsSeatsController.OfferPackKey] as bool? == true
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return Content(string.Empty);
			}
		}
	}

	/// <summary>
	/// The LMS section of the training records settings page (§17.4 implementation notes): seat count, packs and next month's price (the
	/// Billing API's, from its status; not shown without it), with the scheduled decrease when there is one. Shown while the LMS is on for
	/// the department.
	/// </summary>
	public sealed class LmsSettingsSummaryViewComponent(ILmsAccessService access, ILmsSeatService seats, ILmsBillingService billing) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync()
		{
			try
			{
				var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
				var summary = await LmsRequestGate.GetSummaryAsync(HttpContext, access, seats, departmentId);
				if (summary == null)
					return Content(string.Empty);

				int? scheduled = null;
				decimal? nextMonthly = null;
				string symbol = null;
				if (summary.State == LmsSubscriptionStates.Active)
				{
					// The scheduled decrease and next month's price are the Billing API's; without its status neither is shown.
					var status = await billing.GetAsync(departmentId);
					if (status?.Active == true && !string.IsNullOrWhiteSpace(status.Currency))
					{
						scheduled = status.ScheduledPacks;
						nextMonthly = status.NextMonthlyAmount;
						symbol = AddonPackPricing.SymbolFor(status.Currency);
					}
				}

				return View("~/Areas/User/Views/Shared/_LmsSettingsSummary.cshtml", new LmsSeatPanelView
				{
					Summary = summary,
					CurrencySymbol = symbol,
					NextMonthly = nextMonthly,
					ScheduledPacks = scheduled
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return Content(string.Empty);
			}
		}
	}
}
