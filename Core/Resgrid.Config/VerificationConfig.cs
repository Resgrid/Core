namespace Resgrid.Config
{
	/// <summary>
	/// Configuration settings for contact method verification (email, mobile, home number).
	/// All values can be overridden via the standard config file or environment variables
	/// (e.g. RESGRID:VerificationConfig:VerificationCodeExpiryMinutes).
	/// </summary>
	public static class VerificationConfig
	{
		// ── Code Lifecycle ────────────────────────────────────────────────────────────

		/// <summary>Number of minutes a verification code remains valid before expiring.</summary>
		public static int VerificationCodeExpiryMinutes = 30;

		/// <summary>Number of numeric digits in a generated verification code.</summary>
		public static int VerificationCodeLength = 6;

		// ── Attempt / Send Rate Limits ────────────────────────────────────────────────

		/// <summary>Maximum number of confirmation attempts allowed per contact method per calendar day (UTC).</summary>
		public static int MaxVerificationAttemptsPerDay = 5;

		/// <summary>Maximum number of verification code send requests allowed per contact method per hour.</summary>
		public static int MaxVerificationSendsPerHour = 3;

		// ── Unverified contacts ───────────────────────────────────────────────────────

		/// <summary>
		/// When false (the default) a contact method whose verification state is null (set before verification existed, or
		/// never verified since) is treated as unverified: nothing is sent to it until its owner verifies it. True restores the
		/// old "grandfathered" behaviour, where null was sendable. That is the hole a department used in December 2026 to relay
		/// phishing mail (it pointed member accounts at outside addresses that were never verified), so turn it on only as an
		/// emergency rollback, and turn it off again once members have verified.
		/// </summary>
		public static bool AllowLegacyUnverifiedContacts = false;

		/// <summary>
		/// When true (the default for now) a mobile or home number whose verification state is null is still texted and called,
		/// as it was before verification existed, while members get round to verifying. Email is not covered: an address that was
		/// never verified gets nothing whatever this says. A number that is new (added member, import, invitation) or changed
		/// starts unverified (false) either way, so this only keeps numbers that predate verification working. Turn it off to
		/// require a verified number for every text and call.
		/// </summary>
		public static bool AllowLegacyUnverifiedPhoneNumbers = true;

		/// <summary>
		/// When true (the default) a department made through sign up is not active until the member who registered it verifies their
		/// email address: they are sent a code, and until they enter it the web app shows only their profile (to verify, or to correct
		/// the address), the plan pages and sign out, and the API refuses the department's requests. That stops throwaway departments
		/// made with someone else's address from sending anything. Departments made before this existed are not affected. Turn it
		/// off on an install that cannot send email, or no one could activate a new department.
		/// </summary>
		public static bool RequireVerifiedEmailToActivateNewDepartments = true;

		// ── reCAPTCHA v3 ─────────────────────────────────────────────────────────────

		/// <summary>
		/// Minimum reCAPTCHA v3 score (0.0–1.0) required to pass bot-detection on the API
		/// department-registration endpoint. Requests scoring below this threshold are rejected.
		/// </summary>
		public static decimal RecaptchaMinimumScore = 0.5m;
	}
}

