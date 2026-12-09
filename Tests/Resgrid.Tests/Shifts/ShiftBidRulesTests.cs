using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.ShiftBids;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Workforce Pro SM8 bid engine rules (shifts plan §4.16, D11): seniority order (date, rank first, the department's tie-breaks, nulls last),
	/// the effective seniority date, bidder placing within lanes (shift or group), which turns start, turn deadlines, timeouts (skip or move to
	/// the end once), vacation pick checks, daily slot caps, option places, the live ledger and the fairness check that nobody is passed over
	/// without a recorded reason.
	/// </summary>
	[TestFixture]
	public class ShiftBidRulesTests
	{
		private static readonly DateTime Now = new DateTime(2027, 1, 5, 12, 0, 0, DateTimeKind.Utc);

		private static SeniorityKey Key(string user, int? year = null, int? rank = null, int? list = null, int? employedYear = null, string last = null, string first = null) =>
			new SeniorityKey
			{
				UserId = user, SeniorityDate = year.HasValue ? new DateTime(year.Value, 3, 1) : (DateTime?)null, RankOrder = rank, ListNumber = list,
				EmploymentStart = employedYear.HasValue ? new DateTime(employedYear.Value, 6, 1) : (DateTime?)null, LastName = last, FirstName = first
			};

		private static IReadOnlyList<SeniorityTieBreaks> Defaults => SeniorityOrdering.ParseTieBreaks(null);

		private static List<string> Order(bool rankFirst, IReadOnlyList<SeniorityTieBreaks> tieBreaks, params SeniorityKey[] keys) =>
			SeniorityOrdering.Order(keys, rankFirst, tieBreaks).Select(k => k.UserId).ToList();

		// ---------------------------------------------------------------- seniority order

		[Test]
		public void Earlier_seniority_dates_come_first_and_members_without_one_come_last()
		{
			Order(false, Defaults, Key("c", 2015), Key("none"), Key("a", 2008), Key("b", 2012))
				.Should().Equal("a", "b", "c", "none");
		}

		[Test]
		public void Rank_first_orders_within_rank_by_seniority_and_unranked_members_after_every_rank()
		{
			var keys = new[] { Key("captain-new", 2020, rank: 1), Key("ff-old", 2001, rank: 3), Key("lt", 2010, rank: 2), Key("captain-old", 2005, rank: 1), Key("unranked", 1999) };

			Order(true, Defaults, keys).Should().Equal("captain-old", "captain-new", "lt", "ff-old", "unranked");
			Order(false, Defaults, keys).Should().Equal(new[] { "unranked", "ff-old", "captain-old", "lt", "captain-new" }, "without rank first, seniority date alone decides");
		}

		[Test]
		public void Tie_breaks_apply_in_the_department_order_then_user_id()
		{
			var sameDay = new[] { Key("u3", 2010, list: 2, employedYear: 2009, last: "Adams"), Key("u1", 2010, list: 3, employedYear: 2008, last: "Baker"), Key("u2", 2010, list: 1, employedYear: 2011, last: "Clark") };

			Order(false, new[] { SeniorityTieBreaks.ListNumber }, sameDay).Should().Equal("u2", "u3", "u1");
			Order(false, new[] { SeniorityTieBreaks.EmploymentStart }, sameDay).Should().Equal("u1", "u3", "u2");
			Order(false, new[] { SeniorityTieBreaks.Name }, sameDay).Should().Equal("u3", "u1", "u2");
			Order(false, new[] { SeniorityTieBreaks.ListNumber }, Key("b", 2010), Key("a", 2010)).Should().Equal(new[] { "a", "b" }, "a full tie falls back to the user id, so the order is stable");
		}

		[Test]
		public void Tie_break_text_drops_unknown_names_and_repeats_and_falls_back_to_the_default()
		{
			SeniorityOrdering.ParseTieBreaks("Name, bogus, name, ListNumber").Should().Equal(SeniorityTieBreaks.Name, SeniorityTieBreaks.ListNumber);
			SeniorityOrdering.ParseTieBreaks("nothing valid").Should().Equal(SeniorityTieBreaks.ListNumber, SeniorityTieBreaks.EmploymentStart, SeniorityTieBreaks.Name);
			SeniorityOrdering.FormatTieBreaks(new[] { SeniorityTieBreaks.Name, SeniorityTieBreaks.Name, SeniorityTieBreaks.EmploymentStart }).Should().Be("Name,EmploymentStart");
		}

		[Test]
		public void The_effective_date_is_the_entered_date_then_employment_start_then_service_start()
		{
			var entered = new DateTime(2011, 2, 3);
			var employed = new DateTime(2012, 4, 5);
			var service = new DateTime(2013, 6, 7);

			SeniorityOrdering.Effective(entered, true, employed, service).Should().Be((entered, SeniorityDateSources.Manual));
			SeniorityOrdering.Effective(null, true, employed, service).Should().Be((employed, SeniorityDateSources.Employment));
			SeniorityOrdering.Effective(null, true, null, service).Should().Be((service, SeniorityDateSources.ServiceStart));
			SeniorityOrdering.Effective(null, false, employed, service).Should().Be(((DateTime?)null, SeniorityDateSources.None), "the department turned the default off");
		}

		// ---------------------------------------------------------------- placing and turns

		private static WorkforceBidRound Round(ShiftBidOrderModes order = ShiftBidOrderModes.Seniority) =>
			new WorkforceBidRound { Id = "round", DepartmentId = 7, Name = "Round", OrderMode = (int)order, TurnMinutes = 60, PicksPerMember = 1 };

		private static int _ids;
		private static string NewId() => "b" + (++_ids);

		[Test]
		public void Placing_orders_each_shift_lane_on_its_own_and_drops_duplicate_members()
		{
			var seeds = new[]
			{
				new BidderSeed { Key = Key("a1", 2015), Lane = ShiftBidRules.LaneKey(ShiftBidLaneModes.ByShift, 1, null) },
				new BidderSeed { Key = Key("b1", 2005), Lane = ShiftBidRules.LaneKey(ShiftBidLaneModes.ByShift, 2, null) },
				new BidderSeed { Key = Key("a2", 2001), Lane = ShiftBidRules.LaneKey(ShiftBidLaneModes.ByShift, 1, null) },
				new BidderSeed { Key = Key("A2", 2001), Lane = ShiftBidRules.LaneKey(ShiftBidLaneModes.ByShift, 2, null) },
				new BidderSeed { Key = Key("b2", 2010), Lane = ShiftBidRules.LaneKey(ShiftBidLaneModes.ByShift, 2, null) }
			};

			var placed = ShiftBidRules.Place(Round(), seeds, Defaults, NewId, Now);

			placed.Should().HaveCount(4, "a member bids once even when listed twice");
			placed.Where(b => b.Lane == "shift:1").OrderBy(b => b.Position).Select(b => (b.UserId, b.Position)).Should().Equal(("a2", 1), ("a1", 2));
			placed.Where(b => b.Lane == "shift:2").OrderBy(b => b.Position).Select(b => (b.UserId, b.Position)).Should().Equal(("b1", 1), ("b2", 2));
			placed.Should().OnlyContain(b => b.State == (int)ShiftBidderStates.Waiting && b.RoundId == "round" && b.DepartmentId == 7);
			ShiftBidRules.LaneTarget("shift:2").Should().Be(2);
			ShiftBidRules.LaneTarget(ShiftBidRules.AllLane).Should().BeNull();
			ShiftBidRules.LaneKey(ShiftBidLaneModes.ByGroup, null, null).Should().Be(ShiftBidRules.NoLane);
		}

		[Test]
		public void Placing_with_rank_first_keeps_each_rank_together_in_seniority_order()
		{
			var seeds = new[] { Key("lt-new", 2019, rank: 2), Key("capt", 2018, rank: 1), Key("lt-old", 2003, rank: 2), Key("ff", 1999, rank: 3) }
				.Select(k => new BidderSeed { Key = k, Lane = ShiftBidRules.AllLane });

			var placed = ShiftBidRules.Place(Round(ShiftBidOrderModes.RankThenSeniority), seeds, Defaults, NewId, Now);

			placed.OrderBy(b => b.Position).Select(b => b.UserId).Should().Equal("capt", "lt-old", "lt-new", "ff");
			placed.Single(b => b.UserId == "capt").RankOrder.Should().Be(1, "the bidder keeps the rank order it was placed with");
		}

		private static WorkforceBidder Bidder(string id, string lane, int position, ShiftBidderStates state = ShiftBidderStates.Waiting) =>
			new WorkforceBidder { Id = id, UserId = id, Lane = lane, Position = position, State = (int)state, CreatedOn = Now };

		[Test]
		public void One_turn_starts_per_lane_for_its_most_senior_waiting_bidder()
		{
			var bidders = new[]
			{
				Bidder("x2", "shift:1", 2), Bidder("x1", "shift:1", 1, ShiftBidderStates.Done), Bidder("x3", "shift:1", 3),
				Bidder("y1", "shift:2", 1, ShiftBidderStates.OnTurn), Bidder("y2", "shift:2", 2)
			};

			ShiftBidRules.TurnsToStart(bidders).Select(b => b.Id).Should().Equal(new[] { "x2" }, "shift 2 already has someone on turn");
			ShiftBidRules.IsFinished(bidders).Should().BeFalse();
			ShiftBidRules.IsFinished(new[] { Bidder("d", "all", 1, ShiftBidderStates.Done), Bidder("s", "all", 2, ShiftBidderStates.Skipped) }).Should().BeTrue();
		}

		[Test]
		public void A_turn_ends_after_its_length_but_never_after_the_deadline()
		{
			ShiftBidRules.DueOn(Now, 60, null).Should().Be(Now.AddHours(1));
			ShiftBidRules.DueOn(Now, 60, Now.AddMinutes(20)).Should().Be(Now.AddMinutes(20));
			ShiftBidRules.DueOn(Now, 1, null).Should().Be(Now.AddMinutes(WorkforceBidRound.MinTurnMinutes), "turn lengths are clamped");

			var onTurn = Bidder("t", "all", 1, ShiftBidderStates.OnTurn);
			onTurn.TurnDueOn = Now;
			ShiftBidRules.IsOverdue(onTurn, Now).Should().BeTrue();
			ShiftBidRules.IsOverdue(onTurn, Now.AddSeconds(-1)).Should().BeFalse();
		}

		[Test]
		public void A_timeout_skips_with_a_reason_or_moves_a_first_time_bidder_to_the_end_once()
		{
			var bidder = Bidder("t", "all", 2, ShiftBidderStates.OnTurn);

			ShiftBidRules.OnTimeout(bidder, ShiftBidTimeoutBehaviors.Skip, 5).Should().Be((ShiftBidderStates.Skipped, ShiftBidReasons.TimedOut, 2));
			ShiftBidRules.OnTimeout(bidder, ShiftBidTimeoutBehaviors.MoveToEnd, 5).Should().Be((ShiftBidderStates.Waiting, ShiftBidReasons.MovedToEnd, 6));

			bidder.MovedToEnd = true;
			ShiftBidRules.OnTimeout(bidder, ShiftBidTimeoutBehaviors.MoveToEnd, 5).Should().Be((ShiftBidderStates.Skipped, ShiftBidReasons.TimedOut, 2),
				"a bidder moved to the end once is skipped the second time, so the round always finishes");
		}

		[Test]
		public void Picks_remaining_counts_down_and_never_goes_negative()
		{
			var round = Round();
			round.PicksPerMember = 2;
			ShiftBidRules.PicksRemaining(round, new WorkforceBidder { PicksMade = 1 }).Should().Be(1);
			ShiftBidRules.PicksRemaining(round, new WorkforceBidder { PicksMade = 5 }).Should().Be(0);
		}

		// ---------------------------------------------------------------- vacation picks and slots

		private static WorkforceBidRound Vacation(int min = 2, int max = 5, int? perMember = 8) => new WorkforceBidRound
		{
			Id = "v", DepartmentId = 7, Name = "Summer", Kind = (int)ShiftBidRoundKinds.Vacation, PeriodStart = new DateTime(2027, 6, 1), PeriodEnd = new DateTime(2027, 6, 30),
			TimeOffTypeId = 3, MinDaysPerPick = min, MaxDaysPerPick = max, MaxDaysPerMember = perMember, PicksPerMember = 2, TurnMinutes = 60
		};

		[TestCase(2027, 6, 3, 2027, 6, 5, 0, null)]
		[TestCase(2027, 5, 31, 2027, 6, 2, 0, ShiftBidCodes.OutsidePeriod)]
		[TestCase(2027, 6, 30, 2027, 7, 1, 0, ShiftBidCodes.OutsidePeriod)]
		[TestCase(2027, 6, 3, 2027, 6, 3, 0, ShiftBidCodes.TooShort)]
		[TestCase(2027, 6, 3, 2027, 6, 8, 0, ShiftBidCodes.TooLong)]
		[TestCase(2027, 6, 3, 2027, 6, 6, 5, ShiftBidCodes.MemberLimitReached)]
		[TestCase(2027, 6, 5, 2027, 6, 3, 0, ShiftBidCodes.InvalidInput)]
		public void Vacation_picks_are_checked_against_the_period_length_and_member_total(int y1, int m1, int d1, int y2, int m2, int d2, int soFar, string expected)
		{
			ShiftBidRules.CheckVacation(Vacation(), new DateTime(y1, m1, d1), new DateTime(y2, m2, d2), soFar).Should().Be(expected);
		}

		[Test]
		public void Slot_caps_report_every_full_day_and_no_limit_means_no_full_days()
		{
			var taken = new Dictionary<DateTime, int> { [new DateTime(2027, 6, 3)] = 2, [new DateTime(2027, 6, 4)] = 1, [new DateTime(2027, 6, 6)] = 3 };

			ShiftBidRules.FullDays(2, new DateTime(2027, 6, 2), new DateTime(2027, 6, 6), taken).Should().Equal(new DateTime(2027, 6, 3), new DateTime(2027, 6, 6));
			ShiftBidRules.FullDays(null, new DateTime(2027, 6, 2), new DateTime(2027, 6, 6), taken).Should().BeEmpty();
			ShiftBidRules.Days(new DateTime(2027, 6, 2), new DateTime(2027, 6, 4)).Should().HaveCount(3, "both ends are included");
		}

		[Test]
		public void Option_places_count_down_to_zero_and_an_unlimited_option_has_none()
		{
			ShiftBidRules.PlacesLeft(new WorkforceBidOption { Capacity = 3 }, 1).Should().Be(2);
			ShiftBidRules.PlacesLeft(new WorkforceBidOption { Capacity = 3 }, 7).Should().Be(0);
			ShiftBidRules.PlacesLeft(new WorkforceBidOption(), 7).Should().BeNull();
		}

		// ---------------------------------------------------------------- ledger and fairness

		private static WorkforceBidPick Row(string id, int sequence, ShiftBidPickKinds kind, string bidderId, ShiftBidReasons reason = ShiftBidReasons.None, string voids = null) =>
			new WorkforceBidPick { Id = id, Sequence = sequence, Kind = (int)kind, BidderId = bidderId, Reason = (int)reason, VoidsPickId = voids };

		[Test]
		public void Live_picks_leave_out_voided_picks_passes_and_skips()
		{
			var ledger = new[]
			{
				Row("p1", 1, ShiftBidPickKinds.Pick, "a"), Row("p2", 2, ShiftBidPickKinds.Pick, "b"), Row("x", 3, ShiftBidPickKinds.Skip, "c", ShiftBidReasons.TimedOut),
				Row("v", 4, ShiftBidPickKinds.Void, "a", ShiftBidReasons.VoidedByManager, "p1"), Row("f", 5, ShiftBidPickKinds.Pass, "b", ShiftBidReasons.MemberFinished)
			};

			ShiftBidRules.LivePicks(ledger).Select(p => p.Id).Should().Equal("p2");
		}

		[Test]
		public void Fairness_flags_a_skipped_bidder_without_a_ledger_row_giving_the_reason()
		{
			var bidders = new[] { Bidder("a", "all", 1, ShiftBidderStates.Skipped), Bidder("b", "all", 2, ShiftBidderStates.Skipped), Bidder("c", "all", 3, ShiftBidderStates.Done) };
			var ledger = new[] { Row("s1", 1, ShiftBidPickKinds.Skip, "a", ShiftBidReasons.TimedOut), Row("s2", 2, ShiftBidPickKinds.Skip, "b") };

			ShiftBidRules.SkippedWithoutReason(bidders, ledger).Select(b => b.Id).Should().Equal(new[] { "b" }, "b's skip row carries no reason");
			ShiftBidRules.SkippedWithoutReason(bidders, ledger.Append(Row("s3", 3, ShiftBidPickKinds.Skip, "b", ShiftBidReasons.RoundClosed))).Should().BeEmpty();
		}

		// ---------------------------------------------------------------- setup

		[Test]
		public void A_round_opens_only_with_the_setup_its_kind_needs()
		{
			var today = new DateTime(2027, 1, 5);
			var option = new List<WorkforceBidOption> { new WorkforceBidOption { Id = "o" } };

			ShiftBidRules.CheckSetup(Vacation(), null, today).Should().BeNull();
			var noType = Vacation();
			noType.TimeOffTypeId = null;
			ShiftBidRules.CheckSetup(noType, null, today).Should().Be(ShiftBidCodes.SetupIncomplete);

			var shifts = new WorkforceBidRound { Name = "Shifts", Kind = (int)ShiftBidRoundKinds.ShiftAssignment, PicksPerMember = 1, TurnMinutes = 60, ApplyFrom = today.AddDays(30) };
			ShiftBidRules.CheckSetup(shifts, option, today).Should().BeNull();
			ShiftBidRules.CheckSetup(shifts, new List<WorkforceBidOption>(), today).Should().Be(ShiftBidCodes.NoOptions);
			shifts.ApplyFrom = today.AddDays(-1);
			ShiftBidRules.CheckSetup(shifts, option, today).Should().Be(ShiftBidCodes.ApplyDateInPast);

			var relief = new WorkforceBidRound { Name = "Relief", Kind = (int)ShiftBidRoundKinds.ReliefDay, PicksPerMember = 1, TurnMinutes = 60 };
			ShiftBidRules.CheckSetup(relief, option, today).Should().Be(ShiftBidCodes.SetupIncomplete, "a relief round needs its relief rule");
			relief.ReliefRuleId = 4;
			ShiftBidRules.CheckSetup(relief, option, today).Should().BeNull();

			var tooManyPicks = Vacation();
			tooManyPicks.PicksPerMember = WorkforceBidRound.MaxPicksPerMember + 1;
			ShiftBidRules.CheckSetup(tooManyPicks, null, today).Should().Be(ShiftBidCodes.InvalidInput);
		}
	}
}
