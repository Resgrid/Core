using System;
using System.Collections.Generic;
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
using Resgrid.Services;
using Resgrid.Web.Services.Controllers.v4;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Signed anonymous file links (CallFiles/GetFile): only an unexpired token signed for a call file opens one, and the
	/// encrypted queries used before tokens were signed no longer do.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallFilesSignedLinkTests
	{
		private string _originalPassphrase;

		[SetUp]
		public void SetUp()
		{
			_originalPassphrase = SystemBehaviorConfig.ExternalLinkUrlParamPassphrase;
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = "a private test passphrase";
		}

		[TearDown]
		public void TearDown() => SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = _originalPassphrase;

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
			var query = SignedLinkTokens.CreateForIds(SignedLinkTokens.CallFile, 42, 17, DateTime.UtcNow.AddHours(1));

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
			var query = SignedLinkTokens.CreateForIds(SignedLinkTokens.CallFile, 42, 17, DateTime.UtcNow.AddHours(1));

			return controller.GetFile(query);
		}

		private static IEnumerable<string> RefusedQueries()
		{
			yield return null;
			yield return "";
			yield return "not a token";
			yield return "a.b.c";
			// Another purpose, expired, wrong shape.
			yield return "contact";
			yield return "expired";
			yield return "shape";
			// The old encrypted query, with and without an expiry.
			yield return "legacy";
			yield return "legacy-no-expiry";
		}

		[TestCaseSource(nameof(RefusedQueries))]
		public async Task Anything_but_a_live_call_file_token_is_not_found(string query)
		{
			var inAnHour = DateTime.UtcNow.AddHours(1);
			string Legacy(string payload) => Convert.ToBase64String(Encoding.UTF8.GetBytes(SymmetricEncryption.Encrypt(payload, SystemBehaviorConfig.ExternalLinkUrlParamPassphrase)));

			query = query switch
			{
				"contact" => SignedLinkTokens.CreateForIds(SignedLinkTokens.ContactFile, 42, 17, inAnHour),
				"expired" => SignedLinkTokens.CreateForIds(SignedLinkTokens.CallFile, 42, 17, DateTime.UtcNow.AddMinutes(-1)),
				"shape" => SignedLinkTokens.Create(SignedLinkTokens.CallFile, "42|17|9", inAnHour),
				"legacy" => Legacy($"42|17|{inAnHour.Ticks}"),
				"legacy-no-expiry" => Legacy("42|17"),
				_ => query
			};
			// Strict: a refused query must not reach the file at all.
			var controller = new CallFilesController(new Mock<ICallsService>(MockBehavior.Strict).Object, null, null, null, null, null);

			(await controller.GetFile(query)).Should().BeOfType<NotFoundResult>();
			(await controller.GetFileHead(query)).Should().BeOfType<NotFoundResult>();
		}
	}
}
