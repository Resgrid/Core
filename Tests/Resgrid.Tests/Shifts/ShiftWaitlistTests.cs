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
using Resgrid.Model.LaborRules;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM2 waitlists (ShiftsService.Waitlist): a Kind 3 row is never on the roster and never fills a need; joining is only for a full
	/// group; a seat that opens goes to the first waitlisted member in sign-up order who still fits, pending when the shift needs approval.
	/// </summary>
	[TestFixture]
	public class ShiftWaitlistTests
	{
		private const int DepartmentId = 1;
		private const int ShiftId = 10;
		private const int ShiftDayId = 55;
		private const int CrisisTeam = 100;
		private const int PeerTeam = 200;
		private const int Clinician = 1;

		private Mock<IShiftsRepository> _shiftsRepository;
		private Mock<IShiftDaysRepository> _shiftDaysRepository;
		private Mock<IShiftSignupRepository> _shiftSignupRepository;
		private Mock<IShiftSignupTradeRepository> _shiftSignupTradeRepository;
		private Mock<IPersonnelRolesService> _personnelRolesService;
		private Mock<IDepartmentsService> _departmentsService;
		private Mock<IDepartmentGroupsService> _departmentGroupsService;
		private Mock<IShiftGroupRolesRepository> _shiftGroupRolesRepository;
		private Mock<IEventAggregator> _eventAggregator;
		private Mock<IDepartmentSettingsService> _departmentSettingsService;

		private Mock<ILaborRulesService> _labor;
		private Mock<Resgrid.Model.Repositories.Queries.IUnitOfWork> _work;
		private Department _department;
		private Shift _shift;
		private ShiftDay _day;
		private List<ShiftGroup> _groups;
		private List<ShiftPerson> _personnel;
		private List<ShiftSignup> _signups;
		private ShiftsService _service;
		private int _nextId;

		[SetUp]
		public void SetUp()
		{
			_shiftsRepository = new Mock<IShiftsRepository>();
			_shiftDaysRepository = new Mock<IShiftDaysRepository>();
			_shiftDaysRepository.Setup(x => x.LockMemberForAdmissionAsync(DepartmentId, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_shiftSignupRepository = new Mock<IShiftSignupRepository>();
			_shiftSignupTradeRepository = new Mock<IShiftSignupTradeRepository>();
			_personnelRolesService = new Mock<IPersonnelRolesService>();
			_departmentsService = new Mock<IDepartmentsService>();
			_departmentGroupsService = new Mock<IDepartmentGroupsService>();
			_shiftGroupRolesRepository = new Mock<IShiftGroupRolesRepository>();
			_eventAggregator = new Mock<IEventAggregator>();
			_departmentSettingsService = new Mock<IDepartmentSettingsService>();

			_department = new Department { DepartmentId = DepartmentId, TimeZone = "UTC" };
			_personnel = new List<ShiftPerson>();
			_signups = new List<ShiftSignup>();
			_nextId = 900;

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
				Personnel = _personnel
			};
			_groups = new List<ShiftGroup>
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
			_shiftDaysRepository.Setup(x => x.GetShiftDayByIdAsync(ShiftDayId)).ReturnsAsync(() => _day);
			_shiftDaysRepository.Setup(x => x.GetAllShiftDaysByShiftIdAsync(ShiftId)).ReturnsAsync(() => new List<ShiftDay> { _day });
			_shiftGroupRolesRepository.Setup(x => x.GetShiftGroupRolesByGroupIdAsync(1))
				.ReturnsAsync(new List<ShiftGroupRole> { new ShiftGroupRole { ShiftGroupId = 1, PersonnelRoleId = Clinician, Required = 1 } });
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
					{
						signup.ShiftSignupId = ++_nextId;
						_signups.Add(signup);
					}

					return signup;
				});
			_shiftSignupRepository.Setup(x => x.DeleteAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ShiftSignup signup, CancellationToken _) => _signups.Remove(signup));
			_shiftSignupTradeRepository.Setup(x => x.GetShiftSignupTradesByDepartmentIdAsync(DepartmentId, It.IsAny<DateTime>()))
				.ReturnsAsync(new List<ShiftSignupTrade>());
			_personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
				{
					{ "c1", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Clinician, Name = "Clinician" } } },
					{ "c2", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Clinician, Name = "Clinician" } } },
					{ "c3", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Clinician, Name = "Clinician" } } }
				});
			_departmentSettingsService.Setup(x => x.GetTextToCallNumberForDepartmentAsync(DepartmentId)).ReturnsAsync("");
			_departmentSettingsService.Setup(x => x.GetAllowShiftOverSignupAsync(DepartmentId)).ReturnsAsync(false);
			_departmentSettingsService.Setup(x => x.GetAllowSignupsForMultipleShiftGroupsAsync(DepartmentId)).ReturnsAsync(false);

			_labor = new Mock<ILaborRulesService>();
			_work = new Mock<Resgrid.Model.Repositories.Queries.IUnitOfWork>();
			_service = new ShiftsService(_shiftsRepository.Object, new Mock<IShiftPersonRepository>().Object, _shiftDaysRepository.Object,
				new Mock<IShiftGroupsRepository>().Object, _shiftSignupRepository.Object, _shiftSignupTradeRepository.Object, _personnelRolesService.Object,
				new Mock<IShiftSignupTradeUserRepository>().Object, new Mock<IShiftSignupTradeUserShiftsRepository>().Object,
				new Mock<IShiftStaffingRepository>().Object, new Mock<IShiftStaffingPersonRepository>().Object, _departmentsService.Object,
				_departmentGroupsService.Object, new Mock<IShiftGroupAssignmentsRepository>().Object, _shiftGroupRolesRepository.Object,
				_eventAggregator.Object, _departmentSettingsService.Object, roster: new Lazy<IRosterService>(BuildRoster),
				admission: Resgrid.Tests.Shifts.AdmissionFixture.Create(_shiftDaysRepository.Object, _shiftSignupRepository.Object, _departmentsService.Object, _departmentSettingsService.Object, _personnelRolesService.Object,
					new Lazy<IRosterService>(BuildRoster), _labor, _work.Object));
		}

		private RosterService BuildRoster()
		{
			var reads = new Mock<IRosterReadRepository>();
			reads.Setup(x => x.GetShiftDefinitionsAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
			{
				_shift.Personnel = _personnel;
				foreach (var group in _groups)
					group.Roles = _shiftGroupRolesRepository.Object.GetShiftGroupRolesByGroupIdAsync(group.ShiftGroupId).GetAwaiter().GetResult()?.ToList()
						?? new List<ShiftGroupRole>();
				_shift.Groups = _groups;
				return new List<Shift> { _shift };
			});
			reads.Setup(x => x.GetShiftDaysInRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, CancellationToken __) => new List<ShiftDay> { _day }
					.Where(d => d.Day.Date >= from.Date && d.Day.Date <= to.Date).ToList());

			var staffing = new Mock<IShiftStaffingService>();
			staffing.Setup(x => x.GetStaffingForRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<ShiftDayStaffing>());

			return new RosterService(reads.Object, _shiftsRepository.Object, _shiftDaysRepository.Object, _shiftSignupRepository.Object, _shiftSignupTradeRepository.Object,
				_departmentsService.Object, _personnelRolesService.Object, _departmentGroupsService.Object, _departmentSettingsService.Object,
				new Mock<IMemberLeaveService>().Object, null, new Mock<IDeploymentPersonnelRepository>().Object, new Mock<IDeploymentRepository>().Object,
				new Lazy<IShiftStaffingService>(() => staffing.Object), null, null, null, null);
		}

		private ShiftSignup SignedUp(string userId, int groupId)
		{
			var row = new ShiftSignup
			{
				ShiftSignupId = ++_nextId,
				ShiftId = ShiftId,
				ShiftDay = _day.Day,
				SignupTimestamp = DateTime.UtcNow.AddHours(-5),
				UserId = userId,
				DepartmentGroupId = groupId,
				Kind = (int)ShiftSignupKinds.Signup
			};
			_signups.Add(row);
			return row;
		}

		private ShiftSignup Waitlisted(string userId, int groupId, DateTime joined)
		{
			var row = new ShiftSignup
			{
				ShiftSignupId = ++_nextId,
				ShiftId = ShiftId,
				ShiftDay = _day.Day,
				SignupTimestamp = joined,
				UserId = userId,
				DepartmentGroupId = groupId,
				Kind = (int)ShiftSignupKinds.Waitlist,
				Denied = true
			};
			_signups.Add(row);
			return row;
		}

		[Test]
		public async Task Joining_a_full_group_stores_a_denied_waitlist_row()
		{
			SignedUp("c1", CrisisTeam);

			var result = await _service.JoinShiftDayWaitlistAsync(ShiftDayId, CrisisTeam, "c2");

			result.Success.Should().BeTrue();
			result.Item.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);
			result.Item.Denied.Should().BeTrue();
			result.Item.ApprovalPending.Should().BeFalse();
			result.Item.DepartmentGroupId.Should().Be(CrisisTeam);
			// Not a roster change: no notice to anyone.
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<ShiftRosterChangedEvent>()), Times.Never);
		}

		[Test]
		public async Task Joining_when_a_seat_fits_is_refused_as_seat_available()
		{
			(await _service.JoinShiftDayWaitlistAsync(ShiftDayId, CrisisTeam, "c2")).Error.Should().Be(ShiftActionErrors.SeatAvailable);
			// A group with no role needs is never full.
			(await _service.JoinShiftDayWaitlistAsync(ShiftDayId, PeerTeam, "c2")).Error.Should().Be(ShiftActionErrors.SeatAvailable);
		}

		[Test]
		public async Task Joining_twice_or_while_on_the_day_is_refused()
		{
			SignedUp("c1", CrisisTeam);
			Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			(await _service.JoinShiftDayWaitlistAsync(ShiftDayId, CrisisTeam, "c2")).Error.Should().Be(ShiftActionErrors.AlreadyWaitlisted);
			(await _service.JoinShiftDayWaitlistAsync(ShiftDayId, CrisisTeam, "c1")).Error.Should().Be(ShiftActionErrors.AlreadyOnRoster);
			(await _service.JoinShiftDayWaitlistAsync(ShiftDayId, 999, "c3")).Error.Should().Be(ShiftActionErrors.InvalidGroup);
		}

		[Test]
		public async Task Joining_needs_a_role_the_group_wants()
		{
			SignedUp("c1", CrisisTeam);

			var result = await _service.JoinShiftDayWaitlistAsync(ShiftDayId, CrisisTeam, "nobody");

			result.Success.Should().BeFalse();
			result.Error.Should().NotBe(ShiftActionErrors.SeatAvailable);
			_signups.Should().NotContain(x => x.UserId == "nobody");
		}

		[Test]
		public async Task A_waitlist_row_is_never_on_the_roster_and_never_fills_a_need()
		{
			Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			var schedule = await _service.GetShiftDayScheduleAsync(ShiftDayId);

			schedule.Roster.Should().NotContain(x => x.UserId == "c2");
			// The clinician seat is still open: c3 can sign up straight away.
			var signup = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "c3");
			signup.Success.Should().BeTrue();
		}

		[Test]
		public async Task Leaving_deletes_the_row_and_reports_when_not_on_it()
		{
			SignedUp("c1", CrisisTeam);
			var row = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			(await _service.LeaveShiftDayWaitlistAsync(ShiftDayId, CrisisTeam, "c2")).Success.Should().BeTrue();
			_signups.Should().NotContain(row);
			(await _service.LeaveShiftDayWaitlistAsync(ShiftDayId, CrisisTeam, "c2")).Error.Should().Be(ShiftActionErrors.NotOnWaitlist);
		}

		[Test]
		public async Task Waitlist_lists_members_in_sign_up_order_with_positions()
		{
			SignedUp("c1", CrisisTeam);
			var now = DateTime.UtcNow;
			Waitlisted("c3", CrisisTeam, now.AddHours(-1));
			Waitlisted("c2", CrisisTeam, now.AddHours(-2));

			var list = await _service.GetShiftDayWaitlistAsync(ShiftDayId);

			list.Select(x => x.UserId).Should().Equal("c2", "c3");
			list.Select(x => x.Position).Should().Equal(1, 2);
		}

		[Test]
		public async Task A_removal_promotes_the_first_waitlisted_member_in_sign_up_order()
		{
			SignedUp("c1", CrisisTeam);
			var now = DateTime.UtcNow;
			var later = Waitlisted("c2", CrisisTeam, now.AddHours(-1));
			var first = Waitlisted("c3", CrisisTeam, now.AddHours(-2));

			var removed = await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "c1", "supervisor", null);

			removed.Success.Should().BeTrue();
			first.Kind.Should().Be((int)ShiftSignupKinds.Signup);
			first.Denied.Should().BeFalse();
			first.ApprovalPending.Should().BeFalse();
			later.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);
			later.Denied.Should().BeTrue();

			var schedule = await _service.GetShiftDayScheduleAsync(ShiftDayId);
			schedule.Roster.Should().Contain(x => x.UserId == "c3" && x.DepartmentGroupId == CrisisTeam);
			schedule.Roster.Should().NotContain(x => x.UserId == "c1" || x.UserId == "c2");
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftRosterChangedEvent>(e =>
				e.ChangeType == ShiftQueueTypes.DayAssigned && e.ShiftSignupId == first.ShiftSignupId)), Times.Once);
		}

		[Test]
		public async Task Admission_reads_capacity_after_locking_the_day()
		{
			// Simulate the other transaction winning the last slot while this request waits for the lock.
			_shiftDaysRepository.Setup(x => x.LockForAdmissionAsync(ShiftDayId, It.IsAny<CancellationToken>()))
				.Callback(() => SignedUp("c1", CrisisTeam)).Returns(Task.CompletedTask);

			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "c2");

			result.Error.Should().Be(ShiftActionErrors.GroupFull);
			_signups.Should().ContainSingle();
			_work.Verify(x => x.CommitChanges(), Times.Once);
		}

		[Test]
		public async Task A_failed_insert_rolls_back_without_publishing()
		{
			_shiftSignupRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>(), true))
				.ThrowsAsync(new InvalidOperationException("write failed"));

			Func<Task> signup = () => _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "c2");
			await signup.Should().ThrowAsync<InvalidOperationException>();
			_work.Verify(x => x.DiscardChanges(), Times.Once);
			_work.Verify(x => x.CommitChanges(), Times.Never);
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<ShiftRosterChangedEvent>()), Times.Never);
		}

		[Test]
		public async Task Promotion_rechecks_other_groups_and_skips_a_member_already_assigned()
		{
			SignedUp("c1", CrisisTeam);
			SignedUp("c2", PeerTeam);
			var first = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-2));
			var second = Waitlisted("c3", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "c1", "supervisor", null);

			first.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);
			second.Kind.Should().Be((int)ShiftSignupKinds.Signup);
		}

		[Test]
		public async Task A_full_role_does_not_block_a_later_candidate_for_another_role()
		{
			_shiftGroupRolesRepository.Setup(x => x.GetShiftGroupRolesByGroupIdAsync(1)).ReturnsAsync(new List<ShiftGroupRole>
			{
				new ShiftGroupRole { PersonnelRoleId = Clinician, Required = 1 },
				new ShiftGroupRole { PersonnelRoleId = 2, Required = 1 }
			});
			var roles = await _personnelRolesService.Object.GetAllRolesForUsersInDepartmentAsync(DepartmentId);
			roles["driver"] = roles["c3"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 2 } };
			SignedUp("c1", CrisisTeam);
			SignedUp("driver", CrisisTeam);
			var first = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-2));
			var second = Waitlisted("c3", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "driver", "supervisor", null);

			first.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);
			second.Kind.Should().Be((int)ShiftSignupKinds.Signup);
		}

		[TestCase(LaborRuleGateOutcomes.Blocked)]
		[TestCase(LaborRuleGateOutcomes.ReasonRequired)]
		public async Task Signup_and_promotion_enforce_the_members_gate_without_borrowing_supervisor_authority(LaborRuleGateOutcomes outcome)
		{
			var input = LaborRuleGates.Input("c2", ShiftDayId, LaborRulePoints.SignUp);
			var gate = LaborRuleGates.Gate(input, LaborRuleSeverities.Block, outcome);
			_labor.Setup(x => x.GateAsync(It.Is<IEnumerable<LaborRuleCheckInput>>(v => v.Single().Point == LaborRulePoints.SignUp),
				"c2", null, It.IsAny<CancellationToken>())).ReturnsAsync(gate);
			(await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "c2")).Success.Should().BeFalse();
			SignedUp("c1", CrisisTeam);
			var blocked = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-2));
			var next = Waitlisted("c3", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "c1", "supervisor", null);

			blocked.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);
			next.Kind.Should().Be((int)ShiftSignupKinds.Signup);
		}

		[Test]
		public async Task Promotion_retries_a_failed_check_under_a_fresh_day_lock()
		{
			SignedUp("c1", CrisisTeam);
			var first = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-2));
			var second = Waitlisted("c3", CrisisTeam, DateTime.UtcNow.AddHours(-1));
			var failed = new LaborRuleGate { Items = { new LaborRuleGateItem { Result = LaborRuleCheckResult.Failed } } };
			_labor.SetupSequence(x => x.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), "c2", null, It.IsAny<CancellationToken>()))
				.ReturnsAsync(failed).ReturnsAsync(LaborRuleGate.Open);

			await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "c1", "supervisor", null);

			first.Kind.Should().Be((int)ShiftSignupKinds.Signup);
			second.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);
			_shiftDaysRepository.Verify(x => x.LockForAdmissionAsync(ShiftDayId, It.IsAny<CancellationToken>()), Times.Exactly(2));
		}

		[Test]
		public async Task The_worker_retries_a_persisted_waitlist_when_the_member_lock_is_released()
		{
			var waiting = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-1));
			_shiftDaysRepository.Setup(x => x.GetDaysWithWaitlistsAsync(It.IsAny<DateTime>(), 0, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<int> { ShiftDayId });
			_shiftDaysRepository.SetupSequence(x => x.LockMemberForAdmissionAsync(DepartmentId, "c2", false, It.IsAny<CancellationToken>()))
				.ReturnsAsync(false).ReturnsAsync(true);

			(await _service.RetryWaitlistPromotionsAsync(DateTime.UtcNow)).Should().Be(0);
			waiting.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);

			(await _service.RetryWaitlistPromotionsAsync(DateTime.UtcNow)).Should().Be(1);
			waiting.Kind.Should().Be((int)ShiftSignupKinds.Signup);
			_shiftDaysRepository.Verify(x => x.LockForAdmissionAsync(ShiftDayId, It.IsAny<CancellationToken>()), Times.Exactly(2));
		}

		[Test]
		public async Task Signup_with_a_busy_member_lock_returns_a_retryable_refusal()
		{
			_shiftDaysRepository.Setup(x => x.LockMemberForAdmissionAsync(DepartmentId, "c2", true, It.IsAny<CancellationToken>()))
				.ReturnsAsync(false);

			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "c2");

			result.Error.Should().Be(ShiftActionErrors.RetryAdmission);
			_signups.Should().BeEmpty();
		}

		[Test]
		public async Task A_vacancy_fill_occupies_only_the_accepted_interval_on_the_roster()
		{
			var start = _day.Day.AddHours(15);
			var end = _day.Day.AddHours(19);
			var vacancy = new StaffingVacancy
			{
				DepartmentId = DepartmentId, ShiftDayId = ShiftDayId, DepartmentGroupId = CrisisTeam, StartsOnUtc = start, EndsOnUtc = end
			};
			var roster = BuildRoster();
			var admission = AdmissionFixture.Create(_shiftDaysRepository.Object, _shiftSignupRepository.Object, _departmentsService.Object,
				_departmentSettingsService.Object, _personnelRolesService.Object, new Lazy<IRosterService>(() => roster), _labor, _work.Object);

			var filled = await admission.TryFillAsync(vacancy, "c2", async () =>
				(await admission.AdmitAsync(ShiftDayId, CrisisTeam, "c2", ShiftAdmissionKind.Assign, "supervisor", null, default)).Result.Success, default);

			filled.Should().BeTrue();
			var row = _signups.Single();
			row.AssignedStartsOnUtc.Should().Be(start);
			row.AssignedEndsOnUtc.Should().Be(end);
			var window = await roster.ResolveAsync(DepartmentId, start.AddHours(-1), end.AddHours(1));
			var segment = window.Segments.Should().ContainSingle().Subject;
			segment.StartsOnUtc.Should().Be(start);
			segment.EndsOnUtc.Should().Be(end);
			(await roster.ResolveAsync(DepartmentId, start.AddHours(-1), start)).Segments.Should().BeEmpty();
		}

		[Test]
		public async Task Direct_signup_reusing_a_waitlist_row_resets_its_timestamp()
		{
			var oldTime = DateTime.UtcNow.AddDays(-1);
			var waiting = Waitlisted("c2", CrisisTeam, oldTime);

			var result = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "c2");

			result.Success.Should().BeTrue();
			result.Item.ShiftSignupId.Should().Be(waiting.ShiftSignupId);
			result.Item.SignupTimestamp.Should().BeAfter(oldTime);
		}

		[Test]
		public async Task Assignment_requires_scope_even_when_the_caller_supplies_a_reason()
		{
			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(x => x.GetShiftManagementScopeAsync("other", DepartmentId))
				.ReturnsAsync(new ShiftManagementScope { GroupIds = new HashSet<int> { PeerTeam } });
			var admission = AdmissionFixture.Create(_shiftDaysRepository.Object, _shiftSignupRepository.Object, _departmentsService.Object,
				_departmentSettingsService.Object, _personnelRolesService.Object, new Lazy<IRosterService>(BuildRoster), authorization: authorization);

			var result = await admission.AdmitAsync(ShiftDayId, CrisisTeam, "c2", ShiftAdmissionKind.Assign, "other", "coverage", default);

			result.Result.Error.Should().Be(ShiftActionErrors.NotAllowed);
			_signups.Should().BeEmpty();
		}

		[Test]
		public async Task Moving_a_member_commits_both_groups_before_the_vacancy_is_promoted()
		{
			SignedUp("c1", CrisisTeam);
			var waiting = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			var moved = await _service.MoveUserOnShiftDayAsync(ShiftDayId, "c1", CrisisTeam, PeerTeam, "supervisor", null);

			moved.Success.Should().BeTrue();
			var schedule = await _service.GetShiftDayScheduleAsync(ShiftDayId);
			schedule.Roster.Should().ContainSingle(x => x.UserId == "c1" && x.DepartmentGroupId == PeerTeam);
			schedule.Roster.Should().NotContain(x => x.UserId == "c1" && x.DepartmentGroupId == CrisisTeam);
			waiting.Kind.Should().Be((int)ShiftSignupKinds.Signup);
			_work.Verify(x => x.CommitChanges(), Times.Exactly(2), "one move and one subsequent promotion");
		}

		[Test]
		public async Task A_failed_source_removal_rolls_back_the_move_without_assignment_notices()
		{
			SignedUp("c1", CrisisTeam);
			_shiftSignupRepository.Setup(x => x.SaveOrUpdateAsync(It.Is<ShiftSignup>(s => s.DepartmentGroupId == CrisisTeam),
				It.IsAny<CancellationToken>(), true)).ThrowsAsync(new InvalidOperationException("removal failed"));

			Func<Task> move = () => _service.MoveUserOnShiftDayAsync(ShiftDayId, "c1", CrisisTeam, PeerTeam, "supervisor", null);

			await move.Should().ThrowAsync<InvalidOperationException>();
			_work.Verify(x => x.DiscardChanges(), Times.Once);
			_work.Verify(x => x.CommitChanges(), Times.Never);
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<ShiftRosterChangedEvent>()), Times.Never);
		}

		[Test]
		public async Task Explicit_supervisor_override_is_recorded_once_after_success()
		{
			SignedUp("c1", CrisisTeam);
			var input = LaborRuleGates.Input("c2", ShiftDayId, LaborRulePoints.Assign);
			var gate = LaborRuleGates.Gate(input, LaborRuleSeverities.Block, LaborRuleGateOutcomes.Proceed, "coverage", true);
			_labor.Setup(x => x.GateAsync(It.Is<IEnumerable<LaborRuleCheckInput>>(v => v.Single().Point == LaborRulePoints.Assign),
				"supervisor", "coverage", It.IsAny<CancellationToken>())).ReturnsAsync(gate);
			_labor.Setup(x => x.CompleteGateAsync(gate, "supervisor", It.IsAny<CancellationToken>())).ReturnsAsync(1);

			var result = await _service.AssignUserToShiftDayAsync(ShiftDayId, "c2", CrisisTeam, "supervisor", default, "coverage");

			result.Success.Should().BeTrue();
			result.RecordedOverrides.Should().Be(1);
			_labor.Verify(x => x.CompleteGateAsync(gate, "supervisor", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Equal_sign_up_times_promote_the_lower_row_id_first()
		{
			SignedUp("c1", CrisisTeam);
			var joined = DateTime.UtcNow.AddHours(-1);
			var first = Waitlisted("c2", CrisisTeam, joined);
			var second = Waitlisted("c3", CrisisTeam, joined);

			await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "c1", "supervisor", null);

			first.Kind.Should().Be((int)ShiftSignupKinds.Signup);
			second.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);
		}

		[Test]
		public async Task A_promotion_on_a_shift_that_needs_approval_waits_for_an_approver()
		{
			_shift.RequireApproval = true;
			SignedUp("c1", CrisisTeam);
			var row = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "c1", "supervisor", null);

			row.Kind.Should().Be((int)ShiftSignupKinds.Signup);
			row.Denied.Should().BeFalse();
			row.ApprovalPending.Should().BeTrue();
			_eventAggregator.Verify(x => x.SendMessage(It.Is<ShiftRosterChangedEvent>(e =>
				e.ChangeType == ShiftQueueTypes.SignupPendingApproval && e.ShiftSignupId == row.ShiftSignupId)), Times.Once);
		}

		[Test]
		public async Task A_waitlisted_member_who_left_the_department_is_skipped()
		{
			SignedUp("c1", CrisisTeam);
			var now = DateTime.UtcNow;
			var gone = Waitlisted("c2", CrisisTeam, now.AddHours(-2));
			var next = Waitlisted("c3", CrisisTeam, now.AddHours(-1));
			_departmentsService.Setup(x => x.GetDepartmentMemberAsync("c2", DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentMember { UserId = "c2", DepartmentId = DepartmentId, IsDeleted = true });

			await _service.RemoveUserFromShiftDayAsync(ShiftDayId, "c1", "supervisor", null);

			gone.Kind.Should().Be((int)ShiftSignupKinds.Waitlist);
			next.Kind.Should().Be((int)ShiftSignupKinds.Signup);
		}

		[Test]
		public async Task Signing_up_clears_the_members_waitlist_row_for_that_group()
		{
			var row = Waitlisted("c2", CrisisTeam, DateTime.UtcNow.AddHours(-1));

			var signup = await _service.SignupUserForShiftDayAsync(ShiftDayId, CrisisTeam, "c2");

			signup.Success.Should().BeTrue();
			_signups.Should().ContainSingle(x => x.UserId == "c2" && x.Kind == (int)ShiftSignupKinds.Signup);
			_signups.Should().NotContain(x => x.Kind == (int)ShiftSignupKinds.Waitlist);
		}
	}
}
