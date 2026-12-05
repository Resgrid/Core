using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Records;
using MvcControllers = Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// The lifeguard report pages and files with input that does not bind: a value that is not a station id or a date arrives as null,
	/// which would otherwise build a different report (all beaches, the default period) than the one asked for. The USLA year picker
	/// keeps an older year asked for by link.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class BeachActivityControllerInputTests
	{
		private const int Dept = 9;
		private const string Member = "member";

		private Mock<IBeachActivityService> _beach;
		private Mock<IRecordsAuthorizationService> _authorization;
		private Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Records.Records>> _localizer;
		private Mock<IDepartmentsService> _departments;

		[SetUp]
		public void SetUp()
		{
			_beach = new Mock<IBeachActivityService>();
			_beach.Setup(b => b.IsAvailableAsync(Dept)).ReturnsAsync(true);
			_beach.Setup(b => b.DefaultPeriodAsync(Dept)).ReturnsAsync((new DateTime(2026, 5, 15), new DateTime(2026, 9, 15)));
			_beach.Setup(b => b.BuildAsync(Dept, Member, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new BeachActivityReport { Available = true });
			_authorization = new Mock<IRecordsAuthorizationService>();
			_authorization.Setup(a => a.HasPermissionAsync(Member, Dept, PermissionTypes.ExportRecords)).ReturnsAsync(true);
			_localizer = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Records.Records>>();
			_localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key == "BeachPeriodInvalid" ? "Choose a period of at most {0} days." : key));
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "Pacific Standard Time" });
		}

		[TearDown]
		public void TearDown() => Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = null;

		private MvcControllers.RecordSavedReportsController Controller(params object[] overrides)
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Member), new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()) }, "test"))
			};
			Resgrid.Web.Helpers.ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			var all = overrides.Concat(new object[] { _beach.Object, _authorization.Object, _localizer.Object, _departments.Object }).ToArray();
			var constructor = typeof(MvcControllers.RecordSavedReportsController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
				all.FirstOrDefault(o => p.ParameterType.IsInstanceOfType(o)) ??
				((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType))).Object).ToArray();
			var controller = (MvcControllers.RecordSavedReportsController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		private void NeverBuilt() =>
			_beach.Verify(b => b.BuildAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);

		[Test]
		public async Task A_station_id_that_does_not_bind_is_named_on_the_page_and_no_report_is_built()
		{
			var controller = Controller();
			controller.ModelState.AddModelError("stationGroupId", "The value 'north' is not valid.");

			var result = await controller.BeachActivity(new DateTime(2026, 7, 1), new DateTime(2026, 7, 31), null, CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<RecordBeachActivityView>().Subject;
			model.ErrorMessage.Should().Be("BeachStationInvalid", "the page says the beach asked for is not one, in the user's language");
			model.Report.Should().BeNull();
			NeverBuilt();
		}

		[Test]
		public async Task A_date_that_does_not_bind_is_a_period_error_and_no_report_is_built()
		{
			var controller = Controller();
			controller.ModelState.AddModelError("from", "The value '2026-13-45' is not valid.");

			var result = await controller.BeachActivity(null, new DateTime(2026, 7, 31), null, CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<RecordBeachActivityView>().Subject;
			model.ErrorMessage.Should().Be("Choose a period of at most " + BeachActivityReport.MaxPeriodDays + " days.");
			NeverBuilt();
		}

		[Test]
		public async Task The_files_refuse_input_that_does_not_bind()
		{
			var csv = Controller();
			csv.ModelState.AddModelError("stationGroupId", "The value 'north' is not valid.");
			(await csv.BeachActivityCsv(new DateTime(2026, 7, 1), new DateTime(2026, 7, 31), null, CancellationToken.None)).Should().BeOfType<BadRequestResult>();

			var pdf = Controller();
			pdf.ModelState.AddModelError("to", "The value 'soon' is not valid.");
			(await pdf.BeachActivityPdf(new DateTime(2026, 7, 1), new DateTime(2026, 7, 31), null, CancellationToken.None)).Should().BeOfType<BadRequestResult>();

			NeverBuilt();
		}

		[Test]
		public async Task The_usla_year_picker_keeps_an_older_year_asked_for_by_link()
		{
			var usla = new Mock<IUslaStatisticsService>();
			usla.Setup(u => u.IsAvailableAsync(Dept)).ReturnsAsync(true);
			usla.Setup(u => u.BuildAsync(Dept, Member, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync((int _, string _, int year, CancellationToken _) => new UslaAnnualStatistics { Year = year, Available = true });

			var result = await Controller(usla.Object).Usla(2001, CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<RecordUslaStatisticsView>().Subject;
			model.Year.Should().Be(2001);
			model.Years.Should().Contain(2001).And.OnlyHaveUniqueItems();
			model.Years.Where(y => y != 2001).Should().HaveCount(10, "the last ten years stay in the picker");
		}
	}
}
