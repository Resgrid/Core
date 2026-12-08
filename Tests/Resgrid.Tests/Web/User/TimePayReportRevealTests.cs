using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Web.Areas.User.Models.TimePay;
using Resgrid.Web.Helpers;
using MvcControllers = Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// The labor cost report's pay amounts resolve under the reader's grant (PR #599 review): the GET carries no grant, the reveal POST
	/// reads the report again with the posted grant and hands it to the page for its reveal timer only when the amounts came back.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public sealed class TimePayReportRevealTests
	{
		private const int Dept = 41;
		private const string Member = "manager-1";
		private const string Grant = "grant-1";

		private Mock<IWorkforcePayService> _pay;
		private Mock<IProtectedGrantContext> _grant;

		[SetUp]
		public void SetUp()
		{
			_pay = new Mock<IWorkforcePayService>();
			_grant = new Mock<IProtectedGrantContext>();
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private MvcControllers.TimePayController Controller(string postedGrant = null)
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Member), new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()) }, "test"))
			};
			if (postedGrant != null)
			{
				http.Request.ContentType = "application/x-www-form-urlencoded";
				http.Request.Form = new FormCollection(new Dictionary<string, StringValues> { [HttpProtectedGrantContext.FormFieldName] = postedGrant });
				_grant.Setup(g => g.GrantToken).Returns(postedGrant);
			}
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.TimePay.TimePay>>();
			strings.Setup(s => s[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			var controller = new MvcControllers.TimePayController(_pay.Object, Mock.Of<IWorkforceProAccessService>(), _grant.Object, Mock.Of<IPersonnelRolesService>(), strings.Object, Mock.Of<IDepartmentGroupsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
			controller.ViewData[nameof(DepartmentTime)] = new DepartmentTime(new Resgrid.Model.Department { DepartmentId = Dept, TimeZone = "UTC" });
			typeof(MvcControllers.TimePayController).GetField("_access", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(controller, new WorkforcePayModuleAccess
			{
				Offered = true, Writable = true, HoldsSeat = true, TimecardsEnabled = true, CanManagePay = true
			});
			return controller;
		}

		private void Report(bool costsIncluded) => _pay.Setup(p => p.GetLaborCostReportAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>()))
			.ReturnsAsync(new WorkforceLaborCostReport { CostsIncluded = costsIncluded, CostsWithheld = !costsIncluded });

		[Test]
		public async Task Report_get_carries_no_grant_and_shows_the_amounts_withheld()
		{
			Report(costsIncluded: false);

			var view = (await Controller().Report("2026-11-01", "2026-11-30", "paycode")).Should().BeOfType<ViewResult>().Subject;

			var model = view.Model.Should().BeOfType<TimePayReportView>().Subject;
			model.Report.CostsWithheld.Should().BeTrue();
			model.ProtectedGrant.Should().BeNull();
			_pay.Verify(p => p.GetLaborCostReportAsync(It.Is<WorkforcePayActor>(a => a.GrantToken == null), new DateTime(2026, 11, 1), new DateTime(2026, 11, 30), "paycode"), Times.Once);
		}

		[Test]
		public async Task Report_revealed_reads_the_report_with_the_posted_grant()
		{
			Report(costsIncluded: true);

			var view = (await Controller(Grant).ReportRevealed("2026-11-01", "2026-11-30", "member")).Should().BeOfType<ViewResult>().Subject;

			view.ViewName.Should().Be("Report");
			var model = view.Model.Should().BeOfType<TimePayReportView>().Subject;
			model.ProtectedGrant.Should().Be(Grant, "the page's reveal timer replaces it with the GET when the grant ends");
			model.From.Should().Be(new DateTime(2026, 11, 1));
			model.GroupBy.Should().Be("member");
			_pay.Verify(p => p.GetLaborCostReportAsync(It.Is<WorkforcePayActor>(a => a.GrantToken == Grant), It.IsAny<DateTime>(), It.IsAny<DateTime>(), "member"), Times.Once);
		}

		[Test]
		public async Task Report_revealed_with_a_grant_that_opened_nothing_keeps_the_page_withheld()
		{
			Report(costsIncluded: false);

			var view = (await Controller(Grant).ReportRevealed("2026-11-01", "2026-11-30", "member")).Should().BeOfType<ViewResult>().Subject;

			view.Model.Should().BeOfType<TimePayReportView>().Which.ProtectedGrant.Should().BeNull();
		}
	}
}
