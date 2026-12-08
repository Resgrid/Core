using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Shifts SM1 roster resolver (shifts plan §4.3): parity with <see cref="ShiftRosterBuilder"/>, member state (SF-02), leave (D45), static
	/// crews (D6) and desk rows (D7) as segments, the dispatch rule, and overlap detection (SF-22).
	/// </summary>
	[TestFixture]
	public class RosterResolverTests
	{
		private const int DepartmentId = 1;
		private const int ShiftId = 10;
		private const int Station1 = 100;
		private const int Station2 = 200;
		private static readonly DateTime Date = new DateTime(2026, 6, 1);
		private static readonly Department Utc = new Department { DepartmentId = DepartmentId, TimeZone = "UTC" };

		private static Shift MakeShift(params ShiftPerson[] personnel) => new Shift
		{
			ShiftId = ShiftId,
			DepartmentId = DepartmentId,
			Name = "A Shift",
			StartMinuteOfDay = 420,
			DurationMinutes = 1440,
			Personnel = personnel.ToList(),
			Groups = new List<ShiftGroup>
			{
				new ShiftGroup { DepartmentGroupId = Station1, Roles = new List<ShiftGroupRole>() },
				new ShiftGroup { DepartmentGroupId = Station2, Roles = new List<ShiftGroupRole>() }
			}
		};

		private static ShiftDay MakeDay(int id = 55, DateTime? date = null) => new ShiftDay { ShiftDayId = id, ShiftId = ShiftId, Day = date ?? Date };

		private static DepartmentMember Member(string userId, bool deleted = false, bool disabled = false, bool hidden = false) =>
			new DepartmentMember { DepartmentId = DepartmentId, UserId = userId, IsDeleted = deleted, IsDisabled = disabled, IsHidden = hidden };

		[Test]
		public void Static_crews_count_by_default_and_a_saved_off_survives_a_round_trip()
		{
			// D6 (decided 2026-12-07): default on. ProtoBuf never writes a value equal to the member's default, so the true default needs
			// [DefaultValue(true)] or a saved false would come back true.
			new ShiftRosterPolicy().StaticCrewsOnDuty.Should().BeTrue();
			RosterResolver.CountsForDispatch(new RosterSegment { Source = RosterSegmentSources.Static, State = RosterSegmentStates.Confirmed }, null)
				.Should().BeTrue("a department without a saved policy counts static crews");

			var off = Resgrid.Framework.ObjectSerialization.Deserialize<ShiftRosterPolicy>(
				Resgrid.Framework.ObjectSerialization.Serialize(new ShiftRosterPolicy { StaticCrewsOnDuty = false, QualificationMode = 2, HideConflicts = true }));
			off.StaticCrewsOnDuty.Should().BeFalse();
			off.QualificationMode.Should().Be(2);
			off.HideConflicts.Should().BeTrue();

			Resgrid.Framework.ObjectSerialization.Deserialize<ShiftRosterPolicy>(Resgrid.Framework.ObjectSerialization.Serialize(new ShiftRosterPolicy()))
				.StaticCrewsOnDuty.Should().BeTrue();
		}

		[Test]
		public void Day_roster_matches_the_builder_for_standing_signup_and_removal()
		{
			var shift = MakeShift(new ShiftPerson { UserId = "standing", GroupId = Station1 }, new ShiftPerson { UserId = "removed", GroupId = Station1 });
			var day = MakeDay();
			var signups = new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 1, ShiftId = ShiftId, ShiftDay = Date, UserId = "extra", DepartmentGroupId = Station2 },
				new ShiftSignup { ShiftSignupId = 2, ShiftId = ShiftId, ShiftDay = Date, UserId = "removed", DepartmentGroupId = Station1, Denied = true }
			};

			var expected = ShiftRosterBuilder.Build(shift, Date, signups, new List<ShiftSignupTrade>());
			var schedule = RosterResolver.BuildDay(shift, day, signups, null, null, null, Utc, null, null);

			schedule.Roster.Select(x => (x.UserId, x.DepartmentGroupId, x.Source)).Should()
				.BeEquivalentTo(expected.Select(x => (x.UserId, x.DepartmentGroupId, x.Source)));
			schedule.StartsOnUtc.Should().Be(new DateTime(2026, 6, 1, 7, 0, 0, DateTimeKind.Utc));
			schedule.EndsOnUtc.Should().Be(new DateTime(2026, 6, 2, 7, 0, 0, DateTimeKind.Utc));
		}

		[Test]
		public void Deleted_and_disabled_members_are_removed_and_hidden_ones_flagged()
		{
			var shift = MakeShift(
				new ShiftPerson { UserId = "active", GroupId = Station1 },
				new ShiftPerson { UserId = "gone", GroupId = Station1 },
				new ShiftPerson { UserId = "off", GroupId = Station1 },
				new ShiftPerson { UserId = "quiet", GroupId = Station1 },
				new ShiftPerson { UserId = "unknown", GroupId = Station1 });
			var members = new RosterMembers(new[]
			{
				Member("active"), Member("gone", deleted: true), Member("off", disabled: true), Member("quiet", hidden: true)
			});

			var schedule = RosterResolver.BuildDay(shift, MakeDay(), null, null, null, null, Utc, null, members);

			schedule.Roster.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "active", "quiet", "unknown" },
				"a user with no membership row is kept: the roster never drops someone on missing evidence");
			schedule.Roster.Single(x => x.UserId == "quiet").IsHiddenMember.Should().BeTrue();
			schedule.Roster.Single(x => x.UserId == "quiet").IsOnDuty().Should().BeTrue("hidden members still cover");
		}

		[Test]
		public void A_rejoined_member_counts_by_the_current_row()
		{
			var members = new RosterMembers(new[] { Member("back", deleted: true), Member("back") });

			members.IsCurrent("back").Should().BeTrue();
		}

		[Test]
		public void Leave_at_the_start_or_now_takes_the_member_off_duty()
		{
			var shift = MakeShift(new ShiftPerson { UserId = "sick", GroupId = Station1 }, new ShiftPerson { UserId = "later", GroupId = Station1 },
				new ShiftPerson { UserId = "fine", GroupId = Station1 });
			var leave = new List<MemberLeavePeriod>
			{
				new MemberLeavePeriod { UserId = "sick", StartsOn = new DateTime(2026, 6, 1), EndsOn = new DateTime(2026, 6, 3), OffDuty = true },
				new MemberLeavePeriod { UserId = "later", StartsOn = new DateTime(2026, 6, 1, 12, 0, 0), EndsOn = new DateTime(2026, 6, 3), OffDuty = true }
			};
			var now = new DateTime(2026, 6, 1, 13, 0, 0, DateTimeKind.Utc);

			var schedule = RosterResolver.BuildDay(shift, MakeDay(), null, null, null, leave, Utc, now, null);

			schedule.IsActive.Should().BeTrue();
			schedule.Roster.Where(x => x.OnLeave).Select(x => x.UserId).Should().BeEquivalentTo(new[] { "sick", "later" });
			RosterResolver.SegmentsOf(schedule, DepartmentId).Where(x => x.IsOnDuty).Select(x => x.UserId).Should().BeEquivalentTo(new[] { "fine" });
		}

		[Test]
		public void Segments_carry_source_state_and_instants()
		{
			var shift = MakeShift(new ShiftPerson { UserId = "standing", GroupId = Station1 });
			shift.RequireApproval = true;
			var signups = new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 7, ShiftId = ShiftId, ShiftDay = Date, UserId = "waiting", DepartmentGroupId = Station2, ApprovalPending = true }
			};

			var segments = RosterResolver.SegmentsOf(RosterResolver.BuildDay(shift, MakeDay(), signups, null, null, null, Utc, null, null), DepartmentId);

			var standing = segments.Single(x => x.UserId == "standing");
			standing.Source.Should().Be(RosterSegmentSources.Standing);
			standing.State.Should().Be(RosterSegmentStates.Confirmed);
			standing.Hours.Should().Be(24m);
			standing.ShiftDayId.Should().Be(55);
			var waiting = segments.Single(x => x.UserId == "waiting");
			waiting.Source.Should().Be(RosterSegmentSources.Signup);
			waiting.State.Should().Be(RosterSegmentStates.Pending);
			waiting.IsOnDuty.Should().BeFalse();
		}

		[Test]
		public void Static_crews_become_segments_with_member_state_and_leave()
		{
			var staffing = new List<ShiftDayStaffing>
			{
				new ShiftDayStaffing
				{
					ShiftType = StaffedShiftTypes.Workshift, WorkshiftId = "w1", WorkshiftDayId = "wd1", Name = "Engine 1 days",
					Start = new DateTime(2026, 6, 1, 8, 0, 0), End = new DateTime(2026, 6, 1, 20, 0, 0),
					Personnel = new List<ShiftDayStaffingPerson>
					{
						new ShiftDayStaffingPerson { UserId = "driver", UnitId = 5, DepartmentGroupId = Station1 },
						new ShiftDayStaffingPerson { UserId = "driver", UnitId = 5, DepartmentGroupId = Station1 },
						new ShiftDayStaffingPerson { UserId = "gone", UnitId = 5, DepartmentGroupId = Station1 },
						new ShiftDayStaffingPerson { UserId = "away", UnitId = 5, DepartmentGroupId = Station1 }
					}
				},
				new ShiftDayStaffing { ShiftType = StaffedShiftTypes.Assigned, Personnel = new List<ShiftDayStaffingPerson> { new ShiftDayStaffingPerson { UserId = "x" } } }
			};
			var members = new RosterMembers(new[] { Member("driver"), Member("gone", deleted: true), Member("away") });
			var leave = new List<MemberLeavePeriod> { new MemberLeavePeriod { UserId = "away", StartsOn = new DateTime(2026, 5, 1), EndsOn = new DateTime(2026, 7, 1), OffDuty = true } };

			var segments = RosterResolver.StaticSegments(staffing, Utc, members, leave, null);

			segments.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "driver", "away" });
			segments.Should().OnlyContain(x => x.Source == RosterSegmentSources.Static && x.UnitId == 5 && x.GroupId == Station1);
			segments.Single(x => x.UserId == "driver").StartsOnUtc.Should().Be(new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc));
			segments.Single(x => x.UserId == "away").IsOnDuty.Should().BeFalse();
		}

		[Test]
		public void Static_crew_leave_follows_the_shift_day_rule_for_upcoming_running_and_ended_days()
		{
			// Engine 1 days, 08:00-20:00 UTC; "relief" is on off-duty leave from 14:00 that day to the next morning.
			var staffing = new List<ShiftDayStaffing>
			{
				new ShiftDayStaffing
				{
					ShiftType = StaffedShiftTypes.Workshift, WorkshiftId = "w1", WorkshiftDayId = "wd1", Name = "Engine 1 days",
					Start = new DateTime(2026, 6, 1, 8, 0, 0), End = new DateTime(2026, 6, 1, 20, 0, 0),
					Personnel = new List<ShiftDayStaffingPerson> { new ShiftDayStaffingPerson { UserId = "relief", UnitId = 5, DepartmentGroupId = Station1 } }
				}
			};
			var leave = new List<MemberLeavePeriod>
			{
				new MemberLeavePeriod { UserId = "relief", StartsOn = new DateTime(2026, 6, 1, 14, 0, 0), EndsOn = new DateTime(2026, 6, 2, 8, 0, 0), OffDuty = true }
			};

			bool OnLeaveAt(DateTime now) => RosterResolver.StaticSegments(staffing, Utc, null, leave, now).Single().OnLeave;

			OnLeaveAt(new DateTime(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc)).Should().BeTrue("planning the day must not count him for its whole window");
			OnLeaveAt(new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc)).Should().BeFalse("he is on the engine until 14:00");
			OnLeaveAt(new DateTime(2026, 6, 1, 15, 0, 0, DateTimeKind.Utc)).Should().BeTrue();
			OnLeaveAt(new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc)).Should().BeFalse("he worked the day until his leave began");
		}

		[Test]
		public void Dispatch_counts_shift_days_always_static_crews_by_policy_and_desk_rows_never()
		{
			var shiftDay = new RosterSegment { Source = RosterSegmentSources.Standing };
			var crew = new RosterSegment { Source = RosterSegmentSources.Static };
			var desk = new RosterSegment { Source = RosterSegmentSources.Dispatcher };
			var pending = new RosterSegment { Source = RosterSegmentSources.Signup, State = RosterSegmentStates.Pending };
			var onLeave = new RosterSegment { Source = RosterSegmentSources.Standing, OnLeave = true };
			var off = new ShiftRosterPolicy { StaticCrewsOnDuty = false };
			var on = new ShiftRosterPolicy();

			RosterResolver.CountsForDispatch(shiftDay, off).Should().BeTrue();
			RosterResolver.CountsForDispatch(crew, off).Should().BeFalse("with the policy off, static crews are listed, not paged");
			RosterResolver.CountsForDispatch(crew, on).Should().BeTrue();
			RosterResolver.CountsForDispatch(desk, on).Should().BeFalse();
			RosterResolver.CountsForDispatch(pending, on).Should().BeFalse();
			RosterResolver.CountsForDispatch(onLeave, on).Should().BeFalse();
		}

		[Test]
		public void On_duty_for_a_group_takes_its_segments_and_ungrouped_members_of_the_group()
		{
			var segments = new[]
			{
				new RosterSegment { UserId = "grouped", GroupId = Station1 },
				new RosterSegment { UserId = "other", GroupId = Station2 },
				new RosterSegment { UserId = "member" },
				new RosterSegment { UserId = "outsider" }
			};

			RosterResolver.OnDutyForGroup(Station1, segments, new[] { "member" }).Should().BeEquivalentTo(new[] { "grouped", "member" });
		}

		[Test]
		public void An_empty_or_static_only_roster_with_the_policy_off_has_nobody_on_duty()
		{
			var crew = new RosterSegment { UserId = "driver", GroupId = Station1, Source = RosterSegmentSources.Static };

			new[] { crew }.Where(x => RosterResolver.CountsForDispatch(x, new ShiftRosterPolicy { StaticCrewsOnDuty = false })).Should().BeEmpty(
				"callers then page the whole group (the one fallback policy)");
			RosterResolver.OnDutyForGroup(Station1, Array.Empty<RosterSegment>(), Array.Empty<string>()).Should().BeEmpty();
		}

		[Test]
		public void Desk_rows_become_segments()
		{
			var windows = new[]
			{
				new DispatcherDutyWindow { UserId = "console", ShiftId = 3, ShiftDayId = 9, ShiftName = "Comms", StartUtc = new DateTime(2026, 6, 1, 6, 0, 0),
					EndUtc = new DateTime(2026, 6, 1, 18, 0, 0), IsPending = true }
			};

			var segment = RosterResolver.DispatcherSegments(windows, DepartmentId, null).Single();

			segment.Source.Should().Be(RosterSegmentSources.Dispatcher);
			segment.State.Should().Be(RosterSegmentStates.Pending);
			segment.ShiftDayId.Should().Be(9);
		}

		[Test]
		public void Overlapping_shift_days_and_external_items_are_flagged()
		{
			var a = new RosterSegment { UserId = "double", ShiftDayId = 1, ShiftName = "A Shift", StartsOnUtc = new DateTime(2026, 6, 1, 7, 0, 0), EndsOnUtc = new DateTime(2026, 6, 2, 7, 0, 0) };
			var b = new RosterSegment { UserId = "double", ShiftDayId = 2, ShiftName = "Overtime", StartsOnUtc = new DateTime(2026, 6, 2, 6, 0, 0), EndsOnUtc = new DateTime(2026, 6, 2, 10, 0, 0) };
			var sameDay = new RosterSegment { UserId = "double", ShiftDayId = 1, GroupId = Station2, StartsOnUtc = a.StartsOnUtc, EndsOnUtc = a.EndsOnUtc };
			var back = new RosterSegment { UserId = "single", ShiftDayId = 3, StartsOnUtc = new DateTime(2026, 6, 2, 7, 0, 0), EndsOnUtc = new DateTime(2026, 6, 3, 7, 0, 0) };
			var segments = new List<RosterSegment> { a, b, sameDay, back };
			var meeting = new RosterConflict { Kind = RosterConflictKinds.CalendarItem, SubjectId = "44", Label = "Meeting",
				StartsOnUtc = new DateTime(2026, 6, 2, 12, 0, 0), EndsOnUtc = new DateTime(2026, 6, 2, 13, 0, 0) };

			RosterResolver.DetectConflicts(segments, new[] { ("single", meeting), ("nobody", meeting) });

			a.Conflicts.Should().ContainSingle(x => x.Kind == RosterConflictKinds.Segment && x.SubjectId == "2");
			b.Conflicts.Select(x => x.SubjectId).Should().BeEquivalentTo(new[] { "1" }, "two slots of the same day are one day, not a conflict");
			back.Conflicts.Should().ContainSingle(x => x.Kind == RosterConflictKinds.CalendarItem && x.Label == "Meeting");
		}

		[Test]
		public void Day_conflicts_copy_back_to_the_entry()
		{
			var shift = MakeShift(new ShiftPerson { UserId = "double", GroupId = Station1 });
			var schedule = RosterResolver.BuildDay(shift, MakeDay(), null, null, null, null, Utc, null, null);
			var segments = RosterResolver.SegmentsOf(schedule, DepartmentId);
			segments.Add(new RosterSegment { UserId = "double", ShiftDayId = 99, ShiftName = "Other", StartsOnUtc = schedule.StartsOnUtc.AddHours(2),
				EndsOnUtc = schedule.StartsOnUtc.AddHours(4) });

			RosterResolver.DetectConflicts(segments, null);
			RosterResolver.CopyConflicts(schedule, segments);

			schedule.Roster.Single().Conflicts.Should().ContainSingle(x => x.SubjectId == "99");
		}
	}
}
