using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public class ShiftsServiceSchedulingTests
	{
		private const int DepartmentId = 1;
		private const int ShiftId = 10;
		private const int ShiftDayId = 55;
		private const int CrisisTeam = 100;
		private const int PeerTeam = 200;
		private const int Clinician = 1;

		private Mock<IShiftsRepository> _shiftsRepository;
		private Mock<IShiftPersonRepository> _shiftPersonRepository;
		private Mock<IShiftDaysRepository> _shiftDaysRepository;
		private Mock<IShiftGroupsRepository> _shiftGroupsRepository;
		private Mock<IShiftSignupRepository> _shiftSignupRepository;
		private Mock<IShiftSignupTradeRepository> _shiftSignupTradeRepository;
		private Mock<IPersonnelRolesService> _personnelRolesService;
		private Mock<IShiftSignupTradeUserRepository> _shiftSignupTradeUserRepository;
		private Mock<IShiftSignupTradeUserShiftsRepository> _shiftSignupTradeUserShiftsRepository;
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
		private List<ShiftSignupTrade> _trades;
		private List<ShiftSignup> _saved;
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
			_shiftSignupTradeUserRepository = new Mock<IShiftSignupTradeUserRepository>();
			_shiftSignupTradeUserShiftsRepository = new Mock<IShiftSignupTradeUserShiftsRepository>();
			_departmentsService = new Mock<IDepartmentsService>();
			_departmentGroupsService = new Mock<IDepartmentGroupsService>();
			_shiftGroupRolesRepository = new Mock<IShiftGroupRolesRepository>();
			_eventAggregator = new Mock<IEventAggregator>();
			_departmentSettingsService = new Mock<IDepartmentSettingsService>();

			_department = new Department { DepartmentId = DepartmentId, TimeZone = "UTC" };
			_personnel = new List<ShiftPerson>();
			_signups = new List<ShiftSignup>();
			_trades = new List<ShiftSignupTrade>();
			_saved = new List<ShiftSignup>();

			_day = new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = DateTime.UtcNow.Date.AddDays(3) };
			_shift = new Shift
			{
				ShiftId = ShiftId,
				DepartmentId = DepartmentId,
				Name = "MCOT Day",
				StartTime = "07:00",
				EndTime = "19:00",
				AssignmentType = (int)ShiftAssignmentTypes.Signup,
				Days = new List<ShiftDay> { _day },
				// The department-wide load reads personnel straight off the shift (the JSON projection carries it).
				Personnel = _personnel
			};

			var groups = new List<ShiftGroup>
			{
				new ShiftGroup { ShiftGroupId = 1, ShiftId = ShiftId, DepartmentGroupId = CrisisTeam },
				new ShiftGroup { ShiftGroupId = 2, ShiftId = ShiftId, DepartmentGroupId = PeerTeam }
			};

			_departmentsService.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(_department);
			_departmentsService.Setup(x => x.GetDepartmentMemberAsync(It.IsAny<string>(), DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync((string userId, int _, bool __) => new DepartmentMember { UserId = userId, DepartmentId = DepartmentId });
			_shiftsRepository.Setup(x => x.GetShiftAndDaysByShiftIdAsync(ShiftId)).ReturnsAsync(() => _shift);
			_shiftsRepository.Setup(x => x.GetByIdAsync(ShiftId)).ReturnsAsync(() => _shift);
			_shiftsRepository.Setup(x => x.GetShiftAndDaysByDepartmentIdAsync(DepartmentId)).ReturnsAsync(() => new List<Shift> { _shift });
			_shiftPersonRepository.Setup(x => x.GetAllShiftPersonsByShiftIdAsync(ShiftId)).ReturnsAsync(() => _personnel);
			_shiftGroupsRepository.Setup(x => x.GetShiftGroupsByShiftIdAsync(ShiftId)).ReturnsAsync(groups);
			_shiftGroupRolesRepository.Setup(x => x.GetShiftGroupRolesByGroupIdAsync(1))
				.ReturnsAsync(new List<ShiftGroupRole> { new ShiftGroupRole { ShiftGroupId = 1, PersonnelRoleId = Clinician, Required = 1 } });
			_shiftDaysRepository.Setup(x => x.GetShiftDayByIdAsync(ShiftDayId)).ReturnsAsync(() => _day);
			_shiftSignupRepository.Setup(x => x.GetAllShiftSignupsByShiftIdAndDateAsync(ShiftId, It.IsAny<DateTime>()))
				.ReturnsAsync(() => _signups.ToList());
			_shiftSignupRepository.Setup(x => x.GetShiftSignupsByDepartmentIdAndDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(() => _signups.ToList());
			_shiftSignupRepository.Setup(x => x.GetByIdAsync(It.IsAny<object>()))
				.ReturnsAsync((object id) => _signups.FirstOrDefault(x => x.ShiftSignupId == (int)id));
			_shiftSignupRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignup signup, CancellationToken _, bool __) =>
				{
					if (signup.ShiftSignupId == 0)
						signup.ShiftSignupId = 900 + _saved.Count;

					_saved.Add(signup);
					return signup;
				});
			_shiftSignupTradeRepository.Setup(x => x.GetShiftSignupTradesByDepartmentIdAsync(DepartmentId, It.IsAny<DateTime>()))
				.ReturnsAsync(() => _trades.ToList());
			_personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
				{
					{ "clinician", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Clinician, Name = "Clinician" } } }
				});
			_departmentSettingsService.Setup(x => x.GetTextToCallNumberForDepartmentAsync(DepartmentId)).ReturnsAsync("");

			_groups = groups;
			_service = new ShiftsService(_shiftsRepository.Object, _shiftPersonRepository.Object, _shiftDaysRepository.Object, _shiftGroupsRepository.Object,
				_shiftSignupRepository.Object, _shiftSignupTradeRepository.Object, _personnelRolesService.Object, _shiftSignupTradeUserRepository.Object,
				_shiftSignupTradeUserShiftsRepository.Object, new Mock<IShiftStaffingRepository>().Object, new Mock<IShiftStaffingPersonRepository>().Object,
				_departmentsService.Object, _departmentGroupsService.Object, new Mock<IShiftGroupAssignmentsRepository>().Object, _shiftGroupRolesRepository.Object,
				_eventAggregator.Object, _departmentSettingsService.Object, roster: new Lazy<IRosterService>(() => BuildRoster(null)),
				admission: Resgrid.Tests.Shifts.AdmissionFixture.Create(_shiftDaysRepository.Object, _shiftSignupRepository.Object, _departmentsService.Object, _departmentSettingsService.Object, _personnelRolesService.Object,
					new Lazy<IRosterService>(() => BuildRoster(null))));
		}

		private List<ShiftGroup> _groups;

		/// <summary>
		/// The SM1 roster service over this fixture's mocks: definitions are the fixture's shift (roster, and groups with the clinician
		/// requirement on the crisis team, as the department read loads them), days are the fixture's days in the asked range.
		/// </summary>
		private RosterService BuildRoster(IMemberLeaveService leave)
		{
			var allDays = _shift.Days?.ToList() ?? new List<ShiftDay>();
			var reads = new Mock<IRosterReadRepository>();
			reads.Setup(x => x.GetShiftDefinitionsAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
			{
				_shift.Personnel = _personnel;
				// The group roles as each test set them up (the department read joins them in one query).
				foreach (var group in _groups)
					group.Roles = _shiftGroupRolesRepository.Object.GetShiftGroupRolesByGroupIdAsync(group.ShiftGroupId).GetAwaiter().GetResult()?.ToList()
						?? new List<ShiftGroupRole>();
				_shift.Groups = _groups;
				return new List<Shift> { _shift };
			});
			reads.Setup(x => x.GetShiftDaysInRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, CancellationToken __) => allDays.Where(d => d.Day.Date >= from.Date && d.Day.Date <= to.Date).ToList());

			return new RosterService(reads.Object, _shiftsRepository.Object, _shiftDaysRepository.Object, _shiftSignupRepository.Object, _shiftSignupTradeRepository.Object,
				_departmentsService.Object, _personnelRolesService.Object, _departmentGroupsService.Object, _departmentSettingsService.Object,
				leave ?? new Mock<IMemberLeaveService>().Object, null, new Mock<IDeploymentPersonnelRepository>().Object, new Mock<IDeploymentRepository>().Object,
				new Lazy<IShiftStaffingService>(() => NoStaticCrews()), null, null, null, null);
		}

		/// <summary>D6: static crews count by default, so the roster reads them; these tests have none.</summary>
		private static IShiftStaffingService NoStaticCrews()
		{
			var staffing = new Mock<IShiftStaffingService>();
			staffing.Setup(x => x.GetStaffingForRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<ShiftDayStaffing>());
			return staffing.Object;
		}

		[Test]
		public async Task Signup_on_a_shift_that_requires_approval_waits_for_a_supervisor()
		{
			_shift.RequireApproval = true;

			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "clinician");

			result.Success.Should().BeTrue();
			result.Item.ApprovalPending.Should().BeTrue();
			result.Item.DepartmentGroupId.Should().Be(CrisisTeam);
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftRosterChangedEvent>(e =>
				e.ChangeType == ShiftQueueTypes.SignupPendingApproval && e.ShiftSignupId == result.Item.ShiftSignupId)), Times.Once);
		}

		[Test]
		public async Task Signup_without_approval_goes_straight_on_the_roster()
		{
			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, PeerTeam, "someone");

			result.Success.Should().BeTrue();
			result.Item.ApprovalPending.Should().BeFalse();
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<ShiftRosterChangedEvent>()), Times.Never);
		}

		[Test]
		public async Task Signup_must_pick_a_group_that_is_on_the_shift()
		{
			(await _service.SignupUserForShiftDayAsync(ShiftDayId, 999, "someone")).Error.Should().Be(ShiftActionErrors.InvalidGroup);
			(await _service.SignupUserForShiftDayAsync(ShiftDayId, null, "someone")).Error.Should().Be(ShiftActionErrors.InvalidGroup);
			(await _service.SignupUserForShiftDayAsync(ShiftDayId, 0, "someone")).Error.Should().Be(ShiftActionErrors.InvalidGroup);
		}

		[Test]
		public async Task Signup_is_refused_for_someone_already_on_the_day()
		{
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "someone", GroupId = CrisisTeam });

			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, PeerTeam, "someone");

			result.Error.Should().Be(ShiftActionErrors.AlreadySignedUp);
		}

		[Test]
		public async Task Signup_is_refused_once_the_day_is_over()
		{
			_day.Day = DateTime.UtcNow.Date.AddDays(-3);

			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "someone");

			result.Error.Should().Be(ShiftActionErrors.DayInPast);
		}

		[Test]
		public async Task Signup_needs_one_of_the_groups_roles()
		{
			// The crisis team needs a clinician; "someone" holds no role.
			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "someone");

			result.Error.Should().Be(ShiftActionErrors.RoleRequired);
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task Signup_stops_at_the_groups_slots_and_a_pending_signup_holds_one()
		{
			SetupClinicians("clinician", "clinician2");
			_signups.Add(new ShiftSignup { ShiftSignupId = 1, ShiftId = ShiftId, ShiftDay = _day.Day, UserId = "clinician", DepartmentGroupId = CrisisTeam, ApprovalPending = true });

			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "clinician2");

			result.Error.Should().Be(ShiftActionErrors.GroupFull);
			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task Signup_fills_optional_slots_after_the_required_ones()
		{
			SetupClinicians("clinician", "clinician2", "clinician3");
			_shiftGroupRolesRepository.Setup(x => x.GetShiftGroupRolesByGroupIdAsync(1))
				.ReturnsAsync(new List<ShiftGroupRole> { new ShiftGroupRole { ShiftGroupId = 1, PersonnelRoleId = Clinician, Required = 1, Optional = 1 } });
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "clinician", GroupId = CrisisTeam });

			(await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "clinician2")).Success.Should().BeTrue();
			_signups.AddRange(_saved);

			(await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "clinician3")).Error.Should().Be(ShiftActionErrors.GroupFull);
		}

		[Test]
		public async Task Department_over_signup_setting_skips_the_slot_count_only()
		{
			SetupClinicians("clinician", "clinician2");
			_departmentSettingsService.Setup(x => x.GetAllowShiftOverSignupAsync(DepartmentId)).ReturnsAsync(true);
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "clinician", GroupId = CrisisTeam });

			(await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "clinician2")).Success.Should().BeTrue();
			(await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "someone")).Error.Should().Be(ShiftActionErrors.RoleRequired);
		}

		[Test]
		public async Task A_supervisor_can_still_assign_past_the_groups_slots()
		{
			SetupClinicians("clinician", "clinician2");
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "clinician", GroupId = CrisisTeam });

			var result = await _service.AssignUserToShiftDayAsync(ShiftDayId, "clinician2", CrisisTeam, "supervisor");

			result.Success.Should().BeTrue();
		}

		[Test]
		public async Task New_shifts_are_always_saved_as_manual()
		{
			_shiftsRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((Shift shift, CancellationToken _, bool __) => shift);

			var created = await _service.SaveShiftAsync(new Shift { DepartmentId = DepartmentId, Name = "B", ScheduleType = (int)ShiftScheduleTypes.TwentyFourFortyEight });
			var legacy = await _service.SaveShiftAsync(new Shift { ShiftId = 77, DepartmentId = DepartmentId, Name = "Old", ScheduleType = (int)ShiftScheduleTypes.TwentyFourSeventyTwo });

			created.ScheduleType.Should().Be((int)ShiftScheduleTypes.Manual);
			legacy.ScheduleType.Should().Be((int)ShiftScheduleTypes.TwentyFourSeventyTwo, "rows stored with an older type keep it");
		}

		private void SetupClinicians(params string[] userIds)
		{
			_personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId))
				.ReturnsAsync(userIds.ToDictionary(x => x, x => new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Clinician, Name = "Clinician" } }));
		}

		[Test]
		public async Task Removing_a_standing_roster_person_takes_them_off_that_day_only()
		{
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });

			var result = await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "alice", "supervisor", "sick");

			result.Success.Should().BeTrue();
			var marker = _saved.Single();
			marker.UserId.Should().Be("alice");
			marker.Denied.Should().BeTrue();
			marker.Kind.Should().Be((int)ShiftSignupKinds.Removal, "D20: a removal is its own kind, scoped to its group");
			marker.DepartmentGroupId.Should().Be(CrisisTeam);
			marker.ShiftDay.Should().Be(_day.Day);
			marker.ReviewNote.Should().Be("sick");
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftRosterChangedEvent>(e => e.ChangeType == ShiftQueueTypes.DayRemoved)), Times.Once);

			// The same data now resolves to an empty day, while the standing roster itself is untouched.
			_signups.Add(marker);
			var schedule = await _service.GetShiftDayScheduleAsync(ShiftDayId);
			schedule.Roster.Should().BeEmpty();
			_personnel.Should().ContainSingle();
		}

		[Test]
		public async Task Removing_someone_who_is_not_on_the_day_fails()
		{
			var result = await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "nobody", "supervisor", null);

			result.Error.Should().Be(ShiftActionErrors.NotOnShift);
		}

		[Test]
		public async Task Assigning_brings_back_a_person_who_was_removed_for_the_day()
		{
			var removed = new ShiftSignup { ShiftSignupId = 7, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam, Denied = true };
			_signups.Add(removed);

			var result = await _service.AssignUserToShiftDayAsync(ShiftDayId, "alice", PeerTeam, "supervisor");

			result.Success.Should().BeTrue();
			result.Item.ShiftSignupId.Should().Be(7);
			result.Item.Denied.Should().BeFalse();
			result.Item.DepartmentGroupId.Should().Be(PeerTeam);
			result.Item.AssignedByUserId.Should().Be("supervisor");
		}

		[Test]
		public async Task Assigning_in_another_group_leaves_that_groups_removal_in_place()
		{
			// SM2: a removal in one group is never reused for another group (a day-only move of a standing member keeps the removal that
			// takes them out of their standing group, and adds a new row in the other group).
			var removed = new ShiftSignup { ShiftSignupId = 7, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = CrisisTeam, Denied = true,
				Kind = (int)ShiftSignupKinds.Removal };
			_signups.Add(removed);

			var result = await _service.AssignUserToShiftDayAsync(ShiftDayId, "alice", PeerTeam, "supervisor");

			result.Success.Should().BeTrue();
			result.Item.ShiftSignupId.Should().NotBe(7);
			result.Item.DepartmentGroupId.Should().Be(PeerTeam);
			removed.Denied.Should().BeTrue();
			removed.DepartmentGroupId.Should().Be(CrisisTeam);
		}

		[Test]
		public async Task Assigning_someone_already_on_duty_in_that_group_fails()
		{
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });

			var result = await _service.AssignUserToShiftDayAsync(ShiftDayId, "alice", CrisisTeam, "supervisor");

			result.Error.Should().Be(ShiftActionErrors.AlreadyOnRoster);
		}

		[Test]
		public async Task Reviewing_a_signup_that_is_not_pending_fails()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 8, ShiftId = ShiftId, UserId = "bob", ShiftDay = _day.Day });

			var result = await _service.ReviewShiftSignupAsync(8, true, "supervisor", null);

			result.Error.Should().Be(ShiftActionErrors.NotPending);
		}

		[Test]
		public async Task Denying_a_pending_signup_records_the_review()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 8, ShiftId = ShiftId, UserId = "bob", ShiftDay = _day.Day, ApprovalPending = true });

			var result = await _service.ReviewShiftSignupAsync(8, false, "supervisor", "full");

			result.Success.Should().BeTrue();
			result.Item.ApprovalPending.Should().BeFalse();
			result.Item.Denied.Should().BeTrue();
			result.Item.ReviewedByUserId.Should().Be("supervisor");
			result.Item.ReviewNote.Should().Be("full");
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftRosterChangedEvent>(e => e.ChangeType == ShiftQueueTypes.SignupReviewed)), Times.Once);
		}

		[Test]
		public async Task Needs_count_the_resolved_roster_for_assigned_shifts_too()
		{
			_shift.AssignmentType = (int)ShiftAssignmentTypes.Assigned;
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "clinician", GroupId = CrisisTeam });

			var needs = await _service.GetShiftDayNeedsAsync(ShiftDayId);

			needs.Should().NotBeNull();
			needs[CrisisTeam][Clinician].Should().Be(0);
			(await _service.IsShiftDayFilledAsync(ShiftDayId)).Should().BeTrue();
		}

		[Test]
		public async Task On_duty_follows_a_night_shift_past_midnight_and_skips_pending_people()
		{
			_shift.StartTime = "19:00";
			_shift.EndTime = "07:00";
			_day.Day = new DateTime(2026, 10, 5);
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });
			_signups.Add(new ShiftSignup { ShiftSignupId = 3, ShiftId = ShiftId, UserId = "bob", ShiftDay = _day.Day, DepartmentGroupId = CrisisTeam, ApprovalPending = true });

			var afterMidnight = new DateTime(2026, 10, 6, 2, 0, 0, DateTimeKind.Utc);
			var nextMorning = new DateTime(2026, 10, 6, 8, 0, 0, DateTimeKind.Utc);

			(await _service.GetOnDutyUserIdsForGroupAsync(DepartmentId, CrisisTeam, afterMidnight)).Should().BeEquivalentTo(new[] { "alice" });
			(await _service.GetOnDutyUserIdsForGroupAsync(DepartmentId, CrisisTeam, nextMorning)).Should().BeEmpty();
		}

		[Test]
		public async Task Days_running_at_any_moment_of_an_interval_are_read_not_only_those_running_at_its_ends()
		{
			// 08:05 to 10:05: a 09:00-10:00 day runs at neither end.
			_shift.StartTime = "09:00";
			_shift.EndTime = "10:00";
			_day.Day = new DateTime(2026, 10, 5);
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });
			var from = new DateTime(2026, 10, 5, 8, 5, 0, DateTimeKind.Utc);

			(await _service.GetShiftDaySchedulesOverlappingAsync(DepartmentId, from, from.AddHours(2))).Should().ContainSingle(x => x.Day.ShiftDayId == ShiftDayId);
			(await _service.GetShiftDaySchedulesOverlappingAsync(DepartmentId, from.AddHours(2), from.AddHours(3))).Should().BeEmpty("the day ended at 10:00");
			(await _service.GetShiftDaySchedulesOverlappingAsync(DepartmentId, from.AddHours(-2), from.AddMinutes(-10))).Should().BeEmpty("it had not started");
		}

		[Test]
		public async Task Leave_is_read_through_the_end_of_a_day_longer_than_two_days()
		{
			var leave = new Mock<IMemberLeaveService>();
			leave.Setup(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<MemberLeavePeriod>());
			var service = new ShiftsService(_shiftsRepository.Object, _shiftPersonRepository.Object, _shiftDaysRepository.Object, _shiftGroupsRepository.Object,
				_shiftSignupRepository.Object, _shiftSignupTradeRepository.Object, _personnelRolesService.Object, _shiftSignupTradeUserRepository.Object,
				_shiftSignupTradeUserShiftsRepository.Object, new Mock<IShiftStaffingRepository>().Object, new Mock<IShiftStaffingPersonRepository>().Object,
				_departmentsService.Object, _departmentGroupsService.Object, new Mock<IShiftGroupAssignmentsRepository>().Object, _shiftGroupRolesRepository.Object,
				_eventAggregator.Object, _departmentSettingsService.Object, memberLeaveService: leave.Object, roster: new Lazy<IRosterService>(() => BuildRoster(leave.Object)),
				admission: Resgrid.Tests.Shifts.AdmissionFixture.Create(_shiftDaysRepository.Object, _shiftSignupRepository.Object, _departmentsService.Object, _departmentSettingsService.Object, _personnelRolesService.Object,
					new Lazy<IRosterService>(() => BuildRoster(leave.Object))));

			// 72 hours from 08:00 on the 1st, to 08:00 on the 4th: a fixed two days (to the 3rd) missed leave that starts on the 3rd.
			_shift.StartTime = "08:00";
			_shift.EndTime = null;
			_shift.Hours = 72;
			_day.Day = new DateTime(2026, 12, 1);

			await service.GetShiftDayScheduleAsync(ShiftDayId);
			await service.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, new DateTime(2026, 12, 1), new DateTime(2026, 12, 1));

			leave.Verify(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.Is<DateTime>(t => t >= new DateTime(2026, 12, 4, 8, 0, 0))),
				Times.Exactly(2));
		}

		[Test]
		public async Task An_overlap_query_reads_leave_through_the_end_of_an_upcoming_day_longer_than_a_day()
		{
			var leave = new Mock<IMemberLeaveService>();
			leave.Setup(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<MemberLeavePeriod>());
			var service = WithLeave(leave);

			// 72 hours from 08:00: an upcoming day is off when leave covers any part of it, so leave that begins on its third day must be read.
			_shift.StartTime = "08:00";
			_shift.EndTime = null;
			_shift.Hours = 72;
			var date = DateTime.UtcNow.Date.AddDays(10);
			_day.Day = date;

			await service.GetShiftDaySchedulesOverlappingAsync(DepartmentId, date.AddHours(7), date.AddHours(9));

			leave.Verify(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.Is<DateTime>(t => t >= date.AddDays(4))), Times.AtLeastOnce);
		}

		private ShiftsService WithLeave(Mock<IMemberLeaveService> leave) =>
			new ShiftsService(_shiftsRepository.Object, _shiftPersonRepository.Object, _shiftDaysRepository.Object, _shiftGroupsRepository.Object,
				_shiftSignupRepository.Object, _shiftSignupTradeRepository.Object, _personnelRolesService.Object, _shiftSignupTradeUserRepository.Object,
				_shiftSignupTradeUserShiftsRepository.Object, new Mock<IShiftStaffingRepository>().Object, new Mock<IShiftStaffingPersonRepository>().Object,
				_departmentsService.Object, _departmentGroupsService.Object, new Mock<IShiftGroupAssignmentsRepository>().Object, _shiftGroupRolesRepository.Object,
				_eventAggregator.Object, _departmentSettingsService.Object, memberLeaveService: leave.Object, roster: new Lazy<IRosterService>(() => BuildRoster(leave.Object)),
				admission: Resgrid.Tests.Shifts.AdmissionFixture.Create(_shiftDaysRepository.Object, _shiftSignupRepository.Object, _departmentsService.Object, _departmentSettingsService.Object, _personnelRolesService.Object,
					new Lazy<IRosterService>(() => BuildRoster(leave.Object))));

		/// <summary>alice on the 07:00-19:00 day, with off-duty leave from 14:00 that day to the next.</summary>
		private ShiftsService AliceLeavesAtTwoPm(DateTime day)
		{
			_day.Day = day;
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });
			var leave = new Mock<IMemberLeaveService>();
			leave.Setup(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<MemberLeavePeriod>
			{
				new MemberLeavePeriod { DepartmentId = DepartmentId, UserId = "alice", StartsOn = day.Date.AddHours(14), EndsOn = day.Date.AddDays(1), OffDuty = true }
			});
			return WithLeave(leave);
		}

		[Test]
		public async Task Leave_that_begins_part_way_through_a_day_not_yet_started_takes_the_member_off_it()
		{
			var service = AliceLeavesAtTwoPm(DateTime.UtcNow.Date.AddDays(3));

			var schedule = await service.GetShiftDayScheduleAsync(ShiftDayId);

			schedule.Roster.Single(x => x.UserId == "alice").OnLeave.Should().BeTrue("planning for the day must not count her for its whole window");
			schedule.LeaveUnavailable.Should().BeFalse();
		}

		[Test]
		public async Task Leave_that_began_part_way_through_a_day_that_has_ended_keeps_the_hours_before_it()
		{
			var service = AliceLeavesAtTwoPm(DateTime.UtcNow.Date.AddDays(-3));

			var schedule = await service.GetShiftDayScheduleAsync(ShiftDayId);

			schedule.Roster.Single(x => x.UserId == "alice").OnLeave.Should().BeFalse("she worked the day until her leave began");
		}

		[Test]
		public async Task A_schedule_says_so_when_its_leave_could_not_be_read()
		{
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });
			var leave = new Mock<IMemberLeaveService>();
			leave.Setup(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ThrowsAsync(new TimeoutException("leave"));
			var service = WithLeave(leave);

			var single = await service.GetShiftDayScheduleAsync(ShiftDayId);
			var range = await service.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, _day.Day, _day.Day);

			single.LeaveUnavailable.Should().BeTrue();
			single.Roster.Should().Contain(x => x.UserId == "alice", "the roster still builds");
			range.Should().OnlyContain(x => x.LeaveUnavailable);
			(await _service.GetShiftDayScheduleAsync(ShiftDayId)).LeaveUnavailable.Should().BeFalse("no leave service is not a failed read");
		}

		[Test]
		public async Task On_duty_includes_ungrouped_standing_roster_members_of_the_group()
		{
			_day.Day = new DateTime(2026, 10, 5);
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "member" });
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "outsider" });
			_departmentGroupsService.Setup(x => x.GetAllMembersForGroupAsync(PeerTeam))
				.ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "member" } });

			var onDuty = await _service.GetOnDutyUserIdsForGroupsAsync(DepartmentId, new[] { PeerTeam }, new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc));

			onDuty[PeerTeam].Should().BeEquivalentTo(new[] { "member" });
		}

		[Test]
		public async Task Finishing_a_trade_on_an_approval_shift_waits_for_a_supervisor()
		{
			_shift.RequireApproval = true;
			var source = new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = CrisisTeam };
			_signups.Add(source);
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5 };
			SetupMembers("alice", "bob");
			SetupTrade(trade, new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob", Offered = true });

			var result = await _service.FinishTradeAsync(50, "alice", "bob", null);

			result.Success.Should().BeTrue();
			trade.UserId.Should().Be("bob");
			trade.ApprovalPending.Should().BeTrue();
			trade.IsTradeComplete().Should().BeFalse();
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftRosterChangedEvent>(e => e.ChangeType == ShiftQueueTypes.TradePendingApproval)), Times.Once);
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<ShiftTradeFilledEvent>()), Times.Never);
		}

		[Test]
		public async Task Finishing_a_trade_only_accepts_someone_who_offered()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			SetupTrade(new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5 },
				new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob", Offered = false },
				new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "carol", Offered = true, Declined = true });

			(await _service.FinishTradeAsync(50, "alice", "bob", null)).Error.Should().Be(ShiftActionErrors.InvalidOffer);
			(await _service.FinishTradeAsync(50, "alice", "carol", null)).Error.Should().Be(ShiftActionErrors.InvalidOffer);
			(await _service.FinishTradeAsync(50, "mallory", "bob", null)).Error.Should().Be(ShiftActionErrors.NotAllowed);
		}

		[Test]
		public async Task Answering_a_trade_matches_the_participant_whatever_the_user_id_case()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			var bob = new ShiftSignupTradeUser { ShiftSignupTradeUserId = 3, ShiftSignupTradeId = 50, UserId = "bob" };
			SetupTrade(new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5 }, bob);

			var result = await _service.RespondToTradeAsync(50, "BOB", false, "busy", null);

			result.Success.Should().BeTrue();
			bob.Declined.Should().BeTrue();
			_shiftSignupTradeUserRepository.Verify(x => x.SaveOrUpdateAsync(bob, It.IsAny<CancellationToken>(), true), Times.Once);
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<ShiftTradeRejectedEvent>()), Times.Once);
		}

		[Test]
		public async Task Approving_a_pending_trade_makes_it_take_effect()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, UserId = "bob", ApprovalPending = true };
			SetupTrade(trade);

			var result = await _service.ReviewTradeAsync(50, true, "supervisor", null);

			result.Success.Should().BeTrue();
			trade.ApprovalPending.Should().BeFalse();
			trade.IsTradeComplete().Should().BeTrue();
			trade.ReviewedByUserId.Should().Be("supervisor");
		}

		[Test]
		public async Task Requesting_a_trade_as_a_standing_roster_person_creates_their_day_slot()
		{
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });
			_departmentsService.Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentMember> { new DepartmentMember { UserId = "alice" }, new DepartmentMember { UserId = "bob" } });
			_shiftSignupTradeRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignupTrade>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignupTrade t, CancellationToken _, bool __) => { t.ShiftSignupTradeId = 77; return t; });
			_shiftSignupRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignup s, CancellationToken _, bool __) => { s.ShiftSignupId = 901; _signups.Add(s); return s; });

			var result = await _service.RequestTradeAsync(ShiftDayId, "alice", new List<string> { "bob", "alice", "" }, "family");

			result.Success.Should().BeTrue();
			var slot = _signups.Single();
			slot.UserId.Should().Be("alice");
			slot.DepartmentGroupId.Should().Be(CrisisTeam);
			result.Item.SourceShiftSignupId.Should().Be(901);
			result.Item.Users.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "bob" });
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftTradeRequestedEvent>(e => e.ShiftSignupTradeId == 77)), Times.Once);
		}

		[Test]
		public async Task Requesting_a_trade_naming_nobody_opens_it_to_everyone_eligible()
		{
			_personnel.Add(new ShiftPerson { ShiftId = ShiftId, UserId = "alice", GroupId = CrisisTeam });
			ShiftSignupTrade saved = null;
			_shiftSignupTradeRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignupTrade>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignupTrade t, CancellationToken _, bool __) => { t.ShiftSignupTradeId = 78; saved = t; return t; });
			_shiftSignupRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignup x, CancellationToken _, bool __) => { x.ShiftSignupId = 902; _signups.Add(x); return x; });

			// Naming only yourself is naming nobody.
			var result = await _service.RequestTradeAsync(ShiftDayId, "alice", new List<string> { "alice" }, "vacation");

			result.Success.Should().BeTrue();
			saved.IsOpen.Should().BeTrue();
			saved.Users.Should().BeEmpty();
			saved.SourceUserId.Should().Be("alice");
			saved.DepartmentId.Should().Be(DepartmentId);
			saved.SourceDay.Should().Be(_day.Day.Date);
			saved.RequestedOn.Should().NotBeNull();
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftTradeRequestedEvent>(e => e.ShiftSignupTradeId == 78)), Times.Once);
		}

		[Test]
		public async Task Eligibility_requires_the_slot_roles_the_requester_holds_and_not_being_on_the_day()
		{
			var source = new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "clinician", ShiftDay = _day.Day, DepartmentGroupId = CrisisTeam };
			_signups.Add(source);
			_signups.Add(new ShiftSignup { ShiftSignupId = 6, ShiftId = ShiftId, UserId = "busy", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam });
			SetupMembers("clinician", "nurse", "busy", "other-clinician");
			_personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
				{
					{ "clinician", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Clinician } } },
					{ "other-clinician", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Clinician } } }
				});
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true };
			SetupTrade(trade);

			var eligibility = await _service.GetTradeEligibilityAsync(await _service.GetShiftTradeByIdAsync(50));

			eligibility.Check("other-clinician").Should().Be(ShiftActionErrors.None);
			eligibility.Check("nurse").Should().Be(ShiftActionErrors.NotEligible);
			eligibility.Check("busy").Should().Be(ShiftActionErrors.AlreadyOnRoster);
			eligibility.Check("clinician").Should().Be(ShiftActionErrors.NotAllowed);
			eligibility.Check("stranger").Should().Be(ShiftActionErrors.NotAllowed);
			eligibility.EligibleUserIds().Should().BeEquivalentTo(new[] { "other-clinician" });
		}

		[Test]
		public async Task Applying_to_an_open_trade_adds_the_applicant_with_an_offer()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam });
			SetupMembers("alice", "bob");
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true };
			var users = new List<ShiftSignupTradeUser>();
			SetupTrade(trade);
			_shiftSignupTradeUserRepository.Setup(x => x.GetShiftSignupTradeUsersByTradeIdAsync(50)).ReturnsAsync(() => users.ToList());
			_shiftSignupTradeUserRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignupTradeUser>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignupTradeUser u, CancellationToken _, bool __) => { if (!users.Contains(u)) users.Add(u); return u; });

			var result = await _service.RespondToTradeAsync(50, "bob", true, "happy to", null);

			result.Success.Should().BeTrue();
			users.Should().ContainSingle(x => x.UserId == "bob" && x.Offered && !x.Declined && x.Reason == "happy to" && x.RespondedOn.HasValue);
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftTradeProposedEvent>(e => e.UserId == "bob")), Times.Once);
		}

		[Test]
		public async Task Applying_to_an_open_trade_is_refused_for_someone_already_on_the_day()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam });
			_signups.Add(new ShiftSignup { ShiftSignupId = 6, ShiftId = ShiftId, UserId = "bob", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam });
			SetupMembers("alice", "bob");
			SetupTrade(new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true });

			var result = await _service.RespondToTradeAsync(50, "bob", true, null, null);

			result.Error.Should().Be(ShiftActionErrors.AlreadyOnRoster);
			_shiftSignupTradeUserRepository.Verify(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignupTradeUser>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task Applying_to_a_targeted_trade_you_were_not_asked_to_take_is_not_allowed()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			SetupMembers("alice", "bob", "carol");
			SetupTrade(new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5 }, new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob" });

			(await _service.RespondToTradeAsync(50, "carol", true, null, null)).Error.Should().Be(ShiftActionErrors.NotAllowed);
		}

		[Test]
		public async Task An_approvers_pick_takes_effect_without_waiting_for_approval()
		{
			_shift.RequireApproval = true;
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = CrisisTeam });
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true };
			SetupMembers("alice", "bob");
			SetupTrade(trade, new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob", Offered = true });

			var result = await _service.PickTradeOfferAsync(50, "captain", true, "bob", null);

			result.Success.Should().BeTrue();
			trade.UserId.Should().Be("bob");
			trade.ApprovalPending.Should().BeFalse();
			trade.ReviewedByUserId.Should().Be("captain");
			trade.IsTradeComplete().Should().BeTrue();
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftTradeFilledEvent>(e => e.UserId == "bob")), Times.Once);
		}

		[Test]
		public async Task A_pick_waits_for_an_approver_when_the_trade_rules_cannot_be_read()
		{
			// The shift itself does not require approval; the department's trade rules fail to read: an approver checks the pick.
			var ledger = new Mock<IShiftTradeLedgerService>();
			ledger.Setup(x => x.NeedsApprovalAsync(It.IsAny<ShiftSignupTrade>(), false)).ThrowsAsync(new InvalidOperationException("ledger down"));
			var service = new ShiftsService(_shiftsRepository.Object, _shiftPersonRepository.Object, _shiftDaysRepository.Object, _shiftGroupsRepository.Object,
				_shiftSignupRepository.Object, _shiftSignupTradeRepository.Object, _personnelRolesService.Object, _shiftSignupTradeUserRepository.Object,
				_shiftSignupTradeUserShiftsRepository.Object, new Mock<IShiftStaffingRepository>().Object, new Mock<IShiftStaffingPersonRepository>().Object,
				_departmentsService.Object, _departmentGroupsService.Object, new Mock<IShiftGroupAssignmentsRepository>().Object, _shiftGroupRolesRepository.Object,
				_eventAggregator.Object, _departmentSettingsService.Object, Mock.Of<IShiftAdmissionService>(), roster: new Lazy<IRosterService>(() => BuildRoster(null)),
				tradeLedger: new Lazy<IShiftTradeLedgerService>(() => ledger.Object));
			_shift.RequireApproval = false;
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = CrisisTeam });
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true };
			SetupMembers("alice", "bob");
			SetupTrade(trade, new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob", Offered = true });

			var result = await service.PickTradeOfferAsync(50, "alice", false, "bob", null);

			result.Success.Should().BeTrue();
			trade.UserId.Should().Be("bob");
			trade.ApprovalPending.Should().BeTrue("a rule that cannot be read sends the pick to an approver, never past them");
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<ShiftTradeFilledEvent>()), Times.Never);
		}

		[Test]
		public async Task A_trade_of_a_day_its_owner_was_taken_off_takes_no_offers_and_no_pick()
		{
			var source = new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam, Denied = true };
			_signups.Add(source);
			SetupMembers("alice", "bob", "carol");
			// Closed by the removal: denied, with nobody picked.
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true, Denied = true };
			SetupTrade(trade, new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob", Offered = true });
			_trades.Add(trade);

			(await _service.RespondToTradeAsync(50, "carol", true, null, null)).Error.Should().Be(ShiftActionErrors.InvalidRequest);
			(await _service.PickTradeOfferAsync(50, "alice", false, "bob", null)).Error.Should().Be(ShiftActionErrors.InvalidRequest);
			(await _service.PickTradeOfferAsync(50, "captain", true, "bob", null)).Error.Should().Be(ShiftActionErrors.InvalidRequest);
			(await _service.GetOpenTradesAsync(DepartmentId)).Should().BeEmpty();
			_shiftSignupTradeRepository.Verify(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignupTrade>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);

			// A pick a supervisor denied, with the owner still on the day, stays open.
			source.Denied = false;
			(await _service.PickTradeOfferAsync(50, "captain", true, "bob", null)).Success.Should().BeTrue();
		}

		[Test]
		public async Task A_swap_back_day_pays_for_one_trade_only()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam });
			var saturday = new ShiftSignup { ShiftSignupId = 6, ShiftId = ShiftId, UserId = "bob", ShiftDay = _day.Day.AddDays(2), DepartmentGroupId = CrisisTeam };
			SetupMembers("alice", "bob");
			_shiftSignupRepository.Setup(x => x.GetByIdAsync(6)).ReturnsAsync(saturday);
			_shift.Days = new List<ShiftDay> { _day, new ShiftDay { ShiftDayId = 56, ShiftId = ShiftId, Day = saturday.ShiftDay } };
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true };
			var offer = new ShiftSignupTradeUser { ShiftSignupTradeUserId = 3, ShiftSignupTradeId = 50, UserId = "bob", Offered = true };
			offer.Shifts = new List<ShiftSignupTradeUserShift> { new ShiftSignupTradeUserShift { ShiftSignupTradeUserId = 3, ShiftSignupId = 6 } };
			SetupTrade(trade, offer);
			var other = new ShiftSignupTrade { ShiftSignupTradeId = 49, SourceShiftSignupId = 4, TargetShiftSignupId = 6 };
			_shiftSignupTradeRepository.Setup(x => x.GetShiftSignupTradeByTargetShiftSignupIdAsync(6)).ReturnsAsync(() => other);

			(await _service.RespondToTradeAsync(50, "bob", true, null, new List<int> { 6 })).Error.Should().Be(ShiftActionErrors.InvalidOffer);
			(await _service.PickTradeOfferAsync(50, "alice", false, null, 6)).Error.Should().Be(ShiftActionErrors.InvalidOffer);
			_shiftSignupTradeRepository.Verify(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignupTrade>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);

			// A supervisor denied the other trade: the day is free again.
			other.Denied = true;
			(await _service.PickTradeOfferAsync(50, "alice", false, null, 6)).Success.Should().BeTrue();
			trade.TargetShiftSignupId.Should().Be(6);
		}

		[Test]
		public async Task A_day_that_is_over_cannot_be_offered_back()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam });
			SetupMembers("alice", "bob");
			_shiftSignupRepository.Setup(x => x.GetByIdAsync(6))
				.ReturnsAsync(new ShiftSignup { ShiftSignupId = 6, ShiftId = ShiftId, UserId = "bob", ShiftDay = _day.Day.AddDays(-10) });
			SetupTrade(new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5 }, new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob" });

			(await _service.RespondToTradeAsync(50, "bob", true, null, new List<int> { 6 })).Error.Should().Be(ShiftActionErrors.InvalidOffer);
		}

		[Test]
		public async Task A_pick_checks_the_taker_again()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "clinician", ShiftDay = _day.Day, DepartmentGroupId = CrisisTeam });
			SetupMembers("clinician", "bob", "busy");
			_signups.Add(new ShiftSignup { ShiftSignupId = 7, ShiftId = ShiftId, UserId = "busy", ShiftDay = _day.Day, DepartmentGroupId = PeerTeam });
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true };
			SetupTrade(trade,
				new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob", Offered = true },
				new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "busy", Offered = true },
				new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "gone", Offered = true });

			(await _service.PickTradeOfferAsync(50, "captain", true, "busy", null)).Error.Should().Be(ShiftActionErrors.AlreadyOnRoster);
			(await _service.PickTradeOfferAsync(50, "captain", true, "gone", null)).Error.Should().Be(ShiftActionErrors.NotAllowed);
			(await _service.PickTradeOfferAsync(50, "captain", true, "bob", null)).Error.Should().Be(ShiftActionErrors.NotEligible, "bob no longer holds the slot's role");
			_shiftSignupTradeRepository.Verify(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignupTrade>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);

			// Someone the requester asked by name was never held to the slot's roles.
			trade.IsOpen = false;
			(await _service.PickTradeOfferAsync(50, "clinician", false, "bob", null)).Success.Should().BeTrue();
		}

		[Test]
		public async Task Someone_else_cannot_pick_unless_they_decide_as_an_approver()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			SetupTrade(new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5 }, new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob", Offered = true });

			(await _service.PickTradeOfferAsync(50, "mallory", false, "bob", null)).Error.Should().Be(ShiftActionErrors.NotAllowed);
		}

		[Test]
		public async Task Cancelling_a_trade_tells_the_requester_and_everyone_who_applied()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			var trade = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true };
			SetupTrade(trade,
				new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "bob", Offered = true },
				new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "carol", Offered = true },
				new ShiftSignupTradeUser { ShiftSignupTradeId = 50, UserId = "dave", Offered = false, Declined = true });

			var result = await _service.CancelTradeAsync(50, "captain", true);

			result.Success.Should().BeTrue();
			_shiftSignupTradeRepository.Verify(x => x.DeleteAsync(trade, It.IsAny<CancellationToken>()), Times.Once);
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftRosterChangedEvent>(e =>
				e.ChangeType == ShiftQueueTypes.TradeCancelled && e.SourceUserId == "alice" && e.UserId == "captain" && e.ShiftSignupId == 5 &&
				e.UserIds.Count == 2 && e.UserIds.Contains("bob") && e.UserIds.Contains("carol"))), Times.Once);
		}

		[Test]
		public async Task Only_the_requester_cancels_without_supervising_the_slot()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			SetupTrade(new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true });

			(await _service.CancelTradeAsync(50, "mallory", false)).Error.Should().Be(ShiftActionErrors.NotAllowed);
			(await _service.CancelTradeAsync(50, "ALICE")).Success.Should().BeTrue();
		}

		[Test]
		public async Task A_completed_trade_cannot_be_cancelled()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			SetupTrade(new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, UserId = "bob" });

			(await _service.CancelTradeAsync(50, "captain", true)).Error.Should().Be(ShiftActionErrors.InvalidRequest);
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<ShiftRosterChangedEvent>()), Times.Never);
		}

		[Test]
		public async Task Open_trades_are_the_open_requests_still_taking_offers()
		{
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = _day.Day });
			var open = new ShiftSignupTrade { ShiftSignupTradeId = 50, SourceShiftSignupId = 5, IsOpen = true };
			var targeted = new ShiftSignupTrade { ShiftSignupTradeId = 51, SourceShiftSignupId = 5 };
			var filled = new ShiftSignupTrade { ShiftSignupTradeId = 52, SourceShiftSignupId = 5, IsOpen = true, UserId = "bob" };
			_trades.AddRange(new[] { open, targeted, filled });
			SetupTrade(open);
			SetupTrade(targeted);
			SetupTrade(filled);

			var trades = await _service.GetOpenTradesAsync(DepartmentId);

			trades.Select(x => x.ShiftSignupTradeId).Should().BeEquivalentTo(new[] { 50 });
		}

		[Test]
		public async Task Changing_shift_times_keeps_started_days_and_moves_the_rest()
		{
			var started = new ShiftDay { ShiftDayId = 41, ShiftId = ShiftId, Day = DateTime.UtcNow.Date.AddDays(-1) };
			var days = new List<ShiftDay> { started, _day };
			var savedDays = new List<ShiftDay>();
			_shiftDaysRepository.Setup(x => x.GetAllShiftDaysByShiftIdAsync(ShiftId)).ReturnsAsync(days);
			_shiftDaysRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftDay>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftDay d, CancellationToken _, bool __) => { savedDays.Add(d); return d; });
			_shiftsRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((Shift s, CancellationToken _, bool __) => s);

			var result = await _service.ChangeShiftTimesAsync(ShiftId, 480, 1440, false);

			result.Should().Be(ShiftTimeErrors.None);
			_shift.StartMinuteOfDay.Should().Be(480);
			_shift.DurationMinutes.Should().Be(1440);
			_shift.StartTime.Should().Be("8:00 AM");
			started.StartsOnUtc.Should().Be(started.Day.Date.AddHours(7), "a day that already started keeps the times it ran on (SF-18)");
			started.EndsOnUtc.Should().Be(started.Day.Date.AddHours(19));
			_day.StartsOnUtc.Should().Be(_day.Day.Date.AddHours(8));
			_day.EndsOnUtc.Should().Be(_day.Day.Date.AddDays(1).AddHours(8));
			savedDays.Should().HaveCount(2);
		}

		[Test]
		public async Task Changing_shift_times_can_move_started_days_on_request()
		{
			var started = new ShiftDay { ShiftDayId = 41, ShiftId = ShiftId, Day = DateTime.UtcNow.Date.AddDays(-1) };
			_shiftDaysRepository.Setup(x => x.GetAllShiftDaysByShiftIdAsync(ShiftId)).ReturnsAsync(new List<ShiftDay> { started, _day });
			_shiftDaysRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftDay>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftDay d, CancellationToken _, bool __) => d);
			_shiftsRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((Shift s, CancellationToken _, bool __) => s);

			await _service.ChangeShiftTimesAsync(ShiftId, 480, 1440, true);

			started.StartsOnUtc.Should().Be(started.Day.Date.AddHours(8));
			started.EndsOnUtc.Should().Be(started.Day.Date.AddDays(1).AddHours(8));
		}

		[Test]
		public async Task Changing_shift_times_refuses_a_bad_length_and_saves_nothing()
		{
			var result = await _service.ChangeShiftTimesAsync(ShiftId, 420, 0, false);

			result.Should().Be(ShiftTimeErrors.DurationOutOfRange);
			_shiftsRepository.Verify(x => x.SaveOrUpdateAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task Changing_shift_times_commits_the_shift_and_its_days_together_then_moves_the_roster_on()
		{
			var unitOfWork = new Mock<IUnitOfWork>();
			var roster = SpyRoster();
			SetupTimeChangeWrites(failDayWrite: false);

			(await ServiceWith(roster, unitOfWork.Object).ChangeShiftTimesAsync(ShiftId, 480, 1440, false)).Should().Be(ShiftTimeErrors.None);

			unitOfWork.Verify(x => x.CommitChanges(), Times.Once);
			unitOfWork.Verify(x => x.DiscardChanges(), Times.Never);
			roster.Verify(x => x.InvalidateAsync(DepartmentId), Times.Once);
		}

		[Test]
		public async Task A_failed_day_write_rolls_back_the_new_shift_times()
		{
			var unitOfWork = new Mock<IUnitOfWork>();
			var roster = SpyRoster();
			SetupTimeChangeWrites(failDayWrite: true);

			Func<Task> change = () => ServiceWith(roster, unitOfWork.Object).ChangeShiftTimesAsync(ShiftId, 480, 1440, false);

			await change.Should().ThrowAsync<InvalidOperationException>();
			unitOfWork.Verify(x => x.DiscardChanges(), Times.Once, "the shift row and the day rows land together or not at all");
			unitOfWork.Verify(x => x.CommitChanges(), Times.Never);
			roster.Verify(x => x.InvalidateAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task Adding_or_removing_days_moves_the_roster_on()
		{
			var roster = SpyRoster();
			_shiftDaysRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftDay>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftDay d, CancellationToken _, bool __) => d);

			(await ServiceWith(roster).UpdateShiftDatesAsync(_shift, new List<ShiftDay> { _day, new ShiftDay { Day = _day.Day.AddDays(1) } })).Should().BeTrue();

			roster.Verify(x => x.InvalidateAsync(DepartmentId), Times.Once);
		}

		[Test]
		public async Task Scoped_standing_save_preserves_the_same_members_protected_group_and_rejects_outside_additions()
		{
			_groups.RemoveAll(x => x.DepartmentGroupId != CrisisTeam);
			_personnel.Add(new ShiftPerson { ShiftPersonId = 12, ShiftId = ShiftId, UserId = "alice", GroupId = PeerTeam });
			var scope = new ShiftManagementScope { GroupIds = new HashSet<int> { CrisisTeam } };
			var posted = new List<ShiftPerson>
			{
				new ShiftPerson { UserId = "alice", GroupId = CrisisTeam },
				new ShiftPerson { UserId = "bob", GroupId = PeerTeam }
			};

			(await _service.UpdateShiftPersonnel(_shift, posted, scope)).Should().BeTrue();

			_shiftPersonRepository.Verify(x => x.SaveOrUpdateAsync(It.Is<ShiftPerson>(p => p.UserId == "alice" && p.GroupId == CrisisTeam),
				It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
			_shiftPersonRepository.Verify(x => x.SaveOrUpdateAsync(It.Is<ShiftPerson>(p => p.GroupId == PeerTeam),
				It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_shiftPersonRepository.Verify(x => x.DeleteAsync(It.IsAny<ShiftPerson>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_signup_that_needs_no_approval_moves_the_roster_on()
		{
			var roster = SpyRoster();

			(await ServiceWith(roster).SignupUserForShiftDayAsync(ShiftDayId, PeerTeam, "someone")).Success.Should().BeTrue();

			roster.Verify(x => x.InvalidateAsync(DepartmentId), Times.Once);
		}

		[Test]
		public async Task A_signup_waiting_for_approval_moves_the_roster_on_once_through_its_notification()
		{
			var roster = SpyRoster();
			_shift.RequireApproval = true;

			(await ServiceWith(roster).SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "clinician")).Item.ApprovalPending.Should().BeTrue();

			// The pending-approval notification (PublishAsync) already invalidates; the new non-pending call does not add a second one.
			roster.Verify(x => x.InvalidateAsync(DepartmentId), Times.Once);
		}

		[Test]
		public async Task A_signup_is_not_deleted_when_its_shift_cannot_be_read()
		{
			_shiftsRepository.Setup(x => x.GetByIdAsync(77)).ThrowsAsync(new InvalidOperationException("shift read failed"));
			var signup = new ShiftSignup { ShiftSignupId = 5, ShiftId = 77, UserId = "alice", ShiftDay = _day.Day };

			Func<Task> delete = () => _service.DeleteShiftSignupAsync(signup);

			await delete.Should().ThrowAsync<InvalidOperationException>();
			_shiftSignupRepository.Verify(x => x.DeleteAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_trade_can_be_requested_for_a_day_still_running_on_its_stored_window()
		{
			// The shift's times say yesterday's day ended at 19:00; it kept a window that runs another hour (SF-18).
			var now = DateTime.UtcNow;
			var running = new ShiftDay
			{
				ShiftDayId = 41, ShiftId = ShiftId, Day = now.Date.AddDays(-1), StartsOnUtc = now.AddHours(-20), EndsOnUtc = now.AddHours(1)
			};
			_shift.Days.Add(running);
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = running.Day, DepartmentGroupId = CrisisTeam });
			_shiftSignupTradeRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignupTrade>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignupTrade t, CancellationToken _, bool __) => t);

			var result = await _service.RequestTradeForSignupAsync(5, "alice", new List<string>(), null);

			result.Error.Should().NotBe(ShiftActionErrors.DayInPast);
			result.Success.Should().BeTrue();
		}

		[Test]
		public async Task A_trade_cannot_be_requested_once_the_day_stored_window_has_ended()
		{
			// The shift's times (a 48-hour tour from midnight) say yesterday's day still runs; its stored window ended an hour ago.
			var now = DateTime.UtcNow;
			_shift.StartMinuteOfDay = 0;
			_shift.DurationMinutes = 2880;
			var ended = new ShiftDay
			{
				ShiftDayId = 41, ShiftId = ShiftId, Day = now.Date.AddDays(-1), StartsOnUtc = now.AddHours(-20), EndsOnUtc = now.AddHours(-1)
			};
			_shift.Days.Add(ended);
			_signups.Add(new ShiftSignup { ShiftSignupId = 5, ShiftId = ShiftId, UserId = "alice", ShiftDay = ended.Day, DepartmentGroupId = CrisisTeam });

			(await _service.RequestTradeForSignupAsync(5, "alice", new List<string>(), null)).Error.Should().Be(ShiftActionErrors.DayInPast);
		}

		[Test]
		public async Task Today_list_keeps_a_day_still_running_on_its_stored_window()
		{
			var now = DateTime.UtcNow;
			// Yesterday's day kept a window that runs another hour; the shift's times say it ended yesterday at 19:00.
			var running = new ShiftDay
			{
				ShiftDayId = 41, ShiftId = ShiftId, Day = now.Date.AddDays(-1), StartsOnUtc = now.AddHours(-20), EndsOnUtc = now.AddHours(1)
			};
			var ended = new ShiftDay { ShiftDayId = 42, ShiftId = ShiftId, Day = now.Date.AddDays(-2) };
			_shift.Days = new List<ShiftDay> { running, ended, _day };

			var days = await _service.GetShiftDaysForDayAsync(now, DepartmentId);

			days.Select(x => x.ShiftDayId).Should().Equal(41);
		}

		/// <summary>A roster that builds schedules from this fixture and records invalidations.</summary>
		private Mock<IRosterService> SpyRoster()
		{
			var real = BuildRoster(null);
			var roster = new Mock<IRosterService>();
			roster.Setup(x => x.GetScheduleForDayAsync(It.IsAny<int>(), It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>()))
				.Returns((int id, RosterChecks checks, CancellationToken token) => real.GetScheduleForDayAsync(id, checks, token));
			roster.Setup(x => x.InvalidateAsync(It.IsAny<int>())).Returns(Task.CompletedTask);
			return roster;
		}

		private ShiftsService ServiceWith(Mock<IRosterService> roster, IUnitOfWork unitOfWork = null) =>
			new ShiftsService(_shiftsRepository.Object, _shiftPersonRepository.Object, _shiftDaysRepository.Object, _shiftGroupsRepository.Object,
				_shiftSignupRepository.Object, _shiftSignupTradeRepository.Object, _personnelRolesService.Object, _shiftSignupTradeUserRepository.Object,
				_shiftSignupTradeUserShiftsRepository.Object, new Mock<IShiftStaffingRepository>().Object, new Mock<IShiftStaffingPersonRepository>().Object,
				_departmentsService.Object, _departmentGroupsService.Object, new Mock<IShiftGroupAssignmentsRepository>().Object, _shiftGroupRolesRepository.Object,
				_eventAggregator.Object, _departmentSettingsService.Object, unitOfWork: unitOfWork, roster: new Lazy<IRosterService>(() => roster.Object),
				admission: Resgrid.Tests.Shifts.AdmissionFixture.Create(_shiftDaysRepository.Object, _shiftSignupRepository.Object, _departmentsService.Object,
					_departmentSettingsService.Object, _personnelRolesService.Object, new Lazy<IRosterService>(() => roster.Object), unitOfWork: unitOfWork));

		private void SetupTimeChangeWrites(bool failDayWrite)
		{
			_shiftDaysRepository.Setup(x => x.GetAllShiftDaysByShiftIdAsync(ShiftId)).ReturnsAsync(new List<ShiftDay> { _day });
			if (failDayWrite)
				_shiftDaysRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftDay>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ThrowsAsync(new InvalidOperationException("day write failed"));
			else
				_shiftDaysRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftDay>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((ShiftDay d, CancellationToken _, bool __) => d);
			_shiftsRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((Shift s, CancellationToken _, bool __) => s);
		}

		private void SetupMembers(params string[] userIds)
		{
			_departmentsService.Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId))
				.ReturnsAsync(userIds.Select(x => new DepartmentMember { UserId = x, DepartmentId = DepartmentId }).ToList());
		}

		private void SetupTrade(ShiftSignupTrade trade, params ShiftSignupTradeUser[] users)
		{
			_shiftSignupTradeRepository.Setup(x => x.GetByIdAsync(trade.ShiftSignupTradeId)).ReturnsAsync(trade);
			_shiftSignupTradeRepository.Setup(x => x.SaveOrUpdateAsync(trade, It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync(trade);
			_shiftSignupTradeUserRepository.Setup(x => x.GetShiftSignupTradeUsersByTradeIdAsync(trade.ShiftSignupTradeId)).ReturnsAsync(users.ToList());
		}
	}
}
