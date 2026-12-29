using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0515_AddMultipleDispatchNumbers: drops ux_departmentphonenumbers_departmentheld and adds
	/// intakechannels.description, dedicatednumberbillingaccounts.checkoutquantity and .scheduledquantity. Down puts the one-number index
	/// back only while no department holds several numbers.
	/// </summary>
	[Migration(515)]
	public class M0515_AddMultipleDispatchNumbersPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("DROP INDEX IF EXISTS ux_departmentphonenumbers_departmentheld;");
			Execute.Sql("ALTER TABLE IF EXISTS intakechannels ADD COLUMN IF NOT EXISTS description varchar(500) NULL;");
			Execute.Sql("ALTER TABLE IF EXISTS dedicatednumberbillingaccounts ADD COLUMN IF NOT EXISTS checkoutquantity integer NULL;");
			Execute.Sql("ALTER TABLE IF EXISTS dedicatednumberbillingaccounts ADD COLUMN IF NOT EXISTS scheduledquantity integer NULL;");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE IF EXISTS dedicatednumberbillingaccounts DROP COLUMN IF EXISTS scheduledquantity;");
			Execute.Sql("ALTER TABLE IF EXISTS dedicatednumberbillingaccounts DROP COLUMN IF EXISTS checkoutquantity;");
			Execute.Sql("ALTER TABLE IF EXISTS intakechannels DROP COLUMN IF EXISTS description;");
			Execute.Sql(@"
DO $$
BEGIN
	IF to_regclass('public.departmentphonenumbers') IS NOT NULL
		AND NOT EXISTS (SELECT 1 FROM departmentphonenumbers WHERE status IN (1, 2, 3) GROUP BY departmentid HAVING COUNT(*) > 1) THEN
		CREATE UNIQUE INDEX IF NOT EXISTS ux_departmentphonenumbers_departmentheld ON departmentphonenumbers (departmentid) WHERE status IN (1, 2, 3);
	END IF;
END $$;");
		}
	}
}
