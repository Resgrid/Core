using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Announcements;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Models.v4.Announcements;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;
using ApiController = Resgrid.Web.Services.Controllers.v4.AnnouncementsController;

namespace Resgrid.Tests.Announcements
{
	/// <summary>The announcements v4 API: what the apps read and send, times as UTC, refusals as codes, and 403 for members who may not publish.</summary>
	[TestFixture, NonParallelizable]
	public class AnnouncementsApiTests
	{
		private const int Dept = 7;
		private IHttpContextAccessor _previous;
		private Mock<IDepartmentAnnouncementsService> _service;
		private ApiController _controller;

		[SetUp]
		public void SetUp()
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, "medic"), new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()) }, "Test"))
			};
			_previous = ApiClaims._httpContextAccessor;
			http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			ApiClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_service = new Mock<IDepartmentAnnouncementsService>();
			_controller = new ApiController(_service.Object) { ControllerContext = new ControllerContext { HttpContext = http } };
		}

		[TearDown]
		public void TearDown() => ApiClaims._httpContextAccessor = _previous;

		private static T Ok<T>(ActionResult<T> result) => result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<T>().Which;

		[Test]
		public async Task A_member_reads_their_own_open_announcements()
		{
			var starts = new DateTime(2026, 7, 4, 9, 0, 0, DateTimeKind.Utc);
			_service.Setup(s => s.GetActiveForUserAsync(Dept, "medic", It.IsAny<CancellationToken>())).ReturnsAsync(new List<DepartmentAnnouncement>
			{
				new DepartmentAnnouncement { DepartmentAnnouncementId = 41, Revision = 2, Title = "<b>T</b>", Body = "a\nb", StartsOn = starts }
			});

			var data = Ok(await _controller.GetActive(CancellationToken.None)).Data.Should().ContainSingle().Which;

			data.Should().BeEquivalentTo(new ActiveAnnouncementResultData { AnnouncementId = "41", Revision = 2, Title = "<b>T</b>", Body = "a\nb", StartsOn = starts });
		}

		[Test]
		public async Task An_acknowledgement_passes_the_device_time_as_UTC_and_says_when_there_is_nothing_to_close()
		{
			var closed = new DateTimeOffset(2026, 7, 4, 11, 0, 0, TimeSpan.FromHours(2));
			_service.Setup(s => s.AcknowledgeAsync(Dept, "medic", 41, 2, closed.UtcDateTime, It.IsAny<CancellationToken>())).ReturnsAsync(true);

			Ok(await _controller.Acknowledge(new AcknowledgeAnnouncementInput { AnnouncementId = 41, Revision = 2, AcknowledgedOn = closed }, CancellationToken.None)).Data.Success.Should().BeTrue();
			var gone = Ok(await _controller.Acknowledge(new AcknowledgeAnnouncementInput { AnnouncementId = 40, Revision = 1 }, CancellationToken.None));
			gone.Data.Success.Should().BeFalse();
			gone.Data.ErrorCode.Should().Be("not_found");
			(await _controller.Acknowledge(new AcknowledgeAnnouncementInput { AnnouncementId = 41 }, CancellationToken.None)).Result.Should().BeOfType<BadRequestResult>();
		}

		[Test]
		public async Task Members_who_may_not_publish_get_403()
		{
			var refused = DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.NotAllowed);
			_service.Setup(s => s.SaveAsync(Dept, It.IsAny<DepartmentAnnouncementInput>(), It.IsAny<DepartmentAnnouncementActor>(), It.IsAny<CancellationToken>())).ReturnsAsync(refused);
			_service.Setup(s => s.WithdrawAsync(Dept, 41, It.IsAny<DepartmentAnnouncementActor>(), It.IsAny<CancellationToken>())).ReturnsAsync(refused);
			_service.Setup(s => s.GetAllAsync(Dept, "medic", It.IsAny<CancellationToken>())).ReturnsAsync((List<DepartmentAnnouncement>)null);

			(await _controller.GetAll(CancellationToken.None)).Result.Should().BeOfType<ForbidResult>();
			(await _controller.GetReceipts(41, CancellationToken.None)).Result.Should().BeOfType<ForbidResult>();
			(await _controller.Save(new SaveAnnouncementInput(), CancellationToken.None)).Result.Should().BeOfType<ForbidResult>();
			(await _controller.Withdraw(new WithdrawAnnouncementInput { AnnouncementId = 41 }, CancellationToken.None)).Result.Should().BeOfType<ForbidResult>();
		}

		[Test]
		public async Task A_publisher_saves_reads_back_and_is_told_why_something_was_refused()
		{
			DepartmentAnnouncementInput sent = null;
			_service.Setup(s => s.SaveAsync(Dept, It.IsAny<DepartmentAnnouncementInput>(), It.Is<DepartmentAnnouncementActor>(a => a.UserId == "medic"), It.IsAny<CancellationToken>()))
				.Callback((int _, DepartmentAnnouncementInput i, DepartmentAnnouncementActor __, CancellationToken ___) => sent = i)
				.ReturnsAsync(() => string.IsNullOrEmpty(sent.Title) ? DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.TitleRequired)
					: DepartmentAnnouncementResult.Ok(new DepartmentAnnouncement { DepartmentAnnouncementId = 41 }));
			var ends = new DateTimeOffset(2026, 7, 4, 11, 0, 0, TimeSpan.FromHours(2));

			Ok(await _controller.Save(new SaveAnnouncementInput { Title = "T", Body = "B", EndsOn = ends, SendPush = true, Audience = new List<AnnouncementAudienceData> { new AnnouncementAudienceData { Kind = 1, RefId = "12" } } }, CancellationToken.None))
				.Data.AnnouncementId.Should().Be("41");
			sent.EndsOn.Should().Be(ends.UtcDateTime);
			sent.SendPush.Should().BeTrue();
			sent.Audience.Should().ContainSingle().Which.Should().BeEquivalentTo(new ContentAudienceRule(ContentAudienceKinds.Group, "12"));
			Ok(await _controller.Save(new SaveAnnouncementInput(), CancellationToken.None)).Data.ErrorCode.Should().Be("title_required");

			_service.Setup(s => s.GetAllAsync(Dept, "medic", It.IsAny<CancellationToken>())).ReturnsAsync(new List<DepartmentAnnouncement>
			{
				new DepartmentAnnouncement { DepartmentAnnouncementId = 41, StartsOn = DateTime.UtcNow.AddDays(-1), WithdrawnOn = DateTime.UtcNow, Audience = { new DepartmentAnnouncementAudience { Kind = 0, RefId = "" } } }
			});
			_service.Setup(s => s.GetAckCountsAsync(Dept, "medic", It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<int, int> { [41] = 3 });
			var row = Ok(await _controller.GetAll(CancellationToken.None)).Data.Single();
			row.State.Should().Be("Withdrawn");
			row.AcknowledgedCount.Should().Be(3);
		}

		[Test]
		public async Task Every_refusal_has_a_code()
		{
			foreach (var error in Enum.GetValues<DepartmentAnnouncementErrors>().Where(e => e is not (DepartmentAnnouncementErrors.None or DepartmentAnnouncementErrors.NotAllowed or DepartmentAnnouncementErrors.NotFound)))
			{
				_service.Setup(s => s.WithdrawAsync(Dept, 41, It.IsAny<DepartmentAnnouncementActor>(), It.IsAny<CancellationToken>())).ReturnsAsync(DepartmentAnnouncementResult.Fail(error));
				Ok(await _controller.Withdraw(new WithdrawAnnouncementInput { AnnouncementId = 41 }, CancellationToken.None)).Data.ErrorCode.Should().NotBeEmpty().And.NotBe("not_found", error.ToString());
			}
		}
	}
}
