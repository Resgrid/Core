using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>Whether a department holds an add-on now.</summary>
	public enum AddonEntitlementStates
	{
		NotEntitled = 0,
		Entitled = 1,
		/// <summary>Billing could not answer (no add-on plan rows, or no payment list). Each gate keeps its own reading of unknown.</summary>
		Unknown = 2
	}

	/// <summary>What decided the answer.</summary>
	public enum AddonEntitlementSources
	{
		None = 0,
		/// <summary>A live PaymentAddons window from the Billing API (hosted).</summary>
		Billing = 1,
		/// <summary>Self-hosted entitlement mode (SystemBehaviorConfig.SelfHostedEntitlements): included on this server, no billing.</summary>
		SelfHosted = 2
	}

	/// <summary>How an add-on stands on a self-hosted server (industrial-ert-self-hosted-gap-plan.md G2 eligibility table).</summary>
	public enum SelfHostedAddonAvailability
	{
		/// <summary>Relies on a system Resgrid pays for or manages; never on a self-hosted server.</summary>
		HostedOnly = 0,
		/// <summary>Included for every department.</summary>
		Included = 1,
		/// <summary>Included, and works once the operator configures what it needs (Enhanced AI: a reviewed model on the site's own server).</summary>
		IncludedWithPrerequisite = 2,
		/// <summary>Eligible by decision, but the self-hosted profile is not built yet (ADP: AO4, the site's own key service).</summary>
		NotYetAvailable = 3
	}

	/// <summary>Reason codes carried by <see cref="AddonEntitlement.Reason"/>. Stable strings: tests and diagnostics read them.</summary>
	public static class AddonEntitlementReasons
	{
		public const string NoDepartment = "NoDepartment";
		/// <summary>Billing is not configured and self-hosted mode is off: no add-on (the open-source default before G2).</summary>
		public const string BillingUnconfigured = "BillingUnconfigured";
		public const string NoAddonPlans = "NoAddonPlans";
		public const string BillingUnavailable = "BillingUnavailable";
		public const string NoActivePayment = "NoActivePayment";
		public const string ActivePayment = "ActivePayment";
		public const string IncludedOnThisServer = "IncludedOnThisServer";
		/// <summary>Self-hosted mode, an add-on that relies on a Resgrid-paid system.</summary>
		public const string HostedOnly = "HostedOnly";
		/// <summary>Self-hosted mode, an eligible add-on whose self-hosted profile is not built yet.</summary>
		public const string NotYetAvailable = "NotYetAvailable";
		/// <summary>Self-hosted mode, Enhanced AI restricted by AiConfig.SelfHostedDepartmentIds to other departments.</summary>
		public const string DepartmentNotListed = "DepartmentNotListed";
	}

	/// <summary>One answer from <see cref="Services.IAddonEntitlementService"/>.</summary>
	public sealed class AddonEntitlement
	{
		public PlanAddonTypes Addon { get; init; }
		public AddonEntitlementStates State { get; init; }
		public AddonEntitlementSources Source { get; init; }
		public string Reason { get; init; }

		/// <summary>The live billing row that entitles the department (Billing source only; the latest-ending one).</summary>
		public PaymentAddon Payment { get; init; }

		/// <summary>True for the self-hosted source: no pack, seat or quantity limit applies.</summary>
		public bool Unlimited { get; init; }

		public bool IsEntitled => State == AddonEntitlementStates.Entitled;

		public bool IsUnknown => State == AddonEntitlementStates.Unknown;

		public bool IsSelfHosted => Source == AddonEntitlementSources.SelfHosted;

		/// <summary>True, false, or null when billing could not answer.</summary>
		public bool? AsTriState => State switch
		{
			AddonEntitlementStates.Entitled => true,
			AddonEntitlementStates.Unknown => null,
			_ => false
		};

		public static AddonEntitlement NotEntitled(PlanAddonTypes addon, string reason, AddonEntitlementSources source = AddonEntitlementSources.None) =>
			new AddonEntitlement { Addon = addon, State = AddonEntitlementStates.NotEntitled, Source = source, Reason = reason };

		public static AddonEntitlement Unknown(PlanAddonTypes addon, string reason) =>
			new AddonEntitlement { Addon = addon, State = AddonEntitlementStates.Unknown, Source = AddonEntitlementSources.Billing, Reason = reason };

		public static AddonEntitlement FromBilling(PlanAddonTypes addon, PaymentAddon payment) =>
			new AddonEntitlement
			{
				Addon = addon,
				State = AddonEntitlementStates.Entitled,
				Source = AddonEntitlementSources.Billing,
				Reason = AddonEntitlementReasons.ActivePayment,
				Payment = payment
			};

		public static AddonEntitlement IncludedOnThisServer(PlanAddonTypes addon) =>
			new AddonEntitlement
			{
				Addon = addon,
				State = AddonEntitlementStates.Entitled,
				Source = AddonEntitlementSources.SelfHosted,
				Reason = AddonEntitlementReasons.IncludedOnThisServer,
				Unlimited = true
			};
	}

	/// <summary>
	/// The self-hosted eligibility of every add-on (industrial-ert-self-hosted-gap-plan.md G2; owner decision 2026-11-26: free on
	/// self-hosted unless it relies on a paid external system Resgrid pays for or manages). Static on purpose: what is included is a
	/// product decision, not operator configuration. An add-on missing from the map is hosted-only (fail closed).
	/// </summary>
	public static class SelfHostedAddonEligibility
	{
		private static readonly IReadOnlyDictionary<PlanAddonTypes, SelfHostedAddonAvailability> Map =
			new Dictionary<PlanAddonTypes, SelfHostedAddonAvailability>
			{
				// The site runs the VoIP server; PTT is already free through the synthesized SYSTEM payment (VoiceService).
				[PlanAddonTypes.PTT] = SelfHostedAddonAvailability.Included,
				// Needs the Protected Data Broker and an OpenBao Transit run by the site (AO4); Resgrid's own KMS is never offered.
				[PlanAddonTypes.ADP] = SelfHostedAddonAvailability.NotYetAvailable,
				[PlanAddonTypes.ReadinessPro] = SelfHostedAddonAvailability.Included,
				// Stripe Connect pay links (Payments.StripeConnect) stay off: they use Resgrid's platform account.
				[PlanAddonTypes.BusinessOperations] = SelfHostedAddonAvailability.Included,
				// Only on the operator's own model; Resgrid's inference pool and free allowance never apply.
				[PlanAddonTypes.EnhancedAi] = SelfHostedAddonAvailability.IncludedWithPrerequisite,
				[PlanAddonTypes.IncidentBackOffice] = SelfHostedAddonAvailability.Included,
				// Numbers bought and held on Resgrid's Twilio account (a site-owned-number variant is decision ERT-D3 / AO6).
				[PlanAddonTypes.DedicatedNumber] = SelfHostedAddonAvailability.HostedOnly,
				[PlanAddonTypes.WorkforcePro] = SelfHostedAddonAvailability.Included,
				[PlanAddonTypes.Lms] = SelfHostedAddonAvailability.Included
			};

		/// <summary>
		/// The seat figure a pack add-on reports on a self-hosted server, where seats are not limited (every active member holds one). Large
		/// enough never to bind, small enough that seats × percentages (the LMS external-learner fair use) never overflow an int.
		/// </summary>
		public const int UnlimitedSeats = 1_000_000;

		/// <summary>The whole packs that make <see cref="UnlimitedSeats"/> for a pack size.</summary>
		public static int UnlimitedPacks(int packSize) => UnlimitedSeats / System.Math.Max(1, packSize);

		public static SelfHostedAddonAvailability For(PlanAddonTypes addon) =>
			Map.TryGetValue(addon, out var availability) ? availability : SelfHostedAddonAvailability.HostedOnly;

		/// <summary>Entitled on a self-hosted server (included, or included once its prerequisite is configured).</summary>
		public static bool IsIncluded(PlanAddonTypes addon) =>
			For(addon) is SelfHostedAddonAvailability.Included or SelfHostedAddonAvailability.IncludedWithPrerequisite;

		public static IReadOnlyDictionary<PlanAddonTypes, SelfHostedAddonAvailability> All => Map;
	}
}
