using System;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Web.Services.Controllers.v4;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Signed anonymous file-link validation (CallFiles/GetFile): expiring three-part links are
	/// enforced, legacy two-part links survive only while the transition flag allows them, and
	/// malformed payloads always read as invalid.
	/// </summary>
	[TestFixture]
	public class CallFilesSignedLinkTests
	{
		private bool _originalAllowLegacy;

		[SetUp]
		public void SetUp() => _originalAllowLegacy = SecurityConfig.AllowLegacySignedFileLinks;

		[TearDown]
		public void TearDown() => SecurityConfig.AllowLegacySignedFileLinks = _originalAllowLegacy;

		[Test]
		public void Unexpired_three_part_link_is_valid()
		{
			var payload = $"42|17|{DateTime.UtcNow.AddHours(1).Ticks}";

			CallFilesController.TryValidateSignedFileQuery(payload, out var dept, out var attachment).Should().BeTrue();
			dept.Should().Be(42);
			attachment.Should().Be(17);
		}

		[Test]
		public void Expired_link_is_refused()
		{
			var payload = $"42|17|{DateTime.UtcNow.AddMinutes(-1).Ticks}";

			CallFilesController.TryValidateSignedFileQuery(payload, out _, out _).Should().BeFalse();
		}

		[Test]
		public void Legacy_two_part_link_honors_the_transition_flag()
		{
			SecurityConfig.AllowLegacySignedFileLinks = true;
			CallFilesController.TryValidateSignedFileQuery("42|17", out _, out _).Should().BeTrue();

			SecurityConfig.AllowLegacySignedFileLinks = false;
			CallFilesController.TryValidateSignedFileQuery("42|17", out _, out _).Should().BeFalse();
		}

		[TestCase(true, false)]
		[TestCase(false, true)]
		public async Task Signed_get_and_head_refuse_restricted_recordings(bool verified, bool unverified)
		{
			var calls = new Mock<ICallsService>(MockBehavior.Strict);
			calls.Setup(service => service.GetCallAttachmentAsync(17)).ReturnsAsync(new CallAttachment
			{
				CallAttachmentId = 17, CallId = 51, FileName = "call.mp3", Data = [1, 2],
				IsPrivateVoiceRecording = verified, IsUnverifiedVoiceRecording = unverified
			});
			var controller = new CallFilesController(calls.Object, null, null, null, null, null);
			var query = Convert.ToBase64String(Encoding.UTF8.GetBytes(SymmetricEncryption.Encrypt(
				$"42|17|{DateTime.UtcNow.AddHours(1).Ticks}", SystemBehaviorConfig.ExternalLinkUrlParamPassphrase)));

			(await controller.GetFile(query)).Should().BeOfType<NotFoundResult>();
			(await controller.GetFileHead(query)).Should().BeOfType<NotFoundResult>();
			calls.Verify(service => service.GetCallAttachmentAsync(17), Times.Exactly(2));
		}

		[TestCase("login.htm")]
		[TestCase("page.html")]
		[TestCase("drawing.svg")]
		[TestCase("feed.xml")]
		[TestCase("script.js")]
		public async Task A_file_that_could_run_script_downloads_sandboxed_instead_of_opening_on_the_api_host(string fileName)
		{
			var result = await GetSignedFile(fileName, out var controller);

			var file = result.Should().BeOfType<FileContentResult>().Subject;
			file.ContentType.Should().Be("application/octet-stream");
			file.FileDownloadName.Should().Be(fileName);
			controller.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
			controller.Response.Headers["Content-Security-Policy"].ToString().Should().Contain("sandbox");
		}

		[TestCase("photo.jpg", "image/jpeg")]
		[TestCase("photo.png", "image/png")]
		[TestCase("report.pdf", "application/pdf")]
		[TestCase("noextension", "image/png")]
		public async Task Images_and_pdfs_still_open_in_the_browser(string fileName, string contentType)
		{
			var result = await GetSignedFile(fileName, out var controller);

			var file = result.Should().BeOfType<FileContentResult>().Subject;
			file.ContentType.Should().Be(contentType);
			file.FileDownloadName.Should().BeNullOrEmpty();
			controller.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
		}

		private static Task<ActionResult> GetSignedFile(string fileName, out CallFilesController controller)
		{
			var calls = new Mock<ICallsService>();
			calls.Setup(service => service.GetCallAttachmentAsync(17)).ReturnsAsync(new CallAttachment
			{
				CallAttachmentId = 17, CallId = 51, FileName = fileName, Data = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>")
			});
			calls.Setup(service => service.GetCallByIdAsync(51, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 51, DepartmentId = 42 });
			controller = new CallFilesController(calls.Object, null, null, null, null, null)
			{
				ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
			};
			var query = Convert.ToBase64String(Encoding.UTF8.GetBytes(SymmetricEncryption.Encrypt(
				$"42|17|{DateTime.UtcNow.AddHours(1).Ticks}", SystemBehaviorConfig.ExternalLinkUrlParamPassphrase)));

			return controller.GetFile(query);
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("42")]
		[TestCase("0|17")]
		[TestCase("abc|17")]
		[TestCase("42|abc")]
		[TestCase("42|17|not-ticks")]
		public void Malformed_payloads_are_refused(string payload)
		{
			CallFilesController.TryValidateSignedFileQuery(payload, out _, out _).Should().BeFalse();
		}
	}
}
