using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// Comp time taken in place of overtime is never lost at the bank's cap: two cards waiting to be locked do not both use the last room,
	/// and a lock banks what the card was approved with. Runs on the round 2 harness (same fixture, partial class); cal-1 is weekly.
	/// </summary>
	public partial class WorkforcePayRound2FixTests
	{
		private const string CompBank = "bank-comp";

		/// <summary>Overtime after 40 hours a week, comp time hour for hour into a bank with 8 hours of room left.</summary>
		private void SeedCompTime()
		{
			Seed();
			_clock.Now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
			Add(new WorkforceAccrualBank { Id = CompBank, Code = "COMP", Name = "Comp time", MaxBalanceHours = 240m });
			Add(new WorkforcePayCode
			{
				Id = "code-comp", Code = "COMP", Name = "Comp time earned", Category = (int)PayCodeCategories.CompEarned, Basis = (int)PayCodeBases.Hourly, Multiplier = 1m,
				CostingPayCode = (int)Resgrid.Model.Workforce.PayCodes.Overtime, IsPaid = false, AccrualBankId = CompBank, SortOrder = 3, Revision = 1
			});
			_rows.All.OfType<WorkforcePayRuleSet>().Single().RulesJson = PayRuleJson.Write(new[]
			{
				new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = 40m },
				new PayRuleDefinition { Kind = (int)PayRuleKinds.CompTime, BankId = CompBank, PayCodeId = "code-comp", Multiplier = 1m }
			});
			Add(new WorkforceAccrualEntry
			{
				Id = "comp-opening", UserId = Member, BankId = CompBank, Kind = (int)AccrualEntryKinds.Adjustment, Hours = 232m, EffectiveOn = new DateTime(2026, 11, 1),
				SourceKind = (int)AccrualSourceKinds.Manual
			});
		}

		/// <summary>A 48-hour week with all 8 overtime hours chosen as comp time.</summary>
		private async Task<string> CompWeekAsync(DateTime monday)
		{
			for (var day = 0; day < 6; day++) Shift(Member, monday.AddDays(day));
			var card = (await Service().GetMyTimecardAsync(As(Member), monday)).Timecard;
			card.OvertimeHours.Should().Be(8m);
			await Service().SetCompElectionAsync(As(Member), card.Id, 8m);
			return card.Id;
		}

		private WorkforceTimecard Stored(string id) => _rows.Of<WorkforceTimecard>().Single(c => c.Id == id);

		private List<WorkforceAccrualEntry> CompEarned() => _rows.Of<WorkforceAccrualEntry>().Where(e => e.Kind == (int)AccrualEntryKinds.CompEarned).ToList();

		[Test]
		public async Task CompCap_TwoCardsWaitingForTheLock_NeverBothUseTheLastRoom()
		{
			SeedCompTime();
			var first = await CompWeekAsync(Mon);
			var second = await CompWeekAsync(NextMonday);

			await Service().ApproveTimecardAsync(As(Admin), first, 0);
			// The second card was priced while the room was still free: it is priced again and shown to the approver before it is approved.
			(await Refused(() => Service().ApproveTimecardAsync(As(Admin), second, 0))).Code.Should().Be("TimecardChanged");
			await Service().ApproveTimecardAsync(As(Admin), second, 0);

			Stored(first).CompEarnedHours.Should().Be(8m);
			Stored(first).OvertimeHours.Should().Be(0m);
			Stored(second).CompEarnedHours.Should().Be(0m);
			Stored(second).OvertimeHours.Should().Be(8m, "what does not fit in the bank stays overtime");
			Findings(Stored(second)).Should().Contain(f => f.Code == "comp_cap");

			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			(await Service().LockPeriodAsync(As(Admin), Cal1, NextMonday)).Should().Be(1);

			CompEarned().Should().ContainSingle().Which.Hours.Should().Be(8m);
		}

		[Test]
		public async Task CompCap_ALockBanksTheApprovedHours_WhenTheBankFilledUpSinceTheApproval()
		{
			SeedCompTime();
			var card = await CompWeekAsync(Mon);
			await Service().ApproveTimecardAsync(As(Admin), card, 0);
			Add(new WorkforceAccrualEntry
			{
				Id = "comp-by-hand", UserId = Member, BankId = CompBank, Kind = (int)AccrualEntryKinds.Adjustment, Hours = 5m, EffectiveOn = Mon, SourceKind = (int)AccrualSourceKinds.Manual
			});

			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);

			Stored(card).OvertimeHours.Should().Be(0m, "the approved card is not changed");
			CompEarned().Should().ContainSingle().Which.Hours.Should().Be(8m, "the hours left the overtime when the card was approved");
			_rows.Of<WorkforceAccrualEntry>().Where(e => e.Kind == (int)AccrualEntryKinds.Adjustment).Sum(e => e.Hours).Should().Be(237m, "recorded entries stay as they are");
		}
	}
}
