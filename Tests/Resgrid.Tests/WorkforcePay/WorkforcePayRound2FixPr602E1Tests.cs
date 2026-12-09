using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// PR #602 review fix CR156 (fork E1), on the round 2 harness: an amount-only line on an unpaid pay code carries its fixed amount too (a fixed
	/// amount is priced before the code's paid flag is read), so the payroll preview warns for it as for any other amount-only line. The file
	/// still has no amount: the warning tells the operator to enter it in the payroll system.
	/// </summary>
	public partial class WorkforcePayRound2FixTests
	{
		[Test]
		public async Task E1_AnAmountOnlyLineOnAnUnpaidCode_IsLeftOutOfTheFile_AndWarns()
		{
			Seed();
			Add(new WorkforcePayCode
			{
				Id = "code-unpaid", Code = "UNP", Name = "Unpaid allowance", Category = (int)PayCodeCategories.Adjustment, Basis = (int)PayCodeBases.Hourly, Multiplier = 1m,
				IsPaid = false, SortOrder = 9, Revision = 1
			});
			var card = await MemberCardAsync(Mon.AddDays(1));
			var view = await Service().SaveEntryAsync(As(Admin), card.Id, new WorkforceTimeEntryInput
			{
				WorkDate = Mon.AddDays(2), Hours = 0m, Source = (int)TimeEntrySources.Adjustment, PayCodeId = "code-unpaid", Amount = 50m, Note = "Boot allowance"
			});
			view.Lines.Should().Contain(l => l.Hours == 0m && l.EstimatedCost == 50m, "the fixed amount is priced whatever the code's paid flag");
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			Add(new WorkforcePayrollExportProfile { Id = "with-rates", Name = "With rates", IncludeAmounts = true });

			var preview = await Service().PreviewExportAsync(As(Admin), "with-rates", Cal1, Mon);

			preview.LineCount.Should().Be(1, "only the rostered hours: the file has no amount column for the allowance");
			preview.Warnings.Should().Contain(WorkforcePayService.AmountOnlyLinesWarning);
		}
	}
}
