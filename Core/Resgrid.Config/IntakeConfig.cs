using System;
using System.Linq;

namespace Resgrid.Config
{
	/// <summary>
	/// Intake channels and Enhanced AI voice intake (call-intake-and-ai-destinations-plan.md). Environment keys:
	/// RESGRID:IntakeConfig:&lt;Field&gt;.
	/// </summary>
	public static class IntakeConfig
	{
		/// <summary>Offer neutral, same-sender recovery codes for ambiguous regional master-number replies.</summary>
		public static bool AmbiguousSmsRecoveryEnabled = false;
		/// <summary>Open separately addressed human SMS threads for explicit NEW and NUEVO reports.</summary>
		public static bool SeparateSmsThreadsEnabled = false;
		public static bool PrivateDispatchUsageEnabled = false;

		/// <summary>Named regional support users and a regional Base64-encoded 32-byte key for finding staged messages by sender.</summary>
		public static string RegionalSmsRecoveryReviewers = "";
		public static string RegionalSmsRecoveryLookupKey = "";

		/// <summary>Store newly accepted private-number caller recordings in the restricted hosted evidence ledger.</summary>
		public static bool RestrictedPrivateRecordingArchiveEnabled = false;

		/// <summary>Comma-separated department ids approved to move verified legacy attachments into restricted evidence.</summary>
		public static string RestrictedPrivateRecordingBackfillDepartments = "";

