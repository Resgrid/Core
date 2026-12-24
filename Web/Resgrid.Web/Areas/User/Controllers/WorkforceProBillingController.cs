using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Subscription;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Workforce Pro add-on purchase, pack quantity and renewal page (shifts-scheduling-modernization-plan.md §7.2, §7.4): the second pack
	/// add-on on the shared <see cref="AddonBillingControllerBase"/> page, the LMS billing page for Workforce Pro's packs. Pricing is the
	/// Billing API's alone (owner, 2026-11-29): the page shows the schedule and totals its status sends, and the price of any change is the
	/// Billing API's quote, shown before it is made (<see cref="PreviewPacks"/>); without them no price is shown. Adding packs is charged at
	/// once, prorated, by the Billing API; removing packs takes effect at the next billing date and never below the packs that seat the
	/// members with Workforce Pro switched on (Core's seat rule). Monthly only, no setup fee; sold only with a paid base plan (as every
	/// add-on; the shifts plan sets no exception). Only the managing member may buy, change or cancel. Checkout and the quantity live in the
	/// Billing API (int-CommonApis WorkforceProBilling); Core only relays.
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[Resgrid.Web.Filters.AllowDuringDepartmentLock]
	public sealed class WorkforceProBillingController : AddonBillingControllerBase
	{
		private readonly IWorkforceProBillingService _billing;
		private readonly IWorkforceProSeatService _seats;
		private readonly IEventAggregator _events;
		private LmsBillingStatus _status;
		private bool _statusRead;

		public WorkforceProBillingController(IWorkforceProBillingService billing, IWorkforceProSeatService seats, IEventAggregator events, IDepartmentsService departments,
			Model.Services.IAuthorizationService authorization, IFeatureToggleService flags, IStringLocalizer<Resgrid.Localization.Areas.User.Addons.Addons> addonStrings)
			: base(departments, authorization, flags, addonStrings)
		{
			_billing = billing;
			_seats = seats;
			_events = events;
		}

		protected override PlanAddonTypes AddonType => PlanAddonTypes.WorkforcePro;

		private async Task<LmsBillingStatus> StatusAsync()
		{
			if (!_statusRead)
			{
				_status = await _billing.GetAsync(DepartmentId);
				_statusRead = true;
			}

			return _status;
		}

		protected override async Task<AddonBillingStatusView> GetStatusAsync() => AddonBillingStatusView.From(await StatusAsync());

		/// <summary>
		/// The packs field of the checkout form, inside the range the Billing API sells. A first purchase (or one after a lapse) may hold
		/// fewer seats than members still switched on from before; the licensing order then decides whose records can be edited until packs are added.
		/// </summary>
		protected override async Task<AddonCheckoutStart> BeginCheckoutAsync()
		{
			var status = await StatusAsync();
			var pricing = AddonPackPricing.From(status);
			if (pricing == null || !status.HasEntityPlan || status.Active)
				return null;

			if (!Request.HasFormContentType || !int.TryParse(Request.Form["packs"], NumberStyles.None, CultureInfo.InvariantCulture, out var packs) ||
				packs < pricing.MinimumPacks || packs > pricing.MaximumPacks)
				return null;

			var checkout = await _billing.BeginCheckoutAsync(DepartmentId, packs);
			return checkout == null ? null : new AddonCheckoutStart(checkout.Provider, checkout.Url, checkout.TransactionId);
		}

		protected override Task<bool> CancelRenewalAsync() => _billing.CancelRenewalAsync(DepartmentId);

		protected override async Task DecorateAsync(AddonBillingView view)
		{
			var status = await StatusAsync();
			var pricing = AddonPackPricing.From(status);
			view.PackPricing = pricing;
			if (status != null && !status.HasEntityPlan && !status.Active)
				view.Notices.Add(AddonStrings["WorkforceProRequiresPaidPlan"]);

			view.Notes.Add(AddonStrings["WorkforceProBillingPacksNote"]);
			view.Notes.Add(AddonStrings["WorkforceProBillingSeatsNote"]);
			view.Notes.Add(AddonStrings["WorkforceProBillingFreeNote"]);

			// Without the Billing API's schedule there is no price to show, so no pack section either.
			if (view.CanViewBilling && pricing != null)
			{
				WorkforceProSeatSummary seats = null;
				try
				{
					seats = await _seats.GetSummaryAsync(DepartmentId);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Workforce Pro seats could not be read for DepartmentId: {DepartmentId}");
				}

				// The packs in force as the Billing API holds them: the change form posts them back as expectedPacks, which ChangePacks compares
				// with the stored count. Only the proposed quantity is raised to the sellable minimum.
				var packs = status.Active ? status.Packs : 0;
				var minimum = Math.Max(pricing.MinimumPacks, seats?.MinimumPacks ?? pricing.MinimumPacks);
				var proposed = status.Active ? Math.Max(pricing.MinimumPacks, status.Packs) : minimum;
				view.Packs = new AddonPackView
				{
					Pricing = pricing,
					Packs = packs,
					ScheduledPacks = status.Active ? status.ScheduledPacks : null,
					EnabledSeats = seats?.EnabledSeats ?? 0,
					MinimumPacks = minimum,
					ProposedPacks = proposed,
					// The first purchase's preview is the Billing API's quote; null (no preview price) when it cannot answer.
					ProposedQuote = view.CanBuy ? await _billing.QuoteAsync(DepartmentId, proposed, minimum) : null,
					NextBillingUtc = status.Active ? status.PaidThroughUtc : null,
					CurrentMonthly = status.Active ? status.MonthlyAmount : 0m,
					NextMonthly = status.Active ? status.NextMonthlyAmount : 0m
				};
			}

			view.Links.Add(new AddonLink(AddonStrings["WorkforceProManageSeats"], Url.Action("Index", "WorkforceProSeats", new { Area = "User" })));
		}

		/// <summary>The Billing API's price of <paramref name="packs"/> packs against the packs in force, before anything is changed; 503 when it cannot answer.</summary>
		[HttpGet]
		public async Task<IActionResult> PreviewPacks(int packs)
		{
			if (!await OwnerAsync() && !await CanViewBillingAsync())
				return Forbid();

			var minimum = await _seats.GetMinimumPacksAsync(DepartmentId);
			var quote = await _billing.QuoteAsync(DepartmentId, packs, minimum);
			if (quote == null)
				return StatusCode(503);

			return Json(new
			{
				packs = quote.Packs,
				currentPacks = quote.CurrentPacks,
				seats = quote.Seats,
				currency = quote.Currency,
				nextMonthly = quote.NextMonthly,
				monthlyChange = quote.MonthlyChange,
				proratedNow = quote.ProratedNow,
				effectiveOn = quote.EffectiveOnUtc?.ToString("D", CultureInfo.CurrentUICulture),
				increase = quote.IsIncrease,
				decrease = quote.IsDecrease,
				refusal = quote.Refusal,
				minimumPacks = minimum
			});
		}

		/// <summary>
		/// Sets the pack quantity of a running subscription. An increase is applied and invoiced at once, prorated; a decrease is scheduled for
		/// the next billing date and never goes below the packs that seat the members with Workforce Pro switched on.
		/// </summary>
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> ChangePacks(int packs, int expectedPacks)
		{
			if (!await OwnerAsync())
				return Forbid();
			if (!await OfferedAsync())
				return RedirectToAction(nameof(Index), new { result = AddonBillingResults.PacksFailed });

			var outcome = AddonBillingResults.PacksFailed;
			try
			{
				var status = await StatusAsync();
				if (status?.Active == true && !status.Cancelled)
				{
					var current = status.Packs;
					var minimum = await _seats.GetMinimumPacksAsync(DepartmentId);
					// The Billing API prices and range-checks the change; Core adds its seat floor. No quote, no change.
					var quote = await _billing.QuoteAsync(DepartmentId, packs, minimum);
					if (quote?.Refusal == PackQuote.BelowEnabledSeats)
						outcome = AddonBillingResults.PacksBelowSeats;
					else if (quote != null && quote.Refusal == null && expectedPacks == current && packs != current)
					{
						var result = await _billing.ChangePacksAsync(DepartmentId, packs, expectedPacks);
						if (result?.Succeeded == true)
						{
							outcome = packs > current ? AddonBillingResults.PacksAdded : AddonBillingResults.PacksScheduled;
							_events.SendMessage(new AuditEvent
							{
								DepartmentId = DepartmentId,
								UserId = UserId,
								Type = AuditLogTypes.WorkforceProPacksChanged,
								Before = JsonConvert.SerializeObject(new { packs = current, monthly = quote.CurrentMonthly }),
								After = JsonConvert.SerializeObject(new { packs, monthly = quote.NextMonthly, scheduledFor = packs > current ? null : status.PaidThroughUtc, chargedNow = result.AmountChargedNow }),
								// The department's pack quantity: no member is the subject, so TargetUserId stays empty.
								IpAddress = RequestIp(),
								UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}".Trim(),
								ServerName = Environment.MachineName,
								Successful = true
							});
						}
					}
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Workforce Pro pack change failed for DepartmentId: {DepartmentId}");
				outcome = AddonBillingResults.PacksFailed;
			}

			return RedirectToAction(nameof(Index), new { result = outcome });
		}

		/// <summary>The caller's address for the audit row; null when it cannot be read (the pack change has already been made).</summary>
		private string RequestIp()
		{
			try { return Resgrid.Web.Helpers.IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; }
		}
	}
}
