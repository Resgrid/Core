using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Scheduled delivery of the Workforce Pro SM7 labor reports (<see cref="ReportTypes.WorkforceLaborHours"/> and
	/// <see cref="ReportTypes.WorkforceWorkingTimeAverage"/>): read through <see cref="IWorkforcePayService"/> as the subscriber, so the time and
	/// pay gate and the subscriber's approval scope apply on every run, and mailed as a PDF of hours only.
	/// </summary>
	public interface IWorkforceLaborScheduledReportService
	{
		/// <summary>The member may subscribe: Workforce Pro offered with Workforce.Timecards on, the add-on licensed, and Manage pay setup or
		/// Approve timecards held. The schedule picker and every schedule post ask this; delivery re-checks it.</summary>
		Task<bool> CanReceiveScheduledAsync(int departmentId, string userId);

		/// <summary>
		/// The subscriber's report as a PDF: labor hours for the pay periods overlapping the last 30 days, or the working time average over the
		/// default rule set's reference period ending today (department-local dates). Throws <see cref="WorkforcePay.WorkforcePayException"/>
		/// 402, 403 or 404 when the task, the department or the subscriber no longer qualifies (the worker logs the occurrence and skips it).
		/// </summary>
		Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask);
	}
}
