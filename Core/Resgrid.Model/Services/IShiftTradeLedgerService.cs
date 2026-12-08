using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM4 trade ledger (free tier, shifts plan §4.9, R06, VS37): the append-only record of hours owed between members from
	/// completed trades, the department trade rules (approval, open requests, hours owed, lead time, repayment window) and the overdue
	/// sweep (trigger TradeLedgerOverdue, 337). The ledger is informational: FLSA 7(p)(3) does not require trade time to be paid back.
	/// Every call is department-scoped; nothing on the ledger is free text (D38).
	/// </summary>
	public interface IShiftTradeLedgerService
	{
		/// <summary>Whether the department's Shifts.TradeLedger flag is on (default on).</summary>
		Task<bool> IsEnabledAsync(int departmentId);

		/// <summary>The department's trade rules, or the defaults (no row: no limits, shift setting decides approval, notices on).</summary>
		Task<ShiftTradePolicy> GetPolicyAsync(int departmentId);

		/// <summary>Saves the department's trade rules (department admins only; audited as ShiftTradeRulesChanged).</summary>
		Task<ShiftTradeLedgerOutcome<ShiftTradePolicy>> SavePolicyAsync(ShiftTradePolicy policy, string userId, CancellationToken cancellationToken = default);

		/// <summary>What the member may do with the ledger.</summary>
		Task<ShiftTradeLedgerAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>
		/// A member's ledger: balances, debts and history. The member themself, or a ledger manager with the member in scope; otherwise null.
		/// </summary>
		Task<ShiftTradeMemberLedger> GetMemberLedgerAsync(int departmentId, string userId, string actingUserId);

		/// <summary>
		/// The member's own ledger for their GDPR archive: the rows of <paramref name="departmentId"/> naming <paramref name="userId"/>, whether or
		/// not the ledger is on (the archive is a legal duty and never gated). Only the export section calls it, for the member whose archive it
		/// builds; null without a department or member.
		/// </summary>
		Task<ShiftTradeMemberLedger> GetMemberLedgerForExportAsync(int departmentId, string userId);

		/// <summary>Every pair and member total in the acting ledger manager's scope; null when they may not see it.</summary>
		Task<ShiftTradeDepartmentLedger> GetDepartmentLedgerAsync(int departmentId, string actingUserId);

		/// <summary>The ledger rows of one trade (either party or a ledger manager in scope; otherwise empty).</summary>
		Task<List<ShiftTradeLedgerEntry>> GetTradeEntriesAsync(int departmentId, int shiftSignupTradeId, string actingUserId);

		/// <summary>Hours the member owes now (all debts, after pay-backs and forgiveness). Zero when the ledger is off.</summary>
		Task<decimal> GetHoursOwedAsync(int departmentId, string userId);

		/// <summary>
		/// The sides of a trade as the ledger would record them (the requester's day and, for a swap, the taker's day), with hours from the
		/// shift windows (DST-aware). Empty when nobody is picked yet.
		/// </summary>
		Task<List<ShiftTradeLeg>> GetTradeLegsAsync(ShiftSignupTrade trade);

		/// <summary>
		/// Brings the ledger in line with one trade: records a Worked row per side once the trade is complete, and reverses rows the trade no
		/// longer backs (taker changed, trade gone or no longer complete, the shift window moved). Idempotent. Returns rows added.
		/// </summary>
		Task<int> SyncTradeAsync(int departmentId, int shiftSignupTradeId, string actorUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Forgives hours still owed on one debt (all of them when <paramref name="hours"/> is null): the member owed, or a ledger manager on
		/// their behalf (audited).
		/// </summary>
		Task<ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>> ForgiveAsync(int departmentId, int debtEntryId, decimal? hours, string actingUserId,
			CancellationToken cancellationToken = default);

		/// <summary>Records hours owed directly (opening balances, corrections) with a reason code. Ledger managers only; audited.</summary>
		Task<ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>> AdjustAsync(int departmentId, string owedByUserId, string owedToUserId, decimal hours,
			ShiftTradeAdjustmentReasons reason, DateTime? workDate, string actingUserId, CancellationToken cancellationToken = default);

		/// <summary>Reverses an adjustment recorded in error (ledger managers; audited). Worked rows follow their trade and cannot be reversed here.</summary>
		Task<ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>> ReverseAdjustmentAsync(int departmentId, int adjustmentEntryId, string actingUserId,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// The trade rules for a new request: lead time before the shift, open requests and hours owed. <see cref="ShiftActionErrors.None"/>
		/// when allowed or when the ledger is off.
		/// </summary>
		Task<ShiftActionErrors> CheckRequestAsync(int departmentId, string userId, DateTime? shiftStartUtc, int openRequests);

		/// <summary>Whether a pick waits for an approver (the shift's own setting, the department's mode, or the hours-owed threshold).</summary>
		Task<bool> NeedsApprovalAsync(ShiftSignupTrade trade, bool shiftRequiresApproval);

		/// <summary>
		/// The hourly sweep: reconciles recent trades with the ledger and records overdue notices (raising TradeLedgerOverdue once per debt
		/// where the department notifies).
		/// </summary>
		Task<ShiftTradeLedgerSweepResult> SweepAsync(DateTime nowUtc, CancellationToken cancellationToken = default);
	}
}
