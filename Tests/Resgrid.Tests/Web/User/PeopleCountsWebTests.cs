using System;
using System.Collections.Generic;
using System.IO;
using File = System.IO.File;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.PeopleCounts;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.PeopleCounts;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Renders the People Counts views with fixed models (no services).</summary>
	[Area("User")]
	public class PeopleCountsRenderingController : Controller
	{
		private static readonly DateTime Now = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc);
		private static readonly Department Department = new Department { DepartmentId = 77, Name = "Bay Lifeguards", TimeZone = "UTC" };

		private static PeopleCountArea Area(int id, string name, string code, int? group, int? capacity) => new PeopleCountArea
		{
			PeopleCountAreaId = id, DepartmentId = 77, Name = name, Code = code, DepartmentGroupId = group, Capacity = capacity, WarningPercent = 85, IsActive = true
		};

		public IActionResult Index(bool admin)
		{
			var hall = Area(1, "Hall <b>A</b>", "hall-a", 12, 1000);
			var gate = Area(2, "Gate 3", "gate-3", 12, null);
			var tower = Area(3, "Tower 4", "tower-4", null, 200);
			return PartialView("/Areas/User/Views/PeopleCounts/Index.cshtml", new PeopleCountsIndexView
			{
				Department = Department,
				IsAdmin = admin,
				LocalNow = Now,
				RecordableAreaIds = admin ? new HashSet<int> { 1, 2, 3 } : new HashSet<int>(),
				Live = new PeopleCountLiveView
				{
					GeneratedOnUtc = Now,
					Stations = new List<PeopleCountLiveStation>
					{
						new PeopleCountLiveStation
						{
							DepartmentGroupId = 12, Name = "Convention <i>Center</i>",
							Areas = new List<PeopleCountLiveArea>
							{
								new PeopleCountLiveArea { Area = hall, Occupancy = 912, OccupancyOn = Now.AddMinutes(-2), Level = PeopleCountLevels.NearlyFull, PercentOfCapacity = 91.2m,
									EntriesToday = 4321, ExitsToday = 3409, PeakToday = 955 },
								new PeopleCountLiveArea { Area = gate, Stale = true }
							}
						},
						new PeopleCountLiveStation
						{
							Areas = new List<PeopleCountLiveArea> { new PeopleCountLiveArea { Area = tower, Occupancy = 50, OccupancyOn = Now.AddHours(-2), Stale = true } }
						}
					}
				}
			});
		}

		public IActionResult Empty(bool admin) => PartialView("/Areas/User/Views/PeopleCounts/Index.cshtml", new PeopleCountsIndexView
		{
			Department = Department, IsAdmin = admin, LocalNow = Now
		});

		public IActionResult Areas() => PartialView("/Areas/User/Views/PeopleCounts/Areas.cshtml", new PeopleCountAreasView
		{
			Department = Department,
			Areas = new List<PeopleCountArea> { Area(1, "Hall <b>A</b>", "hall-a", 12, 1000), Area(2, "Gate 3", "gate-3", null, null) },
			Groups = new Dictionary<int, string> { [12] = "Convention Center" },
			Edit = new PeopleCountAreaInput { PeopleCountAreaId = 1, Name = "Hall <b>A</b>", Code = "hall-a", DepartmentGroupId = 12, Capacity = 1000, WarningPercent = 85, IsActive = true },
			Error = "Another area already has this code."
		});

		public IActionResult Report()
		{
			var hall = Area(1, "Hall <b>A</b>", "hall-a", 12, 1000);
			var from = new DateTime(2026, 7, 4);
			var report = new PeopleCountReport
			{
				From = from, To = from.AddDays(1), Granularity = PeopleCountGranularity.Day, GeneratedOnUtc = Now,
				Totals = new PeopleCountTotals { DaysWithCounts = 2, Entries = 5200, Exits = 5100, BusiestHourAt = from.AddHours(14), BusiestHourOccupancy = 1180.5m },
				Areas = new List<PeopleCountReportArea>
				{
					new PeopleCountReportArea { Area = hall, StationName = "Convention Center", DaysWithCounts = 2, HoursWithCounts = 20, Peak = 1012, PeakAt = from.AddHours(14),
						AverageOccupancy = 640.4m, Entries = 5200, Exits = 5100, HoursAtCapacity = 1 }
				},
				Trend = PeopleCountMath.Buckets(from, from.AddDays(1), PeopleCountGranularity.Day),
				Days = PeopleCountMath.Buckets(from, from.AddDays(1), PeopleCountGranularity.Day),
				Heat = new List<PeopleCountHeatCell> { new PeopleCountHeatCell { Weekday = 5, Hour = 14, Days = 1, AverageOccupancy = 1180.5m } }
			};
			report.Trend[0].Totals = new PeopleCountTotals { DaysWithCounts = 1, Entries = 4000, BusiestHourOccupancy = 1180.5m, BusiestHourAt = from.AddHours(14) };
			// A day with occupancy but no entries, in a period with entries: no bar, not an occupancy bar on the entries scale.
			report.Trend[1].Totals = new PeopleCountTotals { DaysWithCounts = 1, BusiestHourOccupancy = 2000m, BusiestHourAt = from.AddDays(1).AddHours(14) };
			for (var hour = 0; hour < 24; hour++)
				report.ByHour.Add(new PeopleCountReportHour { Hour = hour, Days = hour == 14 ? 1 : 0, AverageOccupancy = hour == 14 ? 1180.5m : null, Entries = hour == 14 ? 400 : null,
					AverageEntriesPerDay = hour == 14 ? 400m : null });
			return PartialView("/Areas/User/Views/PeopleCounts/Report.cshtml", new PeopleCountReportView
			{
				Department = Department,
				Report = report,
				Stations = new List<SelectListItem> { new SelectListItem("Convention Center", "12") },
				Areas = new List<SelectListItem> { new SelectListItem("Hall <b>A</b>", "1") }
			});
		}
	}

	/// <summary>
	/// People Counts on the web (lifeguard use case G2b, generic for venues and events): who may set up areas or enter head counts, the
	/// report's period fallback and CSV, and the live page, areas screen and report rendering encoded.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class PeopleCountsWebTests
	{
		private const int DepartmentId = 77;

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private static IStringLocalizer<T> Strings<T>()
		{
			var localizer = new Mock<IStringLocalizer<T>>();
			localizer.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key, resourceNotFound: true));
			return localizer.Object;
		}

		private static (PeopleCountsController Controller, Mock<IPeopleCountsService> Service) Build(bool departmentAdmin)
		{
			var claims = new List<Claim> { new Claim(ClaimTypes.PrimarySid, "user"), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) };
			if (departmentAdmin) claims.Add(new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));
			var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

			var service = new Mock<IPeopleCountsService>();
			service.Setup(s => s.GetAreasAsync(DepartmentId)).ReturnsAsync(new List<PeopleCountArea>());
			service.Setup(s => s.DefaultPeriodAsync(DepartmentId)).ReturnsAsync((new DateTime(2026, 6, 5), new DateTime(2026, 7, 4)));
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>());
			var controller = new PeopleCountsController(service.Object, departments.Object, groups.Object, Strings<Resgrid.Localization.Areas.User.PeopleCounts.PeopleCounts>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext },
				TempData = new TempDataDictionary(httpContext, Mock.Of<ITempDataProvider>()),
				Url = Mock.Of<IUrlHelper>()
			};
			return (controller, service);
		}

		[Test]
		public async Task Only_department_admins_set_up_or_delete_areas()
		{
			var (controller, service) = Build(departmentAdmin: false);

			(await controller.Areas(null)).Should().BeOfType<ForbidResult>();
			(await controller.SaveArea(new PeopleCountAreaInput { Name = "Hall", Code = "hall" })).Should().BeOfType<ForbidResult>();
			(await controller.DeleteArea(1)).Should().BeOfType<ForbidResult>();
			service.VerifyNoOtherCalls();
		}

		[Test]
		public async Task A_head_count_needs_the_permission_for_the_area_and_a_valid_number()
		{
			var (controller, service) = Build(departmentAdmin: false);
			service.Setup(s => s.GetRecordableAreaIdsAsync(DepartmentId, "user")).ReturnsAsync(new HashSet<int> { 5 });
			service.Setup(s => s.RecordHeadCountAsync(DepartmentId, "user", 5, 40, It.IsAny<CancellationToken>())).ReturnsAsync(new PeopleCountSubmitResult { Accepted = 1 });

			(await controller.Record(6, 10)).Should().BeOfType<ForbidResult>();
			(await controller.Record(5, -1)).Should().BeOfType<RedirectToActionResult>();
			controller.TempData["PeopleCountsError"].Should().Be("ErrorHeadCount");
			(await controller.Record(5, null)).Should().BeOfType<RedirectToActionResult>();
			service.Verify(s => s.RecordHeadCountAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never());

			(await controller.Record(5, 40)).Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			controller.TempData["PeopleCountsMessage"].Should().Be("HeadCountSaved");
		}

		[Test]
		public async Task A_refused_area_save_comes_back_as_its_message_on_the_edit_screen()
		{
			var (controller, service) = Build(departmentAdmin: true);
			service.Setup(s => s.SaveAreaAsync(DepartmentId, It.IsAny<PeopleCountAreaInput>(), "user", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new PeopleCountSaveResult { Error = "ErrorCodeTaken" });

			var areas = new List<PeopleCountArea> { new PeopleCountArea { PeopleCountAreaId = 3, DepartmentId = DepartmentId, Name = "Hall", Code = "hall-a" } };
			service.Setup(s => s.GetAreasAsync(DepartmentId)).ReturnsAsync(areas);
			var input = new PeopleCountAreaInput { PeopleCountAreaId = 3, Name = "Hall (renamed)", Code = "gate-3", Capacity = 750, WarningPercent = 70, IsActive = true };

			var result = await controller.SaveArea(input);

			var view = result.Should().BeOfType<ViewResult>().Which;
			view.ViewName.Should().Be("Areas");
			var model = view.Model.Should().BeOfType<PeopleCountAreasView>().Which;
			model.Error.Should().Be("ErrorCodeTaken");
			model.Edit.Should().BeSameAs(input, "what was entered comes back to be corrected, not the stored area");
			model.Areas.Should().BeSameAs(areas);
			model.Groups.Should().NotBeNull();
		}

		[Test]
		public async Task Saving_an_area_deleted_meanwhile_goes_back_to_the_list()
		{
			var (controller, service) = Build(departmentAdmin: true);
			service.Setup(s => s.SaveAreaAsync(DepartmentId, It.IsAny<PeopleCountAreaInput>(), "user", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new PeopleCountSaveResult { Error = "ErrorNotFound" });

			var redirect = (await controller.SaveArea(new PeopleCountAreaInput { PeopleCountAreaId = 3, Name = "Hall", Code = "hall" })).Should().BeOfType<RedirectToActionResult>().Which;

			redirect.ActionName.Should().Be("Areas");
			redirect.RouteValues.Should().BeNull();
			controller.TempData["PeopleCountsError"].Should().Be("ErrorNotFound");
		}

		[TestCase("Capacity", "ErrorCapacity")]
		[TestCase("WarningPercent", "ErrorWarningPercent")]
		[TestCase("DepartmentGroupId", "ErrorGroup")]
		public async Task A_field_the_form_could_not_read_is_refused_rather_than_saved_empty(string field, string error)
		{
			var (controller, service) = Build(departmentAdmin: true);
			controller.ModelState.AddModelError(field, "The value 'abc' is not valid.");
			var input = new PeopleCountAreaInput { PeopleCountAreaId = 3, Name = "Hall", Code = "hall", IsActive = true };

			var view = (await controller.SaveArea(input)).Should().BeOfType<ViewResult>().Which;

			view.ViewName.Should().Be("Areas");
			view.Model.Should().BeOfType<PeopleCountAreasView>().Which.Error.Should().Be(error);
			service.Verify(s => s.SaveAreaAsync(It.IsAny<int>(), It.IsAny<PeopleCountAreaInput>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
		}

		[Test]
		public async Task A_head_count_refused_by_the_service_for_a_permission_taken_away_meanwhile_is_forbidden()
		{
			var (controller, service) = Build(departmentAdmin: false);
			service.Setup(s => s.GetRecordableAreaIdsAsync(DepartmentId, "user")).ReturnsAsync(new HashSet<int> { 5 });
			service.Setup(s => s.RecordHeadCountAsync(DepartmentId, "user", 5, 40, It.IsAny<CancellationToken>())).ThrowsAsync(new UnauthorizedAccessException());

			(await controller.Record(5, 40)).Should().BeOfType<ForbidResult>();
		}

		[Test]
		public async Task A_period_out_of_range_falls_back_to_the_last_30_days_with_a_message()
		{
			var (controller, service) = Build(departmentAdmin: false);
			service.Setup(s => s.BuildReportAsync(DepartmentId, new DateTime(2020, 1, 1), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
				.ThrowsAsync(new ArgumentOutOfRangeException("to"));
			service.Setup(s => s.BuildReportAsync(DepartmentId, new DateTime(2026, 6, 5), new DateTime(2026, 7, 4), null, null, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new PeopleCountReport { From = new DateTime(2026, 6, 5), To = new DateTime(2026, 7, 4) });

			var view = (await controller.Report(new DateTime(2020, 1, 1), new DateTime(2026, 7, 4), null, null)).Should().BeOfType<ViewResult>().Which;

			var model = view.Model.Should().BeOfType<PeopleCountReportView>().Which;
			model.Error.Should().Be("ErrorPeriod");
			model.Report.From.Should().Be(new DateTime(2026, 6, 5));
		}

		[Test]
		public async Task The_CSV_download_is_named_for_its_period()
		{
			var (controller, service) = Build(departmentAdmin: false);
			var report = new PeopleCountReport { From = new DateTime(2026, 6, 5), To = new DateTime(2026, 7, 4) };
			service.Setup(s => s.BuildReportAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>())).ReturnsAsync(report);
			service.Setup(s => s.ToCsv(report, It.IsAny<System.Globalization.CultureInfo>())).Returns("a,b");

			var file = (await controller.ReportCsv(null, null, null, null)).Should().BeOfType<FileContentResult>().Which;

			file.FileDownloadName.Should().Be("people-counts-2026-06-05-2026-07-04.csv");
			file.ContentType.Should().Be("text/csv");
			Encoding.UTF8.GetString(file.FileContents).Should().Be("a,b");
		}

		[Test]
		public async Task A_CSV_for_a_period_out_of_range_is_refused_not_swapped_for_another_period()
		{
			var (controller, service) = Build(departmentAdmin: false);
			service.Setup(s => s.BuildReportAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
				.ThrowsAsync(new ArgumentOutOfRangeException("to"));

			var result = await controller.ReportCsv(new DateTime(2020, 1, 1), new DateTime(2026, 7, 4), null, null);

			result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().Be("ErrorPeriod");
			service.Verify(s => s.BuildReportAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()), Times.Once());
			service.Verify(s => s.ToCsv(It.IsAny<PeopleCountReport>(), It.IsAny<System.Globalization.CultureInfo>()), Times.Never());
		}

		[Test]
		public async Task The_people_count_views_render_encoded()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine(root!.FullName, "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
			builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor(); builder.Services.AddLocalization(); builder.Services.AddAdminAssistFieldHelpStubs();
			builder.Services.AddWebOptimizerForTests();
			builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
			builder.Services.AddControllersWithViews()
				.AddApplicationPart(typeof(PeopleCountsController).Assembly)
				.AddApplicationPart(typeof(PeopleCountsRenderingController).Assembly);
			await using var app = builder.Build();
			var previous = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			app.Use(async (context, next) =>
			{
				context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, "user"), new Claim(ClaimTypes.PrimaryGroupSid, "77") }, "Test"));
				try { await next(); } catch (Exception ex) { context.Response.StatusCode = 500; await context.Response.WriteAsync(ex.ToString()); }
			});
			app.UseRequestLocalization(new RequestLocalizationOptions().SetDefaultCulture("en").AddSupportedCultures("en").AddSupportedUICultures("en"));
			app.MapControllerRoute("areas", "{area:exists}/{controller}/{action=Index}/{id?}");
			try
			{
				await app.StartAsync();
				using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
				async Task<string> Get(string path)
				{
					var response = await client.GetAsync(path);
					var body = await response.Content.ReadAsStringAsync();
					response.StatusCode.Should().Be(HttpStatusCode.OK, body);
					return body;
				}

				var html = await Get("/User/PeopleCountsRendering/Index?admin=true");
				html.Should().Contain("People Counts").And.Contain("Hall &lt;b&gt;A&lt;/b&gt;").And.NotContain("Hall <b>A</b>")
					.And.Contain("Convention &lt;i&gt;Center&lt;/i&gt;").And.Contain("Other areas")
					.And.Contain("912").And.Contain("of 1,000").And.Contain("Nearly full").And.Contain("label-warning").And.Contain("width:91%")
					.And.Contain("4,321").And.Contain("3,409").And.Contain("955")
					.And.Contain("No capacity set").And.Contain("No count yet").And.Contain("out of date, ")
					.And.Contain("people-count-record").And.Contain("__RequestVerificationToken").And.Contain("/User/PeopleCounts/Areas");
				var member = await Get("/User/PeopleCountsRendering/Index?admin=false");
				member.Should().NotContain("people-count-record").And.NotContain("/User/PeopleCounts/Areas\"").And.Contain("/User/PeopleCounts/Report");
				(await Get("/User/PeopleCountsRendering/Empty?admin=true")).Should().Contain("No areas are set up yet.").And.Contain("Set up areas");
				(await Get("/User/PeopleCountsRendering/Empty?admin=false")).Should().NotContain("Set up areas");

				html = await Get("/User/PeopleCountsRendering/Areas");
				html.Should().Contain("People count areas").And.Contain("Hall &lt;b&gt;A&lt;/b&gt;").And.NotContain("Hall <b>A</b>")
					.And.Contain("<code>hall-a</code>").And.Contain("Convention Center").And.Contain("85 %")
					.And.Contain("Edit area").And.Contain("name=\"PeopleCountAreaId\" value=\"1\"").And.Contain("<option value=\"12\" selected>")
					.And.Contain("POST /api/v4/PeopleCounts/SubmitCounts").And.Contain("\"area\": \"hall-a\"").And.Contain("Send people counts")
					.And.Contain("Another area already has this code.").And.Contain("__RequestVerificationToken").And.Contain("/User/Security/ApiKeys");
				// The example's times are recent (a copy sent as is is not too old): the head count this minute, the last whole quarter hour's flow.
				var exampleTimes = System.Text.RegularExpressions.Regex.Matches(html, "\"time\": \"([0-9T:-]+Z)\"")
					.Select(m => DateTime.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal)).ToList();
				exampleTimes.Should().HaveCount(2);
				exampleTimes[0].Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));
				exampleTimes[1].Minute.Should().Be(exampleTimes[1].Minute / 15 * 15);
				(exampleTimes[0] - exampleTimes[1]).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(15)).And.BeLessThan(TimeSpan.FromMinutes(30));

				html = await Get("/User/PeopleCountsRendering/Report");
				html.Should().Contain("Download CSV").And.Contain("/User/PeopleCounts/ReportCsv?from=2026-07-04&amp;to=2026-07-05")
					.And.Contain("Hall &lt;b&gt;A&lt;/b&gt;").And.NotContain("Hall <b>A</b>")
					.And.Contain("5,200").And.Contain("1,180.5").And.Contain("640.4").And.Contain("1,012")
					.And.Contain("By day").And.Contain("By hour of day").And.Contain("Average occupancy by day of the week and hour").And.Contain("Sat")
					.And.Contain("progress-bar\" style=\"width:100%\"").And.Contain("progress-bar\" style=\"width:0%\"").And.NotContain("width:50%");
			}
			finally { ClaimsAuthorizationHelper._httpContextAccessor = previous; await app.StopAsync(); }
		}
	}
}
