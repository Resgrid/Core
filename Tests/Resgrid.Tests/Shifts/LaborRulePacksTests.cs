using System;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.LaborRules;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 labor rules: every preset pack builds an inactive version-1 set of valid, active rules citing its source, with the research
	/// numbers (NWCG PMS 902 chapter 10, Directive 2003/88/EC, SI 1998/1833, Canada Labour Code Part III, the EMS fatigue guideline).
	/// </summary>
	[TestFixture]
	public class LaborRulePacksTests
	{
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);

		[Test]
		public void Every_pack_builds_an_inactive_first_version_of_valid_active_rules()
		{
			LaborRulePacks.All.Select(p => p.Key).Should().OnlyHaveUniqueItems();
			LaborRulePacks.All.Should().HaveCount(7);

			foreach (var pack in LaborRulePacks.All)
			{
				var (set, rules) = LaborRulePacks.Build(pack, 7, "Set " + pack.Key, new DateTime(2027, 1, 1, 13, 45, 0), "manager-1", Now);

				set.DepartmentId.Should().Be(7);
				set.PackKey.Should().Be(pack.Key);
				set.Version.Should().Be(1);
				set.IsActive.Should().BeFalse("a pack is activated after the impact preview");
				set.EffectiveFrom.Should().Be(new DateTime(2027, 1, 1));
				set.AppliesToClasses.Should().BeNull();
				set.CreatedByUserId.Should().Be("manager-1");
				set.CreatedOn.Should().Be(Now);

				rules.Should().HaveCount(pack.Rules.Count);
				rules.Select(r => r.SortOrder).Should().Equal(Enumerable.Range(0, rules.Count));
				foreach (var rule in rules)
				{
					var kind = (LaborRuleKinds)rule.Kind;
					LaborRuleParameters.IsKnownKind(rule.Kind).Should().BeTrue();
					LaborRuleParameters.TryParse(kind, rule.Parameters, out var parameters).Should().BeTrue(pack.Key);
					parameters.Validate(kind).Should().Be(LaborRuleParameterErrors.None, $"{pack.Key} {kind}");
					Enum.IsDefined(typeof(LaborRuleSeverities), rule.Severity).Should().BeTrue();
					LaborRuleEvaluator.SeverityOf(kind, rule.Severity).Should().Be(rule.Severity, "a pack stores the severity the evaluator uses");
					rule.AppliesAt.Should().Be((int)LaborRulePacks.Scheduling);
					rule.IsActive.Should().BeTrue();
					rule.DepartmentId.Should().Be(7);
				}

				if (pack.Key == LaborRulePackKeys.Custom)
					rules.Should().BeEmpty();
				else
					pack.Source.Should().NotBeNullOrWhiteSpace();
			}
		}

		[Test]
		public void Packs_are_found_by_key_ignoring_case()
		{
			LaborRulePacks.Find("eu-wtd").Should().BeSameAs(LaborRulePacks.EuWtd);
			LaborRulePacks.Find(" NWCG-WorkRest ").Should().BeSameAs(LaborRulePacks.NwcgWorkRest);
			LaborRulePacks.Find("nope").Should().BeNull();
			LaborRulePacks.Find(null).Should().BeNull();
			Action build = () => LaborRulePacks.Build(null, 7, "x", Now, "u", Now);
			build.Should().Throw<ArgumentNullException>();
		}

		[Test]
		public void The_nwcg_pack_carries_two_to_one_16_hours_24_continuous_and_two_days_off_after_14()
		{
			var rules = LaborRulePacks.NwcgWorkRest.Rules;

			Rule(rules, LaborRuleKinds.RollingWindowWorkRest, LaborRuleSeverities.RequireReason).Should().Match<LaborRuleParameters>(p => p.Ratio == 2m && p.WindowHours == 24m);
			Rule(rules, LaborRuleKinds.MaxShiftLength, LaborRuleSeverities.RequireReason).Hours.Should().Be(16m);
			Rule(rules, LaborRuleKinds.MaxContinuousHours, LaborRuleSeverities.Block).Should().Match<LaborRuleParameters>(p => p.Hours == 24m && p.JoinGapMinutes == 60);
			Rule(rules, LaborRuleKinds.MinDaysOffAfter, LaborRuleSeverities.Block).Should().Match<LaborRuleParameters>(p => p.Days == 14 && p.DaysOff == 2);
		}

		[Test]
		public void The_eu_and_uk_packs_carry_daily_and_weekly_rest_the_48_hour_average_night_work_and_the_break()
		{
			foreach (var pack in new[] { LaborRulePacks.EuWtd, LaborRulePacks.UkWtr })
			{
				var rules = pack.Rules;
				Rule(rules, LaborRuleKinds.MinRestBetweenShifts, LaborRuleSeverities.Warn).Hours.Should().Be(11m);
				Rule(rules, LaborRuleKinds.WeeklyRest, LaborRuleSeverities.Warn).Should().Match<LaborRuleParameters>(p => p.Hours == 24m && p.WindowDays == 7);
				Rule(rules, LaborRuleKinds.RollingAverageHours, LaborRuleSeverities.Block).Should().Match<LaborRuleParameters>(p => p.Hours == 48m && p.ReferenceWeeks == 17);
				Rule(rules, LaborRuleKinds.NightWorkAverage, LaborRuleSeverities.Warn).Should().Match<LaborRuleParameters>(p =>
					p.Hours == 8m && p.ReferenceWeeks == 17 && p.NightStartMinute == 23 * 60 && p.NightEndMinute == 6 * 60 && p.MinNightHours == 3m);
				Rule(rules, LaborRuleKinds.BreakAfterHours, LaborRuleSeverities.Info).Hours.Should().Be(6m);
			}
		}

		[Test]
		public void The_canada_and_fatigue_packs_carry_their_rest_and_day_limits()
		{
			Rule(LaborRulePacks.CanadaFederal.Rules, LaborRuleKinds.MinRestBetweenShifts, LaborRuleSeverities.RequireReason).Hours.Should().Be(8m);
			Rule(LaborRulePacks.CanadaFederal.Rules, LaborRuleKinds.WeeklyRest, LaborRuleSeverities.RequireReason).Hours.Should().Be(24m);

			Rule(LaborRulePacks.FatigueBasics.Rules, LaborRuleKinds.MaxShiftLength, LaborRuleSeverities.Warn).Hours.Should().Be(24m);
			Rule(LaborRulePacks.FatigueBasics.Rules, LaborRuleKinds.MinRestBetweenShifts, LaborRuleSeverities.Warn).Hours.Should().Be(8m);
			Rule(LaborRulePacks.FatigueBasics.Rules, LaborRuleKinds.MaxConsecutiveDays, LaborRuleSeverities.Warn).Days.Should().Be(7);
		}

		[Test]
		public void The_ontario_esa_pack_carries_daily_and_weekly_rest_the_48_hour_week_and_notes_for_the_8_hour_day_and_eating_period()
		{
			// SM9 (Industrial ERT G7): ESA 2000 ss. 17, 18, 20; values to confirm against the current Act before relying on them.
			var rules = LaborRulePacks.OntarioEsa.Rules;
			rules.Should().HaveCount(5);
			Rule(rules, LaborRuleKinds.MinRestBetweenShifts, LaborRuleSeverities.Warn).Hours.Should().Be(11m);
			Rule(rules, LaborRuleKinds.WeeklyRest, LaborRuleSeverities.Warn).Should().Match<LaborRuleParameters>(p => p.Hours == 24m && p.WindowDays == 7);
			Rule(rules, LaborRuleKinds.RollingAverageHours, LaborRuleSeverities.Warn).Should().Match<LaborRuleParameters>(p => p.Hours == 48m && p.ReferenceWeeks == 1);
			Rule(rules, LaborRuleKinds.MaxShiftLength, LaborRuleSeverities.Info).Hours.Should().Be(8m);
			Rule(rules, LaborRuleKinds.BreakAfterHours, LaborRuleSeverities.Info).Hours.Should().Be(5m);
			LaborRulePacks.OntarioEsa.Source.Should().Contain("Employment Standards Act, 2000").And.Contain("O. Reg. 285/01");
			LaborRulePacks.Find("ca-on-esa").Should().BeSameAs(LaborRulePacks.OntarioEsa);
		}

		[Test]
		public void Only_the_48_hour_average_can_be_opted_out_of()
		{
			foreach (var kind in Enum.GetValues(typeof(LaborRuleKinds)).Cast<int>())
				LaborRuleParameters.IsOptOutKind(kind).Should().Be(kind == (int)LaborRuleKinds.RollingAverageHours);
		}

		private static LaborRuleParameters Rule(System.Collections.Generic.IReadOnlyList<LaborRuleTemplate> rules, LaborRuleKinds kind, LaborRuleSeverities severity)
		{
			var template = rules.Should().ContainSingle(r => r.Kind == kind).Subject;
			template.Severity.Should().Be(severity, kind.ToString());
			return template.Parameters.WithDefaults(kind);
		}
	}
}
