using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Workforce Pro SM9 labor analytics (shifts plan §7.3, SM9 "Labor analytics (WP)", §11.3, §12.4-§12.5): overtime spend by member, rank,
	/// position, station, cause, pay code, month and funding source; the overtime forecast against a budget; leave liability; leave and vacancy
	/// forecasts; overtime equalization by rank; the funding summary; budgets, funding sources and tags, saved reports and an export of every view.
	/// Every method enforces the gate itself: Workforce Pro offered with Workforce.Timecards and Workforce.LaborAnalytics on (404
	/// LaborAnalyticsUnavailable), an active member (403 MembershipRequired) who holds View labor analytics (155) or an SM7 labor cost permission
	/// (Manage pay setup, Export payroll, Approve timecards within its group lock) (403 PermissionRequired). Money (amounts, rates, budget figures)
	/// only for 155 and Manage pay setup holders, revealed under the reader's ADP grant. Writes need the add-on licensed (402 WorkforceProRequired;
	/// reads and exports stay after a lapse), the acting member's seat (403 SeatRequired) and 155 or Manage pay setup. Refusals are
	/// <see cref="LaborAnalyticsException"/>. "Resgrid calculates; your department confirms": every figure is a calculation to review.
	/// </summary>
	public interface ILaborAnalyticsService
	{
		/// <summary>What the member may see and do (never throws: a failed read is "not offered").</summary>
		Task<LaborAnalyticsAccess> GetAccessAsync(int departmentId, string userId);

		// ---- views
		Task<LaborOvertimeSpendReport> GetOvertimeSpendAsync(WorkforcePayActor actor, LaborReportFilter filter);
		/// <summary>The overtime forecast for a budget's period (<see cref="LaborReportFilter.BudgetId"/>; without one, the filter's range or the
		/// current calendar year) from the period's own run rate.</summary>
		Task<LaborOvertimeForecastReport> GetOvertimeForecastAsync(WorkforcePayActor actor, LaborReportFilter filter);
		/// <summary>Leave balances × hourly rate as of the filter's end date (today by default).</summary>
		Task<LaborLeaveLiabilityReport> GetLeaveLiabilityAsync(WorkforcePayActor actor, LaborReportFilter filter);
		/// <summary>Approved time-off hours by week ahead against the same weeks of past years.</summary>
		Task<LaborWeeklyForecastReport> GetLeaveForecastAsync(WorkforcePayActor actor, LaborReportFilter filter);
		/// <summary>Seats approved time off will open on scheduled shifts ahead against the department's vacancy history.</summary>
		Task<LaborWeeklyForecastReport> GetVacancyForecastAsync(WorkforcePayActor actor, LaborReportFilter filter);
		/// <summary>Overtime hours worked compared within each rank (hours offered or refused, SM6 charges, are not in this view).</summary>
		Task<LaborEqualizationReport> GetEqualizationAsync(WorkforcePayActor actor, LaborReportFilter filter);
		Task<LaborFundingReport> GetFundingSummaryAsync(WorkforcePayActor actor, LaborReportFilter filter);
		/// <summary>One view as CSV (column names in <paramref name="culture"/>); audited LaborReportExported with the view and row count only.</summary>
		Task<LaborExportFile> ExportAsync(WorkforcePayActor actor, string view, LaborReportFilter filter, CultureInfo culture = null);

		// ---- budgets
		Task<List<LaborBudgetView>> GetBudgetsAsync(WorkforcePayActor actor, bool includeArchived = false);
		Task<LaborBudgetView> GetBudgetAsync(WorkforcePayActor actor, string budgetId);
		Task<LaborBudgetView> SaveBudgetAsync(WorkforcePayActor actor, LaborBudgetInput input);
		Task DeleteBudgetAsync(WorkforcePayActor actor, string budgetId);

		// ---- funding sources and tags
		Task<List<WorkforceFundingSource>> GetFundingSourcesAsync(WorkforcePayActor actor, bool includeArchived = false);
		Task<WorkforceFundingSource> SaveFundingSourceAsync(WorkforcePayActor actor, WorkforceFundingSource input);
		/// <summary>Deletes a source nothing is tagged to (409 FundingSourceInUse otherwise: archive it instead).</summary>
		Task DeleteFundingSourceAsync(WorkforcePayActor actor, string fundingSourceId);
		/// <summary>The overtime time entries of a range with their current source (hours only), at most <see cref="LaborTaggingPage.MaxEntries"/>.</summary>
		Task<LaborTaggingPage> GetTaggingPageAsync(WorkforcePayActor actor, DateTime from, DateTime to, string fundingSourceId = null, bool untaggedOnly = false);
		/// <summary>Tags entries to one source (an entry has at most one; a tag to another source moves), or removes their tags.</summary>
		Task<LaborTagResult> TagEntriesAsync(WorkforcePayActor actor, LaborTagInput input);

		// ---- saved reports
		/// <summary>The reader's own reports and every shared one.</summary>
		Task<List<LaborSavedReportView>> GetSavedReportsAsync(WorkforcePayActor actor);
		Task<LaborSavedReportView> GetSavedReportAsync(WorkforcePayActor actor, string savedReportId);
		/// <summary>A private report needs the add-on licensed; a shared one also the seat and 155 or Manage pay setup.</summary>
		Task<LaborSavedReportView> SaveReportAsync(WorkforcePayActor actor, LaborSavedReportInput input);
		Task DeleteSavedReportAsync(WorkforcePayActor actor, string savedReportId);
	}
}
