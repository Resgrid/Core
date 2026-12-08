using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Resgrid.AdminAssist;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Services.AdminAssist;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.AdminAssist
{
	/// <summary>
	/// Workforce Pro SM8 bids evidence (bid-round-stalled, bid-bidder-timed-out): live rounds, stalled rounds (a turn or deadline more than 30
	/// minutes past, a lane with members waiting and nobody on turn, a pause longer than 3 days) and turns that ran out in the last 7 days.
	/// </summary>
	[TestFixture]
	public class ShiftBidsEvidenceTests
	{
		private const int Dept = 7;
		private static readonly AdminAssistActor Actor = new(Dept, "admin");
		private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
		private static readonly ConfigurationCatalog Catalog = new();

		private static ShiftBidsEvidenceSource Create(IWorkforceRowRepository rows, bool pro = true, bool bids = true, bool flagStoreDown = false)
		{
			var flags = new Mock<IFeatureToggleService>();
			if (flagStoreDown)
				flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ThrowsAsync(new InvalidOperationException("The flag store is unreachable."));
			else
			{
				flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforcePro, Dept)).ReturnsAsync(new FeatureFlagEvaluation { Key = FeatureFlagKeys.WorkforcePro, IsEnabled = pro });
				flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceBids, Dept)).ReturnsAsync(new FeatureFlagEvaluation { Key = FeatureFlagKeys.WorkforceBids, IsEnabled = bids });
			}
			return new ShiftBidsEvidenceSource(rows, flags.Object);
		}

		private static string NewId() => Guid.NewGuid().ToString("D");

		private static WorkforceBidRound Round(ShiftLogRows rows, ShiftBidRoundStatuses status, DateTime? closesOn = null, DateTime? pausedOn = null, DateTime? updatedOn = null,
			int departmentId = Dept)
		{
			var round = new WorkforceBidRound
			{
				Id = NewId(), DepartmentId = departmentId, Name = "Round", Status = (int)status, ClosesOn = closesOn, PausedOn = pausedOn, OpenedOn = Now.AddDays(-1),
				CreatedOn = Now.AddDays(-2), UpdatedOn = updatedOn ?? Now.AddMinutes(-1)
			};
			rows.All.Add(round);
			return round;
		}

		private static void Bidder(ShiftLogRows rows, WorkforceBidRound round, ShiftBidderStates state, DateTime? turnDueOn = null, string lane = ShiftBidRules.AllLane,
			DateTime? updatedOn = null, DateTime? finishedOn = null)
		{
			rows.All.Add(new WorkforceBidder
			{
				Id = NewId(), DepartmentId = round.DepartmentId, RoundId = round.Id, UserId = NewId(), Lane = lane, Position = rows.Of<WorkforceBidder>().Count() + 1,
				State = (int)state, TurnDueOn = turnDueOn, FinishedOn = finishedOn, CreatedOn = Now.AddDays(-1), UpdatedOn = updatedOn ?? Now.AddMinutes(-1)
			});
		}

		private static void Ledger(ShiftLogRows rows, WorkforceBidRound round, ShiftBidPickKinds kind, ShiftBidReasons reason, DateTime createdOn)
		{
			rows.All.Add(new WorkforceBidPick
			{
				Id = NewId(), DepartmentId = round.DepartmentId, RoundId = round.Id, BidderId = NewId(), UserId = NewId(), Sequence = rows.Of<WorkforceBidPick>().Count() + 1,
				Kind = (int)kind, Reason = (int)reason, ActorUserId = "system", CreatedOn = createdOn
			});
		}

		private static async Task<Dictionary<string, ConfigurationEvidence>> Read(ShiftBidsEvidenceSource source) =>
			(await source.ReadAsync(Actor, Now, CancellationToken.None)).ToDictionary(e => e.Id);

		private static RuleResult Evaluate(string ruleId, Dictionary<string, ConfigurationEvidence> evidence) =>
			new ConfigurationRule(Catalog.Rules.Single(r => r.Id == ruleId)).Evaluate(new ConfigurationSnapshot(Dept, "admin", "1", Now, true, evidence), Now, TimeSpan.FromMinutes(1)).Result;

		[Test]
		public async Task Without_live_rounds_both_counts_are_zero_and_neither_rule_applies()
		{
			var rows = new ShiftLogRows();
			Round(rows, ShiftBidRoundStatuses.Draft);
			Round(rows, ShiftBidRoundStatuses.Scheduled);
			var closed = Round(rows, ShiftBidRoundStatuses.Closed, closesOn: Now.AddDays(-1));
			Round(rows, ShiftBidRoundStatuses.Cancelled);
			Ledger(rows, closed, ShiftBidPickKinds.Skip, ShiftBidReasons.TimedOut, Now.AddHours(-3));
			var source = Create(rows);

			var result = await Read(source);

			Assert.That(result.Keys, Is.EquivalentTo(source.EvidenceIds));
			Assert.That(result.Values.All(e => e.State == EvidenceState.Known), Is.True);
			Assert.That(result["bidRoundsLive"].Number, Is.EqualTo(0));
			Assert.That(result["bidRoundsStalled"].Number, Is.EqualTo(0));
			Assert.That(result["bidTurnsTimedOutRecent"].Number, Is.EqualTo(0), "a closed round's skips are not a live round's");
			Assert.That(Evaluate("bid-round-stalled", result), Is.EqualTo(RuleResult.NotApplicable));
			Assert.That(Evaluate("bid-bidder-timed-out", result), Is.EqualTo(RuleResult.NotApplicable));
		}

		[Test]
		public async Task An_overdue_turn_a_past_deadline_an_idle_lane_and_a_long_pause_count_as_stalled()
		{
			var rows = new ShiftLogRows();

			var healthy = Round(rows, ShiftBidRoundStatuses.Running);
			Bidder(rows, healthy, ShiftBidderStates.OnTurn, Now.AddHours(1));
			Bidder(rows, healthy, ShiftBidderStates.Waiting);

			var withinGrace = Round(rows, ShiftBidRoundStatuses.Running);
			Bidder(rows, withinGrace, ShiftBidderStates.OnTurn, Now.AddMinutes(-10));

			var overdue = Round(rows, ShiftBidRoundStatuses.Running);
			Bidder(rows, overdue, ShiftBidderStates.OnTurn, Now.AddMinutes(-45));
			Bidder(rows, overdue, ShiftBidderStates.Waiting);

			var pastDeadline = Round(rows, ShiftBidRoundStatuses.Running, closesOn: Now.AddHours(-2));
			Bidder(rows, pastDeadline, ShiftBidderStates.OnTurn, Now.AddMinutes(30));

			// Two lanes: one has a member on turn, the other has members waiting and nobody on turn, unchanged for two hours.
			var idleLane = Round(rows, ShiftBidRoundStatuses.Running, updatedOn: Now.AddHours(-2));
			Bidder(rows, idleLane, ShiftBidderStates.OnTurn, Now.AddHours(1), "shift:1", Now.AddHours(-2));
			Bidder(rows, idleLane, ShiftBidderStates.Done, null, "shift:2", Now.AddHours(-2), Now.AddHours(-2));
			Bidder(rows, idleLane, ShiftBidderStates.Waiting, null, "shift:2", Now.AddHours(-2));

			// Nobody on turn, but the round changed five minutes ago: the next sweep has not had its chance yet.
			var justChanged = Round(rows, ShiftBidRoundStatuses.Running, updatedOn: Now.AddMinutes(-5));
			Bidder(rows, justChanged, ShiftBidderStates.Waiting, null, ShiftBidRules.AllLane, Now.AddMinutes(-5));

			Round(rows, ShiftBidRoundStatuses.Paused, pausedOn: Now.AddDays(-4));
			Round(rows, ShiftBidRoundStatuses.Paused, pausedOn: Now.AddDays(-1));

			// Another department's stalled round is not this department's.
			var other = Round(rows, ShiftBidRoundStatuses.Running, departmentId: Dept + 1);
			Bidder(rows, other, ShiftBidderStates.OnTurn, Now.AddDays(-1));

			var result = await Read(Create(rows));

			Assert.That(result["bidRoundsLive"].Number, Is.EqualTo(8));
			Assert.That(result["bidRoundsStalled"].Number, Is.EqualTo(4), "overdue turn, past deadline, idle lane and the four-day pause");
			Assert.That(Evaluate("bid-round-stalled", result), Is.EqualTo(RuleResult.Fail));
		}

		[Test]
		public async Task Healthy_live_rounds_pass_the_stalled_check()
		{
			var rows = new ShiftLogRows();
			var running = Round(rows, ShiftBidRoundStatuses.Running, closesOn: Now.AddDays(3));
			Bidder(rows, running, ShiftBidderStates.OnTurn, Now.AddHours(2));
			Bidder(rows, running, ShiftBidderStates.Waiting);
			Bidder(rows, running, ShiftBidderStates.Skipped, null, ShiftBidRules.AllLane, Now.AddDays(-1), Now.AddDays(-1));
			Round(rows, ShiftBidRoundStatuses.Paused, pausedOn: Now.AddHours(-6));

			var result = await Read(Create(rows));

			Assert.That(result["bidRoundsLive"].Number, Is.EqualTo(2));
			Assert.That(result["bidRoundsStalled"].Number, Is.EqualTo(0));
			Assert.That(Evaluate("bid-round-stalled", result), Is.EqualTo(RuleResult.Pass));
			Assert.That(Evaluate("bid-bidder-timed-out", result), Is.EqualTo(RuleResult.Pass));
		}

		[Test]
		public async Task Recent_timed_out_turns_in_live_rounds_count_and_older_or_other_skips_do_not()
		{
			var rows = new ShiftLogRows();
			var running = Round(rows, ShiftBidRoundStatuses.Running);
			Bidder(rows, running, ShiftBidderStates.OnTurn, Now.AddHours(1));
			var paused = Round(rows, ShiftBidRoundStatuses.Paused, pausedOn: Now.AddHours(-1));
			var closed = Round(rows, ShiftBidRoundStatuses.Closed);

			Ledger(rows, running, ShiftBidPickKinds.Skip, ShiftBidReasons.TimedOut, Now.AddDays(-2));
			Ledger(rows, paused, ShiftBidPickKinds.Skip, ShiftBidReasons.MovedToEnd, Now.AddDays(-1));
			Ledger(rows, running, ShiftBidPickKinds.Skip, ShiftBidReasons.TimedOut, Now.AddDays(-10));
			Ledger(rows, running, ShiftBidPickKinds.Skip, ShiftBidReasons.SkippedByManager, Now.AddHours(-1));
			Ledger(rows, running, ShiftBidPickKinds.Skip, ShiftBidReasons.NotAMember, Now.AddHours(-1));
			Ledger(rows, running, ShiftBidPickKinds.Pass, ShiftBidReasons.MemberFinished, Now.AddHours(-1));
			Ledger(rows, closed, ShiftBidPickKinds.Skip, ShiftBidReasons.TimedOut, Now.AddDays(-1));

			var result = await Read(Create(rows));

			Assert.That(result["bidTurnsTimedOutRecent"].Number, Is.EqualTo(2), "a timeout two days ago and a move to the end yesterday, both in live rounds");
			Assert.That(Evaluate("bid-bidder-timed-out", result), Is.EqualTo(RuleResult.Fail));
		}

		[Test]
		public async Task Only_a_timeout_older_than_the_window_passes()
		{
			var rows = new ShiftLogRows();
			var running = Round(rows, ShiftBidRoundStatuses.Running);
			Bidder(rows, running, ShiftBidderStates.OnTurn, Now.AddHours(1));
			Ledger(rows, running, ShiftBidPickKinds.Skip, ShiftBidReasons.TimedOut, Now.AddDays(-ShiftBidsEvidenceSource.TimedOutWindowDays).AddMinutes(-1));

			var result = await Read(Create(rows));

			Assert.That(result["bidTurnsTimedOutRecent"].Number, Is.EqualTo(0));
			Assert.That(Evaluate("bid-bidder-timed-out", result), Is.EqualTo(RuleResult.Pass));
		}

		[TestCase(false, true)]
		[TestCase(true, false)]
		[TestCase(false, false)]
		public async Task Bids_not_offered_reads_as_no_live_rounds_without_reading_the_store(bool workforcePro, bool bids)
		{
			// A strict store fails the test on any read: with bids off nothing is read, and the rules do not apply.
			var store = new Mock<IWorkforceRowRepository>(MockBehavior.Strict);

			var result = await Read(Create(store.Object, workforcePro, bids));

			Assert.That(result["bidRoundsLive"].Number, Is.EqualTo(0));
			Assert.That(result["bidRoundsStalled"].Number, Is.EqualTo(0));
			Assert.That(result["bidTurnsTimedOutRecent"].Number, Is.EqualTo(0));
			Assert.That(Evaluate("bid-round-stalled", result), Is.EqualTo(RuleResult.NotApplicable));
			Assert.That(Evaluate("bid-bidder-timed-out", result), Is.EqualTo(RuleResult.NotApplicable));
		}

		[Test]
		public void A_flag_store_outage_fails_the_source_instead_of_reporting_no_live_rounds()
		{
			var store = new Mock<IWorkforceRowRepository>(MockBehavior.Strict);
			var source = Create(store.Object, flagStoreDown: true);

			Assert.ThrowsAsync<InvalidOperationException>(() => source.ReadAsync(Actor, Now, CancellationToken.None));
		}
	}
}
