using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model.Providers;

namespace Resgrid.Providers.Import.Media
{
	/// <summary>
	/// Worker 87's transcoder (Training T2, decision 9): ffmpeg (LmsConfig.FfmpegExecutable, separate from the TTS service's) makes one
	/// 720p H.264/AAC MP4 rendition with the moov atom up front (the rendition Omni may cache offline, R-C9), then segments it into a
	/// VOD HLS playlist without re-encoding. ffprobe reads the duration (the watched-percent cap needs it). Arguments are passed as a
	/// list, never through a shell. A failure throws; the worker re-queues or fails the asset.
	///
	/// The upload is untrusted, so ffmpeg is never left to guess what it is. ffmpeg's probing would accept a playlist (HLS, concat) or
	/// a container carrying one (an AVI with an embedded HLS stream is the known trick) and then open every URL or local file the
	/// playlist names, drawing what it read into the video: a way to read the worker's files or reach internal hosts. So the
	/// container is read from the file's own first bytes and pinned with -f (MP4/MOV, Matroska/WebM, MPEG-TS, MPEG-PS; anything else
	/// is refused), the only protocol allowed is the local file ffmpeg was given, and only the first video and audio streams are
	/// read (no subtitle or data streams). The second pass and ffprobe read Resgrid's own MP4 under the same pins.
	/// </summary>
	public sealed class FfmpegLmsVideoTranscoder : ILmsVideoTranscoder
	{
		/// <summary>The ffmpeg demuxer for the MP4 this transcoder writes (the ISO media family).</summary>
		public const string Mp4Demuxer = "mov";

		/// <summary>Bytes read from the start of an upload to recognise its container.</summary>
		private const int SniffBytes = 512;

