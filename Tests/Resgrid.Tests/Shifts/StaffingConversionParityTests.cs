using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Availability;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 (shifts plan §4.6): converting Staffing Schedules into availability rows. The converted rows start at exactly the local
	/// times the staffing scheduler (ScheduledTask.GetDueOccurrence, the check StaffingScheduleLogic.DueItems applies) would fire, carry the
	/// same levels, and tile the week so the level in effect at any moment is the one the scheduler last set.
	/// </summary>
	[TestFixture]
	public class StaffingConversionParityTests
	{
		private const int Dept = 3;
		private const string User = "member";
		private static readonly Department NewYork = new Department { DepartmentId = Dept, TimeZone = "Eastern Standard Time" };

		private static ScheduledTask Weekly(int id, string time, int level, params DayOfWeek[] days) => new ScheduledTask
		{
			ScheduledTaskId = id, DepartmentId = Dept, UserId = User, Active = true, TaskType = (int)TaskTypes.UserStaffingLevel,
			ScheduleType = (int)ScheduleTypes.Weekly, Time = time, Data = level.ToString(),
			Sunday = days.Contains(DayOfWeek.Sunday), Monday = days.Contains(DayOfWeek.Monday), Tuesday = days.Contains(DayOfWeek.Tuesday),
			Wednesday = days.Contains(DayOfWeek.Wednesday), Thursday = days.Contains(DayOfWeek.Thursday), Friday = days.Contains(DayOfWeek.Friday),
			Saturday = days.Contains(DayOfWeek.Saturday)
		};

		private static readonly DayOfWeek[] Weekdays = { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };

		private static List<ScheduledTask> Schedules() => new List<ScheduledTask>
		{
			Weekly(11, "7:00 AM", (int)UserStateTypes.Available, Weekdays),
			Weekly(12, "19:00", (int)UserStateTypes.Unavailable, Weekdays),
			Weekly(13, "0930", (int)UserStateTypes.Delayed, DayOfWeek.Saturday)
		};

		private static int KindFor(int level) => MemberAvailabilityService.ConvertedKind((int)BuiltInStatusBaseTypes.ForStaffing(level));

		[Test]
		public void Each_task_becomes_rows_lasting_until_the_next_change()
		{
			var result = StaffingScheduleConversion.Convert(Schedules(), Dept, User, new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), NewYork, KindFor);

			result.ConvertedTaskIds.Should().Equal(11, 12, 13);
			result.SkippedTaskIds.Should().BeEmpty();
			result.Rows.Should().OnlyContain(r => r.Source == (int)MemberAvailabilitySources.Converted && r.UserId == User && r.DepartmentId == Dept);

			var morning = result.Rows.Where(r => r.ScheduledTaskId == 11).ToList();
			morning.Should().ContainSingle();
			morning[0].DaysOfWeek.Should().Be(AvailabilityExpander.DaysOf(Weekdays));
			morning[0].StartMinuteOfDay.Should().Be(7 * 60);
			morning[0].DurationMinutes.Should().Be(12 * 60);
			morning[0].Kind.Should().Be((int)MemberAvailabilityKinds.Available);

			// Evenings run to the next morning; Friday's runs to Saturday 09:30.
			var evening = result.Rows.Where(r => r.ScheduledTaskId == 12).OrderBy(r => r.DurationMinutes).ToList();
			evening.Select(r => r.DurationMinutes).Should().Equal(12 * 60, 14 * 60 + 30);
			evening[0].DaysOfWeek.Should().Be(AvailabilityExpander.DaysOf(new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday }));
			evening[1].DaysOfWeek.Should().Be(AvailabilityExpander.DaysOf(new[] { DayOfWeek.Friday }));
			evening.Should().OnlyContain(r => r.Kind == (int)MemberAvailabilityKinds.Unavailable && r.StaffingLevel == (int)UserStateTypes.Unavailable);

			// Saturday 09:30 runs to Monday 07:00.
			result.Rows.Single(r => r.ScheduledTaskId == 13).DurationMinutes.Should().Be(45 * 60 + 30);

			foreach (var row in result.Rows)
				AvailabilityRules.Validate(row, _ => true).Should().Be(AvailabilityErrors.None);
		}

		[Test]
		public void Converted_rows_fire_when_the_staffing_scheduler_would()
		{
			var tasks = Schedules();
			var rows = StaffingScheduleConversion.Convert(tasks, Dept, User, new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), NewYork, KindFor).Rows;
			for (var i = 0; i < rows.Count; i++)
				rows[i].MemberAvailabilityId = i + 1;

			// Two weeks with no DST change (April 2026), a scheduler tick every five minutes, local wall clock.
			var startLocal = new DateTime(2026, 4, 5);
			var endLocal = startLocal.AddDays(14);
			var lookAhead = new TimeSpan(0, 5, 30);
			var fired = new HashSet<(DateTime, int)>();
			for (var tick = startLocal; tick < endLocal; tick = tick.AddMinutes(5))
				foreach (var task in tasks)
				{
					var due = task.GetDueOccurrence(tick, lookAhead, TimeSpan.Zero);
					if (due.HasValue && due.Value >= startLocal && due.Value < endLocal)
						fired.Add((due.Value, int.Parse(task.Data)));
				}

			var fromUtc = AvailabilityExpander.ToUtc(startLocal, NewYork);
			var toUtc = AvailabilityExpander.ToUtc(endLocal, NewYork);
			var windows = AvailabilityExpander.Expand(rows, NewYork, fromUtc, toUtc);
			var starts = windows.Where(w => w.StartsOnUtc >= fromUtc && w.StartsOnUtc < toUtc)
				.Select(w => (DateTime.SpecifyKind(w.StartsOnUtc, DateTimeKind.Utc).TimeConverter(NewYork), w.StaffingLevel.Value)).ToHashSet();

			fired.Should().HaveCount(2 * (5 + 5 + 1));
			starts.Should().BeEquivalentTo(fired);

			// The windows tile the time: at any moment exactly one covers it, with the level the scheduler last set.
			var ordered = fired.OrderBy(f => f.Item1).ToList();
			for (var probe = startLocal.AddDays(2).AddMinutes(7); probe < endLocal; probe = probe.AddMinutes(97))
			{
				var probeUtc = AvailabilityExpander.ToUtc(probe, NewYork);
				var covering = windows.Where(w => w.StartsOnUtc <= probeUtc && probeUtc < w.EndsOnUtc).ToList();
				covering.Should().ContainSingle($"one converted window covers {probe:yyyy-MM-dd HH:mm}");
				covering[0].StaffingLevel.Should().Be(ordered.Last(f => f.Item1 <= probe).Item2);
			}
		}

		[Test]
		public void Dated_tasks_become_one_off_windows_and_past_or_unreadable_ones_are_handled()
		{
			var now = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
			var future = new ScheduledTask
			{
				ScheduledTaskId = 21, DepartmentId = Dept, UserId = User, Active = true, TaskType = (int)TaskTypes.UserStaffingLevel,
				ScheduleType = (int)ScheduleTypes.SpecifcDateTime, SpecifcDate = new DateTime(2026, 4, 10, 18, 0, 0), Data = "1"
			};
			var past = new ScheduledTask
			{
				ScheduledTaskId = 22, DepartmentId = Dept, UserId = User, Active = true, TaskType = (int)TaskTypes.UserStaffingLevel,
				ScheduleType = (int)ScheduleTypes.SpecifcDateTime, SpecifcDate = new DateTime(2026, 3, 1, 18, 0, 0), Data = "2"
			};
			var unreadable = Weekly(23, "half past", 0, DayOfWeek.Monday);
			var otherMember = Weekly(24, "08:00", 0, DayOfWeek.Monday);
			otherMember.UserId = "someone-else";
			var inactive = Weekly(25, "08:00", 0, DayOfWeek.Monday);
			inactive.Active = false;

			var result = StaffingScheduleConversion.Convert(new[] { future, past, unreadable, otherMember, inactive }, Dept, User, now, NewYork, KindFor);

			result.ConvertedTaskIds.Should().BeEquivalentTo(new[] { 21, 22 });
			result.SkippedTaskIds.Should().Equal(23);
			var row = result.Rows.Single();
			row.ScheduledTaskId.Should().Be(21);
			row.DaysOfWeek.Should().Be(0);
			row.StartsOnUtc.Should().Be(new DateTime(2026, 4, 10, 22, 0, 0, DateTimeKind.Utc), "18:00 EDT");
			(row.EndsOnUtc.Value - row.StartsOnUtc.Value).TotalMinutes.Should().Be(StaffingScheduleConversion.OneOffDefaultMinutes);
			row.StaffingLevel.Should().Be(1);
		}

		[Test]
		public void A_past_dated_task_the_scheduler_could_still_run_late_is_carried_over()
		{
			// 2026-04-01 12:00 EDT; the scheduler catches up two hours on the same local day.
			var now = new DateTime(2026, 4, 1, 16, 0, 0, DateTimeKind.Utc);
			var catchUp = TimeSpan.FromMinutes(120);
			ScheduledTask Dated(int id, DateTime local, DateTime? addedOnUtc = null) => new ScheduledTask
			{
				ScheduledTaskId = id, DepartmentId = Dept, UserId = User, Active = true, TaskType = (int)TaskTypes.UserStaffingLevel,
				ScheduleType = (int)ScheduleTypes.SpecifcDateTime, SpecifcDate = local, Data = "2", AddedOn = addedOnUtc
			};
			var lateButDue = Dated(31, new DateTime(2026, 4, 1, 11, 0, 0));
			var tooLate = Dated(32, new DateTime(2026, 4, 1, 9, 30, 0));
			var yesterday = Dated(33, new DateTime(2026, 3, 31, 23, 0, 0));
			var addedAfter = Dated(34, new DateTime(2026, 4, 1, 11, 30, 0), new DateTime(2026, 4, 1, 15, 45, 0, DateTimeKind.Utc));

			var result = StaffingScheduleConversion.Convert(new[] { lateButDue, tooLate, yesterday, addedAfter }, Dept, User, now, NewYork, KindFor, catchUp);

			result.ConvertedTaskIds.Should().BeEquivalentTo(new[] { 31, 32, 33, 34 }, "every one is turned off; the one still due lives on as a window");
			var row = result.Rows.Single();
			row.ScheduledTaskId.Should().Be(31);
			row.StartsOnUtc.Should().Be(new DateTime(2026, 4, 1, 15, 0, 0, DateTimeKind.Utc), "11:00 EDT, so the staffing pass catches it up");
			row.StaffingLevel.Should().Be(2);

			StaffingScheduleConversion.Convert(new[] { Dated(31, new DateTime(2026, 4, 1, 11, 0, 0)) }, Dept, User, now, NewYork, KindFor).Rows
				.Should().BeEmpty("with no catch-up a past date is only turned off");
		}

		[Test]
		public void Converted_kind_follows_the_levels_meaning()
		{
			MemberAvailabilityService.ConvertedKind((int)StaffingBaseTypes.Unavailable).Should().Be((int)MemberAvailabilityKinds.Unavailable);
			MemberAvailabilityService.ConvertedKind((int)StaffingBaseTypes.Available).Should().Be((int)MemberAvailabilityKinds.Available);
			MemberAvailabilityService.ConvertedKind((int)StaffingBaseTypes.Delayed).Should().Be((int)MemberAvailabilityKinds.Available);
			MemberAvailabilityService.ConvertedKind(null).Should().Be((int)MemberAvailabilityKinds.Available);
		}
	}

	/// <summary>Shifts SM4 segment adjustments in the roster resolver (SF-35): partial narrows, holdover and early relief add on-duty time.</summary>
	[TestFixture]
	public class RosterAdjustmentsTests
	{
		private static DateTime U(int day, int hour) => new DateTime(2026, 3, day, hour, 0, 0, DateTimeKind.Utc);

		private static RosterSegment Day(string user, int? group = 5) => new RosterSegment
		{
			DepartmentId = 1, UserId = user, ShiftId = 40, ShiftDayId = 400, ShiftName = "A", GroupId = group, PositionId = 9,
			StartsOnUtc = U(2, 7), EndsOnUtc = U(3, 7), Source = RosterSegmentSources.Standing
		};

		private static ShiftSegmentAdjustment Adj(int id, string user, ShiftSegmentAdjustmentKinds kind, DateTime start, DateTime end, int? group = null) => new ShiftSegmentAdjustment
		{
			ShiftSegmentAdjustmentId = id, DepartmentId = 1, ShiftId = 40, ShiftDayId = 400, UserId = user, Kind = (int)kind, StartsOnUtc = start, EndsOnUtc = end,
			DepartmentGroupId = group
		};

		[Test]
		public void Partial_narrows_the_members_day_and_marks_it()
		{
			var segments = new List<RosterSegment> { Day("a"), Day("b") };

			var result = RosterResolver.ApplyAdjustments(segments, new[] { Adj(1, "a", ShiftSegmentAdjustmentKinds.Partial, U(2, 7), U(2, 19)) });

			var a = result.Single(s => s.UserId == "a");
			a.StartsOnUtc.Should().Be(U(2, 7));
			a.EndsOnUtc.Should().Be(U(2, 19));
			a.Source.Should().Be(RosterSegmentSources.Partial);
			result.Single(s => s.UserId == "b").EndsOnUtc.Should().Be(U(3, 7));
		}

		[Test]
		public void Holdover_and_early_relief_add_segments_copied_from_the_members_day()
		{
			var segments = new List<RosterSegment> { Day("a") };

			var result = RosterResolver.ApplyAdjustments(segments, new[]
			{
				Adj(1, "a", ShiftSegmentAdjustmentKinds.Holdover, U(3, 7), U(3, 9)),
				Adj(2, "a", ShiftSegmentAdjustmentKinds.EarlyRelief, U(2, 5), U(2, 7))
			});

			result.Should().HaveCount(3);
			var holdover = result.Single(s => s.Source == RosterSegmentSources.Holdover);
			holdover.StartsOnUtc.Should().Be(U(3, 7));
			holdover.EndsOnUtc.Should().Be(U(3, 9));
			holdover.GroupId.Should().Be(5);
			holdover.PositionId.Should().Be(9);
			holdover.ShiftDayId.Should().Be(400);
			result.Single(s => s.Source == RosterSegmentSources.EarlyRelief).StartsOnUtc.Should().Be(U(2, 5));
		}

		[Test]
		public void Adjustments_for_members_not_on_the_day_and_deleted_ones_change_nothing()
		{
			var segments = new List<RosterSegment> { Day("a") };
			var deleted = Adj(2, "a", ShiftSegmentAdjustmentKinds.Partial, U(2, 7), U(2, 8));
			deleted.IsDeleted = true;

			var result = RosterResolver.ApplyAdjustments(segments, new[] { Adj(1, "zed", ShiftSegmentAdjustmentKinds.Partial, U(2, 7), U(2, 8)), deleted });

			result.Should().ContainSingle().Which.EndsOnUtc.Should().Be(U(3, 7));
		}

		[Test]
		public void A_partial_outside_the_day_removes_the_members_segment()
		{
			var segments = new List<RosterSegment> { Day("a") };

			var result = RosterResolver.ApplyAdjustments(segments, new[] { Adj(1, "a", ShiftSegmentAdjustmentKinds.Partial, U(4, 7), U(4, 8)) });

			result.Should().BeEmpty();
		}

		[TestCase(RosterSegmentSources.Holdover)]
		[TestCase(RosterSegmentSources.EarlyRelief)]
		[TestCase(RosterSegmentSources.Partial)]
		public void Adjusted_segments_count_for_dispatch(RosterSegmentSources source)
		{
			var segment = Day("a");
			segment.Source = source;
			RosterResolver.CountsForDispatch(segment, new ShiftRosterPolicy()).Should().BeTrue();
			segment.OnLeave = true;
			RosterResolver.CountsForDispatch(segment, new ShiftRosterPolicy()).Should().BeFalse();
		}
	}
}
