using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Checklists;
using Resgrid.Web.Helpers;
using Resgrid.Web.ViewComponents;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #596 review, fork D, web side: the optional review panel and review policy section keep their display-data lookups inside their error
	/// boundary (CR34), and the checklist editor's failed-item task options degrade on any unexpected failure (CR19); cancellation still propagates.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class Pr596ForkDChecklistReviewWebTests
	{
		private const int DepartmentId = 43;
		private const string Me = "me-43";
		private const string CompletionId = "0f8fad5b-d9cb-469f-a165-70867728950e";
		private const string DefinitionId = "11111111-1111-4111-8111-111111111111";

		private DefaultHttpContext _http;
		private Mock<IChecklistReviewService> _reviews;
		private Mock<IWorkforceProAccessService> _workforcePro;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IDepartmentsService> _departments;
		private Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Reviews.Reviews>> _text;

		[SetUp]
		public void SetUp()
		{
			var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Me), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test");
			_http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			_reviews = new Mock<IChecklistReviewService>();
			_workforcePro = new Mock<IWorkforceProAccessService>();
			_workforcePro.Setup(w => w.GetAccessAsync(DepartmentId)).ReturnsAsync(new WorkforceProAccess
			{
				DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.Active, SeatHolderUserIds = new HashSet<string> { Me }
			});
			_roles = new Mock<IPersonnelRolesService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_departments = new Mock<IDepartmentsService>();
			_text = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Reviews.Reviews>>();
			_text.Setup(t => t[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private T Component<T>(T component) where T : ViewComponent
		{
			component.ViewComponentContext = new ViewComponentContext { ViewContext = new ViewContext { HttpContext = _http, TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>()) } };
			component.ViewEngine = Mock.Of<ICompositeViewEngine>();
			return component;
		}

		private ChecklistReviewPanelViewComponent Panel() =>
			Component(new ChecklistReviewPanelViewComponent(_reviews.Object, _workforcePro.Object, Mock.Of<IProtectedGrantContext>(), _roles.Object, _groups.Object, _departments.Object, _text.Object));

		private ChecklistReviewPolicyViewComponent PolicySection() =>
			Component(new ChecklistReviewPolicyViewComponent(_reviews.Object, _workforcePro.Object, _roles.Object, _groups.Object, _departments.Object, _text.Object));

		[Test]
		public async Task The_review_panel_renders_nothing_when_its_names_cannot_be_read()
		{
			_reviews.Setup(r => r.GetForCompletionAsync(It.IsAny<DepartmentTaskActor>(), CompletionId)).ReturnsAsync(new ChecklistReviewView
			{
				Review = new ChecklistReview { Id = "r1", DepartmentId = DepartmentId, CompletionId = CompletionId, State = (int)ChecklistReviewStates.Pending, ReviewerKind = 1, ReviewerId = "7" }
			});
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ThrowsAsync(new TimeoutException("names timed out"));

			var result = await Panel().InvokeAsync(CompletionId);

			result.Should().BeOfType<ContentViewComponentResult>().Which.Content.Should().BeEmpty("the completion page stands without its optional panel");
		}

		[Test]
		public async Task The_review_panel_still_lets_cancellation_through()
		{
			_reviews.Setup(r => r.GetForCompletionAsync(It.IsAny<DepartmentTaskActor>(), CompletionId)).ReturnsAsync(new ChecklistReviewView
			{
				Review = new ChecklistReview { Id = "r1", DepartmentId = DepartmentId, CompletionId = CompletionId, State = (int)ChecklistReviewStates.Pending, ReviewerKind = 1, ReviewerId = "7" }
			});
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ThrowsAsync(new OperationCanceledException());

			Func<Task> invoke = () => Panel().InvokeAsync(CompletionId);

			await invoke.Should().ThrowAsync<OperationCanceledException>();
		}

		[Test]
		public async Task The_review_policy_section_renders_nothing_when_its_reviewer_choices_cannot_be_read()
		{
			_reviews.Setup(r => r.GetPolicyAsync(It.IsAny<DepartmentTaskActor>(), DefinitionId)).ReturnsAsync(new ChecklistReviewPolicy
			{
				DepartmentId = DepartmentId, DefinitionId = DefinitionId, Policy = (int)ChecklistReviewPolicies.All, ReviewerKind = 1, ReviewerId = "7", Revision = 2
			});
			_roles.Setup(r => r.GetRolesForDepartmentAsync(DepartmentId)).ThrowsAsync(new TimeoutException("roles timed out"));

			var result = await PolicySection().InvokeAsync(DefinitionId);

			result.Should().BeOfType<ContentViewComponentResult>().Which.Content.Should().BeEmpty("the checklist editor stands without its optional section");
		}

		[Test]
		public async Task The_checklist_editor_opens_without_task_options_when_they_fail_unexpectedly()
		{
			var checklists = new Mock<IChecklistsService>();
			checklists.Setup(c => c.CanManageAsync(It.IsAny<ChecklistActor>())).ReturnsAsync(true);
			checklists.Setup(c => c.AssetTargetsAvailableAsync(It.IsAny<ChecklistActor>())).ReturnsAsync(false);
			var access = new Mock<IReadinessAccessService>();
			access.Setup(a => a.CanUseChecklistsAsync(DepartmentId)).ReturnsAsync(true);
			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Checklists.Checklists>>();
			strings.Setup(s => s[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			var tasks = new Mock<IDepartmentTasksService>();
			tasks.Setup(t => t.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(new DepartmentTaskModuleAccess { Offered = true, Writable = true });
			tasks.Setup(t => t.GetCategoriesAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<bool>())).ThrowsAsync(new TimeoutException("category query timed out"));
			var controller = new ChecklistsController(Mock.Of<IChecklistTemplateService>(), checklists.Object, access.Object, Mock.Of<IProtectedGrantContext>(),
				Mock.Of<IDepartmentDataProtectionService>(), strings.Object, tasks: tasks.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = _http }
			};

			var result = await controller.New();

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ChecklistEditView>().Subject;
			model.TaskOptions.Available.Should().BeFalse("an unexpected failure reads as not offered, as a task-specific one does");
			model.TaskOptions.Categories.Should().BeEmpty();

			tasks.Setup(t => t.GetCategoriesAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<bool>())).ThrowsAsync(new OperationCanceledException());
			Func<Task> cancelled = () => controller.New();
			await cancelled.Should().ThrowAsync<OperationCanceledException>("cancellation is never swallowed");
		}
	}
}
