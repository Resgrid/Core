using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Tasks;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Workforce Pro SM10a Tasks on the web (shifts plan §11.3, §11.4): the pages 404 unless Workforce.Pro and Workforce.Tasks are offered,
	/// the board needs Manage tasks + a seat of the acting member + a licence, refusals of the service become a page or a flashed message,
	/// every POST is antiforgery-protected, and the forms reach the service with the shapes it expects.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public partial class TasksControllerTests
	{
		private const int DepartmentId = 31;
		private const string Me = "me-1";

		private Dictionary<Type, Mock> _mocks;
		private DepartmentTaskModuleAccess _access;
		private WorkforceProAccess _workforcePro;
		private DefaultHttpContext _http;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true };
			_workforcePro = new WorkforceProAccess { DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.Active };

			M<IStringLocalizer<Resgrid.Localization.Areas.User.Tasks.Tasks>>().Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			M<IWorkforceProAccessService>().Setup(x => x.GetAccessAsync(DepartmentId)).ReturnsAsync(() => _workforcePro);
			M<IDepartmentTasksService>().Setup(x => x.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(() => _access);
			M<IDepartmentTasksService>().Setup(x => x.GetCategoriesAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<bool>())).ReturnsAsync(new List<DepartmentTaskCategory>());
			M<IDepartmentTasksService>().Setup(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskQuery>())).ReturnsAsync(new DepartmentTaskPage());
			M<IDepartmentTasksService>().Setup(x => x.GetBoardCountsAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(new DepartmentTaskBoardCounts { Open = 4, Overdue = 1 });
			M<IDepartmentsService>().Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>());
			M<IDepartmentsService>().Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>());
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

		private TasksController Build(string method = "GET")
		{
			var constructor = typeof(TasksController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}

				return mock.Object;
			}).ToArray();

			var identity = new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.PrimarySid, Me),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			}, "test");
			_http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			_http.Request.Method = method;
			_http.Request.Host = new HostString("resgrid.test");
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			var controller = (TasksController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = _http };
			controller.TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>());
			controller.ViewData["DepartmentTime"] = new DepartmentTime(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			return controller;
		}

		private ActionExecutingContext Executing(Controller controller, RouteData route = null) =>
			new ActionExecutingContext(new ActionContext(_http, route ?? new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>(), new Dictionary<string, object>(), controller);

		/// <summary>Runs the action through the controller's own filter, as MVC does: the gate first, then the action, then the refusal mapping.</summary>
		private async Task<(IActionResult Result, bool Ran)> Run(TasksController controller, Func<Task<IActionResult>> action, RouteData route = null)
		{
			var context = Executing(controller, route);
			var ran = false;
			ActionExecutedContext executed = null;
			await controller.OnActionExecutionAsync(context, async () =>
			{
				ran = true;
				executed = new ActionExecutedContext(context, new List<IFilterMetadata>(), controller);
				try { executed.Result = await action(); }
				catch (Exception ex) { executed.Exception = ex; }
				return executed;
			});
			if (!ran)
				return (context.Result, false);
			if (executed.Exception != null && !executed.ExceptionHandled)
				throw executed.Exception;
			return (executed.Result, true);
		}

		// ---------------------------------------------------------------- gate

		[Test]
		public async Task Not_offered_workforce_pro_answers_404_without_asking_the_tasks_service()
		{
			_workforcePro = WorkforceProAccess.NotOffered(DepartmentId);
			var controller = Build();

			var (result, ran) = await Run(controller, controller.Index);

			ran.Should().BeFalse();
			result.Should().BeOfType<NotFoundResult>();
			M<IDepartmentTasksService>().Verify(x => x.GetAccessAsync(It.IsAny<DepartmentTaskActor>()), Times.Never);
		}

		[Test]
		public async Task Tasks_flag_off_answers_404()
		{
			_access = new DepartmentTaskModuleAccess { Offered = false };
			var controller = Build();

			var (result, ran) = await Run(controller, controller.Index);

			ran.Should().BeFalse();
			result.Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task A_gate_error_reads_as_not_offered()
		{
			M<IWorkforceProAccessService>().Setup(x => x.GetAccessAsync(DepartmentId)).ThrowsAsync(new InvalidOperationException("billing down"));
			var controller = Build();

			var (result, _) = await Run(controller, controller.Index);

			result.Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task Offered_runs_the_page_with_the_shell_and_the_grace_date_for_admins()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, InDunningGrace = true, IsDepartmentAdmin = true };
			var grace = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
			_workforcePro = new WorkforceProAccess { DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.DunningGrace, GraceEndsUtc = grace };
			var controller = Build();

			var (result, ran) = await Run(controller, controller.Index);

			ran.Should().BeTrue();
			result.Should().BeOfType<ViewResult>().Which.ViewName.Should().Be("Index");
			var shell = controller.ViewData[TasksController.ShellKey].Should().BeOfType<TaskShellView>().Subject;
			shell.GraceEndsUtc.Should().Be(grace);
			M<IDepartmentTasksService>().Verify(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskQuery>(q => q.Lane == DepartmentTaskLanes.Mine)), Times.Once);
			M<IDepartmentTasksService>().Verify(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskQuery>(q => q.Lane == DepartmentTaskLanes.MyAudiences)), Times.Once);
			M<IDepartmentTasksService>().Verify(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskQuery>(q => q.Lane == DepartmentTaskLanes.CreatedByMe)), Times.Once);
			M<IDepartmentTasksService>().Verify(x => x.GetRecordWorkAsync(It.IsAny<DepartmentTaskActor>()), Times.Once);
		}

		[Test]
		public async Task The_grace_date_is_for_department_admins_only()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, InDunningGrace = true, IsDepartmentAdmin = false };
			_workforcePro = new WorkforceProAccess { DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.DunningGrace, GraceEndsUtc = DateTime.UtcNow.AddDays(3) };
			var controller = Build();

			await Run(controller, controller.Index);

			((TaskShellView)controller.ViewData[TasksController.ShellKey]).GraceEndsUtc.Should().BeNull();
		}

		[Test]
		public async Task The_actor_carries_the_protected_data_grant_of_the_request()
		{
			M<IProtectedGrantContext>().Setup(x => x.GrantToken).Returns("grant-123");
			DepartmentTaskActor seen = null;
			M<IDepartmentTasksService>().Setup(x => x.GetAsync(It.IsAny<DepartmentTaskActor>(), "t-1"))
				.Callback((DepartmentTaskActor actor, string _) => seen = actor)
				.ReturnsAsync(new DepartmentTaskDetail { Task = new DepartmentTaskSummary { Id = "t-1", Title = "Hose" } });
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Detail("t-1"));

			result.Should().BeOfType<ViewResult>().Which.ViewName.Should().Be("Detail");
			seen.Should().NotBeNull();
			seen.GrantToken.Should().Be("grant-123");
			seen.DepartmentId.Should().Be(DepartmentId);
			seen.UserId.Should().Be(Me);
		}

		// ---------------------------------------------------------------- board

		[Test]
		public async Task Board_without_the_permission_is_refused_and_never_counts()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HasManagePermission = false };
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Board(new TaskBoardFilter()));

			var view = result.Should().BeOfType<ViewResult>().Subject;
			view.ViewName.Should().Be("Unavailable");
			view.Model.Should().BeOfType<TaskUnavailableView>().Which.StatusCode.Should().Be(403);
			((TaskUnavailableView)view.Model).Message.Should().Be("ErrorPermissionRequired");
			M<IDepartmentTasksService>().Verify(x => x.GetBoardCountsAsync(It.IsAny<DepartmentTaskActor>()), Times.Never);
		}

		[Test]
		public async Task Board_needs_the_acting_members_own_seat()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = false, HasManagePermission = true };
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Board(new TaskBoardFilter()));

			((TaskUnavailableView)((ViewResult)result).Model).Message.Should().Be("ErrorSeatRequired");
		}

		[Test]
		public async Task Board_is_read_only_while_Workforce_Pro_is_lapsed()
		{
			// D34: a lapse leaves the module read-only. Nobody holds a licensed seat then, so Manage tasks alone opens the board (the service's board read
			// and counts apply the same rule); the bulk actions need CanManage and stay off.
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = false, ReadOnly = true, HoldsSeat = false, HasManagePermission = true };
			M<IDepartmentTasksService>().Setup(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskQuery>()))
				.ReturnsAsync(new DepartmentTaskPage { Items = new List<DepartmentTaskSummary> { new DepartmentTaskSummary { Id = "t-1", Title = "Check" } }, Total = 1 });
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Board(new TaskBoardFilter()));

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TaskBoardView>().Subject;
			model.Counts.Open.Should().Be(4);
			model.Page.Items.Should().ContainSingle();
			model.CanBulk.Should().BeFalse("bulk reassign and cancel are writes");
			M<IDepartmentsService>().Verify(x => x.GetAllMembersForDepartmentAsync(It.IsAny<int>()), Times.Never(), "no reassign targets are built for a read-only board");
		}

		[Test]
		public async Task Board_after_a_lapse_still_needs_the_permission()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = false, ReadOnly = true, HoldsSeat = false, HasManagePermission = false };
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Board(new TaskBoardFilter()));

			((TaskUnavailableView)((ViewResult)result).Model).Message.Should().Be("ErrorPermissionRequired");
			M<IDepartmentTasksService>().Verify(x => x.GetBoardCountsAsync(It.IsAny<DepartmentTaskActor>()), Times.Never);
		}

		[Test]
		public async Task Board_for_a_seated_manager_counts_and_filters()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HasManagePermission = true };
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Board(new TaskBoardFilter { State = (int)DepartmentTaskStates.Blocked, Overdue = true, Page = 2 }));

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TaskBoardView>().Subject;
			model.Counts.Open.Should().Be(4);
			M<IDepartmentTasksService>().Verify(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskQuery>(q =>
				q.Lane == DepartmentTaskLanes.Board && q.States.Single() == (int)DepartmentTaskStates.Blocked && q.OverdueOnly &&
				q.Skip == 2 * TasksController.BoardPageSize && q.Take == TasksController.BoardPageSize)), Times.Once);
		}

		[Test]
		public async Task Board_awaiting_verification_filter_lists_what_the_tile_counts()
		{
			// PR #596 CR60: the tile counts Done tasks in verification-required categories, so its drill must not be a plain state=Done list.
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HasManagePermission = true };
			var controller = Build();

			await Run(controller, () => controller.Board(new TaskBoardFilter { AwaitingVerification = true }));

			M<IDepartmentTasksService>().Verify(x => x.ListAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskQuery>(q =>
				q.Lane == DepartmentTaskLanes.Board && q.AwaitingVerificationOnly && q.States == null)), Times.Once);

			var board = System.IO.File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Tasks/Board.cshtml"));
			board.Should().Contain("id=\"tile-awaiting-verification\" asp-action=\"Board\" asp-route-awaitingVerification=\"true\"");
			var widget = System.IO.File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Apps/src/components/dashboard/widgets/planning/TasksOverdueWidget.tsx"));
			widget.Should().Contain("?awaitingVerification=true").And.NotContain("?state=4");
		}

		[Test]
		public void The_board_tab_is_shown_only_to_managers()
		{
			var shell = System.IO.File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Tasks/_Shell.cshtml"));
			shell.Should().Contain("var canReadManaged = access.HasManagePermission && (access.HoldsSeat || !access.Writable);",
				"the manager sections follow RequireManagerRead: Manage tasks with the seat while licensed, read-only after a lapse (D34)");
			Regex.IsMatch(shell, @"if \(canReadManaged\)\s*\{\s*tabs\.Tabs\.Add\(new ModuleTab\(localizer\[""Board""\]", RegexOptions.Singleline)
				.Should().BeTrue("the Board section is only for members who may open it");
			Regex.IsMatch(shell, @"if \(access\.IsDepartmentAdmin\)\s*\{\s*tabs\.Tabs\.Add\(new ModuleTab\(localizer\[""Categories""\]", RegexOptions.Singleline)
				.Should().BeTrue("categories stay department-admin only");
			shell.Should().Contain("Post = true", "the section strip is the POST variant so a page can be reopened with the grant");
		}

		// ---------------------------------------------------------------- refusal mapping

		[Test]
		public async Task A_missing_task_on_a_page_is_404()
		{
			M<IDepartmentTasksService>().Setup(x => x.GetAsync(It.IsAny<DepartmentTaskActor>(), "gone")).ThrowsAsync(new DepartmentTaskException(404, "TaskNotFound"));
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Detail("gone"));

			result.Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task A_page_that_needs_the_grant_offers_the_unlock_for_the_same_task()
		{
			M<IDepartmentTasksService>().Setup(x => x.GetAsync(It.IsAny<DepartmentTaskActor>(), "t-9")).ThrowsAsync(new DepartmentTaskException(403, "ProtectedDataRequired"));
			var controller = Build();
			var route = new RouteData();
			route.Values["action"] = "View";
			route.Values["id"] = "t-9";

			var (result, _) = await Run(controller, () => controller.Detail("t-9"), route);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TaskUnavailableView>().Subject;
			model.Message.Should().Be("ErrorProtectedDataRequired");
			model.UnlockDestination.Should().Be("View");
			model.UnlockId.Should().Be("t-9");
		}

		[Test]
		public async Task A_refused_command_is_flashed_and_sent_back_to_the_page_it_came_from()
		{
			M<IDepartmentTasksService>().Setup(x => x.ClaimAsync(It.IsAny<DepartmentTaskActor>(), "t-1", 3)).ThrowsAsync(new DepartmentTaskException(409, "Conflict"));
			var controller = Build("POST");
			_http.Request.Headers.Referer = "https://resgrid.test/User/Tasks/View/t-1";

			var (result, _) = await Run(controller, () => controller.Command("t-1", 3, "claim", null, null));

			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/User/Tasks/View/t-1");
			controller.TempData[TasksController.ErrorKey].Should().Be("ErrorConflict");
		}

		[Test]
		public async Task A_refused_command_never_redirects_off_site()
		{
			M<IDepartmentTasksService>().Setup(x => x.StartAsync(It.IsAny<DepartmentTaskActor>(), "t-1", 1)).ThrowsAsync(new DepartmentTaskException(400, "InvalidTransition"));
			var controller = Build("POST");
			_http.Request.Headers.Referer = "https://evil.example/User/Tasks/View/t-1";

			var (result, _) = await Run(controller, () => controller.Command("t-1", 1, "start", null, null));

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			controller.TempData[TasksController.ErrorKey].Should().Be("ErrorInvalidTransition");
		}

		[Test]
		public async Task An_unknown_refusal_code_falls_back_to_the_generic_message()
		{
			M<IStringLocalizer<Resgrid.Localization.Areas.User.Tasks.Tasks>>().Setup(x => x["ErrorSomethingNew"]).Returns(new LocalizedString("ErrorSomethingNew", "ErrorSomethingNew", true));
			M<IDepartmentTasksService>().Setup(x => x.GetAsync(It.IsAny<DepartmentTaskActor>(), "t-1")).ThrowsAsync(new DepartmentTaskException(403, "SomethingNew"));
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.Detail("t-1"));

			((TaskUnavailableView)((ViewResult)result).Model).Message.Should().Be("ErrorGeneric");
		}

		[Test]
		public async Task Writes_are_refused_while_read_only_without_calling_the_service()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = false, ReadOnly = true };
			var controller = Build("POST");

			var (result, _) = await Run(controller, () => controller.Command("t-1", 1, "complete", "done", null));

			result.Should().BeOfType<RedirectToActionResult>();
			controller.TempData[TasksController.ErrorKey].Should().Be("ErrorWorkforceProRequired");
			M<IDepartmentTasksService>().Verify(x => x.CompleteAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>()), Times.Never);
		}

		// ---------------------------------------------------------------- commands and forms

		[Test]
		public async Task Commands_reach_the_service_with_revision_and_note()
		{
			M<IDepartmentTasksService>().Setup(x => x.CompleteAsync(It.IsAny<DepartmentTaskActor>(), "t-1", 7, "Replaced it")).ReturnsAsync(new DepartmentTaskSummary { Id = "t-1" });
			var controller = Build("POST");

			var (result, _) = await Run(controller, () => controller.Command("t-1", 7, "complete", "  Replaced it ", null));

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("View");
			controller.TempData[TasksController.MessageKey].Should().Be("TaskUpdated");
			M<IDepartmentTasksService>().Verify(x => x.CompleteAsync(It.IsAny<DepartmentTaskActor>(), "t-1", 7, "Replaced it"), Times.Once);
		}

		[Test]
		public async Task Claim_from_my_tasks_returns_to_my_tasks()
		{
			var controller = Build("POST");

			var (result, _) = await Run(controller, () => controller.Command("t-1", 2, "claim", null, null, "Index"));

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			M<IDepartmentTasksService>().Verify(x => x.ClaimAsync(It.IsAny<DepartmentTaskActor>(), "t-1", 2), Times.Once);
		}

		[Test]
		public async Task Reassign_parses_the_audience_choice()
		{
			var controller = Build("POST");

			await Run(controller, () => controller.Command("t-1", 4, "reassign", null, "2:17"));

			M<IDepartmentTasksService>().Verify(x => x.ReassignAsync(It.IsAny<DepartmentTaskActor>(), "t-1", 4, (int)DepartmentTaskAudienceKinds.Role, "17"), Times.Once);
		}

		[TestCase("fly")]
		[TestCase("")]
		public async Task An_unknown_command_is_invalid_input(string command)
		{
			var controller = Build("POST");

			await Run(controller, () => controller.Command("t-1", 1, command, null, null));

			controller.TempData[TasksController.ErrorKey].Should().Be("ErrorInvalidInput");
		}

		[Test]
		public async Task A_new_task_defaults_to_the_member_themselves_and_keeps_the_request_id()
		{
			DepartmentTaskInput sent = null;
			M<IDepartmentTasksService>().Setup(x => x.CreateAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskInput>(), It.IsAny<System.Threading.CancellationToken>()))
				.Callback((DepartmentTaskActor _, DepartmentTaskInput input, System.Threading.CancellationToken __) => sent = input)
				.ReturnsAsync(new DepartmentTaskSummary { Id = "new-1" });
			var controller = Build("POST");

			var (result, _) = await Run(controller, () => controller.Save(new TaskFormInput { Title = " Check SCBA ", RequestId = "req-1", Audience = "1:" + Me, DueOn = new DateTime(2026, 12, 1, 8, 0, 0) }));

			result.Should().BeOfType<RedirectToActionResult>().Which.RouteValues["id"].Should().Be("new-1");
			sent.Title.Should().Be("Check SCBA");
			sent.AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Person);
			sent.AudienceId.Should().Be(Me);
			sent.RequestId.Should().Be("req-1");
			sent.SourceKind.Should().Be((int)DepartmentTaskSourceKinds.Manual);
			sent.DueOn.Should().Be(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
		}

		[Test]
		public async Task A_non_manager_sees_only_myself_in_the_audience_picker()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = false, HasManagePermission = false };
			var controller = Build();

			var (result, _) = await Run(controller, () => controller.New());

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TaskEditView>().Subject;
			model.CanAssignOthers.Should().BeFalse();
			model.Audiences.Should().ContainSingle().Which.Value.Should().Be("1:" + Me);
			M<IPersonnelRolesService>().Verify(x => x.GetRolesForDepartmentAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public void The_category_form_drops_blank_rows_and_parses_targets()
		{
			var input = TasksController.ToCategoryInput(new TaskCategoryFormInput
			{
				Name = " Corrective action ", DueSoonMinutes = -5,
				Escalation = new List<TaskEscalationRowInput>
				{
					new TaskEscalationRowInput { AfterMinutes = 120, Target = "2:9" },
					new TaskEscalationRowInput(),
					new TaskEscalationRowInput { AfterMinutes = 30, Target = "0:" },
					new TaskEscalationRowInput { AfterMinutes = 60 }
				}
			});

			input.Name.Should().Be("Corrective action");
			input.DueSoonMinutes.Should().Be(0);
			input.Escalation.Should().HaveCount(2);
			input.Escalation[0].AfterMinutes.Should().Be(30);
			input.Escalation[0].TargetKind.Should().Be(0);
			input.Escalation[0].TargetId.Should().BeNull();
			input.Escalation[1].TargetKind.Should().Be((int)DepartmentTaskAudienceKinds.Role);
			input.Escalation[1].TargetId.Should().Be("9");
		}

		[TestCase("1:abc", true, 1, "abc")]
		[TestCase("0:", true, 0, null)]
		[TestCase("3:", false, 3, null)]
		[TestCase("x:1", false, 0, null)]
		[TestCase("", false, 0, null)]
		public void Audience_values_round_trip(string value, bool ok, int kind, string id)
		{
			TaskAudienceValue.TryParse(value, out var parsedKind, out var parsedId).Should().Be(ok);
			if (!ok) return;
			parsedKind.Should().Be(kind);
			parsedId.Should().Be(id);
		}

		[Test]
		public void Only_hex_category_colours_reach_a_style_attribute()
		{
			TaskDisplay.SafeColor("#1c84c6").Should().Be("#1c84c6");
			TaskDisplay.SafeColor("red;background:url(x)").Should().BeNull();
			TaskDisplay.SafeColor(null).Should().BeNull();
		}

		// ---------------------------------------------------------------- guards

		[Test]
		public void Every_post_action_validates_the_antiforgery_token()
		{
			var posts = typeof(TasksController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
				.Where(m => m.GetCustomAttribute<HttpPostAttribute>() != null).ToList();

			posts.Select(m => m.Name).Should().Contain(new[] { "Reopen", "Command", "Comment", "Save", "SaveCategory" });
			posts.Where(m => m.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() == null).Select(m => m.Name).Should().BeEmpty();
		}

		[Test]
		public void The_controller_is_authorized_in_the_user_area_with_department_time()
		{
			var type = typeof(TasksController);
			type.GetCustomAttribute<AuthorizeAttribute>().Should().NotBeNull();
			type.GetCustomAttribute<AreaAttribute>()!.RouteValue.Should().Be("User");
			type.GetCustomAttribute<DepartmentLocalTimeAttribute>().Should().NotBeNull();
			typeof(TasksController).GetMethod(nameof(TasksController.Detail))!.GetCustomAttribute<ActionNameAttribute>()!.Name.Should().Be("View");
		}

		[Test]
		public void Every_post_form_in_the_views_carries_an_antiforgery_token()
		{
			var offenders = new List<string>();
			foreach (var view in Directory.GetFiles(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Tasks"), "*.cshtml"))
			{
				var text = System.IO.File.ReadAllText(view);
				foreach (System.Text.RegularExpressions.Match form in Regex.Matches(text, @"<form\b[^>]*method=""post""[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
					if (!form.Groups["body"].Value.Contains("@Html.AntiForgeryToken()"))
						offenders.Add(Path.GetFileName(view) + ": " + form.Value.Substring(0, Math.Min(80, form.Value.Length)));
			}

			offenders.Should().BeEmpty();
		}

		[Test]
		public void The_task_notification_titles_exist_in_every_language_with_their_placeholder()
		{
			var keys = new[] { "NotifyAssignedTitle", "NotifyDueSoonTitle", "NotifyDueTitle", "NotifyOverdueTitle", "NotifyEscalatedTitle", "NotifyOwnerInactiveTitle" };
			foreach (var suffix in new[] { "", ".en", ".de", ".es", ".fr", ".it", ".pl", ".sv", ".uk", ".el", ".ar" })
			{
				var values = XDocument.Load(RepositoryFile($"Core/Resgrid.Localization/Areas/User/Tasks/Tasks{suffix}.resx")).Root!.Elements("data")
					.ToDictionary(x => (string)x.Attribute("name"), x => (string)x.Element("value"));
				foreach (var key in keys)
				{
					values.Should().ContainKey(key, $"Tasks{suffix}.resx");
					values[key].Should().Contain("{0}", $"Tasks{suffix}.resx {key}");
				}
			}
		}

		private static string RepositoryFile(string relative)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return Path.Combine(directory!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
		}
	}
}
