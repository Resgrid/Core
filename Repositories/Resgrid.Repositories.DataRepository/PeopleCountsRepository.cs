using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model.PeopleCounts;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// People Counts (M0437): areas through the generic repository; readings (key area + minute) and hourly rows (key area + hour) by
	/// dialect-specific upserts. SQL Server updates under UPDLOCK/SERIALIZABLE and inserts when nothing matched; PostgreSQL uses
	/// INSERT ... ON CONFLICT. Optional values are left out of the SQL rather than tested with "@p IS NULL" (untyped null parameters
	/// fail on PostgreSQL).
	/// </summary>
	public class PeopleCountsRepository : RmsRepositoryBase<PeopleCountArea>, IPeopleCountsRepository
	{
		public PeopleCountsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		private static void AddTimestamp(DynamicParameters parameters, string name, DateTime value)
		{
			if (IsPostgres)
				parameters.Add(name, DateTime.SpecifyKind(value, DateTimeKind.Unspecified));
			else
				parameters.Add(name, DateTime.SpecifyKind(value, DateTimeKind.Unspecified), DbType.DateTime2);
		}

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		public async Task<List<PeopleCountArea>> GetAreasForDepartmentAsync(int departmentId)
		{
			var areas = (await QueryAsync<PeopleCountArea>(
				$"SELECT * FROM {Tbl("PeopleCountAreas")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("SortOrder")}, {Col("Name")}",
				new { DepartmentId = departmentId })).ToList();
			foreach (var area in areas)
			{
				area.LastReadingOn = area.LastReadingOn.HasValue ? Utc(area.LastReadingOn.Value) : null;
				area.LastOccupancyOn = area.LastOccupancyOn.HasValue ? Utc(area.LastOccupancyOn.Value) : null;
				area.AlertLevelChangedOn = area.AlertLevelChangedOn.HasValue ? Utc(area.AlertLevelChangedOn.Value) : null;
			}
			return areas;
		}

		public async Task UpsertReadingAsync(PeopleCountReading reading, CancellationToken cancellationToken = default)
		{
			var hasOccupancy = reading.Occupancy.HasValue;
			var hasFlow = reading.Entries.HasValue || reading.Exits.HasValue;
			var parameters = new DynamicParameters();
			parameters.Add("AreaId", reading.PeopleCountAreaId);
			parameters.Add("DepartmentId", reading.DepartmentId);
			AddTimestamp(parameters, "ObservedOn", reading.ObservedOn);
			parameters.Add("Occupancy", reading.Occupancy, DbType.Int32);
			parameters.Add("Entries", reading.Entries, DbType.Int32);
			parameters.Add("Exits", reading.Exits, DbType.Int32);
			parameters.Add("IntervalMinutes", hasFlow ? reading.IntervalMinutes : 0);
			parameters.Add("Source", reading.Source);
			AddTimestamp(parameters, "ReceivedOn", reading.ReceivedOn);
			parameters.Add("EnteredByUserId", reading.EnteredByUserId, DbType.String);

			var columns = Cols("PeopleCountAreaId", "DepartmentId", "ObservedOn", "Occupancy", "Entries", "Exits", "IntervalMinutes", "Source", "ReceivedOn", "EnteredByUserId");
			var values = $"{P}AreaId, {P}DepartmentId, {P}ObservedOn, {P}Occupancy, {P}Entries, {P}Exits, {P}IntervalMinutes, {P}Source, {P}ReceivedOn, {P}EnteredByUserId";

			if (IsPostgres)
			{
				var sets = new List<string> { "source = EXCLUDED.source", "receivedon = EXCLUDED.receivedon", "enteredbyuserid = EXCLUDED.enteredbyuserid" };
				if (hasOccupancy) sets.Add("occupancy = EXCLUDED.occupancy");
				if (hasFlow) sets.AddRange(new[] { "entries = EXCLUDED.entries", "exits = EXCLUDED.exits", "intervalminutes = EXCLUDED.intervalminutes" });
				await ExecuteAsync($"INSERT INTO {Tbl("PeopleCountReadings")} ({columns}) VALUES ({values}) " +
					$"ON CONFLICT (peoplecountareaid, observedon) DO UPDATE SET {string.Join(", ", sets)}", parameters, cancellationToken);
				return;
			}

			var updates = new List<string> { $"{Col("Source")} = {P}Source", $"{Col("ReceivedOn")} = {P}ReceivedOn", $"{Col("EnteredByUserId")} = {P}EnteredByUserId" };
			if (hasOccupancy) updates.Add($"{Col("Occupancy")} = {P}Occupancy");
			if (hasFlow) updates.AddRange(new[] { $"{Col("Entries")} = {P}Entries", $"{Col("Exits")} = {P}Exits", $"{Col("IntervalMinutes")} = {P}IntervalMinutes" });
			var sql = $"UPDATE {Tbl("PeopleCountReadings")} WITH (UPDLOCK, SERIALIZABLE) SET {string.Join(", ", updates)} " +
				$"WHERE {Col("PeopleCountAreaId")} = {P}AreaId AND {Col("ObservedOn")} = {P}ObservedOn; " +
				$"IF @@ROWCOUNT = 0 INSERT INTO {Tbl("PeopleCountReadings")} ({columns}) VALUES ({values});";
			try
			{
				await ExecuteAsync(sql, parameters, cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// A concurrent request inserted the same minute first; the second round updates it.
				await ExecuteAsync(sql, parameters, cancellationToken);
			}
		}

		public async Task<List<PeopleCountReading>> GetReadingsAsync(int areaId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("AreaId", areaId);
			AddTimestamp(parameters, "From", fromUtc);
			AddTimestamp(parameters, "Before", beforeUtc);
			var rows = (await QueryAsync<PeopleCountReading>(
				$"SELECT * FROM {Tbl("PeopleCountReadings")} WHERE {Col("PeopleCountAreaId")} = {P}AreaId AND {Col("ObservedOn")} >= {P}From AND {Col("ObservedOn")} < {P}Before " +
				$"ORDER BY {Col("ObservedOn")}", parameters, cancellationToken)).ToList();
			foreach (var row in rows)
			{
				row.ObservedOn = Utc(row.ObservedOn);
				row.ReceivedOn = Utc(row.ReceivedOn);
			}
			return rows;
		}

		public async Task UpsertHourAsync(PeopleCountHour hour, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("AreaId", hour.PeopleCountAreaId);
			parameters.Add("DepartmentId", hour.DepartmentId);
			AddTimestamp(parameters, "HourStart", hour.HourStart);
			parameters.Add("Samples", hour.Samples);
			parameters.Add("OccupancyPeak", hour.OccupancyPeak, DbType.Int32);
			parameters.Add("OccupancyAverage", hour.OccupancyAverage, DbType.Decimal);
			parameters.Add("Entries", hour.Entries, DbType.Int32);
			parameters.Add("Exits", hour.Exits, DbType.Int32);
			AddTimestamp(parameters, "UpdatedOn", hour.UpdatedOn);

			var columns = Cols("PeopleCountAreaId", "DepartmentId", "HourStart", "Samples", "OccupancyPeak", "OccupancyAverage", "Entries", "Exits", "UpdatedOn");
			var values = $"{P}AreaId, {P}DepartmentId, {P}HourStart, {P}Samples, {P}OccupancyPeak, {P}OccupancyAverage, {P}Entries, {P}Exits, {P}UpdatedOn";

			if (IsPostgres)
			{
				await ExecuteAsync($"INSERT INTO {Tbl("PeopleCountHours")} ({columns}) VALUES ({values}) ON CONFLICT (peoplecountareaid, hourstart) DO UPDATE SET " +
					"samples = EXCLUDED.samples, occupancypeak = EXCLUDED.occupancypeak, occupancyaverage = EXCLUDED.occupancyaverage, entries = EXCLUDED.entries, " +
					"exits = EXCLUDED.exits, updatedon = EXCLUDED.updatedon", parameters, cancellationToken);
				return;
			}

			var sql = $"UPDATE {Tbl("PeopleCountHours")} WITH (UPDLOCK, SERIALIZABLE) SET {Col("Samples")} = {P}Samples, {Col("OccupancyPeak")} = {P}OccupancyPeak, " +
				$"{Col("OccupancyAverage")} = {P}OccupancyAverage, {Col("Entries")} = {P}Entries, {Col("Exits")} = {P}Exits, {Col("UpdatedOn")} = {P}UpdatedOn " +
				$"WHERE {Col("PeopleCountAreaId")} = {P}AreaId AND {Col("HourStart")} = {P}HourStart; " +
				$"IF @@ROWCOUNT = 0 INSERT INTO {Tbl("PeopleCountHours")} ({columns}) VALUES ({values});";
			try
			{
				await ExecuteAsync(sql, parameters, cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				await ExecuteAsync(sql, parameters, cancellationToken);
			}
		}

		public async Task<List<PeopleCountHour>> GetHoursAsync(int departmentId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "From", fromUtc);
			AddTimestamp(parameters, "Before", beforeUtc);
			var rows = (await QueryAsync<PeopleCountHour>(
				$"SELECT * FROM {Tbl("PeopleCountHours")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("HourStart")} >= {P}From AND {Col("HourStart")} < {P}Before " +
				$"ORDER BY {Col("HourStart")}, {Col("PeopleCountAreaId")}", parameters, cancellationToken)).ToList();
			foreach (var row in rows)
			{
				row.HourStart = Utc(row.HourStart);
				row.UpdatedOn = Utc(row.UpdatedOn);
			}
			return rows;
		}

		public Task UpdateLatestAsync(int areaId, DateTime readingOn, int? occupancy, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("AreaId", areaId);
			AddTimestamp(parameters, "On", readingOn);
			var sets = $"{Col("LastReadingOn")} = CASE WHEN {Col("LastReadingOn")} IS NULL OR {Col("LastReadingOn")} < {P}On THEN {P}On ELSE {Col("LastReadingOn")} END";
			if (occupancy.HasValue)
			{
				parameters.Add("Occupancy", occupancy.Value);
				var newer = $"({Col("LastOccupancyOn")} IS NULL OR {Col("LastOccupancyOn")} <= {P}On)";
				sets += $", {Col("LastOccupancy")} = CASE WHEN {newer} THEN {P}Occupancy ELSE {Col("LastOccupancy")} END" +
					$", {Col("LastOccupancyOn")} = CASE WHEN {newer} THEN {P}On ELSE {Col("LastOccupancyOn")} END";
			}
			return ExecuteAsync($"UPDATE {Tbl("PeopleCountAreas")} SET {sets} WHERE {Col("PeopleCountAreaId")} = {P}AreaId", parameters, cancellationToken);
		}

		public async Task<bool> TrySetAlertLevelAsync(int areaId, int expected, int next, DateTime changedOnUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("AreaId", areaId);
			parameters.Add("Expected", expected);
			parameters.Add("Next", next);
			AddTimestamp(parameters, "On", changedOnUtc);
			return await ExecuteAsync(
				$"UPDATE {Tbl("PeopleCountAreas")} SET {Col("AlertLevel")} = {P}Next, {Col("AlertLevelChangedOn")} = {P}On " +
				$"WHERE {Col("PeopleCountAreaId")} = {P}AreaId AND {Col("AlertLevel")} = {P}Expected", parameters, cancellationToken) == 1;
		}

		public Task<int> DeleteReadingsBeforeAsync(int departmentId, DateTime cutoffUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "Cutoff", cutoffUtc);
			return ExecuteAsync($"DELETE FROM {Tbl("PeopleCountReadings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ObservedOn")} < {P}Cutoff",
				parameters, cancellationToken);
		}

		public async Task DeleteAreaDataAsync(int departmentId, int areaId, CancellationToken cancellationToken = default)
		{
			var parameters = new { DepartmentId = departmentId, AreaId = areaId };
			await ExecuteAsync($"DELETE FROM {Tbl("PeopleCountReadings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PeopleCountAreaId")} = {P}AreaId",
				parameters, cancellationToken);
			await ExecuteAsync($"DELETE FROM {Tbl("PeopleCountHours")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PeopleCountAreaId")} = {P}AreaId",
				parameters, cancellationToken);
		}
	}
}
