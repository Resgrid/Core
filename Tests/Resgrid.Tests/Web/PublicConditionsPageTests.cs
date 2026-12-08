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
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.PublicConditions;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web
{
	/// <summary>Renders the staff views of Public Conditions with fixed models (no services).</summary>
	[Area("User")]
	public class PublicConditionsRenderingController : Controller
	{
		public static PublicConditionsStaffView Staff(bool canUpdate)
		{
			var board = new PublicConditionBoard { PublicConditionBoardId = 1, DepartmentId = 7, Token = new string('t', 32), IsEnabled = true, LevelSet = PublicConditionCatalog.BeachFlags,
				StaffingWording = (int)PublicStaffingWordings.Lifeguard, StaffingMaxAgeHours = 12 };
			var location = new PublicConditionLocation { PublicConditionLocationId = 5, DepartmentId = 7, DepartmentGroupId = 11, IsVisible = true, Level = "red", Hazards = "rip-currents",
				Note = "<script>alert(1)</script> Stay out", ConditionUpdatedOn = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc), ConditionUpdatedByUserId = "u1" };
			return new PublicConditionsStaffView
			{
				Department = new Department { DepartmentId = 7, Name = "Bay Lifeguards", TimeZone = "UTC" },
				Board = board,
				Stations = new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 11, DepartmentId = 7, Name = "North Beach" } },
				UnitTypes = new List<string> { "Lifeguard Tower" },
				CanConfigure = canUpdate,
				CanPublishPageNotices = canUpdate,
				Locations = new List<PublicConditionStaffLocation>
				{
					new PublicConditionStaffLocation { Location = location, StationName = "North Beach", DisplayName = "North Beach", CanUpdate = canUpdate, UpdatedByName = "Pat Lee", Staffed = true, StaffedPosts = 2, Posts = 3 }
				},
				Notices = new List<PublicConditionNoticeView>
				{
					new PublicConditionNoticeView { Notice = new PublicConditionNotice { PublicConditionNoticeId = 9, Title = "Jellyfish", Severity = 1, StartsOn = new DateTime(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc) },
						LocationName = "North Beach", CanRemove = canUpdate }
				}
			};
		}

		public IActionResult Index(bool canUpdate) => PartialView("/Areas/User/Views/PublicConditions/Index.cshtml", new PublicConditionsIndexView
		{
			Staff = Staff(canUpdate), PublicUrl = "https://example.test/public/conditions/" + new string('t', 32), LocalNow = new DateTime(2026, 7, 4, 15, 0, 0)
		});

		public IActionResult Settings()
		{
			var staff = Staff(true);
			staff.Board.EmbedEnabled = true;
			return PartialView("/Areas/User/Views/PublicConditions/Settings.cshtml", new PublicConditionsSettingsView
			{
				Staff = staff,
				Input = new PublicConditionBoardInput { IsEnabled = true, LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 12, EmbedEnabled = true },
				Rows = new List<PublicConditionsLocationRow> { new PublicConditionsLocationRow { DepartmentGroupId = 11, StationName = "North Beach", Included = true, SortOrder = 1 } },
				PublicUrl = "https://example.test/public/conditions/" + new string('t', 32),
				EmbedUrl = "https://example.test/public/conditions/" + new string('t', 32) + "/embed",
				FeedUrl = "https://example.test/public/conditions/" + new string('t', 32) + "/feed.json"
			});
		}

		public IActionResult History() => PartialView("/Areas/User/Views/PublicConditions/History.cshtml", new PublicConditionsHistoryView
		{
			LocationName = "North Beach", LevelSet = PublicConditionCatalog.BeachFlags, Department = new Department { TimeZone = "UTC" },
			Changes = new List<PublicConditionChangeView> { new PublicConditionChangeView { Change = new PublicConditionChange { Level = "red", Hazards = "lightning", ChangedOn = DateTime.UtcNow }, ChangedByName = "Pat Lee" } }
		});
	}

	/// <summary>
	/// Lifeguard use case G1: the anonymous public conditions page, its embed route and JSON feed (headers, 404s, encoding, no scripts),
	/// and the staff views rendering.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class PublicConditionsPageTests
	{
		private static readonly string Token = new string('A', 32);
		private static readonly string OffToken = new string('B', 32);

		private static PublicConditionsPage Page() => new PublicConditionsPage
		{
			DepartmentName = "Bay Lifeguards",
			Title = "Beach conditions",
			Intro = "Lifeguards on duty 9 to 5.",
			LevelSet = PublicConditionCatalog.BeachFlags,
			StaffingWording = (int)PublicStaffingWordings.Lifeguard,
			GeneratedOnUtc = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc),
			GeneratedOnLocal = new DateTime(2026, 7, 4, 11, 0, 0),
			Locations = new List<PublicConditionsPageLocation>
			{
				new PublicConditionsPageLocation
				{
					Name = "North <b>Beach</b>", Level = "double-red", LevelColor = "#7f0000", LevelTextColor = "#ffffff", Hazards = new List<string> { "rip-currents", "lightning" },
					Note = "<script>alert('x')</script>Water closed.", UpdatedOnLocal = new DateTime(2026, 7, 4, 10, 30, 0), UpdatedOnUtc = new DateTime(2026, 7, 4, 14, 30, 0, DateTimeKind.Utc),
					Staffed = true, StaffedPosts = 2, Posts = 3,
					Notices = new List<PublicConditionsPageNotice> { new PublicConditionsPageNotice { Severity = 1, Title = "Jellyfish", StartsOnUtc = DateTime.UtcNow } },
					Marine = new PublicConditionsPageMarine
					{
						WaterTemperatureC = 21.5m, WaveHeightM = 1.4m, WavePeriodS = 12m, RipCurrentRisk = MarineRipCurrentRisk.High, SurfHeight = "3 to 5 <i>feet</i>",
						ObservedOnUtc = new DateTime(2026, 7, 4, 14, 20, 0, DateTimeKind.Utc), ObservedOnLocal = new DateTime(2026, 7, 4, 10, 20, 0),
						SurfForecastIssuedOnUtc = new DateTime(2026, 7, 4, 10, 0, 0, DateTimeKind.Utc), SurfForecastIssuedOnLocal = new DateTime(2026, 7, 4, 6, 0, 0),
						NextTides = new List<PublicConditionsPageTide>
						{
							new PublicConditionsPageTide { High = true, HeightM = 1.63m, TimeUtc = new DateTime(2026, 7, 4, 17, 15, 0, DateTimeKind.Utc), TimeLocal = new DateTime(2026, 7, 4, 13, 15, 0) },
							new PublicConditionsPageTide { High = false, HeightM = 0.21m, TimeUtc = new DateTime(2026, 7, 4, 23, 40, 0, DateTimeKind.Utc), TimeLocal = new DateTime(2026, 7, 4, 19, 40, 0) }
						}
					}
				},
				new PublicConditionsPageLocation { Name = "South Beach", Staffed = false, Posts = 1 }
			},
			Notices = new List<PublicConditionsPageNotice> { new PublicConditionsPageNotice { Severity = 3, Title = "Pier closed", Body = "Repairs.", StartsOnUtc = DateTime.UtcNow } },
			WeatherAlerts = new List<PublicConditionsPageWeatherAlert> { new PublicConditionsPageWeatherAlert { Event = "Rip Current Statement", Severity = 2, Headline = "High risk of rip currents" } }
		};

		private static async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> GetAsync(string path)
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine(root!.FullName, "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
			builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor(); builder.Services.AddLocalization(); builder.Services.AddAdminAssistFieldHelpStubs();
			builder.Services.AddWebOptimizerForTests(); builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();

			var service = new Mock<IPublicConditionsService>();
			service.Setup(s => s.GetPublicPageAsync(Token)).ReturnsAsync(Page());
			service.Setup(s => s.GetPublicPageAsync(It.Is<string>(t => t != Token))).ReturnsAsync((PublicConditionsPage)null);
			service.Setup(s => s.GetEmbedPolicyAsync(Token)).ReturnsAsync(new PublicConditionsEmbedPolicy { Enabled = true, FrameAncestors = "https://www.city.gov" });
			service.Setup(s => s.GetEmbedPolicyAsync(It.Is<string>(t => t != Token))).ReturnsAsync(new PublicConditionsEmbedPolicy { Enabled = false, FrameAncestors = "'none'" });
			builder.Services.AddSingleton(service.Object);

			builder.Services.AddControllersWithViews().AddApplicationPart(typeof(Resgrid.Web.Controllers.PublicConditionsPageController).Assembly)
				.AddApplicationPart(typeof(PublicConditionsRenderingController).Assembly);
			await using var app = builder.Build();
			var previous = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			app.Use(async (context, next) =>
			{
				if (context.Request.Path.StartsWithSegments("/User"))
					context.User = new ClaimsPrincipal(new ClaimsIdentity(new List<Claim> { new Claim(ClaimTypes.PrimarySid, "user"), new Claim(ClaimTypes.PrimaryGroupSid, "7") }, "Test"));
				try { await next(); } catch (Exception ex) { context.Response.StatusCode = 500; await context.Response.WriteAsync(ex.ToString()); }
			});
			app.UseRequestLocalization(new RequestLocalizationOptions().SetDefaultCulture("en").AddSupportedCultures("en").AddSupportedUICultures("en"));
			app.MapControllers();
			app.MapControllerRoute("areas", "{area:exists}/{controller}/{action=Index}/{id?}");
			try
			{
				await app.StartAsync();
				using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
				var response = await client.GetAsync(path);
				return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
			}
			finally { ClaimsAuthorizationHelper._httpContextAccessor = previous; await app.StopAsync(); }
		}

		private static string Header(HttpResponseMessage response, string name) =>
			response.Headers.TryGetValues(name, out var values) ? string.Join(",", values)
			: response.Content.Headers.TryGetValues(name, out var content) ? string.Join(",", content) : null;

		[Test]
		public async Task The_page_renders_the_conditions_encoded_without_scripts_and_refreshes_itself()
		{
			var (status, html, response) = await GetAsync("/public/conditions/" + Token);
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().Contain("Beach conditions").And.Contain("North &lt;b&gt;Beach&lt;/b&gt;").And.NotContain("<b>Beach</b>")
				.And.Contain("Double red flag").And.Contain("Water closed to the public.").And.Contain("Rip currents").And.Contain("Lightning")
				.And.Contain("Lifeguard on duty").And.Contain("2 of 3 posts staffed").And.Contain("No lifeguard on duty")
				.And.Contain("Pier closed").And.Contain("Jellyfish").And.Contain("Rip Current Statement").And.Contain("High risk of rip currents")
				.And.Contain("http-equiv=\"refresh\" content=\"60\"").And.Contain("background-color:#7f0000");
			html.Should().NotContain("<script", "the page carries no scripts and the note is encoded");
			// Marine conditions (G5): rip current risk, water temperature in both units, the NWS surf text encoded, waves with period, tides.
			WebUtility.HtmlDecode(html).Should().Contain("21.5 °C (71 °F)");
			html.Should().Contain("rgcond-rip-high").And.Contain("Rip current risk").And.Contain("3 to 5 &lt;i&gt;feet&lt;/i&gt;")
				.And.Contain("Waves offshore").And.Contain("1.4 m (4.6 ft)").And.Contain("12 s period").And.Contain("High tide").And.Contain("Low tide")
				.And.Contain("1.63 m (5.3 ft)").And.Contain("Marine data: NOAA and the National Weather Service");
			html.Should().NotContain("<i>feet</i>");
			Header(response, "Content-Security-Policy").Should().Be(ProtocolPublicPages.PageCsp);
			Header(response, "X-Frame-Options").Should().Be("DENY");
			Header(response, "X-Robots-Tag").Should().Be("noindex, nofollow");
			Header(response, "Cache-Control").Should().Be("public, max-age=30");
		}

		[TestCase("/public/conditions/{off}")]
		[TestCase("/public/conditions/not-a-token")]
		[TestCase("/public/conditions/{off}/embed")]
		[TestCase("/public/conditions/{off}/feed.json")]
		public async Task Unknown_or_off_boards_are_a_plain_404_with_the_strict_headers(string path)
		{
			var (status, _, response) = await GetAsync(path.Replace("{off}", OffToken));
			status.Should().Be(HttpStatusCode.NotFound);
			Header(response, "X-Frame-Options").Should().Be("DENY");
			Header(response, "Content-Security-Policy").Should().Contain("frame-ancestors 'none'");
		}

		[Test]
		public async Task The_embed_route_may_be_framed_by_the_listed_origins_only()
		{
			var (status, html, response) = await GetAsync("/public/conditions/" + Token + "/embed");
			status.Should().Be(HttpStatusCode.OK, html);
			Header(response, "Content-Security-Policy").Should().Be(ProtocolPublicPages.EmbedCsp("https://www.city.gov"));
			Header(response, "X-Frame-Options").Should().BeNull();
			html.Should().Contain("rgcond-embedded");
		}

		[Test]
		public async Task The_feed_is_camel_case_json_readable_from_any_origin()
		{
			var (status, body, response) = await GetAsync("/public/conditions/" + Token + "/feed.json");
			status.Should().Be(HttpStatusCode.OK, body);
			Header(response, "Access-Control-Allow-Origin").Should().Be("*");
			var json = JObject.Parse(body);
			json["title"]!.Value<string>().Should().Be("Beach conditions");
			json["locations"]![0]!["level"]!.Value<string>().Should().Be("double-red");
			json["locations"]![0]!["hazards"]!.Values<string>().Should().Equal("rip-currents", "lightning");
			json["notices"]![0]!["severity"]!.Value<string>().Should().Be("Closure");
			json["weatherAlerts"]![0]!["severity"]!.Value<string>().Should().Be("Moderate");
			body.Should().NotContain("UpdatedOnLocal").And.NotContain("updatedOnLocal");

			var marine = json["locations"]![0]!["marine"]!;
			marine["waterTemperatureC"]!.Value<decimal>().Should().Be(21.5m);
			marine["ripCurrentRisk"]!.Value<string>().Should().Be("high");
			marine["surfHeight"]!.Value<string>().Should().Be("3 to 5 <i>feet</i>", "the feed carries text; the reader encodes it");
			marine["nextTides"]![0]!["type"]!.Value<string>().Should().Be("high");
			marine["nextTides"]![1]!["type"]!.Value<string>().Should().Be("low");
			marine["source"]!.Value<string>().Should().Be("NOAA");
			json["locations"]![1]!["marine"]!.Type.Should().Be(JTokenType.Null, "South Beach has no marine block");
			body.Should().NotContain("ObservedOnLocal").And.NotContain("observedOnLocal");
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task The_staff_screen_offers_the_forms_only_to_members_who_may_update(bool canUpdate)
		{
			var (status, html, _) = await GetAsync("/User/PublicConditionsRendering/Index?canUpdate=" + canUpdate.ToString().ToLowerInvariant());
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().Contain("North Beach").And.Contain("Red flag").And.Contain("Pat Lee").And.Contain("Jellyfish").And.Contain("2 of 3 posts staffed")
				.And.Contain("&lt;script&gt;").And.NotContain("<script>alert(1)");
			if (canUpdate)
				html.Should().Contain("/User/PublicConditions/UpdateCondition").And.Contain("/User/PublicConditions/PublishNotice").And.Contain("/User/PublicConditions/RemoveNotice")
					.And.Contain("/User/PublicConditions/Settings");
			else
				html.Should().NotContain("/User/PublicConditions/UpdateCondition").And.NotContain("/User/PublicConditions/PublishNotice").And.NotContain("/User/PublicConditions/RemoveNotice")
					.And.NotContain("/User/PublicConditions/Settings");
		}

		[Test]
		public async Task The_settings_and_history_pages_render()
		{
			var (status, html, _) = await GetAsync("/User/PublicConditionsRendering/Settings");
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().Contain("Beach warning flags").And.Contain("/User/PublicConditions/Locations").And.Contain("/User/PublicConditions/ReplaceLink")
				.And.Contain("/embed").And.Contain("feed.json").And.Contain("Lifeguard Tower")
				.And.Contain("name=\"ShowMarineConditions\"").And.Contain("Show marine conditions for each location").And.Contain("/User/MarineConditions/Sources");

			(status, html, _) = await GetAsync("/User/PublicConditionsRendering/History");
			status.Should().Be(HttpStatusCode.OK, html);
			html.Should().Contain("Red flag").And.Contain("Lightning").And.Contain("Pat Lee");
		}
	}
}
