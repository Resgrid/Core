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
	public class UslaStatisticsRenderingController : Controller
	{
		private static UslaAnnualStatistics Statistics()
		{
			var statistics = new UslaAnnualStatistics { Year = 2025, ThroughDate = new DateTime(2025, 12, 31), Available = true, DailyLogs = 214, DraftLogs = 2 };
			foreach (var field in RecordTemplateCatalog.LifeguardUslaCountFields)
				statistics.Categories.Add(new UslaStatisticsCategory { Key = field.Key, UslaLabel = field.Value, FieldLabel = field.Value });
			statistics.Categories.Single(c => c.Key == "beach_attendance").Total = 1250000m;
			statistics.Categories.Single(c => c.Key == "rescues_rip_current").Total = 41m;
			statistics.Categories.Single(c => c.Key == "rescues_rip_current").FromReports = 39m;
			statistics.Beaches.Add(new UslaStatisticsBeach { Key = "11", Name = "<b>North</b> Beach", DailyLogs = 120, Totals = { ["beach_attendance"] = 700000m, ["rescues_rip_current"] = 30m } });
			statistics.Beaches.Add(new UslaStatisticsBeach { Key = "", Name = null, DailyLogs = 1 });
			return statistics;
		}

		public IActionResult Page(bool canExport)
		{
			var statistics = Statistics();
			return PartialView("/Areas/User/Views/RecordSavedReports/Usla.cshtml", new RecordUslaStatisticsView
			{
				Department = new Department { Name = "Bay Lifeguards" }, Year = 2025, Years = new List<int> { 2026, 2025 }, Statistics = statistics, CanExport = canExport,
				Warnings = UslaStatisticsService.Warnings(statistics, System.Globalization.CultureInfo.GetCultureInfo("en")).ToList()
			});
		}

		public IActionResult Missing() => PartialView("/Areas/User/Views/RecordSavedReports/Usla.cshtml", new RecordUslaStatisticsView
		{
			Department = new Department(), Year = 2025, Years = new List<int> { 2025 }, Statistics = new UslaAnnualStatistics { Year = 2025, Available = false }
		});

		public IActionResult Index(bool usla) => PartialView("/Areas/User/Views/RecordSavedReports/Index.cshtml", new RecordSavedReportsIndexView
		{
			Department = new Department(), Reports = new List<RmsSavedReportDefinition>(), UslaAvailable = usla
		});
	}

	[TestFixture, NonParallelizable]
	public class UslaStatisticsRenderingTests
	{
		private static async Task<(HttpStatusCode Status, string Html)> GetAsync(string path)
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine(root!.FullName, "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
			builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor(); builder.Services.AddLocalization(); builder.Services.AddAdminAssistFieldHelpStubs();
			builder.Services.AddWebOptimizerForTests(); builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
			builder.Services.AddControllersWithViews().AddApplicationPart(typeof(Resgrid.Web.Areas.User.Controllers.RecordSavedReportsController).Assembly)
				.AddApplicationPart(typeof(UslaStatisticsRenderingController).Assembly);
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
		public async Task The_page_shows_every_USLA_category_the_check_column_beaches_and_the_downloads()
		{
			var (status, html) = await GetAsync("/User/UslaStatisticsRendering/Page?canExport=true");
			status.Should().Be(HttpStatusCode.OK, html);
			foreach (var field in RecordTemplateCatalog.LifeguardUslaCountFields)
				html.Should().Contain(WebUtility.HtmlEncode(field.Value));
			html.Should().Contain("USLA annual statistics").And.Contain("1,250,000").And.Contain("39").And.Contain("text-warning", "a check that differs from the total is highlighted")
				.And.Contain("&lt;b&gt;North&lt;/b&gt; Beach").And.NotContain("<b>North</b>").And.Contain("(no beach)")
				.And.Contain("214 daily logs counted").And.Contain("2 daily logs dated in this period are not finalized")
				.And.Contain("/User/RecordSavedReports/UslaCsv?year=2025").And.Contain("/User/RecordSavedReports/UslaPdf?year=2025");
		}

		[Test]
		public async Task Without_export_permission_or_a_daily_log_the_page_offers_no_files()
		{
			var (status, html) = await GetAsync("/User/UslaStatisticsRendering/Page?canExport=false");
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().NotContain("UslaCsv").And.NotContain("UslaPdf");

			(status, html) = await GetAsync("/User/UslaStatisticsRendering/Missing");
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().Contain("No daily log definition from the Lifeguard and Aquatic Safety pack").And.NotContain("UslaCsv");
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task Saved_reports_link_the_USLA_statistics_only_when_the_department_has_a_daily_log(bool usla)
		{
			var (status, html) = await GetAsync("/User/UslaStatisticsRendering/Index?usla=" + usla.ToString().ToLowerInvariant());
			status.Should().Be(HttpStatusCode.OK, html);
			if (usla) html.Should().Contain("/User/RecordSavedReports/Usla").And.Contain("Built-in reports");
			else html.Should().NotContain("/User/RecordSavedReports/Usla");
		}
	}
}
