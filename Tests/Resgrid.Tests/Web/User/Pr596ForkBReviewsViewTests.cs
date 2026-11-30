using System.IO;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// PR #596 review round 2, fork B (R2-19): a "My reviews" lane with nothing to show can still have more to open (a capped scan, a training
	/// queue past the items shown), so its continuation footer renders outside the branch that lists items, and the empty-lane message appears only
	/// when the lane's count agrees.
	/// </summary>
	[TestFixture]
	public class Pr596ForkBReviewsViewTests
	{
		private static string View()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "Resgrid.sln")))
				root = root.Parent;
			root.Should().NotBeNull("the tests run inside the repository");
			return File.ReadAllText(Path.Combine(root.FullName, "Web", "Resgrid.Web", "Areas", "User", "Views", "Reviews", "Index.cshtml")).Replace("\r\n", "\n");
		}

		[Test]
		public void The_lane_continuation_renders_whether_or_not_the_lane_lists_items()
		{
			var lines = View().Split('\n');
			var itemsBranch = lines.Select((text, index) => (text, index)).First(l => l.text.Trim() == "@if (lane.Items.Count == 0)").index;
			var footer = lines.Select((text, index) => (text, index)).First(l => l.text.Contains("@if (lane.Count > lane.Items.Count || !string.IsNullOrEmpty(lane.MorePath)")).index;
			footer.Should().BeGreaterThan(itemsBranch);

			// Every brace opened from the items branch (its if and else) is closed before the footer: the footer is not inside either branch.
			var between = string.Join("\n", lines.Skip(itemsBranch).Take(footer - itemsBranch));
			(between.Count(c => c == '{') - between.Count(c => c == '}')).Should().Be(0);
		}

		[Test]
		public void The_empty_lane_message_shows_only_when_the_lane_count_is_zero()
		{
			var view = View();
			var empty = view.IndexOf("localizer[\"EmptyLane\"]", System.StringComparison.Ordinal);
			empty.Should().BePositive();
			var guard = view.LastIndexOf("@if (lane.Count == 0)", empty, System.StringComparison.Ordinal);
			guard.Should().BePositive("the message sits under the count guard");
			view.Substring(guard, empty - guard).Count(c => c == '}').Should().Be(0, "nothing closes the guard before the message");
		}
	}
}
