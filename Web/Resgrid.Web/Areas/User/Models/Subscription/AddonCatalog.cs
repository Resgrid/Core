using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Config;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Subscription
{
	public enum AddonBillingPeriod
	{
		Monthly,
		Yearly
	}

	/// <summary>
	/// One purchasable add-on as the Subscription page and the add-on billing pages present it. Copy lives in the Addons resource
	/// under <c>{Key}Title</c>, <c>{Key}Tagline</c>, <c>{Key}Feature1..n</c> and <c>{Key}Note</c>; flat prices mirror resgrid.com/pricing.
	/// A pack add-on (the LMS, Workforce Pro) carries no price here at all: its schedule is the Billing API's, read from its status.
	/// </summary>
	public sealed class AddonDefinition
	{
		public PlanAddonTypes Type { get; init; }
		public string Key { get; init; }
		/// <summary>Font Awesome 4 icon class.</summary>
		public string Icon { get; init; }
		/// <summary>Public feature page under <see cref="UrlsConfig.HomeUrl"/>/features/.</summary>
		public string Slug { get; init; }
		/// <summary>Operator toggle that decides whether the add-on is offered to a department; null when it is always offered.</summary>
		public string FeatureFlag { get; init; }
		public AddonBillingPeriod Period { get; init; }
		/// <summary>Priced per 10-user pack rather than per department (the legacy Push-To-Talk item on the base subscription).</summary>
		public bool PerUserPack { get; init; }
		public int FeatureCount { get; init; }
		/// <summary>The flat price; null for a pack add-on, whose prices only the Billing API holds.</summary>
		public Func<decimal> StripeAmount { get; init; }
		public Func<decimal> PaddleAmount { get; init; }

		/// <summary>
		/// A pack add-on (R-L10, one billing path for the LMS and Workforce Pro): the department buys a quantity of packs on a graduated
		/// schedule the Billing API prices; the card and the billing page show the schedule its status sends, and no price without it.
		/// </summary>
		public bool IsPackAddon { get; init; }

		/// <summary>Members per pack for a pack add-on: entitlement (the seats a pack grants, Core config), not a price. Null for a flat add-on.</summary>
		public Func<int> PackSizeSource { get; init; }

		/// <summary>Members per pack (0 for a flat add-on).</summary>
		public int PackSize => PackSizeSource?.Invoke() ?? 0;

		public string TitleKey => Key + "Title";
		public string TaglineKey => Key + "Tagline";
		public string NoteKey => Key + "Note";
		public IEnumerable<string> FeatureKeys => Enumerable.Range(1, FeatureCount).Select(i => Key + "Feature" + i);
		public string LearnMoreUrl => (UrlsConfig.HomeUrl ?? "https://resgrid.com").TrimEnd('/') + "/features/" + Slug;
		/// <summary>
		/// The flat price the active payment provider charges: Paddle (EUR, EU cluster) or Stripe (USD). A pack add-on has none here (0);
		/// its pages read the Billing API's schedule instead and never draw this.
		/// </summary>
		public decimal Price => (AddonCatalog.UsesPaddle ? PaddleAmount : StripeAmount)?.Invoke() ?? 0m;
	}

	/// <summary>The add-ons in the order resgrid.com/pricing lists them.</summary>
	public static class AddonCatalog
	{
		public static readonly IReadOnlyList<AddonDefinition> All = new[]
		{
			new AddonDefinition
			{
				Type = PlanAddonTypes.PTT, Key = "Ptt", Icon = "fa-microphone", Slug = "push-to-talk", Period = AddonBillingPeriod.Monthly, PerUserPack = true,
				FeatureCount = 5, StripeAmount = () => PaymentProviderConfig.PttAddonStripeMonthlyAmount, PaddleAmount = () => PaymentProviderConfig.PttAddonPaddleMonthlyAmount
			},
			new AddonDefinition
			{
				Type = PlanAddonTypes.ReadinessPro, Key = "ReadinessPro", Icon = "fa-wrench", Slug = "readiness-pro", FeatureFlag = FeatureFlagKeys.MaintenanceWorkOrders,
				Period = AddonBillingPeriod.Monthly, FeatureCount = 5, StripeAmount = () => ReadinessProConfig.StripeMonthlyAmount, PaddleAmount = () => ReadinessProConfig.PaddleMonthlyAmount
			},
			new AddonDefinition
			{
				Type = PlanAddonTypes.BusinessOperations, Key = "BusinessOps", Icon = "fa-briefcase", Slug = "business-ops", FeatureFlag = FeatureFlagKeys.BusinessOperations,
				Period = AddonBillingPeriod.Monthly, FeatureCount = 5, StripeAmount = () => BusinessOperationsAddonConfig.StripeMonthlyAmount, PaddleAmount = () => BusinessOperationsAddonConfig.PaddleMonthlyAmount
			},
			new AddonDefinition
			{
				Type = PlanAddonTypes.IncidentBackOffice, Key = "IncidentBackOffice", Icon = "fa-sitemap", Slug = "incident-back-office", FeatureFlag = FeatureFlagKeys.IncidentBackOffice,
				Period = AddonBillingPeriod.Monthly, FeatureCount = 6, StripeAmount = () => IncidentBackOfficeAddonConfig.StripeMonthlyAmount, PaddleAmount = () => IncidentBackOfficeAddonConfig.PaddleMonthlyAmount
			},
			new AddonDefinition
			{
				Type = PlanAddonTypes.EnhancedAi, Key = "EnhancedAi", Icon = "fa-magic", Slug = "enhanced-ai", FeatureFlag = FeatureFlagKeys.AiEnhanced,
				Period = AddonBillingPeriod.Monthly, FeatureCount = 8, StripeAmount = () => AiAddonConfig.StripeMonthlyAmount, PaddleAmount = () => AiAddonConfig.PaddleMonthlyAmount
			},
			new AddonDefinition
			{
				// Sold only with an active paid entity plan (the Billing API refuses checkout otherwise; the billing page says why).
				Type = PlanAddonTypes.DedicatedNumber, Key = "DedicatedNumber", Icon = "fa-phone", Slug = "private-inbound-dispatch-number", FeatureFlag = FeatureFlagKeys.IntakeDedicatedNumber,
				Period = AddonBillingPeriod.Monthly, FeatureCount = 5, StripeAmount = () => DedicatedNumberAddonConfig.CurrentStripeMonthlyAmount, PaddleAmount = () => DedicatedNumberAddonConfig.CurrentPaddleMonthlyAmount
			},
			new AddonDefinition
			{
				// A pack add-on (protocols-training-knowledge-plan §17.4): 25-member packs, graduated, monthly only, no trial; sold only
				// with a paid base plan (the card rule below; §25.4a item 9). Its prices are the Billing API's (the card reads its status).
				// The copy never implies bundled course content: departments build their own courses or import ones they already have.
				Type = PlanAddonTypes.Lms, Key = "Lms", Icon = "fa-graduation-cap", Slug = "lms", FeatureFlag = FeatureFlagKeys.TrainingLms,
				Period = AddonBillingPeriod.Monthly, FeatureCount = 6, IsPackAddon = true, PackSizeSource = () => LmsAddonConfig.PackSize
			},
			new AddonDefinition
			{
				// The second pack add-on (shifts-scheduling-modernization-plan.md §7.2, D23): 25-member packs, graduated, monthly, no setup fee;
				// sold only with a paid base plan (the card rule below). Member wellness and workplace exposure since 2026-11-26. Priced by the Billing API.
				Type = PlanAddonTypes.WorkforcePro, Key = "WorkforcePro", Icon = "fa-id-badge", Slug = "workforce-pro", FeatureFlag = FeatureFlagKeys.WorkforcePro,
				// Six bullets: tasks, supervisor review, shift logs (SM10-SM12, 2026-11-29), exposure, injuries/clearances, seats.
				Period = AddonBillingPeriod.Monthly, FeatureCount = 6, IsPackAddon = true, PackSizeSource = () => WorkforceProAddonConfig.PackSize
			},
			new AddonDefinition
			{
				Type = PlanAddonTypes.ADP, Key = "Adp", Icon = "fa-shield", Slug = "advanced-data-protection", FeatureFlag = FeatureFlagKeys.DepartmentProtectedDataEnrollment,
				Period = AddonBillingPeriod.Yearly, FeatureCount = 5, StripeAmount = () => AdpAddonConfig.StripeYearlyAmount, PaddleAmount = () => AdpAddonConfig.PaddleYearlyAmount
			}
		};

		public static AddonDefinition Get(PlanAddonTypes type) => All.First(x => x.Type == type);

		/// <summary>Add-on checkout and currency follow the cluster's active payment provider, exactly as the Billing API prices them.</summary>
		public static bool UsesPaddle => PaymentProviderConfig.IsPaddleActive();

		public static string CurrencySymbol => UsesPaddle ? "€" : "$";
	}

	/// <summary>Whether one add-on is offered to, and held by, the current department.</summary>
	public sealed class AddonAvailability
	{
		public AddonDefinition Definition { get; init; }
		/// <summary>The add-on's operator toggle is on for the department (always true when it has none).</summary>
		public bool Offered { get; init; }
		/// <summary>The department holds a current, paid add-on interval.</summary>
		public bool Owned { get; init; }
		public bool Cancelled { get; init; }
		public DateTime? EndsOn { get; init; }

		/// <summary>Self-hosted server (G2): the add-on is included for every department; nothing to buy or manage.</summary>
		public bool IncludedOnThisServer { get; init; }

		/// <summary>Self-hosted server (G2): the add-on needs a service Resgrid hosts (or a profile not built yet), so it is listed as unavailable.</summary>
		public bool HostedOnly { get; init; }

		/// <summary>
		/// Cards are shown to buy only when the toggle is on and the department is on a paid plan; a held add-on is always shown so it
		/// can still be managed or cancelled after its toggle is switched off.
		/// </summary>
		public bool IsVisible(bool hasPaidPlan) => IncludedOnThisServer || HostedOnly || Owned || (Offered && hasPaidPlan);
	}
}
