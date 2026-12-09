using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM1 F1 "shift_event" payloads (ShiftWorkflowEvent, triggers 351-355) at each ShiftsService site: a member joining (Source),
	/// leaving (RemovalKind Withdrawn / RemovedBySupervisor / Denied) with the roster change, days added or removed (one event per call, none
	/// when no date changed) and a shift deleted. Ids, names, counts, kinds and instants only: never a review note or reason.
	/// </summary>
	[TestFixture]
	public class ShiftWorkflowEventPublishingTests
	{
		private const int DepartmentId = 61;
		private const int ShiftId = 10;
		private const int ShiftDayId = 55;
		private const int CrisisTeam = 100;

		private Mock<IShiftsRepository> _shiftsRepository;
		private Mock<IShiftPersonRepository> _shiftPersonRepository;
		private Mock<IShiftDaysRepository> _shiftDaysRepository;
		private Mock<IShiftGroupsRepository> _shiftGroupsRepository;
		private Mock<IShiftSignupRepository> _shiftSignupRepository;
		private Mock<IShiftSignupTradeRepository> _shiftSignupTradeRepository;
		private Mock<IPersonnelRolesService> _personnelRolesService;
		private Mock<IDepartmentsService> _departmentsService;
		private Mock<IDepartmentGroupsService> _departmentGroupsService;
		private Mock<IShiftGroupRolesRepository> _shiftGroupRolesRepository;
		private Mock<IEventAggregator> _eventAggregator;
		private Mock<IDepartmentSettingsService> _departmentSettingsService;

		private Department _department;
		private Shift _shift;
		private ShiftDay _day;
		private List<ShiftPerson> _personnel;
		private List<ShiftSignup> _signups;
		private List<ShiftGroup> _groups;
		private List<ShiftWorkflowEvent> _published;
		private ShiftsService _service;

		[SetUp]
		public void SetUp()
		{
			_shiftsRepository = new Mock<IShiftsRepository>();
			_shiftPersonRepository = new Mock<IShiftPersonRepository>();
			_shiftDaysRepository = new Mock<IShiftDaysRepository>();
			_shiftDaysRepository.Setup(x => x.LockMemberForAdmissionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_shiftGroupsRepository = new Mock<IShiftGroupsRepository>();
			_shiftSignupRepository = new Mock<IShiftSignupRepository>();
			_shiftSignupTradeRepository = new Mock<IShiftSignupTradeRepository>();
			_personnelRolesService = new Mock<IPersonnelRolesService>();
			_departmentsService = new Mock<IDepartmentsService>();
			_departmentGroupsService = new Mock<IDepartmentGroupsService>();
			_shiftGroupRolesRepository = new Mock<IShiftGroupRolesRepository>();
			_eventAggregator = new Mock<IEventAggregator>();
			_departmentSettingsService = new Mock<IDepartmentSettingsService>();
			_published = new List<ShiftWorkflowEvent>();

			_department = new Department { DepartmentId = DepartmentId, TimeZone = "UTC" };
			_personnel = new List<ShiftPerson>();
			_signups = new List<ShiftSignup>();
			_day = new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = DateTime.UtcNow.Date.AddDays(3) };
			_shift = new Shift
			{
				ShiftId = ShiftId,
				DepartmentId = DepartmentId,
				Name = "MCOT Day",
				Code = "MD",
				StartTime = "07:00",
				EndTime = "19:00",
				AssignmentType = (int)ShiftAssignmentTypes.Signup,
				Days = new List<ShiftDay> { _day },
				Personnel = _personnel
			};
			_groups = new List<ShiftGroup> { new ShiftGroup { ShiftGroupId = 1, ShiftId = ShiftId, DepartmentGroupId = CrisisTeam, Roles = new List<ShiftGroupRole>() } };

			_departmentsService.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(_department);
			_departmentsService.Setup(x => x.GetDepartmentMemberAsync(It.IsAny<string>(), DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync((string userId, int _, bool __) => new DepartmentMember { UserId = userId, DepartmentId = DepartmentId });
			_shiftsRepository.Setup(x => x.GetShiftAndDaysByShiftIdAsync(ShiftId)).ReturnsAsync(() => _shift);
			_shiftsRepository.Setup(x => x.GetByIdAsync(ShiftId)).ReturnsAsync(() => _shift);
			_shiftsRepository.Setup(x => x.GetShiftAndDaysByDepartmentIdAsync(DepartmentId)).ReturnsAsync(() => new List<Shift> { _shift });
			_shiftsRepository.Setup(x => x.DeleteAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_shiftPersonRepository.Setup(x => x.GetAllShiftPersonsByShiftIdAsync(ShiftId)).ReturnsAsync(() => _personnel);
			_shiftGroupsRepository.Setup(x => x.GetShiftGroupsByShiftIdAsync(ShiftId)).ReturnsAsync(_groups);
			_shiftGroupRolesRepository.Setup(x => x.GetShiftGroupRolesByGroupIdAsync(It.IsAny<int>())).ReturnsAsync(new List<ShiftGroupRole>());
			_shiftDaysRepository.Setup(x => x.GetShiftDayByIdAsync(ShiftDayId)).ReturnsAsync(() => _day);
			_shiftDaysRepository.Setup(x => x.GetAllShiftDaysByShiftIdAsync(ShiftId)).ReturnsAsync(() => _shift.Days.ToList());
			_shiftSignupRepository.Setup(x => x.GetAllShiftSignupsByShiftIdAndDateAsync(ShiftId, It.IsAny<DateTime>())).ReturnsAsync(() => _signups.ToList());
			_shiftSignupRepository.Setup(x => x.GetShiftSignupsByDepartmentIdAndDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(() => _signups.ToList());
			_shiftSignupRepository.Setup(x => x.GetByIdAsync(It.IsAny<object>())).ReturnsAsync((object id) => _signups.FirstOrDefault(x => x.ShiftSignupId == (int)id));
			_shiftSignupRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignup signup, CancellationToken _, bool __) =>
				{
					if (signup.ShiftSignupId == 0)
						signup.ShiftSignupId = 900;
					return signup;
				});
			_shiftSignupTradeRepository.Setup(x => x.GetShiftSignupTradesByDepartmentIdAsync(DepartmentId, It.IsAny<DateTime>())).ReturnsAsync(new List<ShiftSignupTrade>());
			_personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>());
			_departmentSettingsService.Setup(x => x.GetTextToCallNumberForDepartmentAsync(DepartmentId)).ReturnsAsync("");
			_eventAggregator.Setup(x => x.SendMessage(It.IsAny<ShiftWorkflowEvent>())).Callback((ShiftWorkflowEvent e) => _published.Add(e));

			_service = new ShiftsService(_shiftsRepository.Object, _shiftPersonRepository.Object, _shiftDaysRepository.Object, _shiftGroupsRepository.Object,
				_shiftSignupRepository.Object, _shiftSignupTradeRepository.Object, _personnelRolesService.Object, new Mock<IShiftSignupTradeUserRepository>().Object,
				new Mock<IShiftSignupTradeUserShiftsRepository>().Object, new Mock<IShiftStaffingRepository>().Object, new Mock<IShiftStaffingPersonRepository>().Object,
				_departmentsService.Object, _departmentGroupsService.Object, new Mock<IShiftGroupAssignmentsRepository>().Object, _shiftGroupRolesRepository.Object,
				_eventAggregator.Object, _departmentSettingsService.Object, roster: new Lazy<IRosterService>(BuildRoster),
				admission: Resgrid.Tests.Shifts.AdmissionFixture.Create(_shiftDaysRepository.Object, _shiftSignupRepository.Object, _departmentsService.Object, _departmentSettingsService.Object, _personnelRolesService.Object,
					new Lazy<IRosterService>(BuildRoster)));
		}

		private RosterService BuildRoster()
		{
			var reads = new Mock<IRosterReadRepository>();
			reads.Setup(x => x.GetShiftDefinitionsAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
			{
				_shift.Personnel = _personnel;
				_shift.Groups = _groups;
				return new List<Shift> { _shift };
			});
			reads.Setup(x => x.GetShiftDaysInRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, CancellationToken __) => _shift.Days.Where(d => d.Day.Date >= from.Date && d.Day.Date <= to.Date).ToList());
			var staffing = new Mock<IShiftStaffingService>();
			staffing.Setup(x => x.GetStaffingForRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<ShiftDayStaffing>());

			return new RosterService(reads.Object, _shiftsRepository.Object, _shiftDaysRepository.Object, _shiftSignupRepository.Object, _shiftSignupTradeRepository.Object,
				_departmentsService.Object, _personnelRolesService.Object, _departmentGroupsService.Object, _departmentSettingsService.Object,
				new Mock<IMemberLeaveService>().Object, null, new Mock<IDeploymentPersonnelRepository>().Object, new Mock<IDeploymentRepository>().Object,
				new Lazy<IShiftStaffingService>(() => staffing.Object), null, null, null, null);
		}

		private static void NoNotes(IEnumerable<ShiftWorkflowEvent> events, params string[] notes)
		{
			var json = JsonConvert.SerializeObject(events);
			foreach (var note in notes)
				json.Should().NotContain(note, "F1 payloads never carry note or reason text");
		}

		[Test]
		public async Task A_signup_that_needs_no_approval_publishes_the_member_added_and_the_roster_change()
		{
			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "alice");

			result.Success.Should().BeTrue();
			_published.Select(x => x.Change).Should().Equal(ShiftWorkflowChanges.ShiftSignupAdded, ShiftWorkflowChanges.ShiftRosterChanged);
			var added = _published[0];
			added.DepartmentId.Should().Be(DepartmentId);
			added.ShiftId.Should().Be(ShiftId);
			added.ShiftDayId.Should().Be(ShiftDayId);
			added.ShiftName.Should().Be("MCOT Day");
			added.ShiftCode.Should().Be("MD");
			added.AssignmentType.Should().Be("Signup");
			added.GroupId.Should().Be(CrisisTeam);
			added.MemberUserId.Should().Be("alice");
			added.Source.Should().Be("Signup");
			added.ActorUserId.Should().Be("alice");
			added.StartsOn.Should().Be(_day.Day.AddHours(7));
			added.EndsOn.Should().Be(_day.Day.AddHours(19));
			_published[1].MembersAdded.Should().Be(1);
			_published[1].MembersRemoved.Should().Be(0);
		}

		[Test]
		public async Task A_signup_waiting_for_approval_changes_nobody_until_approved()
		{
			_shift.RequireApproval = true;

			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "alice");

			_published.Should().BeEmpty();

			_signups.Add(result.Item);
			await _service.ReviewShiftSignupAsync(result.Item.ShiftSignupId, true, "supervisor", "welcome aboard");

			_published.Select(x => x.Change).Should().Equal(ShiftWorkflowChanges.ShiftSignupAdded, ShiftWorkflowChanges.ShiftRosterChanged);
			_published[0].ActorUserId.Should().Be("supervisor");
			NoNotes(_published, "welcome aboard");
		}

		[Test]
		public async Task Denying_a_request_is_a_removal_of_kind_Denied_with_no_roster_change()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 8, ShiftId = ShiftId, UserId = "bob", ShiftDay = _day.Day, ApprovalPending = true, DepartmentGroupId = CrisisTeam });

			await _service.ReviewShiftSignupAsync(8, false, "supervisor", "too many already");

			var removed = _published.Single();
			removed.Change.Should().Be(ShiftWorkflowChanges.ShiftSignupRemoved);
			removed.RemovalKind.Should().Be(ShiftsService.RemovalDenied);
			removed.MemberUserId.Should().Be("bob");
			NoNotes(_published, "too many already");
		}

		[Test]
		public async Task A_supervisor_taking_a_standing_member_off_a_day_is_RemovedBySupervisor_from_the_standing_roster()
		{
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });

			(await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "alice", "supervisor", "sick")).Success.Should().BeTrue();

			_published.Select(x => x.Change).Should().Equal(ShiftWorkflowChanges.ShiftSignupRemoved, ShiftWorkflowChanges.ShiftRosterChanged);
			_published.Should().OnlyContain(x => x.RemovalKind == ShiftsService.RemovalBySupervisor && x.Source == "Standing" && x.ActorUserId == "supervisor");
			_published[1].MembersRemoved.Should().Be(1);
			NoNotes(_published, "sick");
		}

		[Test]
		public async Task Taking_yourself_off_a_day_is_Withdrawn()
		{
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });

			await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "alice", "ALICE", null);

			_published.Should().OnlyContain(x => x.RemovalKind == ShiftsService.RemovalWithdrawn);
		}

		[Test]
		public async Task Changing_a_shifts_dates_publishes_one_event_with_the_counts_and_nothing_when_no_date_changed()
		{
			var kept = _day.Day;
			var added1 = kept.AddDays(7);
			var added2 = kept.AddDays(14);

			await _service.UpdateShiftDatesAsync(_shift, new List<ShiftDay> { new ShiftDay { Day = kept }, new ShiftDay { Day = added1 }, new ShiftDay { Day = added2 } });

			var changed = _published.Single();
			changed.Change.Should().Be(ShiftWorkflowChanges.ShiftDaysChanged);
			changed.DaysAdded.Should().Be(2);
			changed.DaysRemoved.Should().Be(0);
			changed.FirstDay.Should().Be(added1.Date);
			changed.LastDay.Should().Be(added2.Date);
			changed.ShiftDayId.Should().BeNull();

			_published.Clear();
			await _service.UpdateShiftDatesAsync(_shift, new List<ShiftDay> { new ShiftDay { Day = kept } });
			_published.Should().BeEmpty();

			await _service.UpdateShiftDatesAsync(_shift, new List<ShiftDay>());
			_published.Single().DaysRemoved.Should().Be(1);
		}

		[Test]
		public async Task Deleting_a_shift_publishes_ShiftDeleted()
		{
			_shiftSignupRepository.Setup(x => x.GetAllShiftSignupsByShiftIdAsync(ShiftId)).ReturnsAsync(new List<ShiftSignup>());

			(await _service.DeleteShift(_shift)).Should().BeTrue();

			var deleted = _published.Single();
			deleted.Change.Should().Be(ShiftWorkflowChanges.ShiftDeleted);
			deleted.ShiftId.Should().Be(ShiftId);
			deleted.ShiftName.Should().Be("MCOT Day");
		}

		[Test]
		public void Roster_sources_are_named_as_the_F1_contract_says()
		{
			ShiftsService.WorkflowSource(ShiftRosterSources.Assigned).Should().Be("Standing");
			ShiftsService.WorkflowSource(new ShiftSignup { Kind = (int)ShiftSignupKinds.SupervisorAssigned }).Should().Be("SupervisorAssigned");
			ShiftsService.WorkflowSource(new ShiftSignup()).Should().Be("Signup");
		}
	}
}
