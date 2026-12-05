using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Lifeguard use case G2a: beach attendance and activity (per beach, per day / week / month, per weekday and hour, against flags and
	/// hazards) from the lifeguard daily logs, with the water rescue reports broken down by cause, activity, flag, attendance level, how
	/// the swimmer was recognized and the rescue method. Running needs the same permission as a saved Record report; the runner's group
	/// scope applies. Offered when Records is on and the department has a definition cloned from the lifeguard daily log template.
	/// </summary>
	public interface IBeachActivityService
	{
		Task<bool> IsAvailableAsync(int departmentId);

		/// <summary>
		/// The default period for a department today (department-local): its season from the operating profile when one is set (the
		/// current season, or the last one when it is out of season), otherwise January 1 to today.
		/// </summary>
		Task<(DateTime From, DateTime To)> DefaultPeriodAsync(int departmentId);

		/// <summary>
		/// Builds the report for <paramref name="from"/> to <paramref name="to"/> (department-local calendar days, inclusive), optionally
		/// for one beach. Throws <see cref="UnauthorizedAccessException"/> without the Record report permission and
		/// <see cref="ArgumentOutOfRangeException"/> for a period that is reversed, in the future or longer than <see cref="BeachActivityReport.MaxPeriodDays"/>.
		/// </summary>
		Task<BeachActivityReport> BuildAsync(int departmentId, string userId, DateTime from, DateTime to, int? stationGroupId, CancellationToken cancellationToken = default);

		string ToCsv(BeachActivityReport report, CultureInfo culture);

		/// <summary>A self-contained HTML document for the PDF.</summary>
		string Html(BeachActivityReport report, Department department, CultureInfo culture);
	}
}
