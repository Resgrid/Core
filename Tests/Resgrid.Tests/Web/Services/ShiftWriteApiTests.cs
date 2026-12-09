using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Shifts;
using Resgrid.Web.ServicesCore.Helpers;
using ShiftsApiController = Resgrid.Web.Services.Controllers.v4.ShiftsController;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Shifts SM1 v4 writes (CreateShift, UpdateShift, DeleteShift, AddShiftDays, RemoveShiftDays, SetShiftGroups) with the web's rules: the
	/// sign-up-only creator (D21), group-scoped supervisors, server-validated times with the ShiftTimesChanged audit, the SF-03 day guard and
	/// the update event only when something changed (SF-19); and GetRosterRange (every local date, a shift day on its own date, needs with
	/// required counts, static crews by start date, seats only on request for a short range).
	/// </summary>
	[TestFixture]
	public class ShiftWriteApiTests
	{
		private const int DepartmentId = 10;
		private const int OtherDepartmentId = 11;
		private const string Me = "me-user";
		private const int StationA = 1;
		private const int StationB = 2;
		private const int Firefighter = 5;
		private const int Captain = 6;

		private Department _department;
		private Mock<IShiftsService> _shifts;
		private Mock<IAuthorizationService> _authorization;
		private Mock<IRosterService> _roster;
		private Mock<IShiftPositionsService> _positions;
		private Mock<IEventAggregator> _events;
		private ShiftManagementScope _scope;
		private Shift _shift;
		private List<object> _sent;
		private ShiftsApiController _controller;
		private Activity _activity;

		[SetUp]
		public void SetUp()
		{
			_department = new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time", Use24HourTime = true };
			_scope = new ShiftManagementScope { AllGroups = true };
			_sent = new List<object>();

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(_department);
			departments.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = "alice", FirstName = "Alice", LastName = "A" },
				new PersonName { UserId = "bob", FirstName = "Bob", LastName = "B" },
				new PersonName { UserId = Me, FirstName = "Me", LastName = "M" }
			});

			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = StationA, DepartmentId = DepartmentId, Name = "Station A" },
				new DepartmentGroup { DepartmentGroupId = StationB, DepartmentId = DepartmentId, Name = "Station B" }
			});

			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(x => x.GetRolesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonnelRole>
			{
				new PersonnelRole { PersonnelRoleId = Firefighter, DepartmentId = DepartmentId, Name = "Firefighter" },
				new PersonnelRole { PersonnelRoleId = Captain, DepartmentId = DepartmentId, Name = "Captain" }
			});
			roles.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>());

			_authorization = new Mock<IAuthorizationService>();
			_authorization.Setup(x => x.GetShiftManagementScopeAsync(Me, DepartmentId)).ReturnsAsync(() => _scope);

			_shift = new Shift
			{
				ShiftId = 7, DepartmentId = DepartmentId, Name = "A Platoon", Code = "A", Color = "#ff0000", AssignmentType = (int)ShiftAssignmentTypes.Assigned,
				StartMinuteOfDay = 7 * 60, DurationMinutes = 24 * 60, StartTime = "07:00", EndTime = "07:00",
				Groups = new List<ShiftGroup>
				{
					new ShiftGroup { ShiftGroupId = 70, DepartmentGroupId = StationA, Roles = new List<ShiftGroupRole> { new ShiftGroupRole { PersonnelRoleId = Firefighter, Required = 2 } } },
					new ShiftGroup { ShiftGroupId = 71, DepartmentGroupId = StationB, Roles = new List<ShiftGroupRole>() }
				},
				Personnel = new List<ShiftPerson>
				{
					new ShiftPerson { UserId = "alice", GroupId = StationA },
					new ShiftPerson { UserId = "bob", GroupId = StationB }
				},
				Days = new List<ShiftDay>()
			};

			_shifts = new Mock<IShiftsService>();
			_shifts.Setup(x => x.GetShiftByIdAsync(It.IsAny<int>())).ReturnsAsync((int id) => id == _shift.ShiftId ? _shift : null);
			_shifts.Setup(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Shift s, CancellationToken _) => { s.ShiftId = 99; return s; });
			_shifts.Setup(x => x.ChangeShiftTimesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftTimeErrors.None);

			_events = new Mock<IEventAggregator>();
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftCreatedEvent>())).Callback((ShiftCreatedEvent e) => _sent.Add(e));
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>())).Callback((ShiftUpdatedEvent e) => _sent.Add(e));
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftDaysAddedEvent>())).Callback((ShiftDaysAddedEvent e) => _sent.Add(e));
			_events.Setup(x => x.SendMessage(It.IsAny<AuditEvent>())).Callback((AuditEvent e) => _sent.Add(e));

			_roster = new Mock<IRosterService>();
			_positions = new Mock<IShiftPositionsService>();

			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(x => x.GetShiftTradeApproverSettingsAsync(DepartmentId)).ReturnsAsync(ShiftTradeApproverSettings.Default());

			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Me),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_activity = new Activity("ShiftWriteApiTests").Start();

			_controller = new ShiftsApiController(_shifts.Object, departments.Object, roles.Object, groups.Object, _authorization.Object,
				Mock.Of<IShiftStaffingService>(), Mock.Of<IWorkShiftsService>(), settings.Object, Mock.Of<IUnitsService>(), Mock.Of<ICertificationService>(),
				_roster.Object, Mock.Of<ILaborRulesService>(), _events.Object, _positions.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		private static string Date(DateTime value) => value.ToString("yyyy-MM-dd");

		private CreateShiftInput NewShift(int assignmentType = 0) => new CreateShiftInput
		{
			Name = " B Platoon ", AssignmentType = assignmentType, StartTime = "07:00", LengthHours = 24m,
			Days = new List<string> { "2027-01-03", "2027-01-01", "2027-01-03" },
			Groups = new List<ShiftGroupInput> { new ShiftGroupInput { GroupId = StationA, Roles = new List<ShiftGroupRoleInput> { new ShiftGroupRoleInput { RoleId = Firefighter, Required = 3 } } } },
			Personnel = new List<ShiftPersonInput> { new ShiftPersonInput { UserId = "alice", GroupId = StationA } }
		};

		#region CreateShift

		[Test]
		public async Task Create_saves_the_shift_with_its_times_days_groups_and_standing_roster_and_announces_it()
		{
			Shift saved = null;
			_shifts.Setup(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Shift s, CancellationToken _) => { saved = s; s.ShiftId = 99; return s; });

			var result = (await _controller.CreateShift(NewShift(), CancellationToken.None)).Value;

			result.Status.Should().Be(ResponseHelper.Created);
			result.Id.Should().Be("99");
			result.DaysAdded.Should().Be(2, "a date named twice is one day");
			saved.DepartmentId.Should().Be(DepartmentId);
			saved.Name.Should().Be("B Platoon");
			saved.StartMinuteOfDay.Should().Be(420);
			saved.DurationMinutes.Should().Be(1440);
			saved.StartTime.Should().Be("07:00");
			saved.Days.Select(x => x.Day).Should().Equal(new DateTime(2027, 1, 1), new DateTime(2027, 1, 3));
			saved.StartDay.Should().Be(new DateTime(2027, 1, 1));
			saved.Groups.Should().ContainSingle().Which.Roles.Should().ContainSingle(x => x.PersonnelRoleId == Firefighter && x.Required == 3);
			saved.Personnel.Should().ContainSingle(x => x.UserId == "alice" && x.GroupId == StationA);
			_sent.OfType<ShiftCreatedEvent>().Should().ContainSingle();
		}

		[Test]
		public async Task Create_takes_start_minute_and_duration_over_the_text_times()
		{
			Shift saved = null;
			_shifts.Setup(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Shift s, CancellationToken _) => { saved = s; s.ShiftId = 99; return s; });
			var input = NewShift();
			input.StartMinuteOfDay = 1080;
			input.DurationMinutes = 96 * 60;

			(await _controller.CreateShift(input, CancellationToken.None)).Value.Status.Should().Be(ResponseHelper.Created);

			saved.StartMinuteOfDay.Should().Be(1080);
			saved.DurationMinutes.Should().Be(5760);
		}

		[TestCase(null, null, null, "start_time_invalid")]
		[TestCase("25:00", null, null, "start_time_invalid")]
		[TestCase("07:00", "nope", null, "end_time_invalid")]
		[TestCase("07:00", null, 400, "duration_out_of_range")]
		[TestCase("07:00", null, 0, "duration_out_of_range")]
		public async Task Create_refuses_bad_times(string start, string end, int? lengthHours, string code)
		{
			var input = NewShift();
			input.StartTime = start;
			input.EndTime = end;
			input.LengthHours = lengthHours;

			var result = (await _controller.CreateShift(input, CancellationToken.None)).Value;

			result.Status.Should().Be(ResponseHelper.Failure);
			result.ErrorCode.Should().Be(code);
			_shifts.Verify(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Create_needs_a_name()
		{
			var input = NewShift();
			input.Name = "  ";

			(await _controller.CreateShift(input, CancellationToken.None)).Value.ErrorCode.Should().Be("name_required");
		}

		[Test]
		public async Task A_null_body_is_a_bad_request()
		{
			(await _controller.CreateShift(null, CancellationToken.None)).Result.Should().BeOfType<BadRequestResult>();
		}

		[Test]
		public async Task A_signup_only_creator_creates_signup_shifts_only()
		{
			_scope = new ShiftManagementScope { CanCreateSignupShifts = true };

			(await _controller.CreateShift(NewShift(0), CancellationToken.None)).Value.ErrorCode.Should().Be("signup_only");

			var input = NewShift(1);
			input.Groups.Add(new ShiftGroupInput { GroupId = StationB });
			var result = (await _controller.CreateShift(input, CancellationToken.None)).Value;
			result.Status.Should().Be(ResponseHelper.Created, "any of the department's groups (D21)");
		}

		[Test]
		public async Task A_signup_shift_takes_no_standing_roster()
		{
			Shift saved = null;
			_shifts.Setup(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Shift s, CancellationToken _) => { saved = s; s.ShiftId = 99; return s; });

			(await _controller.CreateShift(NewShift(1), CancellationToken.None)).Value.Status.Should().Be(ResponseHelper.Created);

			saved.Personnel.Should().BeNullOrEmpty();
		}

		[Test]
		public async Task A_member_with_no_create_right_in_scope_is_not_allowed()
		{
			_scope = ShiftManagementScope.None();

			(await _controller.CreateShift(NewShift(1), CancellationToken.None)).Value.ErrorCode.Should().Be("not_allowed");
		}

		[Test]
		public async Task A_group_scoped_supervisor_creates_for_their_own_groups_only()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { StationA } };

			var none = NewShift();
			none.Groups.Clear();
			none.Personnel.Clear();
			(await _controller.CreateShift(none, CancellationToken.None)).Value.ErrorCode.Should().Be("groups_outside_scope");

			var other = NewShift();
			other.Groups.Add(new ShiftGroupInput { GroupId = StationB });
			(await _controller.CreateShift(other, CancellationToken.None)).Value.ErrorCode.Should().Be("groups_outside_scope");

			var person = NewShift();
			person.Personnel.Add(new ShiftPersonInput { UserId = "bob", GroupId = StationB });
			(await _controller.CreateShift(person, CancellationToken.None)).Value.ErrorCode.Should().Be("groups_outside_scope");

			(await _controller.CreateShift(NewShift(), CancellationToken.None)).Value.Status.Should().Be(ResponseHelper.Created);
		}

		[Test]
		public async Task Create_refuses_ids_from_outside_the_department_and_bad_dates()
		{
			var group = NewShift();
			group.Groups.Add(new ShiftGroupInput { GroupId = 555 });
			(await _controller.CreateShift(group, CancellationToken.None)).Value.ErrorCode.Should().Be("invalid_group");

			var role = NewShift();
			role.Groups[0].Roles.Add(new ShiftGroupRoleInput { RoleId = 555, Required = 1 });
			(await _controller.CreateShift(role, CancellationToken.None)).Value.ErrorCode.Should().Be("invalid_role");

			var count = NewShift();
			count.Groups[0].Roles[0].Required = 100;
			(await _controller.CreateShift(count, CancellationToken.None)).Value.ErrorCode.Should().Be("invalid_role");

			var user = NewShift();
			user.Personnel.Add(new ShiftPersonInput { UserId = "stranger" });
			(await _controller.CreateShift(user, CancellationToken.None)).Value.ErrorCode.Should().Be("invalid_user");

			var date = NewShift();
			date.Days.Add("someday");
			(await _controller.CreateShift(date, CancellationToken.None)).Value.ErrorCode.Should().Be("invalid_date");

			var many = NewShift();
			many.Days = Enumerable.Range(0, ShiftsApiController.MaxDaysPerRequest + 1).Select(x => Date(new DateTime(2027, 1, 1).AddDays(x))).ToList();
			(await _controller.CreateShift(many, CancellationToken.None)).Value.ErrorCode.Should().Be("too_many_days");

			_shifts.Verify(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		#endregion CreateShift

		#region UpdateShift

		private UpdateShiftInput Unchanged() => new UpdateShiftInput
		{
			ShiftId = _shift.ShiftId, Name = _shift.Name, Code = _shift.Code, Color = _shift.Color, RequireApproval = false
		};

		[Test]
		public async Task Update_of_another_departments_shift_is_not_found_and_an_unmanaged_shift_is_not_allowed()
		{
			_shift.DepartmentId = OtherDepartmentId;
			(await _controller.UpdateShift(Unchanged(), CancellationToken.None)).Value.ErrorCode.Should().Be("not_found");

			_shift.DepartmentId = DepartmentId;
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 42 } };
			(await _controller.UpdateShift(Unchanged(), CancellationToken.None)).Value.ErrorCode.Should().Be("not_allowed");

			_shifts.Verify(x => x.UpdateShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task An_update_that_changes_nothing_writes_nothing_and_announces_nothing()
		{
			var result = (await _controller.UpdateShift(Unchanged(), CancellationToken.None)).Value;

			result.Status.Should().Be(ResponseHelper.Updated);
			result.TimesChanged.Should().BeFalse();
			_shifts.Verify(x => x.UpdateShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);
			_shifts.Verify(x => x.ChangeShiftTimesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
			_sent.Should().BeEmpty("SF-19");
		}

		[Test]
		public async Task A_time_change_goes_through_change_shift_times_and_is_audited()
		{
			var input = Unchanged();
			input.StartMinuteOfDay = 8 * 60;
			input.DurationMinutes = 12 * 60;
			input.ApplyTimesToPastDays = true;

			var result = (await _controller.UpdateShift(input, CancellationToken.None)).Value;

			result.Status.Should().Be(ResponseHelper.Updated);
			result.TimesChanged.Should().BeTrue();
			_shifts.Verify(x => x.ChangeShiftTimesAsync(7, 480, 720, true, It.IsAny<CancellationToken>()), Times.Once);
			_shifts.Verify(x => x.UpdateShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never, "only the times changed");
			var audit = _sent.OfType<AuditEvent>().Should().ContainSingle().Subject;
			audit.Type.Should().Be(AuditLogTypes.ShiftTimesChanged);
			audit.Before.Should().Contain("\"StartMinuteOfDay\":420").And.Contain("\"DurationMinutes\":1440");
			audit.After.Should().Contain("\"StartMinuteOfDay\":480").And.Contain("\"ApplyTimesToPastDays\":true");
			_sent.OfType<ShiftUpdatedEvent>().Should().ContainSingle();
		}

		[Test]
		public async Task A_detail_change_saves_only_the_shift_row()
		{
			var input = Unchanged();
			input.Name = "A Shift";
			input.RequireApproval = true;

			(await _controller.UpdateShift(input, CancellationToken.None)).Value.Status.Should().Be(ResponseHelper.Updated);

			_shifts.Verify(x => x.UpdateShiftAsync(It.Is<Shift>(s => s.Name == "A Shift" && s.RequireApproval == true), It.IsAny<CancellationToken>()), Times.Once);
			_shifts.Verify(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);
			_shifts.Verify(x => x.UpdateShiftPersonnel(It.IsAny<Shift>(), It.IsAny<List<ShiftPerson>>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()), Times.Never, "Personnel was null");
			_sent.OfType<ShiftUpdatedEvent>().Should().ContainSingle();
		}

		[Test]
		public async Task A_personnel_refusal_still_reports_and_announces_saved_details_and_times()
		{
			var input = Unchanged();
			input.Name = "Renamed";
			input.StartMinuteOfDay = 8 * 60;
			input.Personnel = new List<ShiftPersonInput> { new ShiftPersonInput { UserId = Me, GroupId = StationA } };
			_shifts.Setup(x => x.UpdateShiftPersonnel(It.IsAny<Shift>(), It.IsAny<List<ShiftPerson>>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(false);

			var result = (await _controller.UpdateShift(input, CancellationToken.None)).Value;

			result.ErrorCode.Should().Be("not_allowed");
			result.DetailsChanged.Should().BeTrue();
			result.TimesChanged.Should().BeTrue();
			_sent.OfType<ShiftUpdatedEvent>().Should().ContainSingle().Subject.Item.Name.Should().Be("Renamed");
		}

		[Test]
		public async Task A_group_scoped_supervisor_sets_their_own_groups_people_and_others_stay()
		{
			// A scoped supervisor manages a shift whose groups are all theirs; bob was placed in a group that is not on it.
			_shift.Groups = new List<ShiftGroup> { _shift.Groups.First() };
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { StationA } };
			List<ShiftPerson> saved = null;
			_shifts.Setup(x => x.UpdateShiftPersonnel(It.IsAny<Shift>(), It.IsAny<List<ShiftPerson>>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()))
				.Callback((Shift _, List<ShiftPerson> p, ShiftManagementScope scope, CancellationToken __) => saved = p).ReturnsAsync(true);

			var outside = Unchanged();
			outside.Personnel = new List<ShiftPersonInput> { new ShiftPersonInput { UserId = Me, GroupId = StationB } };
			(await _controller.UpdateShift(outside, CancellationToken.None)).Value.ErrorCode.Should().Be("groups_outside_scope");

			var input = Unchanged();
			input.Personnel = new List<ShiftPersonInput> { new ShiftPersonInput { UserId = Me, GroupId = StationA } };
			(await _controller.UpdateShift(input, CancellationToken.None)).Value.Status.Should().Be(ResponseHelper.Updated);

			saved.Select(x => (x.UserId, x.GroupId)).Should().BeEquivalentTo(new[] { (Me, (int?)StationA), ("bob", (int?)StationB) },
				"alice was in the supervisor's group and left out; bob is in a group they do not manage");
		}

		#endregion UpdateShift

		#region Delete, days, groups

		[Test]
		public async Task Delete_removes_a_managed_shift()
		{
			var result = (await _controller.DeleteShift(new DeleteShiftInput { ShiftId = 7 }, CancellationToken.None)).Value;

			result.Status.Should().Be(ResponseHelper.Deleted);
			_shifts.Verify(x => x.DeleteShift(_shift, It.IsAny<CancellationToken>()), Times.Once);

			(await _controller.DeleteShift(new DeleteShiftInput { ShiftId = 8 }, CancellationToken.None)).Value.ErrorCode.Should().Be("not_found");
		}

		[Test]
		public async Task Adding_days_skips_dates_the_shift_has_and_keeps_its_days()
		{
			var existing = new ShiftDay { ShiftDayId = 1, ShiftId = 7, Day = new DateTime(2027, 2, 1) };
			_shift.Days = new List<ShiftDay> { existing };
			List<ShiftDay> written = null;
			_shifts.Setup(x => x.UpdateShiftDatesAsync(It.IsAny<Shift>(), It.IsAny<List<ShiftDay>>(), It.IsAny<CancellationToken>()))
				.Callback((Shift _, List<ShiftDay> d, CancellationToken __) => written = d).ReturnsAsync(true);

			var result = (await _controller.AddShiftDays(new ShiftDaysInput { ShiftId = 7, Days = new List<string> { "2027-02-01", "2027-02-02" } }, CancellationToken.None)).Value;

			result.Status.Should().Be(ResponseHelper.Updated);
			result.DaysAdded.Should().Be(1);
			written.Should().Contain(existing);
			written.Select(x => x.Day).Should().BeEquivalentTo(new[] { new DateTime(2027, 2, 1), new DateTime(2027, 2, 2) });
			_sent.OfType<ShiftDaysAddedEvent>().Should().ContainSingle();
			_shifts.Verify(x => x.UpdateShiftStartDayAsync(It.IsAny<Shift>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);

			(await _controller.AddShiftDays(new ShiftDaysInput { ShiftId = 7 }, CancellationToken.None)).Value.ErrorCode.Should().Be("no_days");
		}

		[Test]
		public async Task The_first_days_of_a_shift_set_its_start_day()
		{
			_shifts.Setup(x => x.UpdateShiftDatesAsync(It.IsAny<Shift>(), It.IsAny<List<ShiftDay>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			await _controller.AddShiftDays(new ShiftDaysInput { ShiftId = 7, Days = new List<string> { "2027-02-05", "2027-02-03" } }, CancellationToken.None);

			_shifts.Verify(x => x.UpdateShiftStartDayAsync(_shift, new DateTime(2027, 2, 3), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Removing_days_keeps_started_days_and_needs_confirmation_to_leave_none_upcoming()
		{
			var past = new ShiftDay { ShiftDayId = 1, ShiftId = 7, Day = DateTime.UtcNow.Date.AddDays(-10) };
			var future = new ShiftDay { ShiftDayId = 2, ShiftId = 7, Day = DateTime.UtcNow.Date.AddDays(10) };
			var later = new ShiftDay { ShiftDayId = 3, ShiftId = 7, Day = DateTime.UtcNow.Date.AddDays(20) };
			_shift.Days = new List<ShiftDay> { past, future, later };
			List<ShiftDay> written = null;
			_shifts.Setup(x => x.UpdateShiftDatesAsync(It.IsAny<Shift>(), It.IsAny<List<ShiftDay>>(), It.IsAny<CancellationToken>()))
				.Callback((Shift _, List<ShiftDay> d, CancellationToken __) => written = d).ReturnsAsync(true);

			var all = new ShiftDaysInput { ShiftId = 7, Days = new List<string> { Date(past.Day), Date(future.Day), Date(later.Day) } };
			(await _controller.RemoveShiftDays(all, CancellationToken.None)).Value.ErrorCode.Should().Be("remove_all_confirm_required");
			written.Should().BeNull();

			var some = new ShiftDaysInput { ShiftId = 7, Days = new List<string> { Date(past.Day), Date(future.Day), "2030-01-01" } };
			var result = (await _controller.RemoveShiftDays(some, CancellationToken.None)).Value;
			result.Status.Should().Be(ResponseHelper.Updated);
			result.DaysRemoved.Should().Be(1);
			result.DaysKept.Should().Be(1, "the started day stays");
			written.Select(x => x.Day.Date).Should().BeEquivalentTo(new[] { past.Day.Date, later.Day.Date });

			all.ConfirmRemoveAll = true;
			result = (await _controller.RemoveShiftDays(all, CancellationToken.None)).Value;
			result.DaysRemoved.Should().Be(2);
			result.DaysKept.Should().Be(1);
		}

		[Test]
		public async Task Setting_groups_replaces_them_keeping_existing_rows_and_a_scoped_supervisor_sets_their_own_only()
		{
			List<ShiftGroup> written = null;
			_shifts.Setup(x => x.UpdateShiftGroupsAsync(It.IsAny<Shift>(), It.IsAny<List<ShiftGroup>>(), It.IsAny<CancellationToken>()))
				.Callback((Shift _, List<ShiftGroup> g, CancellationToken __) => written = g).ReturnsAsync(true);

			var input = new SetShiftGroupsInput
			{
				ShiftId = 7,
				Groups = new List<ShiftGroupInput> { new ShiftGroupInput { GroupId = StationA, Roles = new List<ShiftGroupRoleInput> { new ShiftGroupRoleInput { RoleId = Captain, Required = 1 } } } }
			};
			(await _controller.SetShiftGroups(input, CancellationToken.None)).Value.Status.Should().Be(ResponseHelper.Updated);

			var a = written.Should().ContainSingle("the shift's groups are replaced").Subject;
			a.ShiftGroupId.Should().Be(70, "an existing group keeps its row");
			a.Roles.Should().ContainSingle(x => x.PersonnelRoleId == Captain && x.Required == 1);

			_shift.Groups = new List<ShiftGroup> { _shift.Groups.First() };
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { StationA } };
			(await _controller.SetShiftGroups(input, CancellationToken.None)).Value.Status.Should().Be(ResponseHelper.Updated);

			input.Groups.Add(new ShiftGroupInput { GroupId = StationB });
			(await _controller.SetShiftGroups(input, CancellationToken.None)).Value.ErrorCode.Should().Be("groups_outside_scope");
			input.Groups.Clear();
			(await _controller.SetShiftGroups(input, CancellationToken.None)).Value.ErrorCode.Should().Be("groups_outside_scope");
		}

		#endregion Delete, days, groups

		#region GetRosterRange

		private void Window(List<ShiftDaySchedule> schedules, List<RosterSegment> segments, bool staticCrews = true)
		{
			_roster.Setup(x => x.ResolveAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, RosterResolveOptions __, CancellationToken ___) => new RosterWindow
				{
					DepartmentId = DepartmentId, TimeZone = _department.TimeZone, FromUtc = from, ToUtc = to,
					Policy = new ShiftRosterPolicy { StaticCrewsOnDuty = staticCrews },
					Schedules = schedules, Segments = segments
				});
		}

		private ShiftDaySchedule Schedule(int shiftDayId, DateTime day, DateTime startsUtc, int hours)
		{
			var shiftDay = new ShiftDay { ShiftDayId = shiftDayId, ShiftId = _shift.ShiftId, Day = day, Shift = _shift };
			return new ShiftDaySchedule
			{
				Shift = _shift, Day = shiftDay, StartsOnUtc = startsUtc, EndsOnUtc = startsUtc.AddHours(hours),
				Needs = new Dictionary<int, Dictionary<int, int>> { [StationA] = new Dictionary<int, int> { [Firefighter] = 1 } }
			};
		}

		[Test]
		public async Task The_range_lists_every_date_with_each_shift_day_on_its_own_date()
		{
			var overnight = Schedule(30, new DateTime(2026, 3, 7), new DateTime(2026, 3, 7, 12, 0, 0), 24);
			var lookBack = Schedule(29, new DateTime(2026, 3, 6), new DateTime(2026, 3, 6, 12, 0, 0), 24);
			Window(new List<ShiftDaySchedule> { overnight, lookBack }, new List<RosterSegment>
			{
				new RosterSegment { UserId = "alice", ShiftId = 7, ShiftDayId = 30, GroupId = StationA, StartsOnUtc = overnight.StartsOnUtc, EndsOnUtc = overnight.EndsOnUtc,
					State = RosterSegmentStates.Confirmed, IsHiddenMember = true },
				new RosterSegment { UserId = "bob", WorkshiftId = "ws1", ShiftName = "Engine 1", StartsOnUtc = new DateTime(2026, 3, 9, 3, 0, 0),
					EndsOnUtc = new DateTime(2026, 3, 9, 15, 0, 0), Source = RosterSegmentSources.Static }
			});

			var result = (await _controller.GetRosterRange("2026-03-07", "2026-03-09")).Value;

			result.Status.Should().Be(ResponseHelper.Success);
			result.Data.TimeZone.Should().Be("Eastern Standard Time");
			result.Data.StaticCrewsOnDuty.Should().BeTrue();
			result.Data.SeatsIncluded.Should().BeFalse();
			result.Data.Days.Select(x => x.Date).Should().Equal("2026-03-07", "2026-03-08", "2026-03-09");

			var day = result.Data.Days[0].ShiftDays.Should().ContainSingle("the look-back day belongs to the 6th").Subject;
			day.ShiftDayId.Should().Be("30");
			day.Hours.Should().Be(24m);
			day.StartsOnUtc.Should().Be("2026-03-07T12:00:00.0000000Z");
			day.CanManage.Should().BeTrue();
			var need = day.Needs.Should().ContainSingle().Subject;
			need.GroupName.Should().Be("Station A");
			need.Roles.Should().ContainSingle(x => x.RoleId == "5" && x.RoleName == "Firefighter" && x.Required == 2 && x.Needed == 1);
			var segment = day.Segments.Should().ContainSingle().Subject;
			segment.Name.Should().Be("Alice A");
			segment.IsHiddenMember.Should().BeTrue("the caller supervises");
			result.Data.Days[1].ShiftDays.Should().BeEmpty("an overnight day is not repeated on the next date");

			result.Data.Days[1].StaticSegments.Should().ContainSingle("3:00 UTC on the 9th is the evening of the 8th in New York")
				.Which.WorkshiftId.Should().Be("ws1");
			result.Data.Days[2].StaticSegments.Should().BeEmpty();
		}

		[Test]
		public async Task An_empty_range_is_still_a_success_and_a_long_or_bad_range_is_a_failure()
		{
			Window(new List<ShiftDaySchedule>(), new List<RosterSegment>());

			var empty = (await _controller.GetRosterRange("2026-03-07", "2026-03-07")).Value;
			empty.Status.Should().Be(ResponseHelper.Success);
			empty.Data.Days.Should().ContainSingle().Which.ShiftDays.Should().BeEmpty();

			(await _controller.GetRosterRange("2026-01-01", "2026-03-31")).Value.Status.Should().Be(ResponseHelper.Failure);
			(await _controller.GetRosterRange("2026-03-08", "2026-03-07")).Value.Status.Should().Be(ResponseHelper.Failure);
		}

		[Test]
		public async Task A_failed_roster_read_is_a_failure()
		{
			_roster.Setup(x => x.ResolveAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new RosterUnavailableException(DepartmentId, new InvalidOperationException("db down")));

			(await _controller.GetRosterRange("2026-03-07", "2026-03-07")).Value.Status.Should().Be(ResponseHelper.Failure);
		}

		[Test]
		public async Task The_shift_filter_is_passed_to_the_resolver_and_drops_static_crews()
		{
			RosterResolveOptions asked = null;
			Window(new List<ShiftDaySchedule>(), new List<RosterSegment>
			{
				new RosterSegment { UserId = "bob", WorkshiftId = "ws1", StartsOnUtc = new DateTime(2026, 3, 7, 15, 0, 0), EndsOnUtc = new DateTime(2026, 3, 7, 20, 0, 0) }
			});
			_roster.Setup(x => x.ResolveAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.Callback((int _, DateTime __, DateTime ___, RosterResolveOptions o, CancellationToken ____) => asked = o)
				.ReturnsAsync(new RosterWindow { Segments = new List<RosterSegment>
				{
					new RosterSegment { UserId = "bob", WorkshiftId = "ws1", StartsOnUtc = new DateTime(2026, 3, 7, 15, 0, 0), EndsOnUtc = new DateTime(2026, 3, 7, 20, 0, 0) }
				} });

			var result = (await _controller.GetRosterRange("2026-03-07", "2026-03-07", 7)).Value;

			asked.ShiftId.Should().Be(7);
			result.Data.Days.Single().StaticSegments.Should().BeEmpty();
		}

		[Test]
		public async Task Seats_come_only_on_request_for_a_short_range_while_rotations_answer()
		{
			var schedule = Schedule(30, new DateTime(2026, 3, 7), new DateTime(2026, 3, 7, 12, 0, 0), 24);
			Window(new List<ShiftDaySchedule> { schedule }, new List<RosterSegment>());
			_positions.Setup(x => x.EvaluateRangeAsync(DepartmentId, It.IsAny<IReadOnlyCollection<ShiftDaySchedule>>(), It.IsAny<ShiftRosterPolicy>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<int, ShiftDayPositions> { [30] = new ShiftDayPositions
			{
				ShiftDayId = 30, RequiredShortfall = 1,
				Positions = new List<PositionFill>
				{
					new PositionFill
					{
						Position = new ShiftPosition { ShiftPositionId = 3, Name = "Officer", RequiredRoleId = Captain, MinimumCount = 2, IsRequired = true },
						Seats = new List<SeatAssignment> { new SeatAssignment { UserId = "alice", ViaRoleId = Firefighter, Acting = true } },
						Shortfall = 1
					}
				}
			} });

			var without = (await _controller.GetRosterRange("2026-03-07", "2026-03-07")).Value;
			without.Data.SeatsIncluded.Should().BeFalse();
			_positions.Verify(x => x.EvaluateRangeAsync(DepartmentId, It.IsAny<IReadOnlyCollection<ShiftDaySchedule>>(), It.IsAny<ShiftRosterPolicy>(), It.IsAny<CancellationToken>()), Times.Never);

			var with = (await _controller.GetRosterRange("2026-03-07", "2026-03-07", includeSeats: true)).Value;
			with.Data.SeatsIncluded.Should().BeTrue();
			var day = with.Data.Days[0].ShiftDays.Single();
			day.RequiredShortfall.Should().Be(1);
			var seat = day.Seats.Should().ContainSingle().Subject;
			seat.Name.Should().Be("Officer");
			seat.Seated.Should().ContainSingle(x => x.UserId == "alice" && x.Name == "Alice A" && x.Acting && x.ViaRoleId == "5");

			_positions.Invocations.Clear();
			var tooLong = (await _controller.GetRosterRange("2026-03-01", "2026-03-15", includeSeats: true)).Value;
			tooLong.Status.Should().Be(ResponseHelper.Success);
			tooLong.Data.SeatsIncluded.Should().BeFalse();
			_positions.Verify(x => x.EvaluateRangeAsync(DepartmentId, It.IsAny<IReadOnlyCollection<ShiftDaySchedule>>(), It.IsAny<ShiftRosterPolicy>(), It.IsAny<CancellationToken>()), Times.Never);

			_positions.Setup(x => x.EvaluateRangeAsync(DepartmentId, It.IsAny<IReadOnlyCollection<ShiftDaySchedule>>(), It.IsAny<ShiftRosterPolicy>(), It.IsAny<CancellationToken>())).ReturnsAsync((Dictionary<int, ShiftDayPositions>)null);
			var off = (await _controller.GetRosterRange("2026-03-07", "2026-03-07", includeSeats: true)).Value;
			off.Data.SeatsIncluded.Should().BeFalse("rotations are off");
			off.Data.Days[0].ShiftDays.Single().Seats.Should().BeEmpty();
		}

		#endregion GetRosterRange
	}
}
