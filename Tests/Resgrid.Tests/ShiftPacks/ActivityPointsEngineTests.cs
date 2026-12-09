using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.ActivityPoints;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 activity points (R15): the points engine against the LOSAP-style preset (modelled on the New York GML §217(c) schedule), the
	/// program validation the service adds, and the MVC form's invariant numbers and percent-of-calls tiers.
	/// </summary>
	[TestFixture]
	public class ActivityPointsEngineTests
	{
		private static ActivityPointsProgram Losap() => ActivityPointsPresets.Build(ActivityPointsPresets.LosapStyle);

		private static Dictionary<string, decimal> Q(params (string Key, decimal Quantity)[] pairs) =>
			pairs.ToDictionary(p => p.Key, p => p.Quantity, StringComparer.OrdinalIgnoreCase);

		private static ActivityPointsCategoryResult Row(ActivityPointsMemberResult result, string key) => result.Categories.Single(c => c.Key == key);

		[Test]
		public void Each_category_is_capped_per_program_year()
		{
			var result = ActivityPointsEngine.Calculate(Losap(), Q(("drills", 31m), ("meetings", 4m), ("training", 40.5m)), 0);

			Row(result, "drills").RawPoints.Should().Be(31m);
			Row(result, "drills").Points.Should().Be(20m);
			Row(result, "drills").Capped.Should().BeTrue();
			Row(result, "meetings").Points.Should().Be(4m);
			Row(result, "meetings").Capped.Should().BeFalse();
			Row(result, "training").Points.Should().Be(25m, "training hours are capped at 25 in the preset");
			result.TotalPoints.Should().Be(49m);
		}

		[Test]
		public void An_office_held_is_flat_however_many_credits_exist()
		{
			Row(ActivityPointsEngine.Calculate(Losap(), Q(("office", 1m)), 0), "office").Points.Should().Be(25m);
			Row(ActivityPointsEngine.Calculate(Losap(), Q(("office", 3m)), 0), "office").Points.Should().Be(25m);
			Row(ActivityPointsEngine.Calculate(Losap(), Q(("office", 0m)), 0), "office").Points.Should().Be(0m);
		}

		[TestCase(400, 40, 25)]
		[TestCase(400, 39, 0)]
		[TestCase(600, 45, 25)]
		[TestCase(600, 44, 0)]
		[TestCase(1200, 60, 25)]
		[TestCase(2000, 50, 25)]
		[TestCase(2000, 49, 0)]
		public void Department_responses_use_the_band_of_the_years_call_volume(int departmentCalls, int responded, int points)
		{
			var result = ActivityPointsEngine.Calculate(Losap(), Q(("calls", responded)), departmentCalls);

			Row(result, "calls").Points.Should().Be(points);
			Row(result, "calls").Percent.Should().Be(Math.Round(responded * 100m / departmentCalls, 2));
		}

		[Test]
		public void The_600_call_year_takes_the_7_5_percent_tier_only()
		{
			var tiers = ActivityPointsEngine.BandTiers(Losap().Category("calls").PercentTiers, 600);

			tiers.Should().ContainSingle().Which.MinPercent.Should().Be(7.5m);
			ActivityPointsEngine.BandTiers(Losap().Category("calls").PercentTiers, 0).Single().MinPercent.Should().Be(10m);
		}

		[Test]
		public void A_percent_category_earns_nothing_without_department_calls()
		{
			var result = ActivityPointsEngine.Calculate(Losap(), Q(("calls", 5m)), 0);

			Row(result, "calls").Points.Should().Be(0m);
			Row(result, "calls").Percent.Should().Be(0m);
		}

		[Test]
		public void The_year_counts_at_the_threshold_and_reports_the_points_short()
		{
			var met = ActivityPointsEngine.Calculate(Losap(), Q(("drills", 20m), ("meetings", 20m), ("misc", 10m)), 0);
			met.TotalPoints.Should().Be(50m);
			met.MeetsThreshold.Should().BeTrue();
			met.PointsShort.Should().Be(0m);

			var shortOne = ActivityPointsEngine.Calculate(Losap(), Q(("drills", 20m), ("meetings", 20m), ("misc", 9m)), 0);
			shortOne.MeetsThreshold.Should().BeFalse();
			shortOne.PointsShort.Should().Be(1m);
		}

		[Test]
		public void Reversals_net_against_their_entries_inside_the_year_only()
		{
			var start = new DateTime(2026, 1, 1);
			var end = new DateTime(2027, 1, 1);
			var entries = new[]
			{
				new ActivityCreditEntry { CategoryKey = "drills", OccurredOn = new DateTime(2026, 3, 1), Quantity = 1m },
				new ActivityCreditEntry { CategoryKey = "DRILLS", OccurredOn = new DateTime(2026, 3, 8), Quantity = 1m },
				new ActivityCreditEntry { CategoryKey = "drills", OccurredOn = new DateTime(2026, 3, 8), Quantity = -1m, ReversesEntryId = "x" },
				new ActivityCreditEntry { CategoryKey = "drills", OccurredOn = new DateTime(2025, 12, 31), Quantity = 1m },
				new ActivityCreditEntry { CategoryKey = "drills", OccurredOn = new DateTime(2027, 1, 1), Quantity = 1m }
			};

			var net = ActivityPointsEngine.NetQuantities(entries, start, end);

			net.Should().ContainKey("drills").WhoseValue.Should().Be(1m);
		}

		[Test]
		public void A_fully_reversed_category_is_zero_and_credits_on_removed_categories_are_unmapped()
		{
			var result = ActivityPointsEngine.Calculate(Losap(), Q(("drills", 0m), ("retired-key", 3m)), 0);

			Row(result, "drills").Points.Should().Be(0m);
			result.UnmappedQuantity.Should().Be(3m);
			result.TotalPoints.Should().Be(0m);
		}

		[Test]
		public void A_disabled_category_is_left_out()
		{
			var program = Losap();
			program.Category("drills").Enabled = false;

			ActivityPointsEngine.Calculate(program, Q(("drills", 5m)), 0).Categories.Should().NotContain(c => c.Key == "drills");
		}

		[TestCase(2026, 7, 15, 7, 2026)]
		[TestCase(2026, 6, 30, 7, 2025)]
		[TestCase(2026, 1, 1, 1, 2026)]
		public void Program_years_are_named_by_the_calendar_year_they_start_in(int y, int m, int d, int startMonth, int expected)
		{
			ActivityPointsYears.YearOf(new DateTime(y, m, d), startMonth).Should().Be(expected);
			var (start, end) = ActivityPointsYears.Range(expected, startMonth);
			new DateTime(y, m, d).Should().BeOnOrAfter(start).And.BeBefore(end);
		}

		// ---------------------------------------------------------------- program validation

		[TestCase(ActivityPointsPresets.LosapStyle)]
		[TestCase(ActivityPointsPresets.Custom)]
		public void The_presets_save_as_they_are(string preset)
		{
			var program = ActivityPointsService.Normalize(ActivityPointsPresets.Build(preset));

			program.Validate().Concat(ActivityPointsService.ExtraValidation(program)).Should().BeEmpty();
		}

		[Test]
		public void Normalize_trims_keys_orders_tiers_and_clears_tiers_of_per_unit_categories()
		{
			var program = new ActivityPointsProgram
			{
				Name = "  Points ", PresetKey = "unknown",
				Categories = new List<ActivityPointsCategory>
				{
					null,
					new ActivityPointsCategory
					{
						Key = " Calls ", Name = " Calls ", Kind = (int)ActivityKinds.CallResponse, Mode = (int)ActivityPointsModes.PercentOfCalls,
						PercentTiers = new List<ActivityPointsTier> { new() { MinDepartmentCalls = 500, MinPercent = 7.5m, Points = 25 }, null, new() { MinPercent = 10m, Points = 25 } }
					},
					new ActivityPointsCategory
					{
						Key = "drills", Name = "Drills", Kind = (int)ActivityKinds.Drill, CalendarTypeIds = new List<int> { 4, 0, 4, 2 },
						PercentTiers = new List<ActivityPointsTier> { new() { MinPercent = 1, Points = 1 } }
					}
				}
			};

			ActivityPointsService.Normalize(program);

			program.Name.Should().Be("Points");
			program.PresetKey.Should().Be(ActivityPointsPresets.Custom);
			program.Categories.Should().HaveCount(2);
			program.Categories[0].Key.Should().Be("calls");
			program.Categories[0].PercentTiers.Select(t => t.MinDepartmentCalls).Should().Equal(0, 500);
			program.Categories[1].CalendarTypeIds.Should().Equal(2, 4);
			program.Categories[1].PercentTiers.Should().BeEmpty();
		}

		[Test]
		public void Calls_cannot_be_priced_per_hour_and_keys_must_be_simple()
		{
			var program = ActivityPointsPresets.Build(ActivityPointsPresets.Custom);
			program.Categories[0].Unit = (int)ActivityCreditUnits.Hour;
			program.Categories.Add(new ActivityPointsCategory { Key = "bad key!", Name = "Bad", Kind = (int)ActivityKinds.Other });

			ActivityPointsService.ExtraValidation(program).Should().Contain(new[] { "CategoryUnitKind:calls", "CategoryKeyFormat:bad key!" });
		}

		[Test]
		public void A_percent_tier_is_only_valid_on_a_call_category()
		{
			var program = ActivityPointsPresets.Build(ActivityPointsPresets.Custom);
			program.Categories.Add(new ActivityPointsCategory
			{
				Key = "drills", Name = "Drills", Kind = (int)ActivityKinds.Drill, Mode = (int)ActivityPointsModes.PercentOfCalls,
				PercentTiers = new List<ActivityPointsTier> { new() { MinPercent = 10, Points = 5 } }
			});

			program.Validate().Should().Contain("CategoryPercentKind:drills");
		}

		[Test]
		public void Derived_categories_are_the_synced_kinds_and_calendar_kinds_with_types()
		{
			ActivityPointsService.IsDerived(new ActivityPointsCategory { Kind = (int)ActivityKinds.CallResponse }).Should().BeTrue();
			ActivityPointsService.IsDerived(new ActivityPointsCategory { Kind = (int)ActivityKinds.DutyShift }).Should().BeTrue();
			ActivityPointsService.IsDerived(new ActivityPointsCategory { Kind = (int)ActivityKinds.Drill }).Should().BeFalse("no calendar types: manual credits only");
			ActivityPointsService.IsDerived(new ActivityPointsCategory { Kind = (int)ActivityKinds.Drill, CalendarTypeIds = new List<int> { 3 } }).Should().BeTrue();
			ActivityPointsService.IsDerived(new ActivityPointsCategory { Kind = (int)ActivityKinds.Office }).Should().BeFalse();
			ActivityPointsService.IsDerived(new ActivityPointsCategory { Kind = (int)ActivityKinds.Training, Unit = (int)ActivityCreditUnits.Flat }).Should().BeFalse();
			ActivityPointsService.IsDerived(new ActivityPointsCategory { Kind = (int)ActivityKinds.Training, Enabled = false }).Should().BeFalse();
		}

		[Test]
		public void Records_of_one_session_share_a_reference_and_others_do_not()
		{
			var classSession = new Resgrid.Model.LearningRecord { LearningRecordId = 1, SourceKind = 1, SourceRefId = "class-9", SessionKey = "session-abc" };
			var trainingRecord = new Resgrid.Model.LearningRecord { LearningRecordId = 2, SourceKind = 2, SourceRefId = "training-4", SessionKey = " session-abc " };
			var other = new Resgrid.Model.LearningRecord { LearningRecordId = 3, SourceKind = 2, SourceRefId = "training-5" };

			ActivityPointsService.TrainingRef(classSession).Should().Be(ActivityPointsService.TrainingRef(trainingRecord));
			ActivityPointsService.TrainingRef(other).Should().StartWith("training:2:").And.NotBe(ActivityPointsService.TrainingRef(classSession));
			ActivityPointsService.TrainingRef(other).Should().Be(ActivityPointsService.TrainingRef(new Resgrid.Model.LearningRecord { LearningRecordId = 99, SourceKind = 2, SourceRefId = "training-5" }),
				"the source instance, not the row id, names the training");
		}

		[Test]
		public void Calendar_hours_need_a_check_out_and_stop_counting_past_two_days()
		{
			var start = new DateTime(2026, 4, 1, 18, 0, 0, DateTimeKind.Utc);
			ActivityPointsService.CheckInHours(new Resgrid.Model.CalendarItemCheckIn { CheckInTime = start, CheckOutTime = start.AddMinutes(150) }).Should().Be(2.5m);
			ActivityPointsService.CheckInHours(new Resgrid.Model.CalendarItemCheckIn { CheckInTime = start }).Should().Be(0m);
			ActivityPointsService.CheckInHours(new Resgrid.Model.CalendarItemCheckIn { CheckInTime = start, CheckOutTime = start.AddHours(49) }).Should().Be(0m);
		}

		// ---------------------------------------------------------------- the MVC form

		[TestCase("7.5", 7.5)]
		[TestCase("7,5", 7.5)]
		[TestCase(" 25 ", 25)]
		public void Form_numbers_are_invariant_and_accept_a_lone_decimal_comma(string text, double expected)
		{
			ActivityPointsController.TryNumber(text, out var value).Should().BeTrue();
			value.Should().Be((decimal)expected);
		}

		[TestCase("1,000.5")]
		[TestCase("abc")]
		[TestCase("")]
		public void Form_numbers_reject_thousands_separators_and_text(string text) => ActivityPointsController.TryNumber(text, out _).Should().BeFalse();

		[Test]
		public void Tiers_round_trip_through_the_form()
		{
			var tiers = Losap().Category("calls").PercentTiers;

			var text = ActivityPointsController.FormatTiers(tiers);
			var (parsed, ok) = ActivityPointsController.ParseTiers(text);

			ok.Should().BeTrue();
			parsed.Should().BeEquivalentTo(tiers);
			text.Split('\n')[1].Should().Be("500; 7.5; 25");
		}

		[Test]
		public void A_malformed_tier_line_is_an_error()
		{
			var (tiers, ok) = ActivityPointsController.ParseTiers("0; 10; 25\nfive hundred; 7.5; 25");

			ok.Should().BeFalse();
			tiers.Should().ContainSingle();
		}

		[Test]
		public void The_preset_survives_the_edit_form_unchanged()
		{
			var preset = Losap();

			var (program, errors) = ActivityPointsController.ToProgram(ActivityPointsController.ToForm(preset));

			errors.Should().BeEmpty();
			program.Should().BeEquivalentTo(preset);
		}

		[Test]
		public void Removed_and_blank_rows_are_dropped_and_bad_numbers_name_the_field()
		{
			var form = ActivityPointsController.ToForm(Losap());
			form.Categories[0].Remove = true;
			form.Categories.Add(new ActivityCategoryForm());
			form.Categories[1].PointsPerUnit = "one";
			form.AnnualThreshold = "fifty";

			var (program, errors) = ActivityPointsController.ToProgram(form);

			program.Categories.Should().NotContain(c => c.Key == "training");
			program.Categories.Should().HaveCount(Losap().Categories.Count - 1);
			errors.Should().Contain(new[] { "AnnualThreshold", "CategoryPoints:drills" });
		}
	}
}
