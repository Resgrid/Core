using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// The leave balance check when time off is approved (shifts plan §4.7 "balance checks need accrual banks", SM7 accruals): Workforce Pro reads
	/// the member's leave bank for the request's time-off type. Shifts time off is free and works without it; only a licensed department with
	/// leave banks on gets a check, and only a bank that does not allow a negative balance can refuse an approval.
	/// </summary>
	public interface ILeaveBalanceCheck
	{
		/// <summary>The check for approving <paramref name="request"/> against the bank <paramref name="accrualBankId"/>; null when no check applies
		/// (no such bank, leave banks off, not licensed).</summary>
		Task<LeaveBalanceCheckResult> CheckAsync(TimeOffRequest request, string accrualBankId, CancellationToken cancellationToken = default);
	}

	/// <summary>A leave balance check (hours, never money). Resgrid calculates; the department confirms.</summary>
	public sealed class LeaveBalanceCheckResult
	{
		public string BankId { get; set; }
		/// <summary>The bank's balance as of now (the ledger: accruals granted, leave of locked timecards, payouts and adjustments).</summary>
		public decimal BalanceHours { get; set; }
		/// <summary>The member's other approved leave on the bank not on a locked timecard yet.</summary>
		public decimal PendingHours { get; set; }
		/// <summary>This request's hours: the rostered hours it covers, else the hours it states, else 8 a day.</summary>
		public decimal RequestedHours { get; set; }
		public bool AllowNegative { get; set; }
		public decimal ShortHours => BalanceHours - PendingHours - RequestedHours < 0m ? PendingHours + RequestedHours - BalanceHours : 0m;
		/// <summary>The approval is refused: the bank does not allow a negative balance and the request is more than what is left.</summary>
		public bool Blocks => !AllowNegative && ShortHours > 0m;
	}
}
