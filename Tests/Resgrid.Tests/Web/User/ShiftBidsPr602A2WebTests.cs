using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.ShiftBids;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #602 review fixes (fork A2) to the bids pages: a round's opening and deadline are converted from the department's time once; the new
	/// round form needs Manage bids and seniority before it lists anything; a refused draft comes back with what was entered; the live board's
	/// poll gets the refusal's status (no flash, no redirect); a relief draft keeps its groups and places while its rule is unchanged; and the
	/// board and form scripts hold a reload over an unsent pick and disable inactive sections.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ShiftBidsPr602A2WebTests
	{
		private const int DepartmentId = 41;
		private const string Me = "me-1";
		private const string RoundId = "7c1d9a7e-2b4f-4f0e-9d55-0a1b2c3d4e5f";

		private Dictionary<Type, Mock> _mocks;
		private DefaultHttpContext _http;
		private ShiftBidModuleAccess _access;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			_access = new ShiftBidModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HoldsManagePermission = true };
			M<IStringLocalizer<Resgrid.Localization.Areas.User.ShiftBids.ShiftBids>>().Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			M<IWorkforceProAccessService>().Setup(x => x.GetAccessAsync(DepartmentId)).ReturnsAsync(new WorkforceProAccess
			{
				DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.Active, SeatHolderUserIds = new HashSet<string> { Me }
			});
			M<IShiftBidService>().Setup(x => x.GetAccessAsync(It.IsAny<ShiftBidActor>())).ReturnsAsync(() => _access);
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
			{
				mock = new Mock<T>();
				_mocks[typeof(T)] = mock;
			}
			return (Mock<T>)mock;
		}

		private ShiftBidsController Build(string method = "GET", string timeZone = "UTC", Dictionary<string, StringValues> form = null)
		{
			var constructor = typeof(ShiftBidsController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}
				return mock.Object;
			}).ToArray();

			var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Me), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test");
			_http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			_http.Request.Method = method;
			_http.Request.Host = new HostString("resgrid.test");
			_http.Request.Headers["User-Agent"] = "browser-test";
			if (form != null)
			{
				_http.Request.ContentType = "application/x-www-form-urlencoded";
				_http.Request.Form = new FormCollection(form);
			}
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			var controller = (ShiftBidsController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = _http };
			controller.TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>());
			controller.ViewData["DepartmentTime"] = new DepartmentTime(new Department { DepartmentId = DepartmentId, TimeZone = timeZone });
			return controller;
		}

		private async Task<IActionResult> Run(ShiftBidsController controller, string action, Func<Task<IActionResult>> body)
		{
			var routeData = new RouteData();
			routeData.Values["action"] = action;
			var context = new ActionExecutingContext(new ActionContext(_http, routeData, new ActionDescriptor()), new List<IFilterMetadata>(), new Dictionary<string, object>(), controller);
			ActionExecutedContext executed = null;
			await controller.OnActionExecutionAsync(context, async () =>
			{
				executed = new ActionExecutedContext(context, new List<IFilterMetadata>(), controller);
				try { executed.Result = await body(); }
				catch (Exception ex) { executed.Exception = ex; }
				return executed;
			});
			if (executed == null) return context.Result;
			if (executed.Exception != null && !executed.ExceptionHandled) throw executed.Exception;
			return executed.Result;
		}

		private static string ViewSource(string name)
		{
			var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (dir != null && !System.IO.File.Exists(Path.Combine(dir.FullName, "Resgrid.sln")))
				dir = dir.Parent;
			dir.Should().NotBeNull("the tests run inside the repository");
			return System.IO.File.ReadAllText(Path.Combine(dir.FullName, "Web", "Resgrid.Web", "Areas", "User", "Views", "ShiftBids", name));
		}

		// ---------------------------------------------------------------- CR195: one conversion

		[TestCase("Pacific Standard Time", "2026-12-09T09:00", 2026, 12, 9, 17)]
		[TestCase("UTC", "2026-12-09T09:00", 2026, 12, 9, 9)]
		[TestCase("Eastern Standard Time", "2026-07-01T20:30", 2026, 7, 2, 0)]
		public async Task Opening_and_deadline_are_converted_from_the_department_time_once(string zone, string local, int year, int month, int day, int hour)
		{
			BidRoundInput captured = null;
			M<IShiftBidService>().Setup(x => x.SaveRoundAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidRoundInput>()))
				.Callback((ShiftBidActor _, BidRoundInput input) => captured = input)
				.ReturnsAsync(new WorkforceBidRound { Id = RoundId, DepartmentId = DepartmentId });
			var controller = Build("POST", zone);

			await Run(controller, "Edit", () => controller.Edit(new BidRoundForm { Name = "Summer", OpensOn = local, ClosesOn = local }));

			var minute = local.EndsWith(":30", StringComparison.Ordinal) ? 30 : 0;
			var expected = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc);
			captured.OpensOn.Should().Be(expected);
			captured.ClosesOn.Should().Be(expected);
			captured.OpensOn.Value.Kind.Should().Be(DateTimeKind.Utc);
		}

		// ---------------------------------------------------------------- CR095: the new-round form is for managers

		[Test]
		public async Task The_new_round_form_needs_the_manage_permission_before_listing_choices()
		{
			_access.HoldsManagePermission = false;
			var controller = Build();

			var result = await Run(controller, "Edit", () => controller.Edit((string)null));

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			controller.TempData[ShiftBidsController.ErrorKey].Should().Be("ErrorPermissionRequired");
			M<IPersonnelRolesService>().Verify(x => x.GetRolesForDepartmentAsync(It.IsAny<int>()), Times.Never);
			M<IDepartmentGroupsService>().Verify(x => x.GetAllGroupsForDepartmentAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task A_manager_gets_the_new_round_form()
		{
			var controller = Build();

			var result = await Run(controller, "Edit", () => controller.Edit((string)null));

			result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ShiftBidEditPageView>().Which.IsDraft.Should().BeTrue();
		}

		// ---------------------------------------------------------------- CR096: a refused draft keeps its input

		[Test]
		public async Task A_refused_draft_comes_back_with_what_was_entered_and_the_message()
		{
			M<IShiftBidService>().Setup(x => x.SaveRoundAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidRoundInput>()))
				.ThrowsAsync(new ShiftBidException(400, ShiftBidCodes.InvalidInput));
			var controller = Build("POST", form: new Dictionary<string, StringValues> { ["cap.s:3:0"] = "4" });
			var form = new BidRoundForm
			{
				Name = "Fall shifts", Kind = ShiftBidRoundKinds.ShiftAssignment, OpensOn = "2026-12-10T09:00", ClosesOn = "2026-12-09T09:00", TurnMinutes = 90,
				OptionKeys = new List<string> { "s:3:0" }
			};

			var result = await Run(controller, "Edit", () => controller.Edit(form));

			var view = result.Should().BeOfType<ViewResult>().Subject;
			view.ViewName.Should().Be("Edit");
			var page = view.Model.Should().BeOfType<ShiftBidEditPageView>().Subject;
			page.Form.Name.Should().Be("Fall shifts");
			page.Form.OpensOn.Should().Be("2026-12-10T09:00");
			page.Form.ClosesOn.Should().Be("2026-12-09T09:00");
			page.Form.TurnMinutes.Should().Be(90);
			page.Form.OptionKeys.Should().Equal("s:3:0");
			page.IsDraft.Should().BeTrue();
			controller.ViewData["cap.s:3:0"].Should().Be(4, "the places entered beside a choice are kept too");
			((ShiftBidShellView)controller.ViewData[ShiftBidsController.ShellKey]).Error.Should().Be("ErrorInvalidInput");
			controller.TempData.ContainsKey(ShiftBidsController.ErrorKey).Should().BeFalse("the message is on the form, not flashed for a redirect");
		}

		[Test]
		public async Task A_conflict_still_redirects_with_the_flashed_message()
		{
			M<IShiftBidService>().Setup(x => x.SaveRoundAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidRoundInput>()))
				.ThrowsAsync(new ShiftBidException(409, ShiftBidCodes.Conflict));
			var controller = Build("POST");

			var result = await Run(controller, "Edit", () => controller.Edit(new BidRoundForm { RoundId = RoundId, Name = "x" }));

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			controller.TempData[ShiftBidsController.ErrorKey].Should().Be("ErrorConflict");
		}

		// ---------------------------------------------------------------- CR097: the poll's refusals

		[TestCase(403, ShiftBidCodes.PermissionRequired)]
		[TestCase(404, ShiftBidCodes.NotFound)]
		[TestCase(402, ShiftBidCodes.WorkforceProRequired)]
		public async Task A_refused_poll_is_its_status_code_without_a_flash(int status, string code)
		{
			M<IShiftBidService>().Setup(x => x.GetRoundAsync(It.IsAny<ShiftBidActor>(), RoundId)).ThrowsAsync(new ShiftBidException(status, code));
			var controller = Build();

			var result = await Run(controller, "RoundState", () => controller.RoundState(RoundId));

			result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(status);
			controller.TempData.ContainsKey(ShiftBidsController.ErrorKey).Should().BeFalse();
		}

		// ---------------------------------------------------------------- CR003: relief options survive an edit

		[Test]
		public async Task An_existing_relief_draft_shows_its_groups_and_places_keyed_by_its_rule()
		{
			M<IShiftBidService>().Setup(x => x.GetRoundAsync(It.IsAny<ShiftBidActor>(), RoundId)).ReturnsAsync(new BidRoundView
			{
				Round = new WorkforceBidRound
				{
					Id = RoundId, DepartmentId = DepartmentId, Name = "Relief", Kind = (int)ShiftBidRoundKinds.ReliefDay, Status = (int)ShiftBidRoundStatuses.Draft, ReliefRuleId = 5
				},
				Options = new List<BidOptionView> { new BidOptionView { OptionId = "o1", ShiftId = 3, ReliefGroup = 2, Capacity = 1 } }
			});
			var controller = Build();

			var result = await Run(controller, "Edit", () => controller.Edit(RoundId));

			var page = (ShiftBidEditPageView)result.Should().BeOfType<ViewResult>().Subject.Model;
			page.Form.ReliefRuleId.Should().Be(5);
			page.Form.OptionKeys.Should().Equal("r:5:2");
			controller.ViewData["cap.r:5:2"].Should().Be(1);
		}

		[Test]
		public async Task A_relief_draft_saved_with_the_same_rule_sends_its_groups_and_places()
		{
			BidRoundInput captured = null;
			M<IShiftBidService>().Setup(x => x.SaveRoundAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidRoundInput>()))
				.Callback((ShiftBidActor _, BidRoundInput input) => captured = input)
				.ReturnsAsync(new WorkforceBidRound { Id = RoundId, DepartmentId = DepartmentId });
			var controller = Build("POST", form: new Dictionary<string, StringValues> { ["cap.r:5:2"] = "1" });

			await Run(controller, "Edit", () => controller.Edit(new BidRoundForm
			{
				RoundId = RoundId, Name = "Relief renamed", Kind = ShiftBidRoundKinds.ReliefDay, ReliefRuleId = 5, OptionKeys = new List<string> { "r:5:2" }
			}));

			captured.Options.Should().ContainSingle();
			captured.Options[0].ReliefGroup.Should().Be(2);
			captured.Options[0].Capacity.Should().Be(1);
			captured.Options[0].ShiftId.Should().BeNull();
		}

		[Test]
		public async Task A_relief_draft_moved_to_another_rule_offers_all_of_its_groups()
		{
			BidRoundInput captured = null;
			M<IShiftBidService>().Setup(x => x.SaveRoundAsync(It.IsAny<ShiftBidActor>(), It.IsAny<BidRoundInput>()))
				.Callback((ShiftBidActor _, BidRoundInput input) => captured = input)
				.ReturnsAsync(new WorkforceBidRound { Id = RoundId, DepartmentId = DepartmentId });
			var controller = Build("POST", form: new Dictionary<string, StringValues> { ["cap.r:5:2"] = "1" });

			await Run(controller, "Edit", () => controller.Edit(new BidRoundForm
			{
				RoundId = RoundId, Name = "Relief", Kind = ShiftBidRoundKinds.ReliefDay, ReliefRuleId = 6, OptionKeys = new List<string> { "r:5:2" }
			}));

			captured.Options.Should().BeEmpty("the kept groups belong to rule 5; an empty list offers every group of rule 6");
		}

		// ---------------------------------------------------------------- CR099 / CR100: the page scripts

		[Test]
		public void The_board_holds_its_reload_over_an_unsent_pick_and_stops_on_a_refusal()
		{
			var source = ViewSource("Round.cshtml");

			source.Should().Contain("id=\"shift-bid-round-notice\"");
			source.Should().Contain("if (pending()) { show(notice.getAttribute('data-changed'), true); return; }");
			source.Should().Contain("if (!r.ok || r.redirected) {");
			source.Should().Contain("clearInterval(timer);");
		}

		[Test]
		public void The_round_form_disables_controls_in_inactive_sections()
		{
			var source = ViewSource("Edit.cshtml");

			source.Should().Contain("control.disabled = !on;");
			source.Should().Contain("if ((el.hasAttribute('data-kind') || el.hasAttribute('data-relief-rule')) && !active(el)) { on = false; break; }");
			source.Should().Contain("data-relief-rule=\"@rule.Key\"");
		}
	}
}
