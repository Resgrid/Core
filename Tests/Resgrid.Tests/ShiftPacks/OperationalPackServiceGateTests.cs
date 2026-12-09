using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 operational packs (ECC, EMS demand, EOC, deployment alerts): one gate. A pack that is off is 404 PackDisabled, a caller who is
	/// not a current member or not a department admin is 403 PermissionRequired, and nothing is read or saved past a refusal. Saves add their
	/// department checks (roles and shifts of the department, distinct period templates, a known preset) and refuse with the codes.
	/// </summary>
	[TestFixture]
	public class OperationalPackServiceGateTests
	{
		private const int Dept = 77;
		private const string Admin = "ADMIN-1";

		private Mock<IShiftPacksService> _packs;
		private Mock<IDepartmentsService> _departments;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IShiftsService> _shifts;
		private Mock<IShiftPositionsService> _positions;

		[SetUp]
		public void SetUp()
		{
			_packs = new Mock<IShiftPacksService>();
			_departments = new Mock<IDepartmentsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_shifts = new Mock<IShiftsService>();
			_positions = new Mock<IShiftPositionsService>();
			Access(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = true, Ecc = true, EmsDemand = true, Eoc = true, DeploymentAlerts = true });
			_packs.Setup(p => p.SaveSettingsAsync(Dept, Admin, It.IsAny<string>(), It.IsAny<object>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(5);
			_packs.Setup(p => p.SaveSettingsAsync(Dept, Admin, It.IsAny<string>(), It.IsAny<EocPackSettings>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(5);
			_packs.Setup(p => p.SaveSettingsAsync(Dept, Admin, It.IsAny<string>(), It.IsAny<EccPackSettings>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(5);
			_packs.Setup(p => p.SaveSettingsAsync(Dept, Admin, It.IsAny<string>(), It.IsAny<DeploymentAlertSettings>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(5);
			_packs.Setup(p => p.GetSettingsAsync<EocPackSettings>(Dept, ShiftPackKeys.Eoc)).ReturnsAsync(((EocPackSettings)null, 0));
			_roles.Setup(r => r.GetRolesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRole>
			{
				new PersonnelRole { PersonnelRoleId = 1, DepartmentId = Dept, Name = "Trainee" },
				new PersonnelRole { PersonnelRoleId = 2, DepartmentId = Dept, Name = "CTO" },
				new PersonnelRole { PersonnelRoleId = 99, DepartmentId = Dept + 1, Name = "Elsewhere" }
			});
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string> { "a", "b", "c" });
		}

		private void Access(ShiftPackAccess access) => _packs.Setup(p => p.GetAccessAsync(Dept, Admin)).ReturnsAsync(access);

		private EccPackService Ecc() => new EccPackService(_packs.Object, _positions.Object, _shifts.Object, _roles.Object, Mock.Of<IRosterService>(), _departments.Object,
			Mock.Of<IUserProfileService>());

		private EmsDemandService Ems() => new EmsDemandService(_packs.Object, _departments.Object, Mock.Of<ICallsService>(), Mock.Of<IUnitsService>(),
			Mock.Of<ICallStatusAttributionService>(), Mock.Of<ICallsRepository>());

		private EocPackService Eoc() => new EocPackService(_packs.Object, _roles.Object, _departments.Object);

		private DeploymentAlertsService Alerts() => new DeploymentAlertsService(_packs.Object, Mock.Of<IDeploymentService>(), Mock.Of<IShiftDeploymentHoldsRepository>(),
			Mock.Of<IWorkforceRowRepository>(), _departments.Object, Mock.Of<IShiftNotificationService>(), Mock.Of<IUserProfileService>(), Mock.Of<IPermissionsService>(),
			_roles.Object, Mock.Of<IDepartmentGroupsService>());

		private static async Task<ShiftPackException> Refusal(Func<Task> call)
		{
			try
			{
				await call();
			}
			catch (ShiftPackException ex)
			{
				return ex;
			}
			Assert.Fail("Expected a ShiftPackException.");
			return null;
		}

		private IEnumerable<Func<Task>> EveryRead() => new Func<Task>[]
		{
			() => Ecc().GetAsync(Dept, Admin),
			() => Ecc().GetPairingFindingsAsync(Dept, Admin, 14),
			() => Ecc().AddConsolePositionsAsync(Dept, Admin, 5, new[] { "cto" }),
			() => Ems().GetAsync(Dept, Admin),
			() => Ems().BuildCurveAsync(Dept, Admin),
			() => Eoc().GetAsync(Dept, Admin),
			() => Eoc().PlanAsync(Dept, Admin, 1, null, new DateTime(2026, 12, 9), 2),
			() => Alerts().GetAsync(Dept, Admin)
		};

		[Test]
		public async Task A_pack_that_is_off_is_404_for_every_read()
		{
			Access(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = true });
			foreach (var call in EveryRead())
			{
				var ex = await Refusal(call);
				ex.StatusCode.Should().Be(404);
				ex.Code.Should().Be("PackDisabled");
			}
			_departments.Verify(d => d.GetActiveMemberUserIdsAsync(It.IsAny<int>()), Times.Never);
			_shifts.VerifyNoOtherCalls();
		}

		[Test]
		public async Task A_member_who_is_not_a_department_admin_is_403()
		{
			Access(new ShiftPackAccess { ShiftsEnabled = true, IsMember = true, IsDepartmentAdmin = false, Ecc = true, EmsDemand = true, Eoc = true, DeploymentAlerts = true });
			foreach (var call in EveryRead())
				(await Refusal(call)).StatusCode.Should().Be(403);
		}

		[Test]
		public async Task A_caller_who_is_not_a_current_member_is_403()
		{
			Access(new ShiftPackAccess { ShiftsEnabled = true, IsMember = false, IsDepartmentAdmin = true, Ecc = true, EmsDemand = true, Eoc = true, DeploymentAlerts = true });
			(await Refusal(() => Eoc().SaveSettingsAsync(Dept, Admin, EocPresets.NimsStyle(), 1))).Code.Should().Be("PermissionRequired");
			(await Refusal(() => Alerts().SaveSettingsAsync(Dept, Admin, DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg), 1))).StatusCode.Should().Be(403);
			_packs.Verify(p => p.SaveSettingsAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EocPackSettings>(), It.IsAny<int?>(),
				It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public void The_gate_reads_each_packs_flag()
		{
			var access = new ShiftPackAccess { Ecc = true };
			OperationalPackGate.IsOn(access, ShiftPackKeys.Ecc).Should().BeTrue();
			OperationalPackGate.IsOn(access, ShiftPackKeys.Eoc).Should().BeFalse();
			OperationalPackGate.IsOn(access, "unknown").Should().BeFalse();
			OperationalPackGate.IsOn(null, ShiftPackKeys.Ecc).Should().BeFalse();
		}

		[Test]
		public async Task Ecc_save_refuses_roles_of_another_department_and_shared_roles()
		{
			var settings = new EccPackSettings { PairingEnabled = true, TraineeRoleIds = new List<int> { 1, 99 }, CtoRoleIds = new List<int> { 1 } };
			var ex = await Refusal(() => Ecc().SaveSettingsAsync(Dept, Admin, settings, 1));
			ex.StatusCode.Should().Be(400);
			ex.Errors.Should().Contain(new[] { "RoleIds", "SameRole" });
		}

		[Test]
		public async Task Ecc_save_refuses_pairing_without_both_role_lists_and_foreign_shifts()
		{
			_shifts.Setup(s => s.GetAllShiftsByDepartmentAsync(Dept)).ReturnsAsync(new List<Shift> { new Shift { ShiftId = 3, DepartmentId = Dept } });
			var settings = new EccPackSettings { PairingEnabled = true, TraineeRoleIds = new List<int> { 1 }, ShiftIds = new List<int> { 3, 4 } };
			var ex = await Refusal(() => Ecc().SaveSettingsAsync(Dept, Admin, settings, 1));
			ex.Errors.Should().Contain(new[] { "PairingRoles", "ShiftIds" });
		}

		[Test]
		public async Task Ecc_save_with_valid_settings_saves_through_the_pack_row()
		{
			var settings = new EccPackSettings { PairingEnabled = true, TraineeRoleIds = new List<int> { 1 }, CtoRoleIds = new List<int> { 2 } };
			(await Ecc().SaveSettingsAsync(Dept, Admin, settings, 4)).Should().Be(5);
			_packs.Verify(p => p.SaveSettingsAsync(Dept, Admin, ShiftPackKeys.Ecc, It.IsAny<EccPackSettings>(), 4, null, null), Times.Once);
		}

		[Test]
		public async Task Console_presets_are_never_added_twice_by_name()
		{
			_shifts.Setup(s => s.GetShiftByIdAsync(5)).ReturnsAsync(new Shift { ShiftId = 5, DepartmentId = Dept });
			_positions.Setup(p => p.GetPositionsAsync(Dept, 5)).ReturnsAsync(new List<ShiftPosition>
			{
				new ShiftPosition { ShiftPositionId = 11, DepartmentId = Dept, ShiftId = 5, Name = " call TAKER ", SortOrder = 4 }
			});
			var saved = new List<ShiftPosition>();
			_positions.Setup(p => p.SavePositionAsync(It.IsAny<ShiftPosition>(), Admin, It.IsAny<CancellationToken>()))
				.Callback<ShiftPosition, string, CancellationToken>((position, _, _) => saved.Add(position))
				.ReturnsAsync((ShiftPosition position, string _, CancellationToken _) => RotationOutcome<ShiftPosition>.Ok(position));

			var result = await Ecc().AddConsolePositionsAsync(Dept, Admin, 5, new[] { "call-taker", "cto", "CTO", "bogus" });

			result.Positions.Select(p => p.Outcome).Should().Equal(EccPositionOutcomes.Exists, EccPositionOutcomes.Added, EccPositionOutcomes.Unknown);
			result.Positions[0].ShiftPositionId.Should().Be(11);
			saved.Should().ContainSingle();
			saved[0].Name.Should().Be("Communications training officer");
			saved[0].SortOrder.Should().Be(5);
			saved[0].DepartmentId.Should().Be(Dept);
		}

		[Test]
		public async Task Console_presets_stop_when_rotations_refuse()
		{
			_shifts.Setup(s => s.GetShiftByIdAsync(5)).ReturnsAsync(new Shift { ShiftId = 5, DepartmentId = Dept });
			_positions.Setup(p => p.SavePositionAsync(It.IsAny<ShiftPosition>(), Admin, It.IsAny<CancellationToken>()))
				.ReturnsAsync(RotationOutcome<ShiftPosition>.Fail(RotationErrors.Disabled));

			var result = await Ecc().AddConsolePositionsAsync(Dept, Admin, 5, new[] { "call-taker", "cto" });

			result.Positions.Should().ContainSingle().Which.Error.Should().Be("Disabled");
			_positions.Verify(p => p.SavePositionAsync(It.IsAny<ShiftPosition>(), Admin, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Console_presets_for_a_shift_of_another_department_are_404()
		{
			_shifts.Setup(s => s.GetShiftByIdAsync(5)).ReturnsAsync(new Shift { ShiftId = 5, DepartmentId = Dept + 1 });
			var ex = await Refusal(() => Ecc().AddConsolePositionsAsync(Dept, Admin, 5, new[] { "cto" }));
			ex.StatusCode.Should().Be(404);
			ex.Code.Should().Be("ShiftNotFound");
			(await Refusal(() => Ecc().AddConsolePositionsAsync(Dept, Admin, 0, new[] { "cto" }))).Errors.Should().Equal("ShiftId");
		}

		[Test]
		public void The_calculator_refuses_invalid_figures()
		{
			Action act = () => Ecc().Calculate(new NetAvailableHoursInput { ScheduledHoursPerYear = 0m });
			act.Should().Throw<ShiftPackException>().Which.Errors.Should().Contain("ScheduledHoursPerYear");
		}

		[Test]
		public async Task Ems_save_refuses_long_type_names()
		{
			var ex = await Refusal(() => Ems().SaveSettingsAsync(Dept, Admin, new EmsDemandSettings { CallTypes = new List<string> { new string('x', 101) } }, 1));
			ex.Errors.Should().Contain("TypeName");
		}

		[Test]
		public async Task Eoc_save_refuses_foreign_roles_and_duplicate_templates()
		{
			var settings = EocPresets.NimsStyle();
			settings.Levels[0].Positions[0].RoleId = 99;
			settings.PeriodTemplates.Add(new EocPeriodTemplate { Key = "12H", Name = "Again", Hours = 12, StartMinute = 420 });
			var ex = await Refusal(() => Eoc().SaveSettingsAsync(Dept, Admin, settings, 1));
			ex.Errors.Should().Contain(new[] { "RoleIds", "PeriodTemplateKeys" });
		}

		[Test]
		public async Task Alert_save_refuses_an_unknown_preset_and_bad_days()
		{
			var ex = await Refusal(() => Alerts().SaveSettingsAsync(Dept, Admin, new DeploymentAlertSettings { PresetKey = "weekly", AlertDays = new List<int> { 0, 14, 14 } }, 1));
			ex.Errors.Should().Contain(new[] { "PresetKey", "AlertDays", "AlertDaysDuplicate" });
		}

		[Test]
		public async Task Alert_save_with_the_nwcg_preset_saves()
		{
			(await Alerts().SaveSettingsAsync(Dept, Admin, DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg), null)).Should().Be(5);
		}
	}
}
