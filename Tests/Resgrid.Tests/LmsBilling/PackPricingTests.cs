using System;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Web.Areas.User.Models.Subscription;

namespace Resgrid.Tests.LmsBilling
{
	/// <summary>
	/// Pack add-on pricing is the Billing API's alone (owner, 2026-11-29: "Remove all pricing code from Core; it should all be in the
	/// Billing API, for Workforce Pro and LMS"). The schedule, its math and every total are int-CommonApis' (PackPricing, PackAddonBillingConfig,
	/// pinned by its PackAddonPricingTests / WorkforceProPricingTests); Core keeps only entitlement (the catalog row, seats per pack, the
	/// one-pack floor a row grants, the lapse graces) and the plain contract the Billing API answers on. These tests guard that line and
	/// pin what Core still holds.
	/// </summary>
	[TestFixture]
	public class PackPricingTests
	{
		private static readonly string[] PricingTypeNames =
		{
			"PackPriceSchedule", "PackPriceTier", "PackPriceLine", "PackQuotes", "LmsPackPricing", "WorkforceProPackPricing"
		};

		private static Assembly[] CoreAssemblies() => new[]
		{
			typeof(LmsAddonConfig).Assembly,                       // Resgrid.Config
			typeof(PlanAddon).Assembly,                            // Resgrid.Model
			typeof(Resgrid.Services.LmsBillingService).Assembly,   // Resgrid.Services
			typeof(AddonCatalog).Assembly                          // Resgrid.Web
		};

		#region No pricing in Core

		[TestCase(typeof(LmsAddonConfig))]
		[TestCase(typeof(WorkforceProAddonConfig))]
		public void The_pack_add_on_configs_hold_no_price_amounts_or_tiers(Type config)
		{
			var members = config.GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (f.Name, Type: f.FieldType))
				.Concat(config.GetProperties(BindingFlags.Public | BindingFlags.Static).Select(p => (p.Name, Type: p.PropertyType))).ToList();

			members.Where(m => m.Type == typeof(decimal) || m.Type == typeof(double) || m.Type == typeof(float)).Select(m => m.Name)
				.Should().BeEmpty("pack prices are the Billing API's (int-CommonApis PackAddonBillingConfig)");
			members.Select(m => m.Name).Where(n => n.Contains("Amount") || n.Contains("Tier") || n.Contains("Price") || n == "MaximumPacks")
				.Should().BeEmpty("the tiers, their amounts and the most packs sold online are pricing");
			members.Select(m => m.Name).Should().Contain(new[] { "PlanAddonId", "PackSize", "MinimumPacks", "DunningGraceDays" }, "entitlement stays in Core");
		}

