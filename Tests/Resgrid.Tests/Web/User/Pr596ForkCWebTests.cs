using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #596 review, web pages (fork C): the task board's empty page still leads back (CR61), the task page's conceal hook only follows a path on
	/// this site (CodeQL "DOM text reinterpreted as HTML" on tasks.js), and the staffing schedule mutations are antiforgery-validated like the
	/// scheduled-report ones beside them (CodeQL "missing CSRF token validation" on ProfileController).
	/// </summary>
	[TestFixture]
	public sealed class Pr596ForkCWebTests
	{
		private static string RepositoryFile(string relative)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return Path.Combine(directory!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
		}

		[Test]
		public void An_empty_board_page_past_the_first_still_offers_previous()
		{
			var board = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Tasks/Board.cshtml"));

			var empty = Regex.Match(board, @"@if \(Model\.Page\.Items\.Count == 0\)\s*\{(?<body>.*?)\n            \}\s*else", RegexOptions.Singleline);
			empty.Success.Should().BeTrue();
			empty.Groups["body"].Value.Should().Contain("@if (Model.HasPrevious)").And.Contain("asp-route-page=\"@previousPage\"").And.Contain("localizer[\"Previous\"]");
			board.Should().Contain("var previousPage = Math.Max(0, Math.Min(filter.Page - 1, lastPage));", "Previous from past the end lands on the last page with rows");
			board.Should().NotContain("asp-route-page=\"@(filter.Page - 1)\"");
		}

		[Test]
		public void The_task_page_conceal_hook_only_follows_a_same_origin_path()
		{
			var script = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/wwwroot/js/app/internal/tasks/tasks.js"));

			script.Should().Contain("function sameOriginPath(value)");
			script.Should().Contain("parsed.origin !== window.location.origin", "anything that parses to another origin is ignored");
			script.Should().Contain("value.charAt(1) === '/' || value.charAt(1) === '\\\\'", "protocol-relative forms are refused before parsing");
			script.Should().Contain("var path = sameOriginPath(page.getAttribute('data-task-conceal'));");
			// PR #599 round 2: the reveal module's shared helper follows the path (or holds unsaved input); it gets only the checked path.
			script.Should().Contain("concealServerContent({ hold: page, withheldUrl: path })");
			script.Should().NotContain("window.location.replace(url)", "the raw attribute is never navigated to");
			script.Should().NotContain("withheldUrl: url");
		}

		[TestCase(nameof(ProfileController.ActivateSchedule))]
		[TestCase(nameof(ProfileController.DeactivateSchedule))]
		[TestCase(nameof(ProfileController.DeleteSchedule))]
		public void Staffing_schedule_mutations_require_post_csrf_and_profile_update(string action)
		{
			var method = typeof(ProfileController).GetMethod(action, new[] { typeof(int), typeof(CancellationToken) });
			method.Should().NotBeNull();
			method.GetCustomAttribute<HttpPostAttribute>().Should().NotBeNull();
			method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>().Should().NotBeNull("the session cookie authenticates these posts");
			method.GetCustomAttributes<AuthorizeAttribute>().Should().Contain(a => a.Policy == ResgridResources.Profile_Update);
		}

		[Test]
		public void The_schedule_page_posts_its_antiforgery_token_with_each_mutation()
		{
			var view = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Profile/ViewSchedules.cshtml"));
			var script = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/wwwroot/js/app/internal/profile/resgrid.profile.schedule.js"));

			view.Should().Contain("<form id=\"schedule-antiforgery\" hidden>@Html.AntiForgeryToken()</form>");
			script.Should().Contain("__RequestVerificationToken: $('#schedule-antiforgery input[name=\"__RequestVerificationToken\"]').val()");
			Regex.Matches(script, @"data: mutation\(scheduleId\)").Count.Should().Be(3, "activate, deactivate and delete each carry it");
			script.Should().NotContain("?scheduleId=");
		}
	}
}
