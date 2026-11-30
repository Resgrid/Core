using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #596 review round 2 (CodeQL "missing CSRF token validation" on ConnectController.Profile and AddPost): both cookie-authenticated
	/// POSTs validate the antiforgery token, and the forms that post them already carry it, so the attribute refuses only forged posts.
	/// </summary>
	[TestFixture]
	public sealed class Pr596Round2ConnectTests
	{
		private static string RepositoryFile(string relative)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return Path.Combine(directory!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
		}

		[TestCase(nameof(ConnectController.Profile), "Web/Resgrid.Web/Areas/User/Views/Connect/Profile.cshtml")]
		[TestCase(nameof(ConnectController.AddPost), "Web/Resgrid.Web/Areas/User/Views/Connect/AddPost.cshtml")]
		public void Connect_posts_validate_the_antiforgery_token_their_form_sends(string action, string view)
		{
			var post = typeof(ConnectController).GetMethods(BindingFlags.Public | BindingFlags.Instance)
				.Single(m => m.Name == action && m.GetCustomAttribute<HttpPostAttribute>() != null);
			post.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>().Should().NotBeNull("the session cookie authenticates this post");

			var markup = File.ReadAllText(RepositoryFile(view));
			markup.Should().Contain($"asp-controller=\"Connect\" asp-action=\"{action}\"").And.Contain("@Html.AntiForgeryToken()");
		}

		[Test]
		public void The_department_logo_has_alternative_text()
		{
			var markup = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Connect/Profile.cshtml"));
			markup.Should().Contain("src=\"@Model.ImageUrl\" alt=\"@Model.Department?.Name\"");
		}
	}
}
