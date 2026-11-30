using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Subscription;

namespace Resgrid.Tests.LmsBilling
{
	/// <summary>
	/// The LMS card on the shared add-on billing page (§17.3 billing, R-L10): offered only with the operator toggle and sold only
	/// with a paid base plan; a pack quantity with the price shown before any change; adding packs goes to the Billing API at once,
	/// removing them is scheduled and never below the LMS-enabled members; only the managing member may change anything. Every price is
	/// the Billing API's (owner, 2026-11-29): the page shows its status's schedule and totals and its quotes as sent, so these tests feed
	/// deliberately odd numbers and assert they come through unchanged, and that no price is shown without them.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class LmsBillingControllerTests
	{
		private const int DepartmentId = 81;
		private const string OwnerId = "owner";

		private Mock<ILmsBillingService> _billing;
		private Mock<ILmsSeatService> _seats;
		private Mock<IEventAggregator> _events;
		private Mock<IFeatureToggleService> _flags;
		private LmsBillingStatus _status;

		[TearDown]
		public void TearDown()
		{
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		private static IStringLocalizer<T> Strings<T>()
		{
			var localizer = new Mock<IStringLocalizer<T>>();
			localizer.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			return localizer.Object;
		}

		private LmsBillingController Build(string userId, bool offered, LmsBillingStatus status, int enabledSeats = 0, bool canManageSubscription = false)
		{
			_status = status;
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, ManagingUserId = OwnerId });
			departments.Setup(x => x.GetDepartmentMemberAsync(userId, DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentMember { DepartmentId = DepartmentId, UserId = userId });

			var authorization = new Mock<Resgrid.Model.Services.IAuthorizationService>();
			authorization.Setup(x => x.CanUserManageSubscriptionAsync(It.IsAny<string>(), DepartmentId)).ReturnsAsync(canManageSubscription);

			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(x => x.EvaluateFreshAsync(FeatureFlagKeys.TrainingLms, DepartmentId))
				.ReturnsAsync(new FeatureFlagEvaluation { Key = FeatureFlagKeys.TrainingLms, IsEnabled = offered });

			_billing = new Mock<ILmsBillingService>();
			_billing.Setup(x => x.GetAsync(DepartmentId)).ReturnsAsync(() => _status);
			// The Billing API's quote: Core only adds its seat floor; the figures are the API's (odd on purpose, nothing here computes them).
			_billing.Setup(x => x.QuoteAsync(DepartmentId, It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync((int department, int packs, int minimum) => Quote(_status?.Active == true ? _status.Packs : 0, packs, minimum));
			_seats = new Mock<ILmsSeatService>();
			var minimumForSeats = Math.Max(1, (int)Math.Ceiling(enabledSeats / 25d));
			_seats.Setup(x => x.GetMinimumPacksAsync(DepartmentId)).ReturnsAsync(minimumForSeats);
			_seats.Setup(x => x.GetSummaryAsync(DepartmentId)).ReturnsAsync(new LmsSeatSummary
			{
				State = status?.Active == true ? LmsSubscriptionStates.Active : LmsSubscriptionStates.None,
				PurchasedPacks = status?.Packs ?? 0, PackSize = 25, EnabledSeats = enabledSeats, MinimumPacks = minimumForSeats
			});
			_events = new Mock<IEventAggregator>();

			var httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, userId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

			return new LmsBillingController(_billing.Object, _seats.Object, _events.Object, departments.Object, authorization.Object, _flags.Object,
				Strings<Resgrid.Localization.Areas.User.Addons.Addons>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext },
				Url = Mock.Of<IUrlHelper>()
			};
		}

		/// <summary>A quote as the Billing API answers one, with refusal codes it owns; the amounts are stand-ins tagged by the quantity.</summary>
		private static PackQuote Quote(int current, int packs, int minimumForSeats) => new PackQuote
		{
			Currency = "USD", CurrentPacks = current, Packs = packs, Seats = packs * 25, CurrentMonthly = 1000m + current, NextMonthly = 1000m + packs,
			MonthlyChange = packs - current, ProratedNow = packs > current ? 0.5m * (packs - current) : 0m, IsIncrease = packs > current, IsDecrease = packs < current,
			EffectiveOnUtc = DateTime.UtcNow,
			Refusal = packs < 1 ? PackQuote.BelowMinimum : packs > 400 ? PackQuote.AboveMaximum : packs < current && packs < minimumForSeats ? PackQuote.BelowEnabledSeats : null
		};

		/// <summary>The schedule the Billing API's status carries (any numbers: Core shows them as sent).</summary>
		private static LmsBillingStatus Priced(LmsBillingStatus status)
		{
			status.Currency ??= "USD";
			status.PackSize = 25; status.MinimumPacks = 1; status.MaximumPacks = 400;
			status.Tiers = new List<PackBillingTier>
			{
				new PackBillingTier { FirstPack = 1, LastPack = 4, UnitAmount = 81m },
				new PackBillingTier { FirstPack = 5, LastPack = 20, UnitAmount = 47m },
				new PackBillingTier { FirstPack = 21, UnitAmount = 23m }
			};
			return status;
		}

		private static LmsBillingStatus NotHeld(bool hasPlan = true) => Priced(new LmsBillingStatus
			{ Provider = "Stripe", Currency = "USD", CheckoutAvailable = true, HasEntityPlan = hasPlan, MonthlyAmount = 81m });

		private static LmsBillingStatus Held(int packs, int? scheduled = null) => Priced(new LmsBillingStatus
		{
			Provider = "Stripe", Currency = "USD", CheckoutAvailable = true, HasEntityPlan = true, Active = true, CanCancel = true, Packs = packs,
			ScheduledPacks = scheduled, PeriodStartUtc = DateTime.UtcNow.AddDays(-15), PaidThroughUtc = DateTime.UtcNow.AddDays(15),
			MonthlyAmount = 700m + packs, NextMonthlyAmount = 700m + (scheduled ?? packs)
		});

		private static AddonBillingView ViewOf(IActionResult result) =>
			result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<AddonBillingView>().Subject;

		[Test]
		public async Task Without_the_operator_toggle_the_lms_is_not_offered()
		{
			var controller = Build(OwnerId, offered: false, NotHeld());

			(await controller.Index()).Should().BeOfType<RedirectToActionResult>().Which.ControllerName.Should().Be("Subscription");
		}

		[Test]
		public async Task Without_a_paid_base_plan_the_lms_cannot_be_bought()
		{
			var controller = Build(OwnerId, offered: true, NotHeld(hasPlan: false));

			var view = ViewOf(await controller.Index());

			view.CanBuy.Should().BeFalse("the LMS is sold only with a paid base plan (§25.4a item 9)");
			view.Notices.Should().Contain("LmsRequiresPaidPlan");

			controller.ControllerContext.HttpContext.Request.ContentType = "application/x-www-form-urlencoded";
			controller.ControllerContext.HttpContext.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["packs"] = "2" });
			(await controller.Checkout()).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(503);
			_billing.Verify(x => x.BeginCheckoutAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task A_first_purchase_proposes_the_packs_that_seat_the_enabled_members_and_checks_out_that_quantity()
		{
			var controller = Build(OwnerId, offered: true, NotHeld(), enabledSeats: 30);

			var view = ViewOf(await controller.Index());

			view.CanBuy.Should().BeTrue();
			view.Packs.Should().NotBeNull();
			view.Packs.Packs.Should().Be(0);
			view.Packs.ProposedPacks.Should().Be(2);
			view.Packs.ProposedQuote.NextMonthly.Should().Be(1002m, "the first purchase's preview is the Billing API's quote of the proposed packs");
			_billing.Verify(x => x.QuoteAsync(DepartmentId, 2, 2), Times.Once);

			_billing.Setup(x => x.BeginCheckoutAsync(DepartmentId, 2)).ReturnsAsync(new LmsBillingCheckout { Provider = "Stripe", Url = "https://checkout.stripe.com/c/pay/cs_test_1" });
			controller.ControllerContext.HttpContext.Request.ContentType = "application/x-www-form-urlencoded";
			controller.ControllerContext.HttpContext.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["packs"] = "2" });
			(await controller.Checkout()).Should().BeOfType<JsonResult>();
			_billing.Verify(x => x.BeginCheckoutAsync(DepartmentId, 2), Times.Once);
		}