		public static int[] GetRestrictedRecordingBackfillDepartments() => RestrictedPrivateRecordingArchiveEnabled
			? (RestrictedPrivateRecordingBackfillDepartments ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(text => int.TryParse(text, out var department) ? department : 0).Where(department => department > 0).Distinct().ToArray()
			: [];

		/// <summary>Host switch for every intake path (the Intake.Channels flag is the per-department rollout).</summary>
		public static bool Enabled = true;

		/// <summary>Days IntakeMessages audit rows are kept (worker 80 purge).</summary>
		public static int MessageRetentionDays = 90;

		/// <summary>Hours voice intake sessions (transcripts) are kept after they end (worker 80 purge).</summary>
		public static int VoiceSessionRetentionHours = 48;

		/// <summary>
		/// Seconds of silence before a spoken answer ends (Twilio speechTimeout). 0 = "auto" without a VoiceSpeechModel; with a model Twilio
		/// requires a positive value (warning 13335), so 0 then means 3 seconds.
		/// </summary>
		public static int VoiceSpeechTimeoutSeconds = 0;

		/// <summary>Re-asks of a voice intake question when nothing usable was heard.</summary>
		public static int VoiceMaxRetries = 2;

		/// <summary>Twilio speech model for &lt;Gather input="speech"&gt; ("phone_call", "experimental_conversations", …); blank = Twilio default.</summary>
		public static string VoiceSpeechModel = "phone_call";

		/// <summary>Maximum characters of an intake message kept on the pending call (longer text is cut with a marker).</summary>
		public static int MaxMessageLength = 4000;

		/// <summary>Webhook intake: maximum request body bytes.</summary>
		public static int MaxWebhookBodyBytes = 65536;

		/// <summary>Webhook intake: allowed clock skew, in seconds, for the signed timestamp header.</summary>
		public static int WebhookTimestampToleranceSeconds = 300;

		/// <summary>
		/// Host switch for SMS conversations (plan §8): a text to a dedicated number opens a thread answered from the master number.
		/// Off = the M0323 behaviour (pending call + optional acknowledgement only).
		/// </summary>
		public static bool ConversationsEnabled = true;

		/// <summary>The emergency number named in texts and voice prompts ("911" US/CA; an EU deployment sets "112").</summary>
		public static string EmergencyNumber = "911";

		/// <summary>Hours after the last message during which the texter's replies to the master number still reach the thread.</summary>
		public static int ConversationReplyWindowHours = 24;

		/// <summary>Minutes without any message after which worker 80 closes a thread (the pending call stays).</summary>
		public static int ConversationIdleCloseMinutes = 240;

		/// <summary>Enhanced AI replies per thread before it stops asking and leaves the thread to a dispatcher.</summary>
		public static int ConversationMaxAssistantTurns = 8;

		/// <summary>Maximum characters of one outbound text (dispatcher or AI); longer texts are refused (dispatcher) or cut (AI).</summary>
		public static int ConversationMaxOutboundLength = 640;

		/// <summary>Webhook intake: requests accepted per channel token per minute and API process (signed or not); more get 429.</summary>
		public static int WebhookRequestsPerMinute = 60;

		/// <summary>
		/// Pending calls one sender may create per department in a rolling hour on the public phone lines (SMS, voice, WhatsApp channels
		/// with no allowed-sender list; M0326; 0 = no limit). Past it, a message joins the sender's newest open intake call as a note; with
		/// none open it still creates a call, screened RepeatSender, which the dispatcher desk does not offer. Email, chat and webhook
		/// channels (CAD bridges, alarm panels) are never limited.
		/// </summary>
		public static int MaxCallsPerSenderPerHour = 3;

		/// <summary>Days a "dismiss as spam" block lasts (phone numbers are reassigned); 0 = until an admin lifts it.</summary>
		public static int SpamBlockDays = 30;

		/// <summary>
		/// Voice intake asks the caller to press 1 before the guided questions start (M0326). Most auto-dialers and recorded robocalls
		/// do not, so they create no session, no call and no use of the monthly voice limit; this reduces automated calls, it does not
		/// stop one that sends "1".
		/// </summary>
		public static bool VoiceGateEnabled = true;

		/// <summary>Hosted rollout switch for the private-number human-first route.</summary>
		public static bool PrivateDeskVoiceEnabled = false;
		/// <summary>Enables hosted reporter location links independently of translation.</summary>
		public static bool ReporterLocationEnabled = false;

		/// <summary>Reviewed recording: 1 for English, 2 for Spanish, or 0 for a dispatcher. No recording or processing consent.</summary>
		public static string PrivateDeskLanguageMenuAudioUrl = "";

		/// <summary>Reviewed recording asking the dispatcher to press 1 to connect.</summary>
		public static string PrivateDeskConnectAudioUrl = "";

		/// <summary>Reviewed bilingual recording for the hold queue and for the final unavailable message.</summary>
		public static string PrivateDeskHoldAudioUrl = "";
		public static string PrivateDeskUnavailableAudioUrl = "";
		public static string PrivateDeskRequestCallbackAudioUrl = "";
		public static string PrivateDeskCallbackSavedAudioUrl = "";

		/// <summary>Use the carrier conference route on new private Desk calls when the hosted bridge has been qualified.</summary>
		public static bool PrivateDeskConferenceEnabled = false;
		public static string PrivateDeskTransferInviteAudioUrl = "";

		/// <summary>Seconds the voice gate waits for the caller to press 1.</summary>
		public static int VoiceGateTimeoutSeconds = 8;

		/// <summary>
		/// Host switch for voice intake call recording (M0332; each dedicated number also has its own switch, off by default). Off = no number
		/// records and the gate plays its usual prompt.
		/// </summary>
		public static bool VoiceRecordingEnabled = true;

		/// <summary>Seconds the gate webhook waits for Twilio to start the recording before it answers the caller (the status callback still binds it).</summary>
		public static int VoiceRecordingStartTimeoutSeconds = 4;

		/// <summary>
		/// Minutes after a recorded call started before worker 80 stops waiting: for the pending call (the caller hung up before it was created,
		/// so the recording is discarded) and for the status callback (a lost one: the recording is fetched by its sid).
		/// </summary>
		public static int VoiceRecordingWaitMinutes = 30;

		/// <summary>Attach attempts (status callback plus worker 80 passes) before a recording is marked Failed.</summary>
		public static int VoiceRecordingMaxAttempts = 5;

		/// <summary>Largest recording attached to a call, in bytes (Twilio MP3 is about 0.25 MB a minute); a larger one is marked Failed.</summary>
		public static int VoiceRecordingMaxBytes = 20 * 1024 * 1024;

		/// <summary>
		/// Delete Twilio's copy once the recording is a call file (or was discarded). The file on the call is then the only copy, under the
		/// department's retention and data protection. A Failed recording's copy stays until the voice session purge.
		/// </summary>
		public static bool VoiceRecordingDeleteCarrierCopy = true;
	}
}
