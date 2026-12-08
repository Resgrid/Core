using System;
using System.Collections.Generic;
using System.IO;
using File = System.IO.File;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Providers.Claims;
using Resgrid.Services.Records;
using Resgrid.Web.Areas.User.Models.Records;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	[Area("User")]
	public class BeachActivityRenderingController : Controller
	{
		private static readonly DateTime From = new DateTime(2026, 7, 1);
		private static readonly DateTime To = new DateTime(2026, 7, 31);

		private static BeachActivityReport Report()
		{
			var report = new BeachActivityReport
			{
				From = From, To = To, Available = true, DailyLogs = 62, DraftLogs = 1, Granularity = BeachActivityGranularity.Day, Trend = BeachActivityService.Buckets(From, To, BeachActivityGranularity.Day),
				Totals = new BeachActivityTotals { Logs = 62, Days = 31, Attendance = 1250000m, Rescues = 41m, PreventiveActions = 820m, MedicalAids = 12m },
				PeakDay = new BeachActivityPeak { Date = new DateTime(2026, 7, 4), Attendance = 64000m },
				PeakBeachDay = new BeachActivityPeak { Date = new DateTime(2026, 7, 4), Attendance = 40000m, BeachName = "<b>North</b> Beach" },
				RescueReports = 39, PersonsRescued = 44m
			};
			for (var hour = 0; hour < 24; hour++) report.ByHour.Add(new BeachActivityHour { Hour = hour });
			report.ByHour[14].Counts = 4; report.ByHour[14].OnBeach = 8000m; report.ByHour[14].InWater = 2000m; report.ByHour[14].Rescues = 6;
			report.PeakHour = report.ByHour[14];
			report.AttendanceHeat.Add(new BeachActivityHeatCell { Weekday = 5, Hour = 14, Counts = 4, People = 10000m });
			report.Trend[3].Totals = new BeachActivityTotals { Logs = 2, Days = 1, Attendance = 64000m, Rescues = 5m };
			report.ByWeekday = Enumerable.Range(0, 7).Select(i => new BeachActivityWeekday { Day = (DayOfWeek)((i + 1) % 7), Totals = new BeachActivityTotals() }).ToList();
			report.Beaches.Add(new BeachActivityBeach { Key = "11", Name = "<b>North</b> Beach", Totals = new BeachActivityTotals { Logs = 31, Days = 31, Attendance = 700000m, Rescues = 30m } });
			report.Beaches.Add(new BeachActivityBeach { Key = "", Name = null, Totals = new BeachActivityTotals { Logs = 1, Days = 1 } });
			report.ByFlag.Add(new BeachActivityCondition { Key = "double-red", Label = "Double red", Totals = new BeachActivityTotals { Logs = 3, Days = 3, Attendance = 9000m, Rescues = 7m } });
			report.ByFlag.Add(new BeachActivityCondition { Key = "", Label = null, Totals = new BeachActivityTotals { Logs = 1, Days = 1 } });
			report.ByHazard.Add(new BeachActivityCondition { Key = "rip-currents", Label = "Rip currents", Totals = new BeachActivityTotals { Logs = 20, Days = 20, Attendance = 400000m, Rescues = 25m } });
			report.RescueCauses.Add(new BeachActivityCount { Key = "rip-current", Label = "Rip current", Reports = 30, Persons = 34m, Percent = 76.9m });
			report.RescueActivities.Add(new BeachActivityCount { Key = "", Label = null, Reports = 39, Persons = 44m, Percent = 100m });
			report.Totals.Drownings = 3m; report.Totals.DrowningsGuarded = 1m; report.Totals.DrowningsUnguarded = 2m;
			report.TimeToWater = new BeachActivityTimeToWater
			{
				ReportsWithCall = 30, ReportsWithoutCall = 9, Calls = 28, NoInWaterStatus = 4, InWaterBeforeCall = 2,
				Overall = new BeachActivityTimeStats { Count = 22, MedianSeconds = 95, Percentile90Seconds = 260 },
				ByBeach = { new BeachActivityTimeGroup { Key = "11", Label = "<b>North</b> Beach", Stats = new BeachActivityTimeStats { Count = 22, MedianSeconds = 95, Percentile90Seconds = 260 } } },
				ByRecognized = { new BeachActivityTimeGroup { Key = "tower-scan", Label = "Tower scan", Stats = new BeachActivityTimeStats { Count = 15, MedianSeconds = 70, Percentile90Seconds = 140 } },
					new BeachActivityTimeGroup { Key = "", Label = null, Stats = new BeachActivityTimeStats { Count = 7, MedianSeconds = 180, Percentile90Seconds = 300 } } }
			};
			report.PreviousYear = new BeachActivityReport
			{
				From = From.AddYears(-1), To = To.AddYears(-1), Available = true, DailyLogs = 60, RescueReports = 30,
				Totals = new BeachActivityTotals { Logs = 60, Days = 30, Attendance = 1000000m, Rescues = 50m, PreventiveActions = 800m, MedicalAids = 12m, DrowningsGuarded = 0m },
				TimeToWater = new BeachActivityTimeToWater { Overall = new BeachActivityTimeStats { Count = 20, MedianSeconds = 120, Percentile90Seconds = 300 } }
			};
			report.YearOverYear.Add(new BeachActivityYearRow
			{
				Key = "11", Name = "<b>North</b> Beach", Current = report.Beaches[0].Totals, Previous = new BeachActivityTotals { Attendance = 560000m, Rescues = 40m },
				CurrentMedianSeconds = 95, PreviousMedianSeconds = 120
			});
			return report;
		}

		public IActionResult Page(bool canExport)
		{
			var report = Report();
			return PartialView("/Areas/User/Views/RecordSavedReports/BeachActivity.cshtml", new RecordBeachActivityView
			{
				Department = new Department { Name = "Bay Lifeguards" }, From = From, To = To, Today = new DateTime(2026, 9, 15), StationGroupId = null, Report = report, CanExport = canExport,
				Beaches = new List<SelectListItem> { new SelectListItem("<i>North</i> Beach", "11") },
				Warnings = BeachActivityService.Warnings(report, System.Globalization.CultureInfo.GetCultureInfo("en")).ToList()
			});
		}

		public IActionResult Missing() => PartialView("/Areas/User/Views/RecordSavedReports/BeachActivity.cshtml", new RecordBeachActivityView
		{
			Department = new Department(), From = From, To = To, Today = new DateTime(2026, 9, 15), Report = new BeachActivityReport { From = From, To = To, Available = false }, CanExport = true
		});

		public IActionResult Invalid() => PartialView("/Areas/User/Views/RecordSavedReports/BeachActivity.cshtml", new RecordBeachActivityView
		{
			Department = new Department(), From = To, To = From, Today = new DateTime(2026, 9, 15), ErrorMessage = "Choose a period of at most 731 days."
		});

		public IActionResult Index(bool usla, bool beach) => PartialView("/Areas/User/Views/RecordSavedReports/Index.cshtml", new RecordSavedReportsIndexView
		{
			Department = new Department(), Reports = new List<RmsSavedReportDefinition>(), UslaAvailable = usla, BeachActivityAvailable = beach
		});
	}

	[TestFixture, NonParallelizable]
	public class BeachActivityRenderingTests
	{
		private static async Task<(HttpStatusCode Status, string Html)> GetAsync(string path)
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine((root ?? throw new InvalidOperationException("Could not locate Resgrid.sln above the test output.")).FullName, "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
			builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor(); builder.Services.AddLocalization(); builder.Services.AddAdminAssistFieldHelpStubs();
			builder.Services.AddWebOptimizerForTests(); builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
			builder.Services.AddControllersWithViews().AddApplicationPart(typeof(Resgrid.Web.Areas.User.Controllers.RecordSavedReportsController).Assembly)
				.AddApplicationPart(typeof(BeachActivityRenderingController).Assembly);
			await using var app = builder.Build();
			var previous = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			app.Use(async (context, next) =>
			{
				context.User = new ClaimsPrincipal(new ClaimsIdentity(new List<Claim> { new Claim(ClaimTypes.PrimarySid, "user"), new Claim(ClaimTypes.PrimaryGroupSid, "12"),
					new Claim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.View) }, "Test"));
				try { await next(); } catch (Exception ex) { context.Response.StatusCode = 500; await context.Response.WriteAsync(ex.ToString()); }
			});
			app.UseRequestLocalization(new RequestLocalizationOptions().SetDefaultCulture("en").AddSupportedCultures("en").AddSupportedUICultures("en"));
			app.MapControllerRoute("areas", "{area:exists}/{controller}/{action=Index}/{id?}");
			try
			{
				await app.StartAsync();
				using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
				var response = await client.GetAsync(path);
				return (response.StatusCode, await response.Content.ReadAsStringAsync());
			}
			finally { ClaimsAuthorizationHelper._httpContextAccessor = previous; await app.StopAsync(); }
		}

		[Test]
		public async Task The_page_shows_the_totals_rates_charts_breakdowns_and_the_downloads()
		{
			var (status, html) = await GetAsync("/User/BeachActivityRendering/Page?canExport=true");
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().Contain("Beach attendance and activity").And.Contain("1,250,000").And.Contain("per 100,000 attendance")
				.And.Contain("3.3", "41 rescues per 1,250,000 attendance is 3.3 per 100,000")
				.And.Contain("busiest beach: &lt;b&gt;North&lt;/b&gt; Beach").And.NotContain("<b>North</b>").And.NotContain("<i>North</i>")
				.And.Contain("(no beach)").And.Contain("Double red").And.Contain("Not recorded").And.Contain("Rip currents").And.Contain("Rip current")
				.And.Contain("1 daily logs dated in this period are not finalized")
				.And.Contain("id=\"beachTrend\"").And.Contain("id=\"beachHours\"").And.Contain("rms-heat")
				.And.Contain("[null,null,null", "an hour without a count is drawn as no bar, not a zero")
				.And.Contain("/User/RecordSavedReports/BeachActivityCsv?from=2026-07-01&amp;to=2026-07-31")
				.And.Contain("/User/RecordSavedReports/BeachActivityPdf?from=2026-07-01&amp;to=2026-07-31")
				.And.Contain("max=\"2026-09-15\"");

			// G6: the drowning split, the time from call to water and the same dates a year earlier.
			html.Should().Contain("1 guarded").And.Contain("2 unguarded")
				.And.Contain("id=\"time-to-water\"").And.Contain("Time from call to water").And.Contain("1:35").And.Contain("4:20").And.Contain("Tower scan").And.Contain("1:10")
				.And.Contain("Reports not linked to a call 9").And.Contain("Calls with no In Water or On Scene status 4").And.Contain("before the call started 2")
				.And.Contain("id=\"year-over-year\"").And.Contain("Compared with a year earlier").And.Contain("7/1/2025")
				.And.Contain("&#x2B;25.0 %", "1,250,000 against 1,000,000; Razor encodes the plus sign").And.Contain("-18.0 %", "41 rescues against 50").And.Contain("-0:25", "95 s against 120 s")
				.And.Contain("-25.0 %", "North: 30 rescues against 40")
				.And.NotContain("<b>North</b>");
		}

		[Test]
		public async Task Without_export_permission_a_daily_log_or_a_valid_period_the_page_offers_no_files()
		{
			var (status, html) = await GetAsync("/User/BeachActivityRendering/Page?canExport=false");
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().NotContain("BeachActivityCsv").And.NotContain("BeachActivityPdf");

			(status, html) = await GetAsync("/User/BeachActivityRendering/Missing");
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().Contain("No daily log definition from the Lifeguard and Aquatic Safety pack").And.NotContain("BeachActivityCsv");

			(status, html) = await GetAsync("/User/BeachActivityRendering/Invalid");
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().Contain("alert-danger").And.Contain("Choose a period of at most 731 days.").And.NotContain("BeachActivityCsv");
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task Saved_reports_link_the_beach_activity_only_when_the_department_has_a_daily_log(bool beach)
		{
			var (status, html) = await GetAsync("/User/BeachActivityRendering/Index?usla=true&beach=" + beach.ToString().ToLowerInvariant());
			status.Should().Be(HttpStatusCode.OK, html);
			if (beach) html.Should().Contain("/User/RecordSavedReports/BeachActivity").And.Contain("Beach attendance and activity");
			else html.Should().NotContain("/User/RecordSavedReports/BeachActivity");
		}
	}
}
