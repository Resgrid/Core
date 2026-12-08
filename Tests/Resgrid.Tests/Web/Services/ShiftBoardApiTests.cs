using System;
using System.Collections.Generic;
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
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.ShiftBoard;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Shifts SM2 v4 ShiftBoard (W1): the board read behind the Shifts.Workspace flag, a failed resolver read reported as a failure (SF-13),
	/// hidden members and the member pool for supervisors only, and the writes: supervision and past-day refusals, "this day only" through
	/// IShiftsService, "from this day on" through the roster-change service and only with Shift_Update, and group-scoped removal.
	/// </summary>
	[TestFixture]
	public class ShiftBoardApiTests
	{
		private const int DepartmentId = 10;
		private const int ShiftId = 3;
		private const int ShiftDayId = 501;
		private const int GroupA = 21;
		private const int GroupB = 22;
		private const string Me = "me-user";

		private Department _department;
		private Shift _shift;
		private ShiftDay _day;
		private ShiftDaySchedule _schedule;
		private Mock<IShiftsService> _shifts;
		private Mock<IRosterService> _roster;
		private Mock<IAuthorizationService> _authorization;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IShiftRosterChangesService> _rosterChanges;
		private Mock<ILaborRulesService> _labor;
		private Mock<IDepartmentsService> _departments;
		private List<Claim> _claims;

		[SetUp]
		public void SetUp()
		{
			_department = new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" };
			_shift = new Shift
			{
				ShiftId = ShiftId, DepartmentId = DepartmentId, Name = "A Platoon",
				Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = GroupA, Roles = new List<ShiftGroupRole>() }, new ShiftGroup { DepartmentGroupId = GroupB, Roles = new List<ShiftGroupRole>() } }
			};
			var start = DateTime.UtcNow.AddDays(2).Date.AddHours(12);
			_day = new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = start.Date, Shift = _shift };
			_schedule = new ShiftDaySchedule
			{
				Day = _day,
				Shift = _shift,
				IsActive = true,
				StartsOnUtc = start,
				EndsOnUtc = start.AddHours(24),
				Roster = new List<ShiftDayRosterEntry>
				{
					new ShiftDayRosterEntry { UserId = "alice", DepartmentGroupId = GroupA, Source = ShiftRosterSources.Assigned, IsHiddenMember = true },
					new ShiftDayRosterEntry { UserId = "bob", DepartmentGroupId = GroupB, Source = ShiftRosterSources.Assigned }
				}
			};

			_shifts = new Mock<IShiftsService>();
			_shifts.Setup(x => x.GetShiftDayByIdAsync(ShiftDayId)).ReturnsAsync(_day);
			_shifts.Setup(x => x.GetShiftByIdAsync(ShiftId)).ReturnsAsync(_shift);
			_shifts.Setup(x => x.GetShiftDayScheduleAsync(ShiftDayId)).ReturnsAsync(() => _schedule);
			_shifts.Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift> { _shift });
			_shifts.Setup(x => x.AssignUserToShiftDayAsync(ShiftDayId, It.IsAny<string>(), It.IsAny<int?>(), Me, It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup { ShiftSignupId = 77 }));
			_shifts.Setup(x => x.RemoveUserFromShiftDayAsync(ShiftDayId, It.IsAny<string>(), Me, It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<bool>.Ok(true));
			_shifts.Setup(x => x.RemoveUserFromShiftDayGroupAsync(ShiftDayId, It.IsAny<string>(), It.IsAny<int?>(), Me, It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<bool>.Ok(true));

			_roster = new Mock<IRosterService>();
			_roster.Setup(x => x.ResolveAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new RosterWindow { DepartmentId = DepartmentId, TimeZone = _department.TimeZone, Schedules = new List<ShiftDaySchedule> { _schedule } });

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(_department);
			_departments.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = "alice", FirstName = "Alice", LastName = "A" },
				new PersonName { UserId = "bob", FirstName = "Bob", LastName = "B" },
				new PersonName { UserId = "carol", FirstName = "Carol", LastName = "C" }
			});
			_departments.Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { UserId = "alice" }, new DepartmentMember { UserId = "bob" }, new DepartmentMember { UserId = "carol" },
				new DepartmentMember { UserId = "gone", IsDeleted = true }
			});

			_authorization = new Mock<IAuthorizationService>();
			_authorization.Setup(x => x.GetShiftManagementScopeAsync(Me, DepartmentId)).ReturnsAsync(ShiftManagementScope.None());

			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(x => x.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);

			_rosterChanges = new Mock<IShiftRosterChangesService>();
			_rosterChanges.Setup(x => x.ApplyBulkAsync(It.IsAny<RosterChangeActor>(), It.IsAny<RosterChangeRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RosterChangeOutcome { Applied = true, Items = new List<RosterChangeItem> { new RosterChangeItem { State = RosterChangeItemStates.Applied } } });

			_labor = new Mock<ILaborRulesService>();
			_claims = new List<Claim>
			{
				new Claim(ClaimTypes.PrimarySid, Me),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			};
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
		}

		private ShiftBoardController Controller()
		{
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(_claims, "test")) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = GroupA, DepartmentId = DepartmentId, Name = "Station 1", Members = new List<DepartmentGroupMember>() },
				new DepartmentGroup { DepartmentGroupId = GroupB, DepartmentId = DepartmentId, Name = "Station 2", Members = new List<DepartmentGroupMember>() }
			});

			return new ShiftBoardController(_shifts.Object, _roster.Object, _departments.Object, groups.Object, Mock.Of<IPersonnelRolesService>(),
				_authorization.Object, Mock.Of<IShiftPositionsService>(), _labor.Object, Mock.Of<IUnitsService>(), Mock.Of<IWorkShiftsService>(),
				_flags.Object, _rosterChanges.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
		}

		private void Supervise() =>
			_authorization.Setup(x => x.GetShiftManagementScopeAsync(Me, DepartmentId)).ReturnsAsync(new ShiftManagementScope { AllGroups = true });

		// ---------------------------------------------------------------- reads

		[Test]
		public void The_range_defaults_to_a_week_and_refuses_more_than_31_days()
		{
			var today = new DateTime(2026, 12, 7);

			ShiftBoardController.TryGetRange(null, null, today, out var start, out var end).Should().BeTrue();
			start.Should().Be(today);
			end.Should().Be(today.AddDays(6));

			ShiftBoardController.TryGetRange("2026-12-01", "2027-01-01", today, out _, out _).Should().BeFalse("32 days");
			ShiftBoardController.TryGetRange("2026-12-10", "2026-12-01", today, out _, out _).Should().BeFalse("end before start");
			ShiftBoardController.TryGetRange("12/01/2026", null, today, out _, out _).Should().BeFalse("yyyy-MM-dd only");
		}

		[Test]
		public async Task The_board_is_not_found_while_the_workspace_flag_is_off()
		{
			_flags.Setup(x => x.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(false);

			var result = await Controller().GetBoard();

			result.Result.Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task A_failed_roster_read_is_a_failure_not_an_empty_board()
		{
			_roster.Setup(x => x.ResolveAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new RosterUnavailableException(DepartmentId, new InvalidOperationException("db down")));

			var result = (await Controller().GetBoard()).Value;

			result.Status.Should().Be(ResponseHelper.Failure);
			result.Data.Should().BeNull();
		}

		[Test]
		public async Task Members_see_the_day_without_hidden_flags_or_the_department_pool()
		{
			var result = (await Controller().GetBoard()).Value;

			result.Status.Should().Be(ResponseHelper.Success);
			result.Data.CanManage.Should().BeFalse();
			var day = result.Data.Days.Should().ContainSingle().Subject;
			day.ShiftDayId.Should().Be(ShiftDayId);
			var members = day.Groups.SelectMany(x => x.Members).ToList();
			members.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "alice", "bob" });
			members.Should().OnlyContain(x => !x.Hidden, "only supervisors see who is hidden");
			result.Data.Members.Select(x => x.UserId).Should().NotContain("carol", "a member's pool is the people on the board");
		}

		[Test]
		public async Task Supervisors_see_hidden_members_and_every_active_member_in_the_pool()
		{
			Supervise();

			var result = (await Controller().GetBoard()).Value;

			result.Data.CanManage.Should().BeTrue();
			result.Data.Days.Single().Groups.SelectMany(x => x.Members).Single(x => x.UserId == "alice").Hidden.Should().BeTrue();
			result.Data.Members.Select(x => x.UserId).Should().Contain("carol").And.NotContain("gone");
			_departments.Verify(x => x.InvalidatePersonnelNamesInCache(It.IsAny<int>()), Times.Never, "every member already has a name");
		}

		[Test]
		public async Task A_member_added_after_the_names_were_cached_is_in_the_pool_after_one_fresh_read()
		{
			Supervise();
			_departments.Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { UserId = "alice" }, new DepartmentMember { UserId = "bob" }, new DepartmentMember { UserId = "dana" }
			});
			_departments.SetupSequence(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<PersonName> { new PersonName { UserId = "alice", FirstName = "Alice" }, new PersonName { UserId = "bob", FirstName = "Bob" } })
				.ReturnsAsync(new List<PersonName>
				{
					new PersonName { UserId = "alice", FirstName = "Alice" }, new PersonName { UserId = "bob", FirstName = "Bob" }, new PersonName { UserId = "dana", FirstName = "Dana" }
				});

			var result = (await Controller().GetBoard()).Value;

			result.Data.Members.Select(x => x.UserId).Should().Contain("dana");
			_departments.Verify(x => x.InvalidatePersonnelNamesInCache(DepartmentId), Times.Once);
		}

		// ---------------------------------------------------------------- writes

		[Test]
		public async Task A_member_who_does_not_supervise_the_shift_cannot_assign()
		{
			var result = (await Controller().AssignMember(new BoardAssignInput { ShiftDayId = ShiftDayId, UserId = "carol", GroupId = GroupA }, CancellationToken.None)).Value;

			result.ErrorCode.Should().Be("not_allowed");
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_day_that_has_ended_cannot_change()
		{
			Supervise();
			_schedule.StartsOnUtc = DateTime.UtcNow.AddDays(-2);
			_schedule.EndsOnUtc = DateTime.UtcNow.AddDays(-1);

			var result = (await Controller().AssignMember(new BoardAssignInput { ShiftDayId = ShiftDayId, UserId = "carol", GroupId = GroupA }, CancellationToken.None)).Value;

			result.ErrorCode.Should().Be("day_in_past");
		}

		[Test]
		public async Task This_day_only_assigns_on_the_shift_day_and_returns_the_day()
		{
			Supervise();

			var result = (await Controller().AssignMember(new BoardAssignInput { ShiftDayId = ShiftDayId, UserId = "carol", GroupId = GroupA }, CancellationToken.None)).Value;

			result.ErrorCode.Should().BeNullOrEmpty();
			result.Id.Should().Be("77");
			result.Data.Should().NotBeNull();
			result.Data.ShiftDayId.Should().Be(ShiftDayId);
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(ShiftDayId, "carol", GroupA, Me, It.IsAny<CancellationToken>()), Times.Once);
			_rosterChanges.Verify(x => x.ApplyBulkAsync(It.IsAny<RosterChangeActor>(), It.IsAny<RosterChangeRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task From_this_day_on_needs_shift_update()
		{
			Supervise();

			var result = (await Controller().AssignMember(new BoardAssignInput
			{
				ShiftDayId = ShiftDayId, UserId = "carol", GroupId = GroupA, Scope = (int)BoardChangeScopes.FromThisDayOn
			}, CancellationToken.None)).Value;

			result.ErrorCode.Should().Be("not_allowed");
			_rosterChanges.Verify(x => x.ApplyBulkAsync(It.IsAny<RosterChangeActor>(), It.IsAny<RosterChangeRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task From_this_day_on_goes_to_the_standing_roster_through_the_roster_change_service()
		{
			Supervise();
			_claims.Add(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
			RosterChangeRequest sent = null;
			_rosterChanges.Setup(x => x.ApplyBulkAsync(It.IsAny<RosterChangeActor>(), It.IsAny<RosterChangeRequest>(), It.IsAny<CancellationToken>()))
				.Callback<RosterChangeActor, RosterChangeRequest, CancellationToken>((_, request, __) => sent = request)
				.ReturnsAsync(new RosterChangeOutcome { Applied = true, Items = new List<RosterChangeItem> { new RosterChangeItem { State = RosterChangeItemStates.Applied } } });

			var result = (await Controller().AssignMember(new BoardAssignInput
			{
				ShiftDayId = ShiftDayId, UserId = "carol", GroupId = GroupA, Scope = (int)BoardChangeScopes.FromThisDayOn
			}, CancellationToken.None)).Value;

			result.ErrorCode.Should().BeNullOrEmpty();
			sent.Should().NotBeNull();
			sent.ShiftId.Should().Be(ShiftId);
			sent.Scope.Should().Be(RosterChangeScopes.FromThisDayOn);
			sent.Dates.Should().ContainSingle().Which.Should().Be(_day.Day.Date);
			var change = sent.Changes.Should().ContainSingle().Subject;
			change.Kind.Should().Be(RosterChangeKinds.Add);
			change.UserId.Should().Be("carol");
			change.ToGroupId.Should().Be(GroupA);
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_skipped_change_from_the_roster_change_service_is_the_reply_error()
		{
			Supervise();
			_claims.Add(new Claim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
			_rosterChanges.Setup(x => x.ApplyBulkAsync(It.IsAny<RosterChangeActor>(), It.IsAny<RosterChangeRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RosterChangeOutcome { Items = new List<RosterChangeItem> { new RosterChangeItem { State = RosterChangeItemStates.Skipped, Reason = "not_member" } } });

			var result = (await Controller().RemoveMember(new BoardRemoveInput
			{
				ShiftDayId = ShiftDayId, UserId = "bob", GroupId = GroupB, Scope = (int)BoardChangeScopes.FromThisDayOn
			}, CancellationToken.None)).Value;

			result.ErrorCode.Should().Be("not_member");
		}

		[Test]
		public async Task Removing_with_a_group_takes_only_that_group_entry()
		{
			Supervise();

			var result = (await Controller().RemoveMember(new BoardRemoveInput { ShiftDayId = ShiftDayId, UserId = "bob", GroupId = GroupB }, CancellationToken.None)).Value;

			result.ErrorCode.Should().BeNullOrEmpty();
			_shifts.Verify(x => x.RemoveUserFromShiftDayGroupAsync(ShiftDayId, "bob", GroupB, Me, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
			_shifts.Verify(x => x.RemoveUserFromShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Removing_without_a_group_takes_every_entry_of_the_member()
		{
			Supervise();

			var result = (await Controller().RemoveMember(new BoardRemoveInput { ShiftDayId = ShiftDayId, UserId = "bob" }, CancellationToken.None)).Value;

			result.ErrorCode.Should().BeNullOrEmpty();
			_shifts.Verify(x => x.RemoveUserFromShiftDayAsync(ShiftDayId, "bob", Me, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Removing_someone_not_on_the_day_is_refused()
		{
			Supervise();

			var result = (await Controller().RemoveMember(new BoardRemoveInput { ShiftDayId = ShiftDayId, UserId = "carol" }, CancellationToken.None)).Value;

			result.ErrorCode.Should().Be("not_on_shift");
		}

		[Test]
		public async Task A_move_to_the_same_group_is_an_invalid_request()
		{
			Supervise();

			var result = (await Controller().MoveMember(new BoardMoveInput { ShiftDayId = ShiftDayId, UserId = "bob", FromGroupId = GroupB, ToGroupId = GroupB }, CancellationToken.None)).Value;

			result.ErrorCode.Should().Be("invalid_request");
		}

		[Test]
		public async Task An_unknown_scope_is_refused()
		{
			Supervise();

			var result = (await Controller().AssignMember(new BoardAssignInput { ShiftDayId = ShiftDayId, UserId = "carol", GroupId = GroupA, Scope = 7 }, CancellationToken.None)).Value;

			result.ErrorCode.Should().Be("invalid_scope");
		}
	}
}
