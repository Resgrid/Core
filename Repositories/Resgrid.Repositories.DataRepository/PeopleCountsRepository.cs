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
	/// fail on PostgreSQL). Reading writes, hour recomputes and the area delete run in a transaction that locks the area row first; settings saves
	/// write the settings columns only, never the newest count.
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

		private static PeopleCountArea AsUtc(PeopleCountArea area)
		{
			if (area == null) return null;
			area.LastReadingOn = area.LastReadingOn.HasValue ? Utc(area.LastReadingOn.Value) : null;
			area.LastOccupancyOn = area.LastOccupancyOn.HasValue ? Utc(area.LastOccupancyOn.Value) : null;
			area.AlertLevelChangedOn = area.AlertLevelChangedOn.HasValue ? Utc(area.AlertLevelChangedOn.Value) : null;
			return area;
		}

		/// <summary>
		/// Runs <paramref name="work"/> in the caller's transaction, or in one of its own that commits only when the work completes and
		/// rolls back when it throws.
		/// </summary>
		private async Task<TResult> InTransactionAsync<TResult>(Func<Task<TResult>> work, CancellationToken cancellationToken)
		{
			var owns = UnitOfWork.Transaction == null;
			await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				var result = await work();
				if (owns) UnitOfWork.CommitChanges();
				return result;
			}
			catch
			{
				if (owns) UnitOfWork.DiscardChanges();
				throw;
			}
		}

		/// <summary>
		/// Locks the area row for the rest of the transaction (a write that changes nothing; it takes the row lock on both engines). Reading
		/// writes, hour recomputes and the area delete take it first, so they run one at a time per area and in the same lock order. False
		/// when the area is gone.
		/// </summary>
		private async Task<bool> LockAreaAsync(int departmentId, int areaId, CancellationToken cancellationToken) =>
			await ExecuteAsync($"UPDATE {Tbl("PeopleCountAreas")} SET {Col("AlertLevel")} = {Col("AlertLevel")} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PeopleCountAreaId")} = {P}AreaId",
				new { DepartmentId = departmentId, AreaId = areaId }, cancellationToken) == 1;

		public async Task<List<PeopleCountArea>> GetAreasForDepartmentAsync(int departmentId)
		{
			var areas = (await QueryAsync<PeopleCountArea>(
				$"SELECT * FROM {Tbl("PeopleCountAreas")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("SortOrder")}, {Col("Name")}",
				new { DepartmentId = departmentId })).ToList();
			foreach (var area in areas)
				AsUtc(area);
			return areas;
		}

		public async Task<PeopleCountArea> GetAreaAsync(int departmentId, int areaId, CancellationToken cancellationToken = default) =>
			AsUtc(await QueryFirstOrDefaultAsync<PeopleCountArea>(
				$"SELECT * FROM {Tbl("PeopleCountAreas")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PeopleCountAreaId")} = {P}AreaId",
				new { DepartmentId = departmentId, AreaId = areaId }, cancellationToken));

		public Task<int?> UpdateAreaSettingsAsync(PeopleCountArea area, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("AreaId", area.PeopleCountAreaId);
			parameters.Add("DepartmentId", area.DepartmentId);
			parameters.Add("Name", area.Name, DbType.String);
			parameters.Add("Code", area.Code, DbType.AnsiString);
			parameters.Add("DepartmentGroupId", area.DepartmentGroupId, DbType.Int32);
			parameters.Add("Capacity", area.Capacity, DbType.Int32);
			parameters.Add("WarningPercent", area.WarningPercent);
			parameters.Add("SortOrder", area.SortOrder);
			parameters.Add("IsActive", area.IsActive);
			AddTimestamp(parameters, "UpdatedOn", area.UpdatedOn);
			parameters.Add("UpdatedByUserId", area.UpdatedByUserId, DbType.String);

			// The level comes from the occupancy stored when this statement runs, not from the copy the edit screen loaded. Without a
			// capacity there are no levels; the capacity is known here, so the SQL never tests a parameter for null.
			string level;
			if (area.Capacity.HasValue && area.Capacity.Value > 0)
			{
				parameters.Add("NearlyFullAt", PeopleCountMath.NearlyFullAt(area.Capacity.Value, area.WarningPercent));
				level = $"CASE WHEN {Col("LastOccupancy")} IS NULL THEN {(int)PeopleCountLevels.Normal} " +
					$"WHEN {Col("LastOccupancy")} >= {P}Capacity THEN {(int)PeopleCountLevels.Full} " +
					$"WHEN {Col("LastOccupancy")} >= {P}NearlyFullAt THEN {(int)PeopleCountLevels.NearlyFull} ELSE {(int)PeopleCountLevels.Normal} END";
			}
			else
				level = ((int)PeopleCountLevels.Normal).ToString(System.Globalization.CultureInfo.InvariantCulture);

			var sets = $"{Col("Name")} = {P}Name, {Col("Code")} = {P}Code, {Col("DepartmentGroupId")} = {P}DepartmentGroupId, {Col("Capacity")} = {P}Capacity, " +
				$"{Col("WarningPercent")} = {P}WarningPercent, {Col("SortOrder")} = {P}SortOrder, {Col("IsActive")} = {P}IsActive, {Col("UpdatedOn")} = {P}UpdatedOn, " +
				$"{Col("UpdatedByUserId")} = {P}UpdatedByUserId, {Col("AlertLevel")} = {level}";
			var where = $"WHERE {Col("PeopleCountAreaId")} = {P}AreaId AND {Col("DepartmentId")} = {P}DepartmentId";
			return ScalarAsync<int?>(IsPostgres
				? $"UPDATE {Tbl("PeopleCountAreas")} SET {sets} {where} RETURNING {Col("AlertLevel")}"
				: $"UPDATE {Tbl("PeopleCountAreas")} SET {sets} OUTPUT inserted.{Col("AlertLevel")} {where}", parameters, cancellationToken);
		}

		public Task<bool> UpsertReadingAsync(PeopleCountReading reading, CancellationToken cancellationToken = default) =>
			InTransactionAsync(async () =>
			{
				// The area's lock first, as the area delete takes it: a reading written before a delete is removed by it, and one that waited
				// for a delete finds the area gone and is not stored (the readings table has no foreign key to refuse it).
				if (!await LockAreaAsync(reading.DepartmentId, reading.PeopleCountAreaId, cancellationToken))
					return false;
				await WriteReadingAsync(reading, cancellationToken);
				return true;
			}, cancellationToken);

		private async Task WriteReadingAsync(PeopleCountReading reading, CancellationToken cancellationToken)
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

		public Task RecomputeHourAsync(int departmentId, int areaId, DateTime hourStartUtc, Func<List<PeopleCountReading>, PeopleCountHour> build,
			CancellationToken cancellationToken = default) =>
			InTransactionAsync(async () =>
			{
				// The read and the write happen under the area's lock: a recompute that waited here reads every reading committed before
				// the one ahead of it finished, so the row written last always covers every stored reading of the hour.
				if (!await LockAreaAsync(departmentId, areaId, cancellationToken))
					return false;
				var readings = await GetReadingsAsync(areaId, hourStartUtc, hourStartUtc.AddHours(1), cancellationToken);
				await UpsertHourAsync(build(readings), cancellationToken);
				return true;
			}, cancellationToken);

		private async Task UpsertHourAsync(PeopleCountHour hour, CancellationToken cancellationToken)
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

		public async Task<bool> TrySetAlertLevelAsync(int areaId, int expected, int next, DateTime changedOnUtc, DateTime occupancyOnUtc, int occupancy, int capacity,
			int warningPercent, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("AreaId", areaId);
			parameters.Add("Expected", expected);
			parameters.Add("Next", next);
			AddTimestamp(parameters, "On", changedOnUtc);
			AddTimestamp(parameters, "OccupancyOn", occupancyOnUtc);
			parameters.Add("Occupancy", occupancy);
			parameters.Add("Capacity", capacity);
			parameters.Add("WarningPercent", warningPercent);
			// The capacity and threshold too: a settings save re-levels the area from them, and a level judged against the old ones must
			// not be written over it even when the re-levelled value happens to equal the expected one.
			return await ExecuteAsync(
				$"UPDATE {Tbl("PeopleCountAreas")} SET {Col("AlertLevel")} = {P}Next, {Col("AlertLevelChangedOn")} = {P}On " +
				$"WHERE {Col("PeopleCountAreaId")} = {P}AreaId AND {Col("AlertLevel")} = {P}Expected " +
				$"AND {Col("LastOccupancyOn")} = {P}OccupancyOn AND {Col("LastOccupancy")} = {P}Occupancy " +
				$"AND {Col("Capacity")} = {P}Capacity AND {Col("WarningPercent")} = {P}WarningPercent", parameters, cancellationToken) == 1;
		}

		public Task<int> DeleteReadingsBeforeAsync(int departmentId, DateTime cutoffUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "Cutoff", cutoffUtc);
			return ExecuteAsync($"DELETE FROM {Tbl("PeopleCountReadings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ObservedOn")} < {P}Cutoff",
				parameters, cancellationToken);
		}

		public Task<bool> DeleteAreaAsync(int departmentId, int areaId, CancellationToken cancellationToken = default) =>
			InTransactionAsync(async () =>
			{
				// The area's lock first, as an hour recompute takes it, so the two never wait on each other in opposite order.
				if (!await LockAreaAsync(departmentId, areaId, cancellationToken))
					return false;
				var parameters = new { DepartmentId = departmentId, AreaId = areaId };
				await ExecuteAsync($"DELETE FROM {Tbl("PeopleCountReadings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PeopleCountAreaId")} = {P}AreaId",
					parameters, cancellationToken);
				await ExecuteAsync($"DELETE FROM {Tbl("PeopleCountHours")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PeopleCountAreaId")} = {P}AreaId",
					parameters, cancellationToken);
				return await ExecuteAsync($"DELETE FROM {Tbl("PeopleCountAreas")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PeopleCountAreaId")} = {P}AreaId",
					parameters, cancellationToken) == 1;
			}, cancellationToken);
	}
}
