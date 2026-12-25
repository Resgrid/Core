using System.ComponentModel.DataAnnotations;

namespace Resgrid.Web.Tts.Configuration
{
	public sealed class TtsOptions
	{
		[Required]
		public string DefaultVoice { get; set; } = "en-us+klatt4";

		[Range(80, 450)]
		public int DefaultSpeed { get; set; } = 150;

		[Range(1, 64)]
		public int MaxConcurrentGenerations { get; set; } = 4;

		[Range(1, 10000)]
		public int MaxTextLength { get; set; } = 1000;

		/// <summary>
		/// Upper bound, in seconds, on a single synthesis + storage run. Generation is
		/// deliberately decoupled from the caller's token, so this is the only thing that
		/// stops a wedged Piper or ffmpeg process from holding a generation slot until the
		/// application shuts down. Must stay well above a cold model load (first request for
		/// a voice pays the model-file read) plus the S3 upload.
		/// </summary>
		[Range(1, 3600)]
		public int GenerationTimeoutSeconds { get; set; } = 300;

		[Required]
		public string PiperExecutable { get; set; } = "piper";

		[Required]
		public string PiperModelDirectory { get; set; } = "/usr/local/share/piper-voices";

		/// <summary>
		/// When true, synthesis goes through a pool of long-lived Piper processes (one
		/// model load per process lifetime) instead of spawning a fresh process per
		/// request. A failed or wedged worker is killed and respawned automatically;
		/// a request retries once on a fresh worker before failing.
		/// </summary>
		public bool PiperPersistentProcessEnabled { get; set; } = true;

		/// <summary>
		/// Maximum concurrent persistent Piper workers per (model, speed) profile.
		/// Each worker keeps its ONNX model resident in memory.
		/// </summary>
		[Range(1, 8)]
		public int PiperMaxWorkersPerVoice { get; set; } = 2;

		[Required]
		public string FfmpegExecutable { get; set; } = "ffmpeg";

		[Required]
		public string TempDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "resgrid-tts");

		/// <summary>
		/// Age, in hours, at which an orphaned entry under <see cref="TempDirectory"/> is
		/// deleted, and the interval the sweep runs on. Synthesis working directories are
		/// removed in a finally block, so anything this old was left by a hard kill or a
		/// delete that failed. Must stay well above <see cref="GenerationTimeoutSeconds"/>
		/// so an in-flight job is never collected.
		/// </summary>
		[Range(1, 168)]
		public int TempDirectorySweepHours { get; set; } = 6;

		[Required]
		public string CachePrefix { get; set; } = "tts2";

		[Range(8000, 8000)]
		public int NormalizedSampleRate { get; set; } = 8000;

		[Range(1, 1)]
		public int NormalizedChannels { get; set; } = 1;

		[StringLength(2048)]
		public string PlaybackBaseUrl { get; set; } = string.Empty;

		[Range(1, 1440)]
		public int PlaybackMemoryCacheMinutes { get; set; } = 60;

		[Range(1, 31536000)]
		public int PlaybackCacheControlSeconds { get; set; } = 86400;

		public bool WarmupEnabled { get; set; } = true;

		public string StaticPromptAdminKey { get; set; } = string.Empty;

		public List<string> PreGeneratedPrompts { get; set; } = new()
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
		};
	}
}