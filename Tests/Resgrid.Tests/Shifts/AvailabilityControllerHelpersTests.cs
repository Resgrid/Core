using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Availability;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.ShiftAvailability;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Availability;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 availability pages and v4 routes: the form text to window conversion (department-local times, an end at or before the
	/// start meaning the next day, unreadable text refused), the round trip back to the form, roster slots, segments, and the v4 codes.
	/// </summary>
	[TestFixture]
	public class AvailabilityControllerHelpersTests
	{
		private static readonly Department NewYork = new Department { DepartmentId = 7, TimeZone = "Eastern Standard Time" };

		[TestCase("08:00", 480)]
		[TestCase("23:59", 1439)]
		[TestCase("", null)]
		[TestCase("24:00", -1)]
		[TestCase("8am", -1)]
		public void Times_are_read_as_minutes(string text, int? expected) => ShiftAvailabilityController.ParseMinute(text).Should().Be(expected);

		[TestCase(480, 1020, 540)]
		[TestCase(1080, 360, 720)]
		[TestCase(480, 480, 1440)]
		public void An_end_at_or_before_the_start_is_the_next_day(int start, int end, int expected) =>
			ShiftAvailabilityController.DurationBetween(start, end).Should().Be(expected);

		[Test]
		public void A_weekly_form_becomes_a_window_and_back()
		{
			var input = new AvailabilityInput
			{
				Id = 4, Kind = (int)MemberAvailabilityKinds.Standby, Days = new List<int> { 1, 3, 9 }, StartTime = "18:00", EndTime = "06:00",
				EffectiveFrom = "2026-12-01", ResponseMinutes = 12, StaffingLevel = 1
			};

			var (window, error) = ShiftAvailabilityController.BuildWindow(input, 7, "member", NewYork);

			error.Should().Be(AvailabilityErrors.None);
			window.MemberAvailabilityId.Should().Be(4);
			window.DaysOfWeek.Should().Be(AvailabilityExpander.DaysOf(new[] { DayOfWeek.Monday, DayOfWeek.Wednesday }));
			window.StartMinuteOfDay.Should().Be(1080);
			window.DurationMinutes.Should().Be(720);
			window.EffectiveFrom.Should().Be(new DateTime(2026, 12, 1));
			window.ResponseMinutes.Should().Be(12);
			AvailabilityRules.Validate(window, _ => true).Should().Be(AvailabilityErrors.None);

			var back = ShiftAvailabilityController.InputFor(window, NewYork);
			back.Days.Should().Equal(1, 3);
			back.StartTime.Should().Be("18:00");
			back.EndTime.Should().Be("06:00");
			back.EffectiveFrom.Should().Be("2026-12-01");
			back.OneOff.Should().BeFalse();
			back.ExtraDays.Should().Be(0);
		}

		[TestCase(480, 2160, "08:00", "20:00", 1)]
		[TestCase(480, 10080, "08:00", "08:00", 6)]
		[TestCase(1140, 720, "19:00", "07:00", 0)]
		[TestCase(480, 1440, "08:00", "08:00", 0)]
		[TestCase(0, 20160, "00:00", "00:00", 13)]
		public void A_window_longer_than_a_day_keeps_its_length_through_the_form(int start, int duration, string startTime, string endTime, int extraDays)
		{
			var row = new MemberAvailability
			{
				MemberAvailabilityId = 5, Kind = 0, DaysOfWeek = AvailabilityExpander.DaysOf(new[] { DayOfWeek.Friday }), StartMinuteOfDay = start, DurationMinutes = duration
			};

			var input = ShiftAvailabilityController.InputFor(row, NewYork);
			(input.StartTime, input.EndTime, input.ExtraDays).Should().Be((startTime, endTime, extraDays));

			// Saved again without touching the times: the same length, not the times' at most one day.
			var (window, error) = ShiftAvailabilityController.BuildWindow(input, 7, "member", NewYork);
			error.Should().Be(AvailabilityErrors.None);
			window.DurationMinutes.Should().Be(duration);
			AvailabilityRules.Validate(window, _ => true).Should().Be(AvailabilityErrors.None);
		}

		[Test]
		public void Unreadable_form_text_is_refused()
		{
			ShiftAvailabilityController.BuildWindow(new AvailabilityInput { Days = new List<int>() , StartTime = "08:00", EndTime = "09:00" }, 7, "m", NewYork)
				.Error.Should().Be(AvailabilityErrors.InvalidDays);
			ShiftAvailabilityController.BuildWindow(new AvailabilityInput { Days = new List<int> { 1 }, StartTime = "08:00", EndTime = "09:00", EffectiveTo = "12/31/2026" }, 7, "m", NewYork)
				.Error.Should().Be(AvailabilityErrors.InvalidEffectiveDates);
			var (window, _) = ShiftAvailabilityController.BuildWindow(new AvailabilityInput { Days = new List<int> { 1 }, StartTime = "soon", EndTime = "09:00" }, 7, "m", NewYork);
			AvailabilityRules.Validate(window, _ => true).Should().Be(AvailabilityErrors.InvalidStartMinute);
			var (available, __) = ShiftAvailabilityController.BuildWindow(new AvailabilityInput { Kind = 0, Days = new List<int> { 1 }, StartTime = "08:00", EndTime = "09:00", ResponseMinutes = 5 }, 7, "m", NewYork);
			available.ResponseMinutes.Should().BeNull("only stand-by keeps a response time");
		}

		[Test]
		public void A_dated_form_is_converted_in_the_departments_zone()
		{
			var (window, error) = ShiftAvailabilityController.BuildWindow(new AvailabilityInput
			{
				OneOff = true, Kind = (int)MemberAvailabilityKinds.Unavailable, StartsOn = "2026-07-04T08:00", EndsOn = "2026-07-04T20:00", Days = new List<int> { 1 }
			}, 7, "member", NewYork);

			error.Should().Be(AvailabilityErrors.None);
			window.DaysOfWeek.Should().Be(0);
			window.StartsOnUtc.Should().Be(new DateTime(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc));
			window.EndsOnUtc.Should().Be(new DateTime(2026, 7, 5, 0, 0, 0, DateTimeKind.Utc));
			ShiftAvailabilityController.InputFor(window, NewYork).StartsOn.Should().Be("2026-07-04T08:00");
		}

		[Test]
		public void Days_are_described_in_the_cultures_week_order()
		{
			var bits = AvailabilityExpander.DaysOf(new[] { DayOfWeek.Sunday, DayOfWeek.Monday });
			ShiftAvailabilityController.DescribeDays(bits, CultureInfo.GetCultureInfo("en-US")).Should().Be("Sun, Mon");
			ShiftAvailabilityController.DescribeDays(bits, CultureInfo.GetCultureInfo("en-GB")).Should().Be("Mon, Sun");
		}

		[Test]
		public void Slots_and_segments_round_trip()
		{
			ShiftAvailabilityController.SlotValue("u1", 5).Should().Be("u1|5");
			ShiftAvailabilityController.SlotValue("u1", null).Should().Be("u1|");
			ShiftAvailabilityController.TrySlot("u1|5", out var user, out var group).Should().BeTrue();
			(user, group).Should().Be(("u1", (int?)5));
			ShiftAvailabilityController.TrySlot("u1|", out _, out var none).Should().BeTrue();
			none.Should().BeNull();
			ShiftAvailabilityController.TrySlot("|5", out _, out _).Should().BeFalse();
			ShiftAvailabilityController.TrySlot("u1|x", out _, out _).Should().BeFalse();

			var adjustment = ShiftAvailabilityController.BuildSegment(new SegmentInput
			{
				ShiftDayId = 400, Slot = "u1|5", Kind = (int)ShiftSegmentAdjustmentKinds.Holdover, EndsOn = "2026-07-05T09:00"
			}, 7, NewYork);
			adjustment.UserId.Should().Be("u1");
			adjustment.DepartmentGroupId.Should().Be(5);
			adjustment.EndsOnUtc.Should().Be(new DateTime(2026, 7, 5, 13, 0, 0, DateTimeKind.Utc));

			// An unreadable slot names nobody (refused as not on the day), never the member with the group dropped.
			var unreadable = ShiftAvailabilityController.BuildSegment(new SegmentInput { ShiftDayId = 400, Slot = "u1|x", Kind = (int)ShiftSegmentAdjustmentKinds.Partial }, 7, NewYork);
			unreadable.UserId.Should().BeNull();
			unreadable.DepartmentGroupId.Should().BeNull();
			ShiftAvailabilityController.BuildSegment(new SegmentInput { ShiftDayId = 400, Slot = "u1|", Kind = (int)ShiftSegmentAdjustmentKinds.Partial }, 7, NewYork)
				.UserId.Should().Be("u1", "a slot with no group is readable");
		}

		[Test]
		public void The_v4_window_and_codes()
		{
			AvailabilityController.Code(AvailabilityErrors.InvalidStartMinute).Should().Be("invalid_start_minute");
			AvailabilityController.Code(AvailabilityErrors.NotAMember).Should().Be("not_a_member");

			var (weekly, error) = AvailabilityController.ToWindow(new AvailabilityWindowData
			{
				Kind = 0, DaysOfWeek = 2, StartMinuteOfDay = 480, DurationMinutes = 60, EffectiveTo = "2026-12-31", StartsOnUtc = DateTime.UtcNow
			}, 7, "m");
			error.Should().Be(AvailabilityErrors.None);
			weekly.EffectiveTo.Should().Be(new DateTime(2026, 12, 31));
			weekly.UserId.Should().Be("m");
			AvailabilityController.ToWindow(new AvailabilityWindowData { DaysOfWeek = 2, EffectiveFrom = "tomorrow" }, 7, "m").Error.Should().Be(AvailabilityErrors.InvalidEffectiveDates);

			var data = AvailabilityController.WindowData(new MemberAvailability
			{
				MemberAvailabilityId = 9, Kind = 0, DaysOfWeek = 0, StartsOnUtc = new DateTime(2026, 7, 4, 12, 0, 0), EndsOnUtc = new DateTime(2026, 7, 4, 13, 0, 0),
				StartMinuteOfDay = 5, ResponseMinutes = 10, Source = (int)MemberAvailabilitySources.Converted, ScheduledTaskId = 3
			});
			data.StartMinuteOfDay.Should().BeNull();
			data.ResponseMinutes.Should().BeNull("only stand-by carries a response time");
			data.StartsOnUtc.Value.Kind.Should().Be(DateTimeKind.Utc);
			data.ScheduledTaskId.Should().Be(3);

			AvailabilityController.TryRange(null, null, new DateTime(2026, 3, 2), out var from, out var to).Should().BeTrue();
			(from, to).Should().Be((new DateTime(2026, 3, 2), new DateTime(2026, 3, 15)));
			AvailabilityController.TryRange("2026-03-10", null, new DateTime(2026, 3, 2), out from, out to).Should().BeTrue();
			to.Should().Be(new DateTime(2026, 3, 23));
			AvailabilityController.TryRange("03/10/2026", null, new DateTime(2026, 3, 2), out _, out _).Should().BeFalse();
			// A late from cannot overflow the default end; the service refuses a range ending on the last representable day.
			AvailabilityController.TryRange("9999-12-25", null, new DateTime(2026, 3, 2), out from, out to).Should().BeTrue();
			(from, to).Should().Be((new DateTime(9999, 12, 25), DateTime.MaxValue.Date));
			AvailabilityController.TryRange("9999-12-31", "9999-12-31", new DateTime(2026, 3, 2), out from, out to).Should().BeTrue();
			to.Should().Be(DateTime.MaxValue.Date);
			AvailabilityController.TryRange("2026-03-10", "bad", new DateTime(2026, 3, 2), out _, out _).Should().BeFalse();

			var segment = AvailabilityController.ToAdjustment(new SegmentAdjustmentData { ShiftDayId = 4, UserId = " u1 ", DepartmentGroupId = 0, Kind = 2, StartsOnUtc = new DateTime(2026, 3, 2, 5, 0, 0) }, 7);
			segment.UserId.Should().Be("u1");
			segment.DepartmentGroupId.Should().BeNull();
			segment.StartsOnUtc.Kind.Should().Be(DateTimeKind.Utc);
		}
	}
}
