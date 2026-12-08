using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Services.AdminAssist;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Security;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM3 guards: worker 104 stays scheduled daily, Manage Rotations (147) stays on the security screen with department admins as the
	/// no-row default, the Admin Assist rotation evidence counts what its rules read, and the web editor's grid text round-trips.
	/// </summary>
	[TestFixture]
	public class RotationGuardTests
	{
		private static readonly AdminAssistActor Actor = new(7, "admin");
		private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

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
		public void Worker_104_generates_rotation_days_daily()
		{
			var program = FindRepositoryFile(Path.Combine("Workers", "Resgrid.Workers.Console", "Program.cs"));
			if (program == null)
			{
				Assert.Inconclusive("Workers.Console Program.cs not found relative to the test assembly; source-scan check skipped.");
				return;
			}

			var source = System.IO.File.ReadAllText(program);
			Regex.IsMatch(source, @"new\s+Commands\.RotationGenerationCommand\s*\(\s*104\s*\)\s*,\s*Cron\.Daily\(").Should()
				.BeTrue("rotation days are extended to their horizon once a day by worker 104");
		}

		[Test]
		public void Manage_rotations_is_on_the_security_screen_for_department_admins_by_default()
		{
			var descriptor = PermissionScreenCatalog.RecordCatalogs.SelectMany(c => c).Single(d => d.Type == PermissionTypes.ManageRotations);
			descriptor.NoRowDefault.Should().Be(PermissionActions.DepartmentAdminsOnly);
			((int)PermissionTypes.ManageRotations).Should().Be(147);
		}

		private static (RotationsEvidenceSource Source, Mock<IShiftRotationService> Rotations) Evidence(bool enabled, List<ShiftRotation> rotations, List<RotationPattern> patterns,
			bool flagStoreDown = false)
		{
			var service = new Mock<IShiftRotationService>();
			service.Setup(s => s.IsEnabledAsync(7)).ReturnsAsync(enabled);
			service.Setup(s => s.GetRotationsAsync(7)).ReturnsAsync(rotations);
			service.Setup(s => s.GetPatternsAsync(7)).ReturnsAsync(patterns);
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(7, true)).ReturnsAsync(new Department { DepartmentId = 7, TimeZone = "UTC" });
			var flags = new Mock<IFeatureToggleService>();
			if (flagStoreDown)
				flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ShiftsRotations, 7)).ThrowsAsync(new InvalidOperationException("The flag store is unreachable."));
			else
				flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ShiftsRotations, 7))
					.ReturnsAsync(new FeatureFlagEvaluation { Key = FeatureFlagKeys.ShiftsRotations, IsEnabled = enabled });
			return (new RotationsEvidenceSource(service.Object, departments.Object, flags.Object), service);
		}

		private static Dictionary<string, ConfigurationEvidence> ById(IEnumerable<ConfigurationEvidence> evidence) => evidence.ToDictionary(e => e.Id);

		[Test]
		public async Task Evidence_counts_patterns_in_use_with_gaps_and_rotations_behind()
		{
			var full = RotationPresets.Find(RotationPresets.TwentyFourFortyEight).ToPattern(7, "Fire");
			full.RotationPatternId = 1;
			var weekdays = RotationPresets.Find(RotationPresets.FiveTwo).ToPattern(7, "Office");
			weekdays.RotationPatternId = 2;
			var unused = RotationPresets.Find(RotationPresets.FiveTwo).ToPattern(7, "Spare");
			unused.RotationPatternId = 3;
			var rotations = new List<ShiftRotation>
			{
				new ShiftRotation { ShiftId = 10, RotationPatternId = 1, Crew = "A", IsActive = true, GenerateDaysAhead = 400, GeneratedThrough = Now.Date.AddDays(400) },
				new ShiftRotation { ShiftId = 11, RotationPatternId = 2, Crew = "A", IsActive = true, GenerateDaysAhead = 400, GeneratedThrough = Now.Date.AddDays(5) },
				new ShiftRotation { ShiftId = 12, RotationPatternId = 3, Crew = "A", IsActive = false }
			};

			var result = ById(await Evidence(true, rotations, new List<RotationPattern> { full, weekdays, unused }).Source.ReadAsync(Actor, Now, CancellationToken.None));

			result["rotationsInUse"].Boolean.Should().BeTrue();
			result["rotationPatternsWithGaps"].Number.Should().Be(1, "the 5-2 pattern in use leaves weekends; the stopped one is not counted");
			result["rotationBindingsBehind"].Number.Should().Be(1, "one rotation is generated only five days ahead");
		}

		[Test]
		public async Task Evidence_is_not_in_use_while_rotations_are_off()
		{
			var (source, service) = Evidence(false, new List<ShiftRotation>(), new List<RotationPattern>());
			var result = ById(await source.ReadAsync(Actor, Now, CancellationToken.None));
			result["rotationsInUse"].Boolean.Should().BeFalse();
			result["rotationBindingsBehind"].Number.Should().Be(0);
			service.Verify(s => s.GetRotationsAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task Evidence_fails_instead_of_reporting_unused_when_the_flag_store_is_down()
		{
			// IsEnabledAsync fails shut (false) on a store outage; the source must not turn that into "rotations are known to be unused".
			var (source, service) = Evidence(false, new List<ShiftRotation>(), new List<RotationPattern>(), flagStoreDown: true);
			Func<Task> read = () => source.ReadAsync(Actor, Now, CancellationToken.None);
			await read.Should().ThrowAsync<InvalidOperationException>();
			service.Verify(s => s.GetRotationsAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task Evidence_behind_threshold_is_capped_by_the_configured_horizon()
		{
			var weekdays = RotationPresets.Find(RotationPresets.FiveTwo).ToPattern(7, "Office");
			weekdays.RotationPatternId = 2;
			var rotations = new List<ShiftRotation>
			{
				// A 14-day horizon generated through its end is not behind, though it is fewer than BehindDays ahead.
				new ShiftRotation { ShiftId = 11, RotationPatternId = 2, Crew = "A", IsActive = true, GenerateDaysAhead = 14, GeneratedThrough = Now.Date.AddDays(14) },
				new ShiftRotation { ShiftId = 12, RotationPatternId = 2, Crew = "A", IsActive = true, GenerateDaysAhead = 14, GeneratedThrough = Now.Date.AddDays(3) }
			};
			var result = ById(await Evidence(true, rotations, new List<RotationPattern> { weekdays }).Source.ReadAsync(Actor, Now, CancellationToken.None));
			result["rotationBindingsBehind"].Number.Should().Be(1);
		}

		[TestCase("DDOO\nOODD", "D,D,O,O|O,O,D,D")]
		[TestCase("D D - -\r\n0, 0, n, n\r\n\r\n", "D,D,O,O|O,O,N,N")]
		[TestCase("W O O", "W,O,O")]
		[TestCase("D1,", "D1")]
		[TestCase("D1,\nO", "D1|O")]
		[TestCase("D1 N1", "D1,N1")]
		public void Editor_grid_text_reads_one_line_per_crew(string text, string grid)
		{
			ShiftRotationsController.GridFromText(text).Should().Be(grid);
			ShiftRotationsController.GridFromText(ShiftRotationsController.TextFromGrid(grid)).Should().Be(grid);
		}

		[TestCase("", null)]
		[TestCase("07:30", 450)]
		[TestCase("19:00", 1140)]
		[TestCase("24:00", -1)]
		[TestCase("7", -1)]
		public void Active_hours_read_as_minutes_from_the_day_start(string value, int? minute)
		{
			ShiftRotationsController.ParseMinute(value).Should().Be(minute);
		}
	}
}
