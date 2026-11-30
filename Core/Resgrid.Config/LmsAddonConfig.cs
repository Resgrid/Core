namespace Resgrid.Config
{
	/// <summary>
	/// LMS add-on (PlanAddonTypes.Lms = 9; protocols-training-knowledge-plan §17.3, §17.4, decision 7): a pack add-on sold per 25-member
	/// pack, monthly only, no trial, no annual term. Only entitlement lives here: the catalog row, the seats a pack grants, the floor a
	/// row without a quantity grants, and the lapse graces. Pricing (the graduated tiers, their amounts, the most packs sold online and
	/// every total or proration) is the Billing API's alone (int-CommonApis PackAddonBillingConfig.Lms*, owner 2026-11-29): Core shows the
	/// schedule and the quotes its LmsBilling Status and Quote send, and no price without them. The Billing API reads PackSize and
	/// MinimumPacks from here so the seats billed always equal the seats granted. Environment keys: RESGRID:LmsAddonConfig:&lt;Field&gt;.
	/// </summary>
	public static class LmsAddonConfig
	{
		/// <summary>Fixed PlanAddons row id (M0351) so every data center's catalog row matches.</summary>
		public const string PlanAddonId = "7d4e2b91-3c58-4f0a-9e16-5b8a2c4d7f93";

		/// <summary>Members per pack (decision 7): a pack grants this many seats. Shared with Workforce Pro (Shifts plan §7), which reuses the pack billing path.</summary>
		public static int PackSize = 25;

		/// <summary>The floor: one pack (decision 7), the packs a running row without a quantity grants. The free baseline Training needs no pack.</summary>
		public static int MinimumPacks = 1;

		/// <summary>
		/// Lapse rule 13: days a renewal that failed (renewal on, not cancelled, not refunded) keeps the LMS working past the end of
		/// its paid month while the provider retries the card, before any lapse rule applies. Seven days is the grace the platform
		/// already gives a failed monthly renewal (PlanAddon.GetEndDateFromNow's monthly + 7 days; ADP's yearly arm is
		/// DataProtectionConfig.AddonAutomaticBillingGraceDays, 14). A cancelled renewal ends at its paid-through date, and a
		/// refunded or charged-back interval ends at once.
		/// </summary>
		public static int DunningGraceDays = 7;

		/// <summary>
		/// Lapse rule 12: after the add-on comes back, nothing paused becomes overdue or enforceable until this many days have passed
		/// (default 14), on top of due dates shifted by the length of the lapse.
		/// </summary>
		public static int ReactivationGraceDays = 14;
	}
}
