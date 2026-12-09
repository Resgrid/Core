using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Workforce Pro time and pay (shifts plan SM7, §4.7-§4.17): pay codes, pay calendars and FLSA / contract work periods, rule sets with
	/// compliance checks, member pay rates in the shared compensation store, timecards built from the roster, approved time off and the web
	/// time clock, member sign-off, supervisor approval and lock, leave and comp-time banks, payroll export batches and the labor cost report.
	/// "Resgrid calculates; your department confirms": every figure is a calculation for the department to review, never a compliance claim.
	/// Every method enforces the Workforce Pro gate itself (offered and flagged to read; licensed to write; the acting member's seat and the
	/// permission to manage others), so no controller, API or worker can bypass it.
	/// </summary>
	public interface IWorkforcePayService
	{
		Task<WorkforcePayModuleAccess> GetAccessAsync(WorkforcePayActor actor);

		// ---- setup (Manage pay setup)
		Task<WorkforcePaySetupView> GetSetupAsync(WorkforcePayActor actor);
		Task<WorkforcePaySetupView> QuickStartAsync(WorkforcePayActor actor, WorkforcePayQuickStartInput input);
		Task<WorkforcePayCode> SavePayCodeAsync(WorkforcePayActor actor, WorkforcePayCode payCode);
		Task<WorkforcePayCalendar> SavePayCalendarAsync(WorkforcePayActor actor, WorkforcePayCalendar calendar);
		/// <summary>Saves a rule set; a change to its rules, work period or pay codes raises its version (cards keep the version they were priced with).</summary>
		Task<WorkforcePayRuleSet> SaveRuleSetAsync(WorkforcePayActor actor, WorkforcePayRuleSet ruleSet);
		Task<WorkforceAccrualBank> SaveAccrualBankAsync(WorkforcePayActor actor, WorkforceAccrualBank bank);
		Task<WorkforceAccrualRule> SaveAccrualRuleAsync(WorkforcePayActor actor, WorkforceAccrualRule rule);
		Task<WorkforcePayrollExportProfile> SaveExportProfileAsync(WorkforcePayActor actor, WorkforcePayrollExportProfile profile);
		/// <summary>Export payroll: acknowledge (or withdraw) that this profile's files may leave Resgrid through a workflow step (shifts plan §12.5).</summary>
		Task<WorkforcePayrollExportProfile> SetExportEgressAcknowledgementAsync(WorkforcePayActor actor, string profileId, bool acknowledged, int revision);

		// ---- members and pay rates (the shared compensation store: Business Ops reads these, no double entry)
		Task<List<WorkforcePayMemberView>> GetMembersAsync(WorkforcePayActor actor);
		Task<WorkforcePayMemberView> GetMemberAsync(WorkforcePayActor actor, string userId);
		Task<WorkforcePayMemberView> SaveMemberAsync(WorkforcePayActor actor, WorkforcePayMemberInput input);

		// ---- timecards
		Task<WorkforceTimecardBoardView> GetBoardAsync(WorkforcePayActor actor, string payCalendarId, DateTime? periodDate);
		/// <summary>The seated members in the caller's approve / manage / export scope (the board's scope rule), by name: no cards are read and
		/// no pay is unsealed. 403 PermissionRequired without one of those permissions.</summary>
		Task<List<WorkforcePayScopedMember>> GetScopedMembersAsync(WorkforcePayActor actor);
		/// <summary>The acting member's own card for the period containing <paramref name="periodDate"/> (today when null), built on first open.</summary>
		Task<WorkforceTimecardDetailView> GetMyTimecardAsync(WorkforcePayActor actor, DateTime? periodDate);
		Task<WorkforceTimecardDetailView> GetTimecardAsync(WorkforcePayActor actor, string timecardId);
		/// <summary>Builds (or refreshes, while open) every seated member's card for the period.</summary>
		Task<int> GenerateTimecardsAsync(WorkforcePayActor actor, string payCalendarId, DateTime periodDate);
		Task<WorkforceTimecardDetailView> RefreshTimecardAsync(WorkforcePayActor actor, string timecardId);
		Task<WorkforceTimecardDetailView> SaveEntryAsync(WorkforcePayActor actor, string timecardId, WorkforceTimeEntryInput input);
		/// <summary>Leaves a line out of the card (roster lines are excluded, never deleted) or puts it back.</summary>
		Task<WorkforceTimecardDetailView> ExcludeEntryAsync(WorkforcePayActor actor, string timecardId, string entryId, bool excluded, string reason);
		Task<WorkforceTimecardDetailView> SetCompElectionAsync(WorkforcePayActor actor, string timecardId, decimal hours);
		Task<WorkforceTimecardDetailView> OverrideFindingAsync(WorkforcePayActor actor, string timecardId, string findingKey, string reason);
		/// <summary>The member signs their own card (Open to Submitted).</summary>
		Task<WorkforceTimecardDetailView> SubmitTimecardAsync(WorkforcePayActor actor, string timecardId, int revision);
		/// <summary>A supervisor approves (Submitted to Approved); never their own card unless the department allows it for administrators.</summary>
		Task<WorkforceTimecardDetailView> ApproveTimecardAsync(WorkforcePayActor actor, string timecardId, int revision);
		Task<WorkforceTimecardDetailView> ReturnTimecardAsync(WorkforcePayActor actor, string timecardId, string reason, int revision);
		/// <summary>The "My reviews" timecard lane: submitted cards the actor can approve directly, oldest submission first (ids and periods only).
		/// Null when the actor approves nothing here (module off, add-on not licensed, no seat, no Approve timecards) or while an approval chain
		/// decides timecards.</summary>
		Task<WorkforceTimecardApprovalQueue> GetTimecardApprovalQueueAsync(WorkforcePayActor actor, int take);
		/// <summary>Locks approved cards of a period (Approved to Locked): posts their accruals and publishes their hours to Business Ops costing.</summary>
		Task<int> LockPeriodAsync(WorkforcePayActor actor, string payCalendarId, DateTime periodDate);
		/// <summary>Reopens a locked card that was not exported; an exported card is corrected by an adjustment on the next card.</summary>
		Task<WorkforceTimecardDetailView> ReopenTimecardAsync(WorkforcePayActor actor, string timecardId, string reason);

		// ---- time clock
		Task<WorkforcePunchStatus> GetPunchStatusAsync(WorkforcePayActor actor);
		Task<WorkforcePunchStatus> PunchAsync(WorkforcePayActor actor, WorkforcePunchInput input);
		Task<List<WorkforceTimePunch>> GetPunchesAsync(WorkforcePayActor actor, string userId, DateTime fromLocal, DateTime toLocal);

		/// <summary>The department's station kiosks (pay setup managers and approvers, who open their screens). The code secret never leaves the service.</summary>
		Task<List<WorkforceTimeClockKiosk>> GetKiosksAsync(WorkforcePayActor actor);
		/// <summary>Creates or updates a kiosk (name, station, archived); a new kiosk gets its code secret.</summary>
		Task<WorkforceTimeClockKiosk> SaveKioskAsync(WorkforcePayActor actor, WorkforceTimeClockKiosk kiosk);
		/// <summary>The kiosk screen's current code (pay setup managers and approvers, who open the screen on the station device).</summary>
		Task<WorkforceKioskScreen> GetKioskScreenAsync(WorkforcePayActor actor, string kioskId);

		// ---- accruals
		/// <summary>A member's balances in every active bank as of a date (no gate: callers are services that already enforce theirs).</summary>
		Task<List<AccrualBalance>> GetBalancesAsync(int departmentId, string userId, DateTime asOf);
		Task<WorkforceAccrualLedgerView> GetLedgerAsync(WorkforcePayActor actor, string userId, string bankId);
		Task<WorkforceAccrualLedgerView> AdjustAccrualAsync(WorkforcePayActor actor, WorkforceAccrualAdjustInput input);
		/// <summary>Opening balances from CSV (externalEmployeeId or email, bank code, hours, as-of date).</summary>
		Task<WorkforceImportResult> ImportBalancesAsync(WorkforcePayActor actor, string csv, bool dryRun);

		// ---- payroll export (Lock and export payroll)
		Task<List<WorkforcePayrollExportBatch>> GetExportBatchesAsync(WorkforcePayActor actor, string payCalendarId = null);
		Task<WorkforcePayrollExportPreview> PreviewExportAsync(WorkforcePayActor actor, string profileId, string payCalendarId, DateTime periodDate);
		/// <summary>Writes an immutable batch of the period's locked cards (marks them exported; a re-export supersedes the last batch).</summary>
		Task<WorkforcePayrollExportBatch> CreateExportBatchAsync(WorkforcePayActor actor, string profileId, string payCalendarId, DateTime periodDate);
		Task<WorkforcePayrollExportFile> DownloadExportBatchAsync(WorkforcePayActor actor, string batchId);

		// ---- reports
		Task<WorkforceLaborCostReport> GetLaborCostReportAsync(WorkforcePayActor actor, DateTime from, DateTime to, string groupBy);

		// ---- worker
		/// <summary>The sweep (worker 103 phase): refreshes open cards of the current and previous period, posts monthly and annual grants and
		/// year-end expiry, and flags punches left open. Idempotent.</summary>
		Task<WorkforcePaySweepResult> SweepAsync(int departmentId, DateTime utcNow, CancellationToken cancellationToken = default);
		/// <summary>Brings a timecard's Business Ops hours copy to the card as it now stands (the domain event outbox runs it after a lock or reopen
		/// commits, and retries it). No gate: the outbox is the only caller. Throws when the copy could not be written, so the outbox retries.</summary>
		Task SyncBusinessOpsCopyAsync(int departmentId, string timecardId, string actorUserId = null);

		// Labor reports (SM7)
		/// <summary>Labor hours by member and pay period from every timecard whose period overlaps [<paramref name="from"/>, <paramref name="to"/>]
		/// (at most 400 days; 400 InvalidRange), each card shown whole. Hours only, never money. Pay setup managers see every member, approvers
		/// the members in their approval scope (their group when locked to it); 403 PermissionRequired otherwise. <paramref name="groupId"/>
		/// narrows the scope to one group.</summary>
		Task<WorkforceLaborHoursReport> GetLaborHoursReportAsync(WorkforcePayActor actor, DateTime from, DateTime to, int? groupId = null);
		/// <summary>The average weekly working time (EU WTD / UK WTR) per member over the <paramref name="weeks"/> weeks (1-52) ending on
		/// <paramref name="endDate"/>, against <paramref name="weeklyLimit"/> hours: worked hours only (leave, payouts, premiums and shifts traded
		/// away left out). Null weeks or limit take the rolling-average check (106) of the department's default rule set, else 17 weeks and 48
		/// hours (400 InvalidInput when out of range). Same viewers and scope as <see cref="GetLaborHoursReportAsync"/>. Opt-outs are SM4 data:
		/// callers mark them with <see cref="WorkingTimeAverageCalculator.ApplyOptOuts"/>.</summary>
		Task<WorkforceWorkingTimeAverageReport> GetWorkingTimeAverageReportAsync(WorkforcePayActor actor, DateTime endDate, int? weeks = null, decimal? weeklyLimit = null,
			int? groupId = null);

		// Labor analytics facts (SM9, shifts plan §7.3)
		/// <summary>The labor analytics facts feed: one fact per pay line dated in [<paramref name="from"/>, <paramref name="to"/>] (at most
		/// 3,660 days; 400 InvalidRange) of every timecard overlapping it, with the time entry's shift day; with <paramref name="includeBalances"/>,
		/// leave balances per member and bank as of <paramref name="to"/> and, with money, the members' hourly rates (Business Ops compensation
		/// rates, else the Workforce Pro rate): those read the department's whole leave ledger, so only a view that uses them asks; and, with
		/// <paramref name="includeMoney"/>, line amounts. Needs Workforce.LaborAnalytics on (404 LaborAnalyticsUnavailable) and View labor analytics or an
		/// SM7 labor cost permission (403 PermissionRequired); approvers locked to their group get their group's members. Money only for View
		/// labor analytics and Manage pay setup holders, revealed under the actor's grant (never for an hours-only caller): a card that stays
		/// sealed leaves every amount out (MoneyWithheld).</summary>
		Task<Resgrid.Model.LaborAnalytics.LaborFactsResult> GetLaborAnalyticsFactsAsync(WorkforcePayActor actor, DateTime from, DateTime to, bool includeMoney, bool includeBalances = false);

		// ---- Approvals engine (TimecardApproval subject source, shifts plan §12.4 rule 5). System calls for the source: no actor.
		/// <summary>Workforce Pro licensed and Workforce.Timecards on (fails closed).</summary>
		Task<bool> IsTimecardApprovalAvailableAsync(int departmentId);
		/// <summary>The timecard as an approval subject (hours, never money); null when it is not in the department.</summary>
		Task<Approvals.ApprovalSubjectInfo> DescribeTimecardForApprovalAsync(int departmentId, string timecardId);
		/// <summary>Submitted cards not yet with the chain, newest first.</summary>
		Task<List<Approvals.ApprovalSubjectInfo>> GetTimecardApprovalCandidatesAsync(int departmentId, int take);
		/// <summary>The chain approved the card: it is approved as the deciding approver (blocking findings, a changed card or an approver with lines
		/// on it refuse, and the refusal is recorded on the approval).</summary>
		Task OnTimecardChainApprovedAsync(Approvals.ApprovalRequest approval, string approverUserId, CancellationToken cancellationToken = default);
		/// <summary>The chain rejected the card: it goes back to the member (Open) with the reason.</summary>
		Task OnTimecardChainRejectedAsync(Approvals.ApprovalRequest approval, string userId, string reason, CancellationToken cancellationToken = default);
	}
}
