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
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Announcements;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Announcements;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Renders the announcement views with fixed models (no services).</summary>
	[Area("User")]
	public class AnnouncementsRenderingController : Controller
	{
		private static AnnouncementRow Row(DepartmentAnnouncementStates state) => new AnnouncementRow
		{
			State = state, Audience = "Group: North & South", ClosedCount = 4,
			Announcement = new DepartmentAnnouncement
			{
				DepartmentAnnouncementId = 41, Title = "Radio <b>change</b>", Body = "Line one\n<script>x</script>", Revision = 2, StartsOn = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc),
				CreatedOn = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc)
			}
		};

		private IActionResult Show(string view, object model)
		{
			ViewData[nameof(DepartmentTime)] = new DepartmentTime(new Department { DepartmentId = 77, TimeZone = "UTC" });
			return PartialView("/Areas/User/Views/Announcements/" + view + ".cshtml", model);
		}

		public IActionResult Index() => Show("Index", new AnnouncementsIndexView { Rows = { Row(DepartmentAnnouncementStates.Active), Row(DepartmentAnnouncementStates.Withdrawn) }, Message = "Saved <i>" });

		public IActionResult Empty() => Show("Index", new AnnouncementsIndexView());

		public IActionResult Details() => Show("Details", new AnnouncementDetailsView
		{
			Row = Row(DepartmentAnnouncementStates.Active), PublishedBy = "Mia <Chief>",
			Receipts = new DepartmentAnnouncementReceipts
			{
				Acknowledged = { new DepartmentAnnouncementReceipt { Name = "Abe <Able>", AcknowledgedOn = new DateTime(2026, 7, 4, 16, 0, 0, DateTimeKind.Utc) } },
				Waiting = { new DepartmentAnnouncementReceipt { Name = "Zoe Zed" } }
			}
		});

		public IActionResult Edit() => Show("Edit", new AnnouncementEditorView
		{
			Input = new AnnouncementEditorInput { Id = 41, Title = "Radio \"change\"", Body = "<b>", StartsLocal = "2026-07-04T15:00", AudienceEveryone = false, AudienceGroups = { 12 } },
			Lists = new AnnouncementAudienceLists { Groups = { [12] = "North <1>", [13] = "South" } }, PushedOn = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc), Error = "Enter a title."
		});

		public IActionResult New() => Show("Edit", new AnnouncementEditorView());
	}

	/// <summary>The announcement pages: publishers only, department time in and out, a refused form coming back as typed, and encoded output.</summary>
	[TestFixture, NonParallelizable]
	public class AnnouncementsWebTests
	{
		private const int DepartmentId = 77;

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private static (AnnouncementsController Controller, Mock<IDepartmentAnnouncementsService> Service) Build(bool publisher)
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, "user"), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test"))
			};
			http.Connection.RemoteIpAddress = IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			var service = new Mock<IDepartmentAnnouncementsService>();
			service.Setup(s => s.CanPublishAsync(DepartmentId, "user")).ReturnsAsync(publisher);
			service.Setup(s => s.GetAllAsync(DepartmentId, "user", It.IsAny<CancellationToken>())).ReturnsAsync(publisher ? new List<DepartmentAnnouncement>() : null);
			service.Setup(s => s.GetAckCountsAsync(DepartmentId, "user", It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<int, int>());
			service.Setup(s => s.WithdrawAsync(DepartmentId, It.IsAny<int>(), It.IsAny<DepartmentAnnouncementActor>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(DepartmentAnnouncementResult.Fail(publisher ? DepartmentAnnouncementErrors.Closed : DepartmentAnnouncementErrors.NotAllowed));
			var text = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Announcements.Announcements>>();
			text.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 12, Name = "North" } });
			var controller = new AnnouncementsController(service.Object, Mock.Of<IDepartmentsService>(), groups.Object, Mock.Of<IPersonnelRolesService>(), Mock.Of<IShiftsService>(),
				Mock.Of<IUnitsService>(), Mock.Of<ICertificationService>(), text.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>()),
				ViewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary())
				{
					[nameof(DepartmentTime)] = new DepartmentTime(new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" })
				}
			};
			return (controller, service);
		}

		[Test]
		public async Task Only_publishers_reach_the_pages()
		{
			var (controller, _) = Build(publisher: false);

			(await controller.Index()).Should().BeOfType<ForbidResult>();
			(await controller.Details(41)).Should().BeOfType<ForbidResult>();
			(await controller.Edit((int?)null)).Should().BeOfType<ForbidResult>();
			(await controller.Edit(new AnnouncementEditorInput())).Should().BeOfType<ForbidResult>();
			(await controller.Withdraw(41)).Should().BeOfType<ForbidResult>();
		}

		[Test]
		public async Task Times_are_entered_in_department_time_and_everyone_wins_over_a_forgotten_pick()
		{
			var (controller, service) = Build(publisher: true);
			DepartmentAnnouncementInput sent = null;
			service.Setup(s => s.SaveAsync(DepartmentId, It.IsAny<DepartmentAnnouncementInput>(), It.IsAny<DepartmentAnnouncementActor>(), It.IsAny<CancellationToken>()))
				.Callback((int _, DepartmentAnnouncementInput i, DepartmentAnnouncementActor __, CancellationToken ___) => sent = i)
				.ReturnsAsync(DepartmentAnnouncementResult.Ok(new DepartmentAnnouncement { DepartmentAnnouncementId = 41 }));

			var result = await controller.Edit(new AnnouncementEditorInput { Title = "T", Body = "B", StartsLocal = "2026-07-04T08:00", AudienceEveryone = true, AudienceGroups = { 12 }, ShowAgain = true });

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Details");
			sent.StartsOn.Should().Be(new DateTime(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc));
			sent.EndsOn.Should().BeNull();
			sent.ShowAgain.Should().BeFalse("nobody has closed a new one");
			sent.Audience.Should().ContainSingle().Which.Kind.Should().Be((int)ContentAudienceKinds.Everyone);

			await controller.Edit(new AnnouncementEditorInput { Id = 41, AudienceEveryone = false, AudienceGroups = { 12 }, AudienceShifts = { 3 }, ShowAgain = true });
			sent.Audience.Select(r => (r.Kind, r.RefId)).Should().Equal((1, "12"), (5, "3"));
			sent.ShowAgain.Should().BeTrue();
		}

		[Test]
		public async Task A_refused_form_comes_back_as_typed()
		{
			var (controller, service) = Build(publisher: true);
			service.Setup(s => s.SaveAsync(DepartmentId, It.IsAny<DepartmentAnnouncementInput>(), It.IsAny<DepartmentAnnouncementActor>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.TitleRequired));
			var input = new AnnouncementEditorInput { Body = "kept" };

			var model = (await controller.Edit(input)).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<AnnouncementEditorView>().Which;
			model.Input.Should().BeSameAs(input);
			model.Error.Should().Be("Error.TitleRequired");
			model.Lists.Groups.Should().ContainKey(12);

			input.EndsLocal = "tomorrow-ish";
			((AnnouncementEditorView)((ViewResult)await controller.Edit(input)).Model).Error.Should().Be("Error.Time", "an unreadable end must not become no end");
			service.Verify(s => s.SaveAsync(DepartmentId, It.IsAny<DepartmentAnnouncementInput>(), It.IsAny<DepartmentAnnouncementActor>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Withdrawing_one_that_already_ended_says_so()
		{
			var (controller, _) = Build(publisher: true);

			(await controller.Withdraw(41)).Should().BeOfType<RedirectToActionResult>();

			controller.TempData["AnnouncementsError"].Should().Be("Error.Closed");
		}

		[Test]
		public void Every_refusal_and_state_has_its_text()
		{
			var strings = new System.Resources.ResourceManager("Resgrid.Localization.Areas.User.Announcements.Announcements", typeof(Resgrid.Localization.Areas.User.Announcements.Announcements).Assembly);
			var keys = Enum.GetValues<DepartmentAnnouncementErrors>()
				.Where(e => e is not (DepartmentAnnouncementErrors.None or DepartmentAnnouncementErrors.NotFound or DepartmentAnnouncementErrors.NotAllowed)).Select(e => "Error." + e)
				.Concat(Enum.GetNames<DepartmentAnnouncementStates>().Select(s => "State." + s)).Append("Error.Time");

			keys.Where(k => string.IsNullOrEmpty(strings.GetString(k, System.Globalization.CultureInfo.InvariantCulture))).Should().BeEmpty();
		}

		[Test]
		public async Task The_views_render_encoded()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln"))) root = root.Parent;
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.Combine(root!.FullName, "Web", "Resgrid.Web"), EnvironmentName = "Testing" });
			builder.Logging.ClearProviders(); builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor(); builder.Services.AddLocalization(); builder.Services.AddAdminAssistFieldHelpStubs();
			builder.Services.AddWebOptimizerForTests();
			builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
			builder.Services.AddControllersWithViews().AddApplicationPart(typeof(AnnouncementsController).Assembly).AddApplicationPart(typeof(AnnouncementsRenderingController).Assembly);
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
				async Task<string> Page(string action)
				{
					var response = await client.GetAsync("/User/AnnouncementsRendering/" + action);
					var html = await response.Content.ReadAsStringAsync();
					response.StatusCode.Should().Be(HttpStatusCode.OK, html);
					return html;
				}

				var index = await Page("Index");
				index.Should().Contain("Radio &lt;b&gt;change&lt;/b&gt;").And.NotContain("<b>change</b>").And.Contain("Showing").And.Contain("Group: North &amp; South").And.Contain("Saved &lt;i&gt;");
				System.Text.RegularExpressions.Regex.Matches(index, "class=\"announcement-withdraw\"").Count.Should().Be(1, "only an open one can be withdrawn");
				(await Page("Empty")).Should().Contain("No announcements yet");

				var details = await Page("Details");
				details.Should().Contain("&lt;script&gt;x&lt;/script&gt;").And.NotContain("<script>x").And.Contain("Abe &lt;Able&gt;").And.Contain("Zoe Zed").And.Contain("Closed (1)").And.Contain("Not closed yet (1)");

				var edit = await Page("Edit");
				edit.Should().Contain("<option value=\"12\" selected=\"selected\">North &lt;1&gt;</option>").And.Contain("<option value=\"13\">South</option>")
					.And.Contain("Send another push notification").And.Contain("name=\"ShowAgain\"").And.Contain("Enter a title.").And.Contain("2026-07-04T15:00");
				var blank = await Page("New");
				blank.Should().NotContain("name=\"ShowAgain\"").And.Contain("Publish").And.MatchRegex("value=\"true\" class=\"announcement-audience-mode\" checked");
			}
			finally
			{
				ClaimsAuthorizationHelper._httpContextAccessor = previous;
				await app.StopAsync();
			}
		}
	}
}
