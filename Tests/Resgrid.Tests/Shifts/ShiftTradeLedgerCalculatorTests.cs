using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 trade ledger (shifts plan §4.9, R06, VS37): the pure calculator over the append-only rows (debts, reversals, forgiveness,
	/// pairwise pay-back oldest first, overdue) and the department trade rules (validation, request checks, approval, due dates).
	/// </summary>
	[TestFixture]
	public class ShiftTradeLedgerCalculatorTests
	{
		private static readonly DateTime Day0 = new DateTime(2026, 11, 2);
		private const string A = "user-a";
		private const string B = "user-b";
		private const string C = "user-c";

		private static int _id;

		private static ShiftTradeLedgerEntry Worked(string owedBy, string owedTo, DateTime day, decimal hours, DateTime? dueOn = null, int? tradeId = null,
			ShiftTradeLedgerLegs leg = ShiftTradeLedgerLegs.Source) => new ShiftTradeLedgerEntry
		{
			ShiftTradeLedgerEntryId = ++_id,
			DepartmentId = 1,
			EntryKey = "w:" + _id,
			Kind = (int)ShiftTradeLedgerEntryKinds.Worked,
			ShiftSignupTradeId = tradeId ?? _id,
			Leg = (int)leg,
			OwedByUserId = owedBy,
			OwedToUserId = owedTo,
			WorkDate = day,
			StartsOnUtc = day.AddHours(7),
			EndsOnUtc = day.AddHours(7).AddHours((double)hours),
			Hours = hours,
			DueOn = dueOn,
			OccurredOn = day
		};

		private static ShiftTradeLedgerEntry On(ShiftTradeLedgerEntry debt, ShiftTradeLedgerEntryKinds kind, decimal hours = 0m) => new ShiftTradeLedgerEntry
		{
			ShiftTradeLedgerEntryId = ++_id,
			DepartmentId = 1,
			EntryKey = kind + ":" + _id,
			Kind = (int)kind,
			ShiftSignupTradeId = debt.ShiftSignupTradeId,
			OwedByUserId = debt.OwedByUserId,
			OwedToUserId = debt.OwedToUserId,
			RelatedEntryId = debt.ShiftTradeLedgerEntryId,
			Hours = hours,
			OccurredOn = debt.OccurredOn.AddDays(1)
		};

		[SetUp]
		public void ResetIds() => _id = 0;

		[Test]
		public void Worked_ScheduledMemberOwesTheMemberWhoWorked()
		{
			var view = ShiftTradeLedgerCalculator.Build(new[] { Worked(A, B, Day0, 24m) }, Day0.AddDays(1));

			view.Debts.Should().ContainSingle().Which.State.Should().Be(ShiftTradeDebtStates.Owed);
			view.HoursOwedBy(A).Should().Be(24m);
			view.HoursOwedTo(B).Should().Be(24m);
			view.HoursOwedBy(B).Should().Be(0m);
			var pair = view.Pairs.Should().ContainSingle().Subject;
			pair.TradedHours.Should().Be(24m);
			view.BalancesFor(A).Single().Owes.Should().Be(24m);
			view.BalancesFor(B).Single().IsOwed.Should().Be(24m);
			view.BalancesFor(B).Single().Net.Should().Be(24m);
			view.BalancesFor(A).Single().Net.Should().Be(-24m);
		}

		[Test]
		public void Reversed_TheDebtStopsCounting()
		{
			var worked = Worked(A, B, Day0, 24m);
			var view = ShiftTradeLedgerCalculator.Build(new[] { worked, On(worked, ShiftTradeLedgerEntryKinds.Reversed) }, Day0);

			view.Debts.Should().BeEmpty();
			view.Pairs.Should().BeEmpty();
			view.HoursOwedBy(A).Should().Be(0m);
		}

		[Test]
		public void Forgiven_PartThenAll()
		{
			var worked = Worked(A, B, Day0, 24m);
			var part = ShiftTradeLedgerCalculator.Build(new[] { worked, On(worked, ShiftTradeLedgerEntryKinds.Forgiven, 10m) }, Day0);
			var debt = part.Debts.Single();
			debt.ForgivenHours.Should().Be(10m);
			debt.RemainingHours.Should().Be(14m);
			debt.State.Should().Be(ShiftTradeDebtStates.PartlyRepaid);

			var all = ShiftTradeLedgerCalculator.Build(new[] { worked, On(worked, ShiftTradeLedgerEntryKinds.Forgiven, 10m), On(worked, ShiftTradeLedgerEntryKinds.Forgiven, 30m) }, Day0);
			all.Debts.Single().ForgivenHours.Should().Be(24m);
			all.Debts.Single().RemainingHours.Should().Be(0m);
			all.Debts.Single().State.Should().Be(ShiftTradeDebtStates.Forgiven);
		}

		[Test]
		public void Swap_BothLegsPayEachOtherBack()
		{
			var source = Worked(A, B, Day0, 24m, tradeId: 7, leg: ShiftTradeLedgerLegs.Source);
			var swapBack = Worked(B, A, Day0.AddDays(3), 24m, tradeId: 7, leg: ShiftTradeLedgerLegs.SwapBack);

			var view = ShiftTradeLedgerCalculator.Build(new[] { source, swapBack }, Day0.AddDays(10));

			view.Debts.Should().HaveCount(2).And.OnlyContain(d => d.State == ShiftTradeDebtStates.Repaid && d.RemainingHours == 0m && d.RepaidHours == 24m);
			view.Pairs.Single().TradedHours.Should().Be(48m);
			view.HoursOwedBy(A).Should().Be(0m);
			view.HoursOwedBy(B).Should().Be(0m);
		}

		[Test]
		public void PayBack_OldestDebtFirst_ShorterShiftLeavesTheRestOwed()
		{
			var first = Worked(A, B, Day0, 12m);
			var second = Worked(A, B, Day0.AddDays(2), 12m);
			var back = Worked(B, A, Day0.AddDays(5), 16m);

			var view = ShiftTradeLedgerCalculator.Build(new[] { second, back, first }, Day0.AddDays(6));

			view.Debts.Single(d => d.Entry == first).State.Should().Be(ShiftTradeDebtStates.Repaid);
			var left = view.Debts.Single(d => d.Entry == second);
			left.RepaidHours.Should().Be(4m);
			left.RemainingHours.Should().Be(8m);
			left.State.Should().Be(ShiftTradeDebtStates.PartlyRepaid);
			view.Debts.Single(d => d.Entry == back).State.Should().Be(ShiftTradeDebtStates.Repaid);
			view.HoursOwedBy(A).Should().Be(8m);
			view.BalancesFor(B).Single().IsOwed.Should().Be(8m);
		}

		[Test]
		public void PayBack_OnlyBetweenTheSamePair()
		{
			var view = ShiftTradeLedgerCalculator.Build(new[] { Worked(A, B, Day0, 24m), Worked(C, A, Day0.AddDays(1), 24m) }, Day0.AddDays(2));

			view.HoursOwedBy(A).Should().Be(24m);
			view.HoursOwedTo(A).Should().Be(24m);
			view.Pairs.Should().HaveCount(2);
			view.BalancesFor(A).Should().HaveCount(2);
		}

		[Test]
		public void Overdue_PastTheDueDate_WithDaysAndANoticeOnce()
		{
			var worked = Worked(A, B, Day0, 24m, dueOn: Day0.AddDays(30));

			ShiftTradeLedgerCalculator.Build(new[] { worked }, Day0.AddDays(30)).Debts.Single().State.Should().Be(ShiftTradeDebtStates.Owed);

			var late = ShiftTradeLedgerCalculator.Build(new[] { worked }, Day0.AddDays(33));
			var debt = late.Debts.Single();
			debt.State.Should().Be(ShiftTradeDebtStates.Overdue);
			debt.DaysOverdue.Should().Be(3);
			late.Pairs.Single().OverdueHours.Should().Be(24m);
			late.BalancesFor(B).Single().OverdueHours.Should().Be(0m);
			ShiftTradeLedgerCalculator.NoticesDue(late).Should().ContainSingle();

			var notified = ShiftTradeLedgerCalculator.Build(new[] { worked, On(worked, ShiftTradeLedgerEntryKinds.OverdueNotified) }, Day0.AddDays(33));
			notified.Debts.Single().State.Should().Be(ShiftTradeDebtStates.Overdue);
			ShiftTradeLedgerCalculator.NoticesDue(notified).Should().BeEmpty();
		}

		[Test]
		public void Adjustment_IsADebtAndCanBeReversed()
		{
			var adjustment = new ShiftTradeLedgerEntry
			{
				ShiftTradeLedgerEntryId = ++_id, DepartmentId = 1, EntryKey = "a:x", Kind = (int)ShiftTradeLedgerEntryKinds.Adjusted,
				OwedByUserId = A, OwedToUserId = C, WorkDate = Day0, Hours = 6m, ReasonCode = (int)ShiftTradeAdjustmentReasons.CarriedOver, OccurredOn = Day0
			};

			ShiftTradeLedgerCalculator.Build(new[] { adjustment }, Day0).HoursOwedBy(A).Should().Be(6m);
			ShiftTradeLedgerCalculator.Build(new[] { adjustment, On(adjustment, ShiftTradeLedgerEntryKinds.Reversed) }, Day0).HoursOwedBy(A).Should().Be(0m);
		}

		[Test]
		public void BadRows_AreIgnored()
		{
			var self = Worked(A, A, Day0, 24m);
			var zero = Worked(A, B, Day0, 0m);
			var nobody = Worked(null, B, Day0, 8m);

			ShiftTradeLedgerCalculator.Build(new[] { self, zero, nobody, null }, Day0).Debts.Should().BeEmpty();
		}

		[Test]
		public void UserIds_AreMatchedWithoutCase()
		{
			var view = ShiftTradeLedgerCalculator.Build(new[] { Worked(A, B, Day0, 24m), Worked(B.ToUpperInvariant(), A.ToUpperInvariant(), Day0.AddDays(1), 24m) }, Day0.AddDays(2));

			view.Pairs.Should().ContainSingle();
			view.HoursOwedBy(A).Should().Be(0m);
		}

		// ---------------------------------------------------------------- rules

		[Test]
		public void Rules_Validate()
		{
			ShiftTradeRules.Validate(ShiftTradePolicy.Default(1)).Should().BeEmpty();
			ShiftTradeRules.Validate(null).Should().Equal("policy_required");
			ShiftTradeRules.Validate(new ShiftTradePolicy
			{
				ApprovalMode = 9, ApprovalAboveHoursOwed = -1, MaxOpenRequests = 0, MaxHoursOwed = 2001, LeadTimeHours = -2, RepaymentDays = 0
			}).Should().BeEquivalentTo("approval_mode_invalid", "approval_hours_invalid", "max_open_invalid", "max_hours_invalid", "lead_time_invalid", "repayment_days_invalid");
		}

		[Test]
		public void Rules_CheckRequest()
		{
			var now = new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc);
			var policy = new ShiftTradePolicy { LeadTimeHours = 48, MaxOpenRequests = 2, MaxHoursOwed = 24 };

			ShiftTradeRules.CheckRequest(null, now, now.AddHours(1), 50, 500m).Should().Be(ShiftActionErrors.None);
			ShiftTradeRules.CheckRequest(policy, now, now.AddHours(47), 0, 0m).Should().Be(ShiftActionErrors.TradeLeadTime);
			ShiftTradeRules.CheckRequest(policy, now, now.AddHours(48), 0, 0m).Should().Be(ShiftActionErrors.None);
			ShiftTradeRules.CheckRequest(policy, now, null, 0, 0m).Should().Be(ShiftActionErrors.None);
			ShiftTradeRules.CheckRequest(policy, now, now.AddDays(5), 2, 0m).Should().Be(ShiftActionErrors.TradeLimitReached);
			ShiftTradeRules.CheckRequest(policy, now, now.AddDays(5), 1, 24m).Should().Be(ShiftActionErrors.None);
			ShiftTradeRules.CheckRequest(policy, now, now.AddDays(5), 1, 24.5m).Should().Be(ShiftActionErrors.TradeHoursOwedLimit);
		}

		[Test]
		public void Rules_NeedsApproval()
		{
			ShiftTradeRules.NeedsApproval(null, true, 0m).Should().BeTrue();
			ShiftTradeRules.NeedsApproval(null, false, 100m).Should().BeFalse();
			ShiftTradeRules.NeedsApproval(ShiftTradePolicy.Default(1), false, 100m).Should().BeFalse();
			ShiftTradeRules.NeedsApproval(new ShiftTradePolicy { ApprovalMode = (int)ShiftTradeApprovalModes.Always }, false, 0m).Should().BeTrue();
			var threshold = new ShiftTradePolicy { ApprovalAboveHoursOwed = 48 };
			ShiftTradeRules.NeedsApproval(threshold, false, 48m).Should().BeFalse();
			ShiftTradeRules.NeedsApproval(threshold, false, 48.5m).Should().BeTrue();
		}

		[Test]
		public void Rules_DueOn()
		{
			ShiftTradeRules.DueOn(ShiftTradePolicy.Default(1), Day0).Should().BeNull();
			ShiftTradeRules.DueOn(null, Day0).Should().BeNull();
			ShiftTradeRules.DueOn(new ShiftTradePolicy { RepaymentDays = 60 }, Day0.AddHours(13)).Should().Be(Day0.AddDays(60));
		}
	}
}
