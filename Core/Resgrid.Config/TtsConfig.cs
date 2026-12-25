namespace Resgrid.Config
{
	/// <summary>
	/// Shared configuration for the Resgrid TTS microservice.
	/// Values are loaded through ConfigProcessor from ResgridConfig.json or RESGRID:* environment variables.
	/// </summary>
	public static class TtsConfig
	{
		public static string ServiceBaseUrl = "";
		public static string PlaybackBaseUrl = "";
		public static string StaticPromptAdminKey = "";

		/// <summary>
		/// Shared key for making speech (POST /tts and /tts/batch), sent as X-Resgrid-Tts-Key. The API and workers send it when set; the
		/// TTS service requires it when set, and warns at startup when blank, because anyone who can reach the service can then use it.
		/// Set it on the API and the workers first, then on the TTS service. Playback (GET audio) stays public: the phone provider fetches it.
		/// </summary>
		public static string ServiceKey = "";
		public static int StaticPromptRefreshIntervalMinutes = 1440;
		public static int PlaybackMemoryCacheMinutes = 60;
		public static int PlaybackCacheControlSeconds = 86400;

		public static string S3Endpoint = "";
		public static string S3AccessKey = "";
		public static string S3SecretKey = "";
		public static string S3Bucket = "";
		public static string S3Region = "us-east-1";
		public static bool S3UseSsl = false;
		public static bool S3ForcePathStyle = true;
		public static bool S3UsePresignedUrls = true;
		public static int S3PresignedUrlExpiryMinutes = 60;
		public static string S3PublicBaseUrl = "";

		/// <summary>
		/// When true, voice webhooks degrade to Twilio's native &lt;Say&gt; verb (billed per
		/// use by Twilio) if TTS audio can't be produced in time or generation fails.
		/// Default off: an unavailable prompt is skipped so a TTS outage surfaces as
		/// missing audio in the call — and in the logs — rather than as extra spend.
		/// </summary>
		public static bool TwilioSayFallbackEnabled = false;

		public static string DefaultVoice = "en-us+klatt4";
		public static int DefaultSpeed = 150;

		/// <summary>
		/// Speaking rate, in words per minute on the eSpeak scale (175 = the voice's natural pace,
		/// lower is slower), for the spoken call dispatch only: nature, address, phone numbers and
		/// unit codes need a slower read over a phone line than the menus and prompts that use
		/// <see cref="DefaultSpeed"/>. Measured on the production voice, 125 reads at about four
		/// syllables a second against 4.6 at 150. Valid range 80-450; anything outside falls back
		/// to <see cref="DefaultSpeed"/>. Both the broadcast worker (pre-warm) and the voice webhook
		/// read it through DispatchVoicePromptBuilder.DispatchSpeed, and speed is part of the TTS
		/// cache key, so the two must run with the same value or the pre-warmed audio is missed.
		/// </summary>
		public static int DispatchSpeed = 125;
		public static int MaxConcurrentGenerations = 4;
		public static int MaxTextLength = 1000;

		/// <summary>
		/// Upper bound, in seconds, on a single synthesis + storage run in the TTS service.
		/// Generation doesn't observe the caller's cancellation token, so this bounds a
		/// wedged Piper/ffmpeg process. Keep it well above a cold model load.
		/// </summary>
		public static int GenerationTimeoutSeconds = 300;
		public static string PiperExecutable = "piper";
		public static string PiperModelDirectory = "/usr/local/share/piper-voices";

		/// <summary>
		/// When true, synthesis goes through a pool of long-lived Piper processes (one
		/// model load per process lifetime) instead of spawning a fresh process per
		/// request. A failed or wedged worker is killed and respawned automatically.
		/// </summary>
		public static bool PiperPersistentProcessEnabled = true;

		/// <summary>
		/// Maximum concurrent persistent Piper workers kept per (model, speed) profile.
		/// Each worker holds its model in memory.
		/// </summary>
		public static int PiperMaxWorkersPerVoice = 2;
		public static string FfmpegExecutable = "ffmpeg";
		public static string TempDirectory = "";

		/// <summary>
		/// Age, in hours, at which an orphaned entry under <see cref="TempDirectory"/> is
		/// swept, and the interval the sweep runs on. Only entries left behind by a hard
		/// kill or a failed delete get this old; keep it well above
		/// <see cref="GenerationTimeoutSeconds"/> so in-flight jobs are never collected.
		/// </summary>
		public static int TempDirectorySweepHours = 6;
		public static string CachePrefix = "tts2";
		public static int NormalizedSampleRate = 8000;
		public static int NormalizedChannels = 1;
		public static bool WarmupEnabled = true;
		public static string PreGeneratedPrompts = string.Join(";", new[]
		{
			"Press 1 for yes",
			"Press 2 for no",
			"Invalid option",
			"Please try again",
			"Please stay on the line",
			"This call has been closed. Goodbye.",
			"You have been marked responding to the scene. Goodbye.",
			"Sorry, that was not a valid selection.",
			"Hello, this is Resgrid calling with your verification code.",
			"That was your Resgrid verification code. Goodbye.",
			"Thank you for calling the Resgrid automated personnel system. The number you called is not tied to an active department, or the department doesn't have this feature enabled. Goodbye.",
			"We couldn't complete your verification call. Please request a new code and try again. Goodbye.",
			"Please select from the following options.",
			"To list current active calls, press 1.",
			"To list current user statuses, press 2.",
			"To list current unit statuses, press 3.",
			"To list upcoming calendar events, press 4.",
			"To list upcoming shifts, press 5.",
			"To set your current status, press 6.",
			"To set your current staffing level, press 7.",
			"Press 0 to repeat. Press 1 to respond to the scene.",
			"To hear the dispatch again, press 1. To hear response options, press 2.",
			"To choose a response option, enter the option number, then press pound.",
			"To hear the dispatch again, enter 0 and press pound.",
			"Press 0 to go back to the main menu.",
			"To go back to the main menu, enter 0 and press pound.",
			"To set your current status, enter the number of your selection, then press pound.",
			"To set your current staffing, enter the number of your selection, then press pound.",
			"Invalid status selection. Returning to the main menu.",
			"No status selection made. Returning to the main menu.",
			"Invalid staffing selection. Returning to the main menu.",
			"No staffing selection made. Returning to the main menu.",
			"The number you are calling from is not verified. To set your status or staffing by phone, verify it in your Resgrid profile.",
			"Thank you. Your response has been recorded.",
			"Please wait while we prepare your dispatch information.",
			"Please wait while we gather that information."
		});

		/// <summary>Requests per address per window; a batch also counts each of its items against a second budget of this size.</summary>
		public static int RateLimitPermitLimit = 600;
		public static int RateLimitQueueLimit = 60;
		public static int RateLimitWindowSeconds = 60;

		/// <summary>Most texts one POST /tts/batch may hold.</summary>
		public static int MaxBatchItems = 50;
	}
}