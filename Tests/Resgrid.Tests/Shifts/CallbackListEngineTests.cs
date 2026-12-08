using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Vacancies;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Workforce Pro SM6 Hiring Assistant pure rules (shifts plan §4.11): golden lists for the hours, rotation, reset, correction and forced hire
	/// charge policies; the fairness property over randomized lists and campaigns; snapshot replay and its tamper detection; the charge ledger's
	/// hash chain; and policy validation with every preset.
	/// </summary>
	[TestFixture]
	public class CallbackListEngineTests
	{
		private static readonly DateTime Now = new DateTime(2030, 3, 1, 8, 0, 0, DateTimeKind.Utc);

		/// <summary>An in-memory list ledger: rows get ids and sequences as the repository's append gives them.</summary>
		private sealed class Ledger
		{
			public readonly List<CallbackListCharge> Rows = new List<CallbackListCharge>();
			public DateTime Clock = Now;
			private int _id;

			public CallbackListCharge Add(CallbackChargeKinds kind, string user, decimal hours = 0m, bool moves = false, long? sort = null,
				CallbackChargeFlags flags = CallbackChargeFlags.None, int? reason = null, int? corrects = null, int listId = 1)
			{
				Clock = Clock.AddMinutes(1);
				var row = new CallbackListCharge
				{
					CallbackListChargeId = ++_id,
					DepartmentId = 7,
					Sequence = _id,
					CallbackListId = listId,
					ListVersion = 1,
					UserId = user,
					Kind = (int)kind,
					Moves = moves,
					Hours = hours,
					SortValue = sort,
					Flags = (int)flags,
					ReasonCode = reason,
					CorrectsChargeId = corrects,
					OccurredUtc = Clock
				};
				Rows.Add(row);
				return row;
			}

			public CallbackListCharge Place(string user, long seed, CallbackNewMemberPlacements placement = CallbackNewMemberPlacements.Bottom, decimal hours = 0m) =>
				Add(CallbackChargeKinds.Placed, user, hours, sort: seed, reason: (int)placement);

			public CallbackListCharge Outcome(CallbackListPolicy policy, CallbackChargeKinds kind, string user, decimal actual, decimal highest = 0m, int? reason = null)
			{
				var (moves, hours) = kind == CallbackChargeKinds.Skipped || kind == CallbackChargeKinds.Bypassed
					? (false, 0m)
					: CallbackListEngine.ChargeFor(policy, kind, actual, highest);
				return Add(kind, user, hours, moves, reason: reason);
			}

			public CallbackListCharge Reset(bool keepOrder) =>
				Add(CallbackChargeKinds.Reset, null, flags: keepOrder ? CallbackChargeFlags.KeepOrder : CallbackChargeFlags.None, reason: (int)CallbackResetReasons.Manual);

			public CallbackListCharge Void(CallbackListCharge row) =>
				Add(CallbackChargeKinds.Correction, row.UserId, flags: CallbackChargeFlags.Void, reason: (int)CallbackCorrectionReasons.RecordedInError,
					corrects: row.CallbackListChargeId);

			public CallbackListCharge Adjust(CallbackListCharge row, decimal delta) =>
				Add(CallbackChargeKinds.Correction, row.UserId, delta, reason: (int)CallbackCorrectionReasons.WrongHours, corrects: row.CallbackListChargeId);

			public CallbackFoldResult Fold(long? upTo = null) => CallbackListLedger.Fold(Rows, upTo);
		}

		private static long Seed(int year, int tieBreak = 0, CallbackSeedSources seed = CallbackSeedSources.MostSeniorFirst) =>
			CallbackListEngine.SeedKey(new DateTime(year, 1, 1), tieBreak, seed);

		private static List<CallbackRankedEntry> Rank(CallbackListPolicy policy, CallbackFoldResult fold, IDictionary<string, long> seeds,
			IDictionary<string, decimal> worked = null, IDictionary<string, int> tiers = null) =>
			CallbackListEngine.Rank(policy, fold, seeds.Select(s => new CallbackRankInput
			{
				UserId = s.Key,
				SeedKey = s.Value,
				WorkedHours = worked != null && worked.TryGetValue(s.Key, out var w) ? w : 0m,
				Tier = tiers != null && tiers.TryGetValue(s.Key, out var t) ? t : 1
			}));

		private static List<string> Users(IEnumerable<CallbackRankedEntry> entries) => entries.Select(e => e.UserId).ToList();

		// ---------------------------------------------------------------- a. lowest hours

		[Test]
		public void Lowest_hours_charges_accepts_actual_a_refusal_the_highest_offered_and_no_answer_nothing()
		{
			var policy = CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy;
			var seeds = new Dictionary<string, long> { ["A"] = Seed(2001), ["B"] = Seed(2003), ["C"] = Seed(2005), ["D"] = Seed(2007) };
			var ledger = new Ledger();
			foreach (var seed in seeds)
				ledger.Place(seed.Key, seed.Value, CallbackNewMemberPlacements.AverageHours);
			Users(Rank(policy, ledger.Fold(), seeds)).Should().Equal(new[] { "A", "B", "C", "D" }, "no hours yet: the seed (seniority) breaks the tie");

			// A 12 h seat; then a two-seat batch (8 h and 24 h): B refuses both, C never answers, D takes the 8 h seat.
			CallbackListEngine.ChargeFor(policy, CallbackChargeKinds.Accepted, 12m, 12m).Should().Be((true, 12m));
			CallbackListEngine.ChargeFor(policy, CallbackChargeKinds.Declined, 8m, 24m).Should().Be((true, 24m), "a refusal is charged the longest seat offered");
			CallbackListEngine.ChargeFor(policy, CallbackChargeKinds.NoAnswer, 8m, 24m).Should().Be((false, 0m));
			CallbackListEngine.ChargeFor(policy, CallbackChargeKinds.Accepted, 8m, 24m).Should().Be((true, 8m), "an accept is charged the seat it takes");
			ledger.Outcome(policy, CallbackChargeKinds.Accepted, "A", 12m, 12m);
			ledger.Outcome(policy, CallbackChargeKinds.Declined, "B", 8m, 24m);
			ledger.Outcome(policy, CallbackChargeKinds.NoAnswer, "C", 8m, 24m);
			ledger.Outcome(policy, CallbackChargeKinds.Accepted, "D", 8m, 24m);

			var ranked = Rank(policy, ledger.Fold(), seeds);

			Users(ranked).Should().Equal("C", "D", "A", "B");
			ranked.Select(e => e.Position).Should().Equal(1, 2, 3, 4);
			ranked.Select(e => e.RankHours).Should().Equal(0m, 8m, 12m, 24m);
			ranked.Select(e => e.ChargedHours).Should().Equal(0m, 8m, 12m, 24m);
			ledger.Fold().AcceptedHoursOf("A").Should().Be(12m);
			ledger.Fold().AcceptedHoursOf("B").Should().Be(0m, "refusal hours are charged but were not worked");

			// A new member is credited the list's average (11 h) and slots in by hours; a tie on hours goes to the seed.
			ledger.Place("E", Seed(2010), CallbackNewMemberPlacements.AverageHours, 11m);
			ledger.Place("F", Seed(2000), CallbackNewMemberPlacements.AverageHours, 8m);
			seeds["E"] = Seed(2010);
			seeds["F"] = Seed(2000);
			Users(Rank(policy, ledger.Fold(), seeds)).Should().Equal("C", "F", "D", "E", "A", "B");
		}

		[Test]
		public void Refusal_hours_follow_the_policy_setting_and_hours_lists_can_count_worked_time()
		{
			var actual = new CallbackListPolicy { DeclinedHours = (int)CallbackHoursCharges.Actual, NoAnswerHours = (int)CallbackHoursCharges.HighestOffered };
			CallbackListEngine.ChargeFor(actual, CallbackChargeKinds.Declined, 8m, 24m).Hours.Should().Be(8m);
			CallbackListEngine.ChargeFor(actual, CallbackChargeKinds.NoAnswer, 8m, 24m).Hours.Should().Be(24m);
			CallbackListEngine.ChargeFor(actual, CallbackChargeKinds.NoAnswer, 30m, 24m).Hours.Should().Be(30m, "highest offered is never below the seat's own hours");
			CallbackListEngine.ChargeFor(actual, CallbackChargeKinds.ContactError, 8m, 24m).Should().Be((false, 0m));
			CallbackListEngine.ChargeFor(actual, CallbackChargeKinds.Skipped, 8m, 24m).Should().Be((false, 0m));
			CallbackListEngine.ChargeFor(actual, CallbackChargeKinds.Accepted, -3m, 0m).Hours.Should().Be(0m);
			CallbackListEngine.ChargeFor(new CallbackListPolicy { AcceptedHours = (int)CallbackHoursCharges.None }, CallbackChargeKinds.Accepted, 12m, 12m)
				.Should().Be((true, 0m));
			CallbackListEngine.ChargeFor(null, CallbackChargeKinds.Declined, 12m, 12m).Should().Be((true, 0m), "the default policy moves on a refusal, no hours");

			// Charged plus worked: accepted hours are replaced by the timecards' callback hours (never counted twice); refusals still count.
			var policy = CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy;
			policy.HoursBasis = (int)CallbackHoursBases.ChargedPlusWorked;
			var seeds = new Dictionary<string, long> { ["A"] = Seed(2001), ["B"] = Seed(2003), ["C"] = Seed(2005), ["D"] = Seed(2007) };
			var ledger = new Ledger();
			foreach (var seed in seeds)
				ledger.Place(seed.Key, seed.Value);
			ledger.Outcome(policy, CallbackChargeKinds.Accepted, "A", 12m);
			ledger.Outcome(policy, CallbackChargeKinds.Declined, "B", 24m, 24m);
			ledger.Outcome(policy, CallbackChargeKinds.Accepted, "D", 8m);

			var ranked = Rank(policy, ledger.Fold(), seeds, new Dictionary<string, decimal> { ["A"] = 4m, ["D"] = 30m, ["C"] = -5m });

			Users(ranked).Should().Equal("C", "A", "B", "D");
			ranked.Single(e => e.UserId == "A").RankHours.Should().Be(4m);
			ranked.Single(e => e.UserId == "A").ChargedHours.Should().Be(12m);
			ranked.Single(e => e.UserId == "D").WorkedHours.Should().Be(30m);
			ranked.Single(e => e.UserId == "C").WorkedHours.Should().Be(0m, "negative worked hours are ignored");
		}

		[Test]
		public void Equalization_and_seat_hours()
		{
			var (spread, deviation) = CallbackListEngine.Equalization(new[] { 0m, 8m, 12m, 24m });
			spread.Should().Be(24m);
			deviation.Should().Be(8.66m);
			CallbackListEngine.Equalization(null).Should().Be((0m, 0m));
			CallbackListEngine.HoursOf(Now, Now.AddHours(7.5)).Should().Be(7.5m);
			CallbackListEngine.HoursOf(Now, Now.AddMinutes(20)).Should().Be(0.33m);
			CallbackListEngine.HoursOf(Now, Now.AddHours(-1)).Should().Be(0m);
		}

		// ---------------------------------------------------------------- b. seniority rotation

		[Test]
		public void Seniority_rotation_is_seeded_most_senior_first_and_moves_only_on_the_move_if_outcomes()
		{
			CallbackListEngine.SeedKey(new DateTime(2005, 6, 1), 10, CallbackSeedSources.MostSeniorFirst)
				.Should().BeLessThan(CallbackListEngine.SeedKey(new DateTime(2005, 6, 1), 50, CallbackSeedSources.MostSeniorFirst), "the lower tie-break comes first inside a date");
			CallbackListEngine.SeedKey(new DateTime(2005, 6, 1), 9999, CallbackSeedSources.MostSeniorFirst)
				.Should().BeLessThan(CallbackListEngine.SeedKey(new DateTime(2005, 6, 2), 0, CallbackSeedSources.MostSeniorFirst), "the date outranks any tie-break");
			CallbackListEngine.SeedKey(null, 9999, CallbackSeedSources.MostSeniorFirst)
				.Should().BeGreaterThan(CallbackListEngine.SeedKey(DateTime.Today, 0, CallbackSeedSources.MostSeniorFirst), "no date is least senior");
			CallbackListEngine.SeedKey(new DateTime(2001, 1, 1), 0, CallbackSeedSources.LeastSeniorFirst)
				.Should().BeGreaterThan(CallbackListEngine.SeedKey(new DateTime(2010, 1, 1), 0, CallbackSeedSources.LeastSeniorFirst));
			CallbackListEngine.SeedKey(new DateTime(1850, 1, 1), -5, CallbackSeedSources.MostSeniorFirst).Should().Be(0, "days and the tie-break are clamped");
			CallbackListEngine.SeedKey(new DateTime(1850, 1, 1), 20000, CallbackSeedSources.MostSeniorFirst).Should().Be(9999, "the tie-break stays inside its date");

			var policy = CallbackListPresets.Get(CallbackListPresets.SeniorityRotation).Policy;
			var seeds = new Dictionary<string, long> { ["S1"] = Seed(2001), ["S2"] = Seed(2005, 50), ["S3"] = Seed(2010), ["S4"] = Seed(2005, 10) };
			var ledger = new Ledger();
			// Joining in any order, BySeniority places each at their seed place.
			foreach (var user in new[] { "S3", "S1", "S2", "S4" })
				ledger.Place(user, seeds[user], CallbackNewMemberPlacements.BySeniority);
			ledger.Fold().Order.Should().Equal("S1", "S4", "S2", "S3");
			Users(Rank(policy, ledger.Fold(), seeds)).Should().Equal("S1", "S4", "S2", "S3");

			ledger.Outcome(policy, CallbackChargeKinds.Offered, "S1", 12m).Moves.Should().BeFalse("being offered is not a move on this list");
			ledger.Outcome(policy, CallbackChargeKinds.Accepted, "S1", 12m).Moves.Should().BeTrue();
			ledger.Fold().Order.Should().Equal("S4", "S2", "S3", "S1");
			ledger.Outcome(policy, CallbackChargeKinds.Declined, "S4", 12m);
			ledger.Outcome(policy, CallbackChargeKinds.ContactError, "S2", 12m).Moves.Should().BeFalse("an unreachable member keeps their place");
			ledger.Outcome(policy, CallbackChargeKinds.NoAnswer, "S3", 12m);
			ledger.Outcome(policy, CallbackChargeKinds.Skipped, "S2", 12m, reason: (int)VacancySkipReasons.OnLeave);

			var fold = ledger.Fold();
			fold.Order.Should().Equal("S2", "S1", "S4", "S3");
			Users(Rank(policy, fold, seeds)).Should().Equal("S2", "S1", "S4", "S3");
			fold.HoursOf("S1").Should().Be(12m, "the preset charges an accept its actual hours");
			fold.HoursOf("S4").Should().Be(0m, "and a refusal none");
			fold.LastChargedOn.Keys.Should().BeEquivalentTo(new[] { "S1", "S4", "S3" }, "only rows that moved or charged hours stamp a member");
		}

		[Test]
		public void New_member_placement_by_seniority_top_bottom_and_average_hours()
		{
			var seeds = new Dictionary<string, long> { ["S1"] = Seed(2001), ["S2"] = Seed(2005), ["S3"] = Seed(2010) };
			Ledger Base()
			{
				var ledger = new Ledger();
				foreach (var seed in seeds)
					ledger.Place(seed.Key, seed.Value);
				return ledger;
			}

			var bySeniority = Base();
			bySeniority.Place("N", Seed(2007), CallbackNewMemberPlacements.BySeniority);
			bySeniority.Fold().Order.Should().Equal("S1", "S2", "N", "S3");

			var top = Base();
			top.Place("N", Seed(2020), CallbackNewMemberPlacements.Top);
			top.Fold().Order.Should().Equal("N", "S1", "S2", "S3");

			var bottom = Base();
			bottom.Place("N", Seed(1990), CallbackNewMemberPlacements.Bottom);
			bottom.Fold().Order.Should().Equal("S1", "S2", "S3", "N");

			var average = Base();
			average.Place("N", Seed(2020), CallbackNewMemberPlacements.AverageHours, 6m);
			average.Fold().Order.Should().Equal(new[] { "S1", "S2", "S3", "N" }, "average hours places at the bottom of the rotation");
			average.Fold().HoursOf("N").Should().Be(6m, "and credits the hours");

			// A second Placed row for a member already on the list changes nothing; a Reseed only moves their seed key.
			var again = Base();
			again.Place("S1", Seed(2020), CallbackNewMemberPlacements.Top);
			again.Fold().Order.Should().Equal("S1", "S2", "S3");
			again.Fold().SeedKeys["S1"].Should().Be(Seed(2001));
			again.Add(CallbackChargeKinds.Placed, "S1", sort: Seed(2020), flags: CallbackChargeFlags.Reseed);
			again.Fold().Order.Should().Equal(new[] { "S1", "S2", "S3" }, "a re-seed waits for the next reset that re-seeds");
			again.Fold().SeedKeys["S1"].Should().Be(Seed(2020));

			// Removal takes the place and the hours; a return is a new placement.
			var removed = Base();
			removed.Add(CallbackChargeKinds.Accepted, "S1", 12m, true);
			removed.Add(CallbackChargeKinds.Removed, "S1");
			removed.Fold().IsPlaced("S1").Should().BeFalse();
			removed.Fold().HoursOf("S1").Should().Be(0m);
			removed.Place("S1", Seed(2001), CallbackNewMemberPlacements.BySeniority);
			removed.Fold().Order.Should().Equal("S1", "S2", "S3");

			// A manual move puts the member at a 1-based place (clamped to the list).
			var moved = Base();
			moved.Add(CallbackChargeKinds.ManualMove, "S3", sort: 1, reason: (int)CallbackOverrideReasons.SupervisorChoice);
			moved.Fold().Order.Should().Equal("S3", "S1", "S2");
			moved.Add(CallbackChargeKinds.ManualMove, "S3", sort: 99, reason: (int)CallbackOverrideReasons.SupervisorChoice);
			moved.Fold().Order.Should().Equal("S1", "S2", "S3");
		}

		[Test]
		public void Seniority_and_static_styles_ignore_moves_and_tiers_come_first_when_used()
		{
			var seeds = new Dictionary<string, long> { ["S1"] = Seed(2001), ["S2"] = Seed(2005), ["S3"] = Seed(2010) };
			var ledger = new Ledger();
			foreach (var user in new[] { "S3", "S1", "S2" })
				ledger.Place(user, seeds[user]);
			ledger.Add(CallbackChargeKinds.Accepted, "S1", 12m, true);

			Users(Rank(new CallbackListPolicy { Style = (int)CallbackListStyles.Seniority }, ledger.Fold(), seeds)).Should().Equal("S1", "S2", "S3");
			Users(Rank(new CallbackListPolicy { Style = (int)CallbackListStyles.Static }, ledger.Fold(), seeds)).Should().Equal("S3", "S2", "S1");

			var tiered = new CallbackListPolicy { Style = (int)CallbackListStyles.Seniority, UseTiers = true };
			var tiers = new Dictionary<string, int> { ["S1"] = 2, ["S2"] = 1, ["S3"] = 1 };
			var ranked = Rank(tiered, ledger.Fold(), seeds, tiers: tiers);
			Users(ranked).Should().Equal("S2", "S3", "S1");
			ranked.Select(e => e.Tier).Should().Equal(1, 1, 2);
			Rank(new CallbackListPolicy { Style = (int)CallbackListStyles.Seniority }, ledger.Fold(), seeds, tiers: tiers).Should().OnlyContain(e => e.Tier == 1,
				"tiers are ignored when the policy does not use them");
			Rank(tiered, ledger.Fold(), seeds, tiers: new Dictionary<string, int> { ["S1"] = 40, ["S2"] = -2, ["S3"] = 1 }).Select(e => e.Tier).Should()
				.BeEquivalentTo(new[] { 1, 1, CallbackListPolicyRules.MaxTier });

			// A member not on the ledger yet ranks after the placed ones on a rotation; duplicates and blanks rank once / never.
			var rotation = new CallbackListPolicy { Style = (int)CallbackListStyles.Rotating };
			var inputs = new List<CallbackRankInput>
			{
				new CallbackRankInput { UserId = "NEW", SeedKey = Seed(1990) }, new CallbackRankInput { UserId = "s2", SeedKey = seeds["S2"] },
				new CallbackRankInput { UserId = "S2", SeedKey = seeds["S2"] }, new CallbackRankInput { UserId = " " }, null,
				new CallbackRankInput { UserId = "S1", SeedKey = seeds["S1"] }
			};
			var rotated = CallbackListEngine.Rank(rotation, ledger.Fold(), inputs);
			rotated.Select(e => e.UserId).Should().Equal("s2", "S1", "NEW");
			rotated.Last().FoldIndex.Should().Be(-1);
		}

		// ---------------------------------------------------------------- b2. seed keys from the seniority source's order

		private static CallbackSeniorityStanding Standing(string user, int position, DateTime? date, int? rank = null) =>
			new CallbackSeniorityStanding { UserId = user, Position = position, SeniorityDate = date, RankPosition = rank };

		private static List<string> ByKey(Dictionary<string, long> keys) => keys.OrderBy(k => k.Value).Select(k => k.Key).ToList();

		[Test]
		public void Seed_keys_are_days_since_1900_with_same_date_ties_in_the_source_order()
		{
			// The source's order (Position) decides a same-date tie (an SM8 tie-break; the interim names, then user id); the input order does not.
			var order = new[]
			{
				Standing("C", 2, new DateTime(2005, 6, 1, 17, 30, 0)), Standing("B", 4, new DateTime(2005, 6, 1)), Standing("D", 1, new DateTime(2001, 1, 1)),
				Standing("A", 3, new DateTime(2005, 6, 1)), Standing("E", 5, new DateTime(2010, 9, 15))
			};

			var keys = CallbackListEngine.SeedKeys(order, false, CallbackSeedSources.MostSeniorFirst);

			keys["D"].Should().Be(36890L * 10000);
			keys["C"].Should().Be(38502L * 10000, "the time of day is dropped");
			keys["A"].Should().Be(38502L * 10000 + 1);
			keys["B"].Should().Be(38502L * 10000 + 2);
			keys["E"].Should().Be(40434L * 10000, "the tie count starts again on the next date");
			ByKey(keys).Should().Equal("D", "C", "A", "B", "E");

			// Duplicates (any case) count once, at their first position; blanks and nulls are dropped.
			var messy = order.Concat(new[] { Standing("c", 6, new DateTime(1950, 1, 1)), Standing(" ", 7, new DateTime(1950, 1, 1)), null }).ToList();
			CallbackListEngine.SeedKeys(messy, false, CallbackSeedSources.MostSeniorFirst).Should().BeEquivalentTo(keys);
			CallbackListEngine.SeedKeys(null, false, CallbackSeedSources.MostSeniorFirst).Should().BeEmpty();
			CallbackListEngine.SeedKeys(order, false, CallbackSeedSources.MostSeniorFirst).ContainsKey("d").Should().BeTrue("user ids match in any case");
		}

		[Test]
		public void Rank_first_groups_by_rank_position_and_no_date_or_no_rank_sorts_last()
		{
			// Rank first: the source orders rank 1 (by date), then rank 2, then members with no rank; without it the date alone counts.
			var rankFirst = new[]
			{
				Standing("X", 1, new DateTime(2015, 1, 1), 1), Standing("Y", 2, new DateTime(2016, 1, 1), 1), Standing("Y2", 3, null, 1),
				Standing("Z", 4, new DateTime(2001, 1, 1), 2), Standing("W", 5, new DateTime(1999, 1, 1))
			};
			var keys = CallbackListEngine.SeedKeys(rankFirst, true, CallbackSeedSources.MostSeniorFirst);

			ByKey(keys).Should().Equal("X", "Y", "Y2", "Z", "W");
			keys["X"].Should().Be((1L * 1000000 + 42003) * 10000);
			keys["Y2"].Should().Be((1L * 1000000 + 999999) * 10000, "no date sorts after every date in its rank");
			keys["W"].Should().Be((9999L * 1000000 + 36159) * 10000, "no rank sorts after every rank");

			var byDate = new[]
			{
				Standing("W", 1, new DateTime(1999, 1, 1)), Standing("Z", 2, new DateTime(2001, 1, 1), 2), Standing("X", 3, new DateTime(2015, 1, 1), 1),
				Standing("Y", 4, new DateTime(2016, 1, 1), 1), Standing("Y2", 5, null, 1)
			};
			var dated = CallbackListEngine.SeedKeys(byDate, false, CallbackSeedSources.MostSeniorFirst);
			ByKey(dated).Should().Equal("W", "Z", "X", "Y", "Y2");
			dated["Z"].Should().Be(36890L * 10000, "without rank first the rank does not count: only the date and the source's order");
			dated["Y2"].Should().Be(999999L * 10000);

			// A source that put a no-date member first still gets it a last-place key: the key is the date, the position only breaks ties.
			var undated = CallbackListEngine.SeedKeys(new[] { Standing("N", 1, null), Standing("M", 2, new DateTime(2020, 1, 1)) }, false,
				CallbackSeedSources.MostSeniorFirst);
			ByKey(undated).Should().Equal("M", "N");
			var clamped = CallbackListEngine.SeedKeys(new[] { Standing("Old", 1, new DateTime(1850, 1, 1)), Standing("Older", 2, new DateTime(1800, 1, 1)) }, false,
				CallbackSeedSources.MostSeniorFirst);
			clamped["Old"].Should().Be(0L, "dates before 1900 clamp to day 0");
			clamped["Older"].Should().Be(1L, "and keep the source's order as a tie");
		}

		[Test]
		public void Least_senior_first_reverses_every_key()
		{
			var order = new[]
			{
				Standing("D", 1, new DateTime(2001, 1, 1)), Standing("C", 2, new DateTime(2005, 6, 1)), Standing("A", 3, new DateTime(2005, 6, 1)),
				Standing("N", 4, null)
			};
			var most = CallbackListEngine.SeedKeys(order, false, CallbackSeedSources.MostSeniorFirst);
			var least = CallbackListEngine.SeedKeys(order, false, CallbackSeedSources.LeastSeniorFirst);

			least.Should().BeEquivalentTo(most.ToDictionary(k => k.Key, k => -k.Value));
			ByKey(least).Should().Equal("N", "A", "C", "D");

			// Ranked through the engine: a seniority list orders by the key, a rotation seeds its placements from it.
			var ranked = CallbackListEngine.Rank(new CallbackListPolicy { Style = (int)CallbackListStyles.Seniority, SeedSource = (int)CallbackSeedSources.LeastSeniorFirst },
				new CallbackFoldResult(), least.Select(k => new CallbackRankInput { UserId = k.Key, SeedKey = k.Value }));
			Users(ranked).Should().Equal("N", "A", "C", "D");
		}

		[Test]
		public void A_member_joining_or_leaving_keeps_the_other_members_keys_except_later_ties_on_the_same_date()
		{
			List<CallbackSeniorityStanding> Order(params (string User, DateTime? Date)[] members) =>
				members.Select((m, i) => Standing(m.User, i + 1, m.Date)).ToList();
			var d2001 = new DateTime(2001, 1, 1);
			var d2005 = new DateTime(2005, 6, 1);
			var d2010 = new DateTime(2010, 9, 15);
			var before = CallbackListEngine.SeedKeys(Order(("A", d2001), ("B", d2005), ("C", d2005), ("D", d2010)), false, CallbackSeedSources.MostSeniorFirst);

			// A joiner on a date of their own, or last among a date's ties, moves nobody's key.
			var otherDate = CallbackListEngine.SeedKeys(Order(("A", d2001), ("B", d2005), ("C", d2005), ("J", new DateTime(2008, 1, 1)), ("D", d2010)), false,
				CallbackSeedSources.MostSeniorFirst);
			otherDate.Where(k => k.Key != "J").Should().BeEquivalentTo(before);
			var lastTie = CallbackListEngine.SeedKeys(Order(("A", d2001), ("B", d2005), ("C", d2005), ("K", d2005), ("D", d2010)), false,
				CallbackSeedSources.MostSeniorFirst);
			lastTie.Where(k => k.Key != "K").Should().BeEquivalentTo(before);
			lastTie["K"].Should().Be(before["C"] + 1);
			var noDate = CallbackListEngine.SeedKeys(Order(("A", d2001), ("B", d2005), ("C", d2005), ("D", d2010), ("N", null)), false,
				CallbackSeedSources.MostSeniorFirst);
			noDate.Where(k => k.Key != "N").Should().BeEquivalentTo(before);

			// A joiner placed ahead of same-date members shifts their tie count by one: the keys change, their order does not (the ledger sync
			// then re-seeds them, effective at the next reset that re-seeds). Members on other dates keep their keys.
			var midTie = CallbackListEngine.SeedKeys(Order(("A", d2001), ("L", d2005), ("B", d2005), ("C", d2005), ("D", d2010)), false,
				CallbackSeedSources.MostSeniorFirst);
			midTie["A"].Should().Be(before["A"]);
			midTie["D"].Should().Be(before["D"]);
			midTie["L"].Should().Be(before["B"]);
			midTie["B"].Should().Be(before["B"] + 1);
			midTie["C"].Should().Be(before["C"] + 1);
			ByKey(midTie).Should().Equal("A", "L", "B", "C", "D");

			// A leaver: the same, the other way.
			var left = CallbackListEngine.SeedKeys(Order(("A", d2001), ("C", d2005), ("D", d2010)), false, CallbackSeedSources.MostSeniorFirst);
			left["A"].Should().Be(before["A"]);
			left["D"].Should().Be(before["D"]);
			left["C"].Should().Be(before["B"]);
		}

		// ---------------------------------------------------------------- c. resets and corrections

		[Test]
		public void A_reset_zeroes_hours_and_keeps_the_rotation_or_reseeds_it()
		{
			var policy = new CallbackListPolicy { Style = (int)CallbackListStyles.Rotating, MoveIf = (int)CallbackMoveOutcomes.Accepted };
			var seeds = new Dictionary<string, long> { ["S1"] = Seed(2001), ["S2"] = Seed(2005), ["S3"] = Seed(2010) };
			Ledger Rotated()
			{
				var ledger = new Ledger();
				foreach (var seed in seeds)
					ledger.Place(seed.Key, seed.Value);
				ledger.Outcome(policy, CallbackChargeKinds.Accepted, "S1", 12m);
				ledger.Outcome(policy, CallbackChargeKinds.Accepted, "S2", 6m);
				return ledger;
			}

			var keep = Rotated();
			keep.Fold().Order.Should().Equal("S3", "S1", "S2");
			var reset = keep.Reset(keepOrder: true);
			var kept = keep.Fold();
			kept.Order.Should().Equal("S3", "S1", "S2");
			kept.Hours.Should().BeEmpty();
			kept.AcceptedHours.Should().BeEmpty();
			kept.PeriodStartedOn.Should().Be(reset.OccurredUtc);
			kept.SeedKeys.Should().HaveCount(3, "seed keys outlive a reset");

			var reseed = Rotated();
			reseed.Reset(keepOrder: false);
			reseed.Fold().Order.Should().Equal("S1", "S2", "S3");

			// A seniority correction (re-seed) takes effect at the next reset that re-seeds.
			var corrected = Rotated();
			corrected.Add(CallbackChargeKinds.Placed, "S3", sort: Seed(1995), flags: CallbackChargeFlags.Reseed);
			corrected.Fold().Order.Should().Equal("S3", "S1", "S2");
			corrected.Reset(keepOrder: false);
			corrected.Fold().Order.Should().Equal("S3", "S1", "S2");
			corrected.Outcome(policy, CallbackChargeKinds.Accepted, "S3", 8m);
			corrected.Fold().Order.Should().Equal("S1", "S2", "S3");
			corrected.Fold().HoursOf("S3").Should().Be(8m, "only this period's hours count");
		}

		[Test]
		public void Corrections_apply_at_the_corrected_row_and_never_leak_hours_across_a_reset()
		{
			var policy = CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy;
			var seeds = new Dictionary<string, long> { ["A"] = Seed(2001), ["B"] = Seed(2003), ["C"] = Seed(2005) };
			var ledger = new Ledger();
			foreach (var seed in seeds)
				ledger.Place(seed.Key, seed.Value);
			var accept = ledger.Outcome(policy, CallbackChargeKinds.Accepted, "A", 12m);
			var refusal = ledger.Outcome(policy, CallbackChargeKinds.Declined, "B", 8m, 24m);
			ledger.Fold().Order.Should().Equal("C", "A", "B");

			// Void: the row counts for nothing (no move, no hours). Delta: the row's hours change where it stands; corrections add up.
			var voided = ledger.Void(accept);
			ledger.Adjust(refusal, -8m);
			ledger.Adjust(refusal, -4m);
			var fold = ledger.Fold();
			fold.Order.Should().Equal("A", "C", "B");
			fold.HoursOf("A").Should().Be(0m);
			fold.AcceptedHoursOf("A").Should().Be(0m);
			fold.HoursOf("B").Should().Be(12m);
			fold.LastChargedOn.Should().NotContainKey("A");
			ledger.Fold(voided.Sequence - 1).HoursOf("A").Should().Be(12m, "a fold up to a sequence ignores later corrections");
			Users(Rank(policy, fold, seeds)).Should().Equal("A", "C", "B");

			// A reset starts the period; a correction of last period's row (appended now) changes last period only.
			ledger.Reset(keepOrder: true);
			ledger.Outcome(policy, CallbackChargeKinds.Accepted, "C", 10m);
			ledger.Adjust(refusal, 6m);
			var after = ledger.Fold();
			after.HoursOf("B").Should().Be(0m, "the corrected row is before the reset: its hours stay in that period");
			after.HoursOf("C").Should().Be(10m);
			Users(Rank(policy, after, seeds)).Should().Equal("A", "B", "C");

			// A correction of a row in this period applies here.
			var late = ledger.Outcome(policy, CallbackChargeKinds.Declined, "A", 12m, 12m);
			ledger.Fold().HoursOf("A").Should().Be(12m);
			ledger.Void(late);
			ledger.Fold().HoursOf("A").Should().Be(0m);
			ledger.Fold().Order.Should().Equal(new[] { "A", "B", "C" }, "the void undoes this period's move as well");
		}

		// ---------------------------------------------------------------- d. forced hire

		[Test]
		public void Forced_hire_charges_no_hours_by_default_and_moves_only_when_the_policy_says_so()
		{
			CallbackListEngine.ChargeFor(new CallbackListPolicy(), CallbackChargeKinds.ForcedHire, 12m, 12m).Should().Be((false, 0m));
			var holdover = CallbackListPresets.Get(CallbackListPresets.HoldoverOrder).Policy;
			CallbackListEngine.ChargeFor(holdover, CallbackChargeKinds.ForcedHire, 12m, 12m).Should().Be((true, 0m));
			CallbackListEngine.ChargeFor(new CallbackListPolicy { ForcedHireHours = (int)CallbackHoursCharges.Actual }, CallbackChargeKinds.ForcedHire, 12m, 24m)
				.Should().Be((false, 12m));

			// The holdover order: least senior first; being forced sends the member to the bottom, with no hours.
			var seeds = new Dictionary<string, long>
			{
				["S1"] = Seed(2001, seed: CallbackSeedSources.LeastSeniorFirst), ["S2"] = Seed(2005, seed: CallbackSeedSources.LeastSeniorFirst),
				["S3"] = Seed(2010, seed: CallbackSeedSources.LeastSeniorFirst)
			};
			var ledger = new Ledger();
			foreach (var seed in seeds.OrderBy(s => s.Value))
				ledger.Place(seed.Key, seed.Value);
			Users(Rank(holdover, ledger.Fold(), seeds)).Should().Equal("S3", "S2", "S1");
			ledger.Outcome(holdover, CallbackChargeKinds.ForcedHire, "S3", 12m);
			var fold = ledger.Fold();
			Users(Rank(holdover, fold, seeds)).Should().Equal("S2", "S1", "S3");
			fold.HoursOf("S3").Should().Be(0m);
			fold.LastChargedOn.Should().ContainKey("S3");

			// Forced hire straight by inverse seniority: nobody moves.
			var inverse = CallbackListPresets.Get(CallbackListPresets.InverseSeniorityForcedHire).Policy;
			var still = new Ledger();
			foreach (var seed in seeds.OrderBy(s => s.Value))
				still.Place(seed.Key, seed.Value);
			still.Outcome(inverse, CallbackChargeKinds.ForcedHire, "S3", 12m).Moves.Should().BeFalse();
			Users(Rank(inverse, still.Fold(), seeds)).Should().Equal("S3", "S2", "S1");
			still.Fold().HoursOf("S3").Should().Be(0m);
		}

		// ---------------------------------------------------------------- e. fairness property

		[Test]
		public void Fairness_holds_for_random_lists_and_campaigns_and_a_silent_skip_is_found()
		{
			var random = new Random(20261208);
			var styles = Enum.GetValues(typeof(CallbackListStyles)).Cast<int>().ToArray();
			var history = new[]
			{
				CallbackChargeKinds.Offered, CallbackChargeKinds.Accepted, CallbackChargeKinds.Declined, CallbackChargeKinds.NoAnswer,
				CallbackChargeKinds.ContactError, CallbackChargeKinds.ForcedHire, CallbackChargeKinds.Skipped, CallbackChargeKinds.Bypassed
			};
			int winners = 0, silentSkipsFound = 0;
			for (var iteration = 0; iteration < 600; iteration++)
			{
				var policy = new CallbackListPolicy
				{
					Style = styles[random.Next(styles.Length)],
					SeedSource = random.Next(2),
					UseTiers = random.Next(3) == 0,
					HoursBasis = random.Next(2),
					MoveIf = random.Next(64),
					AcceptedHours = random.Next(2),
					DeclinedHours = random.Next(3),
					NoAnswerHours = random.Next(3),
					ContactErrorHours = random.Next(3),
					ForcedHireHours = random.Next(3)
				};
				var members = Enumerable.Range(0, random.Next(2, 16)).Select(i => new CallbackRankInput
				{
					UserId = $"m{iteration}-{i:00}",
					SeedKey = CallbackListEngine.SeedKey(random.Next(6) == 0 ? (DateTime?)null : new DateTime(1990, 1, 1).AddDays(random.Next(12000)), random.Next(0, 100),
						(CallbackSeedSources)policy.SeedSource),
					Tier = random.Next(1, 4),
					WorkedHours = random.Next(0, 40)
				}).ToList();

				var ledger = new Ledger();
				foreach (var member in members.OrderBy(_ => random.Next()))
					ledger.Place(member.UserId, member.SeedKey, (CallbackNewMemberPlacements)random.Next(4), random.Next(3) == 0 ? random.Next(0, 20) : 0m);
				for (var h = random.Next(0, 40); h > 0; h--)
				{
					var user = members[random.Next(members.Count)].UserId;
					switch (random.Next(12))
					{
						case 0:
							ledger.Reset(random.Next(2) == 0);
							break;
						case 1:
							var target = ledger.Rows.Where(r => r.Kind != (int)CallbackChargeKinds.Correction && r.Kind != (int)CallbackChargeKinds.Reset).ToList();
							var row = target[random.Next(target.Count)];
							if (random.Next(2) == 0)
								ledger.Void(row);
							else
								ledger.Adjust(row, random.Next(-3, 6));
							break;
						case 2:
							ledger.Add(CallbackChargeKinds.ManualMove, user, sort: random.Next(1, members.Count + 1), reason: (int)CallbackOverrideReasons.SupervisorChoice);
							break;
						default:
							ledger.Outcome(policy, history[random.Next(history.Length)], user, random.Next(4, 25), random.Next(4, 25), random.Next(1, 9));
							break;
					}
				}

				var fold = ledger.Fold();
				var eligible = members.Where(_ => random.Next(8) != 0).ToList();
				var ranked = CallbackListEngine.Rank(policy, fold, eligible);
				ranked.Select(e => e.Position).Should().Equal(Enumerable.Range(1, ranked.Count));
				Users(CallbackListEngine.Rank(policy, fold, eligible.OrderBy(_ => random.Next()))).Should().Equal(Users(ranked), "the ranking is a total order");

				// The evidence: a sealed snapshot that replays intact against the ledger it read.
				var list = new CallbackList { DepartmentId = 7, CallbackListId = 1, Version = 1 + random.Next(5) };
				var snapshot = CallbackSnapshots.Build(list, policy, ranked, CallbackSnapshotPurposes.CampaignStart, fold.TailSequence, Now.AddTicks(random.Next()), "admin",
					900, 5000 + iteration);
				CallbackSnapshots.Replay(snapshot, ledger.Rows).IsIntact.Should().BeTrue();

				// The campaign, in rank order: each member is offered (and answers), skipped with a reason or bypassed with a reason, until an accept.
				var campaign = new List<CallbackListCharge>();
				string winner = null;
				foreach (var entry in ranked)
				{
					var roll = random.Next(12);
					if (roll == 0)
						campaign.Add(ledger.Outcome(policy, CallbackChargeKinds.Skipped, entry.UserId, 12m, reason: random.Next(1, 10)));
					else if (roll == 1)
						campaign.Add(ledger.Outcome(policy, CallbackChargeKinds.Bypassed, entry.UserId, 12m, reason: random.Next(1, 6)));
					else
					{
						campaign.Add(ledger.Outcome(policy, CallbackChargeKinds.Offered, entry.UserId, 12m));
						var answer = roll switch
						{
							2 or 3 => CallbackChargeKinds.Declined,
							4 => CallbackChargeKinds.NoAnswer,
							5 => CallbackChargeKinds.ContactError,
							6 => CallbackChargeKinds.Offered,
							_ => CallbackChargeKinds.Accepted
						};
						if (answer != CallbackChargeKinds.Offered)
							campaign.Add(ledger.Outcome(policy, answer, entry.UserId, 12m, 12m));
						if (answer == CallbackChargeKinds.Accepted)
						{
							winner = entry.UserId;
							break;
						}
					}
				}

				CallbackFairness.Check(ranked, campaign, winner).Should().BeEmpty();
				CallbackSnapshots.Replay(snapshot, ledger.Rows).LedgerMatches.Should().BeTrue("rows appended after the snapshot do not change what it read");
				if (winner == null)
					continue;
				winners++;
				CallbackFairness.Check(ranked, campaign, "someone-from-another-list").Should().BeEmpty("a seat filled from outside the snapshot has no gap here");

				var position = ranked.Single(e => e.UserId == winner).Position;
				var above = ranked.Where(e => e.Position < position).ToList();
				if (above.Count == 0)
					continue;
				var silent = above[random.Next(above.Count)];
				var tampered = campaign.Where(r => r.UserId != silent.UserId).ToList();
				var gaps = CallbackFairness.Check(ranked, tampered, winner);
				gaps.Should().ContainSingle();
				gaps[0].UserId.Should().Be(silent.UserId);
				gaps[0].Position.Should().Be(silent.Position);
				CallbackFairness.Check(ranked, tampered.Concat(new[]
					{
						new CallbackListCharge { UserId = silent.UserId, Kind = (int)CallbackChargeKinds.Skipped, ReasonCode = 0 },
						new CallbackListCharge { UserId = silent.UserId, Kind = (int)CallbackChargeKinds.Bypassed },
						new CallbackListCharge { UserId = silent.UserId, Kind = (int)CallbackChargeKinds.Placed, ReasonCode = 2 },
						new CallbackListCharge { UserId = silent.UserId, Kind = (int)CallbackChargeKinds.ForcedHire }
					}), winner)
					.Select(g => g.UserId).Should().Equal(new[] { silent.UserId }, "a skip without a reason (or a non-offer row) explains nothing");
				silentSkipsFound++;
			}
			winners.Should().BeGreaterThan(300);
			silentSkipsFound.Should().BeGreaterThan(150);
		}

		// ---------------------------------------------------------------- f. snapshots and replay

		private static (CallbackList List, CallbackListPolicy Policy, Ledger Ledger, List<CallbackRankedEntry> Ranked, CallbackListSnapshot Snapshot) Sealed()
		{
			var policy = CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy;
			var seeds = new Dictionary<string, long> { ["A"] = Seed(2001), ["B"] = Seed(2003), ["C"] = Seed(2005) };
			var ledger = new Ledger();
			foreach (var seed in seeds)
				ledger.Place(seed.Key, seed.Value);
			ledger.Outcome(policy, CallbackChargeKinds.Accepted, "A", 12m);
			ledger.Outcome(policy, CallbackChargeKinds.Declined, "B", 8m, 24m);
			ledger.Add(CallbackChargeKinds.Accepted, "Z", 99m, true, listId: 2);
			var list = new CallbackList { DepartmentId = 7, CallbackListId = 1, Version = 3 };
			var fold = ledger.Fold();
			var ranked = Rank(policy, fold, seeds);
			var snapshot = CallbackSnapshots.Build(list, policy, ranked, CallbackSnapshotPurposes.CampaignStart, fold.TailSequence, Now.AddTicks(12345), "admin", 40, 41);
			return (list, policy, ledger, ranked, snapshot);
		}

		[Test]
		public void A_snapshot_replays_intact_and_its_content_is_sealed_to_the_millisecond()
		{
			var (_, policy, ledger, ranked, snapshot) = Sealed();

			snapshot.TakenOn.Should().Be(Now.AddMilliseconds(1), "12345 ticks is 1.2345 ms: the sub-millisecond part is dropped");
			snapshot.ListVersion.Should().Be(3);
			snapshot.Policy.Should().Be(policy.ToJson());
			snapshot.Hash.Should().MatchRegex("^[0-9a-f]{64}$");
			var replay = CallbackSnapshots.Replay(snapshot, ledger.Rows);
			replay.HashMatches.Should().BeTrue();
			replay.OrderMatches.Should().BeTrue();
			replay.LedgerMatches.Should().BeTrue("rows of another list are not this list's ledger");
			replay.IsIntact.Should().BeTrue();
			replay.Mismatched.Should().BeEmpty();
			Users(replay.Entries).Should().Equal(Users(ranked));
			replay.Policy.Style.Should().Be(policy.Style);
			CallbackSnapshots.Replay(snapshot).LedgerMatches.Should().BeNull("the ledger was not read");
			CallbackSnapshots.Replay(snapshot).IsIntact.Should().BeTrue();
			CallbackSnapshots.Replay(null).IsIntact.Should().BeFalse();

			// A read back from the database: another kind, sub-millisecond ticks dropped, names not stored.
			var readBack = new CallbackListSnapshot
			{
				DepartmentId = snapshot.DepartmentId, CallbackListId = snapshot.CallbackListId, ListVersion = snapshot.ListVersion, Purpose = snapshot.Purpose,
				StaffingVacancyId = snapshot.StaffingVacancyId, VacancyCampaignId = snapshot.VacancyCampaignId, ChargeSequence = snapshot.ChargeSequence,
				Entries = snapshot.Entries, Policy = snapshot.Policy, TakenOn = DateTime.SpecifyKind(snapshot.TakenOn, DateTimeKind.Utc), TakenByUserId = snapshot.TakenByUserId,
				Hash = snapshot.Hash
			};
			CallbackSnapshots.Replay(readBack, ledger.Rows).IsIntact.Should().BeTrue();
			snapshot.Entries.Should().NotContain("\"Name\"");

			// The ledger grows after the snapshot: the replay still reads only what the snapshot read.
			ledger.Add(CallbackChargeKinds.Accepted, "C", 40m, true);
			ledger.Reset(keepOrder: false);
			CallbackSnapshots.Replay(snapshot, ledger.Rows).LedgerMatches.Should().BeTrue();
		}

		[Test]
		public void Tampered_entries_policy_hash_or_ledger_are_detected()
		{
			var (_, _, ledger, _, snapshot) = Sealed();
			CallbackListSnapshot Copy() => FakeRows<CallbackListSnapshot>.Copy(snapshot);

			var entries = Copy();
			entries.Entries = entries.Entries.Replace("\"c\":24.0", "\"c\":2.0");
			entries.Entries.Should().NotBe(snapshot.Entries);
			CallbackSnapshots.Replay(entries).HashMatches.Should().BeFalse();

			// Rewriting both the order and the hash still fails the re-rank: the stored inputs do not give the stored places.
			var reordered = Copy();
			var stored = CallbackSnapshots.ReadEntries(reordered.Entries);
			(stored[0].Position, stored[2].Position) = (stored[2].Position, stored[0].Position);
			reordered.Entries = CallbackSnapshots.SerializeEntries(stored);
			reordered.Hash = CallbackSnapshots.ComputeHash(reordered);
			var replay = CallbackSnapshots.Replay(reordered);
			replay.HashMatches.Should().BeTrue();
			replay.OrderMatches.Should().BeFalse();
			replay.Mismatched.Should().BeEquivalentTo(stored[0].UserId, stored[2].UserId);
			replay.IsIntact.Should().BeFalse();

			var policy = Copy();
			policy.Policy = CallbackListPolicy.FromJson(policy.Policy).Also(p => p.Style = (int)CallbackListStyles.Seniority).ToJson();
			CallbackSnapshots.Replay(policy).HashMatches.Should().BeFalse();
			policy.Hash = CallbackSnapshots.ComputeHash(policy);
			CallbackSnapshots.Replay(policy).OrderMatches.Should().BeFalse("the same inputs under another ordering give other places");

			var hash = Copy();
			hash.Hash = new string('0', 64);
			CallbackSnapshots.Replay(hash).HashMatches.Should().BeFalse();
			var taken = Copy();
			taken.TakenOn = taken.TakenOn.AddMilliseconds(1);
			CallbackSnapshots.Replay(taken).HashMatches.Should().BeFalse();
			var vacancy = Copy();
			vacancy.StaffingVacancyId = 99;
			CallbackSnapshots.Replay(vacancy).HashMatches.Should().BeFalse();

			// A ledger row before the snapshot changed afterwards: the fold no longer gives the stored hours.
			var rows = ledger.Rows.Select(FakeRows<CallbackListCharge>.Copy).ToList();
			rows.Single(r => r.UserId == "B" && r.Kind == (int)CallbackChargeKinds.Declined).Hours = 8m;
			var changed = CallbackSnapshots.Replay(snapshot, rows);
			changed.HashMatches.Should().BeTrue();
			changed.LedgerMatches.Should().BeFalse();
			changed.Mismatched.Should().Equal("B");
			CallbackSnapshots.Replay(snapshot, ledger.Rows.Where(r => r.UserId != "A")).LedgerMatches.Should().BeFalse("a removed row moves places");
			CallbackSnapshots.ReadEntries("not json").Should().BeEmpty();
			CallbackSnapshots.ReadEntries(null).Should().BeEmpty();
		}

		// ---------------------------------------------------------------- g. the charge ledger's hash chain

		private static List<CallbackListCharge> Chain(int count, int departmentId = 7)
		{
			var rows = new List<CallbackListCharge>();
			CallbackListCharge tail = null;
			for (var i = 1; i <= count; i++)
			{
				var row = new CallbackListCharge
				{
					DepartmentId = departmentId, CallbackListId = 1, ListVersion = 1, UserId = "m" + i, Kind = (int)CallbackChargeKinds.Declined, Moves = true,
					Hours = 1.005m * i, OccurredUtc = Now.AddMinutes(i).AddTicks(4321), ReasonCode = i % 2 == 0 ? 1 : (int?)null
				};
				CallbackChargeChain.Link(row, tail);
				rows.Add(row);
				tail = row;
			}
			return rows;
		}

		[Test]
		public void The_chain_links_rows_and_finds_a_changed_row_a_gap_and_a_broken_link()
		{
			var rows = Chain(6);
			rows.Select(r => r.Sequence).Should().Equal(1L, 2L, 3L, 4L, 5L, 6L);
			rows[0].PreviousHash.Should().Be(CallbackChargeChain.Genesis);
			rows[1].PreviousHash.Should().Be(rows[0].Hash);
			rows[0].Hours.Should().Be(1.01m, "hours are linked at two places");
			rows[0].OccurredUtc.Ticks.Should().Be(Now.AddMinutes(1).Ticks, "the instant is linked to the millisecond");
			CallbackChargeChain.VerifySegment(rows, 7, 0, CallbackChargeChain.Genesis, out var tailSequence, out var tailHash).Should().BeNull();
			tailSequence.Should().Be(6);
			tailHash.Should().Be(rows[5].Hash);

			List<CallbackListCharge> Copy() => rows.Select(FakeRows<CallbackListCharge>.Copy).ToList();
			var changed = Copy();
			changed[2].Hours = 0m;
			CallbackChargeChain.VerifySegment(changed, 7, 0, CallbackChargeChain.Genesis, out _, out _).Should().Be(3);
			var gap = Copy();
			gap.RemoveAt(3);
			CallbackChargeChain.VerifySegment(gap, 7, 0, CallbackChargeChain.Genesis, out _, out _).Should().Be(4);
			var relinked = Copy();
			relinked[4].PreviousHash = new string('a', 64);
			relinked[4].Hash = CallbackChargeChain.ComputeHash(relinked[4]);
			CallbackChargeChain.VerifySegment(relinked, 7, 0, CallbackChargeChain.Genesis, out _, out _).Should().Be(5, "a row re-hashed onto another link");
			CallbackChargeChain.VerifySegment(rows, 8, 0, CallbackChargeChain.Genesis, out _, out _).Should().Be(1, "another department's chain");
			CallbackChargeChain.VerifySegment(rows.Skip(2), 7, rows[1].Sequence, rows[1].Hash, out _, out _).Should().BeNull("a page continues from its anchor");
		}

		[Test]
		public void Pages_verify_against_the_checkpoint_and_a_chain_shorter_than_it_is_a_break()
		{
			var rows = Chain(6);
			VacancyChainVerdict Fresh() => new VacancyChainVerdict { TailSequence = 0, TailHash = CallbackChargeChain.Genesis };

			var verdict = Fresh();
			var checkpoint = new CallbackChargeChainCheckpoint { DepartmentId = 7, Sequence = 4, Hash = rows[3].Hash };
			CallbackChargeChain.VerifyPage(7, rows.Take(3).ToList(), checkpoint, verdict).Should().BeTrue();
			CallbackChargeChain.VerifyPage(7, rows.Skip(3).ToList(), checkpoint, verdict).Should().BeTrue();
			CallbackChargeChain.VerifyPage(7, new List<CallbackListCharge>(), checkpoint, verdict).Should().BeTrue();
			CallbackChargeChain.FinishVerify(verdict, checkpoint).IsBroken.Should().BeFalse();
			verdict.RowsChecked.Should().Be(6);
			verdict.TailSequence.Should().Be(6);

			// A tail re-written consistently (each hash recomputed) still differs from the checkpoint's mark.
			var forged = Chain(6);
			forged[3].UserId = "forged";
			CallbackChargeChain.Link(forged[3], forged[2]);
			CallbackChargeChain.Link(forged[4], forged[3]);
			CallbackChargeChain.Link(forged[5], forged[4]);
			CallbackChargeChain.VerifySegment(forged, 7, 0, CallbackChargeChain.Genesis, out _, out _).Should().BeNull();
			var marked = Fresh();
			CallbackChargeChain.VerifyPage(7, forged, checkpoint, marked).Should().BeFalse();
			marked.BrokenAtSequence.Should().Be(4);
			CallbackChargeChain.VerifyPage(7, rows, checkpoint, marked).Should().BeFalse("a broken verdict stays broken");

			var shortened = Fresh();
			CallbackChargeChain.VerifyPage(7, rows.Take(5).ToList(), new CallbackChargeChainCheckpoint { Sequence = 6, Hash = rows[5].Hash }, shortened).Should().BeTrue();
			CallbackChargeChain.FinishVerify(shortened, new CallbackChargeChainCheckpoint { Sequence = 6, Hash = rows[5].Hash }).BrokenAtSequence.Should().Be(6);

			var bad = Fresh();
			var tampered = rows.Select(FakeRows<CallbackListCharge>.Copy).ToList();
			tampered[1].ActorUserId = "edited";
			CallbackChargeChain.VerifyPage(7, tampered, null, bad).Should().BeFalse();
			bad.BrokenAtSequence.Should().Be(2);
		}

		// ---------------------------------------------------------------- h. policy validation

		[Test]
		public void Every_preset_validates_clean_and_round_trips_its_json()
		{
			CallbackListPresets.All.Select(p => p.Key).Should().BeEquivalentTo(CallbackListPresets.LowestHours, CallbackListPresets.SeniorityRotation,
				CallbackListPresets.HoldoverOrder, CallbackListPresets.InverseSeniorityForcedHire, CallbackListPresets.OvertimePosting);
			foreach (var preset in CallbackListPresets.All)
			{
				CallbackListPolicyRules.Validate(preset.Policy).Should().BeEmpty(preset.Key);
				CallbackListPolicy.FromJson(preset.Policy.ToJson()).ToJson().Should().Be(preset.Policy.ToJson(), preset.Key);
			}
			CallbackListPresets.Get("LOWEST-HOURS").Key.Should().Be(CallbackListPresets.LowestHours);
			CallbackListPresets.Get("nope").Should().BeNull();
			CallbackListPresets.Get(CallbackListPresets.OvertimePosting).Policy.CampaignMode.Should().Be((int)VacancyCampaignModes.Posting);
			CallbackListPolicyRules.Validate(new CallbackListPolicy()).Should().BeEmpty("the defaults are a valid rotation");

			var json = new CallbackListPolicy { RoleIds = { 5, 3, 5 }, GroupIds = null, Fallback = { null, new CallbackFallbackStep { Kind = 1 } } }.ToJson();
			var read = CallbackListPolicy.FromJson(json);
			read.RoleIds.Should().Equal(3, 5);
			read.GroupIds.Should().BeEmpty();
			read.Fallback.Should().ContainSingle();
			CallbackListPolicy.FromJson("{ not json").Style.Should().Be(0);
			CallbackListPolicy.FromJson(null).MoveIf.Should().Be((int)(CallbackMoveOutcomes.Accepted | CallbackMoveOutcomes.Declined));
		}

		[TestCase(nameof(CallbackListPolicy.Style), 9, CallbackPolicyErrors.UnknownStyle)]
		[TestCase(nameof(CallbackListPolicy.SeedSource), 4, CallbackPolicyErrors.UnknownSeed)]
		[TestCase(nameof(CallbackListPolicy.FillKinds), 0, CallbackPolicyErrors.NoFillKind)]
		[TestCase(nameof(CallbackListPolicy.FillKinds), 4, CallbackPolicyErrors.NoFillKind)]
		[TestCase(nameof(CallbackListPolicy.HoursBasis), 2, CallbackPolicyErrors.UnknownHoursBasis)]
		[TestCase(nameof(CallbackListPolicy.AcceptedHours), 3, CallbackPolicyErrors.UnknownHoursCharge)]
		[TestCase(nameof(CallbackListPolicy.DeclinedHours), -1, CallbackPolicyErrors.UnknownHoursCharge)]
		[TestCase(nameof(CallbackListPolicy.ForcedHireHours), 7, CallbackPolicyErrors.UnknownHoursCharge)]
		[TestCase(nameof(CallbackListPolicy.ResetSchedule), 3, CallbackPolicyErrors.UnknownReset)]
		[TestCase(nameof(CallbackListPolicy.NewMemberPlacement), 4, CallbackPolicyErrors.UnknownPlacement)]
		[TestCase(nameof(CallbackListPolicy.NewMemberPlacement), 3, CallbackPolicyErrors.AverageHoursNeedsHoursList)]
		[TestCase(nameof(CallbackListPolicy.ProbationDays), -1, CallbackPolicyErrors.ProbationOutOfRange)]
		[TestCase(nameof(CallbackListPolicy.ProbationDays), 3651, CallbackPolicyErrors.ProbationOutOfRange)]
		[TestCase(nameof(CallbackListPolicy.EscalationMode), 3, CallbackPolicyErrors.UnknownEscalation)]
		[TestCase(nameof(CallbackListPolicy.EscalationLeadHours), 337, CallbackPolicyErrors.EscalationLeadOutOfRange)]
		[TestCase(nameof(CallbackListPolicy.EscalationLeadHours), -1, CallbackPolicyErrors.EscalationLeadOutOfRange)]
		[TestCase(nameof(CallbackListPolicy.CampaignMode), 0, CallbackPolicyErrors.UnknownCampaignMode)]
		[TestCase(nameof(CallbackListPolicy.CampaignMode), 3, CallbackPolicyErrors.UnknownCampaignMode)]
		[TestCase(nameof(CallbackListPolicy.PostingMinutes), 14, CallbackPolicyErrors.PostingMinutesOutOfRange)]
		[TestCase(nameof(CallbackListPolicy.PostingMinutes), 10081, CallbackPolicyErrors.PostingMinutesOutOfRange)]
		public void One_bad_value_gives_its_code(string property, int value, CallbackPolicyErrors expected)
		{
			var policy = new CallbackListPolicy();
			typeof(CallbackListPolicy).GetProperty(property).SetValue(policy, value);

			var errors = CallbackListPolicyRules.Validate(policy);

			if (property == nameof(CallbackListPolicy.EscalationMode))
				errors.Should().BeEquivalentTo(new[] { expected, CallbackPolicyErrors.EscalationNeedsMandatoryList }, "an unknown mode is not None either");
			else
				errors.Should().Equal(expected);
		}

		[Test]
		public void Reset_months_fallback_chains_and_escalation_need_their_parts()
		{
			CallbackListPolicyRules.Validate(null).Should().Equal(CallbackPolicyErrors.UnknownStyle);
			CallbackListPolicyRules.Validate(new CallbackListPolicy { ResetSchedule = (int)CallbackResetSchedules.Yearly, ResetMonth = 13 })
				.Should().Equal(CallbackPolicyErrors.ResetMonthOutOfRange);
			CallbackListPolicyRules.Validate(new CallbackListPolicy { ResetSchedule = (int)CallbackResetSchedules.Monthly, ResetMonth = 0 })
				.Should().BeEmpty("the month only matters to yearly resets");
			CallbackListPolicyRules.Validate(new CallbackListPolicy { Style = (int)CallbackListStyles.HoursBased, NewMemberPlacement = (int)CallbackNewMemberPlacements.AverageHours })
				.Should().BeEmpty();

			CallbackFallbackStep Step(CallbackFallbackKinds kind, int? listId = null) => new CallbackFallbackStep { Kind = (int)kind, CallbackListId = listId };
			CallbackListPolicy With(params CallbackFallbackStep[] steps) => new CallbackListPolicy { Fallback = steps.ToList(), FillKinds = (int)CallbackFillKinds.Voluntary };

			CallbackListPolicyRules.Validate(With(Step(CallbackFallbackKinds.NextList))).Should().Equal(CallbackPolicyErrors.FallbackListMissing);
			CallbackListPolicyRules.Validate(With(Step(CallbackFallbackKinds.NextList, 0))).Should().Equal(CallbackPolicyErrors.FallbackListMissing);
			CallbackListPolicyRules.Validate(With(Step(CallbackFallbackKinds.NextList, 12)), 12).Should().Equal(CallbackPolicyErrors.FallbackLoopsToItself);
			CallbackListPolicyRules.Validate(With(Step(CallbackFallbackKinds.NextList, 12))).Should().BeEmpty("a new list has no id to loop to");
			CallbackListPolicyRules.Validate(With(new CallbackFallbackStep { Kind = 9 })).Should().Equal(CallbackPolicyErrors.UnknownFallback);
			CallbackListPolicyRules.Validate(With(Step(CallbackFallbackKinds.OncomingShiftList), Step(CallbackFallbackKinds.NextList, 3))).Should().BeEmpty();

			// A forced hire step must be last and needs a mandatory list (or the list itself ranking mandatory fills).
			var forced = With(Step(CallbackFallbackKinds.ForcedHire), Step(CallbackFallbackKinds.NextList, 3));
			CallbackListPolicyRules.Validate(forced).Should().BeEquivalentTo(new[] { CallbackPolicyErrors.ForcedHireNotLast, CallbackPolicyErrors.EscalationNeedsMandatoryList });
			forced.MandatoryListId = 4;
			CallbackListPolicyRules.Validate(forced).Should().Equal(CallbackPolicyErrors.ForcedHireNotLast);
			var last = With(Step(CallbackFallbackKinds.NextList, 3), Step(CallbackFallbackKinds.ForcedHire));
			last.FillKinds = (int)(CallbackFillKinds.Voluntary | CallbackFillKinds.Mandatory);
			CallbackListPolicyRules.Validate(last).Should().BeEmpty("the list ranks mandatory fills itself");
			CallbackListPolicyRules.Validate(With(Enumerable.Range(1, 6).Select(i => Step(CallbackFallbackKinds.NextList, i + 10)).ToArray()))
				.Should().Equal(CallbackPolicyErrors.TooManyFallbackSteps);

			var notify = new CallbackListPolicy { EscalationMode = (int)CallbackEscalationModes.Notify };
			CallbackListPolicyRules.Validate(notify).Should().Equal(CallbackPolicyErrors.EscalationNeedsMandatoryList);
			notify.MandatoryListId = 8;
			CallbackListPolicyRules.Validate(notify).Should().BeEmpty();

			// Every problem at once comes back, each once.
			var broken = new CallbackListPolicy { Style = 9, SeedSource = 9, FillKinds = 0, PostingMinutes = 1, CampaignMode = 9, DeclinedHours = 9, NoAnswerHours = 9 };
			CallbackListPolicyRules.Validate(broken).Should().OnlyHaveUniqueItems().And.Contain(new[]
			{
				CallbackPolicyErrors.UnknownStyle, CallbackPolicyErrors.UnknownSeed, CallbackPolicyErrors.NoFillKind, CallbackPolicyErrors.UnknownHoursCharge,
				CallbackPolicyErrors.UnknownCampaignMode, CallbackPolicyErrors.PostingMinutesOutOfRange
			});
		}

		[Test]
		public void The_next_reset_is_the_first_of_the_next_month_or_of_the_reset_month()
		{
			var march = new DateTime(2030, 3, 15, 10, 0, 0);
			CallbackListPolicyRules.NextResetLocal(new CallbackListPolicy { ResetSchedule = (int)CallbackResetSchedules.Monthly }, march).Should().Be(new DateTime(2030, 4, 1));
			CallbackListPolicyRules.NextResetLocal(new CallbackListPolicy { ResetSchedule = (int)CallbackResetSchedules.Monthly }, new DateTime(2030, 12, 31, 23, 59, 0))
				.Should().Be(new DateTime(2031, 1, 1));
			CallbackListPolicyRules.NextResetLocal(new CallbackListPolicy { ResetSchedule = (int)CallbackResetSchedules.Yearly, ResetMonth = 7 }, march)
				.Should().Be(new DateTime(2030, 7, 1));
			CallbackListPolicyRules.NextResetLocal(new CallbackListPolicy { ResetSchedule = (int)CallbackResetSchedules.Yearly, ResetMonth = 1 }, march)
				.Should().Be(new DateTime(2031, 1, 1));
			CallbackListPolicyRules.NextResetLocal(new CallbackListPolicy { ResetSchedule = (int)CallbackResetSchedules.Yearly, ResetMonth = 3 }, new DateTime(2030, 3, 1))
				.Should().Be(new DateTime(2031, 3, 1), "a reset due now is the next year's");
			CallbackListPolicyRules.NextResetLocal(new CallbackListPolicy(), march).Should().BeNull();
			CallbackListPolicyRules.NextResetLocal(null, march).Should().BeNull();
		}
	}

	internal static class CallbackTestExtensions
	{
		public static T Also<T>(this T value, Action<T> change)
		{
			change(value);
			return value;
		}
	}
}
