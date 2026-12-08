using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Coverage;
using Resgrid.Model.Services;
using CoverageApiController = Resgrid.Web.Services.Controllers.v4.CoverageController;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// v4 coverage routes take one access decision: coverage off is 404 on every route (department admins included); a member who supervises no
	/// shifts gets 200 with CanView false from the access probe and 403 from the data routes; a read refused after access was granted is 404 when
	/// coverage turned off in between, else 403.
	/// </summary>
	[TestFixture]
	public class CoverageApiControllerTests
	{
		private const int DepartmentId = 7;
		private const string Me = "me";

		private Mock<IShiftCoverageService> _coverage;
		private ShiftCoverageAccess _access;
		private CoverageApiController _controller;
		private Activity _activity;

		[SetUp]
		public void SetUp()
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Me),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_activity = new Activity("CoverageApiControllerTests").Start();

			_access = new ShiftCoverageAccess { Enabled = true, AllGroups = true };
			_coverage = new Mock<IShiftCoverageService>();
			_coverage.Setup(c => c.GetAccessAsync(DepartmentId, Me)).ReturnsAsync(() => _access);
			_coverage.Setup(c => c.IsEnabledAsync(DepartmentId)).ReturnsAsync(() => _access.Enabled);
			_coverage.Setup(c => c.GetLookAheadAsync(DepartmentId, Me, It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ShiftCoverageLookAhead { FromLocal = new DateTime(2030, 1, 1), ToLocal = new DateTime(2030, 1, 14) });
			_coverage.Setup(c => c.GetOpenAlertsForUserAsync(DepartmentId, Me, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ShiftCoverageLookAhead());

			_controller = new CoverageApiController(_coverage.Object) { ControllerContext = new ControllerContext { HttpContext = http } };
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		[Test]
		public async Task Coverage_off_is_not_found_on_every_route_for_an_admin_too()
		{
			_access = new ShiftCoverageAccess { Enabled = false, AllGroups = true };

			(await _controller.GetCoverageAccess()).Result.Should().BeOfType<NotFoundResult>();
			(await _controller.GetLookAhead()).Result.Should().BeOfType<NotFoundResult>();
			(await _controller.GetOpenAlerts()).Result.Should().BeOfType<NotFoundResult>();
			_coverage.Verify(c => c.GetLookAheadAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_member_who_supervises_nothing_gets_the_probe_and_is_forbidden_the_data()
		{
			_access = new ShiftCoverageAccess { Enabled = true, GroupIds = new HashSet<int>() };

			var probe = (await _controller.GetCoverageAccess()).Result.Should().BeOfType<OkObjectResult>().Subject.Value
				.Should().BeOfType<Resgrid.Web.Services.Models.v4.Coverage.GetCoverageAccessResult>().Subject;
			probe.Data.Enabled.Should().BeTrue();
			probe.Data.CanView.Should().BeFalse();
			(await _controller.GetLookAhead()).Result.Should().BeOfType<ForbidResult>();
			(await _controller.GetOpenAlerts()).Result.Should().BeOfType<ForbidResult>();
		}

		[Test]
		public async Task Bounds_are_checked_only_once_coverage_is_on()
		{
			(await _controller.GetLookAhead(0)).Result.Should().BeOfType<BadRequestResult>();
			(await _controller.GetOpenAlerts(-1)).Result.Should().BeOfType<BadRequestResult>();
			(await _controller.GetLookAhead()).Result.Should().BeOfType<OkObjectResult>();
			(await _controller.GetOpenAlerts()).Result.Should().BeOfType<OkObjectResult>();
		}

		[Test]
		public async Task A_read_refused_after_access_was_granted_follows_whether_coverage_is_still_on()
		{
			_coverage.Setup(c => c.GetLookAheadAsync(DepartmentId, Me, It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ShiftCoverageLookAhead)null);
			_coverage.Setup(c => c.GetOpenAlertsForUserAsync(DepartmentId, Me, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ShiftCoverageLookAhead)null);

			(await _controller.GetLookAhead()).Result.Should().BeOfType<ForbidResult>();
			(await _controller.GetOpenAlerts()).Result.Should().BeOfType<ForbidResult>();

			_coverage.Setup(c => c.IsEnabledAsync(DepartmentId)).ReturnsAsync(false);
			(await _controller.GetLookAhead()).Result.Should().BeOfType<NotFoundResult>();
			(await _controller.GetOpenAlerts()).Result.Should().BeOfType<NotFoundResult>();
		}
	}
}
