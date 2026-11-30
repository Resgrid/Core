namespace Resgrid.Config
{
	/// <summary>
	/// Workforce Pro add-on (PlanAddonTypes.WorkforcePro = 8; shifts-scheduling-modernization-plan.md §7.2, decision D23): a pack add-on sold
	/// per 25-member pack, monthly only, no setup fee. Seats are members a manager switched Workforce Pro on for, so a combination department
	/// pays only for the members who use it. Since 2026-11-26 it holds member wellness and workplace exposure (the exposure log, exposure
	/// cases, injuries and medical clearances). Only entitlement lives here: the catalog row, the seats a pack grants, the floor a row
	/// without a quantity grants, and the dunning grace. Pricing (the graduated tiers, their amounts, the most packs sold online and every
	/// total or proration) is the Billing API's alone (int-CommonApis PackAddonBillingConfig.WorkforcePro*, owner 2026-11-29): Core shows
	/// the schedule and the quotes its WorkforceProBilling Status and Quote send, and no price without them. The Billing API reads PackSize
	/// and MinimumPacks from here so the seats billed always equal the seats granted. Environment keys: RESGRID:WorkforceProAddonConfig:&lt;Field&gt;.
	/// </summary>
	public static class WorkforceProAddonConfig
	{
		/// <summary>Fixed PlanAddons row id (the Workforce Pro migration) so every data center's catalog row matches.</summary>
		public const string PlanAddonId = "65516545-bf65-47ce-9e3a-abaf18409d88";

		/// <summary>Members per pack (§7.2, the same pack size as the LMS): a pack grants this many seats.</summary>
		public static int PackSize = 25;

		/// <summary>The floor: one pack, the packs a running row without a quantity grants.</summary>
		public static int MinimumPacks = 1;

		/// <summary>
		/// Days a renewal that failed (renewal on, not cancelled, not refunded) keeps Workforce Pro working past the end of its paid month
		/// while the provider retries the card: the LMS's dunning grace (LmsAddonConfig.DunningGraceDays, lapse rule 13) and the platform's
		/// monthly renewal grace (PlanAddon.GetEndDateFromNow's monthly + 7 days). Owner 2026-11-26. A cancelled renewal ends at its
		/// paid-through date, and a refunded or charged-back interval ends at once; after that wellness is read-only.
		/// </summary>
		public static int DunningGraceDays = 7;
	}
}
