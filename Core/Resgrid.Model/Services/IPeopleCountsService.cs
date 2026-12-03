using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.PeopleCounts;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// People Counts: counts of people per area (a beach zone, a hall, an entrance) from counting systems (v4 API) or staff head counts, a
	/// live page with capacity levels, workflow triggers when an area nears or reaches capacity, and a report. Counts only.
	/// </summary>
	public interface IPeopleCountsService
	{
		Task<List<PeopleCountArea>> GetAreasAsync(int departmentId);

		/// <summary>Creates or updates an area (department admins; the caller checks). Errors are PeopleCounts string keys.</summary>
		Task<PeopleCountSaveResult> SaveAreaAsync(int departmentId, PeopleCountAreaInput input, string userId, CancellationToken cancellationToken = default);

		/// <summary>Deletes an area with its counts.</summary>
		Task<PeopleCountSaveResult> DeleteAreaAsync(int departmentId, int areaId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Stores counts (at most <see cref="PeopleCountFormat.MaxReadingsPerRequest"/>; more throws ArgumentException). Each count is checked
		/// on its own and refused with a reason; the rest are stored, the hours they touch recomputed and capacity crossings raised.
		/// </summary>
		Task<PeopleCountSubmitResult> SubmitAsync(int departmentId, IList<PeopleCountInput> counts, PeopleCountSources source, string userId, CancellationToken cancellationToken = default);

		/// <summary>The areas <paramref name="userId"/> may enter head counts for (permission RecordPeopleCounts).</summary>
		Task<HashSet<int>> GetRecordableAreaIdsAsync(int departmentId, string userId);

		/// <summary>A head count entered by a member for now; refused when the member may not record for the area.</summary>
		Task<PeopleCountSubmitResult> RecordHeadCountAsync(int departmentId, string userId, int areaId, int occupancy, CancellationToken cancellationToken = default);

		Task<PeopleCountLiveView> GetLiveAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>The last 30 days to the department's today.</summary>
		Task<(DateTime From, DateTime To)> DefaultPeriodAsync(int departmentId);

		/// <summary>Counts of a period (department dates, at most <see cref="PeopleCountReport.MaxPeriodDays"/> days ending by today).</summary>
		Task<PeopleCountReport> BuildReportAsync(int departmentId, DateTime from, DateTime to, int? stationGroupId, int? areaId, CancellationToken cancellationToken = default);

		string ToCsv(PeopleCountReport report, CultureInfo culture);

		/// <summary>Department menu: every member once the department has an area; department admins always (to set one up).</summary>
		Task<bool> ShowInMenuAsync(int departmentId, bool departmentAdmin);
	}
}
