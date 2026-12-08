using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using Resgrid.Web.Controllers;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// The cookie scheme redirects every challenge to LoginPath and every Forbid() to AccessDeniedPath. When one of
	/// those names an action that does not exist, the redirect ends on a bare 404 ("/Public/Forbidden/" did, for
	/// every refused Records action), so each configured path has to resolve to a real controller action.
	/// </summary>
	[TestFixture]
	public class CookieAuthenticationPathsTests
	{
		[TestCase("LoginPath")]
		[TestCase("AccessDeniedPath")]
		public void Configured_path_resolves_to_a_controller_action(string option)
		{
			var startup = File.ReadAllText(FindRepositoryFile("Web/Resgrid.Web/Startup.cs"));
			var match = Regex.Match(startup, option + @"\s*=\s*new PathString\(""/(?<controller>\w+)/(?<action>\w+)/?""\)");
			match.Success.Should().BeTrue($"Startup.cs should set the cookie {option} to a /Controller/Action path");

			var controller = typeof(PublicController).Assembly.GetTypes()
				.SingleOrDefault(t => t.Namespace == typeof(PublicController).Namespace && t.Name == match.Groups["controller"].Value + "Controller");
			controller.Should().NotBeNull($"{option} names the {match.Groups["controller"].Value} controller");
			controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
				.Should().Contain(m => m.Name == match.Groups["action"].Value, $"{option} names the {match.Groups["action"].Value} action");
		}

		[Test]
		public void Forbidden_renders_the_permissions_page_as_403()
		{
			var result = new PublicController().Forbidden().Should().BeOfType<ViewResult>().Subject;

			result.StatusCode.Should().Be(403);
			File.Exists(FindRepositoryFile($"Web/Resgrid.Web/Views/Shared/{result.ViewName}.cshtml")).Should().BeTrue();
		}

		/// <summary>
		/// The error and permissions pages have no app menu. A user still signed in who sees a lone "Sign In" button believes
		/// the app logged them out (a failed group delete, reported 2026-12, was described that way). Sign In belongs to
		/// signed-out visitors only; a signed-in user is told so and offered the dashboard. The dashboard sits behind the
		/// Department_View policy, so it is offered only to an identity holding that claim; one without it (no department
		/// membership) gets Sign Out rather than a link that brings it straight back to the permissions page.
		/// </summary>
		[TestCase("Error")]
		[TestCase("Unauthorized")]
		public void Bare_error_pages_offer_sign_in_only_to_signed_out_visitors(string view)
		{
			var markup = File.ReadAllText(FindRepositoryFile($"Web/Resgrid.Web/Views/Shared/{view}.cshtml"));

			var links = Regex.Match(markup,
				@"@if \(User\?\.Identity\?\.IsAuthenticated == true && User\.HasClaim\(Resgrid\.Providers\.Claims\.ResgridClaimTypes\.Resources\.Department, Resgrid\.Providers\.Claims\.ResgridClaimTypes\.Actions\.View\)\)\s*\{(?<dashboard>.*?)\}"
				+ @"\s*else if \(User\?\.Identity\?\.IsAuthenticated == true\)\s*\{(?<signedIn>.*?)\}\s*else\s*\{(?<signedOut>.*?)\}",
				RegexOptions.Singleline);
			links.Success.Should().BeTrue($"{view}.cshtml should choose its links by whether the user is signed in and may open the dashboard");

			links.Groups["dashboard"].Value.Should().Contain(@"asp-action=""Dashboard""").And.NotContain("LogOn");
			links.Groups["signedIn"].Value.Should().Contain(@"asp-controller=""Account"" asp-action=""LogOff""").And.NotContain("Dashboard").And.NotContain("LogOn");
			links.Groups["signedOut"].Value.Should().Contain(@"asp-action=""LogOn""");
			Regex.Matches(markup, @"asp-action=""LogOn""").Count.Should().Be(1, "the sign-in link lives only in the signed-out branch");
			Regex.Matches(markup, @"asp-action=""Dashboard""").Count.Should().Be(1, "the dashboard link lives only in the branch that holds its claim");
			markup.Should().Contain("You are still signed in.");

			// The claim the page checks is the one the dashboard's policy requires.
			File.ReadAllText(FindRepositoryFile("Web/Resgrid.Web/Startup.cs")).Should().Contain(
				"options.AddPolicy(ResgridResources.Department_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.View));");
		}

		private static string FindRepositoryFile(string relativePath)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);

			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			if (directory == null)
				throw new InvalidOperationException("Unable to locate the repository root.");

			return Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
		}
	}
}
