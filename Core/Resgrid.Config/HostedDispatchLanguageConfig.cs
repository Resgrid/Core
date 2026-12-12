using System;
using System.Linq;
using System.Text.Json;

namespace Resgrid.Config
{
	/// <summary>Hosted private-number language processing. These settings never grant department or participant consent.</summary>
	public static class HostedDispatchLanguageConfig
	{
		public static bool Enabled = false;

		/// <summary>Stop admitting new assisted sessions and drafts while already authorized work finishes.</summary>
		public static bool Draining = false;

		/// <summary>Version of the external rates applying to new content-free usage events.</summary>
		public static string UsageRateRevision = "";

		/// <summary>Retention for newly indexed evidence on closed calls. Zero disables scheduled deletion.</summary>
		public static int ClosedCallEvidenceRetentionDays = 0;

		/// <summary>JSON array of release-approved number bindings, purpose masks, regions, evidence references and expiry.</summary>
		public static string ApprovedDeploymentsJson = "[]";

		/// <summary>Identifies the hosted intake cohort independently of provider readiness and consent.</summary>
		public static bool UsesPrivateIntakePolicy(int departmentId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(ApprovedDeploymentsJson))
				return false;
			try
			{
				using var document = JsonDocument.Parse(ApprovedDeploymentsJson);
				return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.EnumerateArray().Any(row =>
					row.ValueKind == JsonValueKind.Object && row.EnumerateObject().Any(field =>
						field.Name.Equals("departmentId", StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind == JsonValueKind.Number &&
						field.Value.TryGetInt32(out var id) && id == departmentId));
			}
			catch (JsonException)
			{
				return Enabled;
			}
		}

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

		/// <summary>Pinned Deepgram model identifier (defaults to nova-3; override to pin a dated Nova-3 snapshot).</summary>
		public static string DeepgramModel = "nova-3";

		/// <summary>When enabled, allows Deepgram multilingual (language=multi) code-switching mode on live streams.</summary>
		public static bool DeepgramMultiLanguageEnabled = false;

		/// <summary>Maximum live caption duration per session in minutes (default 30 for long industrial incidents).</summary>
		public static int LiveCaptionMaxDurationMinutes = 30;

		/// <summary>Maximum lifetime in minutes of caller live-assistance consent before renewal/expiry (default 60).</summary>
		public static int LiveAssistanceConsentMinutes = 60;

		/// <summary>Configurable Azure Speech neural voice names per language (regional override e.g. es-US-PalomaNeural or es-MX-DaliaNeural).</summary>
		public static string AzureSpeechVoiceEn = "en-US-JennyNeural";
		public static string AzureSpeechVoiceEs = "es-ES-ElviraNeural";

		/// <summary>90-day pilot monitoring review thresholds per department per UTC calendar month (no automatic suspension).</summary>
		public static int PilotGuidedRecognitionMinutesThreshold = 300;
		public static int PilotLiveRecognitionMinutesThreshold = 200;
		public static int PilotTranslationCharactersThreshold = 300_000;
		public static int PilotSynthesisCharactersThreshold = 25_000;

		/// <summary>Combined guided and caption media streams per department across the hosted deployment. Zero disables new media streams.</summary>
		public static int VoiceMediaStreamsPerDepartment = 4;

		/// <summary>Reviewed HTTPS clips for "Press 1 to confirm, 2 to correct, or 0 for a dispatcher."</summary>
		public static string GuidedReadbackControlsEnAudioUrl = "";
		public static string GuidedReadbackControlsEsAudioUrl = "";

		/// <summary>Reviewed HTTPS clips for "If you don't know the answer, press 8."</summary>
		public static string GuidedUnknownOptionEnAudioUrl = "";
		public static string GuidedUnknownOptionEsAudioUrl = "";

		/// <summary>Reviewed HTTPS clips for "To skip this question, press 9."</summary>
		public static string GuidedSkipOptionEnAudioUrl = "";
		public static string GuidedSkipOptionEsAudioUrl = "";

		public static bool SpokenRepliesEnabled = false;
		public static bool LiveCaptionsEnabled = false;
		// Shared durable storage outside the Core database backup. Use a deployment-specific directory and signing key.
		public static string EvidenceRetentionJournalDirectory = "";
		public static string EvidenceRetentionJournalKey = "";
		// Set on restored application hosts before exposing restored databases. Clear only after journal replay.
		public static bool EvidenceRestoreInProgress = false;

		// The operator supplies reviewed English and Spanish recordings of HostedVoiceConsentCopy.CarrierRecording.
		public static bool CarrierRecordingEnabled = false;
		public static string CarrierRecordingNoticeEnglishUrl = "";
		public static string CarrierRecordingNoticeSpanishUrl = "";

		// Use the retention guaranteed for the deployed carrier account. Zero leaves new carrier recording unavailable.
		public static int CarrierRecordingRetentionHours = 0;
		public static int CarrierRecordingAlertLeadHours = 24;

		public static bool HasCarrierRecordingSchedule => CarrierRecordingRetentionHours is > 1 and <= 87600 &&
			CarrierRecordingAlertLeadHours > 0 && CarrierRecordingAlertLeadHours < CarrierRecordingRetentionHours;

		public static string AzureSpeechRegion = "";
		public static string AzureSpeechKey = "";

		public static string GetSupportedAzureSpeechRegion(string region)
		{
			var normalized = NormalizeAzureTranslatorRegion(region);
			return normalized is "eastus2" or "westus2" or "westeurope" or "francecentral" ? normalized : null;
		}

		public static bool IsAzureSpeechConfigured(string qualifiedRegion) =>
			!string.IsNullOrWhiteSpace(AzureSpeechKey) && GetSupportedAzureSpeechRegion(AzureSpeechRegion) != null &&
			string.Equals(AzureSpeechRegion, qualifiedRegion, System.StringComparison.OrdinalIgnoreCase);
	}
}
