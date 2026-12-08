using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.ShiftPacks;
using MvcPacks = Resgrid.Web.Areas.User.Controllers.ShiftPacksController;
using Resgrid.Web.Areas.User.Models.ShiftPacks;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 ECC pack: the net-available-hours / FTE calculator (APCO Project RETAINS method). The worked example: 2,080 scheduled hours less
	/// 400 hours away = 1,680 net; five 24 × 7 seats over 52 weeks = 43,680 coverage hours (5 × 8,736) = 26.0 full-time members; a 15% turnover
	/// allowance makes 29.9, so 30 to staff; one 24 × 7 seat alone is 5.2 members.
	/// </summary>
	[TestFixture]
	public class EccPackCalculatorTests
	{
		private static NetAvailableHoursInput RetainsExample(decimal turnover = 15m) => new NetAvailableHoursInput
		{
			ScheduledHoursPerYear = 2080m, WeeksPerYear = 52m, TurnoverPercent = turnover,
			Deductions = new List<NetHoursDeduction>
			{
				new NetHoursDeduction { Name = "Vacation and holidays", Hours = 200m },
				new NetHoursDeduction { Name = "Sick leave", Hours = 80m },
				new NetHoursDeduction { Name = "Training", Hours = 60m },
				new NetHoursDeduction { Name = "Meals and breaks", Hours = 60m }
			},
			Positions = new List<CoveragePosition> { new CoveragePosition { Name = "Console", HoursPerDay = 24m, DaysPerWeek = 7m, Staff = 5 } }
		};

		[Test]
		public void Retains_worked_example_gives_26_base_and_30_with_turnover()
		{
			var result = NetAvailableHoursCalculator.Calculate(RetainsExample());

			result.DeductedHours.Should().Be(400m);
			result.NetAvailableHours.Should().Be(1680m);
			result.Positions.Should().ContainSingle().Which.HoursPerYear.Should().Be(43680m);
			result.BaseFte.Should().Be(26.0m);
			result.TotalFte.Should().Be(29.9m);
			result.TotalFteRoundedUp.Should().Be(30);
			result.AvailabilityFactor.Should().Be(0.8077m);
		}

		[Test]
		public void One_24x7_seat_takes_5_point_2_members()
		{
			var input = RetainsExample(0m);
			input.Positions = new List<CoveragePosition> { new CoveragePosition { Name = "Call taker", HoursPerDay = 24m, DaysPerWeek = 7m, Staff = 1 } };

			var result = NetAvailableHoursCalculator.Calculate(input);

			result.Positions[0].HoursPerYear.Should().Be(8736m);
			result.Positions[0].Fte.Should().Be(5.2m);
			result.BaseFte.Should().Be(5.2m);
			result.TotalFteRoundedUp.Should().Be(6);
		}

		[Test]
		public void Positions_add_up_per_row()
		{
			var input = RetainsExample(0m);
			input.Positions = new List<CoveragePosition>
			{
				new CoveragePosition { Name = "Call taker", HoursPerDay = 24m, DaysPerWeek = 7m, Staff = 2 },
				new CoveragePosition { Name = "Supervisor", HoursPerDay = 12m, DaysPerWeek = 5m, Staff = 1 }
			};

			var result = NetAvailableHoursCalculator.Calculate(input);

			result.Positions[0].HoursPerYear.Should().Be(17472m);
			result.Positions[1].HoursPerYear.Should().Be(3120m);
			result.BaseFte.Should().Be(12.26m);
		}

		[Test]
		public void The_default_figures_are_valid_and_zero_deductions()
		{
			var input = EccPresets.DefaultCalculator();
			input.Validate().Should().BeEmpty();
			NetAvailableHoursCalculator.Calculate(input).NetAvailableHours.Should().Be(2080m);
		}

		[TestCase(0, "ScheduledHoursPerYear")]
		[TestCase(9000, "ScheduledHoursPerYear")]
		public void Scheduled_hours_out_of_range_are_refused(decimal hours, string code)
		{
			var input = RetainsExample();
			input.ScheduledHoursPerYear = hours;
			input.Validate().Should().Contain(code);
		}

		[Test]
		public void Each_validation_code_is_raised()
		{
			var input = RetainsExample();
			input.WeeksPerYear = 60m;
			input.TurnoverPercent = 120m;
			input.Deductions.Add(new NetHoursDeduction { Name = "Bad", Hours = -1m });
			input.Positions.Add(new CoveragePosition { Name = "Bad", HoursPerDay = 25m, DaysPerWeek = 7m, Staff = 1 });

			input.Validate().Should().Contain(new[] { "WeeksPerYear", "TurnoverPercent", "Deductions", "Positions" });
		}

		[Test]
		public void Deductions_that_eat_the_whole_schedule_are_refused()
		{
			var input = RetainsExample();
			input.Deductions = new List<NetHoursDeduction> { new NetHoursDeduction { Name = "All", Hours = 2080m } };
			input.Validate().Should().Contain("DeductionsExceedSchedule");
		}

		[Test]
		public void Too_many_rows_are_refused()
		{
			var input = RetainsExample();
			for (var i = 0; i < 31; i++)
				input.Deductions.Add(new NetHoursDeduction { Name = "Line " + i, Hours = 0m });
			input.Validate().Should().Contain("TooMany");
		}

		[Test]
		public void Mvc_form_numbers_are_read_with_the_invariant_culture()
		{
			MvcPacks.Number("2080.5").Should().Be(2080.5m);
			MvcPacks.Number(" 15 ").Should().Be(15m);
			MvcPacks.Number("abc").Should().Be(-1m);
			MvcPacks.Number(null).Should().Be(-1m);

			var input = MvcPacks.ToCalculator(new EccCalculatorInput
			{
				ScheduledHoursPerYear = "2080", WeeksPerYear = "52", TurnoverPercent = "15",
				Deductions = new List<DeductionInput> { new DeductionInput { Name = "Leave", Hours = "400" }, new DeductionInput { Name = " ", Hours = "" } },
				Positions = new List<CoveragePositionInput> { new CoveragePositionInput { Name = "Console", HoursPerDay = "24", DaysPerWeek = "7", Staff = 5 } }
			});

			NetAvailableHoursCalculator.Calculate(input).TotalFteRoundedUp.Should().Be(30);
		}
	}
}
