using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;
using MvcPacks = Resgrid.Web.Areas.User.Controllers.ShiftPacksController;
using Resgrid.Web.Areas.User.Models.ShiftPacks;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 EOC pack: the activation planner. Qualified wanted = seats × depth target; qualified = active members holding the role (every
	/// active member for a position with no role); depth = qualified ÷ seats; the gap; whether every period of a day can be staffed; the
	/// operational periods from a template; and the service's lookups (unknown level, template or period count refused; inactive members and
	/// roles of other departments never count).
	/// </summary>
	[TestFixture]
	public class EocPlannerTests
	{
		private const int Dept = 31;
		private static readonly DateTime Start = new DateTime(2026, 12, 9);

		private static readonly EocActivationLevel Level = new EocActivationLevel
		{
			Level = 1, Name = "Full",
			Positions = new List<EocPositionRequirement>
			{
				new EocPositionRequirement { Name = "Director", RoleId = 1, Count = 1, DepthTarget = 3 },
				new EocPositionRequirement { Name = "Situation", RoleId = 2, Count = 2, DepthTarget = 2 },
				new EocPositionRequirement { Name = "Runner", Count = 1, DepthTarget = 3 }
			}
		};

		private static readonly EocPeriodTemplate Twelve = new EocPeriodTemplate { Key = "12h", Name = "12 hours", Hours = 12, StartMinute = 7 * 60 };

		[Test]
		public void Depth_gaps_and_every_period_are_worked_out_per_position()
		{
			var plan = EocPlanner.Plan(Level, Twelve, Start, 3, new Dictionary<int, int> { [1] = 2, [2] = 3 }, 10);

			plan.Level.Should().Be(1);
			plan.SeatsPerPeriod.Should().Be(4);
			plan.PositionsShort.Should().Be(2);

			var director = plan.Positions[0];
			director.Wanted.Should().Be(3);
			director.Qualified.Should().Be(2);
			director.Gap.Should().Be(1);
			director.Depth.Should().Be(2.0m);
			director.CanStaffEveryPeriod.Should().BeTrue(); // 2 people, 1 seat, 2 periods a day

			var situation = plan.Positions[1];
			situation.Wanted.Should().Be(4);
			situation.Gap.Should().Be(1);
			situation.Depth.Should().Be(1.5m);
			situation.CanStaffEveryPeriod.Should().BeFalse(); // 3 people for 2 seats × 2 periods

			var runner = plan.Positions[2];
			runner.Qualified.Should().Be(10);
			runner.Gap.Should().Be(0);
			runner.Depth.Should().Be(10m);
		}

		[Test]
		public void Periods_follow_the_template_from_its_first_start()
		{
			var periods = EocPlanner.Periods(Twelve, Start.AddHours(15), 3);

			periods.Select(p => p.Number).Should().Equal(1, 2, 3);
			periods[0].StartLocal.Should().Be(Start.AddHours(7));
			periods[0].EndLocal.Should().Be(Start.AddHours(19));
			periods[1].EndLocal.Should().Be(Start.AddDays(1).AddHours(7));
			periods[2].StartLocal.Should().Be(Start.AddDays(1).AddHours(7));
			EocPlanner.Periods(Twelve, Start, 100).Should().HaveCount(60);
			EocPlanner.Periods(null, Start, 3).Should().BeEmpty();
		}

		[Test]
		public void A_24_hour_template_needs_one_shift_of_people()
		{
			var day = new EocPeriodTemplate { Key = "24h", Name = "Day", Hours = 24, StartMinute = 0 };
			EocPlanner.Plan(Level, day, Start, 1, new Dictionary<int, int> { [2] = 2 }, 5).Positions[1].CanStaffEveryPeriod.Should().BeTrue();
		}

		[Test]
		public void The_nims_preset_is_valid_and_keeps_its_level_order()
		{
			var preset = EocPresets.NimsStyle();
			preset.Validate().Should().BeEmpty();
			preset.Levels.Select(l => l.Level).Should().Equal(3, 2, 1);
			EocPackService.Normalize(preset).Levels.Select(l => l.Level).Should().Equal(3, 2, 1);
		}

		[Test]
		public void Settings_validation_codes()
		{
			new EocPackSettings().Validate().Should().Contain("Levels");
			var settings = EocPresets.NimsStyle();
			settings.Levels[1].Level = 3;
			settings.Levels[0].Name = " ";
			settings.Levels[2].Positions[0].DepthTarget = 11;
			settings.PeriodTemplates[0].Hours = 0;
			settings.Validate().Should().Contain(new[] { "LevelNumbers", "LevelName:3", "Position:1", "PeriodTemplate" });
		}

		[Test]
		public void Template_keys_are_generated_when_blank()
		{
			var settings = new EocPackSettings
			{
				Levels = new List<EocActivationLevel> { new EocActivationLevel { Level = 1, Name = "Full" } },
				PeriodTemplates = new List<EocPeriodTemplate> { new EocPeriodTemplate { Name = "Eights", Hours = 8, StartMinute = 6 * 60 + 30 } }
			};
			EocPackService.Normalize(settings).PeriodTemplates[0].Key.Should().Be("8h-0630");
		}

		[Test]
		public void Qualified_counts_only_active_members_of_the_department()
		{
			var roles = new Dictionary<string, List<PersonnelRole>>
			{
				["a"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 1, DepartmentId = Dept }, new PersonnelRole { PersonnelRoleId = 1, DepartmentId = Dept } },
				["b"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 1, DepartmentId = Dept }, new PersonnelRole { PersonnelRoleId = 2, DepartmentId = Dept + 1 } },
				["gone"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 1, DepartmentId = Dept } }
			};

			var counts = EocPackService.QualifiedByRole(roles, new HashSet<string> { "A", "b" }, Dept);

			counts[1].Should().Be(2);
			counts.Should().NotContainKey(2);
		}

		[Test]
		public async Task The_service_plans_the_preset_and_refuses_unknown_lookups()
		{
			var packs = new Mock<IShiftPacksService>();
			packs.Setup(p => p.GetAccessAsync(Dept, "admin")).ReturnsAsync(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = true, Eoc = true });
			packs.Setup(p => p.GetSettingsAsync<EocPackSettings>(Dept, ShiftPackKeys.Eoc)).ReturnsAsync(((EocPackSettings)null, 0));
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string> { "a", "b", "c" });
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>());
			var service = new EocPackService(packs.Object, roles.Object, departments.Object);

			var view = await service.GetAsync(Dept, "admin");
			view.IsPreset.Should().BeTrue();
			view.ActiveMembers.Should().Be(3);

			var plan = await service.PlanAsync(Dept, "admin", 2, "12H", Start, 2);
			plan.LevelName.Should().Be("Partial activation");
			plan.Periods.Should().HaveCount(2);
			plan.Positions.Should().OnlyContain(p => p.Qualified == 3 && p.Gap == 0);

			(await Refusal(() => service.PlanAsync(Dept, "admin", 9, null, Start, 2))).Errors.Should().Equal("Level");
			(await Refusal(() => service.PlanAsync(Dept, "admin", 1, "nope", Start, 2))).Errors.Should().Equal("PeriodTemplate");
			(await Refusal(() => service.PlanAsync(Dept, "admin", 1, null, Start, 0))).Errors.Should().Equal("Periods");
		}

		[Test]
		public void The_mvc_editor_round_trips_and_reads_start_times()
		{
			var preset = EocPresets.NimsStyle();
			var input = MvcPacks.ToInput(preset, 3);
			input.Templates[0].Start.Should().Be("07:00");
			input.Revision.Should().Be(3);

			var back = MvcPacks.ToSettings(input);
			back.Levels.Select(l => l.Positions.Count).Should().Equal(preset.Levels.Select(l => l.Positions.Count));
			back.PeriodTemplates[0].StartMinute.Should().Be(420);

			MvcPacks.ParseMinute("6:30").Should().Be(390);
			MvcPacks.ParseMinute("24:00").Should().Be(-1);
			MvcPacks.ParseMinute("x").Should().Be(-1);
			MvcPacks.ParseMinute(null).Should().Be(-1);

			// Blank rows are dropped; a role of 0 is "any member".
			var edited = new EocSettingsInput
			{
				Levels = new List<EocLevelInput>
				{
					new EocLevelInput { Level = 1, Name = "Full", Positions = new List<EocPositionInput> { new EocPositionInput { Name = "Chief", RoleId = 0 }, new EocPositionInput { Name = " " } } },
					new EocLevelInput { Level = 0, Name = " " }
				}
			};
			var settings = MvcPacks.ToSettings(edited);
			settings.Levels.Should().ContainSingle().Which.Positions.Should().ContainSingle().Which.RoleId.Should().BeNull();
		}

		private static async Task<ShiftPackException> Refusal(Func<Task> call)
		{
			try
			{
				await call();
			}
			catch (ShiftPackException ex)
			{
				ex.StatusCode.Should().Be(400);
				return ex;
			}
			Assert.Fail("Expected a ShiftPackException.");
			return null;
		}
	}
}
