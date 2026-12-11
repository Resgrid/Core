using System.Linq;

namespace Resgrid.Config
{
	/// <summary>Hosted private-number language processing. These settings never grant department or participant consent.</summary>
	public static class HostedDispatchLanguageConfig
	{
		public static bool Enabled = false;

		/// <summary>Stop admitting new assisted sessions and drafts while already authorized work finishes.</summary>
		public static bool Draining = false;

		/// <summary>Retention for newly indexed evidence on closed calls. Zero disables scheduled deletion.</summary>
		public static int ClosedCallEvidenceRetentionDays = 0;

		/// <summary>JSON array of release-approved number bindings, purpose masks, regions, evidence references and expiry.</summary>
		public static string ApprovedDeploymentsJson = "[]";

		/// <summary>Shared Base64-encoded 32-byte random key for short-lived department approval challenges.</summary>
		public static string ChallengeSigningKey = "";

		/// <summary>Previous system encryption key and salt retained for reading approval receipts after rotation.</summary>
		public static string PreviousApprovalEncryptionKey = "";
		public static string PreviousApprovalEncryptionSalt = "";

		/// <summary>Separate rollout for consent and translation of private-number text reports.</summary>
		public static bool WrittenAssistanceEnabled = false;

		/// <summary>The approved regional Translator resource location and its secret.</summary>
		public static string AzureTranslatorRegion = "";
		public static string AzureTranslatorKey = "";

		public static string GetAzureTranslatorHost(string qualifiedRegion)
		{
			var configured = NormalizeAzureTranslatorRegion(AzureTranslatorRegion);
			if (configured != NormalizeAzureTranslatorRegion(qualifiedRegion) || string.IsNullOrWhiteSpace(AzureTranslatorKey))
				return null;
			return configured switch
			{
				"eastus2" or "westus2" => "api-nam.cognitive.microsofttranslator.com",
				"westeurope" or "francecentral" => "api-eur.cognitive.microsofttranslator.com",
				_ => null
			};
		}

		public static string NormalizeAzureTranslatorRegion(string region) =>
			region == null ? null : new string(region.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();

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
