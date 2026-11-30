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
using Resgrid.Web.Areas.User.Models.Reviews;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Workforce Pro SM11 Supervisor review on the web (shifts plan §11.5): the pages 404 unless Workforce.Pro is offered (the service adds
	/// Workforce.Reviews), refusals become a page or a flashed message on the page the form came from, every POST is antiforgery-protected, the
	/// forms reach the service with the shapes it expects, and the Reviews strings are complete in every locale.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ReviewsControllerTests
	{
		private const int DepartmentId = 41;
		private const string Me = "me-1";
		private const string CompletionId = "0f8fad5b-d9cb-469f-a165-70867728950e";

		private Dictionary<Type, Mock> _mocks;
		private WorkforceProAccess _workforcePro;
		private DefaultHttpContext _http;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			_workforcePro = new WorkforceProAccess
			{
				DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.Active, SeatHolderUserIds = new HashSet<string> { Me }
			};
			M<IStringLocalizer<Resgrid.Localization.Areas.User.Reviews.Reviews>>().Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			M<IWorkforceProAccessService>().Setup(x => x.GetAccessAsync(DepartmentId)).ReturnsAsync(() => _workforcePro);
			M<IChecklistReviewService>().Setup(x => x.GetInboxAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>())).ReturnsAsync(new ReviewInbox
			{
				Lanes =
				{
					new ReviewInboxLaneView { Lane = ReviewInboxLanes.ChecklistRuns, Count = 1, Items = { new ReviewInboxItem { Id = "r1", Path = "/User/Checklists/CompletionDetail/" + CompletionId } } },
					new ReviewInboxLaneView { Lane = ReviewInboxLanes.ApprovalRequests, Count = 0 }
				}
			});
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

		private ReviewsController Build(string method = "GET", string referer = null)
		{
			var constructor = typeof(ReviewsController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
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
			if (referer != null) _http.Request.Headers.Referer = referer;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			var controller = (ReviewsController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = _http };
			controller.TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>());
			controller.ViewData["DepartmentTime"] = new DepartmentTime(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			return controller;
		}

		private async Task<(IActionResult Result, bool Ran)> Run(ReviewsController controller, Func<Task<IActionResult>> action)
		{
			var context = new ActionExecutingContext(new ActionContext(_http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>(), new Dictionary<string, object>(), controller);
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
			if (!ran) return (context.Result, false);
			if (executed.Exception != null && !executed.ExceptionHandled) throw executed.Exception;
			return (executed.Result, true);
		}

		[Test]
		public async Task Not_offered_workforce_pro_answers_404_without_asking_the_review_service()
		{
			_workforcePro = WorkforceProAccess.NotOffered(DepartmentId);
			var controller = Build();

			var (result, ran) = await Run(controller, () => controller.Index());

			ran.Should().BeFalse();
			result.Should().BeOfType<NotFoundResult>();
			M<IChecklistReviewService>().Verify(x => x.GetInboxAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task My_reviews_shows_the_first_items_of_each_lane_and_one_lane_in_full()
		{
			var controller = Build();
			var (result, _) = await Run(controller, () => controller.Index());
			var view = result.Should().BeOfType<ViewResult>().Subject;
			view.ViewName.Should().Be("Index");
			((ReviewIndexView)view.Model).Inbox.Lanes.Should().HaveCount(2);
			M<IChecklistReviewService>().Verify(x => x.GetInboxAsync(It.Is<DepartmentTaskActor>(a => a.DepartmentId == DepartmentId && a.UserId == Me && a.UserAgent == "browser-test"), ReviewsController.LanePreview), Times.Once);

			controller = Build();
			(result, _) = await Run(controller, () => controller.Index((int)ReviewInboxLanes.ChecklistRuns));
			((ReviewIndexView)((ViewResult)result).Model).Inbox.Lanes.Select(l => l.Lane).Should().Equal(ReviewInboxLanes.ChecklistRuns);
			M<IChecklistReviewService>().Verify(x => x.GetInboxAsync(It.IsAny<DepartmentTaskActor>(), 200), Times.Once);
		}

		[Test]
		public async Task The_shell_flags_a_missing_seat_and_a_lapse()
		{
			_workforcePro = new WorkforceProAccess { DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.Active, SeatHolderUserIds = new HashSet<string>() };
			var controller = Build();
			await Run(controller, () => controller.Index());
			((ReviewShellView)controller.ViewData[ReviewsController.ShellKey]).SeatMissing.Should().BeTrue();

			_workforcePro = new WorkforceProAccess { DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.None };
			controller = Build();
			var (result, _) = await Run(controller, () => controller.Index());
			var shell = (ReviewShellView)controller.ViewData[ReviewsController.ShellKey];
			shell.ReadOnly.Should().BeTrue();
			shell.SeatMissing.Should().BeFalse();
			((ReviewIndexView)((ViewResult)result).Model).CanWrite.Should().BeFalse();
		}

		[TestCase(404, "ReviewsUnavailable", typeof(NotFoundResult))]
		[TestCase(403, "SeatRequired", typeof(ViewResult))]
		public async Task A_refused_page_is_a_404_or_the_unavailable_page(int status, string code, Type expected)
		{
			M<IChecklistReviewService>().Setup(x => x.GetInboxAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>())).ThrowsAsync(new DepartmentTaskException(status, code));
			var controller = Build();
			var (result, _) = await Run(controller, () => controller.Index());
			result.Should().BeOfType(expected);
			if (result is ViewResult view)
			{
				view.ViewName.Should().Be("Unavailable");
				((ReviewUnavailableView)view.Model).Message.Should().Be("Error" + code);
				view.StatusCode.Should().Be(status, "the refusal page answers with the refusal's HTTP status (PR #596 CR70)");
			}
		}

		[Test]
		public async Task A_policy_form_the_binder_could_not_read_is_refused_before_the_service()
		{
			var controller = Build("POST", "https://resgrid.test/User/Checklists/Edit/" + CompletionId);
			controller.ModelState.AddModelError(nameof(ReviewPolicyFormInput.Policy), "The value 'invalid' is not valid for Policy.");

			var (result, _) = await Run(controller, () => controller.SavePolicy(new ReviewPolicyFormInput { DefinitionId = CompletionId, Policy = 0, Revision = 3 }));

			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/User/Checklists/Edit/" + CompletionId);
			controller.TempData[ReviewsController.ErrorKey].Should().Be("ErrorInvalidInput", "PR #596 CR71: Policy=invalid binds 0 (None) and is never saved");
			M<IChecklistReviewService>().Verify(x => x.SavePolicyAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<string>(), It.IsAny<ChecklistReviewPolicyInput>()), Times.Never);
		}

		[Test]
		public async Task A_refused_command_flashes_its_message_and_returns_to_the_completion_page()
		{
			M<IChecklistReviewService>().Setup(x => x.AcknowledgeAsync(It.IsAny<DepartmentTaskActor>(), "r1", 3, null)).ThrowsAsync(new DepartmentTaskException(403, "SeparationOfDuties"));
			var controller = Build("POST", "https://resgrid.test/User/Checklists/CompletionDetail/" + CompletionId);

			var (result, _) = await Run(controller, () => controller.Acknowledge("r1", 3, "  ", CompletionId));

			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/User/Checklists/CompletionDetail/" + CompletionId);
			controller.TempData[ReviewsController.ErrorKey].Should().Be("ErrorSeparationOfDuties");
		}

		[Test]
		public async Task A_referer_elsewhere_falls_back_to_my_reviews()
		{
			M<IChecklistReviewService>().Setup(x => x.ApproveSignedAsync(It.IsAny<DepartmentTaskActor>(), "r1", 1, null, It.IsAny<SignatureProof>(), null, It.IsAny<System.Threading.CancellationToken>()))
				.ThrowsAsync(new DepartmentTaskException(409, "Conflict"));
			var controller = Build("POST", "https://evil.example/User/Checklists/x");
			var (result, _) = await Run(controller, () => controller.Approve("r1", 1, null));
			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
		}

		[Test]
		public async Task Decisions_reach_the_service_and_return_to_the_run()
		{
			var controller = Build("POST");
			var (result, _) = await Run(controller, () => controller.Approve("r1", 2, " Good work ", " 31 ", CompletionId));
			M<IChecklistReviewService>().Verify(x => x.ApproveAsync(It.Is<DepartmentTaskActor>(a => a.UserId == Me), "r1", 2, "Good work", "31"), Times.Once);
			var redirect = result.Should().BeOfType<RedirectToActionResult>().Subject;
			redirect.ControllerName.Should().Be("Checklists");
			redirect.ActionName.Should().Be("CompletionDetail");
			redirect.RouteValues["id"].Should().Be(CompletionId);

			controller = Build("POST");
			await Run(controller, () => controller.Return("r1", 2, " Redo the pump test ", CompletionId));
			M<IChecklistReviewService>().Verify(x => x.ReturnAsync(It.IsAny<DepartmentTaskActor>(), "r1", 2, "Redo the pump test"), Times.Once);
			controller.TempData[ReviewsController.MessageKey].Should().Be("RunReturned");
		}

		[Test]
		public async Task Return_without_a_comment_is_refused_before_the_service()
		{
			var controller = Build("POST");
			await Run(controller, () => controller.Return("r1", 2, "   ", CompletionId));
			controller.TempData[ReviewsController.ErrorKey].Should().Be("ErrorNoteRequired");
			M<IChecklistReviewService>().Verify(x => x.ReturnAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task Writes_after_a_lapse_are_refused_before_the_service()
		{
			_workforcePro = new WorkforceProAccess { DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.None };
			var controller = Build("POST");
			await Run(controller, () => controller.BatchAcknowledge(new List<string> { "r1" }));
			controller.TempData[ReviewsController.ErrorKey].Should().Be("ErrorWorkforceProRequired");
			M<IChecklistReviewService>().Verify(x => x.BatchAcknowledgeAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
		}

		[Test]
		public async Task Batch_acknowledge_passes_the_selection_and_flashes_the_count()
		{
			M<IChecklistReviewService>().Setup(x => x.BatchAcknowledgeAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync(2);
			var controller = Build("POST", "https://resgrid.test/User/Reviews/Index");
			var (result, _) = await Run(controller, () => controller.BatchAcknowledge(new List<string> { "r1", " ", "r2" }));
			M<IChecklistReviewService>().Verify(x => x.BatchAcknowledgeAsync(It.IsAny<DepartmentTaskActor>(), It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "r1", "r2" }))), Times.Once);
			controller.TempData[ReviewsController.MessageKey].Should().Be("BatchAcknowledged");
			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/User/Reviews/Index");

			controller = Build("POST");
			await Run(controller, () => controller.BatchAcknowledge(new List<string>()));
			controller.TempData[ReviewsController.ErrorKey].Should().Be("ErrorNothingSelected");
		}

		[Test]
		public async Task Start_correction_opens_the_new_run()
		{
			var run = Guid.NewGuid().ToString("D");
			M<IChecklistReviewService>().Setup(x => x.StartCorrectionAsync(It.IsAny<DepartmentTaskActor>(), "r1")).ReturnsAsync(run);
			var controller = Build("POST");
			var (result, _) = await Run(controller, () => controller.StartCorrection("r1"));
			var redirect = result.Should().BeOfType<RedirectToActionResult>().Subject;
			redirect.ControllerName.Should().Be("Checklists");
			redirect.ActionName.Should().Be("Run");
			redirect.RouteValues["id"].Should().Be(run);
		}

		[Test]
		public async Task The_policy_form_maps_the_reviewer_choice_and_returns_to_the_editor()
		{
			ChecklistReviewPolicyInput saved = null;
			M<IChecklistReviewService>().Setup(x => x.SavePolicyAsync(It.IsAny<DepartmentTaskActor>(), CompletionId, It.IsAny<ChecklistReviewPolicyInput>()))
				.Callback((DepartmentTaskActor _, string _, ChecklistReviewPolicyInput input) => saved = input).ReturnsAsync(new ChecklistReviewPolicy());
			var controller = Build("POST");
			var (result, _) = await Run(controller, () => controller.SavePolicy(new ReviewPolicyFormInput
			{
				DefinitionId = CompletionId, Policy = 1, Reviewer = "3:user-9", DueMinutes = -5, AllowSubmitterReview = true, ApprovalSignatureLevel = 0, Revision = 4
			}));

			saved.Should().BeEquivalentTo(new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 3, ReviewerId = "user-9", DueMinutes = 0, AllowSubmitterReview = true, ApprovalSignatureLevel = null, Revision = 4 });
			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Edit");
			ReviewsController.ToPolicyInput(new ReviewPolicyFormInput { Policy = 0 }).ReviewerId.Should().BeNull("no review needs no reviewer");
			FluentActions.Invoking(() => ReviewsController.ToPolicyInput(new ReviewPolicyFormInput { Policy = 2 })).Should().Throw<DepartmentTaskException>().Which.Code.Should().Be("ReviewerNotFound");
			FluentActions.Invoking(() => ReviewsController.ToPolicyInput(new ReviewPolicyFormInput { Policy = 2, Reviewer = "role" })).Should().Throw<DepartmentTaskException>();
		}

		[Test]
		public void Every_post_is_antiforgery_protected()
		{
			var posts = typeof(ReviewsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
				.Where(m => m.GetCustomAttributes<HttpPostAttribute>().Any()).ToList();
			posts.Select(m => m.Name).Should().BeEquivalentTo("Acknowledge", "Approve", "ApproveSigned", "Return", "BatchAcknowledge", "StartCorrection", "SavePolicy");
			posts.Should().OnlyContain(m => m.GetCustomAttributes<ValidateAntiForgeryTokenAttribute>().Any());
		}

		private static string RepositoryFile(string relative)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return Path.Combine(directory!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
		}

		[Test]
		public void The_reviews_strings_are_complete_in_every_locale_with_the_same_placeholders()
		{
			Dictionary<string, string> Load(string suffix) => XDocument.Load(RepositoryFile($"Core/Resgrid.Localization/Areas/User/Reviews/Reviews{suffix}.resx")).Root!.Elements("data")
				.ToDictionary(x => (string)x.Attribute("name"), x => (string)x.Element("value"));
			var neutral = Load(string.Empty);
			foreach (var language in new[] { "en", "ar", "de", "el", "es", "fr", "it", "pl", "sv", "uk" })
			{
				var values = Load("." + language);
				values.Keys.Should().BeEquivalentTo(neutral.Keys, language);
				foreach (var (key, english) in neutral)
				{
					values[key].Should().NotBeNullOrWhiteSpace($"{language} {key}");
					Regex.Matches(values[key], @"\{\d\}").Select(m => m.Value).OrderBy(v => v).Should().Equal(Regex.Matches(english, @"\{\d\}").Select(m => m.Value).OrderBy(v => v), $"{language} {key}");
				}
			}

			// Every key a page, a refusal or a notice names is there.
			var used = new[] { "MyReviews", "PanelTitle", "PolicyTitle", "NotifyRequestedTitle", "NotifyOverdueTitle", "NotifyReturnedTitle", "NotifyChecklistFallback", "ErrorGeneric" }
				.Concat(Enumerable.Range(1, 8).SelectMany(i => new[] { "Lane" + i, "LaneHelp" + i, "Action" + i }))
				.Concat(Enumerable.Range(1, 4).SelectMany(i => new[] { "State" + i, "ReviewerKind" + i }))
				.Concat(Enumerable.Range(0, 3).SelectMany(i => new[] { "Policy" + i, "SignatureLevel" + i }))
				.Concat(new[] { "ReviewsUnavailable", "WorkforceProRequired", "SeatRequired", "PermissionRequired", "SeparationOfDuties", "MembershipRequired", "ReviewNotFound",
					"ReviewClosed", "Conflict", "NoteRequired", "TextTooLong", "InvalidInput", "TooMany", "NothingSelected", "ChecklistNotFound", "ReviewerNotFound", "ReviewerNotSupported",
					"SignatureUnavailable", "SignatureRequired", "SignatureInvalid", "ProtectedDataRequired", "SubmitterOnly", "ReviewNotReturned", "CorrectionUnavailable",
					"SignatureStepUpRequired", "SignatureRefused" }.Select(c => "Error" + c))
				.Concat(new[] { "ApprovalStatement", "ApprovalSignatureAttestHelp", "ApprovalSignatureStepUpHelp", "SignAndApprove" });
			neutral.Keys.Should().Contain(used);
		}
	}
}
