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
using Resgrid.Model.Hiring;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Vacancies;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// PR #602 review (fork BC2) on the v4 Hiring Assistant routes: a metrics window or as-of at the ends of the calendar answers 400 instead
	/// of overflowing into a 500, and a started campaign names the vacancy it fills.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallbackListsApiControllerPr602BC2Tests
	{
		private const int DepartmentId = 41;
		private const string UserId = "manager-1";

		private DefaultHttpContext _httpContext;

		[SetUp]
		public void SetUp()
		{
			_httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			_httpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _httpContext };
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private static Mock<ICallbackListService> Manager()
		{
			var lists = new Mock<ICallbackListService>();
			lists.Setup(x => x.GetAccessAsync(DepartmentId, It.IsAny<string>())).ReturnsAsync(new CallbackListAccess
			{
				Offered = true, Licensed = true, IsMember = true, HoldsSeat = true, HasPermission = true
			});
			return lists;
		}

		private CallbackListsController Lists(Mock<IHiringMetricsService> metrics) =>
			new CallbackListsController(Manager().Object, metrics.Object, Mock.Of<IShiftsService>(), Mock.Of<IPersonnelRolesService>(), Mock.Of<IDepartmentGroupsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = _httpContext }
			};

		private static int StatusOf(IActionResult result) => result is ObjectResult o ? o.StatusCode ?? 200 : result is StatusCodeResult s ? s.StatusCode : 200;

		private static string CodeOf(IActionResult result) =>
			(result as ObjectResult)?.Value is ProblemDetails problem && problem.Extensions.TryGetValue("code", out var code) ? code as string : null;

		[Test]
		public async Task A_fill_metrics_window_ending_at_the_start_of_the_calendar_is_a_bad_request()
		{
			var metrics = new Mock<IHiringMetricsService>();

			var result = (await Lists(metrics).GetFillMetrics(toUtc: DateTime.MinValue.AddDays(10))).Result;

			StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
			CodeOf(result).Should().Be("invalid_window");
			metrics.Verify(x => x.GetFillMetricsAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[TestCase(false)]
		[TestCase(true)]
		public async Task An_equalization_as_of_the_ends_of_the_calendar_is_a_bad_request(bool end)
		{
			var metrics = new Mock<IHiringMetricsService>();

			var result = (await Lists(metrics).GetEqualization(7, end ? DateTime.MaxValue : DateTime.MinValue)).Result;

			StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
			CodeOf(result).Should().Be("invalid_date");
			metrics.Verify(x => x.GetEqualizationAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_started_ranked_campaign_names_the_vacancy_it_fills()
		{
			var vacancies = new Mock<IVacancyService>();
			vacancies.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
			vacancies.Setup(x => x.StartRankedCampaignAsync(It.IsAny<RankedCampaignRequest>(), It.IsAny<VacancyActor>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(HiringOutcome<List<VacancyCampaign>>.Ok(new List<VacancyCampaign>
				{
					new VacancyCampaign { VacancyCampaignId = 3, DepartmentId = DepartmentId, StaffingVacancyId = 5, BatchKey = "batch-1" },
					new VacancyCampaign { VacancyCampaignId = 4, DepartmentId = DepartmentId, StaffingVacancyId = 6, BatchKey = "batch-1" }
				}));
			var controller = new VacanciesController(vacancies.Object, Mock.Of<IShiftsService>(), Mock.Of<IPersonnelRolesService>(), Mock.Of<IDepartmentGroupsService>(),
				Mock.Of<IDepartmentsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = _httpContext }
			};

			var result = (await controller.StartRankedCampaign(new RankedCampaignInput { StaffingVacancyIds = { 5, 6 } }, CancellationToken.None)).Result;

			var data = ((RankedCampaignResult)((OkObjectResult)result).Value).Data;
			data.Success.Should().BeTrue();
			data.Campaigns.Select(c => (c.VacancyCampaignId, c.StaffingVacancyId)).Should().Equal((3, 5), (4, 6));
		}

		[Test]
		public async Task A_forced_hire_whose_pick_changed_since_the_preview_answers_409()
		{
			var vacancies = new Mock<IVacancyService>();
			vacancies.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
			vacancies.Setup(x => x.ForceHireAsync(It.IsAny<ForcedHireRequest>(), It.IsAny<VacancyActor>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(HiringOutcome<ForcedHireResult>.Fail(HiringErrors.Conflict));
			var controller = new VacanciesController(vacancies.Object, Mock.Of<IShiftsService>(), Mock.Of<IPersonnelRolesService>(), Mock.Of<IDepartmentGroupsService>(),
				Mock.Of<IDepartmentsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = _httpContext }
			};

			var result = (await controller.ForceHire(new ForcedHireInput { StaffingVacancyId = 5, ExpectedUserId = "member-9" }, CancellationToken.None)).Result;

			StatusOf(result).Should().Be(StatusCodes.Status409Conflict);
			var body = (ForcedHireActionResult)((ObjectResult)result).Value;
			body.Data.Success.Should().BeFalse();
			body.Data.Error.Should().Be("conflict");
		}
	}
}
