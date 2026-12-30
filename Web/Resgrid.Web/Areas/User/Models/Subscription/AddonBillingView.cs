using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Subscription
{
	/// <summary>
	/// One add-on billing page (Readiness Pro, Business Ops, Incident Back Office, Enhanced AI, Dedicated Number). Every page shares this model and the
	/// _AddonBilling partial so they read and behave the same; the controller adds the add-on's own notes and links.
	/// </summary>
	public sealed class AddonBillingView
	{
		public AddonDefinition Addon { get; init; }
		public string Title { get; init; }
		public string Tagline { get; init; }
		public IReadOnlyList<string> Features { get; init; } = Array.Empty<string>();
		public string Note { get; init; }

		/// <summary>The department's managing member: the only identity that may buy or cancel.</summary>
		public bool IsOwner { get; init; }

		/// <summary>Billing status is shown to the managing member and to members who may manage the subscription.</summary>
		public bool CanViewBilling { get; init; }

		/// <summary>The add-on's operator toggle is on for the department.</summary>
		public bool Offered { get; init; }

		/// <summary>Null when billing is unavailable or the viewer may not see it.</summary>
		public AddonBillingStatusView Status { get; init; }

		/// <summary>The outcome a provider return URL reported: <c>complete</c> or <c>cancelled</c>; renewal outcomes too.</summary>
		public string Result { get; init; }

		/// <summary>How many times the page has refreshed itself while waiting for a completed checkout to reconcile.</summary>
		public int Attempt { get; init; }

		/// <summary>The pack quantity section of a pack add-on (the LMS, Workforce Pro); null for a flat add-on or while billing cannot answer.</summary>
		public AddonPackView Packs { get; set; }

		/// <summary>A pack add-on's price schedule as the Billing API sent it (the headline price and unit); null for a flat add-on or while billing cannot answer.</summary>
		public AddonPackPricing PackPricing { get; set; }

		public List<string> Notices { get; } = new List<string>();
		public List<string> Notes { get; } = new List<string>();
		public List<AddonSideNote> SideNotes { get; } = new List<AddonSideNote>();
		public List<AddonLink> Links { get; } = new List<AddonLink>();

		public bool Holds => Status != null && (Status.Active || Status.CanCancel);

		/// <summary>A completed checkout has returned but the provider webhook has not activated the add-on yet.</summary>
		public bool AwaitingActivation => Result == AddonBillingResults.Complete && Status != null && !Status.Active;

		public bool CanBuy => IsOwner && Offered && Status != null && Status.CheckoutAvailable && !Status.Active && !AwaitingActivation;

		/// <summary>The managing member may change the pack quantity of a running pack add-on.</summary>
		public bool CanChangePacks => IsOwner && Packs != null && Status != null && Status.Active && !Status.Cancelled;

		/// <summary>
		/// The checkout form can be offered: <see cref="CanBuy"/>, and for a pack add-on the Billing API's schedule is there (without it the form
		/// has no pack quantity and the checkout would be refused).
		/// </summary>
		public bool CanCheckout => CanBuy && (Addon == null || !Addon.IsPackAddon || Packs?.Pricing != null);

		/// <summary>A pack add-on the managing member could buy, but its price schedule is missing: the page says checkout is unavailable.</summary>
		public bool CheckoutUnpriced => CanBuy && !CanCheckout;

		public bool CanCancel => IsOwner && Status != null && Status.CanCancel && !Status.Cancelled;
	}

	public static class AddonBillingResults
	{
		public const string Complete = "complete";
		public const string Cancelled = "cancelled";
		public const string RenewalCancelled = "renewal-cancelled";
		public const string RenewalFailed = "renewal-failed";
		/// <summary>Packs were added and invoiced at once (prorated).</summary>
		public const string PacksAdded = "packs-added";
		/// <summary>A pack decrease was scheduled for the next billing date.</summary>
		public const string PacksScheduled = "packs-scheduled";
		/// <summary>The pack change could not be made.</summary>
		public const string PacksFailed = "packs-failed";
		/// <summary>A decrease would leave fewer seats than LMS-enabled members.</summary>
		public const string PacksBelowSeats = "packs-below-seats";

		/// <summary>The outcomes a billing page shows; anything else in the query string is ignored.</summary>
		public static bool IsKnown(string result) => result is Complete or Cancelled or RenewalCancelled or RenewalFailed or PacksAdded or PacksScheduled or PacksFailed or PacksBelowSeats;
	}

	/// <summary>
	/// A pack add-on's price schedule exactly as the Billing API's status sent it (Resgrid.Model <see cref="LmsBillingStatus"/>): pricing is
	/// the Billing API's alone, so the page lists these numbers and computes none. <see cref="From"/> answers null without a schedule, and
	/// the page then shows no price (never a fallback).
	/// </summary>
	public sealed class AddonPackPricing
	{
		public string Currency { get; init; }
		public string CurrencySymbol { get; init; }
		public int PackSize { get; init; }

		/// <summary>The fewest and the most packs sold (the quantity fields' range).</summary>
		public int MinimumPacks { get; init; }
		public int MaximumPacks { get; init; }

		public IReadOnlyList<PackBillingTier> Tiers { get; init; } = Array.Empty<PackBillingTier>();

		/// <summary>The headline price: the first pack's (the first tier's unit amount).</summary>
		public decimal FirstPackAmount => Tiers[0].UnitAmount;

		public static string SymbolFor(string currency) => string.Equals(currency, "EUR", StringComparison.OrdinalIgnoreCase) ? "€" : "$";

		public static AddonPackPricing From(LmsBillingStatus status)
		{
			if (status == null || string.IsNullOrWhiteSpace(status.Currency) || status.PackSize <= 0 || status.Tiers == null || status.Tiers.Count == 0 || status.Tiers.Any(t => t == null))
				return null;

			return new AddonPackPricing
			{
				Currency = status.Currency,
				CurrencySymbol = SymbolFor(status.Currency),
				PackSize = status.PackSize,
				MinimumPacks = status.MinimumPacks,
				MaximumPacks = status.MaximumPacks,
				Tiers = status.Tiers.OrderBy(t => t.FirstPack).ToList()
			};
		}
	}

	/// <summary>
	/// The pack quantity section of a pack add-on's billing page: packs in force (and scheduled), seats in use, the graduated tiers and
	/// this month's and next month's price. Every price is the Billing API's (its status, and its quote of the proposed quantity).
	/// </summary>
	public sealed class AddonPackView
	{
		public AddonPackPricing Pricing { get; init; }
		public string CurrencySymbol => Pricing?.CurrencySymbol;

		/// <summary>Packs in force now, as the Billing API holds them (0 before the first purchase); the change form's expectedPacks.</summary>
		public int Packs { get; init; }

		/// <summary>Packs from the next billing date when a decrease is scheduled.</summary>
		public int? ScheduledPacks { get; init; }

		/// <summary>Seat holders who are active members; a decrease never goes below the packs that seat them.</summary>
		public int EnabledSeats { get; init; }
		public int MinimumPacks { get; init; }

		/// <summary>The quantity the page proposes: the packs in force (at least the fewest sold), or the packs that seat the enabled members for a first purchase.</summary>
		public int ProposedPacks { get; init; }

		/// <summary>The Billing API's quote of <see cref="ProposedPacks"/> for a first purchase; null when held or when billing could not answer (no preview price).</summary>
		public PackQuote ProposedQuote { get; init; }

		public DateTime? NextBillingUtc { get; init; }

		/// <summary>What the provider bills now (the status's MonthlyAmount); 0 before the first purchase.</summary>
		public decimal CurrentMonthly { get; init; }

		/// <summary>What the next renewal bills (the status's NextMonthlyAmount, the scheduled decrease included).</summary>
		public decimal NextMonthly { get; init; }

		/// <summary>Seats the packs in force grant: entitlement (packs × members per pack), not a price.</summary>
		public int PurchasedSeats => Pricing == null ? 0 : Math.Max(0, Packs) * Pricing.PackSize;
		public int BillingPacks => ScheduledPacks ?? Packs;
	}

	/// <summary>The four Billing API add-on statuses share one shape; this is it, so the page is written once.</summary>
	public sealed class AddonBillingStatusView
	{
		public string Provider { get; init; }
		public string QuoteRevision { get; init; }
		public string Currency { get; init; }
		public decimal Amount { get; init; }
		public decimal? CurrentPeriodPaidAmount { get; init; }
		public string CurrentPeriodPaidCurrency { get; init; }
		public decimal? ContractedRenewalAmount { get; init; }
		public string ContractedRenewalCurrency { get; init; }
		public bool RenewalTermsUnknown { get; init; }
		public bool IsManualGrant { get; init; }
		public bool CheckoutAvailable { get; init; }
		public bool Active { get; init; }
		public bool CanCancel { get; init; }
		public bool Cancelled { get; init; }
		public DateTime? PaidThroughUtc { get; init; }

		/// <summary>Dedicated Number: most numbers a checkout can sell; 0 when it does not sell a quantity.</summary>
		public int MaximumQuantity { get; init; }

		public static AddonBillingStatusView From(ReadinessProBillingStatus s) => s == null ? null : new AddonBillingStatusView
		{
			Provider = s.Provider, Currency = s.Currency, Amount = s.MonthlyAmount, CheckoutAvailable = s.CheckoutAvailable, Active = s.Active,
			CanCancel = s.CanCancel, Cancelled = s.Cancelled, PaidThroughUtc = s.PaidThroughUtc
		};

		public static AddonBillingStatusView From(BusinessOperationsBillingStatus s) => s == null ? null : new AddonBillingStatusView
		{
			Provider = s.Provider, Currency = s.Currency, Amount = s.MonthlyAmount, CheckoutAvailable = s.CheckoutAvailable, Active = s.Active,
			CanCancel = s.CanCancel, Cancelled = s.Cancelled, PaidThroughUtc = s.PaidThroughUtc
		};

		public static AddonBillingStatusView From(IncidentBackOfficeBillingStatus s) => s == null ? null : new AddonBillingStatusView
		{
			Provider = s.Provider, Currency = s.Currency, Amount = s.MonthlyAmount, CheckoutAvailable = s.CheckoutAvailable, Active = s.Active,
			CanCancel = s.CanCancel, Cancelled = s.Cancelled, PaidThroughUtc = s.PaidThroughUtc
		};

		public static AddonBillingStatusView From(AiBillingStatus s) => s == null ? null : new AddonBillingStatusView
		{
			Provider = s.Provider, Currency = s.Currency, Amount = s.MonthlyAmount, CheckoutAvailable = s.CheckoutAvailable, Active = s.Active,
			CanCancel = s.CanCancel, Cancelled = s.Cancelled, PaidThroughUtc = s.PaidThroughUtc
		};

		public static AddonBillingStatusView From(DedicatedNumberBillingStatus s) => s == null ? null : new AddonBillingStatusView
		{
			Provider = s.Provider, Currency = s.Currency, Amount = s.MonthlyAmount, CheckoutAvailable = s.CheckoutAvailable, Active = s.Active,
			QuoteRevision = s.QuoteRevision,
			CurrentPeriodPaidAmount = s.CurrentPeriodPaidAmount, CurrentPeriodPaidCurrency = s.CurrentPeriodPaidCurrency,
			ContractedRenewalAmount = s.ContractedRenewalAmount, ContractedRenewalCurrency = s.ContractedRenewalCurrency,
			RenewalTermsUnknown = s.RenewalTermsUnknown, IsManualGrant = s.IsManualGrant, MaximumQuantity = s.MaximumQuantity,
			CanCancel = s.CanCancel, Cancelled = s.Cancelled, PaidThroughUtc = s.PaidThroughUtc
		};

		/// <summary>The LMS is sold only with a paid base plan (§25.4a item 9): without one, checkout is not offered.</summary>
		public static AddonBillingStatusView From(LmsBillingStatus s) => s == null ? null : new AddonBillingStatusView
		{
			Provider = s.Provider, Currency = s.Currency, Amount = s.MonthlyAmount, CheckoutAvailable = s.CheckoutAvailable && s.HasEntityPlan, Active = s.Active,
			CanCancel = s.CanCancel, Cancelled = s.Cancelled, PaidThroughUtc = s.PaidThroughUtc
		};
	}

	/// <summary>A started provider checkout: a Stripe Checkout URL or a Paddle transaction id.</summary>
	public sealed record AddonCheckoutStart(string Provider, string Url, string TransactionId, bool QuoteChanged = false);

	public sealed record AddonLink(string Label, string Url, bool External = false);

	public sealed record AddonSideNote(string Title, string Text);
}
