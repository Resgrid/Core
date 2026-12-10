using System;
using System.Text.RegularExpressions;

namespace Resgrid.Config
{
	public static class PaymentProviderConfig
	{
		private static readonly Regex PaddleClientTokenRegex = new Regex("^(test|live)_[a-zA-Z0-9]{27}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

#if DEBUG
		public static bool IsTestMode = true;
#else
		public static bool IsTestMode = false;
#endif
		public static string ProductionApiKey = "";
		public static string TestApiKey = "";

		public static string ProductionClientKey = "";
		public static string TestClientKey = "";

		public static string ProductionWebhookSigningKey = "";
		public static string TestWebhookSigningKey = "";

		public static string ProductionBillingWebhookSigningKey = "";
		public static string TestBillingWebhookSigningKey = "";

		public static string PTT10UserAddonPackage = "6f4c5f8b-584d-4291-8a7d-29bf97ae6aa9";
		public static string PTT10UserAddonPackageTest = "6f4c5f8b-584d-4291-8a7d-29bf97ae6aa9";

		public static string TenEntityPackage = "6f4c5f8b-584d-4291-8a7d-29bf97ae6aa9";
		public static string TenEntityPackageTest = "6f4c5f8b-584d-4291-8a7d-29bf97ae6aa9";

		public static string PaddleProductionApiKey = "";
		public static string PaddleTestApiKey = "";
		public static string PaddleProductionBillingWebhookSigningKey = "";
		public static string PaddleTestBillingWebhookSigningKey = "";
		public static string PaddlePTT10UserAddonPackage = "";
		public static string PaddlePTT10UserAddonPackageTest = "";

		// Push-To-Talk display prices per 10-user pack per month (resgrid.com/pricing): USD 35 through Stripe, EUR 45 through Paddle.
		public static decimal PttAddonStripeMonthlyAmount = 35m;
		public static decimal PttAddonPaddleMonthlyAmount = 45m;

		// Advanced Data Protection yearly addon (Paddle product pro_01m11vjn9cjmgmwzgv2kt8wndk), sold through the Billing API's
		// AdpBilling checkout (AdpAddonConfig). The Stripe price (USD 3,600/yr) lives on the yearly PlanAddons row (M0298, M0327); this Paddle price must be
		// EUR 2,550 per year or the Billing API refuses to open a checkout. A missing sandbox price never falls back to production.
		public static string PaddleAdpAddon = "pri_01m11vm50c17z0rxcgy4fppf80";
		public static string PaddleAdpAddonTest = "";

		// Readiness Pro: EUR 195/month, Paddle product pro_01m20xwmzpnkxzp7mm7nwwxp7p.
		// Stripe USD 150/month is seeded on PlanAddons by M0190. Test prices must be
		// configured separately; a missing sandbox price must never fall back to production.
		public static string PaddleReadinessProAddon = "pri_01m20xy5x54j0sp4mcydcm4q6m";
		public static string PaddleReadinessProAddonTest = "";

		// Business Operations: EUR 295/month, Paddle product pro_01m2vrcv37k2pnqseb22d8r244 (plan decision 42). Stripe
		// USD 250/month (price_0UHEA6qJFDZJcnkVnj0ZaAFw) is seeded on PlanAddons by M0211; the test-mode ids are still empty.
		public static string PaddleBusinessOperationsAddon = "pri_01m2vrdycmx8kfhys5xxcjgqnx";
		public static string PaddleBusinessOperationsAddonTest = "";

		// Enhanced AI: EUR 145/month, Paddle product pro_01m3cdgjnjwgzyyg7pe0bz0526 (enhanced-ai-addon-plan.md). Stripe
		// USD 95/month (price_0UJZXtqJFDZJcnkVbvetyYlx) is seeded on PlanAddons by M0238; the test-mode ids are still empty.
		public static string PaddleEnhancedAiAddon = "pri_01m3cdhy94qbcmdvjhqk3nkppt";
		public static string PaddleEnhancedAiAddonTest = "";

		// Incident Back Office: EUR 350/month, Paddle product pro_01m5z2ex50evcfvdfw0h0sq6d4 (large-incident-logistics-finance-plan.md
		// §2.0f, D6). Stripe USD 250/month (price_0UVD6mqJFDZJcnkVqBlHZD0w) is seeded on PlanAddons by M0291; the test-mode ids are still empty.
		public static string PaddleIncidentBackOfficeAddon = "pri_01m5z2fz6wr1msc1s1nwdpeg38";
		public static string PaddleIncidentBackOfficeAddonTest = "";
		public static string PaddleProductionEnvironment = "production";
		public static string PaddleTestEnvironment = "sandbox";
		public static string PaddleProductionClientToken = "";
		public static string PaddleTestClientToken = "";

		// Global toggle: 1 = Stripe (default), 7 = Paddle. Matches PaymentMethods enum values.
		// Set per-instance via ResgridConfig.json: "PaymentProviderConfig.ActivePaymentProvider": "7"
		public static int ActivePaymentProvider = 1;

		public const int ProviderStripe = 1;
		public const int ProviderPaddle = 7;

		public static int GetActivePaymentProvider()
		{
			if (ActivePaymentProvider != ProviderStripe && ActivePaymentProvider != ProviderPaddle)
				throw new InvalidOperationException(
					$"Unsupported ActivePaymentProvider value '{ActivePaymentProvider}'. Expected {ProviderStripe} (Stripe) or {ProviderPaddle} (Paddle).");

			return ActivePaymentProvider;
		}

		public static bool IsStripeActive()
		{
			return GetActivePaymentProvider() == ProviderStripe;
		}

		public static bool IsPaddleActive()
		{
			return GetActivePaymentProvider() == ProviderPaddle;
		}

		public static string GetStripeClientKey()
		{
			if (IsTestMode)
				return TestClientKey;
			else
				return ProductionClientKey;
		}

		public static string GetStripeApiKey()
		{
			if (IsTestMode)
				return TestApiKey;
			else
				return ProductionApiKey;
		}

		public static string GetStripeWebhookSigningKey()
		{
			if (IsTestMode)
				return TestWebhookSigningKey;
			else
				return ProductionWebhookSigningKey;
		}

		public static string GetStripeBillingWebhookSigningKey()
		{
			if (IsTestMode)
				return TestBillingWebhookSigningKey;
			else
				return ProductionBillingWebhookSigningKey;
		}

		public static string GetPTT10UserAddonPackageId()
		{
			if (IsTestMode)
				return PTT10UserAddonPackageTest;
			else
				return PTT10UserAddonPackage;
		}

		public static string GetTenEntityPackageId()
		{
			if (IsTestMode)
				return TenEntityPackageTest;
			else
				return TenEntityPackage;
		}

		public static string GetPaddleApiKey()
		{
			if (IsTestMode)
				return PaddleTestApiKey;
			else
				return PaddleProductionApiKey;
		}

		public static string GetPaddleBillingWebhookSigningKey()
		{
			if (IsTestMode)
				return PaddleTestBillingWebhookSigningKey;
			else
				return PaddleProductionBillingWebhookSigningKey;
		}

		public static string GetPaddlePTT10UserAddonPackageId()
		{
			if (IsTestMode)
				return PaddlePTT10UserAddonPackageTest;
			else
				return PaddlePTT10UserAddonPackage;
		}

		public static string GetPaddleAdpAddonPriceId()
		{
			return NormalizeConfigValue(IsTestMode ? PaddleAdpAddonTest : PaddleAdpAddon);
		}

		public static string GetPaddleReadinessProAddonPriceId()
		{
			return NormalizeConfigValue(IsTestMode ? PaddleReadinessProAddonTest : PaddleReadinessProAddon);
		}

		public static string GetPaddleBusinessOperationsAddonPriceId()
		{
			return NormalizeConfigValue(IsTestMode ? PaddleBusinessOperationsAddonTest : PaddleBusinessOperationsAddon);
		}

		public static string GetPaddleEnhancedAiAddonPriceId()
		{
			return NormalizeConfigValue(IsTestMode ? PaddleEnhancedAiAddonTest : PaddleEnhancedAiAddon);
		}

		public static string GetPaddleIncidentBackOfficeAddonPriceId()
		{
			return NormalizeConfigValue(IsTestMode ? PaddleIncidentBackOfficeAddonTest : PaddleIncidentBackOfficeAddon);
		}

		/// <summary>The current Dedicated Number checkout price. Billing must still recognize previous prices.</summary>
		public static string GetPaddleDedicatedNumberAddonPriceId()
		{
			return DedicatedNumberAddonConfig.RevisedPricesEnabled ? GetPaddleRevisedDedicatedNumberPriceId() : GetPaddleLegacyDedicatedNumberPriceId();
		}

		public static string GetPaddleLegacyDedicatedNumberPriceId()
		{
			return NormalizeConfigValue(IsTestMode ? DedicatedNumberAddonConfig.PaddleTestPriceId : DedicatedNumberAddonConfig.PaddlePriceId);
		}

		public static string GetPaddleRevisedDedicatedNumberPriceId()
		{
			return NormalizeConfigValue(IsTestMode ? DedicatedNumberAddonConfig.RevisedPaddleTestPriceId : DedicatedNumberAddonConfig.RevisedPaddlePriceId);
		}

		public static string GetPaddleEnvironment()
		{
			if (IsTestMode)
				return NormalizeConfigValue(PaddleTestEnvironment).ToLowerInvariant();
			else
				return NormalizeConfigValue(PaddleProductionEnvironment).ToLowerInvariant();
		}

		public static string GetPaddleClientToken()
		{
			if (IsTestMode)
				return NormalizeConfigValue(PaddleTestClientToken);
			else
				return NormalizeConfigValue(PaddleProductionClientToken);
		}

		public static bool IsValidPaddleEnvironment(string environment)
		{
			var normalizedEnvironment = NormalizeConfigValue(environment).ToLowerInvariant();
			return normalizedEnvironment == "sandbox" || normalizedEnvironment == "production";
		}

		public static bool IsValidPaddleClientToken(string token)
		{
			var normalizedToken = NormalizeConfigValue(token);
			return !string.IsNullOrWhiteSpace(normalizedToken) && PaddleClientTokenRegex.IsMatch(normalizedToken);
		}

		private static string NormalizeConfigValue(string value)
		{
			return string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
		}
	}
}
