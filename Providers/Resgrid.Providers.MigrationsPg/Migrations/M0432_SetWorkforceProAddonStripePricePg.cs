using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// Postgres twin of M0432_SetWorkforceProAddonStripePrice: the live Stripe graduated price of the Workforce Pro add-on (product
	/// prod_VihpvIKFPF0nhW) on its planaddons row, only while externalid is still empty. Down clears it only if it is still this price.
	/// </summary>
	[Migration(432)]
	public class M0432_SetWorkforceProAddonStripePricePg : Migration
	{
		private const string WorkforceProAddonId = "65516545-bf65-47ce-9e3a-abaf18409d88";

		public const string StripePriceId = "price_0UhGPqqJFDZJcnkVSJ3ZA8xN";

		public override void Up()
		{
			Execute.Sql(
				"UPDATE planaddons SET externalid = '" + StripePriceId + "' " +
				"WHERE planaddonid = '" + WorkforceProAddonId + "' AND (externalid IS NULL OR externalid = '');");
		}

		public override void Down()
		{
			Execute.Sql(
				"UPDATE planaddons SET externalid = '' " +
				"WHERE planaddonid = '" + WorkforceProAddonId + "' AND externalid = '" + StripePriceId + "';");
		}
	}
}
