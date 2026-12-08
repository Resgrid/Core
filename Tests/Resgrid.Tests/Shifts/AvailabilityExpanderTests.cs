using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Availability;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 availability expander (shifts plan §4.3, R13): weekly rows become UTC windows at the department's wall clock on their days,
	/// across midnight and through both DST changes (New York and London), inside their effective dates; one-off rows pass through and clip;
	/// AvailableFor answers "who can work this window" (Unavailable wins, stand-by with the shortest response preferred, chains merge); the
	/// staffing pass picks each member's latest due occurrence once.
	/// </summary>
	[TestFixture]
	public class AvailabilityExpanderTests
	{
		private static readonly Department Utc = new Department { DepartmentId = 1, TimeZone = "UTC" };
		private static readonly Department NewYork = new Department { DepartmentId = 1, TimeZone = "Eastern Standard Time" };
		private static readonly Department London = new Department { DepartmentId = 1, TimeZone = "GMT Standard Time" };

		private static DateTime U(int year, int month, int day, int hour = 0, int minute = 0) => new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc);

		private static MemberAvailability Weekly(int id, string user, int days, int startMinute, int duration, int kind = (int)MemberAvailabilityKinds.Available,
			int? response = null, int? level = null, DateTime? from = null, DateTime? to = null) => new MemberAvailability
		{
			MemberAvailabilityId = id, DepartmentId = 1, UserId = user, Kind = kind, DaysOfWeek = days, StartMinuteOfDay = startMinute, DurationMinutes = duration,
			ResponseMinutes = response, StaffingLevel = level, EffectiveFrom = from, EffectiveTo = to
		};

		private static MemberAvailability OneOff(int id, string user, DateTime start, DateTime end, int kind = (int)MemberAvailabilityKinds.Available, int? response = null) =>
			new MemberAvailability { MemberAvailabilityId = id, DepartmentId = 1, UserId = user, Kind = kind, DaysOfWeek = 0, StartsOnUtc = start, EndsOnUtc = end, ResponseMinutes = response };

		private static AvailabilityWindow W(int id, string user, int kind, DateTime start, DateTime end, int? response = null, int? level = null) =>
			new AvailabilityWindow { MemberAvailabilityId = id, UserId = user, Kind = kind, StartsOnUtc = start, EndsOnUtc = end, ResponseMinutes = response, StaffingLevel = level };

		private static int Bits(params DayOfWeek[] days) => AvailabilityExpander.DaysOf(days);

		[Test]
		public void Day_bits_put_Sunday_at_bit_zero_and_round_trip()
		{
			AvailabilityExpander.DayBit(DayOfWeek.Sunday).Should().Be(1);
			AvailabilityExpander.DayBit(DayOfWeek.Saturday).Should().Be(64);
			Bits(DayOfWeek.Monday, DayOfWeek.Wednesday).Should().Be(10);
			AvailabilityExpander.DaysIn(10).Should().Equal(DayOfWeek.Monday, DayOfWeek.Wednesday);
			AvailabilityExpander.DaysIn(AvailabilityExpander.AllDays).Should().HaveCount(7);
		}

		[Test]
		public void A_weekly_row_runs_on_its_days_at_the_department_time()
		{
			// 2026-03-01 is a Sunday.
			var row = Weekly(1, "a", Bits(DayOfWeek.Monday, DayOfWeek.Wednesday), 8 * 60, 9 * 60);

			var windows = AvailabilityExpander.Expand(new[] { row }, Utc, U(2026, 3, 1), U(2026, 3, 8));

			windows.Select(w => (w.StartsOnUtc, w.EndsOnUtc)).Should().Equal((U(2026, 3, 2, 8), U(2026, 3, 2, 17)), (U(2026, 3, 4, 8), U(2026, 3, 4, 17)));
			windows.Should().OnlyContain(w => w.IsRecurring && w.UserId == "a" && w.MemberAvailabilityId == 1);
		}

		[Test]
		public void A_window_crossing_midnight_is_found_from_the_next_day()
		{
			// Friday 22:00 for 10 hours: the Saturday morning range finds Friday's occurrence.
			var row = Weekly(1, "a", Bits(DayOfWeek.Friday), 22 * 60, 600);

			var windows = AvailabilityExpander.Expand(new[] { row }, Utc, U(2026, 3, 7, 0), U(2026, 3, 7, 12));

			windows.Should().ContainSingle();
			windows[0].StartsOnUtc.Should().Be(U(2026, 3, 6, 22));
			windows[0].EndsOnUtc.Should().Be(U(2026, 3, 7, 8));
			AvailabilityExpander.Clip(windows, U(2026, 3, 7, 0), U(2026, 3, 7, 12)).Single().StartsOnUtc.Should().Be(U(2026, 3, 7, 0));
		}

		[Test]
		public void New_York_spring_forward_keeps_the_wall_clock()
		{
			// DST starts Sunday 2026-03-08 at 02:00 EST. 08:00 local is 13:00Z on Saturday and 12:00Z on Sunday.
			var day = Weekly(1, "a", Bits(DayOfWeek.Saturday, DayOfWeek.Sunday), 8 * 60, 60);
			var windows = AvailabilityExpander.Expand(new[] { day }, NewYork, U(2026, 3, 7), U(2026, 3, 9));
			windows.Select(w => w.StartsOnUtc).Should().Equal(U(2026, 3, 7, 13), U(2026, 3, 8, 12));

			// Saturday 22:00 EST to Sunday 08:00 EDT: ten wall-clock hours, nine real ones.
			var night = Weekly(2, "a", Bits(DayOfWeek.Saturday), 22 * 60, 600);
			var overnight = AvailabilityExpander.Expand(new[] { night }, NewYork, U(2026, 3, 8), U(2026, 3, 8, 6)).Single();
			overnight.StartsOnUtc.Should().Be(U(2026, 3, 8, 3));
			overnight.EndsOnUtc.Should().Be(U(2026, 3, 8, 12));
			(overnight.EndsOnUtc - overnight.StartsOnUtc).TotalHours.Should().Be(9);
		}

		[Test]
		public void New_York_fall_back_keeps_the_wall_clock()
		{
			// DST ends Sunday 2026-11-01 at 02:00 EDT. Saturday 22:00 EDT (02:00Z) to Sunday 08:00 EST (13:00Z): eleven real hours.
			var night = Weekly(1, "a", Bits(DayOfWeek.Saturday), 22 * 60, 600);
			var overnight = AvailabilityExpander.Expand(new[] { night }, NewYork, U(2026, 11, 1, 4), U(2026, 11, 1, 6)).Single();
			overnight.StartsOnUtc.Should().Be(U(2026, 11, 1, 2));
			overnight.EndsOnUtc.Should().Be(U(2026, 11, 1, 13));

			var day = Weekly(2, "a", Bits(DayOfWeek.Saturday, DayOfWeek.Sunday), 8 * 60, 60);
			AvailabilityExpander.Expand(new[] { day }, NewYork, U(2026, 10, 31), U(2026, 11, 2)).Select(w => w.StartsOnUtc)
				.Should().Equal(U(2026, 10, 31, 12), U(2026, 11, 1, 13));
		}

		[Test]
		public void London_changes_both_ways()
		{
			// BST starts Sunday 2026-03-29 and ends Sunday 2026-10-25.
			var row = Weekly(1, "a", Bits(DayOfWeek.Saturday, DayOfWeek.Sunday), 9 * 60, 60);

			AvailabilityExpander.Expand(new[] { row }, London, U(2026, 3, 28), U(2026, 3, 30)).Select(w => w.StartsOnUtc)
				.Should().Equal(U(2026, 3, 28, 9), U(2026, 3, 29, 8));
			AvailabilityExpander.Expand(new[] { row }, London, U(2026, 10, 24), U(2026, 10, 26)).Select(w => w.StartsOnUtc)
				.Should().Equal(U(2026, 10, 24, 8), U(2026, 10, 25, 9));
		}

		[Test]
		public void Effective_dates_bound_a_weekly_row()
		{
			var row = Weekly(1, "a", AvailabilityExpander.AllDays, 8 * 60, 60, from: new DateTime(2026, 3, 3), to: new DateTime(2026, 3, 5));

			AvailabilityExpander.Expand(new[] { row }, Utc, U(2026, 3, 1), U(2026, 3, 8)).Select(w => w.StartsOnUtc.Day).Should().Equal(3, 4, 5);
		}

		[Test]
		public void One_off_rows_pass_through_and_clip_and_deleted_rows_do_not()
		{
			var row = OneOff(1, "a", U(2026, 3, 2, 10), U(2026, 3, 4, 10));
			var gone = OneOff(2, "a", U(2026, 3, 2, 10), U(2026, 3, 4, 10));
			gone.IsDeleted = true;
			var outside = OneOff(3, "a", U(2026, 3, 10), U(2026, 3, 11));

			var windows = AvailabilityExpander.Expand(new[] { row, gone, outside }, Utc, U(2026, 3, 3), U(2026, 3, 3, 12));
			var rowStart = U(2026, 3, 2, 10);
			windows.Should().ContainSingle(w => w.MemberAvailabilityId == 1 && !w.IsRecurring && w.StartsOnUtc == rowStart);

			var clipped = AvailabilityExpander.Clip(windows, U(2026, 3, 3), U(2026, 3, 3, 12)).Single();
			clipped.StartsOnUtc.Should().Be(U(2026, 3, 3));
			clipped.EndsOnUtc.Should().Be(U(2026, 3, 3, 12));
		}

		[Test]
		public void Available_for_prefers_stand_by_with_the_shortest_response_and_unavailable_wins()
		{
			var from = U(2026, 3, 2, 9);
			var to = U(2026, 3, 2, 10);
			var windows = new List<AvailabilityWindow>
			{
				W(1, "plain", (int)MemberAvailabilityKinds.Available, U(2026, 3, 2, 8), U(2026, 3, 2, 17)),
				W(2, "both", (int)MemberAvailabilityKinds.Available, U(2026, 3, 2, 8), U(2026, 3, 2, 17)),
				W(3, "both", (int)MemberAvailabilityKinds.Standby, U(2026, 3, 2, 8), U(2026, 3, 2, 17), 20),
				W(4, "standby", (int)MemberAvailabilityKinds.Standby, U(2026, 3, 2, 0), U(2026, 3, 3), 30),
				W(5, "standby", (int)MemberAvailabilityKinds.Standby, U(2026, 3, 2, 8), U(2026, 3, 2, 12), 10),
				W(6, "blocked", (int)MemberAvailabilityKinds.Available, U(2026, 3, 2, 8), U(2026, 3, 2, 17)),
				W(7, "blocked", (int)MemberAvailabilityKinds.Unavailable, U(2026, 3, 2, 9, 30), U(2026, 3, 2, 9, 45)),
				W(8, "partly", (int)MemberAvailabilityKinds.Available, U(2026, 3, 2, 9, 30), U(2026, 3, 2, 17))
			};

			var result = AvailabilityExpander.AvailableFor(windows, from, to);

			result.Select(w => w.UserId).Should().Equal("both", "plain", "standby");
			result.Single(w => w.UserId == "both").Kind.Should().Be((int)MemberAvailabilityKinds.Standby);
			result.Single(w => w.UserId == "standby").ResponseMinutes.Should().Be(10);
		}

		[Test]
		public void Available_for_merges_a_chain_of_windows()
		{
			var windows = new List<AvailabilityWindow>
			{
				W(1, "a", (int)MemberAvailabilityKinds.Available, U(2026, 3, 2, 8), U(2026, 3, 2, 12)),
				W(2, "a", (int)MemberAvailabilityKinds.Preferred, U(2026, 3, 2, 12), U(2026, 3, 2, 17)),
				W(3, "b", (int)MemberAvailabilityKinds.Standby, U(2026, 3, 2, 8), U(2026, 3, 2, 12), 5),
				W(4, "b", (int)MemberAvailabilityKinds.Standby, U(2026, 3, 2, 12), U(2026, 3, 2, 17), 15),
				W(5, "gap", (int)MemberAvailabilityKinds.Available, U(2026, 3, 2, 8), U(2026, 3, 2, 11)),
				W(6, "gap", (int)MemberAvailabilityKinds.Available, U(2026, 3, 2, 12), U(2026, 3, 2, 17))
			};

			var result = AvailabilityExpander.AvailableFor(windows, U(2026, 3, 2, 9), U(2026, 3, 2, 15));

			result.Select(w => w.UserId).Should().Equal("a", "b");
			var a = result.Single(w => w.UserId == "a");
			a.Kind.Should().Be((int)MemberAvailabilityKinds.Available);
			AvailabilityExpander.CoversWholly(a, U(2026, 3, 2, 9), U(2026, 3, 2, 15)).Should().BeTrue();
			var b = result.Single(w => w.UserId == "b");
			b.Kind.Should().Be((int)MemberAvailabilityKinds.Standby);
			b.ResponseMinutes.Should().Be(15, "a chain of stand-by windows answers with its slowest response");
		}

		[Test]
		public void Team_days_count_distinct_members_per_kind()
		{
			var windows = AvailabilityExpander.Expand(new[]
			{
				Weekly(1, "a", Bits(DayOfWeek.Monday), 8 * 60, 60),
				Weekly(2, "a", Bits(DayOfWeek.Monday), 18 * 60, 60),
				Weekly(3, "b", Bits(DayOfWeek.Monday, DayOfWeek.Tuesday), 8 * 60, 60, (int)MemberAvailabilityKinds.Standby, 10),
				OneOff(4, "c", U(2026, 3, 3, 1), U(2026, 3, 3, 2), (int)MemberAvailabilityKinds.Unavailable)
			}, Utc, U(2026, 3, 2), U(2026, 3, 4));

			var days = AvailabilityExpander.TeamDays(windows, Utc, new DateTime(2026, 3, 2), new DateTime(2026, 3, 3));

			days.Should().HaveCount(2);
			days[0].Counts[(int)MemberAvailabilityKinds.Available].Should().Be(1);
			days[0].Counts[(int)MemberAvailabilityKinds.Standby].Should().Be(1);
			days[0].Windows.Should().HaveCount(3);
			days[1].Counts[(int)MemberAvailabilityKinds.Unavailable].Should().Be(1);
			days[1].Counts[(int)MemberAvailabilityKinds.Available].Should().Be(0);
		}

		[Test]
		public void Due_staffing_takes_each_members_latest_occurrence_once()
		{
			var now = U(2026, 3, 2, 8);
			var lookAhead = new TimeSpan(0, 5, 30);
			var catchUp = TimeSpan.FromMinutes(120);
			var occurrences = new List<AvailabilityWindow>
			{
				W(1, "a", 0, now.AddMinutes(-90), now.AddHours(2), level: 1),
				W(2, "a", 0, now.AddMinutes(3), now.AddHours(4), level: 2),
				W(3, "b", 0, now.AddMinutes(-30), now.AddHours(4), level: 0),
				W(4, "c", 0, now.AddMinutes(-180), now.AddHours(4), level: 0),
				W(5, "d", 0, now.AddMinutes(10), now.AddHours(4), level: 0),
				W(6, "e", 0, now.AddMinutes(2), now.AddHours(4))
			};

			var due = AvailabilityExpander.DueStaffing(occurrences, now, lookAhead, catchUp, new Dictionary<string, DateTime>());
			due.Select(w => w.MemberAvailabilityId).Should().Equal(3, 2);

			// "b" changed their staffing after the window started: it is not undone. "a" was written by an earlier pass.
			var last = new Dictionary<string, DateTime> { ["a"] = now.AddMinutes(-2), ["b"] = now.AddMinutes(-10) };
			AvailabilityExpander.DueStaffing(occurrences, now, lookAhead, catchUp, last).Should().BeEmpty();
		}
	}

	/// <summary>Shifts SM4 availability rules: window, labor class and segment validation.</summary>
	[TestFixture]
	public class AvailabilityRulesTests
	{
		private static DateTime U(int day, int hour, int minute = 0) => new DateTime(2026, 3, day, hour, minute, 0, DateTimeKind.Utc);

		private static MemberAvailability Weekly(Action<MemberAvailability> change = null)
		{
			var w = new MemberAvailability { DepartmentId = 1, UserId = "a", Kind = 0, DaysOfWeek = 2, StartMinuteOfDay = 480, DurationMinutes = 540 };
			change?.Invoke(w);
			return w;
		}

		[TestCase(-1, AvailabilityErrors.InvalidDays)]
		[TestCase(128, AvailabilityErrors.InvalidDays)]
		[TestCase(1, AvailabilityErrors.None)]
		[TestCase(127, AvailabilityErrors.None)]
		public void Day_bits_are_1_to_127_for_a_weekly_window(int days, AvailabilityErrors expected) =>
			AvailabilityRules.Validate(Weekly(w => w.DaysOfWeek = days), _ => true).Should().Be(expected);

		[Test]
		public void Weekly_windows_need_a_start_a_length_and_ordered_dates()
		{
			AvailabilityRules.Validate(Weekly(w => w.StartMinuteOfDay = 1440), _ => true).Should().Be(AvailabilityErrors.InvalidStartMinute);
			AvailabilityRules.Validate(Weekly(w => w.StartMinuteOfDay = null), _ => true).Should().Be(AvailabilityErrors.InvalidStartMinute);
			AvailabilityRules.Validate(Weekly(w => w.DurationMinutes = 14), _ => true).Should().Be(AvailabilityErrors.InvalidDuration);
			AvailabilityRules.Validate(Weekly(w => w.DurationMinutes = MemberAvailability.MaxDurationMinutes + 1), _ => true).Should().Be(AvailabilityErrors.InvalidDuration);
			AvailabilityRules.Validate(Weekly(w => w.DurationMinutes = MemberAvailability.MaxDurationMinutes), _ => true).Should().Be(AvailabilityErrors.None);
			AvailabilityRules.Validate(Weekly(w => { w.EffectiveFrom = new DateTime(2026, 3, 5); w.EffectiveTo = new DateTime(2026, 3, 4); }), _ => true)
				.Should().Be(AvailabilityErrors.InvalidEffectiveDates);
			AvailabilityRules.Validate(Weekly(w => w.Kind = 4), _ => true).Should().Be(AvailabilityErrors.InvalidKind);
		}

		[Test]
		public void One_off_windows_end_after_they_start_and_last_at_most_14_days()
		{
			MemberAvailability OneOff(DateTime? start, DateTime? end) => new MemberAvailability { Kind = 0, DaysOfWeek = 0, StartsOnUtc = start, EndsOnUtc = end };

			AvailabilityRules.Validate(OneOff(U(2, 8), U(2, 8)), _ => true).Should().Be(AvailabilityErrors.InvalidWindow);
			AvailabilityRules.Validate(OneOff(U(2, 8), null), _ => true).Should().Be(AvailabilityErrors.InvalidWindow);
			AvailabilityRules.Validate(OneOff(U(2, 8), U(2, 8).AddDays(14).AddMinutes(1)), _ => true).Should().Be(AvailabilityErrors.InvalidDuration);
			AvailabilityRules.Validate(OneOff(U(2, 8), U(2, 8).AddDays(14)), _ => true).Should().Be(AvailabilityErrors.None);
		}

		[Test]
		public void Response_minutes_are_for_stand_by_only_and_staffing_levels_must_be_the_departments()
		{
			AvailabilityRules.Validate(Weekly(w => w.ResponseMinutes = 10), _ => true).Should().Be(AvailabilityErrors.ResponseNotStandby);
			AvailabilityRules.Validate(Weekly(w => { w.Kind = 3; w.ResponseMinutes = 1441; }), _ => true).Should().Be(AvailabilityErrors.InvalidResponseMinutes);
			AvailabilityRules.Validate(Weekly(w => { w.Kind = 3; w.ResponseMinutes = 0; }), _ => true).Should().Be(AvailabilityErrors.None);
			AvailabilityRules.Validate(Weekly(w => w.StaffingLevel = 9), l => l < 5).Should().Be(AvailabilityErrors.InvalidStaffingLevel);
			AvailabilityRules.Validate(Weekly(w => w.StaffingLevel = 2), l => l < 5).Should().Be(AvailabilityErrors.None);
		}

		[Test]
		public void Normalize_clears_the_other_shapes_fields()
		{
			var weekly = Weekly(w => { w.StartsOnUtc = U(2, 8); w.EndsOnUtc = U(2, 9); });
			AvailabilityRules.Normalize(weekly);
			weekly.StartsOnUtc.Should().BeNull();
			weekly.EndsOnUtc.Should().BeNull();

			var oneOff = new MemberAvailability { DaysOfWeek = 0, StartMinuteOfDay = 5, DurationMinutes = 60, EffectiveFrom = new DateTime(2026, 3, 1), StartsOnUtc = U(2, 8), EndsOnUtc = U(2, 9) };
			AvailabilityRules.Normalize(oneOff);
			oneOff.StartMinuteOfDay.Should().BeNull();
			oneOff.DurationMinutes.Should().BeNull();
			oneOff.EffectiveFrom.Should().BeNull();
			oneOff.StartsOnUtc.Value.Kind.Should().Be(DateTimeKind.Utc);
		}

		[Test]
		public void Labor_classes_need_a_known_kind_a_custom_name_when_custom_and_ordered_dates()
		{
			AvailabilityRules.ValidateLaborClass(new MemberLaborClass { ClassKind = 0 }).Should().Be(AvailabilityErrors.None);
			AvailabilityRules.ValidateLaborClass(new MemberLaborClass { ClassKind = 50 }).Should().Be(AvailabilityErrors.InvalidLaborClass);
			AvailabilityRules.ValidateLaborClass(new MemberLaborClass { ClassKind = (int)MemberLaborClassKinds.Custom, CustomName = " " }).Should().Be(AvailabilityErrors.InvalidCustomName);
			AvailabilityRules.ValidateLaborClass(new MemberLaborClass { ClassKind = (int)MemberLaborClassKinds.Custom, CustomName = new string('x', 51) }).Should().Be(AvailabilityErrors.InvalidCustomName);
			AvailabilityRules.ValidateLaborClass(new MemberLaborClass { ClassKind = (int)MemberLaborClassKinds.Custom, CustomName = "Reserve" }).Should().Be(AvailabilityErrors.None);
			AvailabilityRules.ValidateLaborClass(new MemberLaborClass { ClassKind = 1, EffectiveFrom = new DateTime(2026, 3, 5), EffectiveTo = new DateTime(2026, 3, 4) })
				.Should().Be(AvailabilityErrors.InvalidLaborClass);

			var seasonal = new MemberLaborClass { ClassKind = 1, EffectiveFrom = new DateTime(2026, 6, 1), EffectiveTo = new DateTime(2026, 8, 31) };
			AvailabilityRules.LaborClassAppliesOn(seasonal, new DateTime(2026, 5, 31)).Should().BeFalse();
			AvailabilityRules.LaborClassAppliesOn(seasonal, new DateTime(2026, 8, 31)).Should().BeTrue();
		}

		[Test]
		public void Segments_are_checked_against_the_day()
		{
			var dayStart = U(2, 7);
			var dayEnd = U(3, 7);
			AvailabilityRules.ValidateSegment((int)ShiftSegmentAdjustmentKinds.Partial, U(2, 7), U(2, 19), dayStart, dayEnd).Should().Be(AvailabilityErrors.None);
			AvailabilityRules.ValidateSegment((int)ShiftSegmentAdjustmentKinds.Partial, U(2, 6), U(2, 19), dayStart, dayEnd).Should().Be(AvailabilityErrors.InvalidSegmentWindow);
			AvailabilityRules.ValidateSegment((int)ShiftSegmentAdjustmentKinds.Partial, dayStart, dayEnd, dayStart, dayEnd).Should().Be(AvailabilityErrors.InvalidSegmentWindow);
			AvailabilityRules.ValidateSegment((int)ShiftSegmentAdjustmentKinds.Holdover, dayEnd, U(3, 9), dayStart, dayEnd).Should().Be(AvailabilityErrors.None);
			AvailabilityRules.ValidateSegment((int)ShiftSegmentAdjustmentKinds.Holdover, U(3, 8), U(3, 9), dayStart, dayEnd).Should().Be(AvailabilityErrors.InvalidSegmentWindow);
			AvailabilityRules.ValidateSegment((int)ShiftSegmentAdjustmentKinds.Holdover, dayEnd, dayEnd.AddMinutes(ShiftSegmentAdjustment.MaxExtensionMinutes + 1), dayStart, dayEnd)
				.Should().Be(AvailabilityErrors.SegmentTooLong);
			AvailabilityRules.ValidateSegment((int)ShiftSegmentAdjustmentKinds.EarlyRelief, U(2, 5), dayStart, dayStart, dayEnd).Should().Be(AvailabilityErrors.None);
			AvailabilityRules.ValidateSegment((int)ShiftSegmentAdjustmentKinds.EarlyRelief, U(2, 5), U(2, 6), dayStart, dayEnd).Should().Be(AvailabilityErrors.InvalidSegmentWindow);
			AvailabilityRules.ValidateSegment(7, U(2, 5), U(2, 6), dayStart, dayEnd).Should().Be(AvailabilityErrors.InvalidSegmentKind);

			var holdover = new ShiftSegmentAdjustment { Kind = (int)ShiftSegmentAdjustmentKinds.Holdover, EndsOnUtc = U(3, 9) };
			AvailabilityRules.AnchorSegment(holdover, dayStart, dayEnd);
			holdover.StartsOnUtc.Should().Be(dayEnd);
			var relief = new ShiftSegmentAdjustment { Kind = (int)ShiftSegmentAdjustmentKinds.EarlyRelief, StartsOnUtc = U(2, 5) };
			AvailabilityRules.AnchorSegment(relief, dayStart, dayEnd);
			relief.EndsOnUtc.Should().Be(dayStart);
		}
	}
}
