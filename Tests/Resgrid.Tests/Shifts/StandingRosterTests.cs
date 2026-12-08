using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM2 VS9 "From this day on": the effective-dated standing roster (<see cref="StandingRoster"/>, ShiftPersons.EffectiveFrom /
	/// EffectiveTo) and how the roster builder and resolver read it per day (before / after a split, overnight, a clock change), plus
	/// waitlist rows never being on a roster.
	/// </summary>
	[TestFixture]
	public class StandingRosterTests
	{
		private const int ShiftId = 10;
		private const int StationA = 100;
		private const int StationB = 200;
		private static readonly DateTime Day = new DateTime(2026, 6, 10);

		private static ShiftPerson Row(int id, string userId, int? groupId, DateTime? from = null, DateTime? to = null) =>
			new ShiftPerson { ShiftPersonId = id, ShiftId = ShiftId, UserId = userId, GroupId = groupId, EffectiveFrom = from, EffectiveTo = to };

		private static Shift MakeShift(IEnumerable<ShiftPerson> personnel, int startMinute = 420, int duration = 1440) => new Shift
		{
			ShiftId = ShiftId,
			DepartmentId = 1,
			Name = "A Shift",
			AssignmentType = (int)ShiftAssignmentTypes.Assigned,
			StartMinuteOfDay = startMinute,
			DurationMinutes = duration,
			Personnel = personnel.ToList(),
			Groups = new List<ShiftGroup>
			{
				new ShiftGroup { DepartmentGroupId = StationA, Roles = new List<ShiftGroupRole>() },
				new ShiftGroup { DepartmentGroupId = StationB, Roles = new List<ShiftGroupRole>() }
			}
		};

		/// <summary>The rows after the edit as the database would hold them (inserted rows get ids).</summary>
		private static List<ShiftPerson> Written(StandingRosterEdit edit)
		{
			var next = 1000;
			foreach (var row in edit.Result.Where(x => x.ShiftPersonId == 0))
				row.ShiftPersonId = next++;
			return edit.Result;
		}

		[Test]
		public void IsEffectiveOn_reads_inclusive_local_dates_and_null_as_open()
		{
			Row(1, "a", null).IsEffectiveOn(Day).Should().BeTrue();
			Row(1, "a", null, Day, Day).IsEffectiveOn(Day).Should().BeTrue();
			Row(1, "a", null, Day.AddDays(1)).IsEffectiveOn(Day).Should().BeFalse();
			Row(1, "a", null, null, Day.AddDays(-1)).IsEffectiveOn(Day).Should().BeFalse();
			Row(1, "a", null, Day, null).IsEffectiveOn(Day.AddHours(23)).Should().BeTrue("the time of day is ignored");
			Row(1, "a", null, null, Day.AddDays(-1)).IsEffectiveOnOrAfter(Day).Should().BeFalse();
			Row(1, "a", null, Day.AddDays(5)).IsEffectiveOnOrAfter(Day).Should().BeTrue();
		}

		[Test]
		public void Add_inserts_a_row_from_the_day_and_running_it_again_changes_nothing()
		{
			var edit = StandingRoster.Plan(ShiftId, new List<ShiftPerson>(), Day, new[] { RosterChange.Add("a", StationA) });

			edit.Inserts.Should().ContainSingle();
			edit.Inserts[0].EffectiveFrom.Should().Be(Day);
			edit.Inserts[0].EffectiveTo.Should().BeNull();
			edit.Added.Should().ContainSingle(x => x.UserId == "a" && x.GroupId == StationA);

			var again = StandingRoster.Plan(ShiftId, Written(edit), Day, new[] { RosterChange.Add("a", StationA) });
			again.IsEmpty.Should().BeTrue();
			again.Added.Should().BeEmpty();
		}

		[Test]
		public void Remove_ends_an_open_row_the_day_before_and_never_touches_earlier_days()
		{
			var rows = new List<ShiftPerson> { Row(1, "a", StationA, Day.AddDays(-30)) };

			var edit = StandingRoster.Plan(ShiftId, rows, Day, new[] { RosterChange.Remove("a", StationA) });

			edit.Updates.Should().ContainSingle();
			edit.Updates[0].ShiftPersonId.Should().Be(1);
			edit.Updates[0].EffectiveFrom.Should().Be(Day.AddDays(-30), "the start (the past) is kept");
			edit.Updates[0].EffectiveTo.Should().Be(Day.AddDays(-1));
			edit.Deletes.Should().BeEmpty();
			rows[0].EffectiveTo.Should().BeNull("the plan is pure; the caller writes it");

			var written = Written(edit);
			StandingRoster.On(written, Day.AddDays(-1)).Should().ContainSingle(x => x.UserId == "a");
			StandingRoster.On(written, Day).Should().BeEmpty();
			StandingRoster.Plan(ShiftId, written, Day, new[] { RosterChange.Remove("a", StationA) }).IsEmpty.Should().BeTrue();
		}

		[Test]
		public void Remove_deletes_a_row_that_starts_on_the_day_or_later()
		{
			var rows = new List<ShiftPerson> { Row(1, "a", StationA, Day), Row(2, "a", StationA, Day.AddDays(7)) };

			var edit = StandingRoster.Plan(ShiftId, rows, Day, new[] { RosterChange.Remove("a", null) });

			edit.Deletes.Select(x => x.ShiftPersonId).Should().BeEquivalentTo(new[] { 1, 2 });
			edit.Updates.Should().BeEmpty();
			edit.Removed.Should().ContainSingle(x => x.UserId == "a" && x.GroupId == StationA);
		}

		[Test]
		public void Move_splits_the_member_between_groups_at_the_day()
		{
			var rows = new List<ShiftPerson> { Row(1, "a", StationA) };

			var edit = StandingRoster.Plan(ShiftId, rows, Day, new[] { RosterChange.Move("a", StationA, StationB) });
			var written = Written(edit);

			StandingRoster.On(written, Day.AddDays(-1)).Should().ContainSingle(x => x.GroupId == StationA);
			StandingRoster.On(written, Day).Should().ContainSingle(x => x.GroupId == StationB);
			StandingRoster.On(written, Day.AddYears(1)).Should().ContainSingle(x => x.GroupId == StationB);
			edit.Removed.Should().ContainSingle(x => x.GroupId == StationA);
			edit.Added.Should().ContainSingle(x => x.GroupId == StationB);

			StandingRoster.Plan(ShiftId, written, Day, new[] { RosterChange.Move("a", StationA, StationB) }).IsEmpty.Should().BeTrue();
		}

		[Test]
		public void Add_back_from_the_day_after_an_end_extends_the_row_instead_of_stacking()
		{
			var rows = new List<ShiftPerson> { Row(1, "a", StationA, null, Day.AddDays(-1)) };

			var edit = StandingRoster.Plan(ShiftId, rows, Day, new[] { RosterChange.Add("a", StationA) });

			edit.Inserts.Should().BeEmpty();
			edit.Updates.Should().ContainSingle(x => x.ShiftPersonId == 1 && x.EffectiveTo == null);
		}

		[Test]
		public void Remove_then_add_on_the_same_day_is_no_change()
		{
			var rows = new List<ShiftPerson> { Row(1, "a", StationA) };

			var edit = StandingRoster.Plan(ShiftId, rows, Day, new[] { RosterChange.Remove("a", StationA), RosterChange.Add("a", StationA) });

			edit.IsEmpty.Should().BeTrue();
			edit.Added.Should().BeEmpty();
			edit.Removed.Should().BeEmpty();
		}

		[Test]
		public void Replace_keeps_ended_and_future_rows_and_diffs_the_day()
		{
			var rows = new List<ShiftPerson>
			{
				Row(1, "ended", StationA, null, Day.AddDays(-10)),
				Row(2, "stays", StationA),
				Row(3, "goes", StationB),
				Row(4, "future", StationB, Day.AddDays(14))
			};

			var edit = StandingRoster.PlanReplace(ShiftId, rows, Day,
				new[] { new StandingRosterMember("stays", StationA), new StandingRosterMember("new", StationB) });

			edit.Updates.Should().ContainSingle(x => x.ShiftPersonId == 3 && x.EffectiveTo == Day.AddDays(-1));
			edit.Inserts.Should().ContainSingle(x => x.UserId == "new" && x.EffectiveFrom == Day);
			edit.Deletes.Should().BeEmpty();
			edit.Result.Should().Contain(x => x.ShiftPersonId == 1 && x.EffectiveTo == Day.AddDays(-10), "an ended row is history");
			edit.Result.Should().Contain(x => x.ShiftPersonId == 4 && x.EffectiveFrom == Day.AddDays(14), "a future row is not in effect today");

			StandingRoster.PlanReplace(ShiftId, Written(edit), Day,
				new[] { new StandingRosterMember("stays", StationA), new StandingRosterMember("new", StationB) }).IsEmpty.Should().BeTrue();
		}

		[Test]
		public void Replace_only_removes_in_scope_groups()
		{
			var rows = new List<ShiftPerson> { Row(1, "a", StationA), Row(2, "b", StationB) };

			var edit = StandingRoster.PlanReplace(ShiftId, rows, Day, new StandingRosterMember[0], g => g == StationA);

			edit.Updates.Should().ContainSingle(x => x.ShiftPersonId == 1);
		}

		[Test]
		public void Builder_reads_the_rows_in_effect_on_each_day()
		{
			var shift = MakeShift(new[]
			{
				Row(1, "before", StationA, null, Day.AddDays(-1)),
				Row(2, "after", StationA, Day)
			});

			ShiftRosterBuilder.Build(shift, Day.AddDays(-1), new List<ShiftSignup>(), new List<ShiftSignupTrade>())
				.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "before" });
			ShiftRosterBuilder.Build(shift, Day, new List<ShiftSignup>(), new List<ShiftSignupTrade>())
				.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "after" });
		}

		[Test]
		public void Resolver_splits_an_overnight_shift_by_the_day_it_starts_on()
		{
			// 20:00 for 12 hours: the occurrence dated the day before the split still runs past midnight into the split day, and keeps the
			// roster of the day it is dated.
			var shift = MakeShift(new[] { Row(1, "old", StationA, null, Day.AddDays(-1)), Row(2, "new", StationA, Day) }, 1200, 720);
			var utc = new Department { DepartmentId = 1, TimeZone = "UTC" };

			var eve = RosterResolver.BuildDay(shift, new ShiftDay { ShiftDayId = 1, ShiftId = ShiftId, Day = Day.AddDays(-1) }, new List<ShiftSignup>(),
				null, null, null, utc, null, null);
			var night = RosterResolver.BuildDay(shift, new ShiftDay { ShiftDayId = 2, ShiftId = ShiftId, Day = Day }, new List<ShiftSignup>(),
				null, null, null, utc, null, null);

			eve.Roster.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "old" });
			eve.EndsOnUtc.Should().Be(Day.AddHours(8));
			night.Roster.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "new" });
		}

		[Test]
		public void Resolver_applies_the_split_on_a_clock_change_day()
		{
			// US spring forward 2026-03-08: the local date, not the UTC instant, decides.
			var eastern = new Department { DepartmentId = 1, TimeZone = "Eastern Standard Time" };
			var change = new DateTime(2026, 3, 8);
			var shift = MakeShift(new[] { Row(1, "old", StationA, null, change.AddDays(-1)), Row(2, "new", StationA, change) }, 0, 1440);

			var day = RosterResolver.BuildDay(shift, new ShiftDay { ShiftDayId = 3, ShiftId = ShiftId, Day = change }, new List<ShiftSignup>(),
				null, null, null, eastern, null, null);

			day.Roster.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "new" });
		}

		[Test]
		public void A_waitlist_row_is_never_on_the_roster_and_never_takes_a_standing_member_off()
		{
			var shift = MakeShift(new[] { Row(1, "standing", StationA) });
			var signups = new List<ShiftSignup>
			{
				// Stored the SM2 way (denied) and a malformed one (not denied): neither is on the roster.
				new ShiftSignup { ShiftSignupId = 1, ShiftId = ShiftId, ShiftDay = Day, UserId = "waiting", DepartmentGroupId = StationA, Denied = true,
					Kind = (int)ShiftSignupKinds.Waitlist },
				new ShiftSignup { ShiftSignupId = 2, ShiftId = ShiftId, ShiftDay = Day, UserId = "odd", DepartmentGroupId = StationA, Denied = false,
					Kind = (int)ShiftSignupKinds.Waitlist },
				new ShiftSignup { ShiftSignupId = 3, ShiftId = ShiftId, ShiftDay = Day, UserId = "standing", DepartmentGroupId = StationB, Denied = true,
					Kind = (int)ShiftSignupKinds.Waitlist }
			};

			var roster = ShiftRosterBuilder.Build(shift, Day, signups, new List<ShiftSignupTrade>());

			roster.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "standing" });
		}
	}
}
