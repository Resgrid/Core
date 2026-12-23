using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Identity;
using Resgrid.Model.Queue;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>Who an event's notification reaches when several rules match it, and the unit type availability rules as the form saves them.</summary>
	[TestFixture]
	public class NotificationRecipientsTests
	{
		private const int Dept = 9;
		private const int Station = 31;
		private const int RescueTypeId = 7;

		private Mock<IDepartmentsService> _departments;
		private Mock<IUnitsService> _units;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<ICustomStateService> _states;
		private NotificationService _service;

		[SetUp]
		public void SetUp()
		{
			_departments = new Mock<IDepartmentsService>();
			_units = new Mock<IUnitsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_states = new Mock<ICustomStateService>();
			_states.Setup(s => s.GetAllCustomStatesForDepartmentAsync(Dept)).ReturnsAsync(new List<CustomState>());

			_departments.Setup(d => d.GetAllAdminsForDepartmentAsync(Dept)).ReturnsAsync(new List<IdentityUser> { new IdentityUser { UserId = "chief" } });
			_roles.Setup(r => r.GetAllMembersOfRoleAsync(3)).ReturnsAsync(new List<PersonnelRoleUser> { new PersonnelRoleUser { UserId = "medic" }, new PersonnelRoleUser { UserId = "chief" } });

			// Two rescues at the station, one of them out of service, and an engine.
			var rescues = new List<Unit>
			{
				new Unit { UnitId = 1, DepartmentId = Dept, Name = "Rescue 1", Type = "Rescue", StationGroupId = Station },
				new Unit { UnitId = 2, DepartmentId = Dept, Name = "Rescue 2", Type = "Rescue", StationGroupId = Station }
			};
			_units.Setup(u => u.GetUnitTypeByIdAsync(RescueTypeId)).ReturnsAsync(new UnitType { UnitTypeId = RescueTypeId, DepartmentId = Dept, Type = "Rescue" });
			_units.Setup(u => u.GetAllUnitsForTypeAsync(Dept, It.IsAny<string>())).ReturnsAsync(new List<Unit>());
			_units.Setup(u => u.GetAllUnitsForTypeAsync(Dept, "Rescue")).ReturnsAsync(rescues);
			_units.Setup(u => u.GetAllUnitsForGroupAsync(Station)).ReturnsAsync(rescues);
			_units.Setup(u => u.GetUnitByIdAsync(2)).ReturnsAsync(rescues[1]);
			_units.Setup(u => u.GetUnitStateByIdAsync(50)).ReturnsAsync(new UnitState { UnitStateId = 50, UnitId = 2, State = (int)UnitStateTypes.OutOfService, Unit = rescues[1] });
			_units.Setup(u => u.GetAllLatestStatusForUnitsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<UnitState>
			{
				new UnitState { UnitId = 1, State = (int)UnitStateTypes.Available },
				new UnitState { UnitId = 2, State = (int)UnitStateTypes.OutOfService }
			});
			_groups.Setup(g => g.GetGroupByIdAsync(Station, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = Station, DepartmentId = Dept });
			_groups.Setup(g => g.GetAllAdminsForGroupAsync(Station)).ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "captain" } });
			_groups.Setup(g => g.GetAllMembersForGroupAsync(Station)).ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "medic" } });

			_service = new NotificationService(Mock.Of<IDepartmentNotificationRepository>(), _departments.Object, _units.Object, Mock.Of<IUserStateService>(), _groups.Object,
				Mock.Of<IActionLogsService>(), _roles.Object, Mock.Of<IUserProfileService>(), Mock.Of<ICalendarService>(), Mock.Of<IDocumentsService>(), Mock.Of<INotesService>(),
				Mock.Of<IWorkLogsService>(), Mock.Of<IShiftsService>(), _states.Object);
		}

		private static ProcessedNotification Event(EventTypes type, int unitId = 2) => new ProcessedNotification
		{
			DepartmentId = Dept, MessageId = "m1", Type = type,
			Data = new NotificationItem { DepartmentId = Dept, StateId = 50, UnitId = unitId }.SerializeProto()
		};

		private static DepartmentNotification UnitTypeRule(EventTypes type) => new DepartmentNotification
		{
			DepartmentId = Dept, EventType = (int)type, Data = RescueTypeId.ToString(), CurrentData = ((int)UnitStateTypes.Available).ToString(), LowerLimit = 1
		};

		private async Task<ProcessedNotification> ProcessAsync(ProcessedNotification notification, params DepartmentNotification[] rules)
			=> (await _service.ProcessNotificationsAsync(new List<ProcessedNotification> { notification }, new List<DepartmentNotification>(rules))).Should().ContainSingle().Subject;

		[Test]
		public async Task Every_matching_rule_adds_its_recipients_once()
		{
			var byRole = new DepartmentNotification { DepartmentId = Dept, EventType = (int)EventTypes.UnitStatusChanged, BeforeData = "", CurrentData = "", RolesToNotify = "3" };
			var admins = new DepartmentNotification { DepartmentId = Dept, EventType = (int)EventTypes.UnitStatusChanged, BeforeData = "", CurrentData = "", DepartmentAdmins = true };

			(await ProcessAsync(Event(EventTypes.UnitStatusChanged), byRole, admins)).Users.Should().BeEquivalentTo(new[] { "medic", "chief" });
		}

		[TestCase(EventTypes.UnitTypesInDepartmentAvailabilityAlert)]
		[TestCase(EventTypes.UnitTypesInGroupAvailabilityAlert)]
		public async Task A_unit_type_rule_holding_the_types_id_matches_units_by_the_types_name(EventTypes type)
		{
			var notification = Event(type);

			(await _service.ValidateNotificationForProcessingAsync(notification, UnitTypeRule(type))).Should().BeTrue();
			notification.UnitTypeTargeted.Should().Be("Rescue");
		}

		[Test]
		public async Task A_change_of_another_types_unit_does_not_repeat_a_unit_type_alert()
		{
			var type = EventTypes.UnitTypesInDepartmentAvailabilityAlert;

			(await _service.ValidateNotificationForProcessingAsync(Event(type, unitId: 88), UnitTypeRule(type))).Should().BeFalse();
		}

		[Test]
		public async Task A_group_rule_locked_to_the_source_group_reaches_that_stations_admins()
		{
			var rule = UnitTypeRule(EventTypes.UnitTypesInGroupAvailabilityAlert);
			rule.LockToGroup = true;
			rule.SelectedGroupsAdminsOnly = true;

			(await ProcessAsync(Event(EventTypes.UnitTypesInGroupAvailabilityAlert), rule)).Users.Should().Equal("captain");
		}

		[Test]
		public async Task A_locked_rule_without_a_role_does_not_cost_the_other_rules_their_recipients()
		{
			var locked = new DepartmentNotification { DepartmentId = Dept, EventType = (int)EventTypes.UnitStatusChanged, BeforeData = "", CurrentData = "", LockToGroup = true };
			var admins = new DepartmentNotification { DepartmentId = Dept, EventType = (int)EventTypes.UnitStatusChanged, BeforeData = "", CurrentData = "", DepartmentAdmins = true };

			(await ProcessAsync(Event(EventTypes.UnitStatusChanged), locked, admins)).Users.Should().Equal("chief");
		}
	}
}
