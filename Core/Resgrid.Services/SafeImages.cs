using System;
using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace Resgrid.Services
{
	/// <summary>
	/// The one place image bytes from outside are decoded. Every decode of an upload, a stored image or a fetched tile
	/// goes through here instead of <c>Image.Load</c>, for two reasons:
	/// <list type="bullet">
	/// <item>Only PNG, JPEG, GIF, BMP and WebP are recognised. ImageSharp's TIFF codec has memory-corruption and hang
	/// advisories (GHSA-v76p-62qx-wwq2, GHSA-wmxv-xphr-5c9g, GHSA-j9gm-c75j-xc9q, GHSA-jjfr-hcj7-qf5w,
	/// GHSA-j3p4-wp97-rph4) fixed only in 3.2.0, whose build needs a Six Labors licence key.</item>
	/// <item>The header is read first and an image over the pixel limit is refused before its pixels are allocated, so a
	/// few kilobytes cannot ask for gigabytes.</item>
	/// </list>
	/// </summary>
	public static class SafeImages
	{
		/// <summary>Photos, avatars and attachments: larger than any phone camera's default output.</summary>
		public const long MaxPixels = 40_000_000;

		/// <summary>Floor plans and custom map layers, which are legitimately large scans.</summary>
		public const long MaxMapPixels = 150_000_000;

		/// <summary>The longest edge an avatar crop may scale to. The cropper sends its on-screen size, far below this.</summary>
		public const int MaxScaledEdge = 8000;

		private const int AnimationPixelMultiple = 4;

		private static readonly string[] ServedTypes = { "image/png", "image/jpeg", "image/gif", "image/bmp", "image/webp" };

		private static readonly Configuration Formats = new Configuration(
			new PngConfigurationModule(),
			new JpegConfigurationModule(),
			new GifConfigurationModule(),
			new BmpConfigurationModule(),
			new WebpConfigurationModule());

		public static DecoderOptions Options(uint maxFrames = 1) => new DecoderOptions { Configuration = Formats, MaxFrames = maxFrames };

		/// <summary>The image's header. Throws <see cref="UnknownImageFormatException"/> for anything but the accepted formats.</summary>
		public static ImageInfo Identify(byte[] data)
		{
			using var stream = new MemoryStream(data, writable: false);
			return Image.Identify(Options(), stream);
		}

		/// <summary>
		/// The content type to serve a stored image with. A stored type can be whatever an old upload claimed, and
		/// echoing "text/html" back would run the image's text chunks as a page of this site.
		/// </summary>
		public static string ServedContentType(string stored)
		{
			var type = (stored ?? string.Empty).Trim().ToLowerInvariant();
			return Array.IndexOf(ServedTypes, type) >= 0 ? type : "image/png";
		}

		/// <summary>Whether a posted resize target is a real size and not a request for gigabytes. NaN and infinity fail too.</summary>
		public static bool IsScaledSizeAllowed(double width, double height) =>
			width >= 1 && width <= MaxScaledEdge && height >= 1 && height <= MaxScaledEdge;

		/// <summary>
		/// Checks an upload without decoding it: true, with the type its own bytes declare, when it is an accepted format
		/// within the limit.
		/// </summary>
		public static bool TryValidate(byte[] data, long maxPixels, out string contentType)
		{
			contentType = null;
			try
			{
				EnsureWithinLimit(data, 1, maxPixels);
				contentType = ServedContentType(Identify(data).Metadata.DecodedImageFormat?.DefaultMimeType);
				return true;
			}
			catch (Exception ex) when (ex is ImageFormatException or NotSupportedException or ArgumentException)
			{
				return false;
			}
		}

		public static Image Load(byte[] data, uint maxFrames = 1, long maxPixels = MaxPixels)
		{
			EnsureWithinLimit(data, maxFrames, maxPixels);
			using var stream = new MemoryStream(data, writable: false);
			return Image.Load(Options(maxFrames), stream);
		}

		public static Image<TPixel> Load<TPixel>(byte[] data, long maxPixels = MaxPixels) where TPixel : unmanaged, IPixel<TPixel>
		{
			EnsureWithinLimit(data, 1, maxPixels);
			using var stream = new MemoryStream(data, writable: false);
			return Image.Load<TPixel>(Options(), stream);
		}

		/// <summary>Reads the header only. Too large is an <see cref="InvalidImageContentException"/>, which callers already treat as a refused image.</summary>
		private static void EnsureWithinLimit(byte[] data, uint maxFrames, long maxPixels)
		{
			if (data == null || data.Length == 0)
				throw new UnknownImageFormatException("The image is empty.");

			using var stream = new MemoryStream(data, writable: false);
			var info = Image.Identify(Options(maxFrames), stream);
			var pixels = (long)info.Width * info.Height;

			// Every frame of an animation is held at full size, so the frames together get a limit of their own.
			var frames = Math.Clamp((long)info.FrameMetadataCollection.Count, 1, maxFrames);
			if (pixels > maxPixels || pixels * frames > maxPixels * AnimationPixelMultiple)
				throw new InvalidImageContentException($"The image is {info.Width}x{info.Height} with {frames} frame(s), over the {maxPixels / 1_000_000} megapixel limit.");
		}
	}
}
