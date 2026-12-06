using System;
using Resgrid.Config;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// Whether the public Sign Up page (Account/Register) is offered by this deployment.
	/// </summary>
	public static class SignupAvailability
	{
		/// <summary>Hosted Resgrid: the Billing API is configured.</summary>
		public static bool IsBillingConfigured =>
			!String.IsNullOrWhiteSpace(SystemBehaviorConfig.BillingApiBaseUrl) && !String.IsNullOrWhiteSpace(ApiConfig.BackendInternalApikey);

		/// <summary>
		/// Self-hosted install without a Billing API that opted in with
		/// <see cref="SystemBehaviorConfig.AllowSignupWithoutBilling"/>. The internal API key is still required.
		/// </summary>
		public static bool IsSelfHostedSignupEnabled =>
			SystemBehaviorConfig.AllowSignupWithoutBilling && !String.IsNullOrWhiteSpace(ApiConfig.BackendInternalApikey);

		public static bool IsAvailable => IsBillingConfigured || IsSelfHostedSignupEnabled;
	}
}
