using System.Collections.Generic;
using System.IO;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Primitives;
using NUnit.Framework;
using Resgrid.Web.Areas.User.Models.Calls;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// A refused Add Archived Call post (a required custom field added after the form opened, a bad pin, the field policy) is shown
	/// again with its dispatch grids reloaded from the server. Without the posted selection every box came back unchecked, and a
	/// dispatcher who fixed the refused field and resubmitted saved the archived call without the units and people they had sent.
	/// </summary>
	[TestFixture]
	public class AddArchivedCallDispatchSelectionTests
	{
		[Test]
		public void FromForm_should_read_every_checked_dispatch_box()
		{
			var form = new FormCollection(new Dictionary<string, StringValues>
			{
				["dispatchUser_7d0f6c55-1b8a-4a51-9d39-0d1e3f2d6a11"] = "on",
				["dispatchGroup_12"] = "on",
				["dispatchRole_5"] = "on",
				["dispatchUnit_31"] = "on",
				["dispatchUnit_32"] = "on",
				["Call.Name"] = "Structure Fire",
				["linkedCall_9"] = "on"
			});

			var selection = PostedDispatchSelection.FromForm(form);

			selection.UserIds.Should().Equal(new[] { "7d0f6c55-1b8a-4a51-9d39-0d1e3f2d6a11" });
			selection.GroupIds.Should().Equal(new[] { 12 });
			selection.RoleIds.Should().Equal(new[] { 5 });
			selection.UnitIds.Should().Equal(new[] { 31, 32 });
		}

		[Test]
		public void FromForm_should_skip_keys_without_a_usable_id()
		{
			var form = new FormCollection(new Dictionary<string, StringValues>
			{
				["dispatchUser_"] = "on",
				["dispatchGroup_abc"] = "on",
				["dispatchRole_-3"] = "on",
				["dispatchUnit_0"] = "on",
				["dispatchUnit_99999999999"] = "on"
			});

			var selection = PostedDispatchSelection.FromForm(form);

			selection.UserIds.Should().BeEmpty();
			selection.GroupIds.Should().BeEmpty();
			selection.RoleIds.Should().BeEmpty();
			selection.UnitIds.Should().BeEmpty();
		}

		[Test]
		public void FromForm_should_return_an_empty_selection_for_no_form()
		{
			var selection = PostedDispatchSelection.FromForm(null);

			selection.UserIds.Should().BeEmpty();
			selection.UnitIds.Should().BeEmpty();
		}

		[Test]
		public void The_posted_selection_should_never_be_bound_from_the_form()
		{
			typeof(NewCallView).GetProperty(nameof(NewCallView.PostedDispatchSelection))!
				.GetCustomAttribute<BindNeverAttribute>().Should().NotBeNull("only the controller sets it, from the checked boxes");
		}

		[Test]
		public void The_archived_call_post_should_carry_the_selection_into_a_redisplayed_form()
		{
			var controller = Read("Areas", "User", "Controllers", "DispatchController.cs");
			var post = controller.Substring(controller.IndexOf("public async Task<IActionResult> AddArchivedCall(NewCallView model", System.StringComparison.Ordinal));
			var setAt = post.IndexOf("model.PostedDispatchSelection = PostedDispatchSelection.FromForm(collection);", System.StringComparison.Ordinal);

			setAt.Should().BeGreaterThan(-1);
			setAt.Should().BeLessThan(post.IndexOf("if (ModelState.IsValid)", System.StringComparison.Ordinal),
				"it is set before validation, so every refused post carries it");
		}

		[TestCase("dispatchUser_", "postedUsers")]
		[TestCase("dispatchGroup_", "postedGroups")]
		[TestCase("dispatchRole_", "postedRoles")]
		[TestCase("dispatchUnit_", "postedUnits")]
		public void The_page_should_check_the_posted_boxes_again_as_its_grids_load(string prefix, string postedSet)
		{
			var view = Read("Areas", "User", "Views", "Dispatch", "AddArchivedCall.cshtml");
			var script = Read("wwwroot", "js", "app", "internal", "dispatch", "resgrid.dispatch.addArchivedCall.js");

			view.Should().Contain("var postedDispatchSelection = ");
			view.IndexOf("var postedDispatchSelection = ", System.StringComparison.Ordinal).Should()
				.BeLessThan(view.IndexOf("resgrid.dispatch.addArchivedCall.js", System.StringComparison.Ordinal), "the script reads it while it loads");
			script.Should().Contain($"dispatchCheckbox('{prefix}', {postedSet}, data)");
			script.Should().NotContain($"'<input type=\"checkbox\" id=\"{prefix}'+data", "every grid renders its boxes through dispatchCheckbox");
		}

		[TestCase("UserPrefix", "UserIds", "dispatchUser_")]
		[TestCase("GroupPrefix", "GroupIds", "dispatchGroup_")]
		[TestCase("RolePrefix", "RoleIds", "dispatchRole_")]
		[TestCase("UnitPrefix", "UnitIds", "dispatchUnit_")]
		public void The_page_should_post_the_selection_until_each_grid_has_loaded(string prefixConstant, string ids, string prefix)
		{
			// The grids load by Ajax: a resubmit before one has drawn its rows would otherwise leave its restored boxes out.
			var view = Read("Areas", "User", "Views", "Dispatch", "AddArchivedCall.cshtml");
			var script = Read("wwwroot", "js", "app", "internal", "dispatch", "resgrid.dispatch.addArchivedCall.js");

			var inputs = view.Substring(view.IndexOf("<div id=\"postedDispatchSelectionInputs\">", System.StringComparison.Ordinal));
			inputs = inputs.Substring(0, inputs.IndexOf("</div>", System.StringComparison.Ordinal));
			inputs.Should().Contain($"Model.PostedDispatchSelection.{ids}");
			inputs.Should().Contain($"<input type=\"hidden\" name=\"@(Resgrid.Web.Areas.User.Models.Calls.PostedDispatchSelection.{prefixConstant} + ");
			view.IndexOf("id=\"postedDispatchSelectionInputs\"", System.StringComparison.Ordinal).Should()
				.BeLessThan(view.IndexOf("</form>", System.StringComparison.Ordinal), "the inputs are posted with the form");

			// Once the grid has drawn its rows its own boxes carry the choice, so unticking one sticks.
			script.Should().Contain($"initComplete: function () {{ releasePostedInputs('{prefix}'); }}");
			script.Should().Contain("$('#postedDispatchSelectionInputs input[type=\"hidden\"]')");
		}

		private static string Read(params string[] parts)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			Assert.That(directory, Is.Not.Null, "the repository root should be locatable from the test directory");
			return File.ReadAllText(Path.Combine(directory!.FullName, "Web", "Resgrid.Web", Path.Combine(parts)));
		}
	}
}
