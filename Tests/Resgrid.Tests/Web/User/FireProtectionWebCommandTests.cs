using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Checklists;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Web.Services.Models.v4.FireProtection;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;
using ApiController = Resgrid.Web.Services.Controllers.v4.FireProtectionController;
using WebClaims = Resgrid.Web.Helpers.ClaimsAuthorizationHelper;
using WebController = Resgrid.Web.Areas.User.Controllers.FireProtectionController;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #595 round 4, Fire Protection web layer: the impairment export reads every page, a watch type save refuses fields that failed
	/// binding, a repair work order retry finishes linking the order its stable request id already created, v4 MyWatches reports the
	/// number of records it sends, and the views/navigation keep their round-4 rules.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class FireProtectionWebCommandTests
	{
		private const int DepartmentId = 77;
		private const string UserId = "fire-user";

		private IHttpContextAccessor _previousApi;
		private IHttpContextAccessor _previousWeb;
		private DefaultHttpContext _http;
		private Mock<IFireProtectionService> _fire;
		private Mock<IWorkOrdersService> _orders;
		private Mock<IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection>> _strings;

		[SetUp]
		public void SetUp()
		{
			_http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, UserId), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "Test"))
			};
			_previousApi = ApiClaims._httpContextAccessor;
			_previousWeb = WebClaims._httpContextAccessor;
			ApiClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };
			WebClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };
			_fire = new Mock<IFireProtectionService>();
			_orders = new Mock<IWorkOrdersService>();
			_strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection>>();
			_strings.Setup(s => s[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key == "RepairWorkOrderTitle" ? "Repair: {0}" : key));
		}

		[TearDown]
		public void TearDown()
		{
			ApiClaims._httpContextAccessor = _previousApi;
			WebClaims._httpContextAccessor = _previousWeb;
		}

		private WebController Web() =>
			new WebController(_fire.Object, null, null, null, null, null, null, Mock.Of<IProtectedGrantContext>(), _strings.Object, null, null, Mock.Of<IShiftRotationService>(), _orders.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = _http }
			};

		[Test]
		public async Task The_impairment_export_is_the_register_read_not_the_screens_offset_pages()
		{
			var rows = Enumerable.Range(0, 3).Select(i => new FireImpairmentSummary { Impairment = new FireImpairment { Id = "imp-" + i, Title = "Zone " + i } }).ToList();
			_fire.Setup(f => f.ImpairmentRegisterAsync(It.IsAny<FireProtectionActor>(), true)).ReturnsAsync(rows);
			var web = Web();
			web.ViewData[nameof(Resgrid.Web.Helpers.DepartmentTime)] = new Resgrid.Web.Helpers.DepartmentTime(new Resgrid.Model.Department { DepartmentId = DepartmentId, TimeZone = "UTC" });

			var result = await web.ExportImpairments(true);

			result.Should().BeOfType<FileContentResult>();
			_fire.Verify(f => f.ImpairmentRegisterAsync(It.Is<FireProtectionActor>(a => a.DepartmentId == DepartmentId && a.UserId == UserId), true), Times.Once);
			_fire.Verify(f => f.ImpairmentsAsync(It.IsAny<FireProtectionActor>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Never, "offset pages of a newest-first list repeat a row recorded during the export");
		}

		[Test]
		public async Task A_watch_type_save_with_a_field_that_failed_binding_is_refused_and_a_well_formed_one_is_saved()
		{
			var refused = Web();
			refused.ModelState.AddModelError("Input.SupervisorRoleId", "The value 'abc' is not valid.");
			Func<Task> save = () => refused.SaveWatchType(new FireWatchTypeInput { Name = "Hot work", SupervisorRoleId = null });

			(await save.Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(400);
			_fire.Verify(f => f.SaveWatchTypeAsync(It.IsAny<FireProtectionActor>(), It.IsAny<FireWatchTypeInput>()), Times.Never);

			// A blank optional role binds as null without an error, so clearing the role on purpose still saves.
			await Web().SaveWatchType(new FireWatchTypeInput { Name = "Hot work", SupervisorRoleId = null });
			_fire.Verify(f => f.SaveWatchTypeAsync(It.Is<FireProtectionActor>(a => a.DepartmentId == DepartmentId && a.UserId == UserId), It.Is<FireWatchTypeInput>(i => i.SupervisorRoleId == null)), Times.Once);
		}

		private string Impairment(string title)
		{
			var id = Guid.NewGuid().ToString("D");
			_fire.Setup(f => f.ImpairmentAsync(It.IsAny<FireProtectionActor>(), id))
				.ReturnsAsync(new FireImpairmentView { Impairment = new FireImpairment { Id = id, DepartmentId = DepartmentId, Title = title }, CanManage = true });
			return id;
		}

		[Test]
		public async Task A_repair_retry_links_the_order_its_request_id_already_created_without_rebuilding_the_request()
		{
			// The first try created the order, then the link failed; the impairment was renamed before the retry.
			var id = Impairment("Riser 2 (renamed)");
			var requestId = WebController.RepairRequestId(DepartmentId, id);
			_orders.Setup(o => o.OrderIdForRequestAsync(It.Is<ChecklistActor>(a => a.DepartmentId == DepartmentId && a.UserId == UserId), requestId)).ReturnsAsync("order-1");

			var result = await Web().RepairWorkOrder(id);

			_orders.Verify(o => o.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>()), Times.Never);
			_fire.Verify(f => f.LinkWorkOrderAsync(It.IsAny<FireProtectionActor>(), id, "order-1"), Times.Once);
			((RedirectToActionResult)result).RouteValues["id"].Should().Be("order-1");
		}

		[Test]
		public async Task A_first_repair_request_creates_the_order_under_the_impairment_s_request_id_and_links_it()
		{
			var id = Impairment("Riser 2");
			var requestId = WebController.RepairRequestId(DepartmentId, id);
			_orders.Setup(o => o.OrderIdForRequestAsync(It.IsAny<ChecklistActor>(), requestId)).ReturnsAsync((string)null);
			_orders.Setup(o => o.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>())).ReturnsAsync(new WorkOrderDetail { Order = new WorkOrderSummary { Id = "order-2" } });

			var result = await Web().RepairWorkOrder(id);

			_orders.Verify(o => o.CreateAsync(It.IsAny<ChecklistActor>(), It.Is<WorkOrderInput>(i => i.RequestId == requestId && i.Content.Title == "Repair: Riser 2")), Times.Once);
			_fire.Verify(f => f.LinkWorkOrderAsync(It.IsAny<FireProtectionActor>(), id, "order-2"), Times.Once);
			((RedirectToActionResult)result).RouteValues["id"].Should().Be("order-2");
		}

		[Test]
		public async Task V4_my_watches_reports_the_number_of_records_it_sends()
		{
			_fire.Setup(f => f.MyWatchesAsync(It.IsAny<FireProtectionActor>())).ReturnsAsync(new List<FireWatchSummary> { new FireWatchSummary(), new FireWatchSummary(), new FireWatchSummary() });
			var api = new ApiController(_fire.Object, _strings.Object) { ControllerContext = new ControllerContext { HttpContext = _http } };

			var result = await api.MyWatches();

			var body = (FireProtectionApiResult<List<FireWatchSummary>>)((OkObjectResult)result.Result).Value;
			body.Data.Should().HaveCount(3);
			body.PageSize.Should().Be(3);
		}

		private static string Source(params string[] path)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			if (directory == null) throw new InvalidOperationException("Repository root not found.");
			return File.ReadAllText(Path.Combine(new[] { directory.FullName }.Concat(path).ToArray()));
		}

		[Test]
		public void The_views_keep_the_round_4_rules()
		{
			var views = new[] { "Web", "Resgrid.Web", "Areas", "User", "Views" };
			var edit = Source(views.Concat(new[] { "FireProtection", "EditImpairment.cshtml" }).ToArray());
			// A stored 15-minute threshold renders 0.25 h; the input must accept it (the service takes whole minutes up to 24 h).
			edit.Should().Contain("asp-for=\"Input.ThresholdHours\" type=\"number\" step=\"0.01\" min=\"0.01\" max=\"24\"");
			// Every system row offers the blank type, so a saved row can be cleared.
			edit.Should().NotContain("@if (system == null) { <option value=\"0\"></option> }");
			edit.Should().Contain("<option value=\"0\"></option>");

			var watch = Source(views.Concat(new[] { "FireProtection", "Watch.cshtml" }).ToArray());
			watch.Should().Contain("@if (state == FireWatchState.Active && active.Count == 0) { <p><span class=\"label label-warning\">@localizer[\"NoWatcher\"]");
		}

		[Test]
		public void The_views_keep_the_round_5_rules()
		{
			var views = new[] { "Web", "Resgrid.Web", "Areas", "User", "Views", "FireProtection" };
			// The save replaces the systems, so each saved row posts its map location back.
			Source(views.Concat(new[] { "EditImpairment.cshtml" }).ToArray()).Should().Contain("<input type=\"hidden\" name=\"Input.Systems[@i].PoiId\" value=\"@system.PoiId\" />");
			// A request with no reply may have added the template: the button is not offered again (a second click would add a second one).
			var index = Source(views.Concat(new[] { "Index.cshtml" }).ToArray());
			index.Should().Contain(".catch(function () { button.textContent = button.getAttribute('data-unknown'); });");
			index.Should().Contain("data-unknown=\"@localizer[\"IndustrialTemplateUnknown\"]\"");
		}

		[Test]
		public async Task Creating_a_checkpoint_needs_only_the_access_gate_not_a_board_read()
		{
			// A failure loading board data (an unrelated watch lookup) must not stop a label being created.
			_fire.Setup(f => f.BoardAsync(It.IsAny<FireProtectionActor>())).ThrowsAsync(new InvalidOperationException("board read failed"));
			var labels = new Mock<IReadinessLabelService>();
			var web = new WebController(_fire.Object, labels.Object, null, null, null, null, null, Mock.Of<IProtectedGrantContext>(), _strings.Object, null, null, Mock.Of<IShiftRotationService>(), _orders.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = _http }
			};

			await web.CreateCheckpoint("Boiler door");

			_fire.Verify(f => f.RequireAccessAsync(It.Is<FireProtectionActor>(a => a.DepartmentId == DepartmentId && a.UserId == UserId)), Times.Once);
			_fire.Verify(f => f.BoardAsync(It.IsAny<FireProtectionActor>()), Times.Never);
			labels.Verify(l => l.CreateAsync(DepartmentId, UserId, Resgrid.Model.Readiness.ReadinessLabelTarget.FireWatchCheckpoint, null, "Boiler door"), Times.Once);
		}

		[Test]
		public void A_pasted_label_url_stays_one_code_even_when_its_query_holds_commas()
		{
			var query = string.Join(",", Enumerable.Range(1, 60).Select(i => "v" + i));
			WebController.SplitLabelCodes("https://app.example.org/r/ABCDE12345?utm=" + query).Should().Equal("https://app.example.org/r/ABCDE12345");
			WebController.SplitLabelCodes("https://app.example.org/r/ABCDE12345?x=1,https://app.example.org/r/FGHJK67890#a,b")
				.Should().Equal("https://app.example.org/r/ABCDE12345", "https://app.example.org/r/FGHJK67890");
			WebController.SplitLabelCodes("ABCDE 12345").Should().Equal("ABCDE 12345");
			WebController.SplitLabelCodes("ABCDE12345 FGHJK67890, KMNPQ23456").Should().Equal("ABCDE12345", "FGHJK67890", "KMNPQ23456");
		}

		[Test]
		public void A_refused_page_carries_its_status_on_the_response()
		{
			var controller = Source("Web", "Resgrid.Web", "Areas", "User", "Controllers", "FireProtectionController.cs");
			controller.Should().Contain("unavailable.StatusCode = code.Item1;");
			controller.Should().Contain("HasMore = Resgrid.Services.FireProtectionService.HasNextPage(rows.Count, page)");
		}
	}
}
