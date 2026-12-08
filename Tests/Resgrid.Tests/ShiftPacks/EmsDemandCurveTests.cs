using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Reporting;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;
using MvcPacks = Resgrid.Web.Areas.User.Controllers.ShiftPacksController;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 EMS demand pack: the hour-of-week curve (call starts averaged per week, with the busiest week), unit-hours committed split across
	/// the hours they span, unit hour utilization against the plan and the high-water mark, the suggested units, a unit's commitment from its
	/// call unit times, the type filters, and the MVC grid and CSV.
	/// </summary>
	[TestFixture]
	public class EmsDemandCurveTests
	{
		// Sunday 29 November 2026, 00:00 department local: hour of week 0.
		private static readonly DateTime From = new DateTime(2026, 11, 29);
		private static readonly DateTime To = From.AddDays(14);

		private static EmsDemandSettings Plan(int units, decimal highWater = 0.40m) => new EmsDemandSettings
		{
			Weeks = 2, UhuHighWater = highWater, PlannedUnits = Enumerable.Repeat(units, ShiftPackMath.HoursPerWeek).ToList()
		};

		private static DemandCurve Fixture(EmsDemandSettings settings)
		{
			var calls = new[]
			{
				From.AddHours(1), // week 0, Sunday 01:00
				From.AddDays(7).AddHours(1), // week 1, Sunday 01:00
				From.AddDays(7).AddHours(1).AddMinutes(10), // week 1, Sunday 01:10
				From.AddMinutes(-5), // before the window
				To // the window's end is exclusive
			};
			var commitments = new[]
			{
				// 01:30 to 03:00 on the first Sunday: 0.5 h in hour 1, 1 h in hour 2.
				new UnitCommitment { UnitId = 1, StartLocal = From.AddHours(1.5), EndLocal = From.AddHours(3) }
			};
			return DemandCurveCalculator.Build(settings, From, To, calls, commitments);
		}

		[Test]
		public void Calls_are_averaged_per_week_with_the_busiest_week()
		{
			var curve = Fixture(Plan(1));

			curve.Weeks.Should().Be(2);
			curve.Calls.Should().Be(3);
			curve.Hours.Should().HaveCount(168);
			curve.Hours[1].AverageCalls.Should().Be(1.5);
			curve.Hours[1].PeakCalls.Should().Be(2);
			curve.Hours[0].AverageCalls.Should().Be(0);
			curve.Hours.Sum(h => h.AverageCalls).Should().Be(1.5);
		}

		[Test]
		public void Committed_unit_hours_are_split_across_hours_and_averaged()
		{
			var curve = Fixture(Plan(1));

			curve.Hours[1].CommittedUnitHours.Should().Be(0.25);
			curve.Hours[2].CommittedUnitHours.Should().Be(0.5);
			curve.Hours[3].CommittedUnitHours.Should().Be(0);
			curve.TotalCommittedUnitHours.Should().Be(0.75);
		}

		[Test]
		public void Utilization_is_committed_over_planned_against_the_high_water_mark()
		{
			var curve = Fixture(Plan(1));

			curve.Hours[2].Uhu.Should().Be(0.5);
			curve.Hours[2].OverHighWater.Should().BeTrue();
			curve.Hours[2].SuggestedUnits.Should().Be(2);
			curve.Hours[1].Uhu.Should().Be(0.25);
			curve.Hours[1].OverHighWater.Should().BeFalse();
			curve.Hours[1].SuggestedUnits.Should().Be(1);
			curve.TotalPlannedUnitHours.Should().Be(168);
			curve.OverallUhu.Should().Be(0.004);
		}

		[Test]
		public void No_plan_means_no_utilization()
		{
			var curve = Fixture(new EmsDemandSettings { Weeks = 2 });

			curve.TotalPlannedUnitHours.Should().BeNull();
			curve.OverallUhu.Should().BeNull();
			curve.Hours.Should().OnlyContain(h => h.Uhu == null && !h.OverHighWater && h.PlannedUnits == null);
		}

		[Test]
		public void A_zero_unit_hour_has_no_utilization()
		{
			var settings = Plan(1);
			settings.PlannedUnits[2] = 0;
			Fixture(settings).Hours[2].Uhu.Should().BeNull();
		}

		[Test]
		public void Settings_are_validated()
		{
			new EmsDemandSettings().Validate().Should().BeEmpty();
			new EmsDemandSettings { Weeks = 0 }.Validate().Should().Contain("Weeks");
			new EmsDemandSettings { Weeks = 53 }.Validate().Should().Contain("Weeks");
			new EmsDemandSettings { PlannedUnits = new List<int> { 1, 2 } }.Validate().Should().Contain("PlannedUnits");
			new EmsDemandSettings { UhuHighWater = 0m }.Validate().Should().Contain("UhuHighWater");
			new EmsDemandSettings { UhuHighWater = 1.2m }.Validate().Should().Contain("UhuHighWater");
		}

		[Test]
		public void A_commitment_runs_from_dispatch_to_back_in_service_capped_at_24_hours()
		{
			var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
			var dispatched = now.AddHours(-5);
			var call = new Call { ClosedOn = now.AddHours(-1) };

			EmsDemandService.Commitment(new CallUnitTimesRow { DispatchedOn = dispatched, InServiceOn = now.AddHours(-4) }, call, now)
				.Should().Be((dispatched, now.AddHours(-4)));
			// No back-in-service: cleared, then released, then the call's close, then now.
			EmsDemandService.Commitment(new CallUnitTimesRow { DispatchedOn = dispatched }, call, now).Value.EndUtc.Should().Be(now.AddHours(-1));
			EmsDemandService.Commitment(new CallUnitTimesRow { DispatchedOn = dispatched }, new Call(), now).Value.EndUtc.Should().Be(now);
			// No dispatch: the first engaged status.
			EmsDemandService.Commitment(new CallUnitTimesRow { EnrouteOn = dispatched.AddMinutes(2), ClearedOn = now.AddHours(-3) }, call, now)
				.Value.StartUtc.Should().Be(dispatched.AddMinutes(2));
			// Capped.
			EmsDemandService.Commitment(new CallUnitTimesRow { DispatchedOn = now.AddDays(-3) }, new Call(), now).Value.EndUtc.Should().Be(now.AddDays(-2));
			// Nothing to start from, or no span.
			EmsDemandService.Commitment(new CallUnitTimesRow(), call, now).Should().BeNull();
			EmsDemandService.Commitment(new CallUnitTimesRow { DispatchedOn = now, InServiceOn = now }, call, now).Should().BeNull();
			EmsDemandService.Commitment(null, call, now).Should().BeNull();
		}

		[Test]
		public void Type_filters_match_any_case_and_never_an_enveloped_value()
		{
			EmsDemandService.TypeMatches("Medical", new List<string>()).Should().BeTrue();
			EmsDemandService.TypeMatches("medical ", new List<string> { "Medical" }).Should().BeTrue();
			EmsDemandService.TypeMatches("Fire", new List<string> { "Medical" }).Should().BeFalse();
			EmsDemandService.TypeMatches(null, new List<string> { "Medical" }).Should().BeFalse();
		}

		[Test]
		public void The_mvc_grid_is_all_or_nothing()
		{
			MvcPacks.ToPlan(Enumerable.Repeat((int?)null, 168).ToList()).Should().BeEmpty();
			var cells = Enumerable.Repeat((int?)null, 168).ToList();
			cells[5] = 3;
			var plan = MvcPacks.ToPlan(cells);
			plan.Should().HaveCount(168);
			plan[5].Should().Be(3);
			plan[6].Should().Be(0);
		}

		[Test]
		public void The_csv_guards_against_formulas()
		{
			MvcPacks.Quote("=SUM(A1)").Should().StartWith("\"'=");
			MvcPacks.Quote("plain").Should().Be("\"plain\"");
			MvcPacks.Quote("say \"hi\"").Should().Be("\"say \"\"hi\"\"\"");
		}
	}
}
