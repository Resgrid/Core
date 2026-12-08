using System;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM1 backfill decisions (ShiftDayInstantBackfill, used by the console BackfillShiftDayInstantsCommand): days without instants are
	/// stamped, a stamped day is left alone (idempotent), RecomputeFuture re-stamps only days that have not started and whose window moved, and
	/// a started day never moves (SF-18).
	/// </summary>
	[TestFixture]
	public class ShiftDayInstantBackfillTests
	{
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);

		private static Shift Shift() => new Shift { ShiftId = 1, StartMinuteOfDay = 7 * 60, DurationMinutes = 24 * 60, StartTime = "07:00", EndTime = "07:00" };

		private static Department Eastern() => new Department { DepartmentId = 1, TimeZone = "Eastern Standard Time" };

		private static Department Pacific() => new Department { DepartmentId = 1, TimeZone = "Pacific Standard Time" };

		[Test]
		public void A_day_without_instants_is_stamped_and_then_left_alone()
		{
			var day = new ShiftDay { ShiftDayId = 5, Day = new DateTime(2026, 12, 20) };

			ShiftDayInstantBackfill.Plan(day, Shift(), Eastern(), Now, false).Should().Be(ShiftDayBackfillActions.Stamp);

			ShiftDayInstantBackfill.Apply(day, Shift(), Eastern());
			day.StartsOnUtc.Should().Be(new DateTime(2026, 12, 20, 12, 0, 0));
			day.EndsOnUtc.Should().Be(new DateTime(2026, 12, 21, 12, 0, 0));

			ShiftDayInstantBackfill.Plan(day, Shift(), Eastern(), Now, false).Should().Be(ShiftDayBackfillActions.None, "idempotent");
			ShiftDayInstantBackfill.Plan(day, Shift(), Eastern(), Now, true).Should().Be(ShiftDayBackfillActions.None, "the window has not moved");
		}

		[Test]
		public void A_half_or_inverted_pair_is_stamped()
		{
			ShiftDayInstantBackfill.Plan(new ShiftDay { Day = new DateTime(2026, 12, 20), StartsOnUtc = new DateTime(2026, 12, 20, 12, 0, 0) }, Shift(), Eastern(), Now, false)
				.Should().Be(ShiftDayBackfillActions.Stamp);
			ShiftDayInstantBackfill.Plan(new ShiftDay
				{
					Day = new DateTime(2026, 12, 20), StartsOnUtc = new DateTime(2026, 12, 20, 12, 0, 0), EndsOnUtc = new DateTime(2026, 12, 20, 12, 0, 0)
				}, Shift(), Eastern(), Now, false)
				.Should().Be(ShiftDayBackfillActions.Stamp, "an empty window reads as no instants");
		}

		[Test]
		public void Recompute_future_restamps_an_upcoming_day_after_a_zone_change_and_never_a_started_day()
		{
			var upcoming = new ShiftDay { Day = new DateTime(2026, 12, 20) };
			var started = new ShiftDay { Day = new DateTime(2026, 12, 1) };
			ShiftDayInstantBackfill.Apply(upcoming, Shift(), Eastern());
			ShiftDayInstantBackfill.Apply(started, Shift(), Eastern());

			ShiftDayInstantBackfill.Plan(upcoming, Shift(), Pacific(), Now, false).Should().Be(ShiftDayBackfillActions.None, "only with RecomputeFuture");
			ShiftDayInstantBackfill.Plan(upcoming, Shift(), Pacific(), Now, true).Should().Be(ShiftDayBackfillActions.Restamp);
			ShiftDayInstantBackfill.Plan(started, Shift(), Pacific(), Now, true).Should().Be(ShiftDayBackfillActions.None, "SF-18: frozen past");

			ShiftDayInstantBackfill.Apply(upcoming, Shift(), Pacific());
			upcoming.StartsOnUtc.Should().Be(new DateTime(2026, 12, 20, 15, 0, 0));
			ShiftDayInstantBackfill.Plan(upcoming, Shift(), Pacific(), Now, true).Should().Be(ShiftDayBackfillActions.None);
		}

		[Test]
		public void Missing_inputs_plan_nothing_and_apply_nothing()
		{
			ShiftDayInstantBackfill.Plan(null, Shift(), Eastern(), Now, true).Should().Be(ShiftDayBackfillActions.None);
			ShiftDayInstantBackfill.Plan(new ShiftDay(), null, Eastern(), Now, true).Should().Be(ShiftDayBackfillActions.None);
			ShiftDayInstantBackfill.Plan(new ShiftDay(), Shift(), null, Now, true).Should().Be(ShiftDayBackfillActions.None);

			var day = new ShiftDay { Day = new DateTime(2026, 12, 20) };
			ShiftDayInstantBackfill.Apply(day, Shift(), null);
			day.StartsOnUtc.Should().BeNull();
		}
	}
}
