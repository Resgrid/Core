using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Npgsql;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM3 positions service: a moment of the day seats who is on duty then (resolved segments, partial days applied) and the day's start
	/// keeps the whole-day roster; members' roles are matched case-insensitively; an edit onto a role pair another row holds, or a save that loses
	/// the unique index race, is a structured refusal.
	/// </summary>
	[TestFixture]
	public class ShiftPositionsServiceTests
	{
		private const int Dept = 7;
		private const int ShiftId = 10;
		private const int ShiftDayId = 55;
		private const int Station1 = 100;
		private const int Firefighter = 4;
		private const int Captain = 1;
		private const string Admin = "admin";

		private Mock<IShiftPositionsRepository> _positions;
		private Mock<IPersonnelRoleCoveragesRepository> _coverages;
		private Mock<IShiftRotationService> _rotations;
		private Mock<IRosterService> _roster;
		private Mock<IPersonnelRolesService> _roles;
		private ShiftPositionsService _service;
		private DateTime _startsOnUtc;

		[SetUp]
		public void SetUp()
		{
			_startsOnUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(7), DateTimeKind.Utc);
			_positions = new Mock<IShiftPositionsRepository>();
			_coverages = new Mock<IPersonnelRoleCoveragesRepository>();
			_rotations = new Mock<IShiftRotationService>();
			_roster = new Mock<IRosterService>();
			_roles = new Mock<IPersonnelRolesService>();

			_rotations.Setup(r => r.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_rotations.Setup(r => r.GetAccessAsync(Dept, Admin)).ReturnsAsync(new RotationAccess { Enabled = true, IsMember = true, IsDepartmentAdmin = true });
			_positions.Setup(p => p.GetForShiftAsync(Dept, ShiftId)).ReturnsAsync(new List<ShiftPosition>
			{
				new ShiftPosition
				{
					ShiftPositionId = 31, DepartmentId = Dept, ShiftId = ShiftId, Name = "Firefighter", RequiredRoleId = Firefighter, MinimumCount = 2,
					IsRequired = true
				}
			});
			_roster.Setup(r => r.GetScheduleForDayAsync(ShiftDayId, It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => new ShiftDaySchedule
			{
				Day = new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = _startsOnUtc.Date },
				Shift = new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift" },
				Roster = new List<ShiftDayRosterEntry>
				{
					new ShiftDayRosterEntry { UserId = "ff1", DepartmentGroupId = Station1 },
					new ShiftDayRosterEntry { UserId = "ff2", DepartmentGroupId = Station1 }
				},
				StartsOnUtc = _startsOnUtc,
				EndsOnUtc = _startsOnUtc.AddDays(1)
			});
			_roster.Setup(r => r.GetPolicyAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new ShiftRosterPolicy());
			// Role keys differ in case from the roster's user ids.
			_roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
			{
				["FF1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["Ff2"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } }
			});
			_roles.Setup(r => r.GetRolesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRole>
			{
				new PersonnelRole { PersonnelRoleId = Firefighter, DepartmentId = Dept }, new PersonnelRole { PersonnelRoleId = Captain, DepartmentId = Dept }
			});
			_coverages.Setup(c => c.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRoleCoverage>());

			_service = new ShiftPositionsService(_positions.Object, _coverages.Object, _rotations.Object, new Mock<IShiftsService>().Object, _roles.Object,
				new Mock<IUnitsService>().Object, new Lazy<IRosterService>(() => _roster.Object), new Lazy<ICertificationService>(() => new Mock<ICertificationService>().Object),
				new Mock<IEventAggregator>().Object);
		}

		private RosterSegment Segment(string userId, DateTime from, DateTime to, RosterSegmentSources source = RosterSegmentSources.Standing) => new RosterSegment
		{
			DepartmentId = Dept, UserId = userId, ShiftId = ShiftId, ShiftDayId = ShiftDayId, GroupId = Station1, StartsOnUtc = from, EndsOnUtc = to, Source = source
		};

		[Test]
		public async Task The_days_start_seats_the_whole_day_roster_with_roles_matched_case_insensitively()
		{
			var day = await _service.EvaluateDayAsync(Dept, ShiftDayId);

			var fill = day.Positions.Should().ContainSingle().Subject;
			fill.Shortfall.Should().Be(0);
			fill.Seats.Select(s => s.UserId).Should().BeEquivalentTo("ff1", "ff2");
			_roster.Verify(r => r.ResolveAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_moment_of_the_day_seats_only_who_is_on_duty_then()
		{
			var at = _startsOnUtc.AddHours(10);
			RosterResolveOptions asked = null;
			_roster.Setup(r => r.ResolveAsync(Dept, at, at.AddMinutes(1), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.Callback((int d, DateTime from, DateTime to, RosterResolveOptions options, CancellationToken c) => asked = options)
				.ReturnsAsync(new RosterWindow
				{
					DepartmentId = Dept,
					Segments = new List<RosterSegment>
					{
						Segment("ff1", _startsOnUtc, _startsOnUtc.AddDays(1)),
						// ff2 works a partial day that ended before the moment.
						Segment("ff2", _startsOnUtc, _startsOnUtc.AddHours(6), RosterSegmentSources.Partial),
						// Another day's segment and a pending one never sit.
						new RosterSegment { DepartmentId = Dept, UserId = "ff3", ShiftId = ShiftId, ShiftDayId = ShiftDayId + 1, StartsOnUtc = _startsOnUtc, EndsOnUtc = _startsOnUtc.AddDays(1) },
						new RosterSegment
						{
							DepartmentId = Dept, UserId = "ff4", ShiftId = ShiftId, ShiftDayId = ShiftDayId, StartsOnUtc = _startsOnUtc, EndsOnUtc = _startsOnUtc.AddDays(1),
							State = RosterSegmentStates.Pending
						}
					}
				});
			_roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
			{
				["ff1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["ff2"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["ff3"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["ff4"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } }
			});

			var day = await _service.EvaluateDayAsync(Dept, ShiftDayId, at);

			var fill = day.Positions.Should().ContainSingle().Subject;
			fill.Seats.Select(s => s.UserId).Should().Equal("ff1");
			fill.Shortfall.Should().Be(1);
			asked.ShiftId.Should().Be(ShiftId);
			asked.NowUtc.Should().Be(at, "leave is checked at the moment asked about");
		}

		[Test]
		public async Task A_moment_outside_the_day_keeps_the_whole_day_roster()
		{
			var day = await _service.EvaluateDayAsync(Dept, ShiftDayId, _startsOnUtc.AddDays(2));

			day.Positions.Single().Shortfall.Should().Be(0);
			_roster.Verify(r => r.ResolveAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public void The_role_index_keeps_the_first_of_two_keys_that_differ_only_in_case()
		{
			var index = ShiftPositionsService.RoleIndex(new Dictionary<string, List<PersonnelRole>>
			{
				["ff1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter }, null, new PersonnelRole { PersonnelRoleId = Firefighter } },
				["FF1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Captain } },
				["ff2"] = null
			});

			index["Ff1"].Should().Equal(Firefighter);
			index["FF2"].Should().BeEmpty();
			ShiftPositionsService.RoleIndex(null).Should().BeEmpty();
		}

		[Test]
		public async Task An_edit_onto_a_pair_another_row_holds_is_refused()
		{
			_coverages.Setup(c => c.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRoleCoverage>
			{
				new PersonnelRoleCoverage { PersonnelRoleCoverageId = 1, DepartmentId = Dept, RoleId = Captain, CoversRoleId = Firefighter },
				new PersonnelRoleCoverage { PersonnelRoleCoverageId = 2, DepartmentId = Dept, RoleId = Firefighter, CoversRoleId = Captain, IsActing = true }
			});

			var outcome = await _service.SaveCoverageAsync(new PersonnelRoleCoverage
			{
				PersonnelRoleCoverageId = 2, DepartmentId = Dept, RoleId = Captain, CoversRoleId = Firefighter
			}, Admin);

			outcome.Succeeded.Should().BeFalse();
			outcome.Error.Should().Be(RotationErrors.InvalidRule);
			_coverages.Verify(c => c.UpdateAsync(It.IsAny<PersonnelRoleCoverage>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);

			// The row's own pair still saves (an upsert by pair).
			_coverages.Setup(c => c.UpdateAsync(It.IsAny<PersonnelRoleCoverage>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((PersonnelRoleCoverage c, CancellationToken t, bool f) => c);
			(await _service.SaveCoverageAsync(new PersonnelRoleCoverage { DepartmentId = Dept, RoleId = Captain, CoversRoleId = Firefighter, IsActing = true }, Admin))
				.Succeeded.Should().BeTrue();
		}

		[Test]
		public async Task A_save_that_loses_the_unique_index_race_is_refused()
		{
			_coverages.Setup(c => c.InsertAsync(It.IsAny<PersonnelRoleCoverage>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("write failed",
					new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505")));

			var outcome = await _service.SaveCoverageAsync(new PersonnelRoleCoverage { DepartmentId = Dept, RoleId = Captain, CoversRoleId = Firefighter }, Admin);

			outcome.Error.Should().Be(RotationErrors.InvalidRule);

			_coverages.Setup(c => c.InsertAsync(It.IsAny<PersonnelRoleCoverage>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new TimeoutException());
			Func<Task> other = () => _service.SaveCoverageAsync(new PersonnelRoleCoverage { DepartmentId = Dept, RoleId = Captain, CoversRoleId = Firefighter }, Admin);
			await other.Should().ThrowAsync<TimeoutException>("only the unique index violation is a refusal");
		}
	}
}
