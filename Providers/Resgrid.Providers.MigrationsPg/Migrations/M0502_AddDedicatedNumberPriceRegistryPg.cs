using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

/// <summary>
/// PostgreSQL twin of M0502_AddDedicatedNumberPriceRegistry. Enforces a single Type 7 PlanAddons row and records
/// versioned provider price mappings in dedicatednumberpriceregistry while preserving legacy PlanAddons checkout columns.
/// </summary>
[Migration(502)]
public sealed class M0502_AddDedicatedNumberPriceRegistryPg : Migration
{
	private const string StripeProductId = "prod_VfEnZg5YGLGGMp";
	private const string PaddleProductId = "pro_01m7wvch9xs37n1k6a0chvt20f";
	private const string LegacyPaddlePriceId = "pri_01m7wvdpreke6pn6mdc3mwc3ew";

	public override void Up()
	{
		Execute.Sql("""
			DO $$
			BEGIN
				IF (SELECT COUNT(*) FROM planaddons WHERE addontype = 7) <> 1 THEN
					RAISE EXCEPTION 'Expected exactly one Dedicated Number PlanAddons row (AddonType = 7). Resolve duplicate or missing rows before migrating.';
				END IF;
			END $$;
			""");

		Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_planaddons_dedicatednumber_single ON planaddons (addontype) WHERE addontype = 7;");

		if (!Schema.Table("dedicatednumberpriceregistry").Exists())
		{
			Create.Table("dedicatednumberpriceregistry")
				.WithColumn("provider").AsCustom("citext").NotNullable()
				.WithColumn("istestmode").AsBoolean().NotNullable()
				.WithColumn("priceid").AsCustom("citext").NotNullable()
				.WithColumn("planaddonid").AsString(36).NotNullable()
				.WithColumn("productid").AsCustom("citext").NotNullable()
				.WithColumn("currency").AsCustom("citext").NotNullable()
				.WithColumn("monthlyamount").AsDecimal(10, 2).NotNullable()
				.WithColumn("generation").AsInt32().NotNullable()
				.WithColumn("effectivefromutc").AsDateTime().NotNullable()
				.WithColumn("retiredonutc").AsDateTime().Nullable();

			Create.PrimaryKey("pk_dedicatednumberpriceregistry")
				.OnTable("dedicatednumberpriceregistry")
				.Columns("provider", "istestmode", "priceid");

			Create.Index("ix_dedicatednumberpriceregistry_addon")
				.OnTable("dedicatednumberpriceregistry")
				.OnColumn("planaddonid").Ascending()
				.OnColumn("generation").Ascending();
		}

		Execute.Sql($"""
			INSERT INTO dedicatednumberpriceregistry
				(provider, istestmode, priceid, planaddonid, productid, currency, monthlyamount, generation, effectivefromutc, retiredonutc)
			SELECT 'Stripe', false, btrim(p.externalid::text), p.planaddonid, '{StripeProductId}', 'USD', p.cost::numeric(10, 2), 1, CURRENT_TIMESTAMP AT TIME ZONE 'UTC', NULL
			FROM planaddons p
			WHERE p.addontype = 7 AND NULLIF(btrim(COALESCE(p.externalid::text, '')), '') IS NOT NULL
			ON CONFLICT (provider, istestmode, priceid) DO NOTHING;

			INSERT INTO dedicatednumberpriceregistry
				(provider, istestmode, priceid, planaddonid, productid, currency, monthlyamount, generation, effectivefromutc, retiredonutc)
			SELECT 'Stripe', true, btrim(p.testexternalid::text), p.planaddonid, '{StripeProductId}', 'USD', p.cost::numeric(10, 2), 1, CURRENT_TIMESTAMP AT TIME ZONE 'UTC', NULL
			FROM planaddons p
			WHERE p.addontype = 7 AND NULLIF(btrim(COALESCE(p.testexternalid::text, '')), '') IS NOT NULL
			ON CONFLICT (provider, istestmode, priceid) DO NOTHING;

			INSERT INTO dedicatednumberpriceregistry
				(provider, istestmode, priceid, planaddonid, productid, currency, monthlyamount, generation, effectivefromutc, retiredonutc)
			SELECT 'Paddle', false, '{LegacyPaddlePriceId}', p.planaddonid, '{PaddleProductId}', 'EUR', 20.00, 1, CURRENT_TIMESTAMP AT TIME ZONE 'UTC', NULL
			FROM planaddons p
			WHERE p.addontype = 7
			ON CONFLICT (provider, istestmode, priceid) DO NOTHING;
			""");
	}

	public override void Down()
	{
		if (Schema.Table("dedicatednumberpriceregistry").Exists())
		{
			Execute.Sql("""
				DO $$
				BEGIN
					IF EXISTS (SELECT 1 FROM dedicatednumberpriceregistry WHERE generation > 1 OR retiredonutc IS NOT NULL) THEN
						RAISE EXCEPTION 'Preserve Dedicated Number price transition history';
					END IF;
				END $$;
				""");
			Delete.Table("dedicatednumberpriceregistry");
		}

		Execute.Sql("DROP INDEX IF EXISTS ux_planaddons_dedicatednumber_single;");
	}
}
