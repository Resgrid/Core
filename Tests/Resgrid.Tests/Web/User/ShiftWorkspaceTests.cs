using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.ViewComponents;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Shifts workspace shell (shifts plan §5.2, SM2; agent W1): the workspace tabs by right and by the Shifts.Workspace flag (configuration
	/// pages fold into one Settings tab while it is on), the settings hub cards, the strings handed to the elements, every Shifts page showing
	/// the one workspace strip, the classic Shifts page on the workspace shell without the colored button row, the left navigation entry, and
	/// every workspace text key present in English.
	/// </summary>
	[TestFixture]
	public class ShiftWorkspaceTests
	{
		private static readonly Lazy<Dictionary<string, string>> English = new Lazy<Dictionary<string, string>>(() =>
			XDocument.Load(RepositoryFile("Core/Resgrid.Localization/Areas/User/ShiftWorkspace/ShiftWorkspace.en.resx")).Root!
				.Elements("data").ToDictionary(x => (string)x.Attribute("name"), x => (string)x.Element("value") ?? "", StringComparer.Ordinal));

		/// <summary>The English text, or the key itself when it is missing (so a test can see a missing key).</summary>
		private static string Text(string key) => English.Value.TryGetValue(key, out var value) ? value : key;

		private static List<string> Labels(ShiftWorkspaceAccess access, string active = null) =>
			ShiftWorkspaceTabsViewComponent.Build(access, active, "Shifts", Text).Tabs.Select(x => x.Controller + "/" + x.Action).ToList();

		private static ShiftWorkspaceAccess Everything(bool workspaceOn) => new ShiftWorkspaceAccess
		{
			WorkspaceOn = workspaceOn, IsDepartmentAdmin = true, CanCreateShift = true, IsSupervisor = true, HasApprovals = true, TimeOff = true,
			TradeLedger = true, Rotations = true, Availability = true, Callbacks = true, Recall = true, Coverage = true, LaborRules = true,
			DispatcherDesk = true, ShiftLogs = true, TimePay = true, Bids = true
		};

		// ---------------------------------------------------------------- tabs

		[Test]
		public void With_the_workspace_on_a_supervisor_gets_the_board_and_one_settings_tab()
		{
			var tabs = Labels(Everything(true));

			tabs.Should().StartWith(new[] { "ShiftWorkspace/Board", "ShiftSchedule/Calendar", "ShiftSchedule/Signups", "ShiftSchedule/MySchedule", "ShiftSchedule/Approvals" });
			tabs.Should().Contain(new[] { "Shifts/OnDuty", "Shifts/Index", "ShiftTimeOff/Index", "ShiftTradeLedger/Index", "ShiftCallbacks/Index", "ShiftRecall/Index",
				"ShiftAvailability/Index", "ShiftCoverage/Index", "DispatcherDesk/Index", "ShiftLogs/Index", "TimePay/Index", "ShiftBids/Index" });
			tabs.Last().Should().Be("ShiftWorkspace/Settings");
			tabs.Should().NotContain(new[] { "ShiftRotations/Index", "LaborRules/Index", "ShiftRosterSettings/Index", "Shifts/YourShifts", "ShiftNotifications/Mine" },
				"configuration pages live in the settings hub while the workspace is on");
		}

		[Test]
		public void With_the_workspace_on_a_member_gets_the_calendar_and_my_schedule_but_not_the_board()
		{
			var tabs = Labels(new ShiftWorkspaceAccess { WorkspaceOn = true });

			tabs.Should().Equal("ShiftSchedule/Calendar", "ShiftSchedule/Signups", "ShiftSchedule/MySchedule", "Shifts/OnDuty", "Shifts/Index", "ShiftWorkspace/Settings");
		}

		[Test]
		public void With_the_workspace_off_the_classic_pages_and_each_module_show()
		{
			var tabs = Labels(Everything(false));

			tabs.Should().StartWith(new[] { "Shifts/YourShifts", "Shifts/Approvals", "Shifts/OnDuty", "Shifts/Index" });
			tabs.Should().Contain(new[] { "ShiftRotations/Index", "LaborRules/Index", "ShiftNotifications/Mine", "ShiftRosterSettings/Index" });
			tabs.Should().NotContain(new[] { "ShiftWorkspace/Board", "ShiftSchedule/Calendar", "ShiftWorkspace/Settings" }, "the new pages wait for the flag");
		}

		[Test]
		public void Module_flags_hide_their_tabs()
		{
			var tabs = Labels(new ShiftWorkspaceAccess { WorkspaceOn = true, IsSupervisor = true });

			tabs.Should().NotContain(new[] { "ShiftTimeOff/Index", "ShiftTradeLedger/Index", "ShiftCallbacks/Index", "ShiftRecall/Index", "ShiftAvailability/Index",
				"ShiftCoverage/Index", "DispatcherDesk/Index", "ShiftLogs/Index", "TimePay/Index", "ShiftBids/Index", "ShiftSchedule/Approvals" });
		}

		[TestCase(ShiftWorkspaceTabKeys.Rotations)]
		[TestCase(ShiftWorkspaceTabKeys.LaborRules)]
		[TestCase(ShiftWorkspaceTabKeys.Sharing)]
		[TestCase(ShiftWorkspaceTabKeys.MyNotifications)]
		[TestCase(ShiftWorkspaceTabKeys.Templates)]
		[TestCase(ShiftWorkspaceTabKeys.Crews)]
		public void A_settings_page_highlights_the_settings_tab_while_the_workspace_is_on(string key)
		{
			var tabs = ShiftWorkspaceTabsViewComponent.Build(Everything(true), key, "Shifts", Text).Tabs;

			tabs.Should().ContainSingle(x => x.Active).Which.Action.Should().Be("Settings");
		}

		[Test]
		public void A_module_page_highlights_its_own_tab_and_the_label_names_the_strip()
		{
			var view = ShiftWorkspaceTabsViewComponent.Build(Everything(false), ShiftWorkspaceTabKeys.Rotations, "Rosters", Text);

			view.Label.Should().Be(Text("Ws.TabsLabel"));
			view.Tabs.Should().ContainSingle(x => x.Active).Which.Controller.Should().Be("ShiftRotations");
			view.Tabs.Single(x => x.Controller == "Shifts" && x.Action == "Index").Label.Should().Be("Rosters", "the department's own name for Shifts");
		}

		[Test]
		public void Every_tab_label_is_translated_text_not_a_key()
		{
			foreach (var on in new[] { true, false })
				ShiftWorkspaceTabsViewComponent.Build(Everything(on), null, "Shifts", Text).Tabs
					.Should().OnlyContain(x => !x.Label.StartsWith("Ws.", StringComparison.Ordinal), "every tab key exists in ShiftWorkspace.en.resx");
		}

		// ---------------------------------------------------------------- settings hub

		[Test]
		public void The_settings_hub_shows_department_rules_to_admins_only()
		{
			var admin = ShiftWorkspaceController.BuildSettings(new ShiftWorkspaceSettingsAccess { IsDepartmentAdmin = true, IsSupervisor = true, Rotations = true, LaborRules = true }, Text);
			var member = ShiftWorkspaceController.BuildSettings(new ShiftWorkspaceSettingsAccess(), Text);

			admin.Groups.SelectMany(x => x.Cards).Select(x => x.Controller + "/" + x.Action).Should().Contain(new[]
			{
				"ShiftWorkspace/Crews", "ShiftWorkspace/Templates", "Shifts/ShiftStaffing", "ShiftRotations/Index", "LaborRules/Index",
				"ShiftRosterSettings/Index", "ShiftStaffingAutomation/Index", "ShiftNotifications/Index", "ShiftNotifications/Mine", "ShiftSharing/Index"
			});
			member.Groups.SelectMany(x => x.Cards).Select(x => x.Controller + "/" + x.Action).Should().Equal(
				"ShiftWorkspace/Crews", "ShiftNotifications/Mine", "ShiftSharing/Index");
		}

		[Test]
		public void Every_settings_card_has_translated_title_and_help()
		{
			var hub = ShiftWorkspaceController.BuildSettings(new ShiftWorkspaceSettingsAccess { IsDepartmentAdmin = true, IsSupervisor = true, Rotations = true, LaborRules = true }, Text);

			hub.Groups.Select(x => x.Title).Should().OnlyContain(x => !x.StartsWith("Ws.", StringComparison.Ordinal));
			hub.Groups.SelectMany(x => x.Cards).Should().OnlyContain(x => !x.Title.StartsWith("Ws.", StringComparison.Ordinal) && !x.Help.StartsWith("Ws.", StringComparison.Ordinal));
			hub.Groups.SelectMany(x => x.Cards).Select(x => x.Id).Should().OnlyHaveUniqueItems();
		}

		[Test]
		public void Roster_change_kinds_and_states_have_text()
		{
			foreach (var kind in Enum.GetNames(typeof(RosterChangeKinds)))
				English.Value.Should().ContainKey("Ws.Change." + kind);
			foreach (var state in Enum.GetNames(typeof(RosterChangeItemStates)))
				English.Value.Should().ContainKey("Ws.State." + state);
		}

		// ---------------------------------------------------------------- strings and dates

		[Test]
		public void The_elements_get_only_their_prefixes()
		{
			var localizer = new Mock<IStringLocalizer>();
			localizer.Setup(x => x.GetAllStrings(true)).Returns(new[]
			{
				new LocalizedString("Board.Title", "Tableau"), new LocalizedString("Day.Title", "Jour"), new LocalizedString("Editor.Name", "Nom"),
				new LocalizedString("Crews.Title", "Équipages"), new LocalizedString("Ws.Tab.Board", "Tableau"), new LocalizedString("Calendar.Title", "Calendrier")
			});

			var strings = ShiftWorkspaceController.StringsFrom(localizer.Object, ShiftWorkspaceController.ElementPrefixes);

			strings.Keys.Should().BeEquivalentTo(new[] { "Board.Title", "Day.Title", "Editor.Name", "Crews.Title" });
			strings["Crews.Title"].Should().Be("Équipages");
		}

		[Test]
		public void A_broken_localizer_gives_no_strings_rather_than_an_error()
		{
			var localizer = new Mock<IStringLocalizer>();
			localizer.Setup(x => x.GetAllStrings(true)).Throws(new InvalidOperationException("resources missing"));

			ShiftWorkspaceController.StringsFrom(localizer.Object, ShiftWorkspaceController.ElementPrefixes).Should().BeEmpty();
		}

		[Test]
		public void Dates_are_department_calendar_days_in_iso_form_only()
		{
			ShiftWorkspaceController.TryParseDate("2026-12-07", out var date).Should().BeTrue();
			date.Should().Be(new DateTime(2026, 12, 7));
			ShiftWorkspaceController.TryParseDate("12/07/2026", out _).Should().BeFalse();
			ShiftWorkspaceController.TryParseDate(null, out _).Should().BeFalse();
		}

		// ---------------------------------------------------------------- views

		private static readonly string[] ModuleShells =
		{
			"ShiftRotations", "ShiftCallbacks", "ShiftRecall", "ShiftAvailability", "LaborRules", "ShiftCoverage", "ShiftTimeOff", "ShiftTradeLedger",
			"ShiftLogs", "TimePay", "ShiftBids", "ShiftNotifications", "ShiftSharing", "ShiftWorkspace"
		};

		[TestCaseSource(nameof(ModuleShells))]
		public void Every_shifts_shell_shows_the_workspace_strip_in_its_navigation_slot(string folder)
		{
			var shell = File.ReadAllText(RepositoryFile($"Web/Resgrid.Web/Areas/User/Views/{folder}/_Shell.cshtml"));

			var slot = Regex.Match(shell, @"rgw-module-navigation"">(?<slot>.*?)</div>", RegexOptions.Singleline);
			slot.Success.Should().BeTrue($"{folder}/_Shell has the module navigation slot");
			slot.Groups["slot"].Value.Should().Contain("Component.InvokeAsync(\"ShiftWorkspaceTabs\"", $"{folder} pages show the one Shifts workspace strip");
		}

		[TestCase("Board", "Board")]
		[TestCase("Day", "Board")]
		[TestCase("Editor", "Shifts")]
		[TestCase("Crews", "Crews")]
		[TestCase("Templates", "Templates")]
		[TestCase("Settings", "Settings")]
		public void Every_workspace_page_uses_the_workspace_shell_and_names_its_tab(string view, string tab)
		{
			var text = File.ReadAllText(RepositoryFile($"Web/Resgrid.Web/Areas/User/Views/ShiftWorkspace/{view}.cshtml"));

			text.Should().Contain("~/Areas/User/Views/ShiftWorkspace/_Shell.cshtml");
			text.Should().Contain($"ShiftWorkspaceTabKeys.{tab};");
			text.Should().NotContain("page-heading", "the shell draws the heading");
		}

		[TestCase("Index")]
		[TestCase("OnDuty")]
		[TestCase("YourShifts")]
		[TestCase("Approvals")]
		[TestCase("ShiftStaffing")]
		// SM2 W3 (SF-26 and the §5.2 shell): the trade pages, the static shift (Workshifts) pages, the dispatch desk pages and Shift options.
		[TestCase("RequestTrade")]
		[TestCase("ProcessTrade")]
		[TestCase("FinishTrade")]
		[TestCase("SignupSuccess")]
		[TestCase("ShiftOptions")]
		[TestCase("../Workshifts/New")]
		[TestCase("../Workshifts/Edit")]
		[TestCase("../Workshifts/ViewDay")]
		[TestCase("../Workshifts/DeleteShift")]
		[TestCase("../DispatcherDesk/Index")]
		[TestCase("../DispatcherDesk/Activity")]
		[TestCase("../DispatcherDesk/Breaks")]
		[TestCase("../DispatcherDesk/Settings")]
		public void The_classic_shifts_tab_pages_use_the_workspace_shell(string view)
		{
			var text = File.ReadAllText(RepositoryFile($"Web/Resgrid.Web/Areas/User/Views/Shifts/{view}.cshtml"));

			text.Should().Contain("~/Areas/User/Views/ShiftWorkspace/_Shell.cshtml");
			text.Should().Contain("ShiftWorkspaceTabKeys.");
			text.Should().NotContain("page-heading\"", "the shell draws the heading");
		}

		[Test]
		public void The_shifts_page_uses_the_workspace_shell_without_the_colored_button_row()
		{
			var index = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Shifts/Index.cshtml"));

			index.Should().Contain("~/Areas/User/Views/ShiftWorkspace/_Shell.cshtml");
			index.Should().NotContain("page-heading\"", "the shell draws the heading");
			var actions = Regex.Match(index, @"headerActions = @<text>(?<actions>.*?)</text>;", RegexOptions.Singleline);
			actions.Success.Should().BeTrue();
			actions.Groups["actions"].Value.Should().NotMatchRegex(@"btn-(success|info|warning|white)\b", "heading actions are primary or default buttons");
			actions.Groups["actions"].Value.Should().NotMatchRegex(@"<i\s+class=""fa", "heading actions are text only");
		}

		[Test]
		public void The_left_navigation_shifts_entry_is_labelled_as_shifts()
		{
			var nav = File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Shared/_Navigation.cshtml"));

			Regex.Matches(nav, @"data-i18n=""nav\.mapping""").Count.Should().Be(1, "only the Mapping entry is nav.mapping (SF-39)");
			nav.Should().Contain("asp-controller=\"@shiftsEntryController\"", "the Shifts entry opens the workspace while it is on");
		}

		[Test]
		public void Every_text_key_the_workspace_views_and_code_name_exists_in_english()
		{
			var files = Directory.EnumerateFiles(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/ShiftWorkspace"), "*.cshtml")
				.Concat(new[]
				{
					RepositoryFile("Web/Resgrid.Web/Areas/User/Controllers/ShiftWorkspaceController.cs"),
					RepositoryFile("Web/Resgrid.Web/ViewComponents/ShiftWorkspaceTabsViewComponent.cs"),
					RepositoryFile("Web/Resgrid.Web/ViewComponents/ShiftWorkspaceActionsViewComponent.cs"),
					RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Shifts/Index.cshtml"),
					RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Shifts/_DayPanels.cshtml"),
					RepositoryFile("Web/Resgrid.Web/Areas/User/Views/Shifts/ShiftOptions.cshtml")
				});
			var missing = new List<string>();

			foreach (var file in files)
			{
				var source = File.ReadAllText(file);
				foreach (System.Text.RegularExpressions.Match match in Regex.Matches(source, @"(?:text|workspaceText|_text|L)\[?\(?""(?<key>(?:Ws|Board|Day|Editor|Crews)\.[A-Za-z0-9.]+)""\)?\]?"))
				{
					var key = match.Groups["key"].Value;
					if (!key.EndsWith(".", StringComparison.Ordinal) && !English.Value.ContainsKey(key))
						missing.Add($"{Path.GetFileName(file)}: {key}");
				}
			}

			missing.Distinct().Should().BeEmpty();
		}

		private static string RepositoryFile(string relativePath)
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
