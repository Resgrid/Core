using System;
using System.IO;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public class SafeImagesTests
	{
		private static byte[] Encode(IImageEncoder encoder, int width = 8, int height = 8, int frames = 1)
		{
			using var image = new Image<Rgba32>(width, height);
			for (var i = 1; i < frames; i++)
				image.Frames.CreateFrame();
			using var stream = new MemoryStream();
			image.Save(stream, encoder);
			return stream.ToArray();
		}

		private static readonly object[] Accepted =
		{
			new object[] { new PngEncoder(), "image/png" }, new object[] { new JpegEncoder(), "image/jpeg" }, new object[] { new GifEncoder(), "image/gif" },
			new object[] { new BmpEncoder(), "image/bmp" }, new object[] { new WebpEncoder(), "image/webp" }
		};

		[TestCaseSource(nameof(Accepted))]
		public void Accepted_formats_validate_and_decode(IImageEncoder encoder, string expected)
		{
			var data = Encode(encoder);

			SafeImages.TryValidate(data, SafeImages.MaxPixels, out var type).Should().BeTrue();
			type.Should().Be(expected);
			using var image = SafeImages.Load(data);
			image.Width.Should().Be(8);
		}

		[Test]
		public void Tiff_is_never_decoded()
		{
			var data = Encode(new TiffEncoder());

			SafeImages.TryValidate(data, SafeImages.MaxPixels, out _).Should().BeFalse();
			FluentActions.Invoking(() => SafeImages.Load(data)).Should().Throw<UnknownImageFormatException>();
			FluentActions.Invoking(() => SafeImages.Load<Rgba32>(data)).Should().Throw<UnknownImageFormatException>();
			FluentActions.Invoking(() => SafeImages.Identify(data)).Should().Throw<UnknownImageFormatException>();
		}

		[Test]
		public void An_image_over_the_limit_is_refused_from_its_header()
		{
			var data = Encode(new PngEncoder(), 100, 100);

			FluentActions.Invoking(() => SafeImages.Load(data, maxPixels: 9_999)).Should().Throw<InvalidImageContentException>();
			using var allowed = SafeImages.Load(data, maxPixels: 10_000);
			allowed.Height.Should().Be(100);
		}

		[Test]
		public void The_frames_of_an_animation_share_a_limit()
		{
			var data = Encode(new GifEncoder(), 100, 100, frames: 6);

			FluentActions.Invoking(() => SafeImages.Load(data, 64, 10_000)).Should().Throw<InvalidImageContentException>();
			using var first = SafeImages.Load(data, 1, 10_000);
			first.Frames.Count.Should().Be(1);
		}

		[TestCase("text/html", "image/png")]
		[TestCase("image/svg+xml", "image/png")]
		[TestCase(null, "image/png")]
		[TestCase("IMAGE/JPEG", "image/jpeg")]
		public void A_stored_type_is_served_only_when_it_is_a_raster_image(string stored, string served) =>
			SafeImages.ServedContentType(stored).Should().Be(served);

		[TestCase(300d, 200d, true)]
		[TestCase(0d, 200d, false)]
		[TestCase(50000d, 50000d, false)]
		[TestCase(double.NaN, 200d, false)]
		[TestCase(double.PositiveInfinity, 200d, false)]
		public void A_crop_cannot_ask_for_an_enormous_resize(double width, double height, bool allowed) =>
			SafeImages.IsScaledSizeAllowed(width, height).Should().Be(allowed);

		[TestCase(null)]
		[TestCase(new byte[0])]
		[TestCase(new byte[] { 1, 2, 3 })]
		public void Bytes_that_are_not_an_image_are_refused(byte[] data) =>
			SafeImages.TryValidate(data, SafeImages.MaxPixels, out _).Should().BeFalse();

		/// <summary>A new Image.Load would bring the TIFF decoder and the unbounded allocation back.</summary>
		[Test]
		public void Production_code_decodes_images_only_through_SafeImages()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln")))
				root = root.Parent;
			if (root == null)
				Assert.Ignore("Source tree not available.");

			foreach (var folder in new[] { "Core", "Web", "Workers", "Providers", "Tools" })
				foreach (var file in Directory.EnumerateFiles(Path.Combine(root.FullName, folder), "*.cs", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
				{
					var path = file.Replace('\\', '/');
					if (path.Contains("/obj/") || path.Contains("/bin/") || path.Contains("/node_modules/") || path.EndsWith("/SafeImages.cs", StringComparison.Ordinal))
						continue;

					var text = File.ReadAllText(file);
					if (!text.Contains("SixLabors", StringComparison.Ordinal))
						continue;

					// The two exceptions read a build-time resource and pass SafeImages' own options.
					text = text.Replace("Image.Load<Rgba32>(stream)", string.Empty).Replace("Image.Identify(decoderOptions, header)", string.Empty)
						.Replace("Image.Load<Rgba32>(decoderOptions, input)", string.Empty);
					System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![A-Za-z])Image\.(Load|LoadAsync|Identify|IdentifyAsync)\b").Should().BeFalse($"{path} should decode through SafeImages");
				}
		}
	}
}
