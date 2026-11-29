using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Sets the live Stripe graduated price of the Workforce Pro add-on (PlanAddonTypes 8, product prod_VihpvIKFPF0nhW, set 2026-11-29) on
	/// its PlanAddons row (M0422 seeded ExternalId empty, so checkout failed closed). Writes only when ExternalId is still empty, so an
	/// operator's own value is never overwritten. The test-mode price (TestExternalId) stays empty until a Stripe test-mode price exists.
	/// Down clears it only if it is still this price. The Billing API (int-CommonApis) still checks the price against the schedule before
	/// every checkout (monthly, tiered graduated, $119 packs 1-4 / $79 packs 5-20 / $49 packs 21+, no trial).
	/// </summary>
	[Migration(432)]
	public class M0432_SetWorkforceProAddonStripePrice : Migration
	{
		private const string WorkforceProAddonId = "65516545-bf65-47ce-9e3a-abaf18409d88";

		/// <summary>Live Stripe price: monthly, tiered graduated, $119 packs 1-4 / $79 packs 5-20 / $49 packs 21+.</summary>
		public const string StripePriceId = "price_0UhGPqqJFDZJcnkVSJ3ZA8xN";

		public override void Up()
		{
			Execute.Sql(
				"UPDATE [PlanAddons] SET [ExternalId] = '" + StripePriceId + "' " +
				"WHERE [PlanAddonId] = '" + WorkforceProAddonId + "' AND ([ExternalId] IS NULL OR [ExternalId] = '');");
		}

		public override void Down()
		{
			Execute.Sql(
				"UPDATE [PlanAddons] SET [ExternalId] = '' " +
				"WHERE [PlanAddonId] = '" + WorkforceProAddonId + "' AND [ExternalId] = '" + StripePriceId + "';");
		}
	}
}
