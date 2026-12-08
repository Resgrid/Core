using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Web.ViewComponents;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Shifts SM2 W3 shell coverage (shifts plan §5.2): the Approvals tab's pending count, "my shifts" pages naming one tab in both
	/// flag states, the workspace header actions (each gated) and the header menu markup.
	/// </summary>
	[TestFixture]
	public class ShiftWorkspaceShellCoverageTests
	{
		private static string Text(string key) => key == "Ws.Tab.PendingCount" ? "{0} waiting" : key;

		[Test]
		public void the_approvals_tab_carries_the_pending_count_in_both_flag_states()
		{
			foreach (var on in new[] { true, false })
			{
				var tabs = ShiftWorkspaceTabsViewComponent.Build(new ShiftWorkspaceAccess { WorkspaceOn = on, HasApprovals = true, PendingApprovals = 3 }, null, "Shifts", Text).Tabs;
				var approvals = tabs.Single(x => x.Action == "Approvals");
				approvals.Count.Should().Be(3);
				approvals.CountLabel.Should().Be("3 waiting");
				tabs.Where(x => x.Action != "Approvals").Should().OnlyContain(x => x.Count == null, "only Approvals carries a count");
			}

			var none = ShiftWorkspaceTabsViewComponent.Build(new ShiftWorkspaceAccess { WorkspaceOn = true, HasApprovals = true }, null, "Shifts", Text).Tabs;
			none.Single(x => x.Action == "Approvals").Count.Should().BeNull("nothing waiting shows no badge");
		}

		[Test]
		public void my_shifts_pages_highlight_my_schedule_or_your_shifts_by_the_flag()
		{
			var on = ShiftWorkspaceTabsViewComponent.Build(new ShiftWorkspaceAccess { WorkspaceOn = true }, ShiftWorkspaceTabKeys.YourShifts, "Shifts", Text).Tabs;
			on.Single(x => x.Active).Action.Should().Be("MySchedule");

			var off = ShiftWorkspaceTabsViewComponent.Build(new ShiftWorkspaceAccess { WorkspaceOn = false }, ShiftWorkspaceTabKeys.MySchedule, "Shifts", Text).Tabs;
			off.Single(x => x.Active).Action.Should().Be("YourShifts");
		}

		[Test]
		public void the_dispatch_desk_pages_highlight_the_dispatch_desk_tab()
		{
			var tabs = ShiftWorkspaceTabsViewComponent.Build(new ShiftWorkspaceAccess { WorkspaceOn = true, DispatcherDesk = true }, ShiftWorkspaceTabKeys.DispatcherDesk, "Shifts", Text).Tabs;
			tabs.Single(x => x.Active).Controller.Should().Be("DispatcherDesk");
		}

		[Test]
		public void the_header_actions_are_the_section_5_2_set_in_order_when_everything_is_allowed()
		{
			var actions = ShiftWorkspaceActionsViewComponent.Build(new ShiftWorkspaceActionAccess
			{
				WorkspaceOn = true, CanCreateShift = true, CanManageRotations = true, TimeOff = true, CanPrintRoster = true, CanStartCallback = true
			}, key => key);

			actions.Select(x => x.Label).Should().Equal("Ws.Actions.NewShift", "Ws.Actions.NewRotation", "Ws.Actions.RequestTimeOff", "Ws.Actions.PrintRoster", "Ws.Actions.StartCallback");
			actions.Select(x => x.Controller + "/" + x.Action).Should().Equal("ShiftWorkspace/Editor", "ShiftRotations/Pattern", "ShiftTimeOff/New", "ShiftSharing/DayRoster", "ShiftCallbacks/New");
			actions.Select(x => x.Id).Should().OnlyHaveUniqueItems();
		}

		[Test]
		public void each_header_action_is_gated()
		{
			ShiftWorkspaceActionsViewComponent.Build(new ShiftWorkspaceActionAccess { WorkspaceOn = true }, key => key).Should().BeEmpty("a member with nothing on starts nothing");
			ShiftWorkspaceActionsViewComponent.Build(null, key => key).Should().BeEmpty();

			ShiftWorkspaceActionsViewComponent.Build(new ShiftWorkspaceActionAccess { TimeOff = true }, key => key).Select(x => x.Id).Should().Equal("shiftActionRequestTimeOff");
			ShiftWorkspaceActionsViewComponent.Build(new ShiftWorkspaceActionAccess { CanStartCallback = true }, key => key).Select(x => x.Id).Should().Equal("shiftActionStartCallback");
			ShiftWorkspaceActionsViewComponent.Build(new ShiftWorkspaceActionAccess { CanManageRotations = true }, key => key).Select(x => x.Id).Should().Equal("shiftActionNewRotation");
			ShiftWorkspaceActionsViewComponent.Build(new ShiftWorkspaceActionAccess { CanPrintRoster = true }, key => key).Select(x => x.Id).Should().Equal("shiftActionPrintRoster");

			// New shift: the workspace editor with the flag on, the classic page with it off.
			var off = ShiftWorkspaceActionsViewComponent.Build(new ShiftWorkspaceActionAccess { WorkspaceOn = false, CanCreateShift = true }, key => key).Single();
			(off.Controller + "/" + off.Action).Should().Be("Shifts/NewShift");
		}

		[Test]
		public void the_shell_renders_the_page_actions_then_one_text_only_menu()
		{
			var shell = Read("Web/Resgrid.Web/Areas/User/Views/ShiftWorkspace/_Shell.cshtml");
			shell.Should().Contain("Component.InvokeAsync(\"ShiftWorkspaceActions\")");
			shell.IndexOf("@pageActions(null)", StringComparison.Ordinal).Should().BeLessThan(shell.IndexOf("@moduleMenu", StringComparison.Ordinal));
			shell.Should().NotContain("Html.Raw");

			var menu = Read("Web/Resgrid.Web/Areas/User/Views/ShiftWorkspace/_HeaderMenu.cshtml");
			menu.Should().NotMatchRegex(@"<i\s+class=""(fa|glyphicon)\b", "heading actions are text only");
			menu.Should().NotMatchRegex(@"btn-(success|info|warning|white|danger)\b", "heading actions are default buttons");
			menu.Should().Contain("aria-haspopup=\"true\"").And.Contain("aria-labelledby=\"shiftWorkspaceActionsButton\"");
		}

		[Test]
		public void the_module_tab_badge_is_hidden_from_screen_readers_and_announced_with_its_label()
		{
			var tabs = Read("Web/Resgrid.Web/Areas/User/Views/Shared/_ModuleTabs.cshtml");
			Regex.Matches(tabs, @"<span class=""badge rgw-tab-count"" aria-hidden=""true"">@tab.Count</span><span class=""sr-only"">@tab.CountLabel</span>").Count
				.Should().Be(2, "links and POST buttons both show the count");
		}

		[TestCase("Workshifts/New.cshtml")]
		[TestCase("Workshifts/Edit.cshtml")]
		[TestCase("Workshifts/ViewDay.cshtml")]
		[TestCase("Workshifts/DeleteShift.cshtml")]
		[TestCase("DispatcherDesk/Index.cshtml")]
		[TestCase("DispatcherDesk/Activity.cshtml")]
		[TestCase("DispatcherDesk/Breaks.cshtml")]
		[TestCase("DispatcherDesk/Settings.cshtml")]
		[TestCase("Shifts/RequestTrade.cshtml")]
		[TestCase("Shifts/ProcessTrade.cshtml")]
		[TestCase("Shifts/FinishTrade.cshtml")]
		[TestCase("Shifts/SignupSuccess.cshtml")]
		[TestCase("Shifts/ShiftOptions.cshtml")]
		public void shell_pages_name_their_tab_and_keep_heading_actions_plain(string view)
		{
			var text = Read("Web/Resgrid.Web/Areas/User/Views/" + view);
			text.Should().Contain("~/Areas/User/Views/ShiftWorkspace/_Shell.cshtml").And.Contain("ShiftWorkspaceTabKeys.");
			text.Should().NotContain("page-heading\"");

			var actions = Regex.Match(text, @"headerActions = @<text>(?<actions>.*?)</text>;", RegexOptions.Singleline);
			if (actions.Success)
			{
				actions.Groups["actions"].Value.Should().NotMatchRegex(@"btn-(success|info|warning|white|danger)\b", "heading actions are primary or default buttons");
				actions.Groups["actions"].Value.Should().NotMatchRegex(@"<i\s+class=""fa", "heading actions are text only");
			}
		}

		private static string Read(string relativePath)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return File.ReadAllText(Path.Combine(directory!.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar)));
		}
	}
}
