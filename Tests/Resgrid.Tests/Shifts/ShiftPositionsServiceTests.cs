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
using Resgrid.Model.Events;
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
		private Mock<IShiftSeatOverridesRepository> _overrides;
		private Mock<IShiftsService> _shifts;
		private Mock<ICertificationService> _certifications;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IMemberLeaveService> _leave;
		private Mock<IMemberAvailabilityService> _availability;
		private Mock<IEventAggregator> _events;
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
			_overrides = new Mock<IShiftSeatOverridesRepository>();
			_shifts = new Mock<IShiftsService>();
			_certifications = new Mock<ICertificationService>();
			_departments = new Mock<IDepartmentsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_leave = new Mock<IMemberLeaveService>();
			_availability = new Mock<IMemberAvailabilityService>();
			_events = new Mock<IEventAggregator>();
			_overrides.Setup(o => o.GetForDayAsync(Dept, It.IsAny<int>())).ReturnsAsync(new List<ShiftSeatOverride>());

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

			_service = new ShiftPositionsService(_positions.Object, _coverages.Object, _overrides.Object, _rotations.Object, _shifts.Object, _roles.Object,
				new Mock<IUnitsService>().Object, new Lazy<IRosterService>(() => _roster.Object), new Lazy<ICertificationService>(() => _certifications.Object),
				_events.Object, _departments.Object, _groups.Object, _leave.Object, new Lazy<IMemberAvailabilityService>(() => _availability.Object));
		}

		private RosterSegment Segment(string userId, DateTime from, DateTime to, RosterSegmentSources source = RosterSegmentSources.Standing) => new RosterSegment
		{
			DepartmentId = Dept, UserId = userId, ShiftId = ShiftId, ShiftDayId = ShiftDayId, GroupId = Station1, StartsOnUtc = from, EndsOnUtc = to, Source = source
		};

		[Test]
		public async Task Range_reuses_schedules_and_batches_shared_reads_without_mixing_days()
		{
			var first = await _roster.Object.GetScheduleForDayAsync(ShiftDayId);
			var second = await _roster.Object.GetScheduleForDayAsync(ShiftDayId);
			second.Day.ShiftDayId++;
			second.Roster.RemoveAt(0);
			_roster.Invocations.Clear();
			var positions = await _positions.Object.GetForShiftAsync(Dept, ShiftId);
			_positions.Setup(p => p.GetForShiftsAsync(Dept, It.IsAny<IReadOnlyCollection<int>>())).ReturnsAsync(positions);
			_overrides.Setup(o => o.GetForDaysAsync(Dept, It.IsAny<IReadOnlyCollection<int>>())).ReturnsAsync(new List<ShiftSeatOverride>());

			var result = await _service.EvaluateRangeAsync(Dept, new[] { first, second }, new ShiftRosterPolicy());

			result[ShiftDayId].RequiredShortfall.Should().Be(0);
			result[ShiftDayId + 1].RequiredShortfall.Should().Be(1);
			_roster.Invocations.Should().BeEmpty();
			_positions.Verify(p => p.GetForShiftsAsync(Dept, It.IsAny<IReadOnlyCollection<int>>()), Times.Once);
			_overrides.Verify(o => o.GetForDaysAsync(Dept, It.IsAny<IReadOnlyCollection<int>>()), Times.Once);
			_roles.Verify(r => r.GetAllRolesForUsersInDepartmentAsync(Dept), Times.Once);
			_coverages.Verify(c => c.GetForDepartmentAsync(Dept), Times.Once);
		}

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

		// ---------------------------------------------------------------- SM3 leftovers: seat overrides and suggestions

		/// <summary>The firefighter seat in Block mode, the day's shift wired, and ff1's qualification lapsed.</summary>
		private void BlockedSeat()
		{
			_positions.Setup(p => p.GetForShiftAsync(Dept, ShiftId)).ReturnsAsync(new List<ShiftPosition>
			{
				new ShiftPosition
				{
					ShiftPositionId = 31, DepartmentId = Dept, ShiftId = ShiftId, Name = "Firefighter", RequiredRoleId = Firefighter, MinimumCount = 2,
					IsRequired = true, QualificationMode = (int)SeatQualificationModes.Block
				}
			});
			_shifts.Setup(s => s.GetShiftDayByIdAsync(ShiftDayId)).ReturnsAsync(new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = _startsOnUtc.Date });
			_shifts.Setup(s => s.GetShiftByIdAsync(ShiftId)).ReturnsAsync(new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift" });
			_certifications.Setup(c => c.EvaluateUserForRoleAsync(Dept, Firefighter, It.IsAny<string>(), It.IsAny<DateTime?>()))
				.ReturnsAsync((int d, int role, string user, DateTime? on) => new RoleCertificationEvaluation
				{
					PersonnelRoleId = role, UserId = user, Qualified = !string.Equals(user, "ff1", StringComparison.OrdinalIgnoreCase)
				});
		}

		[Test]
		public async Task A_supervisor_seats_a_blocked_member_anyway_audited_with_ip_and_user_agent_and_the_day_shows_the_override()
		{
			BlockedSeat();
			(await _service.EvaluateDayAsync(Dept, ShiftDayId)).Positions.Single().BlockedUserIds.Should().Equal("ff1");
			_overrides.Setup(o => o.InsertAsync(It.IsAny<ShiftSeatOverride>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSeatOverride o, CancellationToken c, bool f) => { o.ShiftSeatOverrideId = 77; return o; });

			var outcome = await _service.OverrideSeatAsync(Dept, ShiftDayId, 31, "FF1", Admin, "203.0.113.9", "UnitTest/1.0");

			outcome.Succeeded.Should().BeTrue(outcome.Error.ToString());
			outcome.Value.ShiftSeatOverrideId.Should().Be(77);
			outcome.Value.UserId.Should().Be("ff1", "the roster's spelling is stored");
			_events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.SeatQualificationOverridden && a.DepartmentId == Dept && a.UserId == Admin &&
				a.TargetUserId == "ff1" && a.IpAddress == "203.0.113.9" && a.UserAgent == "UnitTest/1.0" && a.Before == null && a.After.Contains("77"))), Times.Once);

			_overrides.Setup(o => o.GetForDayAsync(Dept, ShiftDayId)).ReturnsAsync(new List<ShiftSeatOverride> { outcome.Value });
			var fill = (await _service.EvaluateDayAsync(Dept, ShiftDayId)).Positions.Single();
			fill.BlockedUserIds.Should().BeEmpty();
			var seat = fill.Seats.Single(x => x.UserId == "ff1");
			seat.Overridden.Should().BeTrue();
			seat.ShiftSeatOverrideId.Should().Be(77);
			fill.Shortfall.Should().Be(0);

			// Asking again returns the same override, unaudited.
			_events.Invocations.Clear();
			(await _service.OverrideSeatAsync(Dept, ShiftDayId, 31, "ff1", Admin)).Value.ShiftSeatOverrideId.Should().Be(77);
			_events.Verify(e => e.SendMessage(It.IsAny<AuditEvent>()), Times.Never);
		}

		[Test]
		public async Task An_override_is_refused_for_a_member_the_seat_does_not_keep_out_and_for_a_member_who_cannot_manage_the_shift()
		{
			BlockedSeat();
			(await _service.OverrideSeatAsync(Dept, ShiftDayId, 31, "ff2", Admin)).Error.Should().Be(RotationErrors.NotBlocked, "ff2 is qualified");
			(await _service.OverrideSeatAsync(Dept, ShiftDayId, 31, "stranger", Admin)).Error.Should().Be(RotationErrors.NotFound, "not on the day's roster");
			(await _service.OverrideSeatAsync(Dept, ShiftDayId, 99, "ff1", Admin)).Error.Should().Be(RotationErrors.NotFound, "not a position of the shift");

			_roster.Setup(r => r.GetPolicyAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new ShiftRosterPolicy { QualificationMode = (int)RosterQualificationModes.Off });
			(await _service.OverrideSeatAsync(Dept, ShiftDayId, 31, "ff1", Admin)).Error.Should().Be(RotationErrors.NotBlocked, "qualification checks are off");

			_rotations.Setup(r => r.GetAccessAsync(Dept, "member")).ReturnsAsync(new RotationAccess { Enabled = true, IsMember = true });
			(await _service.OverrideSeatAsync(Dept, ShiftDayId, 31, "ff1", "member")).Error.Should().Be(RotationErrors.NotAllowed);

			_overrides.Verify(o => o.InsertAsync(It.IsAny<ShiftSeatOverride>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_events.Verify(e => e.SendMessage(It.IsAny<AuditEvent>()), Times.Never);
		}

		[Test]
		public async Task Removing_an_override_deletes_it_audited_and_needs_the_right_to_manage_the_shift()
		{
			BlockedSeat();
			var row = new ShiftSeatOverride { ShiftSeatOverrideId = 77, DepartmentId = Dept, ShiftDayId = ShiftDayId, ShiftPositionId = 31, UserId = "ff1" };
			_overrides.Setup(o => o.GetByIdForDepartmentAsync(Dept, 77)).ReturnsAsync(row);
			_rotations.Setup(r => r.GetAccessAsync(Dept, "member")).ReturnsAsync(new RotationAccess { Enabled = true, IsMember = true });

			(await _service.RemoveSeatOverrideAsync(Dept, 77, "member")).Error.Should().Be(RotationErrors.NotAllowed);
			(await _service.RemoveSeatOverrideAsync(Dept, 78, Admin)).Error.Should().Be(RotationErrors.NotFound);
			_overrides.Verify(o => o.DeleteAsync(It.IsAny<ShiftSeatOverride>(), It.IsAny<CancellationToken>()), Times.Never);

			(await _service.RemoveSeatOverrideAsync(Dept, 77, Admin, "203.0.113.9", "UnitTest/1.0")).Succeeded.Should().BeTrue();
			_overrides.Verify(o => o.DeleteAsync(row, It.IsAny<CancellationToken>()), Times.Once);
			_events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.SeatQualificationOverridden && a.After == null && a.Before.Contains("77") &&
				a.TargetUserId == "ff1" && a.IpAddress == "203.0.113.9")), Times.Once);
		}

		[Test]
		public async Task Suggestions_call_in_only_off_duty_members_who_are_free_stand_by_first_and_only_when_asked()
		{
			_positions.Setup(p => p.GetForShiftAsync(Dept, ShiftId)).ReturnsAsync(new List<ShiftPosition>
			{
				new ShiftPosition { ShiftPositionId = 31, DepartmentId = Dept, ShiftId = ShiftId, Name = "Firefighter", RequiredRoleId = Firefighter, MinimumCount = 3, IsRequired = true }
			});
			var everyone = new[] { "ff1", "ff2", "free", "leave", "elsewhere", "unavailable", "standby", "nocert" };
			_roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(everyone.Where(u => u != "nocert")
				.ToDictionary(u => u, u => new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } }));
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string>(everyone));
			_groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, int>());
			_leave.Setup(l => l.GetOffDutyOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<MemberLeavePeriod> { new MemberLeavePeriod { DepartmentId = Dept, UserId = "leave" } });
			_roster.Setup(r => r.ResolveAsync(Dept, _startsOnUtc, _startsOnUtc.AddDays(1), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RosterWindow
				{
					DepartmentId = Dept,
					Segments = new List<RosterSegment>
					{
						new RosterSegment { DepartmentId = Dept, UserId = "elsewhere", ShiftId = ShiftId + 1, StartsOnUtc = _startsOnUtc.AddHours(2), EndsOnUtc = _startsOnUtc.AddHours(12) }
					}
				});
			_availability.Setup(a => a.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_availability.Setup(a => a.GetWindowsAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>())).ReturnsAsync(new List<AvailabilityWindow>
			{
				new AvailabilityWindow { UserId = "unavailable", Kind = (int)MemberAvailabilityKinds.Unavailable, StartsOnUtc = _startsOnUtc.AddHours(-1), EndsOnUtc = _startsOnUtc.AddHours(3) }
			});
			_availability.Setup(a => a.GetAvailableForAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<AvailabilityWindow> { new AvailabilityWindow { UserId = "standby", Kind = (int)MemberAvailabilityKinds.Available } });

			var plain = await _service.EvaluateDayAsync(Dept, ShiftDayId);
			plain.HasSuggestions.Should().BeFalse();
			plain.Positions.Single().Suggestions.Should().BeEmpty();
			_departments.Verify(d => d.GetActiveMemberUserIdsAsync(It.IsAny<int>()), Times.Never, "suggestions are worked out only on request");

			var day = await _service.EvaluateDayAsync(Dept, ShiftDayId, null, includeSuggestions: true);

			day.HasSuggestions.Should().BeTrue();
			var suggestions = day.Positions.Single().Suggestions;
			suggestions.Should().OnlyContain(x => x.Kind == SeatSuggestionKinds.Backfill);
			suggestions.Select(x => x.UserId).Should().Equal("standby", "free");
			suggestions[0].StandBy.Should().BeTrue();
		}
	}
}
