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
		/// <summary>Locks approved cards of a period (Approved to Locked): posts their accruals and publishes their hours to Business Ops costing.</summary>
		Task<int> LockPeriodAsync(WorkforcePayActor actor, string payCalendarId, DateTime periodDate);
		/// <summary>Reopens a locked card that was not exported; an exported card is corrected by an adjustment on the next card.</summary>
		Task<WorkforceTimecardDetailView> ReopenTimecardAsync(WorkforcePayActor actor, string timecardId, string reason);

		// ---- time clock
		Task<WorkforcePunchStatus> GetPunchStatusAsync(WorkforcePayActor actor);
		Task<WorkforcePunchStatus> PunchAsync(WorkforcePayActor actor, WorkforcePunchInput input);
		Task<List<WorkforceTimePunch>> GetPunchesAsync(WorkforcePayActor actor, string userId, DateTime fromLocal, DateTime toLocal);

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
	}
}
