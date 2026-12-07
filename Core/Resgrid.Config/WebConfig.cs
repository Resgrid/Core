namespace Resgrid.Config
{
	/// <summary>
	/// Settings for the web interface and features\functions that support the web UI.
	/// </summary>
	public static class WebConfig
	{
		/// <summary>
		/// The recaptcha private key
		/// </summary>
		public static string RecaptchaPrivateKey = "";

		/// <summary>
		/// The recaptcha public key
		/// </summary>
		public static string RecaptchaPublicKey = "";

		/// <summary>
		/// For self-hosted/offline installs that cannot reach Google. When true, the reCAPTCHA on the public forms (Account
		/// Register and ForgotPassword, the learner portal's Register, Forgot and Resend) is neither shown nor checked.
		/// Default false: blank keys do NOT turn reCAPTCHA off, the check is still refused (owner decision 2026-11-25),
		/// so leaving the keys empty by mistake on a hosted system never opens the forms to scripts. Opt-in only.
		/// </summary>
		public static bool RecaptchaDisabled = false;

		/// <summary>
		/// The ingress proxy network
		/// </summary>
		public static string IngressProxyNetwork = "10.42.0.0";

		/// <summary>
		/// The ingress proxy network cidr
		/// </summary>
		public static int IngressProxyNetworkCidr = 16;
	}
}
