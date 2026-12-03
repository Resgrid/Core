using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Lifeguard use case G4: the annual statistics return in the USLA categories, on demand (Records → Saved reports) and as scheduled
	/// report type <see cref="ReportTypes.UslaAnnualStatistics"/>. Running it needs the same permission as running a saved report.
	/// </summary>
	public interface IUslaStatisticsService
	{
		/// <summary>Records is on and the department has a definition cloned from the lifeguard daily log template.</summary>
		Task<bool> IsAvailableAsync(int departmentId);

		/// <summary>
		/// Whether <paramref name="userId"/> may receive the scheduled delivery: the statistics are available, and the member may run Record
		/// reports and export Records (the delivery mails a PDF, which the on-demand PDF also requires). Delivery re-checks it on every run.
		/// </summary>
		Task<bool> CanReceiveScheduledAsync(int departmentId, string userId);

		/// <summary>The statistics of a calendar year (department-local dates), as the runner can see them.</summary>
		/// <exception cref="System.UnauthorizedAccessException">The runner may not run Record reports.</exception>
		/// <exception cref="System.ArgumentOutOfRangeException">The year is in the future or before 2000.</exception>
		Task<UslaAnnualStatistics> BuildAsync(int departmentId, string userId, int year, CancellationToken cancellationToken = default);

		/// <summary>RFC 4180 CSV (formula-guarded): the categories, then one row per beach.</summary>
		string ToCsv(UslaAnnualStatistics statistics, CultureInfo culture);

		/// <summary>A printable page (the PDF and the scheduled e-mail attachment).</summary>
		string Html(UslaAnnualStatistics statistics, Department department, CultureInfo culture);

		/// <summary>
		/// Scheduled delivery: checks the task and the subscriber, then a PDF. A delivery in January covers the year just ended; any other
		/// month covers the current year to date.
		/// </summary>
		Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask);

		/// <summary>The year a scheduled delivery on <paramref name="localToday"/> covers.</summary>
		int ScheduledYear(System.DateTime localToday);
	}
}
