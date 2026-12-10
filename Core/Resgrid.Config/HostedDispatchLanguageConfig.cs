namespace Resgrid.Config
{
	/// <summary>Hosted private-number language processing. These settings never grant department or participant consent.</summary>
	public static class HostedDispatchLanguageConfig
	{
		public static bool Enabled = false;

		/// <summary>JSON array of release-approved number bindings, purpose masks, regions, evidence references and expiry.</summary>
		public static string ApprovedDeploymentsJson = "[]";

		/// <summary>Shared Base64-encoded 32-byte random key for short-lived department approval challenges.</summary>
		public static string ChallengeSigningKey = "";

		/// <summary>Separate rollout for consent and translation of private-number text reports.</summary>
		public static bool WrittenAssistanceEnabled = false;

		/// <summary>The approved regional Translator resource location and its secret.</summary>
		public static string AzureTranslatorRegion = "";
		public static string AzureTranslatorKey = "";

		public static bool GuidedVoiceAssistanceEnabled = false;
		public static string ApprovedVoiceProfilesJson = "[]";
		public static string DeepgramRegion = "";
		public static string DeepgramKey = "";

		public static bool SpokenRepliesEnabled = false;
		public static bool LiveCaptionsEnabled = false;
		public static string AzureSpeechRegion = "";
		public static string AzureSpeechKey = "";
	}
}