		[Test]
		public void No_core_assembly_defines_a_pack_price_schedule_or_its_math()
		{
			foreach (var assembly in CoreAssemblies())
			{
				Type[] types;
				try { types = assembly.GetTypes(); }
				catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }

				types.Where(t => PricingTypeNames.Contains(t.Name)).Select(t => t.FullName)
					.Should().BeEmpty($"{assembly.GetName().Name} must not price pack add-ons; the Billing API does");
			}
		}

		[Test]
		public void The_billing_contract_is_plain_data_with_no_pricing_logic()
		{
			foreach (var type in new[] { typeof(LmsBillingStatus), typeof(PackBillingTier), typeof(PackQuote) })
			{
				type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetSetMethod() == null).Select(p => p.Name)
					.Should().BeEmpty($"{type.Name} carries what the Billing API sent; nothing is computed in Core");
				type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName).Select(m => m.Name)
					.Should().BeEmpty($"{type.Name} is a contract, not a calculator");
			}

			PackQuote.BelowMinimum.Should().Be("below_minimum");
			PackQuote.AboveMaximum.Should().Be("above_maximum");
			PackQuote.BelowEnabledSeats.Should().Be("below_enabled_seats", "the Billing API's refusal codes; the page script reads them");
		}

		[TestCase(PlanAddonTypes.Lms)]
		[TestCase(PlanAddonTypes.WorkforcePro)]
		public void Pack_add_on_cards_carry_no_price_of_their_own(PlanAddonTypes type)
		{
			var card = AddonCatalog.Get(type);

			card.IsPackAddon.Should().BeTrue();
			card.StripeAmount.Should().BeNull("the card reads the Billing API's status for its price");
			card.PaddleAmount.Should().BeNull();
			card.Price.Should().Be(0m, "a pack add-on has no catalog price to fall back on");
			AddonCatalog.All.Where(a => !a.IsPackAddon).Should().OnlyContain(a => a.StripeAmount != null && a.PaddleAmount != null, "flat add-ons keep their catalog prices");
		}

		[Test]
		public void Without_a_billing_schedule_there_is_no_pack_pricing_to_show()
		{
			AddonPackPricing.From(null).Should().BeNull();
			AddonPackPricing.From(new LmsBillingStatus { Currency = "USD", PackSize = 25 }).Should().BeNull("no tiers were sent");
			AddonPackPricing.From(new LmsBillingStatus { PackSize = 25, Tiers = { new PackBillingTier { FirstPack = 1, UnitAmount = 79m } } }).Should().BeNull("no currency was sent");

			var pricing = AddonPackPricing.From(new LmsBillingStatus
			{
				Currency = "EUR", PackSize = 25, MinimumPacks = 1, MaximumPacks = 400,
				Tiers = { new PackBillingTier { FirstPack = 5, LastPack = 20, UnitAmount = 59m }, new PackBillingTier { FirstPack = 1, LastPack = 4, UnitAmount = 99m } }
			});
			pricing.CurrencySymbol.Should().Be("€");
			pricing.FirstPackAmount.Should().Be(99m, "the headline is the first tier's amount as sent");
			pricing.Tiers.Select(t => t.FirstPack).Should().Equal(1, 5);
			pricing.MaximumPacks.Should().Be(400);
		}

		#endregion

		#region What Core keeps: entitlement and the catalog card

		[Test]
		public void The_lms_config_holds_the_decided_pack_size_and_graces()
		{
			LmsAddonConfig.PackSize.Should().Be(25);
			LmsAddonConfig.MinimumPacks.Should().Be(1);
			LmsAddonConfig.DunningGraceDays.Should().Be(7, "the platform's failed monthly renewal grace (PlanAddon.GetEndDateFromNow)");
			LmsAddonConfig.ReactivationGraceDays.Should().Be(14, "lapse rule 12's default");
			LmsAddonConfig.PlanAddonId.Should().Be(Resgrid.Providers.Migrations.Migrations.M0351_AddLmsPackBillingAndSeats.LmsAddonId)
				.And.Be(Resgrid.Providers.MigrationsPg.Migrations.M0351_AddLmsPackBillingAndSeatsPg.LmsAddonId);
		}

		[Test]
		public void The_lms_card_is_a_monthly_pack_add_on_behind_its_operator_toggle()
		{
			var lms = AddonCatalog.Get(PlanAddonTypes.Lms);

			lms.IsPackAddon.Should().BeTrue();
			lms.PackSize.Should().Be(25);
			lms.FeatureFlag.Should().Be(FeatureFlagKeys.TrainingLms);
			lms.Period.Should().Be(AddonBillingPeriod.Monthly, "monthly only (R-L5)");
			lms.Slug.Should().Be("lms");
			// Workforce Pro (2026-11-26) is the second pack add-on on the same billing path.
			AddonCatalog.All.Where(a => a.IsPackAddon).Select(a => a.Type).Should().Equal(PlanAddonTypes.Lms, PlanAddonTypes.WorkforcePro);
		}

		[TestCase(false, false, false)]
		[TestCase(false, true, false)]
		[TestCase(true, false, false)]
		[TestCase(true, true, true)]
		public void The_lms_card_shows_only_with_the_toggle_on_and_a_paid_base_plan(bool toggleOn, bool paidPlan, bool visible)
		{
			var card = new AddonAvailability { Definition = AddonCatalog.Get(PlanAddonTypes.Lms), Offered = toggleOn, Owned = false };

			card.IsVisible(paidPlan).Should().Be(visible);
		}

		[Test]
		public void A_held_lms_add_on_stays_manageable_after_its_toggle_or_plan_goes()
		{
			new AddonAvailability { Definition = AddonCatalog.Get(PlanAddonTypes.Lms), Offered = false, Owned = true }.IsVisible(false).Should().BeTrue();
		}

		[Test]
		public void The_lms_add_on_is_a_dedicated_monthly_add_on_with_a_name()
		{
			PlanAddon.IsDedicatedMonthlyAddon((int)PlanAddonTypes.Lms).Should().BeTrue("its own subscription; the shared plan paths must never cancel or emit for it");
			var addon = new PlanAddon { AddonType = (int)PlanAddonTypes.Lms };
			addon.GetAddonName().Should().Be("LMS");
			addon.GetEndDateFromNow().Should().BeCloseTo(DateTime.UtcNow.AddMonths(1), TimeSpan.FromMinutes(1));
		}

		#endregion
	}
}
