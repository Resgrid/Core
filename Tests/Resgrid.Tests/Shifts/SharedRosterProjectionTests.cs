using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Ical.Net.CalendarComponents;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.ShiftSharing;
using Resgrid.Services;
using Calendar = Ical.Net.Calendar;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// What a shared roster shows (shifts plan SM2 VS5, VS7, station display; SM1 VS49 iCal): the scope's group and shift filters, names off,
	/// shared views listing only who is on duty (never pending or off, never naming a hidden member), open positions, the station display's
	/// now/next, and the iCal feeds: UTC instants across the March DST change and overnight shifts, stable UIDs that never carry a user id,
	/// pending sign-ups as TENTATIVE, leave days left out, and department feeds with names or counts only.
	/// </summary>
	[TestFixture]
	public class SharedRosterProjectionTests
	{
		private const int Station1 = 100;
		private const int Station2 = 200;
		private const int Medic = 5;
		private const int Driver = 6;

		private static readonly Department Metro = new Department { DepartmentId = 9, Name = "Metro Fire", TimeZone = "Eastern Standard Time" };

		// 2026-03-07 07:00 EST (12:00Z) to 2026-03-08 07:00 EDT (11:00Z): 23 hours across the spring-forward change.
		private static readonly DateTime ADayStart = new DateTime(2026, 3, 7, 12, 0, 0, DateTimeKind.Utc);
		private static readonly DateTime ADayEnd = new DateTime(2026, 3, 8, 11, 0, 0, DateTimeKind.Utc);

		// 2026-03-08 07:00 EDT (11:00Z) to 19:00 EDT (23:00Z).
		private static readonly DateTime DaysStart = new DateTime(2026, 3, 8, 11, 0, 0, DateTimeKind.Utc);
		private static readonly DateTime DaysEnd = new DateTime(2026, 3, 8, 23, 0, 0, DateTimeKind.Utc);

		private static SharedRosterLookups Lookups() => new SharedRosterLookups
		{
			Department = Metro,
			Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				["u1"] = "Alex Able", ["u2"] = "Blake Pending", ["u3"] = "Casey Leave", ["u4"] = "Drew Hidden", ["u5"] = "Erin Trade", ["u6"] = "Finn Days", ["u7"] = "Gale Crew"
			},
			Groups = new Dictionary<int, DepartmentGroup>
			{
				[Station1] = new DepartmentGroup { DepartmentGroupId = Station1, Name = "Station 1", Latitude = "40.1", Longitude = "-75.2" },
				[Station2] = new DepartmentGroup { DepartmentGroupId = Station2, Name = "Station 2" }
			},
			RoleNames = new Dictionary<int, string> { [Medic] = "Medic", [Driver] = "Driver" },
			MemberRoles = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase) { ["u1"] = new List<int> { Medic, Driver }, ["u5"] = new List<int> { Driver } }
		};

		private static RosterSegment Segment(string user, int shiftDayId, int group, DateTime start, DateTime end, RosterSegmentSources source = RosterSegmentSources.Standing,
			RosterSegmentStates state = RosterSegmentStates.Confirmed, bool onLeave = false, bool hidden = false, string name = "A Platoon") => new RosterSegment
		{
			DepartmentId = 9, UserId = user, ShiftDayId = shiftDayId, ShiftName = name, GroupId = group, StartsOnUtc = start, EndsOnUtc = end, Source = source, State = state,
			OnLeave = onLeave, IsHiddenMember = hidden
		};

		private static RosterWindow Window()
		{
			var aPlatoon = new Shift
			{
				ShiftId = 1, Name = "A Platoon", Color = "#c00",
				Groups = new List<ShiftGroup>
				{
					new ShiftGroup { DepartmentGroupId = Station1, Roles = new List<ShiftGroupRole> { new ShiftGroupRole { PersonnelRoleId = Medic, Required = 2 } } },
					new ShiftGroup { DepartmentGroupId = Station2, Roles = new List<ShiftGroupRole> { new ShiftGroupRole { PersonnelRoleId = Driver, Required = 1 } } }
				}
			};
			var days = new Shift { ShiftId = 2, Name = "Days", Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = Station2, Roles = new List<ShiftGroupRole>() } } };

			return new RosterWindow
			{
				DepartmentId = 9,
				TimeZone = Metro.TimeZone,
				Schedules = new List<ShiftDaySchedule>
				{
					new ShiftDaySchedule
					{
						Day = new ShiftDay { ShiftDayId = 11, ShiftId = 1 }, Shift = aPlatoon, StartsOnUtc = ADayStart, EndsOnUtc = ADayEnd,
						Needs = new Dictionary<int, Dictionary<int, int>> { [Station1] = new Dictionary<int, int> { [Medic] = 1 } }
					},
					new ShiftDaySchedule { Day = new ShiftDay { ShiftDayId = 12, ShiftId = 2 }, Shift = days, StartsOnUtc = DaysStart, EndsOnUtc = DaysEnd }
				},
				Segments = new List<RosterSegment>
				{
					Segment("u1", 11, Station1, ADayStart, ADayEnd),
					Segment("u2", 11, Station1, ADayStart, ADayEnd, RosterSegmentSources.Signup, RosterSegmentStates.Pending),
					Segment("u3", 11, Station1, ADayStart, ADayEnd, onLeave: true),
					Segment("u4", 11, Station2, ADayStart, ADayEnd, hidden: true),
					Segment("u5", 11, Station2, ADayStart.AddHours(12), ADayEnd, RosterSegmentSources.Trade),
					Segment("u6", 12, Station2, DaysStart, DaysEnd, name: "Days"),
					new RosterSegment
					{
						DepartmentId = 9, UserId = "u7", WorkshiftDayId = "ws-1", ShiftName = "Engine 1", GroupId = Station1, StartsOnUtc = DaysStart, EndsOnUtc = DaysEnd,
						Source = RosterSegmentSources.Static
					}
				}
			};
		}

		private static readonly DateTime During = ADayStart.AddHours(2);

		// ---------------------------------------------------------------- projection

		[Test]
		public void A_shared_view_lists_only_who_is_on_duty_and_never_names_a_hidden_member()
		{
			var view = SharedRosterProjection.Build(Window(), new RosterShareScope(), Lookups(), During);

			var a = view.Shifts.Single(s => s.Key == "s:11");
			var s1 = a.Groups.Single(g => g.GroupId == Station1);
			s1.Members.Select(m => m.Name).Should().Equal("Alex Able");
			s1.OnDutyCount.Should().Be(1, "pending and leave are not on duty");
			s1.Members[0].Roles.Should().Equal("Medic");
			s1.Needs.Should().ContainSingle(n => n.RoleName == "Medic" && n.Required == 2 && n.Open == 1);
			s1.Latitude.Should().Be(40.1);

			var s2 = a.Groups.Single(g => g.GroupId == Station2);
			s2.OnDutyCount.Should().Be(2, "the hidden member still counts");
			s2.Members.Select(m => m.Name).Should().Equal("Erin Trade");
			s2.Members[0].Traded.Should().BeTrue();
			s2.Members[0].Partial.Should().BeTrue();

			var text = string.Join("|", view.Shifts.SelectMany(s => s.Groups).SelectMany(g => g.Members).Select(m => m.Name));
			text.Should().NotContain("Blake").And.NotContain("Casey").And.NotContain("Drew");
			a.IsActive.Should().BeTrue();
			a.StartsLocal.Should().Be(new DateTime(2026, 3, 7, 7, 0, 0));
			a.EndsLocal.Should().Be(new DateTime(2026, 3, 8, 7, 0, 0), "07:00 local on both sides of the DST change");
		}

		[Test]
		public void An_internal_view_lists_pending_and_off_members_and_names_hidden_ones()
		{
			var view = SharedRosterProjection.Build(Window(), new RosterShareScope(), Lookups(), During, internalView: true);

			var s1 = view.Shifts.Single(s => s.Key == "s:11").Groups.Single(g => g.GroupId == Station1);
			s1.Members.Select(m => (m.Name, m.State)).Should().Equal(
				("Alex Able", SharedRosterMemberStates.OnDuty), ("Blake Pending", SharedRosterMemberStates.Pending), ("Casey Leave", SharedRosterMemberStates.Off));
			view.Shifts.Single(s => s.Key == "s:11").Groups.Single(g => g.GroupId == Station2).Members.Select(m => m.Name).Should().Contain("Drew Hidden");
		}

		[Test]
		public void Group_and_shift_filters_apply_and_names_off_keeps_only_counts()
		{
			var groups = SharedRosterProjection.Build(Window(), new RosterShareScope { GroupIds = new List<int> { Station1 } }, Lookups(), During);
			groups.Shifts.Select(s => s.Key).Should().Equal("s:11");
			groups.Shifts.SelectMany(s => s.Groups).Select(g => g.GroupId).Should().OnlyContain(id => id == Station1);

			var shifts = SharedRosterProjection.Build(Window(), new RosterShareScope { ShiftIds = new List<int> { 2 }, IncludeStatic = true }, Lookups(), During);
			shifts.Shifts.Select(s => s.Key).Should().Equal(new[] { "s:12" }, "a shift filter leaves static crews out");

			var noNames = SharedRosterProjection.Build(Window(), new RosterShareScope { IncludeNames = false }, Lookups(), During);
			noNames.IncludeNames.Should().BeFalse();
			noNames.Shifts.SelectMany(s => s.Groups).SelectMany(g => g.Members).Should().BeEmpty();
			noNames.Shifts.Single(s => s.Key == "s:11").OnDutyCount.Should().Be(3);
		}

		[Test]
		public void Static_crews_show_only_when_the_scope_includes_them()
		{
			SharedRosterProjection.Build(Window(), new RosterShareScope(), Lookups(), During).Shifts.Should().NotContain(s => s.IsStatic);

			var view = SharedRosterProjection.Build(Window(), new RosterShareScope { IncludeStatic = true }, Lookups(), During);
			var crew = view.Shifts.Single(s => s.IsStatic);
			crew.Key.Should().Be("w:ws-1");
			crew.Groups.Single().Members.Single().Name.Should().Be("Gale Crew");
		}

		[Test]
		public void The_station_display_shows_the_shift_on_now_and_the_next_one_at_the_station()
		{
			var view = SharedRosterProjection.Build(Window(), new RosterShareScope { GroupIds = new List<int> { Station2 } }, Lookups(), During);
			var display = SharedRosterProjection.Station(view, Station2, Lookups(), During);

			display.StationName.Should().Be("Station 2");
			display.Current.Select(s => s.Key).Should().Equal("s:11");
			display.Next.Select(s => s.Key).Should().Equal("s:12");
			display.Current.Concat(display.Next).SelectMany(s => s.Groups).Should().OnlyContain(g => g.GroupId == Station2);

			var later = SharedRosterProjection.Station(view, Station2, Lookups(), DaysStart.AddHours(1));
			later.Current.Select(s => s.Key).Should().Equal("s:12");
			later.Next.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- iCal

		private static List<CalendarEvent> Events(string ics) => Calendar.Load(ics).Events.OrderBy(e => e.DtStart.AsUtc).ToList();

		[Test]
		public void The_member_feed_keeps_utc_instants_across_dst_and_overnight_shifts()
		{
			var window = Window();
			window.Segments.Add(Segment("u1", 12, Station2, DaysStart, DaysEnd, name: "Days"));

			var ics = ShiftCalendarIcs.Member(window, "u1", Metro, Lookups().Groups, "My shifts");
			var events = Events(ics);

			events.Should().HaveCount(2);
			events[0].DtStart.AsUtc.Should().Be(ADayStart);
			events[0].DtEnd.AsUtc.Should().Be(ADayEnd, "23 hours: the clocks went forward overnight");
			events[0].Summary.Should().Be("A Platoon");
			events[0].Location.Should().Be("Station 1");
			events[1].DtStart.AsUtc.Should().Be(DaysStart);
			events[1].Summary.Should().Be("Days");
			ics.Should().Contain("X-WR-TIMEZONE:America/New_York").And.Contain("X-WR-CALNAME:My shifts").And.Contain("X-WR-CACHETIME:PT");
			ics.Should().NotContain("u1");
		}

		[Test]
		public void Member_feed_uids_are_stable_per_day_and_member_and_never_carry_the_user_id()
		{
			var first = Events(ShiftCalendarIcs.Member(Window(), "u1", Metro, Lookups().Groups, "x")).Single();
			var changed = Window();
			changed.Segments.Single(s => s.UserId == "u1").EndsOnUtc = ADayEnd.AddHours(2);
			var second = Events(ShiftCalendarIcs.Member(changed, "U1", Metro, Lookups().Groups, "x")).Single();

			second.Uid.Should().Be(first.Uid, "the same shift day and member, so calendars update the event in place");
			first.Uid.Should().Be(ShiftCalendarIcs.MemberUid("s:11", "u1")).And.EndWith("@resgrid").And.NotContain("u1");
			ShiftCalendarIcs.MemberUid("s:11", "u5").Should().NotBe(first.Uid);
			ShiftCalendarIcs.MemberUid("s:12", "u1").Should().NotBe(first.Uid);
		}

		[Test]
		public void Pending_days_are_tentative_traded_days_say_so_and_leave_and_dispatcher_rows_are_left_out()
		{
			var window = Window();
			window.Segments.Add(Segment("u2", 12, Station2, DaysStart, DaysEnd, RosterSegmentSources.Dispatcher, name: "Days"));

			var pending = Events(ShiftCalendarIcs.Member(window, "u2", Metro, Lookups().Groups, "x")).Single();
			pending.Status.Should().Be("TENTATIVE");
			pending.Description.Should().Contain("Pending approval");

			Events(ShiftCalendarIcs.Member(window, "u3", Metro, Lookups().Groups, "x")).Should().BeEmpty("a day the member is off for is left out");

			var traded = Events(ShiftCalendarIcs.Member(window, "u5", Metro, Lookups().Groups, "x")).Single();
			traded.Status.Should().Be("CONFIRMED");
			traded.Description.Should().Contain("Traded shift");
			traded.DtStart.AsUtc.Should().Be(ADayStart.AddHours(12), "the member's own part of the shift");
		}

		[Test]
		public void The_department_feed_shows_names_or_counts_and_open_positions_per_shift_day()
		{
			var named = SharedRosterProjection.Build(Window(), new RosterShareScope { IncludeNames = true }, Lookups(), During);
			var events = Events(ShiftCalendarIcs.Department(named, Metro, "Metro shifts"));
			events.Select(e => e.Uid).Should().Equal(ShiftCalendarIcs.DayUid("s:11"), ShiftCalendarIcs.DayUid("s:12"));
			events[0].Description.Should().Contain("Station 1: Alex Able (open: Medic x1)").And.Contain("Station 2: Erin Trade");
			events[0].Description.Should().NotContain("Drew").And.NotContain("Blake").And.NotContain("Casey");
			events[0].Transparency.Should().Be("TRANSPARENT");

			var counts = SharedRosterProjection.Build(Window(), new RosterShareScope { IncludeNames = false }, Lookups(), During);
			var countEvents = Events(ShiftCalendarIcs.Department(counts, Metro, "Metro shifts"));
			countEvents[0].Description.Should().Contain("Station 1: 1 on duty").And.Contain("Station 2: 2 on duty").And.NotContain("Alex");
		}

		[Test]
		public void Protected_text_never_goes_out_in_a_feed()
		{
			var groups = new Dictionary<int, DepartmentGroup> { [Station1] = new DepartmentGroup { DepartmentGroupId = Station1, Name = ProtectedDataEnvelope.Prefix + "secret" } };
			var ics = ShiftCalendarIcs.Member(Window(), "u1", Metro, groups, "x");
			ics.Should().NotContain(ProtectedDataEnvelope.Prefix).And.NotContain("secret");
		}

		// ---------------------------------------------------------------- live views

		private static RosterShareScope WithStatic => new RosterShareScope { IncludeStatic = true };

		[Test]
		public void A_live_view_drops_the_tour_that_ended_this_morning()
		{
			// One hour after the overnight A Platoon tour ended (07:00 local); Days and the static crew run 07:00-19:00.
			var afterTour = ADayEnd.AddHours(1);
			var view = SharedRosterProjection.WithoutEnded(SharedRosterProjection.Build(Window(), WithStatic, Lookups(), afterTour), afterTour);

			view.Shifts.Select(s => s.Key).Should().BeEquivalentTo(new[] { "s:12", "w:ws-1" });
			view.Days.Should().OnlyContain(d => d.Shifts.Count > 0, "a day whose tours all ended is not listed");
			view.Days.Select(d => d.LocalDate).Should().Equal(new DateTime(2026, 3, 8));
		}

		[Test]
		public void A_live_view_keeps_running_and_upcoming_tours_and_a_tour_ending_now_is_over()
		{
			var running = SharedRosterProjection.WithoutEnded(SharedRosterProjection.Build(Window(), WithStatic, Lookups(), During), During);
			running.Shifts.Select(s => s.Key).Should().BeEquivalentTo(new[] { "s:11", "s:12", "w:ws-1" });

			var atEnd = SharedRosterProjection.WithoutEnded(SharedRosterProjection.Build(Window(), WithStatic, Lookups(), ADayEnd), ADayEnd);
			atEnd.Shifts.Select(s => s.Key).Should().NotContain("s:11", "the tour ends at that instant");
		}
	}
}
