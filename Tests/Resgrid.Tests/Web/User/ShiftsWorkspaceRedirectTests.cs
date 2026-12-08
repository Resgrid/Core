using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Filters;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Shifts SM2 direct replace: the classic shift pages open their workspace pages while Shifts.Workspace is on, and the workspace
	/// pages that replace a classic page open it while the flag is off (ShiftsWorkspaceRoutes, ShiftsWorkspaceRedirectFilter).
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ShiftsWorkspaceRedirectTests
	{
		private const int DepartmentId = 7;

		private static Func<string, string> Query(params (string Name, string Value)[] values)
		{
			var map = values.ToDictionary(x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase);
			return name => map.TryGetValue(name, out var value) ? value : null;
		}

		// ---------------------------------------------------------------- the maps

		[TestCase("ViewShift", "shiftDayId", "ShiftWorkspace", "Day")]
		[TestCase("Signup", "shiftDayId", "ShiftWorkspace", "Day")]
		[TestCase("ShiftDaySignup", "shiftDayId", "ShiftWorkspace", "Day")]
		[TestCase("EditShiftDetails", "shiftId", "ShiftWorkspace", "Editor")]
		[TestCase("EditShiftDays", "shiftId", "ShiftWorkspace", "Editor")]
		[TestCase("EditShiftGroups", "shiftId", "ShiftWorkspace", "Editor")]
		public void a_classic_page_with_an_id_opens_its_workspace_page_with_the_id(string action, string idName, string controller, string target)
		{
			var route = ShiftsWorkspaceRoutes.ToWorkspace(action, Query((idName, "42")));

			route.Should().NotBeNull();
			route.Controller.Should().Be(controller);
			route.Action.Should().Be(target);
			route.Values.Should().ContainKey(idName).WhoseValue.Should().Be(42);

			// the query name is case-insensitive, as MVC binding is
			ShiftsWorkspaceRoutes.ToWorkspace(action.ToLowerInvariant(), Query((idName.ToUpperInvariant(), "42"))).Should().NotBeNull();
		}

		[TestCase("NewShift", "ShiftWorkspace", "Editor")]
		[TestCase("Approvals", "ShiftSchedule", "Approvals")]
		[TestCase("YourShifts", "ShiftSchedule", "MySchedule")]
		public void a_classic_page_without_an_id_opens_its_workspace_page(string action, string controller, string target)
		{
			var route = ShiftsWorkspaceRoutes.ToWorkspace(action, Query());

			route.Should().NotBeNull();
			route.Controller.Should().Be(controller);
			route.Action.Should().Be(target);
			route.Values.Should().BeEmpty();
		}

		[TestCase("ViewShift", "")]
		[TestCase("ViewShift", "0")]
		[TestCase("ViewShift", "-3")]
		[TestCase("ViewShift", "abc")]
		[TestCase("EditShiftDetails", "")]
		[TestCase("EditShiftDays", "x")]
		public void a_classic_page_without_a_usable_id_stays(string action, string id)
		{
			var idName = action == "ViewShift" ? "shiftDayId" : "shiftId";
			ShiftsWorkspaceRoutes.ToWorkspace(action, Query((idName, id))).Should().BeNull();
		}

		[TestCase("Index")]
		[TestCase("OnDuty")]
		[TestCase("ShiftStaffing")]
		[TestCase("ShiftCalendar")]
		[TestCase("RequestTrade")]
		[TestCase("ProcessTrade")]
		[TestCase("FinishTrade")]
		[TestCase("SignupSuccess")]
		[TestCase("DayPanels")]
		[TestCase("ShiftOptions")]
		[TestCase("")]
		[TestCase(null)]
		public void pages_without_a_replacement_stay(string action)
		{
			ShiftsWorkspaceRoutes.ToWorkspace(action, Query(("shiftDayId", "5"), ("shiftId", "5"))).Should().BeNull();
		}

		[Test]
		public void the_classic_action_list_matches_the_map()
		{
			foreach (var action in ShiftsWorkspaceRoutes.ClassicActions)
				ShiftsWorkspaceRoutes.ToWorkspace(action, Query(("shiftDayId", "1"), ("shiftId", "1"))).Should().NotBeNull(action);
		}

		[TestCase("ShiftWorkspace", "Day", "shiftDayId", "Shifts", "ViewShift")]
		[TestCase("ShiftWorkspace", "Editor", "shiftId", "Shifts", "EditShiftDetails")]
		public void with_the_flag_off_a_workspace_page_with_an_id_opens_the_classic_page(string controller, string action, string idName, string classicController, string classicAction)
		{
			var route = ShiftsWorkspaceRoutes.ToClassic(controller, action, Query((idName, "9")));

			route.Should().NotBeNull();
			route.Controller.Should().Be(classicController);
			route.Action.Should().Be(classicAction);
			route.Values.Should().ContainKey(idName).WhoseValue.Should().Be(9);
		}

		[TestCase("ShiftWorkspace", "Editor", "Shifts", "NewShift")]
		[TestCase("ShiftSchedule", "MySchedule", "Shifts", "YourShifts")]
		[TestCase("ShiftSchedule", "Approvals", "Shifts", "Approvals")]
		public void with_the_flag_off_a_workspace_page_without_an_id_opens_the_classic_page(string controller, string action, string classicController, string classicAction)
		{
			var route = ShiftsWorkspaceRoutes.ToClassic(controller, action, Query());

			route.Should().NotBeNull();
			route.Controller.Should().Be(classicController);
			route.Action.Should().Be(classicAction);
		}

		[TestCase("ShiftWorkspace", "Board")]
		[TestCase("ShiftWorkspace", "Crews")]
		[TestCase("ShiftWorkspace", "Settings")]
		[TestCase("ShiftWorkspace", "Day")]
		[TestCase("ShiftSchedule", "Calendar")]
		[TestCase("ShiftSchedule", "Signups")]
		[TestCase("ShiftSchedule", "MyHistory")]
		[TestCase("ShiftSchedule", "MyRemoved")]
		public void with_the_flag_off_the_other_workspace_pages_stay_404(string controller, string action)
		{
			// Day without its id has nothing to open either.
			ShiftsWorkspaceRoutes.ToClassic(controller, action, Query()).Should().BeNull();
		}

		[Test]
		public void the_two_maps_agree_so_a_flag_state_never_loops()
		{
			// Flag on: classic -> workspace, and the workspace page never redirects (it is not a classic action).
			// Flag off: workspace -> classic, and that classic page is one the flag-on map sends back to the same workspace page.
			foreach (var action in ShiftsWorkspaceRoutes.ClassicActions)
			{
				var query = Query(("shiftDayId", "3"), ("shiftId", "4"));
				var workspace = ShiftsWorkspaceRoutes.ToWorkspace(action, query);
				workspace.Controller.Should().NotBe("Shifts", "the filter is on the classic controller only");

				var back = ShiftsWorkspaceRoutes.ToClassic(workspace.Controller, workspace.Action,
					name => workspace.Values.TryGetValue(name, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null);
				back.Should().NotBeNull(action);
				back.Controller.Should().Be("Shifts");
				ShiftsWorkspaceRoutes.ClassicActions.Should().Contain(back.Action);

				var again = ShiftsWorkspaceRoutes.ToWorkspace(back.Action,
					name => back.Values.TryGetValue(name, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null);
				again.Controller.Should().Be(workspace.Controller, action);
				again.Action.Should().Be(workspace.Action, action);
			}
		}

		[Test]
		public void the_redirect_is_to_the_user_area()
		{
			var result = ShiftsWorkspaceRoutes.Redirect(ShiftsWorkspaceRoutes.ToWorkspace("ViewShift", Query(("shiftDayId", "12"))));

			result.ControllerName.Should().Be("ShiftWorkspace");
			result.ActionName.Should().Be("Day");
			result.RouteValues["area"].Should().Be("User");
			result.RouteValues["shiftDayId"].Should().Be(12);
		}

		// ---------------------------------------------------------------- the filter on ShiftsController

		private Mock<IFeatureToggleService> _flags;
		private Mock<IDepartmentSettingsService> _settings;

		[SetUp]
		public void SetUp()
		{
			_flags = new Mock<IFeatureToggleService>();
			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(x => x.GetDepartmentModuleSettingsAsync(DepartmentId, false)).ReturnsAsync(new DepartmentModuleSettings());
			FlagIs(true);
		}

		private void FlagIs(bool on) =>
			_flags.Setup(x => x.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, true, null)).ReturnsAsync(on);

		private async Task<(IActionResult Result, bool Continued)> Run(string method, string action, string query)
		{
			var claims = new List<Claim> { new Claim(ClaimTypes.PrimarySid, "me"), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString(CultureInfo.InvariantCulture)) };
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
			http.Request.Method = method;
			http.Request.QueryString = new QueryString(query);
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var routeData = new RouteData();
			routeData.Values["area"] = "User";
			routeData.Values["controller"] = "Shifts";
			routeData.Values["action"] = action;
			var actionContext = new ActionContext(http, routeData, new ActionDescriptor());
			var context = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object>(), null);

			var continued = false;
			await new ShiftsWorkspaceRedirectFilter(_flags.Object, _settings.Object).OnActionExecutionAsync(context, () =>
			{
				continued = true;
				return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), null));
			});

			return (context.Result, continued);
		}

		[Test]
		public async Task flag_on_a_classic_get_page_redirects_to_its_workspace_page()
		{
			var (result, continued) = await Run("GET", "ViewShift", "?shiftDayId=42");

			continued.Should().BeFalse();
			var redirect = result.Should().BeOfType<RedirectToActionResult>().Subject;
			redirect.ControllerName.Should().Be("ShiftWorkspace");
			redirect.ActionName.Should().Be("Day");
			redirect.RouteValues["shiftDayId"].Should().Be(42);

			(await Run("GET", "YourShifts", "")).Result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("MySchedule");
			(await Run("GET", "Approvals", "")).Result.Should().BeOfType<RedirectToActionResult>().Which.ControllerName.Should().Be("ShiftSchedule");
			(await Run("GET", "NewShift", "")).Result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Editor");
			(await Run("GET", "EditShiftDays", "?shiftId=5")).Result.Should().BeOfType<RedirectToActionResult>().Which.RouteValues["shiftId"].Should().Be(5);
		}

		[Test]
		public async Task flag_off_the_classic_page_runs()
		{
			FlagIs(false);

			var (result, continued) = await Run("GET", "ViewShift", "?shiftDayId=42");

			continued.Should().BeTrue();
			result.Should().BeNull();
		}

		[Test]
		public async Task a_flag_read_failure_keeps_the_classic_page()
		{
			_flags.Setup(x => x.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, true, null)).ThrowsAsync(new InvalidOperationException("flags down"));

			(await Run("GET", "YourShifts", "")).Continued.Should().BeTrue();
		}

		[Test]
		public async Task the_shifts_module_off_keeps_the_classic_page()
		{
			_settings.Setup(x => x.GetDepartmentModuleSettingsAsync(DepartmentId, false)).ReturnsAsync(new DepartmentModuleSettings { ShiftsDisabled = true });

			(await Run("GET", "ViewShift", "?shiftDayId=42")).Continued.Should().BeTrue();
		}

		[TestCase("POST", "ViewShift", "?shiftDayId=42")]
		[TestCase("POST", "EditShiftDetails", "?shiftId=3")]
		[TestCase("POST", "ShiftDaySignup", "?shiftDayId=42")]
		[TestCase("GET", "ShiftStaffing", "")]
		[TestCase("GET", "RequestTrade", "?shiftSignupId=3")]
		[TestCase("GET", "DayPanels", "?shiftDayId=42")]
		[TestCase("GET", "ViewShift", "")]
		public async Task posts_and_pages_without_a_replacement_run(string method, string action, string query)
		{
			var (result, continued) = await Run(method, action, query);

			continued.Should().BeTrue();
			result.Should().BeNull();
		}

		[Test]
		public void the_filter_is_on_the_classic_shifts_controller_and_not_on_the_workspace_pages()
		{
			typeof(ShiftsController).GetCustomAttributes<TypeFilterAttribute>(true).Select(x => x.ImplementationType)
				.Should().Contain(typeof(ShiftsWorkspaceRedirectFilter));
			typeof(ShiftWorkspaceController).GetCustomAttributes<TypeFilterAttribute>(true).Select(x => x.ImplementationType)
				.Should().NotContain(typeof(ShiftsWorkspaceRedirectFilter));
			typeof(ShiftScheduleController).GetCustomAttributes<TypeFilterAttribute>(true).Select(x => x.ImplementationType)
				.Should().NotContain(typeof(ShiftsWorkspaceRedirectFilter));
		}

		// ---------------------------------------------------------------- the pages

		private static string RepositoryRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return directory!.FullName;
		}

		private static string Read(params string[] parts) => System.IO.File.ReadAllText(Path.Combine(new[] { RepositoryRoot() }.Concat(parts).ToArray()));

		[Test]
		public void the_workspace_controllers_open_the_classic_page_while_the_flag_is_off()
		{
			var controllers = Path.Combine("Web", "Resgrid.Web", "Areas", "User", "Controllers");
			Read(controllers, "ShiftWorkspaceController.cs").Should().Contain("ShiftsWorkspaceRoutes.ToClassic(\"ShiftWorkspace\"");
			Read(controllers, "ShiftScheduleController.cs").Should().Contain("ShiftsWorkspaceRoutes.ToClassic(\"ShiftSchedule\"");
		}

		[Test]
		public void the_workspace_day_page_loads_the_classic_panels_and_does_not_link_back_to_the_classic_day()
		{
			var day = Read("Web", "Resgrid.Web", "Areas", "User", "Views", "ShiftWorkspace", "Day.cshtml");
			day.Should().Contain("\"DayPanels\", \"Shifts\"").And.Contain("resgrid.shifts.daypanels.js").And.Contain("_ShiftsMessage");
			day.Should().NotContain("asp-action=\"ViewShift\"", "ViewShift redirects to this page while the flag is on");

			var panels = Read("Web", "Resgrid.Web", "Areas", "User", "Views", "Shifts", "_DayPanels.cshtml");
			panels.Should().Contain("_ShiftDayYourStatus").And.Contain("_ShiftDayDispatchers").And.Contain("_ShiftDayTrades").And.Contain("PendingSignupsHeader");
			panels.Should().NotContain("<script", "innerHTML does not run scripts; the loader wires the fragment");

			var status = Read("Web", "Resgrid.Web", "Areas", "User", "Views", "Shifts", "_ShiftDayYourStatus.cshtml");
			status.Should().Contain("\"RequestTrade\"").And.Contain("DeleteShiftDaySignup").And.Contain("ShiftDaySignup");

			var viewShift = Read("Web", "Resgrid.Web", "Areas", "User", "Views", "Shifts", "ViewShift.cshtml");
			viewShift.Should().Contain("<partial name=\"_ShiftDayYourStatus\"").And.Contain("<partial name=\"_ShiftDayTrades\"");
		}

		[Test]
		public void the_editor_links_to_the_settings_it_does_not_hold_and_sends_the_past_days_choice()
		{
			Read("Web", "Resgrid.Web", "Areas", "User", "Views", "ShiftWorkspace", "Editor.cshtml").Should().Contain("asp-action=\"ShiftOptions\"");
			var options = Read("Web", "Resgrid.Web", "Areas", "User", "Views", "Shifts", "ShiftOptions.cshtml");
			options.Should().Contain("_ShiftDispatchSection").And.Contain("StaffingAutomationCovered").And.Contain("ShiftWorkspace/_Shell.cshtml");

			var editor = Read("Web", "Resgrid.Web", "Areas", "User", "Apps", "src", "components", "shifts", "board", "ShiftEditorElement.tsx");
			editor.Should().Contain("ApplyTimesToPastDays: applyToPast").And.NotContain("ApplyTimesToPastDays: false");
		}

		[TestCase("DispatcherDesk", "Breaks.cshtml")]
		[TestCase("ShiftAvailability", "Segments.cshtml")]
		[TestCase("ShiftCoverage", "Alerts.cshtml")]
		[TestCase("ShiftCoverage", "Index.cshtml")]
		[TestCase("Shifts", "OnDuty.cshtml")]
		[TestCase("Shifts", "SignupSuccess.cshtml")]
		[TestCase("Shifts", "RequestTrade.cshtml")]
		[TestCase("Shifts", "ProcessTrade.cshtml")]
		[TestCase("Shifts", "FinishTrade.cshtml")]
		public void pages_shown_in_both_flag_states_link_to_the_workspace_pages(string folder, string file)
		{
			var view = Read("Web", "Resgrid.Web", "Areas", "User", "Views", folder, file);
			view.Should().NotContain("asp-action=\"ViewShift\"").And.NotContain("asp-action=\"YourShifts\"");
		}
	}
}
