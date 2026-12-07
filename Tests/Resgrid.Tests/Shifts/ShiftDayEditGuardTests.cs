using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// The SF-03 guard (shifts plan D44): Edit Shift Days never removes a day that has started or been processed, and a save that would
	/// remove every upcoming day (an empty or still-loading picker) needs confirming.
	/// </summary>
	[TestFixture]
	public class ShiftDayEditGuardTests
	{
		private static readonly Shift Day07To19 = new Shift { ShiftId = 1, StartTime = "07:00", EndTime = "19:00" };
		private static readonly Shift Night19To07 = new Shift { ShiftId = 2, StartTime = "19:00", EndTime = "07:00" };

		// Monday 2026-12-07 10:00 department-local.
		private static readonly DateTime LocalNow = new DateTime(2026, 12, 7, 10, 0, 0);

		private static ShiftDay Day(int dayOfMonth, bool processed = false, int shiftId = 1) =>
			new ShiftDay { ShiftDayId = dayOfMonth, ShiftId = shiftId, Day = new DateTime(2026, 12, dayOfMonth), Processed = processed };

		[Test]
		public void Started_and_processed_days_the_picker_left_out_are_kept()
		{
			var existing = new[] { Day(5), Day(7), Day(8), Day(9, processed: true) };
			var posted = new[] { Day(8), Day(10) };

			var plan = ShiftDayEditGuard.Plan(Day07To19, existing, posted, LocalNow, false);

			plan.NeedsConfirmation.Should().BeFalse();
			plan.KeptCount.Should().Be(3);
			plan.Days.Select(x => x.Day.Day).Should().BeEquivalentTo(new[] { 8, 10, 5, 7, 9 });
		}

		[Test]
		public void A_kept_day_the_picker_also_posted_is_not_added_twice()
		{
			var plan = ShiftDayEditGuard.Plan(Day07To19, new[] { Day(7), Day(8) }, new[] { Day(7), Day(8) }, LocalNow, false);

			plan.KeptCount.Should().Be(0);
			plan.Days.Select(x => x.Day.Day).Should().Equal(7, 8);
		}

		[Test]
		public void Removing_every_upcoming_day_needs_confirming()
		{
			var existing = new[] { Day(5), Day(8), Day(9) };

			var unconfirmed = ShiftDayEditGuard.Plan(Day07To19, existing, Array.Empty<ShiftDay>(), LocalNow, false);
			unconfirmed.NeedsConfirmation.Should().BeTrue();

			var confirmed = ShiftDayEditGuard.Plan(Day07To19, existing, Array.Empty<ShiftDay>(), LocalNow, true);
			confirmed.NeedsConfirmation.Should().BeFalse();
			confirmed.Days.Select(x => x.Day.Day).Should().Equal(5);
			confirmed.KeptCount.Should().Be(1);
		}

		[Test]
		public void An_empty_post_with_only_past_days_needs_no_confirmation()
		{
			var plan = ShiftDayEditGuard.Plan(Day07To19, new[] { Day(3), Day(5) }, null, LocalNow, false);

			plan.NeedsConfirmation.Should().BeFalse();
			plan.Days.Should().HaveCount(2);
		}

		[Test]
		public void Started_days_still_picked_do_not_keep_an_upcoming_day()
		{
			// Monday's day started while the page was open and is still picked; the only upcoming day (the 8th) was taken out.
			var existing = new[] { Day(7), Day(8) };

			var unconfirmed = ShiftDayEditGuard.Plan(Day07To19, existing, new[] { Day(7) }, LocalNow, false);
			unconfirmed.NeedsConfirmation.Should().BeTrue();

			ShiftDayEditGuard.Plan(Day07To19, existing, new[] { Day(7) }, LocalNow, true).NeedsConfirmation.Should().BeFalse();
			ShiftDayEditGuard.Plan(Day07To19, existing, new[] { Day(7), Day(10) }, LocalNow, false).NeedsConfirmation.Should().BeFalse("a new upcoming day stays");
		}

		[Test]
		public void An_upcoming_day_the_page_never_showed_is_never_removed()
		{
			// The page loaded the 8th; someone else added the 9th since. Removing every day the page showed, confirmed, must not take the 9th.
			var existing = new[] { Day(8), Day(9) };
			var loaded = new[] { new DateTime(2026, 12, 8) };

			ShiftDayEditGuard.Plan(Day07To19, existing, Array.Empty<ShiftDay>(), LocalNow, true, loaded).ChangedSinceLoaded.Should().BeTrue();
			ShiftDayEditGuard.Plan(Day07To19, existing, new[] { Day(9) }, LocalNow, false, loaded).ChangedSinceLoaded.Should().BeFalse("the 9th is kept");
			ShiftDayEditGuard.Plan(Day07To19, existing, Array.Empty<ShiftDay>(), LocalNow, true, new[] { new DateTime(2026, 12, 8), new DateTime(2026, 12, 9) })
				.ChangedSinceLoaded.Should().BeFalse("the page showed both");
			ShiftDayEditGuard.Plan(Day07To19, existing, Array.Empty<ShiftDay>(), LocalNow, true).ChangedSinceLoaded.Should().BeFalse("no snapshot, no check");
		}

		[Test]
		public void A_night_shift_from_the_evening_before_has_started()
		{
			var earlyMorning = new DateTime(2026, 12, 7, 6, 0, 0);

			ShiftDayEditGuard.HasStarted(Night19To07, Day(6, shiftId: 2), earlyMorning).Should().BeTrue();
			ShiftDayEditGuard.HasStarted(Night19To07, Day(7, shiftId: 2), earlyMorning).Should().BeFalse();
			ShiftDayEditGuard.HasStarted(Day07To19, Day(7), earlyMorning).Should().BeFalse();
			ShiftDayEditGuard.HasStarted(Day07To19, Day(7), new DateTime(2026, 12, 7, 7, 0, 0)).Should().BeTrue();
		}
	}
}
