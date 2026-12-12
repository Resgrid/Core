using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

/// <summary>
/// Preserves the single Dedicated Number (PlanAddonTypes = 7) entitlement row and records versioned provider price
/// mappings in DedicatedNumberPriceRegistry before any offer cutover. Rejects missing or duplicate Type 7 PlanAddons
/// rows, enforces a filtered unique index so a second entitlement row cannot be created, and backfills the existing
/// live/test Stripe ExternalId and legacy Paddle price without overwriting legacy PlanAddons checkout columns before
/// RevisedPricesEnabled is turned on.
/// </summary>
[Migration(502)]
public sealed class M0502_AddDedicatedNumberPriceRegistry : Migration
{
	private const string StripeProductId = "prod_VfEnZg5YGLGGMp";
	private const string PaddleProductId = "pro_01m7wvch9xs37n1k6a0chvt20f";
	private const string LegacyPaddlePriceId = "pri_01m7wvdpreke6pn6mdc3mwc3ew";

	public override void Up()
	{
		Execute.Sql("""
			IF (SELECT COUNT(*) FROM [PlanAddons] WHERE [AddonType] = 7) <> 1
				THROW 50001, 'Expected exactly one Dedicated Number PlanAddons row (AddonType = 7). Resolve duplicate or missing rows before migrating.', 1;
			""");

		Execute.Sql("""
			IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PlanAddons_DedicatedNumber_Single' AND object_id = OBJECT_ID('PlanAddons'))
				CREATE UNIQUE INDEX [UX_PlanAddons_DedicatedNumber_Single] ON [PlanAddons] ([AddonType]) WHERE [AddonType] = 7;
			""");

		if (!Schema.Table("DedicatedNumberPriceRegistry").Exists())
		{
			Create.Table("DedicatedNumberPriceRegistry")
				.WithColumn("Provider").AsString(20).NotNullable()
				.WithColumn("IsTestMode").AsBoolean().NotNullable()
				.WithColumn("PriceId").AsString(100).NotNullable()
				.WithColumn("PlanAddonId").AsString(36).NotNullable()
				.WithColumn("ProductId").AsString(100).NotNullable()
				.WithColumn("Currency").AsString(10).NotNullable()
				.WithColumn("MonthlyAmount").AsDecimal(10, 2).NotNullable()
				.WithColumn("Generation").AsInt32().NotNullable()
				.WithColumn("EffectiveFromUtc").AsDateTime2().NotNullable()
				.WithColumn("RetiredOnUtc").AsDateTime2().Nullable();

			Create.PrimaryKey("PK_DedicatedNumberPriceRegistry")
				.OnTable("DedicatedNumberPriceRegistry")
				.Columns("Provider", "IsTestMode", "PriceId");

			Create.Index("IX_DedicatedNumberPriceRegistry_Addon")
				.OnTable("DedicatedNumberPriceRegistry")
				.OnColumn("PlanAddonId").Ascending()
				.OnColumn("Generation").Ascending();
		}

		Execute.Sql($"""
			INSERT INTO [DedicatedNumberPriceRegistry]
				([Provider], [IsTestMode], [PriceId], [PlanAddonId], [ProductId], [Currency], [MonthlyAmount], [Generation], [EffectiveFromUtc], [RetiredOnUtc])
			SELECT 'Stripe', 0, LTRIM(RTRIM(p.[ExternalId])), p.[PlanAddonId], '{StripeProductId}', 'USD', CONVERT(decimal(10, 2), p.[Cost]), 1, SYSUTCDATETIME(), NULL
			FROM [PlanAddons] p
			WHERE p.[AddonType] = 7 AND NULLIF(LTRIM(RTRIM(p.[ExternalId])), '') IS NOT NULL
				AND NOT EXISTS (
					SELECT 1 FROM [DedicatedNumberPriceRegistry] r
					WHERE r.[Provider] = 'Stripe' AND r.[IsTestMode] = 0 AND r.[PriceId] = LTRIM(RTRIM(p.[ExternalId])));

			INSERT INTO [DedicatedNumberPriceRegistry]
				([Provider], [IsTestMode], [PriceId], [PlanAddonId], [ProductId], [Currency], [MonthlyAmount], [Generation], [EffectiveFromUtc], [RetiredOnUtc])
			SELECT 'Stripe', 1, LTRIM(RTRIM(p.[TestExternalId])), p.[PlanAddonId], '{StripeProductId}', 'USD', CONVERT(decimal(10, 2), p.[Cost]), 1, SYSUTCDATETIME(), NULL
			FROM [PlanAddons] p
			WHERE p.[AddonType] = 7 AND NULLIF(LTRIM(RTRIM(p.[TestExternalId])), '') IS NOT NULL
				AND NOT EXISTS (
					SELECT 1 FROM [DedicatedNumberPriceRegistry] r
					WHERE r.[Provider] = 'Stripe' AND r.[IsTestMode] = 1 AND r.[PriceId] = LTRIM(RTRIM(p.[TestExternalId])));

			INSERT INTO [DedicatedNumberPriceRegistry]
				([Provider], [IsTestMode], [PriceId], [PlanAddonId], [ProductId], [Currency], [MonthlyAmount], [Generation], [EffectiveFromUtc], [RetiredOnUtc])
			SELECT 'Paddle', 0, '{LegacyPaddlePriceId}', p.[PlanAddonId], '{PaddleProductId}', 'EUR', 20.00, 1, SYSUTCDATETIME(), NULL
			FROM [PlanAddons] p
			WHERE p.[AddonType] = 7
				AND NOT EXISTS (
					SELECT 1 FROM [DedicatedNumberPriceRegistry] r
					WHERE r.[Provider] = 'Paddle' AND r.[IsTestMode] = 0 AND r.[PriceId] = '{LegacyPaddlePriceId}');
			""");
	}

	public override void Down()
	{
		if (Schema.Table("DedicatedNumberPriceRegistry").Exists())
		{
			Execute.Sql("""
				IF EXISTS (SELECT 1 FROM [DedicatedNumberPriceRegistry] WHERE [Generation] > 1 OR [RetiredOnUtc] IS NOT NULL)
					THROW 50001, 'Preserve Dedicated Number price transition history.', 1;
				""");
			Delete.Table("DedicatedNumberPriceRegistry");
		}

		Execute.Sql("""
			IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PlanAddons_DedicatedNumber_Single' AND object_id = OBJECT_ID('PlanAddons'))
				DROP INDEX [UX_PlanAddons_DedicatedNumber_Single] ON [PlanAddons];
			""");
	}
}
