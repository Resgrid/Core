using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.PeopleCounts;

namespace Resgrid.Model.Repositories
{
	/// <summary>People count areas, readings and hourly rows (M0437). Areas through the generic repository; readings and hours by key.</summary>
	public interface IPeopleCountsRepository : IRepository<PeopleCountArea>
	{
		Task<List<PeopleCountArea>> GetAreasForDepartmentAsync(int departmentId);

		/// <summary>
		/// Stores a reading under its area and minute. A reading already there keeps the part the new one does not carry: occupancy is
		/// replaced only by an occupancy count, entries/exits (with their interval) only by an entries/exits count. Safe to repeat.
		/// </summary>
		Task UpsertReadingAsync(PeopleCountReading reading, CancellationToken cancellationToken = default);

		Task<List<PeopleCountReading>> GetReadingsAsync(int areaId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken = default);

		/// <summary>Stores (replaces) an area's row for one hour.</summary>
		Task UpsertHourAsync(PeopleCountHour hour, CancellationToken cancellationToken = default);

		Task<List<PeopleCountHour>> GetHoursAsync(int departmentId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken = default);

		/// <summary>Moves the area's newest-count fields forward to <paramref name="readingOn"/> (never back).</summary>
		Task UpdateLatestAsync(int areaId, DateTime readingOn, int? occupancy, CancellationToken cancellationToken = default);

		/// <summary>Sets the area's alert level when it is still <paramref name="expected"/>; true when this call changed it (one alert per crossing).</summary>
		Task<bool> TrySetAlertLevelAsync(int areaId, int expected, int next, DateTime changedOnUtc, CancellationToken cancellationToken = default);

		Task<int> DeleteReadingsBeforeAsync(int departmentId, DateTime cutoffUtc, CancellationToken cancellationToken = default);

		/// <summary>Deletes an area's readings and hourly rows (the area row goes through the generic delete).</summary>
		Task DeleteAreaDataAsync(int departmentId, int areaId, CancellationToken cancellationToken = default);
	}
}
