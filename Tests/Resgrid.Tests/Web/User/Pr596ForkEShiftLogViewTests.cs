using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using NUnit.Framework;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #596 review (fork E), source guards on the Razor views (as ShiftLogsControllerTests does): a withheld activity digest and an empty
	/// restricted task cell render nothing of their content, the logs list shows logs whose anchor is not listed, the grace date is the
	/// department's local date, and the new strings are in every locale.
	/// </summary>
	[TestFixture]
	public class Pr596ForkEShiftLogViewTests
	{
		private static string RepositoryFile(string relative)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return Path.Combine(directory!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
		}

		private static string Read(string relative) => File.ReadAllText(RepositoryFile(relative));

		[Test]
		public void Pr596_a_withheld_activity_digest_renders_the_sentinel_and_never_reads_its_display()
		{
			var view = Read("Web/Resgrid.Web/Areas/User/Views/Records/_DefinitionFields.cshtml");
			var branch = Regex.Match(view, @"case RmsFieldType\.ActivityDigest:(?<body>.*?)break;", RegexOptions.Singleline);
			branch.Success.Should().BeTrue();
			var body = branch.Groups["body"].Value;
			body.Should().Contain("template || withheld ? null : Model.Values?.Scalar(field.Key)", "a withheld field's cell is never read");
			body.Should().Contain("localizer[\"WithheldField\"]");
			body.IndexOf("WithheldField").Should().BeLessThan(body.IndexOf("computed?.Display"), "the withheld guard comes before the display");
		}

		[Test]
		public void Pr596_an_empty_restricted_task_cell_resolves_no_task_for_a_viewer_without_restricted_access()
		{
			var view = Read("Web/Resgrid.Web/Areas/User/Views/Records/_DefinitionValues.cshtml");
			var taskOf = Regex.Match(view, @"DepartmentTaskSummary TaskOf\(RecordValueCell c\)\s*\{(?<body>.*?)\n\s*\}", RegexOptions.Singleline);
			taskOf.Success.Should().BeTrue();
			var body = taskOf.Groups["body"].Value;
			var guard = body.IndexOf("c.Classification == RmsFieldClassification.Restricted && !Model.CanViewRestricted");
			guard.Should().BeGreaterThan(0);
			guard.Should().BeLessThan(body.IndexOf("RowTasks"), "the restricted guard comes before the row's task lookup");
		}

		[Test]
		public void Pr596_the_logs_list_shows_visible_logs_whose_anchor_is_not_listed()
		{
			var view = Read("Web/Resgrid.Web/Areas/User/Views/ShiftLogs/Index.cshtml");
			view.Should().Contain("!anchors.ContainsKey(l.AnchorId)");
			view.Should().Contain("id=\"shift-logs-other\"").And.Contain("localizer[\"OtherLogs\"]").And.Contain("asp-action=\"View\"");
			var other = view.Substring(view.IndexOf("id=\"shift-logs-other\""));
			other.Should().NotContain("OpenCurrent", "anchor controls stay with the anchors the member may manage");
		}

		[Test]
		public void Pr596_the_grace_date_is_the_departments_local_date()
		{
			var shell = Read("Web/Resgrid.Web/Areas/User/Views/ShiftLogs/_Shell.cshtml");
			shell.Should().Contain("DepartmentTime.From(ViewData).Local(shell.GraceEndsUtc.Value).ToString(\"D\"");
			shell.Should().NotContain("shell.GraceEndsUtc.Value.ToString(");
		}

		[Test]
		public void Pr596_the_new_shift_log_strings_are_in_every_locale()
		{
			Dictionary<string, string> Load(string suffix) => XDocument.Load(RepositoryFile($"Core/Resgrid.Localization/Areas/User/ShiftLogs/ShiftLogs{suffix}.resx")).Root!.Elements("data")
				.ToDictionary(x => (string)x.Attribute("name"), x => (string)x.Element("value"));
			foreach (var suffix in new[] { "", ".en", ".ar", ".de", ".el", ".es", ".fr", ".it", ".pl", ".sv", ".uk" })
			{
				var values = Load(suffix);
				foreach (var key in new[] { "OtherLogs", "OtherLogsHelp", "ErrorSummaryWithheld", "ErrorTooManyAnchors" })
					values.Should().ContainKey(key, $"ShiftLogs{suffix} {key}").WhoseValue.Should().NotBeNullOrWhiteSpace();
			}
		}
	}
}
