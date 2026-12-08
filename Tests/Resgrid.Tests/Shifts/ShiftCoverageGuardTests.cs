using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 coverage guards: worker 105 stays scheduled hourly and its logic reports the pass, and the look-ahead page keeps its bounds.
	/// </summary>
	[TestFixture]
	public class ShiftCoverageGuardTests
	{
		private static string FindRepositoryFile(string relativePath)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null)
			{
				var candidate = Path.Combine(directory.FullName, relativePath);
				if (System.IO.File.Exists(candidate))
					return candidate;
				directory = directory.Parent;
			}
			return null;
		}

		[Test]
		public void Worker_105_analyzes_coverage_hourly()
		{
			var program = FindRepositoryFile(Path.Combine("Workers", "Resgrid.Workers.Console", "Program.cs"));
			if (program == null)
			{
				Assert.Inconclusive("Workers.Console Program.cs not found relative to the test assembly; source-scan check skipped.");
				return;
			}

			var source = System.IO.File.ReadAllText(program);
			Regex.IsMatch(source, @"new\s+Commands\.ShiftCoverageCommand\s*\(\s*105\s*\)\s*,\s*Cron\.MinuteIntervals\(\s*60\s*\)").Should()
				.BeTrue("the look-ahead coverage analyzer runs once an hour as worker 105");
		}

		[Test]
		public async Task The_worker_logic_runs_one_pass_with_the_clock_it_is_given()
		{
			var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
			var coverage = new Mock<IShiftCoverageService>();
			coverage.Setup(c => c.RunAsync(now, It.IsAny<CancellationToken>())).ReturnsAsync(3);

			var result = await ShiftCoverageLogic.Process(coverage.Object, now, CancellationToken.None);

			result.Item1.Should().BeTrue();
			result.Item2.Should().Be("Coverage: 3 alerts changed");
			coverage.Verify(c => c.RunAsync(now, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public void The_look_ahead_page_reads_one_to_thirty_one_days()
		{
			ShiftCoverageController.ClampDays(null).Should().Be(ShiftCoverageController.DefaultDays);
			ShiftCoverageController.ClampDays(0).Should().Be(1);
			ShiftCoverageController.ClampDays(90).Should().Be(31);
			ShiftCoverageController.DayOptions.Should().OnlyContain(d => d >= 1 && d <= 31);
		}

		[Test]
		public void The_day_filter_keeps_the_span_shown_among_its_options()
		{
			ShiftCoverageController.DayOptionsFor(14).Should().Equal(7, 14, 21, 28);
			ShiftCoverageController.DayOptionsFor(10).Should().Equal(7, 10, 14, 21, 28);
			ShiftCoverageController.DayOptionsFor(31).Should().Equal(7, 14, 21, 28, 31);
		}

		[Test]
		public void The_coverage_pages_gate_on_one_access_read_and_the_alerts_page_reads_stored_alerts()
		{
			var controller = FindRepositoryFile(Path.Combine("Web", "Resgrid.Web", "Areas", "User", "Controllers", "ShiftCoverageController.cs"));
			if (controller == null)
			{
				Assert.Inconclusive("ShiftCoverageController.cs not found relative to the test assembly; source-scan check skipped.");
				return;
			}

			var source = System.IO.File.ReadAllText(controller);
			source.Should().NotContain("SettingsHelper.IsShiftsEnabled()", "GetAccessAsync already reads the module setting (no blocking read)");
			Regex.IsMatch(source, @"public async Task<IActionResult> Alerts\([^)]*\)\s*\{[^}]*GetOpenAlertsForUserAsync\(", RegexOptions.Singleline).Should()
				.BeTrue("the alerts page lists the stored open alerts without a roster scan");
		}
	}
}