		[Test]
		public async Task Checkout_quantities_outside_the_billing_apis_range_are_not_sent()
		{
			var controller = Build(OwnerId, offered: true, NotHeld());

			controller.ControllerContext.HttpContext.Request.ContentType = "application/x-www-form-urlencoded";
			controller.ControllerContext.HttpContext.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["packs"] = "401" });
			(await controller.Checkout()).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(503);
			_billing.Verify(x => x.BeginCheckoutAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task A_held_lms_shows_its_packs_seats_and_the_billing_apis_prices()
		{
			var controller = Build(OwnerId, offered: true, Held(3, scheduled: 2), enabledSeats: 40);

			var view = ViewOf(await controller.Index());

			view.CanChangePacks.Should().BeTrue();
			view.Packs.Packs.Should().Be(3);
			view.Packs.PurchasedSeats.Should().Be(75);
			view.Packs.EnabledSeats.Should().Be(40);
			view.Packs.CurrentMonthly.Should().Be(703m, "the status's MonthlyAmount, as sent");
			view.Packs.NextMonthly.Should().Be(702m, "the status's NextMonthlyAmount: a decrease to 2 packs is scheduled");
			view.Packs.MinimumPacks.Should().Be(2);
			view.Packs.ProposedQuote.Should().BeNull("only a first purchase previews before the field changes");
			view.PackPricing.FirstPackAmount.Should().Be(81m, "the headline is the Billing API's first tier");
			view.PackPricing.Tiers.Select(t => (t.FirstPack, t.LastPack, t.UnitAmount)).Should().Equal((1, 4, 81m), (5, 20, 47m), (21, (int?)null, 23m));
			view.PackPricing.MaximumPacks.Should().Be(400);
			view.Packs.CurrencySymbol.Should().Be("$");
		}

		[Test]
		public async Task Without_the_billing_api_no_price_is_shown()
		{
			var controller = Build(OwnerId, offered: true, status: null, enabledSeats: 30);
			_billing.Setup(x => x.QuoteAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync((PackQuote)null);

			var view = ViewOf(await controller.Index());

			view.PackPricing.Should().BeNull("there is no fallback price in Core");
			view.Packs.Should().BeNull();
			view.Status.Should().BeNull();
			(await controller.PreviewPacks(3)).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);

			// A status that carries no schedule is no price either.
			_status = new LmsBillingStatus { Provider = "Stripe", Currency = "USD", CheckoutAvailable = true, HasEntityPlan = true };
			var unpriced = ViewOf(await Build(OwnerId, offered: true, _status).Index());
			unpriced.PackPricing.Should().BeNull();
			unpriced.Packs.Should().BeNull();
		}

		[Test]
		public async Task The_price_of_a_quantity_change_is_the_billing_apis_quote_previewed_before_anything_changes()
		{
			var controller = Build(OwnerId, offered: true, Held(3));

			var json = JObject.FromObject((await controller.PreviewPacks(5)).Should().BeOfType<JsonResult>().Subject.Value);

			((decimal)json["nextMonthly"]).Should().Be(1005m);
			((decimal)json["monthlyChange"]).Should().Be(2m);
			((bool)json["increase"]).Should().BeTrue();
			((decimal)json["proratedNow"]).Should().Be(1m);
			((string)json["currency"]).Should().Be("USD");
			json["refusal"].Type.Should().Be(JTokenType.Null);
			((int)json["minimumPacks"]).Should().Be(1, "the seat floor Core sent with the quote");
			_billing.Verify(x => x.QuoteAsync(DepartmentId, 5, 1), Times.Once);
			_billing.Verify(x => x.ChangePacksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task Adding_packs_is_sent_to_the_billing_api_with_the_quantity_seen_and_audited()
		{
			var controller = Build(OwnerId, offered: true, Held(3));
			_billing.Setup(x => x.ChangePacksAsync(DepartmentId, 5, 3)).ReturnsAsync(new LmsPackChangeResult { Succeeded = true, Packs = 5, AmountChargedNow = 64m });

			var result = await controller.ChangePacks(5, 3);

			result.Should().BeOfType<RedirectToActionResult>().Which.RouteValues["result"].Should().Be(AddonBillingResults.PacksAdded);
			_billing.Verify(x => x.ChangePacksAsync(DepartmentId, 5, 3), Times.Once);
			_events.Verify(x => x.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.LmsPacksChanged && a.UserId == OwnerId &&
				a.Before.Contains("1003") && a.After.Contains("1005"))), Times.Once, "the audit records the Billing API's monthly figures");
		}

		[Test]
		public async Task Removing_packs_is_scheduled_and_never_below_the_lms_enabled_members()
		{
			var controller = Build(OwnerId, offered: true, Held(5), enabledSeats: 60);

			(await controller.ChangePacks(2, 5)).Should().BeOfType<RedirectToActionResult>().Which.RouteValues["result"].Should().Be(AddonBillingResults.PacksBelowSeats);
			_billing.Verify(x => x.QuoteAsync(DepartmentId, 2, 3), Times.Once, "Core sends its seat floor; the Billing API's quote refuses below it");
			_billing.Verify(x => x.ChangePacksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);

			_billing.Setup(x => x.ChangePacksAsync(DepartmentId, 3, 5)).ReturnsAsync(new LmsPackChangeResult { Succeeded = true, Packs = 5, ScheduledPacks = 3 });
			(await controller.ChangePacks(3, 5)).Should().BeOfType<RedirectToActionResult>().Which.RouteValues["result"].Should().Be(AddonBillingResults.PacksScheduled);
		}

		[Test]
		public async Task A_stale_page_a_failed_quote_or_a_failed_billing_call_changes_nothing()
		{
			var controller = Build(OwnerId, offered: true, Held(3));

			(await controller.ChangePacks(5, 4)).Should().BeOfType<RedirectToActionResult>().Which.RouteValues["result"].Should().Be(AddonBillingResults.PacksFailed);
			_billing.Verify(x => x.ChangePacksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);

			_billing.Setup(x => x.ChangePacksAsync(DepartmentId, 5, 3)).ReturnsAsync((LmsPackChangeResult)null);
			(await controller.ChangePacks(5, 3)).Should().BeOfType<RedirectToActionResult>().Which.RouteValues["result"].Should().Be(AddonBillingResults.PacksFailed);

			_billing.Setup(x => x.QuoteAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync((PackQuote)null);
			_billing.Invocations.Clear();
			(await controller.ChangePacks(5, 3)).Should().BeOfType<RedirectToActionResult>().Which.RouteValues["result"].Should().Be(AddonBillingResults.PacksFailed);
			_billing.Verify(x => x.ChangePacksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never, "no quote from the Billing API, no change");
			_events.Verify(x => x.SendMessage(It.IsAny<AuditEvent>()), Times.Never);
		}

		[Test]
		public async Task Only_the_managing_member_may_change_packs()
		{
			var controller = Build("officer", offered: true, Held(3), canManageSubscription: true);

			(await controller.ChangePacks(5, 3)).Should().BeOfType<ForbidResult>();
			(await controller.PreviewPacks(5)).Should().BeOfType<JsonResult>("members who manage the subscription may see prices");
			ViewOf(await controller.Index()).CanChangePacks.Should().BeFalse();
			_billing.Verify(x => x.ChangePacksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task Pack_outcomes_are_shown_and_unknown_results_ignored()
		{
			var controller = Build(OwnerId, offered: true, Held(3));

			ViewOf(await controller.Index(AddonBillingResults.PacksScheduled)).Result.Should().Be(AddonBillingResults.PacksScheduled);
			ViewOf(await controller.Index("<script>")).Result.Should().BeNull();
		}

		/// <summary>PR #596 round 2 (R2-20): a subscription holding fewer packs than the Billing API now sells posts its stored count, so its change is not refused as stale.</summary>
		[Test]
		public async Task Pr596ForkD_a_subscription_below_the_sellable_minimum_posts_its_stored_packs_and_can_be_changed()
		{
			var held = Held(2);
			held.MinimumPacks = 3; // the Billing API's floor rose after this subscription was bought
			var controller = Build(OwnerId, offered: true, held);

			var view = ViewOf(await controller.Index());
			view.CanChangePacks.Should().BeTrue();
			view.Packs.Packs.Should().Be(2, "the change form posts the stored count back as expectedPacks");
			view.Packs.PurchasedSeats.Should().Be(50);
			view.Packs.ProposedPacks.Should().Be(3, "the proposed quantity starts inside the range sold");

			_billing.Setup(x => x.ChangePacksAsync(DepartmentId, 4, 2)).ReturnsAsync(new LmsPackChangeResult { Succeeded = true, Packs = 4, AmountChargedNow = 12m });
			(await controller.ChangePacks(4, view.Packs.Packs)).Should().BeOfType<RedirectToActionResult>().Which.RouteValues["result"].Should().Be(AddonBillingResults.PacksAdded);
			_billing.Verify(x => x.ChangePacksAsync(DepartmentId, 4, 2), Times.Once);
		}

		/// <summary>PR #596 round 2 (R2-21): without the Billing API's schedule the pack checkout has no quantity, so it is not offered and the page says checkout is unavailable.</summary>
		[Test]
		public async Task Pr596ForkD_without_a_price_schedule_the_lms_checkout_is_not_offered()
		{
			var unpriced = ViewOf(await Build(OwnerId, offered: true, new LmsBillingStatus { Provider = "Stripe", Currency = "USD", CheckoutAvailable = true, HasEntityPlan = true }).Index());
			unpriced.CanBuy.Should().BeTrue("the Billing API reports checkout open");
			unpriced.Packs.Should().BeNull();
			unpriced.CanCheckout.Should().BeFalse("the form would post no pack quantity and the checkout would be refused");
			unpriced.CheckoutUnpriced.Should().BeTrue();

			var priced = ViewOf(await Build(OwnerId, offered: true, NotHeld()).Index());
			priced.CanCheckout.Should().BeTrue();
			priced.CheckoutUnpriced.Should().BeFalse();
		}
	}
}
