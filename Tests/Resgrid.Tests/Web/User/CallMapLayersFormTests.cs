using System;
using System.Collections.Generic;
using System.IO;
using File = System.IO.File;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// "Layers on call maps" on the Mapping Layers page through the real MVC pipeline: what the page offers, antiforgery, the
	/// department-admin gate, only the department's own layers kept, and the hydrant choice kept while its row is not offered.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class CallMapLayersFormTests
	{
		private const int Dept = 77;

		private sealed class PageBodyFilter : IResultFilter
		{
			public void OnResultExecuting(ResultExecutingContext context)
			{
				if (context.Result is ViewResult view)
					context.Result = new PartialViewResult { ViewName = "/Areas/User/Views/" + context.RouteData.Values["controller"] + "/" + (view.ViewName ?? context.RouteData.Values["action"]) + ".cshtml", ViewData = view.ViewData, TempData = view.TempData };
			}
			public void OnResultExecuted(ResultExecutedContext context) { }
		}

		private sealed class TestAuthentication : AuthenticationHandler<AuthenticationSchemeOptions>
		{
			public TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : base(options, logger, encoder) { }
			protected override Task<AuthenticateResult> HandleAuthenticateAsync()
			{
				// NameIdentifier pins the antiforgery claim uid, so a token issued to the admin also validates for the member request:
				// the member checks below then reach the controller's own admin gate instead of failing antiforgery.
				var claims = new List<Claim> { new Claim(ClaimTypes.NameIdentifier, "manager"), new Claim(ClaimTypes.PrimarySid, "manager"), new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()), new Claim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.View) };
				if (!Request.Headers.ContainsKey("X-Member"))
					claims.Add(new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));
				return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "bulk-test")), "bulk-test")));
			}
		}

		private static string Token(string html)
			=> WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);

		[Test]
		public async Task Layer_choices_are_offered_and_saved_for_the_department()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine(root!.FullName, "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
			builder.Logging.ClearProviders();
			builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor();
			builder.Services.AddLocalization(); builder.Services.AddAdminAssistFieldHelpStubs(); builder.Services.AddWebOptimizerForTests();
			builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
			builder.Services.AddAuthentication("bulk-test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("bulk-test", _ => { });
			builder.Services.AddAuthorization();
			builder.Services.AddControllersWithViews(o => o.Filters.Add(new PageBodyFilter())).AddApplicationPart(typeof(MappingController).Assembly);

			var mapping = new Mock<IMappingService>();
			mapping.Setup(x => x.GetMapLayersForTypeDepartmentAsync(Dept, MapLayerTypes.TopLevel)).ReturnsAsync(new List<MapLayer>
			{
				new MapLayer { PgId = "county", DepartmentId = Dept, Name = "County <hydrants>", IsOnByDefault = true },
				new MapLayer { PgId = "districts", DepartmentId = Dept, Name = "Districts" }
			});
			builder.Services.AddSingleton(mapping.Object);
			var hydrantsOn = true;
			var hydrants = new Mock<IRecordsHydrantsService>();
			hydrants.Setup(x => x.IsModuleEnabledAsync(Dept)).ReturnsAsync(() => hydrantsOn);
			builder.Services.AddSingleton(hydrants.Object);

			var stored = new CallMapLayersConfig();
			var saves = 0;
			var departmentSettings = new Mock<IDepartmentSettingsService>();
			departmentSettings.Setup(x => x.GetMapConfigForDepartmentAsync(It.IsAny<int>(), It.IsAny<string>())).ReturnsAsync(new Resgrid.Config.ResolvedMapConfig());
			departmentSettings.Setup(x => x.GetCallMapLayersAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => stored);
			departmentSettings.Setup(x => x.SaveCallMapLayersAsync(Dept, It.IsAny<CallMapLayersConfig>(), It.IsAny<CancellationToken>()))
				.Callback((int _, CallMapLayersConfig config, CancellationToken _) => { stored = config; saves++; }).Returns(Task.CompletedTask);
			builder.Services.AddSingleton(departmentSettings.Object);
			builder.Services.AddSingleton(Mock.Of<IGeoLocationProvider>());
			builder.Services.AddSingleton(Mock.Of<ICallsService>());
			builder.Services.AddSingleton(Mock.Of<IDepartmentGroupsService>());
			builder.Services.AddSingleton(Mock.Of<IActionLogsService>());
			builder.Services.AddSingleton(Mock.Of<IUnitsService>());
			builder.Services.AddSingleton(Mock.Of<IPoiImportService>());
			builder.Services.AddSingleton(Mock.Of<IPermissionsService>());
			builder.Services.AddSingleton(Mock.Of<IPersonnelRolesService>());
			builder.Services.AddSingleton(Mock.Of<IProtectedReadService>());
			builder.Services.AddSingleton(Mock.Of<IDispatchScopeService>());
			builder.Services.AddSingleton(Mock.Of<ITypeIconsService>());
			builder.Services.AddSingleton(Mock.Of<IMapIconsService>());
			builder.Services.AddSingleton(Mock.Of<ICustomStateService>());
			builder.Services.AddSingleton(Mock.Of<Resgrid.Model.Services.IAuthorizationService>());
			builder.Services.AddSingleton(Mock.Of<IDepartmentsService>(d => d.GetDepartmentByIdAsync(Dept, false) == Task.FromResult(new Department { DepartmentId = Dept, TimeZone = "Pacific Standard Time" })));
			await using var app = builder.Build();
			var previous = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			// Both pages read the department map config through SettingsHelper's service-locator statics; point them at this host
			// for the test and put back whatever was there.
			var settingsFlags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
			var settingsAccessorField = typeof(SettingsHelper).GetField("_httpContextAccessor", settingsFlags);
			var settingsServiceField = typeof(SettingsHelper).GetField("_departmentSettingsService", settingsFlags);
			var previousSettingsAccessor = settingsAccessorField!.GetValue(null);
			var previousSettingsService = settingsServiceField!.GetValue(null);
			settingsAccessorField.SetValue(null, app.Services.GetRequiredService<IHttpContextAccessor>());
			settingsServiceField.SetValue(null, departmentSettings.Object);
			app.Use(async (context, next) => { try { await next(); } catch (Exception ex) { context.Response.StatusCode = 500; await context.Response.WriteAsync(ex.ToString()); } });
			app.UseRequestLocalization(new RequestLocalizationOptions().SetDefaultCulture("en").AddSupportedCultures("en").AddSupportedUICultures("en"));
			app.UseRouting(); app.UseAuthentication(); app.UseAuthorization();
			app.MapControllerRoute("areas", "{area:exists}/{controller}/{action=Index}/{id?}");
			try
			{
				await app.StartAsync();
				using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() };
				using var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()) };
				async Task<HttpResponseMessage> Post(bool member, params (string Key, string Value)[] fields)
				{
					var request = new HttpRequestMessage(HttpMethod.Post, "/User/Mapping/SaveCallMapLayers") { Content = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))) };
					if (member)
						request.Headers.Add("X-Member", "1");
					return await client.SendAsync(request);
				}
				async Task<string> Page()
				{
					var response = await client.GetAsync("/User/Mapping/Layers");
					var html = await response.Content.ReadAsStringAsync();
					response.StatusCode.Should().Be(HttpStatusCode.OK, html);
					return html;
				}
				static string Selected(string html, string id)
					=> Regex.Match(Regex.Match(html, "<select[^>]*id=\"" + id + "\".*?</select>", RegexOptions.Singleline).Value, "<option[^>]*selected[^>]*>([^<]*)<").Groups[1].Value;

				var html = await Page();
				html.Should().Contain("County &lt;hydrants&gt;").And.NotContain("County <hydrants>");
				Selected(html, "callMapHydrants").Should().Be("Same as other maps (now shown)");
				Selected(html, "callMapLayer0").Should().Be("Same as other maps (now shown)");
				Selected(html, "callMapLayer1").Should().Be("Same as other maps (now hidden)");
				var token = Token(html);

				(await Post(false, ("Hydrants", "2"))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "no antiforgery token");
				// SecureBaseController.Unauthorized() sends the browser to the Unauthorized page.
				(await Post(true, ("__RequestVerificationToken", token), ("Hydrants", "2"))).Headers.Location!.OriginalString.Should().Contain("/Public/Unauthorized");
				saves.Should().Be(0);

				var response = await Post(false, ("__RequestVerificationToken", token), ("Hydrants", "2"),
					("Layers[0].LayerId", "county"), ("Layers[0].Choice", "2"), ("Layers[1].LayerId", "districts"), ("Layers[1].Choice", "1"),
					("Layers[2].LayerId", "another-departments"), ("Layers[2].Choice", "2"));
				response.StatusCode.Should().Be(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
				stored.HydrantsChoice.Should().Be(CallMapLayerChoices.Hide);
				stored.HiddenLayerIds.Should().Equal("county");
				stored.ShownLayerIds.Should().Equal("districts");

				html = await Page();
				html.Should().Contain("The layers on call maps were saved.");
				Selected(html, "callMapHydrants").Should().Be("Hide");
				Selected(html, "callMapLayer0").Should().Be("Hide");
				Selected(html, "callMapLayer1").Should().Be("Show");

				hydrantsOn = false;
				(await Page()).Should().NotContain("callMapHydrants");
				await Post(false, ("__RequestVerificationToken", token), ("Layers[0].LayerId", "county"), ("Layers[0].Choice", "0"));
				stored.HydrantsChoice.Should().Be(CallMapLayerChoices.Hide, "its row was not on the form");
				stored.HiddenLayerIds.Should().BeEmpty();
			}
			finally
			{
				await app.StopAsync();
				ClaimsAuthorizationHelper._httpContextAccessor = previous;
				settingsAccessorField.SetValue(null, previousSettingsAccessor);
				settingsServiceField.SetValue(null, previousSettingsService);
			}
		}
	}
}
