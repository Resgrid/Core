using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shift-driven staffing's rules (shifts plan §13.3, §13.9), run pass by pass every 5 minutes as the worker does. The simulator keeps
	/// the rows and members the way the service and repository do, so these follow a member's staffing across whole shifts.
	/// </summary>
	[TestFixture]
	public class ShiftDutyStaffingPlannerTests
	{
		private const int OnShift = 101;
		private const int OffDuty = 102;
		private const int Unavailable = 103;
		private const int Available = 104;

		private static readonly Dictionary<int, int> Meanings = new Dictionary<int, int>
		{
			[OnShift] = (int)StaffingBaseTypes.OnShift, [OffDuty] = (int)StaffingBaseTypes.OffDuty,
			[Unavailable] = (int)StaffingBaseTypes.Unavailable, [Available] = (int)StaffingBaseTypes.Available
		};

		// Monday 2026-12-07 07:00 in New York (EST, UTC-5).
		private static readonly DateTime Monday0700 = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

		private static ShiftStaffingAutomationConfig Config(Action<ShiftStaffingAutomationConfig> change = null)
		{
			var config = new ShiftStaffingAutomationConfig { Enabled = true };
			change?.Invoke(config);
			return config;
		}

		private static DutyWindow Window(int sourceId, string userId, DateTime startsUtc, double hours, int shiftId = 1, string name = "A Shift") =>
			new DutyWindow { SourceId = sourceId, ShiftId = shiftId, ShiftName = name, UserId = userId, StartsOnUtc = startsUtc, EndsOnUtc = startsUtc.AddHours(hours) };

		/// <summary>The rows and members the service keeps, changed the way ApplyAsync and the repository change them.</summary>
		private sealed class Sim
		{
			public readonly List<ShiftDutyStaffingChange> Rows = new List<ShiftDutyStaffingChange>();
			public readonly Dictionary<string, DutyStaffingMember> Members = new Dictionary<string, DutyStaffingMember>(StringComparer.OrdinalIgnoreCase);
			public readonly List<(DateTime At, string UserId, int Staffing)> Writes = new List<(DateTime, string, int)>();
			public ShiftStaffingAutomationConfig Config = new ShiftStaffingAutomationConfig { Enabled = true };
			public int? Start = OnShift;
			public int? End = OffDuty;
			public List<DutyWindow> Schedule = new List<DutyWindow>();

			/// <summary>When set, the roster read returns this instead of the schedule (an edit made between passes).</summary>
			public Func<DateTime, List<DutyWindow>> Read;
			private int _nextId = 1;

			public Sim Member(string userId, int? staffing = Available, DateTime? at = null, bool active = true)
			{
				Members[userId] = new DutyStaffingMember
				{
					UserId = userId, IsActive = active, Staffing = staffing, StaffingMeaning = staffing.HasValue ? Meanings[staffing.Value] : 0,
					StaffingOnUtc = at ?? Monday0700.AddDays(-2)
				};
				return this;
			}

			/// <summary>Off-duty leave (a leave of absence or approved time off) for the member, from the shared leave record (D45).</summary>
			public Sim Leave(string userId, DateTime startsUtc, DateTime endsUtc)
			{
				var member = Members[userId];
				member.Leaves = (member.Leaves ?? Array.Empty<DutyLeave>()).Concat(new[] { new DutyLeave { StartsOnUtc = startsUtc, EndsOnUtc = endsUtc } }).ToList();
				return this;
			}

			public void SetStaffing(string userId, int staffing, DateTime at)
			{
				var member = Members[userId];
				member.Staffing = staffing;
				member.StaffingMeaning = Meanings[staffing];
				member.StaffingOnUtc = at;
				member.StaffingWrittenByAutomation = false;
			}

			public void SetStatus(string userId, ActionBaseTypes meaning, DateTime at)
			{
				Members[userId].StatusMeaning = (int)meaning;
				Members[userId].StatusOnUtc = at;
			}

			/// <summary>The days running at now or at now + the look-ahead, as GetActiveShiftDaySchedulesAsync reads them.</summary>
			public List<DutyWindow> Running(DateTime now)
			{
				var later = now + ShiftDutyStaffingPlanner.LookAhead(Config);
				return (Read != null ? Read(now) : Schedule).Where(w => (w.StartsOnUtc <= now && now < w.EndsOnUtc) || (w.StartsOnUtc <= later && later < w.EndsOnUtc)).ToList();
			}

			public List<DutyStaffingAction> Pass(DateTime now)
			{
				var actions = ShiftDutyStaffingPlanner.Plan(new DutyStaffingPlanInput
				{
					UtcNow = now, Config = Config, StartStaffing = Start, EndStaffing = End, Windows = Running(now),
					Rows = Rows.Select(Clone).ToList(), Members = Members
				});

				foreach (var action in actions)
					Apply(action, now);

				return actions;
			}

			public void Run(DateTime from, DateTime to)
			{
				for (var now = from; now <= to; now = now.AddMinutes(5))
					Pass(now);
			}

			private void Apply(DutyStaffingAction action, DateTime now)
			{
				var row = action.Row != null ? Rows.Single(x => x.ShiftDutyStaffingChangeId == action.Row.ShiftDutyStaffingChangeId) : null;

				switch (action.Kind)
				{
					case DutyStaffingActionKinds.Start:
						if (row == null)
						{
							row = new ShiftDutyStaffingChange
							{
								ShiftDutyStaffingChangeId = _nextId++, DepartmentId = 1, SourceKind = action.Window.SourceKind, SourceId = action.Window.SourceId, SourceKey = action.Window.SourceKey,
								ShiftId = action.Window.ShiftId, UserId = action.Window.UserId, WindowStartsOnUtc = action.Window.StartsOnUtc,
								WindowEndsOnUtc = action.Window.EndsOnUtc, StartDueOnUtc = action.DueUtc, UpdatedOnUtc = now
							};
							Rows.Add(row);
						}
						row.StartOutcome = (int)action.Outcome;
						row.StartedOnUtc = now;
						row.UpdatedOnUtc = now;
						if (action.WritesStaffing)
							Write(action.UserId, action.TargetStaffing.Value, now);
						break;
					case DutyStaffingActionKinds.End:
						row.EndOutcome = (int)action.Outcome;
						row.EndDueOnUtc = action.DueUtc;
						row.EndedOnUtc = now;
						row.UpdatedOnUtc = now;
						if (action.WritesStaffing)
							Write(action.UserId, action.TargetStaffing.Value, now);
						break;
					case DutyStaffingActionKinds.Defer:
						row.DeferredSinceUtc ??= now;
						break;
					case DutyStaffingActionKinds.Close:
						row.EndOutcome = (int)action.Outcome;
						row.EndedOnUtc = now;
						break;
					case DutyStaffingActionKinds.Refresh:
						row.WindowEndsOnUtc = action.WindowEndsOnUtc.Value;
						row.EndDueOnUtc = null;
						break;
					case DutyStaffingActionKinds.MarkRemoved:
						if (row.EndOutcome == null && row.EndDueOnUtc == null)
							row.EndDueOnUtc = now;
						break;
				}
			}

			private void Write(string userId, int staffing, DateTime now)
			{
				Writes.Add((now, userId, staffing));
				var member = Members[userId];
				member.Staffing = staffing;
				member.StaffingMeaning = Meanings[staffing];
				member.StaffingOnUtc = now;
				member.StaffingWrittenByAutomation = true;
			}

			private static ShiftDutyStaffingChange Clone(ShiftDutyStaffingChange x) => (ShiftDutyStaffingChange)x.GetType()
				.GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(x, null);

			public ShiftDutyStaffingChange RowFor(int sourceId, string userId) => Rows.Single(x => x.SourceId == sourceId && x.UserId == userId);
		}

		[Test]
		public void Customer_request_Mon_Wed_Fri_07_to_19_sets_on_shift_at_the_start_and_off_duty_at_the_end()
		{
			var sim = new Sim().Member("crew");
			foreach (var day in new[] { 0, 2, 4 })
				sim.Schedule.Add(Window(day + 1, "crew", Monday0700.AddDays(day), 12));

			sim.Run(Monday0700.AddDays(-1), Monday0700.AddDays(6));

			sim.Writes.Should().Equal(
				(Monday0700, "crew", OnShift), (Monday0700.AddHours(12), "crew", OffDuty),
				(Monday0700.AddDays(2), "crew", OnShift), (Monday0700.AddDays(2).AddHours(12), "crew", OffDuty),
				(Monday0700.AddDays(4), "crew", OnShift), (Monday0700.AddDays(4).AddHours(12), "crew", OffDuty));
			sim.Rows.Should().OnlyContain(x => x.StartOutcome == (int)ShiftDutyStaffingOutcomes.Applied && x.EndOutcome == (int)ShiftDutyStaffingOutcomes.Applied);
		}

		[Test]
		public void Back_to_back_days_never_flap_off_duty_between_them()
		{
			var sim = new Sim().Member("crew");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Schedule.Add(Window(2, "crew", Monday0700.AddHours(12), 12, shiftId: 2, name: "Night"));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddDays(1).AddHours(1));

			sim.Writes.Should().Equal((Monday0700, "crew", OnShift), (Monday0700.AddDays(1), "crew", OffDuty));
			sim.RowFor(1, "crew").EndOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.StillOnDuty);
			sim.RowFor(2, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.AlreadyAtTarget);
		}

		[Test]
		public void A_gap_shorter_than_the_look_ahead_is_still_on_duty_and_a_longer_one_is_not()
		{
			var short_ = new Sim().Member("crew");
			short_.Schedule.Add(Window(1, "crew", Monday0700, 12));
			short_.Schedule.Add(Window(2, "crew", Monday0700.AddHours(12).AddMinutes(20), 4));
			short_.Run(Monday0700.AddHours(-1), Monday0700.AddDays(1));
			short_.Writes.Select(w => w.Staffing).Should().Equal(OnShift, OffDuty);

			var long_ = new Sim().Member("crew");
			long_.Schedule.Add(Window(1, "crew", Monday0700, 12));
			long_.Schedule.Add(Window(2, "crew", Monday0700.AddHours(14), 4));
			long_.Run(Monday0700.AddHours(-1), Monday0700.AddDays(1));
			long_.Writes.Select(w => w.Staffing).Should().Equal(OnShift, OffDuty, OnShift, OffDuty);
		}

		[Test]
		public void A_24_48_rotation_sets_staffing_once_each_way_per_tour()
		{
			var sim = new Sim().Member("crew");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 24));
			sim.Schedule.Add(Window(2, "crew", Monday0700.AddDays(3), 24));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddDays(5));

			sim.Writes.Should().Equal((Monday0700, "crew", OnShift), (Monday0700.AddDays(1), "crew", OffDuty),
				(Monday0700.AddDays(3), "crew", OnShift), (Monday0700.AddDays(4), "crew", OffDuty));
		}

		[Test]
		public void Lead_and_lag_minutes_move_the_changes()
		{
			var sim = new Sim().Member("crew");
			sim.Config = Config(c => { c.StartLeadMinutes = 30; c.EndLagMinutes = 15; });
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Run(Monday0700.AddHours(-2), Monday0700.AddHours(14));

			sim.Writes.Should().Equal((Monday0700.AddMinutes(-30), "crew", OnShift), (Monday0700.AddHours(12).AddMinutes(15), "crew", OffDuty));
		}

		[Test]
		public void A_member_already_at_the_target_is_left_alone()
		{
			var sim = new Sim().Member("crew", OnShift);
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Pass(Monday0700);

			sim.Writes.Should().BeEmpty();
			sim.RowFor(1, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.AlreadyAtTarget);
		}

		[Test]
		public void A_members_own_unavailable_is_protected_at_the_start_and_the_end()
		{
			var sim = new Sim().Member("crew", Unavailable, Monday0700.AddHours(-3));
			sim.Config = Config(c => c.ProtectedMeanings = new List<int> { (int)StaffingBaseTypes.Unavailable });
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(13));

			sim.Writes.Should().BeEmpty();
			sim.RowFor(1, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Protected);
			sim.RowFor(1, "crew").EndOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Protected);
		}

		[Test]
		public void Staffing_the_automation_wrote_is_never_protected()
		{
			// Protecting Off Duty must not stop the next shift's start when Off Duty came from this automation.
			var sim = new Sim().Member("crew");
			sim.Config = Config(c => c.ProtectedMeanings = new List<int> { (int)StaffingBaseTypes.OffDuty });
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Schedule.Add(Window(2, "crew", Monday0700.AddDays(1), 12));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddDays(1).AddHours(13));

			sim.Writes.Select(w => w.Staffing).Should().Equal(OnShift, OffDuty, OnShift, OffDuty);
		}

		[Test]
		public void A_staffing_reset_counts_as_the_members_own_choice()
		{
			// A nightly Department Staffing Reset to Unavailable at 06:00 (written by the reset, not this automation) is protected.
			var sim = new Sim().Member("crew", Unavailable, Monday0700.AddHours(-1));
			sim.Config = Config(c => c.ProtectedMeanings = new List<int> { (int)StaffingBaseTypes.Unavailable });
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Pass(Monday0700);

			sim.RowFor(1, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Protected);
		}

		[Test]
		public void A_late_start_after_the_member_changed_staffing_is_superseded()
		{
			var sim = new Sim().Member("crew", Unavailable, Monday0700.AddMinutes(10));
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			// The worker missed 07:00 to 07:15.
			sim.Pass(Monday0700.AddMinutes(20));

			sim.Writes.Should().BeEmpty();
			sim.RowFor(1, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Superseded);
		}

		[Test]
		public void A_late_start_with_nothing_changed_is_still_applied()
		{
			var sim = new Sim().Member("crew");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Pass(Monday0700.AddHours(2));

			sim.Writes.Should().Equal((Monday0700.AddHours(2), "crew", OnShift));
		}

		[Test]
		public void The_end_waits_for_a_member_on_a_call_and_goes_once_the_status_changes()
		{
			var sim = new Sim().Member("crew");
			sim.Config = Config(c => c.HoldoverMaxMinutes = 240);
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(11));
			sim.SetStatus("crew", ActionBaseTypes.Responding, Monday0700.AddHours(11).AddMinutes(30));

			sim.Run(Monday0700.AddHours(12), Monday0700.AddHours(12).AddMinutes(35));
			sim.Writes.Should().ContainSingle();
			sim.RowFor(1, "crew").DeferredSinceUtc.Should().Be(Monday0700.AddHours(12));

			sim.SetStatus("crew", ActionBaseTypes.Available, Monday0700.AddHours(12).AddMinutes(37));
			sim.Run(Monday0700.AddHours(12).AddMinutes(40), Monday0700.AddHours(13));

			sim.Writes.Last().Should().Be((Monday0700.AddHours(12).AddMinutes(40), "crew", OffDuty));
		}

		[Test]
		public void The_holdover_is_capped()
		{
			var sim = new Sim().Member("crew");
			sim.Config = Config(c => c.HoldoverMaxMinutes = 60);
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(11));
			sim.SetStatus("crew", ActionBaseTypes.OnScene, Monday0700.AddHours(11));

			sim.Run(Monday0700.AddHours(11).AddMinutes(5), Monday0700.AddHours(14));

			sim.Writes.Last().Should().Be((Monday0700.AddHours(13), "crew", OffDuty));
		}

		[Test]
		public void A_status_left_from_before_the_shift_does_not_hold_the_end()
		{
			var sim = new Sim().Member("crew");
			sim.Config = Config(c => c.HoldoverMaxMinutes = 240);
			sim.SetStatus("crew", ActionBaseTypes.Responding, Monday0700.AddHours(-5));
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(13));

			sim.Writes.Last().Should().Be((Monday0700.AddHours(12), "crew", OffDuty));
		}

		[Test]
		public void A_member_taken_off_a_running_day_gets_the_end_once_a_later_pass_agrees()
		{
			var sim = new Sim().Member("crew").Member("other");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Schedule.Add(Window(1, "other", Monday0700, 12));
			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(4));

			sim.Schedule.RemoveAll(w => w.UserId == "crew");
			sim.Pass(Monday0700.AddHours(4).AddMinutes(5));
			sim.Writes.Where(w => w.UserId == "crew").Should().ContainSingle("the first pass that misses the member only notes it");

			sim.Pass(Monday0700.AddHours(4).AddMinutes(10));
			sim.Writes.Last().Should().Be((Monday0700.AddHours(4).AddMinutes(10), "crew", OffDuty));
			sim.Writes.Where(w => w.UserId == "other").Should().ContainSingle();
		}

		[Test]
		public void A_member_back_on_the_roster_before_the_removal_is_confirmed_keeps_their_shift()
		{
			var sim = new Sim().Member("crew").Member("other");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Schedule.Add(Window(1, "other", Monday0700, 12));
			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(4));

			// One read missed the member (an edit in flight), the next lists them again.
			sim.Read = now => now == Monday0700.AddHours(4).AddMinutes(5) ? sim.Schedule.Where(w => w.UserId != "crew").ToList() : sim.Schedule;
			sim.Run(Monday0700.AddHours(4).AddMinutes(5), Monday0700.AddHours(11));

			sim.Writes.Where(w => w.UserId == "crew").Should().ContainSingle();
			sim.RowFor(1, "crew").EndDueOnUtc.Should().BeNull("the refresh clears the removal seen earlier");
		}

		[Test]
		public void An_empty_roster_read_never_ends_a_running_day()
		{
			var sim = new Sim().Member("crew");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(4));

			sim.Read = _ => new List<DutyWindow>();
			sim.Run(Monday0700.AddHours(4).AddMinutes(5), Monday0700.AddHours(6));

			sim.Writes.Should().ContainSingle();
			sim.RowFor(1, "crew").EndOutcome.Should().BeNull();
		}

		[Test]
		public void Times_edited_mid_shift_move_the_end()
		{
			var sim = new Sim().Member("crew");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(4));

			sim.Schedule[0].EndsOnUtc = Monday0700.AddHours(8);
			sim.Run(Monday0700.AddHours(4).AddMinutes(5), Monday0700.AddHours(13));

			sim.Writes.Should().Equal((Monday0700, "crew", OnShift), (Monday0700.AddHours(8), "crew", OffDuty));
		}

		[Test]
		public void Turning_it_off_mid_shift_closes_the_day_without_an_end_change()
		{
			var sim = new Sim().Member("crew");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(4));

			sim.Config = new ShiftStaffingAutomationConfig { Enabled = false };
			sim.Run(Monday0700.AddHours(4).AddMinutes(5), Monday0700.AddHours(13));

			sim.Writes.Should().ContainSingle();
			sim.RowFor(1, "crew").EndOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Disabled);
		}

		[Test]
		public void Taking_a_shift_out_of_the_chosen_shifts_closes_its_running_days()
		{
			var sim = new Sim().Member("crew").Member("other");
			sim.Config = Config(c => { c.SelectedShiftsOnly = true; c.ShiftIds = new List<int> { 1, 2 }; });
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12, shiftId: 1));
			sim.Schedule.Add(Window(2, "other", Monday0700, 12, shiftId: 2));
			sim.Schedule.Add(Window(3, "other", Monday0700.AddDays(1), 12, shiftId: 3));
			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(4));

			sim.Config.ShiftIds = new List<int> { 2 };
			sim.Run(Monday0700.AddHours(4).AddMinutes(5), Monday0700.AddDays(2));

			sim.RowFor(1, "crew").EndOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Disabled);
			sim.Writes.Where(w => w.UserId == "crew").Should().ContainSingle();
			sim.Writes.Where(w => w.UserId == "other").Select(w => w.Staffing).Should().Equal(OnShift, OffDuty);
			sim.Rows.Should().NotContain(x => x.ShiftId == 3, "a shift not chosen is never started");
		}

		[Test]
		public void Inactive_members_are_skipped()
		{
			var sim = new Sim().Member("gone", active: false);
			sim.Schedule.Add(Window(1, "gone", Monday0700, 12));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(13));

			sim.Writes.Should().BeEmpty();
			sim.RowFor(1, "gone").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Inactive);
			sim.RowFor(1, "gone").EndOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Inactive);
		}

		[Test]
		public void A_target_matching_no_level_records_no_target()
		{
			var sim = new Sim().Member("crew");
			sim.Start = null;
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Pass(Monday0700);

			sim.Writes.Should().BeEmpty();
			sim.RowFor(1, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.NoTarget);
		}

		[Test]
		public void A_pending_sign_up_is_not_on_duty()
		{
			var department = new Department { DepartmentId = 1, TimeZone = "Eastern Standard Time" };
			var shift = new Shift { ShiftId = 1, Name = "A Shift", StartTime = "07:00", EndTime = "19:00" };
			var day = new ShiftDay { ShiftDayId = 9, ShiftId = 1, Day = new DateTime(2026, 12, 7), Shift = shift };
			var windows = ShiftStaffingAutomationService.WindowsOf(department, new[]
			{
				new ShiftDaySchedule { Day = day, Shift = shift, Roster = new List<ShiftDayRosterEntry>
				{
					new ShiftDayRosterEntry { UserId = "approved" }, new ShiftDayRosterEntry { UserId = "waiting", ApprovalPending = true }
				} }
			});

			windows.Select(w => w.UserId).Should().Equal("approved");
			windows[0].StartsOnUtc.Should().Be(Monday0700);
			windows[0].EndsOnUtc.Should().Be(Monday0700.AddHours(12));
		}

		[TestCase("Eastern Standard Time", 2026, 3, 7, "19:00", "07:00", 11)]
		[TestCase("Eastern Standard Time", 2026, 10, 31, "19:00", "07:00", 13)]
		[TestCase("W. Europe Standard Time", 2026, 3, 28, "07:00", "07:00", 23)]
		[TestCase("W. Europe Standard Time", 2026, 10, 24, "07:00", "07:00", 25)]
		[TestCase("Eastern Standard Time", 2026, 12, 7, "19:00", "07:00", 12)]
		public void Windows_keep_the_elapsed_hours_across_daylight_saving(string zone, int year, int month, int dayOfMonth, string start, string end, int hours)
		{
			var department = new Department { DepartmentId = 1, TimeZone = zone };
			var shift = new Shift { ShiftId = 1, Name = "Night", StartTime = start, EndTime = end };
			var day = new ShiftDay { ShiftDayId = 9, ShiftId = 1, Day = new DateTime(year, month, dayOfMonth) };

			var window = ShiftStaffingAutomationService.WindowsOf(department, new[]
			{
				new ShiftDaySchedule { Day = day, Shift = shift, Roster = new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = "crew" } } }
			}).Single();

			(window.EndsOnUtc - window.StartsOnUtc).Should().Be(TimeSpan.FromHours(hours));
		}

		private static Resgrid.Model.Roster.RosterSegment Segment(string userId, Resgrid.Model.Roster.RosterSegmentSources source, DateTime startUtc, double hours,
			bool onLeave = false, Resgrid.Model.Roster.RosterSegmentStates state = Resgrid.Model.Roster.RosterSegmentStates.Confirmed, int dayId = 9) =>
			new Resgrid.Model.Roster.RosterSegment
			{
				DepartmentId = 1, UserId = userId, ShiftId = 1, ShiftDayId = dayId, ShiftName = "A Shift", Source = source, State = state, OnLeave = onLeave,
				StartsOnUtc = startUtc, EndsOnUtc = startUtc.AddHours(hours)
			};

		[Test]
		public void Holdover_and_early_relief_join_the_day_they_touch_into_one_window()
		{
			var windows = ShiftStaffingAutomationService.WindowsOf(new[]
			{
				Segment("a", Resgrid.Model.Roster.RosterSegmentSources.Standing, Monday0700, 12),
				Segment("a", Resgrid.Model.Roster.RosterSegmentSources.Holdover, Monday0700.AddHours(12), 2),
				Segment("b", Resgrid.Model.Roster.RosterSegmentSources.EarlyRelief, Monday0700.AddHours(-1), 1),
				Segment("B", Resgrid.Model.Roster.RosterSegmentSources.Signup, Monday0700, 12)
			});

			windows.Should().HaveCount(2);
			var a = windows.Single(w => w.UserId == "a");
			(a.StartsOnUtc, a.EndsOnUtc).Should().Be((Monday0700, Monday0700.AddHours(14)));
			var b = windows.Single(w => w.UserId.Equals("b", StringComparison.OrdinalIgnoreCase));
			(b.StartsOnUtc, b.EndsOnUtc).Should().Be((Monday0700.AddHours(-1), Monday0700.AddHours(12)));
			b.ShiftName.Should().Be("A Shift");
		}

		[Test]
		public void A_partial_window_and_a_disjoint_holdover_keep_their_own_keys()
		{
			var windows = ShiftStaffingAutomationService.WindowsOf(new[]
			{
				Segment("a", Resgrid.Model.Roster.RosterSegmentSources.Partial, Monday0700.AddHours(2), 4),
				Segment("a", Resgrid.Model.Roster.RosterSegmentSources.Holdover, Monday0700.AddHours(12), 2)
			}).OrderBy(w => w.StartsOnUtc).ToList();

			windows.Select(w => (w.StartsOnUtc, w.EndsOnUtc)).Should().Equal((Monday0700.AddHours(2), Monday0700.AddHours(6)), (Monday0700.AddHours(12), Monday0700.AddHours(14)));
			windows.Select(w => w.Key).Should().OnlyHaveUniqueItems();
		}

		[Test]
		public void Leave_marked_by_the_roster_is_left_to_the_planner_and_pending_or_static_rows_are_not_windows()
		{
			var windows = ShiftStaffingAutomationService.WindowsOf(new[]
			{
				Segment("leave", Resgrid.Model.Roster.RosterSegmentSources.Standing, Monday0700, 12, onLeave: true),
				Segment("waiting", Resgrid.Model.Roster.RosterSegmentSources.Signup, Monday0700, 12, state: Resgrid.Model.Roster.RosterSegmentStates.Pending),
				new Resgrid.Model.Roster.RosterSegment { UserId = "crew", Source = Resgrid.Model.Roster.RosterSegmentSources.Static, StartsOnUtc = Monday0700, EndsOnUtc = Monday0700.AddHours(12) }
			});

			windows.Select(w => w.UserId).Should().Equal("leave");
		}

		[Test]
		public void A_failed_start_is_retried_and_given_up_after_the_attempts_run_out()
		{
			var window = Window(1, "crew", Monday0700, 12);
			var pending = new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 4, SourceKind = window.SourceKind, SourceId = 1, ShiftId = 1, UserId = "crew", WindowStartsOnUtc = window.StartsOnUtc,
				WindowEndsOnUtc = window.EndsOnUtc, StartDueOnUtc = Monday0700, StartOutcome = (int)ShiftDutyStaffingOutcomes.Pending, Attempts = 2,
				UpdatedOnUtc = Monday0700.AddMinutes(10)
			};
			var member = new DutyStaffingMember { UserId = "crew", IsActive = true, Staffing = Available, StaffingMeaning = (int)StaffingBaseTypes.Available };
			DutyStaffingPlanInput Input(DateTime now, ShiftDutyStaffingChange row) => new DutyStaffingPlanInput
			{
				UtcNow = now, Config = Config(), StartStaffing = OnShift, EndStaffing = OffDuty, Windows = new[] { window }, Rows = new[] { row },
				Members = new Dictionary<string, DutyStaffingMember> { ["crew"] = member }
			};

			ShiftDutyStaffingPlanner.Plan(Input(Monday0700.AddMinutes(12), pending)).Should().BeEmpty("a claim a pass is still working on is left alone");

			var retry = ShiftDutyStaffingPlanner.Plan(Input(Monday0700.AddMinutes(15), pending)).Single();
			retry.Kind.Should().Be(DutyStaffingActionKinds.Start);
			retry.Outcome.Should().Be(ShiftDutyStaffingOutcomes.Applied);
			retry.Row.ShiftDutyStaffingChangeId.Should().Be(4);

			pending.Attempts = ShiftDutyStaffingPlanner.MaxAttempts;
			ShiftDutyStaffingPlanner.Plan(Input(Monday0700.AddMinutes(15), pending)).Single().Outcome.Should().Be(ShiftDutyStaffingOutcomes.Failed);
		}

		[Test]
		public void A_start_a_stopped_pass_wrote_is_linked_instead_of_written_again()
		{
			// The pass that claimed the start wrote On Shift (row 77) a moment after it was due, then stopped before recording it.
			var window = Window(1, "crew", Monday0700, 12);
			var pending = new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 4, SourceKind = window.SourceKind, SourceId = 1, ShiftId = 1, UserId = "crew", WindowStartsOnUtc = window.StartsOnUtc,
				WindowEndsOnUtc = window.EndsOnUtc, StartDueOnUtc = Monday0700, StartOutcome = (int)ShiftDutyStaffingOutcomes.Pending, UpdatedOnUtc = Monday0700
			};
			DutyStaffingPlanInput Input(DateTime staffingOn, string note = "Shift start: A Shift") => new DutyStaffingPlanInput
			{
				UtcNow = Monday0700.AddMinutes(10), Config = Config(), StartStaffing = OnShift, EndStaffing = OffDuty, Windows = new[] { window }, Rows = new[] { pending },
				Members = new Dictionary<string, DutyStaffingMember>
				{
					["crew"] = new DutyStaffingMember { UserId = "crew", IsActive = true, StaffingRowId = 77, Staffing = OnShift, StaffingMeaning = (int)StaffingBaseTypes.OnShift,
						StaffingOnUtc = staffingOn, StaffingNote = note }
				}
			};

			var linked = ShiftDutyStaffingPlanner.Plan(Input(Monday0700.AddSeconds(5))).Single();
			linked.Outcome.Should().Be(ShiftDutyStaffingOutcomes.Applied);
			linked.LinkedStaffingRowId.Should().Be(77);
			linked.WritesStaffing.Should().BeFalse("the staffing is already written");

			// On Shift set before the start was due is the member's own: already at the target, nothing linked.
			var own = ShiftDutyStaffingPlanner.Plan(Input(Monday0700.AddHours(-1))).Single();
			own.Outcome.Should().Be(ShiftDutyStaffingOutcomes.AlreadyAtTarget);
			own.LinkedStaffingRowId.Should().BeNull();

			// The same staffing at the same moment set by a person (no automation note, or an end's note) is theirs: never adopted.
			foreach (var note in new[] { null, "", "Back from training", "Shift end: A Shift" })
			{
				var manual = ShiftDutyStaffingPlanner.Plan(Input(Monday0700.AddSeconds(5), note)).Single();
				manual.Outcome.Should().Be(ShiftDutyStaffingOutcomes.AlreadyAtTarget, "row 77 has note '{0}'", note);
				manual.LinkedStaffingRowId.Should().BeNull();
			}
		}

		[Test]
		public void An_end_a_stopped_pass_wrote_is_linked_and_a_fresh_end_is_not()
		{
			var end = Monday0700.AddHours(12);
			var row = new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 4, SourceKind = 1, SourceId = 1, ShiftId = 1, UserId = "crew", WindowStartsOnUtc = Monday0700, WindowEndsOnUtc = end,
				StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied, EndOutcome = (int)ShiftDutyStaffingOutcomes.Pending, UpdatedOnUtc = end
			};
			var input = new DutyStaffingPlanInput
			{
				UtcNow = end.AddMinutes(10), Config = Config(), StartStaffing = OnShift, EndStaffing = OffDuty, Rows = new[] { row },
				Members = new Dictionary<string, DutyStaffingMember>
				{
					["crew"] = new DutyStaffingMember { UserId = "crew", IsActive = true, StaffingRowId = 88, Staffing = OffDuty, StaffingMeaning = (int)StaffingBaseTypes.OffDuty,
						StaffingOnUtc = end.AddSeconds(5), StaffingNote = "Shift end: #1" }
				}
			};

			var linked = ShiftDutyStaffingPlanner.Plan(input).Single();
			linked.Kind.Should().Be(DutyStaffingActionKinds.End);
			linked.Outcome.Should().Be(ShiftDutyStaffingOutcomes.Applied);
			linked.LinkedStaffingRowId.Should().Be(88);

			// A supervisor set (protected) Off Duty after the claim: their row is never recorded as the automation's.
			input.Members["crew"].StaffingNote = "Sick";
			var supervisor = ShiftDutyStaffingPlanner.Plan(input).Single();
			supervisor.Outcome.Should().Be(ShiftDutyStaffingOutcomes.AlreadyAtTarget);
			supervisor.LinkedStaffingRowId.Should().BeNull();
			input.Members["crew"].StaffingNote = "Shift end: #1";

			// An end nobody claimed yet: the member set Off Duty themselves.
			row.EndOutcome = null;
			var fresh = ShiftDutyStaffingPlanner.Plan(input).Single();
			fresh.Outcome.Should().Be(ShiftDutyStaffingOutcomes.AlreadyAtTarget);
			fresh.LinkedStaffingRowId.Should().BeNull();
		}

		[Test]
		public void A_stale_pending_start_whose_day_is_gone_is_given_up()
		{
			var pending = new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 4, SourceKind = 1, SourceId = 1, ShiftId = 1, UserId = "crew", WindowStartsOnUtc = Monday0700,
				WindowEndsOnUtc = Monday0700.AddHours(12), StartDueOnUtc = Monday0700, StartOutcome = (int)ShiftDutyStaffingOutcomes.Pending,
				UpdatedOnUtc = Monday0700
			};

			var actions = ShiftDutyStaffingPlanner.Plan(new DutyStaffingPlanInput
			{
				UtcNow = Monday0700.AddMinutes(30), Config = Config(), StartStaffing = OnShift, EndStaffing = OffDuty,
				Windows = new[] { Window(2, "other", Monday0700, 12) }, Rows = new[] { pending }
			});

			actions.Should().ContainSingle(a => a.Kind == DutyStaffingActionKinds.Start && a.Outcome == ShiftDutyStaffingOutcomes.Failed && a.Row == pending);
		}

		[Test]
		public void An_end_claimed_by_a_pass_still_working_is_left_alone()
		{
			var row = new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 4, SourceKind = 1, SourceId = 1, ShiftId = 1, UserId = "crew", WindowStartsOnUtc = Monday0700,
				WindowEndsOnUtc = Monday0700.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied,
				EndOutcome = (int)ShiftDutyStaffingOutcomes.Pending, UpdatedOnUtc = Monday0700.AddHours(12).AddMinutes(1)
			};
			var input = new DutyStaffingPlanInput
			{
				Config = Config(), StartStaffing = OnShift, EndStaffing = OffDuty, Rows = new[] { row },
				Members = new Dictionary<string, DutyStaffingMember> { ["crew"] = new DutyStaffingMember { UserId = "crew", IsActive = true, Staffing = OnShift } }
			};

			input.UtcNow = Monday0700.AddHours(12).AddMinutes(3);
			ShiftDutyStaffingPlanner.Plan(input).Should().BeEmpty();

			input.UtcNow = Monday0700.AddHours(12).AddMinutes(6);
			ShiftDutyStaffingPlanner.Plan(input).Should().ContainSingle(a => a.Kind == DutyStaffingActionKinds.End && a.Outcome == ShiftDutyStaffingOutcomes.Applied);
		}

		[Test]
		public void Two_members_are_decided_independently()
		{
			var sim = new Sim().Member("a").Member("b", Unavailable, Monday0700.AddHours(-2));
			sim.Config = Config(c => c.ProtectedMeanings = new List<int> { (int)StaffingBaseTypes.Unavailable });
			sim.Schedule.Add(Window(1, "a", Monday0700, 12));
			sim.Schedule.Add(Window(1, "b", Monday0700, 12));

			sim.Pass(Monday0700);

			sim.Writes.Should().Equal((Monday0700, "a", OnShift));
			sim.RowFor(1, "b").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Protected);
		}

		[Test]
		public void Nothing_is_started_before_it_is_due_or_after_the_day_ends()
		{
			var sim = new Sim().Member("crew");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Pass(Monday0700.AddMinutes(-5)).Should().BeEmpty();
			sim.Pass(Monday0700.AddHours(12)).Should().BeEmpty("a day that has ended is not started late");
			sim.Rows.Should().BeEmpty();
		}

		[Test]
		public void A_member_on_leave_is_never_set_on_duty_and_the_skipped_days_end_sets_nothing()
		{
			// Medical leave all week; still on the Mon/Wed roster.
			var sim = new Sim().Member("crew").Member("partner");
			sim.Leave("crew", Monday0700.AddHours(-7), Monday0700.AddDays(5));
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Schedule.Add(Window(1, "partner", Monday0700, 12));
			sim.Schedule.Add(Window(2, "crew", Monday0700.AddDays(2), 12));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddDays(3));

			sim.Writes.Should().Equal((Monday0700, "partner", OnShift), (Monday0700.AddHours(12), "partner", OffDuty));
			sim.RowFor(1, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.OnLeave);
			sim.RowFor(1, "crew").EndOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.OnLeave);
			sim.RowFor(2, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.OnLeave);
		}

		[Test]
		public void The_start_lead_does_not_reach_back_into_the_last_day_of_leave()
		{
			// Leave ends at local midnight; the shift starts at 07:00 and is staffed 60 minutes early, still after the leave.
			var sim = new Sim().Member("crew");
			sim.Config = Config(c => c.StartLeadMinutes = 60);
			sim.Leave("crew", Monday0700.AddDays(-3), Monday0700.AddHours(-7));
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));

			sim.Pass(Monday0700.AddHours(-1));

			sim.Writes.Should().Equal((Monday0700.AddHours(-1), "crew", OnShift));

			// Leave running until 07:30 covers the 07:00 start, though the lead's 06:00 due is checked first.
			var covered = new Sim().Member("crew");
			covered.Config = Config(c => c.StartLeadMinutes = 60);
			covered.Leave("crew", Monday0700.AddDays(-3), Monday0700.AddMinutes(30));
			covered.Schedule.Add(Window(1, "crew", Monday0700, 12));
			covered.Pass(Monday0700.AddHours(-1));
			covered.Writes.Should().BeEmpty();
			covered.RowFor(1, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.OnLeave);
		}

		[Test]
		public void A_next_shift_that_starts_on_leave_does_not_keep_the_member_on_duty()
		{
			// Day shift, then a night shift back to back, but leave starts with the night: the day's end must set off duty.
			var sim = new Sim().Member("crew");
			sim.Leave("crew", Monday0700.AddHours(12), Monday0700.AddDays(3));
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Schedule.Add(Window(2, "crew", Monday0700.AddHours(12), 12, shiftId: 2, name: "Night"));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddDays(1).AddHours(1));

			sim.Writes.Should().Equal((Monday0700, "crew", OnShift), (Monday0700.AddHours(12), "crew", OffDuty));
			sim.RowFor(1, "crew").EndOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Applied);
			sim.RowFor(2, "crew").StartOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.OnLeave);
		}

		[Test]
		public void Leave_that_begins_mid_shift_ends_the_day_at_the_leaves_start()
		{
			// Injured at 10:00 and put on leave (entered at 10:20): the next pass sets off duty, without waiting for 19:00.
			var sim = new Sim().Member("crew");
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Run(Monday0700.AddMinutes(-5), Monday0700.AddHours(3).AddMinutes(15));
			sim.Leave("crew", Monday0700.AddHours(3), Monday0700.AddDays(14));

			sim.Pass(Monday0700.AddHours(3).AddMinutes(20));

			sim.Writes.Should().Equal((Monday0700, "crew", OnShift), (Monday0700.AddHours(3).AddMinutes(20), "crew", OffDuty));
			var row = sim.RowFor(1, "crew");
			row.EndOutcome.Should().Be((int)ShiftDutyStaffingOutcomes.Applied);
			row.EndDueOnUtc.Should().Be(Monday0700.AddHours(3));

			sim.Run(Monday0700.AddHours(3).AddMinutes(25), Monday0700.AddHours(13));
			sim.Writes.Should().HaveCount(2, "the cut day is settled once");
		}

		private static Resgrid.Model.Roster.RosterSegment StaticSegment(string userId, string workshiftDayId, DateTime startUtc, double hours,
			Resgrid.Model.Roster.RosterSegmentStates state = Resgrid.Model.Roster.RosterSegmentStates.Confirmed) =>
			new Resgrid.Model.Roster.RosterSegment
			{
				DepartmentId = 1, UserId = userId, WorkshiftId = "ws", WorkshiftDayId = workshiftDayId, ShiftName = "Engine 1 crew",
				Source = Resgrid.Model.Roster.RosterSegmentSources.Static, State = state, StartsOnUtc = startUtc, EndsOnUtc = startUtc.AddHours(hours)
			};

		private static DutyWindow StaticWindow(string workshiftDayId, string userId, DateTime startsUtc, double hours) =>
			new DutyWindow
			{
				SourceKind = (int)DutyWindowSourceKinds.StaticShiftDay, SourceId = 0, SourceKey = workshiftDayId, ShiftId = 0, ShiftName = "Engine 1 crew",
				UserId = userId, StartsOnUtc = startsUtc, EndsOnUtc = startsUtc.AddHours(hours)
			};

		[Test]
		public void Static_crew_segments_are_one_static_shift_day_window_per_member_and_workshift_day()
		{
			var windows = ShiftStaffingAutomationService.WindowsOf(new[]
			{
				StaticSegment("crew", "wsd-1", Monday0700, 6),
				StaticSegment("CREW", "WSD-1", Monday0700.AddHours(6), 6),
				StaticSegment("other", "wsd-1", Monday0700, 12),
				StaticSegment("crew", "wsd-2", Monday0700.AddDays(1), 12),
				StaticSegment("waiting", "wsd-1", Monday0700, 12, Resgrid.Model.Roster.RosterSegmentStates.Pending),
				Segment("crew", Resgrid.Model.Roster.RosterSegmentSources.Standing, Monday0700, 12)
			});

			var statics = windows.Where(w => w.SourceKind == (int)DutyWindowSourceKinds.StaticShiftDay).OrderBy(w => w.StartsOnUtc).ThenBy(w => w.UserId).ToList();
			statics.Select(w => (w.SourceKey, w.UserId, w.StartsOnUtc, w.EndsOnUtc)).Should().Equal(
				("wsd-1", "crew", Monday0700, Monday0700.AddHours(12)),
				("wsd-1", "other", Monday0700, Monday0700.AddHours(12)),
				("wsd-2", "crew", Monday0700.AddDays(1), Monday0700.AddDays(1).AddHours(12)));
			statics.Should().OnlyContain(w => w.SourceId == 0 && w.ShiftId == 0 && w.ShiftName == "Engine 1 crew");

			// The member's shift day and static day start together and still never share a key.
			var shiftDay = windows.Single(w => w.SourceKind == (int)DutyWindowSourceKinds.ShiftDay);
			(shiftDay.SourceId, shiftDay.SourceKey).Should().Be((9, String.Empty));
			windows.Select(w => w.Key).Should().OnlyHaveUniqueItems();
			StaticWindow("wsd-1", "crew", Monday0700, 12).Key.Should().NotBe(new DutyWindow { SourceId = 0, UserId = "crew", StartsOnUtc = Monday0700 }.Key);
			StaticWindow("wsd-1", "crew", Monday0700, 12).Key.Should().Be(StaticWindow("WSD-1", "CREW", Monday0700, 12).Key, "the text id is case-insensitive like the user id");
		}

		[Test]
		public void Static_shift_days_are_covered_only_when_the_department_includes_them()
		{
			var shiftsOnly = Config(c => { c.SelectedShiftsOnly = true; c.ShiftIds = new List<int>(); });
			shiftsOnly.IsOn().Should().BeFalse("no shift chosen and static crews left out");
			shiftsOnly.CoversWindow((int)DutyWindowSourceKinds.StaticShiftDay, 0).Should().BeFalse();

			var staticOnly = Config(c => { c.SelectedShiftsOnly = true; c.ShiftIds = new List<int>(); c.IncludeStaticShifts = true; });
			staticOnly.IsOn().Should().BeTrue("static crews alone are a valid choice");
			staticOnly.CoversWindow((int)DutyWindowSourceKinds.StaticShiftDay, 0).Should().BeTrue();
			staticOnly.CoversWindow((int)DutyWindowSourceKinds.ShiftDay, 1).Should().BeFalse();

			Config(c => c.IncludeStaticShifts = false).CoversWindow((int)DutyWindowSourceKinds.StaticShiftDay, 0).Should().BeFalse("every shift still means ordinary shifts only");
			Config(c => c.IncludeStaticShifts = false).CoversWindow((int)DutyWindowSourceKinds.ShiftDay, 1).Should().BeTrue();
			Config(c => { c.Enabled = false; c.IncludeStaticShifts = true; }).CoversWindow((int)DutyWindowSourceKinds.StaticShiftDay, 0).Should().BeFalse();
		}

		[Test]
		public void A_static_crew_day_sets_staffing_like_a_shift_day_when_included_and_not_at_all_otherwise()
		{
			var sim = new Sim().Member("crew");
			sim.Config.IncludeStaticShifts = true;
			sim.Schedule.Add(StaticWindow("wsd-1", "crew", Monday0700, 12));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddHours(13));

			sim.Writes.Should().Equal((Monday0700, "crew", OnShift), (Monday0700.AddHours(12), "crew", OffDuty));
			var row = sim.Rows.Single();
			(row.SourceKind, row.SourceId, row.SourceKey, row.ShiftId).Should().Be(((int)DutyWindowSourceKinds.StaticShiftDay, 0, "wsd-1", 0));
			(row.StartOutcome, row.EndOutcome).Should().Be(((int)ShiftDutyStaffingOutcomes.Applied, (int)ShiftDutyStaffingOutcomes.Applied));

			var excluded = new Sim().Member("crew");
			excluded.Schedule.Add(StaticWindow("wsd-1", "crew", Monday0700, 12));
			excluded.Run(Monday0700.AddHours(-1), Monday0700.AddHours(13));
			excluded.Writes.Should().BeEmpty();
			excluded.Rows.Should().BeEmpty();
		}

		[Test]
		public void A_static_crew_day_back_to_back_with_a_shift_day_never_flaps_off_duty()
		{
			// Day shift 07:00-19:00, then the unit's static night crew 19:00-07:00: one change each way.
			var sim = new Sim().Member("crew");
			sim.Config.IncludeStaticShifts = true;
			sim.Schedule.Add(Window(1, "crew", Monday0700, 12));
			sim.Schedule.Add(StaticWindow("wsd-night", "crew", Monday0700.AddHours(12), 12));

			sim.Run(Monday0700.AddHours(-1), Monday0700.AddDays(1).AddHours(1));

			sim.Writes.Should().Equal((Monday0700, "crew", OnShift), (Monday0700.AddDays(1), "crew", OffDuty));
		}
	}
}
