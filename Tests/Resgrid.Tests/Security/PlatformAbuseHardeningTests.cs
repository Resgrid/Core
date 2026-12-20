using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Import.Media;
using Resgrid.Providers.PdfProvider;
using Resgrid.Services;
using Resgrid.Tests.Security.Live;
using Resgrid.Web.Filters;
using Resgrid.Web.Services.Controllers;
using Resgrid.Web.Services.Filters;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// wkhtmltopdf is a browser: given department text it would run its scripts and fetch whatever URLs it names (internal services,
	/// cloud metadata, the internet) and draw the answers into the PDF. Every render now runs with scripts and local files off and all
	/// network requests sent to a proxy name that can never resolve.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class PdfRendererLockdownTests
	{
		private bool _allowNetwork;

		[SetUp]
		public void SetUp() => _allowNetwork = PrintConfig.PdfRendererAllowNetworkAccess;

		[TearDown]
		public void TearDown() => PrintConfig.PdfRendererAllowNetworkAccess = _allowNetwork;

		[TestCase(null)]
		[TestCase("Letter")]
		[TestCase("A4")]
		public void Every_render_runs_without_scripts_local_files_or_network(string pageSize)
		{
			var args = NRecoProvider.BuildArguments(pageSize);

			args.Should().Contain("--disable-javascript");
			args.Should().Contain("--disable-local-file-access");
			args.Should().Contain("--proxy " + NRecoProvider.BlackholeProxy);
		}

		[Test]
		public void A_blackholed_resource_is_skipped_instead_of_failing_the_render()
		{
			// wkhtmltopdf aborts on a failed load by default, so an external image in call notes would otherwise fail every printout.
			var args = NRecoProvider.BuildArguments(null);

			args.Should().Contain("--load-error-handling ignore").And.Contain("--load-media-error-handling ignore");
		}

		[Test]
		public void The_proxy_is_a_reserved_name_that_never_resolves()
		{
			new Uri(NRecoProvider.BlackholeProxy).Host.Should().EndWith(".invalid");
		}

		[Test]
		public void A_page_size_render_keeps_its_footer()
		{
			NRecoProvider.BuildArguments("Letter").Should().Contain("--footer-right");
			NRecoProvider.BuildArguments(null).Should().NotContain("--footer-right");
		}

		[Test]
		public void Allowing_network_access_still_keeps_scripts_and_local_files_off()
		{
			PrintConfig.PdfRendererAllowNetworkAccess = true;

			var args = NRecoProvider.BuildArguments(null);

			args.Should().NotContain("--proxy");
			args.Should().Contain("--disable-javascript").And.Contain("--disable-local-file-access");
		}

		[Test]
		public void Renders_are_stopped_after_a_minute()
		{
			NRecoProvider.RenderTimeout.Should().Be(TimeSpan.FromSeconds(60));
		}
	}

	/// <summary>
	/// A station that prints its dispatches gets a link the print service downloads without signing in. The link was an encrypted
	/// query that never expired, and the PDF endpoint fetched the export page over HTTP without a user, which that page refuses, so
	/// no printout was ever produced. The link is now signed, names one call and station, and expires; the page is rendered in-process.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallPrintLinkTests
	{
		private string _savedPassphrase;
		private string _savedBaseUrl;
		private int _savedCap;
		private static readonly DateTime Now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

		[SetUp]
		public void SetUp()
		{
			_savedPassphrase = SystemBehaviorConfig.ExternalLinkUrlParamPassphrase;
			_savedBaseUrl = SystemBehaviorConfig.ResgridBaseUrl;
			_savedCap = SessionSecurityConfig.CallPrintRendersPerCallPerHour;
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = "print-link-test-passphrase";
			SystemBehaviorConfig.ResgridBaseUrl = "https://app.example.org/";
		}

		[TearDown]
		public void TearDown()
		{
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = _savedPassphrase;
			SystemBehaviorConfig.ResgridBaseUrl = _savedBaseUrl;
			SessionSecurityConfig.CallPrintRendersPerCallPerHour = _savedCap;
		}

		[Test]
		public void A_link_reads_back_as_the_call_and_station_it_was_made_for()
		{
			var token = CallPrintLinks.CreateToken(4821, 17, Now);

			CallPrintLinks.TryRead(token, out var callId, out var stationId, Now.AddHours(23)).Should().BeTrue();
			callId.Should().Be(4821);
			stationId.Should().Be(17);
		}

		[Test]
		public void A_link_stops_working_after_a_day()
		{
			var token = CallPrintLinks.CreateToken(4821, 0, Now);

			CallPrintLinks.TryRead(token, out _, out _, Now + CallPrintLinks.Lifetime + TimeSpan.FromSeconds(1)).Should().BeFalse();
			CallPrintLinks.Lifetime.Should().Be(TimeSpan.FromHours(24));
		}

		[Test]
		public void Changing_any_part_of_a_link_breaks_it()
		{
			var parts = CallPrintLinks.CreateToken(4821, 17, Now).Split('.');

			string With(int index, string value)
			{
				var copy = (string[])parts.Clone();
				copy[index] = value;
				return string.Join(".", copy);
			}

			CallPrintLinks.TryRead(With(0, "4822"), out _, out _, Now).Should().BeFalse("another call");
			CallPrintLinks.TryRead(With(1, "18"), out _, out _, Now).Should().BeFalse("another station");
			CallPrintLinks.TryRead(With(2, (long.Parse(parts[2]) + 86400).ToString()), out _, out _, Now).Should().BeFalse("a later expiry");
			CallPrintLinks.TryRead(With(3, parts[3].Substring(1) + "A"), out _, out _, Now).Should().BeFalse("another signature");
		}

		[Test]
		public void A_link_signed_with_another_passphrase_is_refused()
		{
			var token = CallPrintLinks.CreateToken(4821, 0, Now);
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = "some-other-installation";

			CallPrintLinks.TryRead(token, out _, out _, Now).Should().BeFalse();
		}

		[TestCase("")]
		[TestCase("   ")]
		public void Without_a_private_passphrase_no_link_is_made_or_accepted(string passphrase)
		{
			var token = CallPrintLinks.CreateToken(4821, 0, Now);
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = passphrase;

			CallPrintLinks.CreateToken(4821, 0, Now).Should().BeNull();
			CallPrintLinks.TryRead(token, out _, out _, Now).Should().BeFalse();
			CallPrintLinks.BuildUrl(null).Should().BeEmpty();
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("not a link")]
		[TestCase("1.2.3")]
		[TestCase("0.0.9999999999.abc")]
		[TestCase("-5.0.9999999999.abc")]
		public void Anything_else_is_refused(string token)
		{
			CallPrintLinks.TryRead(token, out _, out _, Now).Should().BeFalse();
		}

		[Test]
		public void An_overlong_link_is_refused_before_it_is_checked()
		{
			CallPrintLinks.TryRead(new string('1', 500), out _, out _, Now).Should().BeFalse();
		}

		[Test]
		public void The_link_points_at_the_pdf_with_the_token_escaped()
		{
			var token = CallPrintLinks.CreateToken(4821, 17, Now);

			CallPrintLinks.BuildUrl(token).Should().Be("https://app.example.org/User/Dispatch/CallExportPdf?t=" + Uri.EscapeDataString(token));
		}

		[Test]
		public void The_calls_service_issues_signed_links_and_none_without_a_passphrase()
		{
			var calls = new CallsService(
				Mock.Of<ICallsRepository>(), Mock.Of<ICommunicationService>(), Mock.Of<ICallDispatchesRepository>(),
				Mock.Of<ICallTypesRepository>(), Mock.Of<ICallEmailFactory>(), Mock.Of<ICacheProvider>(),
				Mock.Of<ICallNotesRepository>(), Mock.Of<ICallAttachmentRepository>(), Mock.Of<ICallDispatchGroupRepository>(),
				Mock.Of<ICallDispatchUnitRepository>(), Mock.Of<ICallDispatchRoleRepository>(), Mock.Of<IDepartmentCallPriorityRepository>(),
				Mock.Of<IShortenUrlProvider>(), Mock.Of<ICallProtocolsRepository>(), Mock.Of<IGeoLocationProvider>(),
				Mock.Of<IDepartmentsService>(), Mock.Of<ICallReferencesRepository>(), Mock.Of<ICallContactsRepository>(),
				Mock.Of<IIndoorMapService>(), Mock.Of<ICallVideoFeedRepository>(), Mock.Of<ICallNumberingService>(),
				new Lazy<IProtectedWriteService>(() => Mock.Of<IProtectedWriteService>()));

			var url = calls.GetCallPdfUrl(4821, true, 17);
			var token = Uri.UnescapeDataString(url.Substring(url.IndexOf("?t=", StringComparison.Ordinal) + 3));

			CallPrintLinks.TryRead(token, out var callId, out var stationId).Should().BeTrue();
			callId.Should().Be(4821);
			stationId.Should().Be(17);

			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = "";
			calls.GetCallPdfUrl(4821, true, 17).Should().BeEmpty();
		}

		[Test]
		public async Task Renders_are_capped_per_call_not_per_address()
		{
			SessionSecurityConfig.CallPrintRendersPerCallPerHour = 2;
			var limiter = new PublicFormRateLimiter(new InMemoryCacheProvider());

			var results = new List<bool>();
			for (var i = 0; i < 3; i++)
				results.Add(await limiter.TryAcquireAsync(PublicFormLimit.CallExportPdf, "call:4821"));

			results.Should().Equal(true, true, false);
			(await limiter.TryAcquireAsync(PublicFormLimit.CallExportPdf, "call:4822")).Should().BeTrue();
		}
	}

	/// <summary>What a station printout carries inline: the renderer fetches nothing, so its stylesheet and images go in the page.</summary>
	[TestFixture]
	public class CallPrintoutContentTests
	{
		private static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
		private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
		private static readonly byte[] Gif = Encoding.ASCII.GetBytes("GIF89a....");

		private static CallAttachment Image(int id, byte[] data) => new CallAttachment { CallAttachmentId = id, CallAttachmentType = 2, Data = data };

		[Test]
		public void Jpeg_png_and_gif_images_go_in_as_data_uris()
		{
			var images = Resgrid.Web.Areas.User.Controllers.DispatchController.BuildPrintImages(new[] { Image(1, Jpeg), Image(2, Png), Image(3, Gif) });

			images[1].Should().StartWith("data:image/jpeg;base64,");
			images[2].Should().StartWith("data:image/png;base64,");
			images[3].Should().StartWith("data:image/gif;base64,");
		}

		[Test]
		public void Anything_that_is_not_image_bytes_is_left_out_whatever_it_is_called()
		{
			var svg = Image(1, Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><image href=\"http://169.254.169.254/\"/></svg>"));
			svg.FileName = "photo.jpg";
			var html = Image(2, Encoding.UTF8.GetBytes("<html><img src=\"http://internal/\"></html>"));

			Resgrid.Web.Areas.User.Controllers.DispatchController.BuildPrintImages(new[] { svg, html }).Should().BeEmpty();
		}

		[Test]
		public void Deleted_restricted_encrypted_and_non_image_attachments_are_left_out()
		{
			var deleted = Image(1, Jpeg);
			deleted.IsDeleted = true;
			var privateVoice = Image(2, Jpeg);
			privateVoice.IsPrivateVoiceRecording = true;
			var enveloped = Image(3, Encoding.ASCII.GetBytes(ProtectedDataEnvelope.BinaryPrefix).Concat(Jpeg).ToArray());
			var audio = new CallAttachment { CallAttachmentId = 4, CallAttachmentType = 1, Data = Jpeg };
			var empty = Image(5, Array.Empty<byte>());

			Resgrid.Web.Areas.User.Controllers.DispatchController.BuildPrintImages(new[] { deleted, privateVoice, enveloped, audio, empty, null }).Should().BeEmpty();
		}

		[Test]
		public void Oversized_images_are_left_out_and_the_total_is_capped()
		{
			byte[] JpegOf(int size)
			{
				var data = new byte[size];
				Jpeg.CopyTo(data, 0);
				return data;
			}

			var tooBig = Image(1, JpegOf(Resgrid.Web.Areas.User.Controllers.DispatchController.PrintImageMaxBytes + 1));
			var threeMb = Enumerable.Range(2, 5).Select(id => Image(id, JpegOf(3 * 1024 * 1024))).ToList();

			var images = Resgrid.Web.Areas.User.Controllers.DispatchController.BuildPrintImages(new[] { tooBig }.Concat(threeMb));

			images.Should().NotContainKey(1);
			images.Should().HaveCount(4, "12 MB in all fits four 3 MB images");
		}

		[Test]
		public void The_inline_stylesheet_fetches_nothing_and_cannot_close_its_style_element()
		{
			var css = "@import url(http://evil.example/x.css);@font-face{font-family:'G';src:url(../fonts/g.eot)}" +
			          ".a{background:url(http://169.254.169.254/latest)}.b{color:red}</style><img src=http://x>";

			var safe = Resgrid.Web.Areas.User.Controllers.DispatchController.PrintStylesheet(css);

			safe.Should().NotContain("url(").And.NotContain("@import").And.NotContain("@font-face").And.NotContain("</style");
			safe.Should().Contain(".b{color:red}");
			Resgrid.Web.Areas.User.Controllers.DispatchController.PrintStylesheet(null).Should().BeNull();
		}
	}

	/// <summary>
	/// The three "is it taken" lookups behind sign up had only "TODO: Rate limit", and the configured IP rules named /api/... paths the
	/// controller is not routed at. They now share one per-address hourly cap across servers.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class RegistrationLookupLimitTests
	{
		private int _savedCap;
		private Mock<IUsersService> _users;
		private Mock<IDepartmentsService> _departments;
		private PublicFormRateLimiter _limiter;

		[SetUp]
		public void SetUp()
		{
			_savedCap = SessionSecurityConfig.RegistrationLookupIpLimitPerHour;
			SessionSecurityConfig.RegistrationLookupIpLimitPerHour = 3;
			_users = new Mock<IUsersService>();
			_departments = new Mock<IDepartmentsService>();
			_limiter = new PublicFormRateLimiter(new InMemoryCacheProvider());
		}

		[TearDown]
		public void TearDown() => SessionSecurityConfig.RegistrationLookupIpLimitPerHour = _savedCap;

		private DepartmentRegistrationController Controller(string ip)
		{
			var http = new DefaultHttpContext();
			http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
			return new DepartmentRegistrationController(_departments.Object, _users.Object, null, null, null, null, null, null, _limiter)
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
		}

		private static int? StatusOf<T>(ActionResult<T> result) => (result.Result as IStatusCodeActionResult)?.StatusCode;

		[Test]
		public async Task Lookups_share_one_cap_and_are_refused_with_429_past_it()
		{
			var controller = Controller("203.0.113.9");

			StatusOf(await controller.CheckIfEmailInUse("a@example.org", CancellationToken.None)).Should().NotBe(429);
			StatusOf(await controller.CheckIfUserNameUsed("someone", CancellationToken.None)).Should().NotBe(429);
			StatusOf(await controller.CheckIfDepartmentNameUsed("Station 9", CancellationToken.None)).Should().NotBe(429);

			StatusOf(await controller.CheckIfEmailInUse("b@example.org", CancellationToken.None)).Should().Be(429);
			_users.Verify(u => u.GetUserByEmail("b@example.org"), Times.Never);
		}

		[Test]
		public async Task Another_address_keeps_its_own_lookups()
		{
			for (var i = 0; i < 4; i++)
				await Controller("203.0.113.9").CheckIfEmailInUse("a@example.org", CancellationToken.None);

			StatusOf(await Controller("198.51.100.4").CheckIfEmailInUse("a@example.org", CancellationToken.None)).Should().NotBe(429);
		}

		[Test]
		public async Task Register_counts_against_the_registration_forms_cap_whatever_the_ip_rules_say()
		{
			var savedRegisterCap = SessionSecurityConfig.RegisterIpLimitPerHour;
			SessionSecurityConfig.RegisterIpLimitPerHour = 1;
			try
			{
				// An invalid model stops before the registration is passed on, so nothing leaves the test.
				var controller = Controller("203.0.113.9");
				controller.ModelState.AddModelError("DepartmentName", "required");

				StatusOf(await controller.Register(new Resgrid.Web.Services.Models.DepartmentCreationInput(), CancellationToken.None)).Should().Be(400);
				StatusOf(await controller.Register(new Resgrid.Web.Services.Models.DepartmentCreationInput(), CancellationToken.None)).Should().Be(429);
			}
			finally
			{
				SessionSecurityConfig.RegisterIpLimitPerHour = savedRegisterCap;
			}
		}
	}

	/// <summary>
	/// LMS video uploads went to ffmpeg with no container named, so ffmpeg probed them, and a playlist (or an AVI carrying one) would
	/// have made it open every URL or local file it listed. The container is now read from the file's own bytes and pinned, only local
	/// files may be opened, and only the first video and audio streams are read.
	/// </summary>
	[TestFixture]
	public class LmsVideoTranscoderPinTests
	{
		private static byte[] Bytes(params byte[] b) => b;

		private static byte[] Ascii(string text, int padTo = 0)
		{
			var bytes = Encoding.ASCII.GetBytes(text).ToList();
			while (bytes.Count < padTo)
				bytes.Add(0);
			return bytes.ToArray();
		}

		[Test]
		public void Iso_media_files_are_read_as_mp4()
		{
			FfmpegLmsVideoTranscoder.DetectDemuxer(Ascii("\0\0\0\u0018ftypmp42", 32)).Should().Be("mov");
			FfmpegLmsVideoTranscoder.DetectDemuxer(Ascii("\0\0\0\u0014ftypqt  ", 32)).Should().Be("mov");
			FfmpegLmsVideoTranscoder.DetectDemuxer(Ascii("\0\0\0\u0008wide\0\0\0\0mdat", 32)).Should().Be("mov");
		}

		[Test]
		public void Matroska_and_webm_are_read_as_matroska()
		{
			FfmpegLmsVideoTranscoder.DetectDemuxer(Bytes(0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81)).Should().Be("matroska");
		}

		[Test]
		public void Mpeg_streams_are_read_as_mpeg()
		{
			var ts = new byte[400];
			ts[0] = ts[188] = ts[376] = 0x47;
			FfmpegLmsVideoTranscoder.DetectDemuxer(ts).Should().Be("mpegts");
			FfmpegLmsVideoTranscoder.DetectDemuxer(Bytes(0x00, 0x00, 0x01, 0xBA, 0x44, 0x00)).Should().Be("mpeg");
		}

		[TestCase("RIFF\u0010\0\0\0AVI LIST")]
		[TestCase("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:10.0,\nfile:///etc/passwd\n")]
		[TestCase("ffconcat version 1.0\nfile 'http://169.254.169.254/latest/meta-data/'\n")]
		[TestCase("<?xml version=\"1.0\"?><MPD></MPD>")]
		[TestCase("")]
		public void Playlists_avi_and_anything_else_are_refused(string content)
		{
			FfmpegLmsVideoTranscoder.DetectDemuxer(Ascii(content)).Should().BeNull();
		}

		private static void ShouldPinInput(IReadOnlyList<string> args, string demuxer, string path)
		{
			var input = args.ToList().IndexOf("-i");
			input.Should().BeGreaterThan(0);
			args[input + 1].Should().Be(path);

			var whitelist = args.ToList().IndexOf("-protocol_whitelist");
			whitelist.Should().BeInRange(0, input);
			args[whitelist + 1].Should().Be("file");

			var format = args.ToList().IndexOf("-f");
			format.Should().BeInRange(0, input);
			args[format + 1].Should().Be(demuxer);
		}

		[Test]
		public void The_transcode_reads_only_the_pinned_upload_and_its_first_video_and_audio()
		{
			var args = FfmpegLmsVideoTranscoder.TranscodeArguments("matroska", "/work/source", "/work/out/video.mp4");

			ShouldPinInput(args, "matroska", "/work/source");
			args.Should().ContainInOrder("-map", "0:v:0", "-map", "0:a:0?");
			args.Should().Contain("-sn").And.Contain("-dn").And.Contain("-nostdin");
		}

		[Test]
		public void The_segmenting_pass_and_the_probe_read_resgrids_own_mp4_under_the_same_pins()
		{
			ShouldPinInput(FfmpegLmsVideoTranscoder.SegmentArguments("/work/out/video.mp4", "/work/out"), "mov", "/work/out/video.mp4");

			var probe = FfmpegLmsVideoTranscoder.ProbeArguments("/work/out/video.mp4");
			probe.Should().ContainInOrder("-protocol_whitelist", "file", "-f", "mov");
			probe.Last().Should().Be("/work/out/video.mp4");
		}

		[Test]
		public async Task A_playlist_upload_is_refused_before_ffmpeg_runs()
		{
			var source = System.IO.Path.GetTempFileName();
			try
			{
				await System.IO.File.WriteAllTextAsync(source, "#EXTM3U\n#EXTINF:10.0,\nfile:///etc/passwd\n");

				var act = () => new FfmpegLmsVideoTranscoder().TranscodeAsync(source, System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N")));

				await act.Should().ThrowAsync<System.IO.InvalidDataException>();
			}
			finally
			{
				System.IO.File.Delete(source);
			}
		}
	}

	/// <summary>
	/// A POI import could make up to 5,000 paid geocoder calls per file, file after file. Each department now has a daily lookup
	/// budget (smaller on the free plan), granted in part when only part is left.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class GeocodeLookupBudgetTests
	{
		private int _savedPaid;
		private int _savedFree;
		private Dictionary<string, long> _counts;
		private DepartmentAbuseLimiter _limiter;

		[SetUp]
		public void SetUp()
		{
			_savedPaid = AbuseProtectionConfig.DepartmentGeocodeLookupsPerDay;
			_savedFree = AbuseProtectionConfig.FreePlanGeocodeLookupsPerDay;
			AbuseProtectionConfig.DepartmentGeocodeLookupsPerDay = 100;
			AbuseProtectionConfig.FreePlanGeocodeLookupsPerDay = 10;

			_counts = new Dictionary<string, long>();
			var cache = new Mock<ICacheProvider>();
			cache.Setup(c => c.IncrementByAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, long amount, TimeSpan _) => _counts[key] = _counts.GetValueOrDefault(key) + amount);
			_limiter = new DepartmentAbuseLimiter(cache.Object);
		}

		[TearDown]
		public void TearDown()
		{
			AbuseProtectionConfig.DepartmentGeocodeLookupsPerDay = _savedPaid;
			AbuseProtectionConfig.FreePlanGeocodeLookupsPerDay = _savedFree;
		}

		[Test]
		public async Task A_free_plan_department_gets_what_is_left_of_its_budget_then_nothing()
		{
			(await _limiter.AcquireGeocodeLookupsAsync(15065, true, 6)).Should().Be(6);
			(await _limiter.AcquireGeocodeLookupsAsync(15065, true, 6)).Should().Be(4);
			(await _limiter.AcquireGeocodeLookupsAsync(15065, true, 3)).Should().Be(0);

			// Refused lookups are not counted, so the window holds exactly the budget.
			_counts.Values.Single().Should().Be(10);
		}

		[Test]
		public async Task A_paid_department_has_the_larger_budget()
		{
			(await _limiter.AcquireGeocodeLookupsAsync(20, false, 60)).Should().Be(60);
			(await _limiter.AcquireGeocodeLookupsAsync(20, false, 60)).Should().Be(40);
		}

		[Test]
		public async Task A_cap_of_zero_turns_the_budget_off()
		{
			AbuseProtectionConfig.FreePlanGeocodeLookupsPerDay = 0;

			(await _limiter.AcquireGeocodeLookupsAsync(15065, true, 5000)).Should().Be(5000);
			_counts.Should().BeEmpty();
		}

		[Test]
		public async Task A_cache_that_cannot_count_lets_the_lookups_through()
		{
			var cache = new Mock<ICacheProvider>();
			cache.Setup(c => c.IncrementByAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<TimeSpan>())).ReturnsAsync(0L);

			(await new DepartmentAbuseLimiter(cache.Object).AcquireGeocodeLookupsAsync(15065, true, 50)).Should().Be(50);
		}
	}

	/// <summary>
	/// A department made through sign up is not active until the member who registered it verifies their email, so a department made
	/// with someone else's address sends nothing (no messages, no calls, no workflows) and costs nothing.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class DepartmentActivationServiceTests
	{
		private const int DepartmentId = 15100;
		private const string OwnerId = "owner-1";

		private bool _savedRule;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IDepartmentsService> _departments;
		private Mock<IUserProfileService> _profiles;
		private Mock<IUsersService> _users;
		private Mock<IEmailService> _email;
		private DepartmentSetting _mark;
		private UserProfile _owner;

		[SetUp]
		public void SetUp()
		{
			_savedRule = VerificationConfig.RequireVerifiedEmailToActivateNewDepartments;
			VerificationConfig.RequireVerifiedEmailToActivateNewDepartments = true;

			_mark = null;
			_owner = new UserProfile { UserId = OwnerId, FirstName = "Pat", LastName = "Doe", EmailVerified = false };
			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(s => s.GetSettingByTypeAsync(DepartmentId, DepartmentSettingTypes.PendingEmailActivation)).ReturnsAsync(() => _mark);
			_settings.Setup(s => s.SaveOrUpdateSettingAsync(DepartmentId, It.IsAny<string>(), DepartmentSettingTypes.PendingEmailActivation, It.IsAny<CancellationToken>()))
				.Callback((int id, string value, DepartmentSettingTypes type, CancellationToken _) => _mark = new DepartmentSetting { DepartmentId = id, Setting = value, SettingType = (int)type })
				.ReturnsAsync(() => _mark);
			_settings.Setup(s => s.DeleteSettingAsync(DepartmentId, DepartmentSettingTypes.PendingEmailActivation, It.IsAny<CancellationToken>()))
				.ReturnsAsync(() =>
				{
					var had = _mark != null;
					_mark = null;
					return had;
				});
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Kundenservice", ManagingUserId = OwnerId });
			_profiles = new Mock<IUserProfileService>();
			_profiles.Setup(p => p.GetProfileByUserIdAsync(OwnerId, It.IsAny<bool>())).ReturnsAsync(() => _owner);
			_users = new Mock<IUsersService>();
			_users.Setup(u => u.GetUserById(OwnerId, It.IsAny<bool>())).Returns(new Resgrid.Model.Identity.IdentityUser { Id = OwnerId, UserName = "pat", Email = "pat@example.org" });
			_email = new Mock<IEmailService>();
		}

		[TearDown]
		public void TearDown() => VerificationConfig.RequireVerifiedEmailToActivateNewDepartments = _savedRule;

		private DepartmentActivationService Service(ICacheProvider cache = null) =>
			new DepartmentActivationService(_settings.Object, _departments.Object, _profiles.Object, _users.Object, _email.Object, cache ?? new InMemoryCacheProvider());

		[Test]
		public async Task A_department_made_before_the_rule_is_active_and_is_only_read_once()
		{
			var cache = new InMemoryCacheProvider();

			(await Service(cache).IsPendingAsync(DepartmentId)).Should().BeFalse();
			(await Service(cache).IsPendingAsync(DepartmentId)).Should().BeFalse();

			_settings.Verify(s => s.GetSettingByTypeAsync(DepartmentId, DepartmentSettingTypes.PendingEmailActivation), Times.Once);
		}

		[TestCase(null)]
		[TestCase(false)]
		public async Task A_new_department_is_pending_until_its_owner_verifies(bool? verified)
		{
			_owner.EmailVerified = verified;
			var service = Service();

			await service.MarkPendingAsync(DepartmentId);

			(await service.IsPendingAsync(DepartmentId)).Should().BeTrue();
			_email.Verify(e => e.SendWelcomeEmail(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task The_first_request_after_the_owner_verifies_activates_the_department_and_sends_the_welcome_email_once()
		{
			var cache = new InMemoryCacheProvider();
			await Service(cache).MarkPendingAsync(DepartmentId);
			(await Service(cache).IsPendingAsync(DepartmentId)).Should().BeTrue();

			_owner.EmailVerified = true;

			(await Service(cache).IsPendingAsync(DepartmentId)).Should().BeFalse();
			(await Service(cache).IsPendingAsync(DepartmentId)).Should().BeFalse();

			_mark.Should().BeNull();
			_email.Verify(e => e.SendWelcomeEmail("Kundenservice", "Pat Doe", "pat@example.org", "pat", DepartmentId), Times.Once);
		}

		[Test]
		public async Task A_pending_department_whose_cache_was_lost_is_still_pending()
		{
			await Service(new InMemoryCacheProvider()).MarkPendingAsync(DepartmentId);

			(await Service(new InMemoryCacheProvider()).IsPendingAsync(DepartmentId)).Should().BeTrue();
		}

		[Test]
		public async Task With_the_rule_off_nothing_is_marked_or_pending()
		{
			VerificationConfig.RequireVerifiedEmailToActivateNewDepartments = false;
			_mark = new DepartmentSetting { DepartmentId = DepartmentId, Setting = "1" };

			await Service().MarkPendingAsync(DepartmentId);
			(await Service().IsPendingAsync(DepartmentId)).Should().BeFalse();

			_settings.Verify(s => s.SaveOrUpdateSettingAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DepartmentSettingTypes>(), It.IsAny<CancellationToken>()), Times.Never);
		}
	}

	/// <summary>The web app and API gates in front of a department that is not active yet.</summary>
	[TestFixture]
	public class DepartmentActivationGateTests
	{
		private const int DepartmentId = 15100;

		private static (ActionExecutingContext Context, Func<bool> NextCalled, ActionExecutionDelegate Next) Request(string controller, string action,
			string method = "GET", string area = "User", bool signedIn = true, IEnumerable<object> metadata = null)
		{
			var http = new DefaultHttpContext();
			http.Request.Method = method;
			if (signedIn)
				http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, "owner-1"),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"));

			var routes = new RouteData();
			routes.Values["area"] = area;
			routes.Values["controller"] = controller;
			routes.Values["action"] = action;
			var descriptor = new ActionDescriptor { EndpointMetadata = (metadata ?? Array.Empty<object>()).ToList() };
			var actionContext = new ActionContext(http, routes, descriptor);
			var filters = new List<IFilterMetadata>();
			var context = new ActionExecutingContext(actionContext, filters, new Dictionary<string, object>(), null);

			var called = false;
			ActionExecutionDelegate next = () =>
			{
				called = true;
				return Task.FromResult(new ActionExecutedContext(actionContext, filters, null));
			};

			return (context, () => called, next);
		}

		private static IDepartmentActivationService Pending(bool pending)
		{
			var activation = new Mock<IDepartmentActivationService>();
			activation.Setup(a => a.IsPendingAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(pending);
			return activation.Object;
		}

		[Test]
		public async Task A_pending_department_is_sent_to_its_profile_from_any_other_page()
		{
			var (context, nextCalled, next) = Request("Dispatch", "Dashboard");

			await new RequireDepartmentActivationFilter(Pending(true)).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeFalse();
			var redirect = context.Result.Should().BeOfType<RedirectToActionResult>().Subject;
			redirect.ActionName.Should().Be("EditUserProfile");
			redirect.ControllerName.Should().Be("Home");
			redirect.RouteValues["userId"].Should().Be("owner-1");
		}

		[TestCase("Messages", "Compose", "POST")]
		[TestCase("Workflows", "New", "POST")]
		[TestCase("Mapping", "ImportPois", "POST")]
		public async Task A_pending_department_cannot_post_anything_else(string controller, string action, string method)
		{
			var (context, nextCalled, next) = Request(controller, action, method);

			await new RequireDepartmentActivationFilter(Pending(true)).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeFalse();
			context.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);
		}

		[TestCase("Home", "EditUserProfile", "GET")]
		[TestCase("Home", "EditUserProfile", "POST")]
		[TestCase("Home", "SendContactVerificationCode", "POST")]
		[TestCase("Home", "ConfirmContactVerificationCode", "POST")]
		[TestCase("Subscription", "SelectRegistrationPlan", "GET")]
		[TestCase("Account", "DeleteAccount", "POST")]
		public async Task A_pending_department_can_verify_fix_its_address_choose_a_plan_or_leave(string controller, string action, string method)
		{
			var (context, nextCalled, next) = Request(controller, action, method);

			await new RequireDepartmentActivationFilter(Pending(true)).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeTrue();
			context.HttpContext.Items.Should().ContainKey(RequireDepartmentActivationFilter.PendingItemKey);
		}

		[Test]
		public async Task An_active_department_is_untouched()
		{
			var (context, nextCalled, next) = Request("Messages", "Compose", "POST");

			await new RequireDepartmentActivationFilter(Pending(false)).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeTrue();
			context.HttpContext.Items.Should().NotContainKey(RequireDepartmentActivationFilter.PendingItemKey);
		}

		[Test]
		public async Task A_check_that_fails_lets_the_request_through()
		{
			var activation = new Mock<IDepartmentActivationService>();
			activation.Setup(a => a.IsPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("redis down"));
			var (context, nextCalled, next) = Request("Messages", "Compose", "POST");

			await new RequireDepartmentActivationFilter(activation.Object).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeTrue();
		}

		[Test]
		public async Task The_api_refuses_a_pending_department_with_a_problem_it_can_show()
		{
			var (context, nextCalled, next) = Request("Messages", "SendMessage", "POST", area: null);

			await new DepartmentActivationActionFilter(Pending(true)).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeFalse();
			var result = context.Result.Should().BeOfType<ObjectResult>().Subject;
			result.StatusCode.Should().Be(403);
			result.Value.Should().BeOfType<ProblemDetails>().Which.Type.Should().Be(DepartmentActivationActionFilter.ProblemType);
		}

		[Test]
		public async Task The_api_lets_a_pending_department_sign_in_and_verify()
		{
			var (context, nextCalled, next) = Request("ContactVerification", "ConfirmVerificationCode", "POST", area: null,
				metadata: new object[] { new AllowBeforeDepartmentActivationAttribute() });

			await new DepartmentActivationActionFilter(Pending(true)).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeTrue();
		}

		[Test]
		public async Task The_api_leaves_signed_out_requests_alone()
		{
			var (context, nextCalled, next) = Request("Connect", "Token", "POST", area: null, signedIn: false);

			await new DepartmentActivationActionFilter(Pending(true)).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeTrue();
		}

		[Test]
		public async Task The_api_lets_an_anonymous_endpoint_through_even_with_a_pending_departments_bearer_token()
		{
			// The default scheme authenticates any request carrying a token, so an app signed in to a pending department still
			// sends one to [AllowAnonymous] endpoints such as health and config.
			var (context, nextCalled, next) = Request("Health", "GetCurrent", "GET", area: null,
				metadata: new object[] { new Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute() });

			await new DepartmentActivationActionFilter(Pending(true)).OnActionExecutionAsync(context, next);

			nextCalled().Should().BeTrue();
		}

		[Test]
		public void The_sign_in_verification_and_session_api_controllers_stay_open()
		{
			typeof(Resgrid.Web.Services.Controllers.v4.ConnectController).GetCustomAttributes(typeof(AllowBeforeDepartmentActivationAttribute), true).Should().NotBeEmpty();
			typeof(Resgrid.Web.Services.Controllers.v4.ContactVerificationController).GetCustomAttributes(typeof(AllowBeforeDepartmentActivationAttribute), true).Should().NotBeEmpty();
			typeof(Resgrid.Web.Services.Controllers.v4.SessionsController).GetCustomAttributes(typeof(AllowBeforeDepartmentActivationAttribute), true).Should().NotBeEmpty();
		}
	}
}
