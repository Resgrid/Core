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
using Resgrid.Web.Areas.User.Models.ShiftLogs;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Workforce Pro SM12 shift log review on the web (shifts plan §11.5, §11.6): "Mark reviewed" reaches the service with the log and the revision
	/// shown and comes back to the log with a message, a refusal is a flashed message on the page the form came from, the list's "awaiting review"
	/// filter is the review queue (the "My reviews" lane's full list), every POST is antiforgery-protected, the log page gates the button on
	/// Can.CanMarkReviewed and the review strings are complete in every locale.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ShiftLogsControllerTests
	{
		private const int DepartmentId = 41;
		private const string Me = "me-1";
		private const string LogId = "3f2b0c9e-6a1d-4c55-9f0e-1d2c3b4a5f60";

		private Dictionary<Type, Mock> _mocks;
		private DefaultHttpContext _http;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			M<IStringLocalizer<Resgrid.Localization.Areas.User.ShiftLogs.ShiftLogs>>().Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			M<IWorkforceProAccessService>().Setup(x => x.GetAccessAsync(DepartmentId)).ReturnsAsync(new WorkforceProAccess
			{
				DepartmentId = DepartmentId, Offered = true, State = WorkforceProSubscriptionStates.Active, SeatHolderUserIds = new HashSet<string> { Me }
			});
			M<IShiftLogService>().Setup(x => x.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(new ShiftLogModuleAccess
			{
				Offered = true, Writable = true, HoldsSeat = true, IsManager = true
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

		private ShiftLogsController Build(string method = "GET", string referer = null)
		{
			var constructor = typeof(ShiftLogsController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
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

			var controller = (ShiftLogsController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = _http };
			controller.TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>());
			controller.ViewData["DepartmentTime"] = new DepartmentTime(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			return controller;
		}

		private async Task<IActionResult> Run(ShiftLogsController controller, string action, Func<Task<IActionResult>> body)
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

		[Test]
		public async Task Mark_reviewed_sends_the_log_and_the_revision_shown_and_returns_to_the_log_with_a_message()
		{
			M<IShiftLogService>().Setup(x => x.MarkReviewedAsync(It.IsAny<DepartmentTaskActor>(), LogId, 4)).ReturnsAsync(new ShiftLogDetail());
			var controller = Build("POST");

			var result = await Run(controller, "MarkReviewed", () => controller.MarkReviewed(LogId, 4));

			var redirect = result.Should().BeOfType<RedirectToActionResult>().Subject;
			redirect.ActionName.Should().Be("View");
			redirect.RouteValues["id"].Should().Be(LogId);
			controller.TempData[ShiftLogsController.MessageKey].Should().Be("LogReviewedMessage");
			M<IShiftLogService>().Verify(x => x.MarkReviewedAsync(It.Is<DepartmentTaskActor>(a => a.DepartmentId == DepartmentId && a.UserId == Me && a.UserAgent == "browser-test"), LogId, 4), Times.Once);
		}

		[TestCase(403, "SeparationOfDuties")]
		[TestCase(409, "AlreadyReviewed")]
		[TestCase(409, "Conflict")]
		public async Task A_refused_review_flashes_its_message_on_the_log_page(int status, string code)
		{
			M<IShiftLogService>().Setup(x => x.MarkReviewedAsync(It.IsAny<DepartmentTaskActor>(), LogId, 4)).ThrowsAsync(new ShiftLogException(status, code));
			var controller = Build("POST", "https://resgrid.test/User/ShiftLogs/View/" + LogId);

			var result = await Run(controller, "MarkReviewed", () => controller.MarkReviewed(LogId, 4));

			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/User/ShiftLogs/View/" + LogId);
			controller.TempData[ShiftLogsController.ErrorKey].Should().Be("Error" + code);
		}

		[Test]
		public async Task The_awaiting_review_filter_lists_the_review_queue_instead_of_the_anchors_logs()
		{
			var waiting = new ShiftLogSummary { Id = LogId, GroupName = "Station 1", FinalizedOn = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc) };
			M<IShiftLogService>().Setup(x => x.ListAwaitingReviewAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>())).ReturnsAsync(new ShiftLogReviewQueue { Count = 7, Logs = { waiting } });
			var controller = Build();

			var result = await Run(controller, "Index", () => controller.Index(null, ShiftLogRules.AwaitingReviewFilter));

			var model = (ShiftLogIndexView)result.Should().BeOfType<ViewResult>().Subject.Model;
			model.AwaitingReview.Should().BeTrue();
			model.AwaitingReviewCount.Should().Be(7);
			model.Logs.Should().Equal(waiting);
			model.Anchors.Should().BeEmpty();
			M<IShiftLogService>().Verify(x => x.ListAwaitingReviewAsync(It.Is<DepartmentTaskActor>(a => a.UserId == Me), ShiftLogRules.MaxReviewQueue), Times.Once);
			M<IShiftLogService>().Verify(x => x.ListLogsAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);

			// A member who reviews no logs gets an empty list, not an error.
			M<IShiftLogService>().Setup(x => x.ListAwaitingReviewAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>())).ReturnsAsync((ShiftLogReviewQueue)null);
			controller = Build();
			model = (ShiftLogIndexView)((ViewResult)await Run(controller, "Index", () => controller.Index(null, "AWAITING-REVIEW"))).Model;
			model.AwaitingReview.Should().BeTrue();
			model.Logs.Should().BeEmpty();
			model.AwaitingReviewCount.Should().Be(0);

			// Without the filter: the anchors' logs as before.
			M<IShiftLogService>().Setup(x => x.ListLogsAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(new List<ShiftLogSummary>());
			M<IShiftLogService>().Setup(x => x.ListAnchorsAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(new List<ShiftLogAnchorView>());
			controller = Build();
			model = (ShiftLogIndexView)((ViewResult)await Run(controller, "Index", () => controller.Index())).Model;
			model.AwaitingReview.Should().BeFalse();
			M<IShiftLogService>().Verify(x => x.ListLogsAsync(It.IsAny<DepartmentTaskActor>(), null, It.IsAny<int>()), Times.Once);
		}

		[Test]
		public void Every_post_is_antiforgery_protected()
		{
			var posts = typeof(ShiftLogsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
				.Where(m => m.GetCustomAttributes<HttpPostAttribute>().Any()).ToList();
			posts.Select(m => m.Name).Should().Contain("MarkReviewed");
			posts.Should().OnlyContain(m => m.GetCustomAttributes<ValidateAntiForgeryTokenAttribute>().Any());
		}

		[Test]
		public void Only_a_member_who_may_review_sees_the_awaiting_review_section()
		{
			new ShiftLogModuleAccess { Offered = true, Writable = true, HoldsSeat = true, IsManager = true }.CanReview.Should().BeTrue();
			new ShiftLogModuleAccess { Offered = true, Writable = true, HoldsSeat = false, IsManager = true }.CanReview.Should().BeFalse("D33: no seat");
			new ShiftLogModuleAccess { Offered = true, ReadOnly = true, HoldsSeat = true, IsManager = true }.CanReview.Should().BeFalse("read-only after a lapse");
			new ShiftLogModuleAccess { Offered = true, Writable = true, HoldsSeat = true, IsManager = false }.CanReview.Should().BeFalse("not a manager");

			var shell = System.IO.File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/ShiftLogs/_Shell.cshtml"));
			shell.Should().MatchRegex(@"if \(access\.CanReview\)\s*\{[^}]*""AwaitingReview""[^}]*AwaitingReviewFilter", "the section strip links the filter for reviewers only");
		}

		[Test]
		public void The_log_page_posts_mark_reviewed_with_the_revision_only_when_the_log_may_be_reviewed_and_shows_who_reviewed()
		{
			var page = System.IO.File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/ShiftLogs/Detail.cshtml"));
			var form = Regex.Match(page, @"@if \(can\.CanMarkReviewed\)\s*\{(?<body>.*?)</form>", RegexOptions.Singleline);
			form.Success.Should().BeTrue("the button is gated on Can.CanMarkReviewed");
			form.Groups["body"].Value.Should().Contain("asp-action=\"MarkReviewed\"").And.Contain("method=\"post\"").And.Contain("name=\"revision\" value=\"@log.Revision\"");
			page.Should().Contain("localizer[\"ReviewedBy\"]").And.Contain("log.ReviewedByUserId").And.Contain("log.ReviewedOn");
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
		public void The_review_strings_are_in_every_locale_with_the_same_placeholders()
		{
			Dictionary<string, string> Load(string suffix) => XDocument.Load(RepositoryFile($"Core/Resgrid.Localization/Areas/User/ShiftLogs/ShiftLogs{suffix}.resx")).Root!.Elements("data")
				.ToDictionary(x => (string)x.Attribute("name"), x => (string)x.Element("value"));
			var keys = new[]
			{
				"AwaitingReview", "AwaitingReviewSubtitle", "NoneAwaitingReview", "FinalizedOn", "Review", "ReviewedBy", "NotReviewed", "MarkReviewed", "MarkReviewedHelp",
				"LogReviewedMessage", "ErrorAlreadyReviewed", "ErrorSeparationOfDuties"
			};
			var neutral = Load(string.Empty);
			foreach (var suffix in new[] { "", ".en", ".ar", ".de", ".el", ".es", ".fr", ".it", ".pl", ".sv", ".uk" })
			{
				var values = Load(suffix);
				foreach (var key in keys)
				{
					values.Should().ContainKey(key, $"ShiftLogs{suffix} {key}");
					values[key].Should().NotBeNullOrWhiteSpace($"ShiftLogs{suffix} {key}");
					Regex.Matches(values[key], @"\{\d\}").Select(m => m.Value).OrderBy(v => v).Should().Equal(Regex.Matches(neutral[key], @"\{\d\}").Select(m => m.Value).OrderBy(v => v), $"ShiftLogs{suffix} {key}");
				}
			}
		}
	}
}