		public async Task<LmsTranscodeOutput> TranscodeAsync(string sourcePath, string outputDirectory, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
				throw new FileNotFoundException("The source video is missing.", sourcePath);

			var demuxer = DetectDemuxer(sourcePath);
			if (demuxer == null)
				throw new InvalidDataException("The video is not an MP4, MOV, M4V, WebM, MKV or MPEG file, so it was not processed.");

			Directory.CreateDirectory(outputDirectory);
			var mp4 = Path.Combine(outputDirectory, "video.mp4");
			var timeout = TimeSpan.FromMinutes(Math.Max(1, LmsConfig.TranscodeTimeoutMinutes));

			await RunAsync(Executable(LmsConfig.FfmpegExecutable, "ffmpeg"), TranscodeArguments(demuxer, sourcePath, mp4), timeout, cancellationToken);

			await RunAsync(Executable(LmsConfig.FfmpegExecutable, "ffmpeg"), SegmentArguments(mp4, outputDirectory), timeout, cancellationToken);

			var duration = 0;
			try
			{
				var probe = await RunAsync(Executable(LmsConfig.FfprobeExecutable, "ffprobe"), ProbeArguments(mp4), TimeSpan.FromMinutes(2), cancellationToken);
				if (double.TryParse(probe.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
					duration = (int)Math.Ceiling(seconds);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				// The duration is a nicety (the watched-percent cap); the renditions stand without it.
				Framework.Logging.LogException(ex, "ffprobe could not read an LMS video's duration.");
			}

			return new LmsTranscodeOutput
			{
				Directory = outputDirectory,
				DurationSeconds = duration,
				Files = Directory.GetFiles(outputDirectory).Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToList()
			};
		}

		/// <summary>The input options every ffmpeg and ffprobe run here starts with: local files only, then the pinned container.</summary>
		private static IEnumerable<string> PinnedInput(string demuxer, string path) =>
			new[] { "-protocol_whitelist", "file", "-f", demuxer, "-i", path };

		/// <summary>The first pass: the pinned upload to a 720p H.264/AAC MP4, first video and audio streams only.</summary>
		public static IReadOnlyList<string> TranscodeArguments(string demuxer, string sourcePath, string mp4) =>
			new[] { "-nostdin", "-y", "-hide_banner", "-loglevel", "error" }
				.Concat(PinnedInput(demuxer, sourcePath))
				.Concat(new[]
				{
					"-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn",
					"-vf", "scale=-2:'min(720,ih)'", "-c:v", "libx264", "-preset", "veryfast", "-crf", "24", "-pix_fmt", "yuv420p",
					"-c:a", "aac", "-b:a", "128k", "-ac", "2", "-movflags", "+faststart", mp4
				}).ToList();

		/// <summary>The second pass: Resgrid's own MP4 segmented into a VOD HLS playlist without re-encoding.</summary>
		public static IReadOnlyList<string> SegmentArguments(string mp4, string outputDirectory) =>
			new[] { "-nostdin", "-y", "-hide_banner", "-loglevel", "error" }
				.Concat(PinnedInput(Mp4Demuxer, mp4))
				.Concat(new[]
				{
					"-c", "copy", "-f", "hls", "-hls_time", "6", "-hls_playlist_type", "vod",
					"-hls_segment_filename", Path.Combine(outputDirectory, "seg%05d.ts"), Path.Combine(outputDirectory, "index.m3u8")
				}).ToList();

		/// <summary>ffprobe of Resgrid's own MP4 for its duration.</summary>
		public static IReadOnlyList<string> ProbeArguments(string mp4) =>
			new[] { "-v", "error", "-protocol_whitelist", "file", "-f", Mp4Demuxer, "-show_entries", "format=duration",
				"-of", "default=noprint_wrappers=1:nokey=1", mp4 };

		/// <summary>The ffmpeg demuxer for the file, from its first bytes; null when it is not a container Resgrid accepts.</summary>
		public static string DetectDemuxer(string path)
		{
			var header = new byte[SniffBytes];
			int read;
			using (var stream = File.OpenRead(path))
				read = stream.Read(header, 0, header.Length);

			return DetectDemuxer(header.AsSpan(0, read));
		}

		/// <summary>The ffmpeg demuxer for a file that starts with these bytes; null when it is not a container Resgrid accepts.</summary>
		public static string DetectDemuxer(ReadOnlySpan<byte> header)
		{
			// ISO base media (MP4, M4V, MOV, 3GP): a box size then a box type; old QuickTime files may open on moov, mdat, wide or free.
			if (header.Length >= 8)
			{
				var box = System.Text.Encoding.ASCII.GetString(header.Slice(4, 4));
				if (box == "ftyp" || box == "moov" || box == "mdat" || box == "wide" || box == "free" || box == "skip")
					return Mp4Demuxer;
			}

			// Matroska and WebM: the EBML magic.
			if (header.Length >= 4 && header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3)
				return "matroska";

			// MPEG transport stream: the 0x47 sync byte on three consecutive 188-byte packets.
			if (header.Length >= 377 && header[0] == 0x47 && header[188] == 0x47 && header[376] == 0x47)
				return "mpegts";

			// MPEG program stream: a pack header.
			if (header.Length >= 4 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0xBA)
				return "mpeg";

			return null;
		}

		private static string Executable(string configured, string fallback) => string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();

		private static async Task<string> RunAsync(string executable, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
		{
			var start = new ProcessStartInfo(executable)
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			foreach (var argument in arguments)
				start.ArgumentList.Add(argument);

			using var process = new Process { StartInfo = start };
			process.Start();
			var output = process.StandardOutput.ReadToEndAsync();
			var errors = process.StandardError.ReadToEndAsync();

			using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			limit.CancelAfter(timeout);
			try
			{
				await process.WaitForExitAsync(limit.Token);
			}
			catch (OperationCanceledException)
			{
				try { process.Kill(true); } catch (InvalidOperationException) { }
				if (cancellationToken.IsCancellationRequested)
					throw;
				throw new TimeoutException(Path.GetFileName(executable) + " did not finish within " + timeout.TotalMinutes.ToString(CultureInfo.InvariantCulture) + " minutes.");
			}

			var stderr = await errors;
			if (process.ExitCode != 0)
				throw new InvalidOperationException(Path.GetFileName(executable) + " exited with " + process.ExitCode.ToString(CultureInfo.InvariantCulture) + ": " +
					(stderr.Length > 500 ? stderr.Substring(0, 500) : stderr));
			return await output;
		}
	}

	/// <summary>
	/// AI captions (Enhanced AI Ai.Voice) are a hook in T2, not built: this stub says they are unavailable, so captions are uploaded
	/// as WebVTT. Ai.Voice registers its own <see cref="ILmsCaptionGenerator"/> when it lands.
	/// </summary>
	public sealed class UnavailableLmsCaptionGenerator : ILmsCaptionGenerator
	{
		public bool IsAvailable(int departmentId) => false;

		public Task<string> GenerateWebVttAsync(int departmentId, int lmsMediaAssetId, string locale, CancellationToken cancellationToken = default) =>
			Task.FromResult<string>(null);
	}
}
