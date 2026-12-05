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

		/// <summary>One area of the department as stored now (null when there is none).</summary>
		Task<PeopleCountArea> GetAreaAsync(int departmentId, int areaId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Writes an area's settings only (name, code, station, capacity, nearly-full percent, sort order, active, updated by/on) and sets
		/// its level from the newest occupancy stored at the time of the write, quietly. The newest count and its time are never written
		/// here, so a count stored while the settings were being edited stays. Returns the level written, or null when the area is gone.
		/// </summary>
		Task<int?> UpdateAreaSettingsAsync(PeopleCountArea area, CancellationToken cancellationToken = default);

		/// <summary>
		/// Stores a reading under its area and minute. A reading already there keeps the part the new one does not carry: occupancy is
		/// replaced only by an occupancy count, entries/exits (with their interval) only by an entries/exits count, and then all three
		/// together (a count with exits only clears the stored entries). Safe to repeat. Written under the area's lock, as the area delete
		/// takes it: nothing is stored for an area that is gone, and a reading stored first is removed by a delete that follows. True when
		/// the reading was stored; false when the area is gone (or not the reading's department's) and nothing was written.
		/// </summary>
		Task<bool> UpsertReadingAsync(PeopleCountReading reading, CancellationToken cancellationToken = default);

		Task<List<PeopleCountReading>> GetReadingsAsync(int areaId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken = default);

		/// <summary>
		/// Rebuilds an area's row for one hour from the readings stored in it: <paramref name="build"/> turns the hour's readings into the
		/// row, which replaces the stored one. Recomputes of the same area run one at a time (the area row is locked for the read and the
		/// write), so the row written last was built from every reading stored before it. Nothing is written for an area that is gone.
		/// </summary>
		Task RecomputeHourAsync(int departmentId, int areaId, DateTime hourStartUtc, Func<List<PeopleCountReading>, PeopleCountHour> build,
			CancellationToken cancellationToken = default);

		Task<List<PeopleCountHour>> GetHoursAsync(int departmentId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken = default);

		/// <summary>Moves the area's newest-count fields forward to <paramref name="readingOn"/> (never back).</summary>
		Task UpdateLatestAsync(int areaId, DateTime readingOn, int? occupancy, CancellationToken cancellationToken = default);

		/// <summary>
		/// Sets the area's alert level when it is still <paramref name="expected"/> and its newest occupancy is still
		/// <paramref name="occupancy"/> counted at <paramref name="occupancyOnUtc"/> (the count the level describes) and its capacity and
		/// warning percent are still <paramref name="capacity"/> and <paramref name="warningPercent"/> (what the level was judged against);
		/// true when this call changed it (one alert per crossing). A newer count, a same-minute replacement, a settings save or another
		/// level change in between makes it false.
		/// </summary>
		Task<bool> TrySetAlertLevelAsync(int areaId, int expected, int next, DateTime changedOnUtc, DateTime occupancyOnUtc, int occupancy, int capacity,
			int warningPercent, CancellationToken cancellationToken = default);

		Task<int> DeleteReadingsBeforeAsync(int departmentId, DateTime cutoffUtc, CancellationToken cancellationToken = default);

		/// <summary>Deletes an area with its readings and hourly rows in one transaction; false when the area was not there.</summary>
		Task<bool> DeleteAreaAsync(int departmentId, int areaId, CancellationToken cancellationToken = default);
	}
}
