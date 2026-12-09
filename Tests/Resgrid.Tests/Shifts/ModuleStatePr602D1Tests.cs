using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review fixes (fork D1): the availability and labor rule modules report their state three ways (on, confirmed off, unreadable),
	/// so an advisory reader can tell "off" from "unknown"; IsEnabledAsync still reads unknown as off. A labor check that cannot run says so
	/// (CheckFailed) while still returning no findings, so the gates in front of scheduling go ahead exactly as before.
	/// </summary>
	[TestFixture]
	public class ModuleStatePr602D1Tests
	{
		private const int Dept = 31;

		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IRosterService> _roster;

		[SetUp]
		public void SetUp()
		{
			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings());
			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.IsEnabledAsync(It.IsAny<string>(), Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);
			_roster = new Mock<IRosterService>();
		}

		private LaborRulesService Labor()
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "Eastern Standard Time" });
			return new LaborRulesService(new Mock<ILaborRuleSetsRepository>().Object, new Mock<ILaborRulesRepository>().Object, new Mock<ILaborRuleOverridesRepository>().Object,
				new Mock<ILaborRuleOptOutsRepository>().Object, new Mock<IMemberLaborClassesRepository>().Object, departments.Object, new Mock<IDepartmentGroupsService>().Object,
				new Mock<IPersonnelRolesService>().Object, new Mock<IPermissionsService>().Object, _settings.Object, _flags.Object,
				new Lazy<IShiftsService>(() => new Mock<IShiftsService>().Object), new Lazy<IRosterService>(() => _roster.Object),
				new Lazy<IProtectedWriteService>(() => new Mock<IProtectedWriteService>().Object), new Lazy<IProtectedReadService>(() => new Mock<IProtectedReadService>().Object),
				new Mock<IProtectedGrantContext>().Object, new Mock<IEventAggregator>().Object);
		}

		private MemberAvailabilityService Availability() =>
			new MemberAvailabilityService(new Mock<IMemberAvailabilitiesRepository>().Object, new Mock<IMemberLaborClassesRepository>().Object,
				new Mock<IShiftSegmentAdjustmentsRepository>().Object, new Mock<IDepartmentsService>().Object, new Mock<IDepartmentGroupsService>().Object, _settings.Object,
				_flags.Object, new Mock<ICustomStateService>().Object, new Mock<IDepartmentLockService>().Object, new Mock<IEventAggregator>().Object,
				new Lazy<IUserStateService>(() => new Mock<IUserStateService>().Object), new Lazy<IScheduledTasksService>(() => new Mock<IScheduledTasksService>().Object),
				new Lazy<IAuthorizationService>(() => new Mock<IAuthorizationService>().Object), new Lazy<IRosterService>(() => _roster.Object));

		private static LaborRuleCheckInput Input() => new LaborRuleCheckInput
		{
			DepartmentId = Dept, UserId = "member-1", Point = LaborRulePoints.Assign,
			StartsOnUtc = new DateTime(2026, 12, 20, 7, 0, 0, DateTimeKind.Utc), EndsOnUtc = new DateTime(2026, 12, 20, 19, 0, 0, DateTimeKind.Utc)
		};

		[Test]
		public async Task Module_states_tell_on_off_and_unreadable_apart()
		{
			(await Labor().GetEnabledStateAsync(Dept)).Should().BeTrue();
			(await Availability().GetEnabledStateAsync(Dept)).Should().BeTrue();

			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings { ShiftsDisabled = true });
			(await Labor().GetEnabledStateAsync(Dept)).Should().BeFalse();
			(await Availability().GetEnabledStateAsync(Dept)).Should().BeFalse();

			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("settings down"));
			(await Labor().GetEnabledStateAsync(Dept)).Should().BeNull();
			(await Availability().GetEnabledStateAsync(Dept)).Should().BeNull();
			(await Labor().IsEnabledAsync(Dept)).Should().BeFalse("IsEnabledAsync still reads an unreadable state as off");
			(await Availability().IsEnabledAsync(Dept)).Should().BeFalse("IsEnabledAsync still reads an unreadable state as off");

			(await Labor().GetEnabledStateAsync(0)).Should().BeFalse();
			(await Availability().GetEnabledStateAsync(0)).Should().BeFalse();
		}

		[Test]
		public async Task A_labor_check_says_when_it_could_not_run()
		{
			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("settings down"));
			var unreadable = await Labor().CheckAsync(Input());
			unreadable.CheckFailed.Should().BeTrue();
			unreadable.Findings.Should().BeEmpty();
			unreadable.IsBlocked.Should().BeFalse("the gates in front of scheduling still go ahead");

			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings { ShiftsDisabled = true });
			(await Labor().CheckAsync(Input())).CheckFailed.Should().BeFalse("labor rules confirmed off is a clean answer");
		}

		[Test]
		public async Task A_labor_check_whose_reads_fail_says_so()
		{
			var input = Input();
			input.ShiftDayId = 41;
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Resgrid.Model.Roster.RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new TimeoutException("roster down"));

			var result = await Labor().CheckAsync(input);

			result.CheckFailed.Should().BeTrue();
			result.Findings.Should().BeEmpty();
			result.IsBlocked.Should().BeFalse();
		}
	}
}
