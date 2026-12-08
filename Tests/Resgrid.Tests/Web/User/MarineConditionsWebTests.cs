using System;
using System.Collections.Generic;
using System.IO;
using File = System.IO.File;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.MarineConditions;
using Resgrid.Web.Areas.User.Models.Records;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Renders the marine conditions views and the record form's fill bar with fixed models (no services).</summary>
	[Area("User")]
	public class MarineRenderingController : Controller
	{
		private static readonly DateTime Now = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc);
		private static readonly Department Department = new Department { DepartmentId = 77, Name = "Bay Lifeguards", TimeZone = "UTC" };

		public IActionResult Index(bool admin) => PartialView("/Areas/User/Views/MarineConditions/Index.cshtml", new MarineConditionsIndexView
		{
			Department = Department,
			CanEditSources = admin,
			LocalNow = Now,
			Locations = new List<MarineConditionsLocation>
			{
				new MarineConditionsLocation
				{
					DepartmentGroupId = 11, Name = "North <b>Beach</b>",
					Source = new MarineConditionSource { DepartmentGroupId = 11, BuoyStationId = "46025", TideStationId = "9410840", SurfForecastOffice = "LOX", SurfZoneId = "CAZ364" },
					Buoy = new MarineBuoyObservation { StationId = "46025", Found = true, ObservedOnUtc = Now.AddMinutes(-40), WaterTemperatureC = 21.5m, AirTemperatureC = 18.2m,
						WaveHeightM = 1.4m, DominantWavePeriodS = 12m, WaveDirectionDegrees = 270, WindSpeedMs = 4.1m, WindGustMs = 6m, WindDirectionDegrees = 225 },
					WaterTemperatureC = 21.5m, WaterTemperatureSource = MarineSourceKinds.Buoy, WaterTemperatureObservedOnUtc = Now.AddMinutes(-40),
					PreviousTide = new MarineTideEvent { TimeUtc = Now.AddHours(-4), HeightM = 0.3m, High = false },
					NextTides = new List<MarineTideEvent> { new MarineTideEvent { TimeUtc = Now.AddHours(2), HeightM = 1.63m, High = true } },
					Surf = new MarineSurfSegment
					{
						Zones = new List<string> { "CAZ364" }, AreaName = "Los Angeles County Beaches", Headline = "HIGH RIP CURRENT RISK",
						Periods = new List<MarineSurfPeriod>
						{
							new MarineSurfPeriod { Name = "TODAY", Items = new List<MarineSurfItem>
							{
								new MarineSurfItem { Label = "Rip Current Risk", Value = "High" },
								new MarineSurfItem { Label = "Surf Height", Value = "3 to 5 feet <script>x</script>" },
								new MarineSurfItem { Label = "Astronomical Tides", Value = "High 5.4 feet\nLow 0.9 feet" }
							} }
						}
					},
					SurfIssuedOnUtc = Now.AddHours(-5), RipCurrentRisk = MarineRipCurrentRisk.High
				},
				new MarineConditionsLocation
				{
					DepartmentGroupId = 12, Name = "South Beach",
					Source = new MarineConditionSource { DepartmentGroupId = 12, BuoyStationId = "46221", SurfForecastOffice = "SGX", SurfZoneId = "CAZ552" },
					Problems = new List<MarineProblem>
					{
						new MarineProblem { Source = MarineSourceKinds.Buoy, Code = MarineProblemCodes.Stale },
						new MarineProblem { Source = MarineSourceKinds.Surf, Code = MarineProblemCodes.NoneIssued }
					}
				}
			}
		});

		public IActionResult Empty() => PartialView("/Areas/User/Views/MarineConditions/Index.cshtml", new MarineConditionsIndexView { Department = Department, CanEditSources = true, LocalNow = Now });

		public IActionResult Sources() => PartialView("/Areas/User/Views/MarineConditions/Sources.cshtml", new MarineSourcesView
		{
			Department = Department,
			Error = "A tide station id is seven digits <b>x</b>",
			Rows = new List<MarineSourceSetup>
			{
				new MarineSourceSetup { DepartmentGroupId = 13, Name = "City Pool", HasLocation = false },
				new MarineSourceSetup { DepartmentGroupId = 11, Name = "North Beach", HasLocation = true,
					Source = new MarineConditionSource { DepartmentGroupId = 11, BuoyStationId = "46025", TideStationId = "9410840", SurfForecastOffice = "LOX", SurfZoneId = "CAZ364" } }
			}
		});

		public IActionResult Definition(bool fill) => PartialView("/Areas/User/Views/Records/EditDefinition.cshtml", new RecordDefinitionFormView
		{
			DefinitionKey = "pack.lifeguard.daily-log", DefinitionName = "Daily log", Department = Department, MarineFill = fill
		});
	}

	/// <summary>
	/// Lifeguard use case G5 on the web: who may change sources or ask for suggestions, the record prefill endpoint, and the marine
	/// conditions page, sources screen and record fill bar rendering encoded.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class MarineConditionsWebTests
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

		private static (MarineConditionsController Controller, Mock<IMarineConditionsService> Marine, Mock<IRecordDefinitionsService> Definitions) Build(bool departmentAdmin)
		{
			var claims = new List<Claim> { new Claim(ClaimTypes.PrimarySid, "user"), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) };
			if (departmentAdmin) claims.Add(new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));
			var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

			var marine = new Mock<IMarineConditionsService>();
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			var definitions = new Mock<IRecordDefinitionsService>();
			var controller = new MarineConditionsController(marine.Object, departments.Object, definitions.Object, Strings<Resgrid.Localization.Areas.User.MarineConditions.MarineConditions>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext },
				TempData = new TempDataDictionary(httpContext, Mock.Of<ITempDataProvider>()),
				Url = Mock.Of<IUrlHelper>()
			};
			return (controller, marine, definitions);
		}

		[Test]
		public async Task Only_department_admins_see_change_or_get_suggestions_for_the_sources()
		{
			var (controller, marine, _) = Build(departmentAdmin: false);

			(await controller.Sources()).Should().BeOfType<ForbidResult>();
			(await controller.Sources(new List<MarineSourceInput> { new MarineSourceInput { DepartmentGroupId = 11, BuoyStationId = "46025" } })).Should().BeOfType<ForbidResult>();
			(await controller.Suggest(11)).Should().BeOfType<ForbidResult>();
			marine.VerifyNoOtherCalls();
		}

		[Test]
		public async Task An_admins_refused_save_comes_back_as_its_message_and_an_unknown_station_has_no_suggestions()
		{
			var (controller, marine, _) = Build(departmentAdmin: true);
			marine.Setup(m => m.SaveSourcesAsync(DepartmentId, "user", It.IsAny<IReadOnlyList<MarineSourceInput>>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new MarineConditionsException("tide", "A tide station id is seven digits (for example 9410840)."));
			marine.Setup(m => m.SuggestAsync(DepartmentId, 99, It.IsAny<CancellationToken>())).ThrowsAsync(new MarineConditionsException("unknown-station", "no"));

			var result = await controller.Sources(new List<MarineSourceInput> { new MarineSourceInput { DepartmentGroupId = 11, TideStationId = "1" } });

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Sources");
			controller.TempData["MarineConditionsError"].Should().Be("A tide station id is seven digits (for example 9410840).", "the key is not in the stub localizer, so the service's message is shown");
			(await controller.Suggest(99)).Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task Suggestions_come_back_as_json_for_admins()
		{
			var (controller, marine, _) = Build(departmentAdmin: true);
			marine.Setup(m => m.SuggestAsync(DepartmentId, 11, It.IsAny<CancellationToken>())).ReturnsAsync(new MarineSourceSuggestions
			{
				DepartmentGroupId = 11, HasLocation = true, Office = "LOX", SurfForecastFound = true,
				Buoys = new List<MarineStationSuggestion> { new MarineStationSuggestion { Id = "46268", Name = "Topanga Nearshore", DistanceKm = 18.6 } },
				SurfZones = new List<MarineSurfZoneOption> { new MarineSurfZoneOption { ZoneId = "CAZ364", AreaName = "Los Angeles County Beaches" } }
			});

			var json = JObject.FromObject(((JsonResult)await controller.Suggest(11)).Value);

			json["hasLocation"]!.Value<bool>().Should().BeTrue();
			json["buoys"]![0]!["id"]!.Value<string>().Should().Be("46268");
			json["buoys"]![0]!["km"]!.Value<double>().Should().Be(18.6);
			json["office"]!.Value<string>().Should().Be("LOX");
			json["surfZones"]![0]!["zone"]!.Value<string>().Should().Be("CAZ364");
		}

		[Test]
		public async Task The_record_prefill_answers_only_for_a_definition_with_marine_fields()
		{
			var (controller, marine, definitions) = Build(departmentAdmin: false);
			var daily = new RecordDefinitionSchema { Sections = new List<RecordSectionSchema> { new RecordSectionSchema { Key = "conditions", Fields = new List<RecordFieldSchema>
			{
				new RecordFieldSchema { Key = MarineFieldKeys.WaterTemperature, Type = RmsFieldType.Quantity, UnitFamily = "temperature", DefaultUnit = "F", Classification = RmsFieldClassification.Standard }
			} } } };
			definitions.Setup(d => d.GetCurrentPublishedAsync(DepartmentId, "daily")).ReturnsAsync(new RmsRecordDefinitionVersion { DefinitionKey = "daily", Schema = daily });
			definitions.Setup(d => d.GetCurrentPublishedAsync(DepartmentId, "shift")).ReturnsAsync(new RmsRecordDefinitionVersion { DefinitionKey = "shift", Schema = new RecordDefinitionSchema() });
			marine.Setup(m => m.GetPrefillAsync(DepartmentId, 11, It.IsAny<CancellationToken>())).ReturnsAsync(new MarineConditionsPrefill
			{
				DepartmentGroupId = 11, WaterTemperatureC = 20m, WaterTemperatureSource = MarineSourceKinds.Buoy, BuoyStationId = "46025", ObservedOnUtc = new DateTime(2026, 7, 4, 14, 20, 0, DateTimeKind.Utc)
			});

			(await controller.Prefill(11, "shift")).Should().BeOfType<NotFoundResult>();
			(await controller.Prefill(11, "unknown")).Should().BeOfType<NotFoundResult>();
			(await controller.Prefill(11, null)).Should().BeOfType<NotFoundResult>();
			marine.Verify(m => m.GetPrefillAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never());

			var json = JObject.FromObject(((JsonResult)await controller.Prefill(11, "daily")).Value);
			json["values"]![0]!["field"]!.Value<string>().Should().Be(MarineFieldKeys.WaterTemperature);
			json["values"]![0]!["value"]!.Value<string>().Should().Be("68");
			json["values"]![0]!["unit"]!.Value<string>().Should().Be("F");
			json["stations"]!.Value<string>().Should().Be("46025");
			json["observed"]!.Value<string>().Should().NotBeNullOrEmpty();
		}

		[Test]
		public async Task The_marine_views_and_the_record_fill_bar_render_encoded()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine(root!.FullName, "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
			builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor(); builder.Services.AddLocalization(); builder.Services.AddAdminAssistFieldHelpStubs();
			builder.Services.AddWebOptimizerForTests();
			builder.Services.AddSingleton(Mock.Of<IUdfRenderingService>());
			builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
			builder.Services.AddControllersWithViews().AddRazorOptions(o => o.AreaViewLocationFormats.Add("/Areas/User/Views/Records/{0}.cshtml"))
				.AddApplicationPart(typeof(RecordCallsController).Assembly)
				.AddApplicationPart(typeof(MarineRenderingController).Assembly);
			await using var app = builder.Build();
			var previous = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			app.Use(async (context, next) =>
			{
				context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, "user"), new Claim(ClaimTypes.PrimaryGroupSid, "77"),
					new Claim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Create), new Claim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View) }, "Test"));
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

				var html = await Get("/User/MarineRendering/Index?admin=true");
				html.Should().Contain("Marine Conditions").And.Contain("North &lt;b&gt;Beach&lt;/b&gt;").And.NotContain("<b>Beach</b>")
					.And.Contain("Rip current risk").And.Contain("HIGH RIP CURRENT RISK").And.Contain("Surf zone forecast").And.Contain("Tides")
					.And.Contain("3 to 5 feet &lt;script&gt;").And.NotContain("<script>x</script>")
					.And.Contain("ndbc.noaa.gov").And.Contain("46025").And.Contain("9410840")
					.And.Contain("The buoy has not reported in the last six hours.")
					.And.Contain("The forecast office has no surf zone forecast out right now.")
					.And.Contain("/User/MarineConditions/Sources");
				WebUtility.HtmlDecode(html).Should().Contain("21.5 °C (71 °F)");
				(await Get("/User/MarineRendering/Index?admin=false")).Should().NotContain("/User/MarineConditions/Sources\"");
				(await Get("/User/MarineRendering/Empty")).Should().Contain("No station has marine data sources yet.");

				html = await Get("/User/MarineRendering/Sources");
				html.Should().Contain("Marine Data Sources").And.Contain("name=\"rows[0].DepartmentGroupId\" value=\"13\"").And.Contain("name=\"rows[1].BuoyStationId\"")
					.And.Contain("value=\"46025\"").And.Contain("value=\"CAZ364\"").And.Contain("location to get suggestions.")
					.And.Contain("marine-suggest").And.Contain("seven digits &lt;b&gt;x&lt;/b&gt;")
					.And.Contain("__RequestVerificationToken");

				html = await Get("/User/MarineRendering/Definition?fill=true");
				html.Should().Contain("rms-marine-fill-button").And.Contain("Fill from marine data").And.Contain("/User/MarineConditions/Prefill")
					.And.Contain("data-definition=\"pack.lifeguard.daily-log\"");
				(await Get("/User/MarineRendering/Definition?fill=false")).Should().NotContain("rms-marine-fill");

				// A partial view does not render @section Scripts: check the fill script is there and fills blank fields only.
				var script = await File.ReadAllTextAsync(Path.Combine(root.FullName, "Web", "Resgrid.Web", "wwwroot", "js", "record-marine-fill.js"));
				script.Should().Contain(".rms-marine-fill-button").And.Contain("input.val() !== ''").And.Contain("data-need-station")
					.And.Contain("if (stationId(form) !== group) { result.text(''); return; }", "readings of a station the user changed away from are not applied")
					.And.Contain("if (item.unit && (!unit.length", "a value whose unit the form cannot show is skipped before the number is set");
			}
			finally { ClaimsAuthorizationHelper._httpContextAccessor = previous; await app.StopAsync(); }
		}
	}
}
