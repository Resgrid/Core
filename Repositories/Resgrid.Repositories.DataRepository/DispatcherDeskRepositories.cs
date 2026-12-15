using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	// Dispatcher desk repositories (M0324). String keys are citext on PostgreSQL, so every string comparison casts its parameter
	// (CaseInsensitive) to keep the match case-insensitive and indexed, as SQL Server's collation does.

	internal static class DispatcherDeskSql
	{
		/// <summary>datetime2 on SQL Server; unspecified kind for Npgsql timestamp columns.</summary>
		internal static void AddTimestamp(DynamicParameters parameters, string name, DateTime? value)
		{
			if (DataConfig.DatabaseType == DatabaseTypes.Postgres)
				parameters.Add(name, value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Unspecified) : (DateTime?)null);
			else
				parameters.Add(name, value, DbType.DateTime2);
		}
	}

	public class ShiftDispatchSettingsRepository : RmsRepositoryBase<ShiftDispatchSetting>, IShiftDispatchSettingsRepository
	{
		public ShiftDispatchSettingsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<ShiftDispatchSetting> GetByShiftIdAsync(int shiftId)
		{
			return QueryFirstOrDefaultAsync<ShiftDispatchSetting>(
				$"SELECT * FROM {Tbl("ShiftDispatchSettings")} WHERE {Col("ShiftId")} = {P}ShiftId", new { ShiftId = shiftId });
		}

		public Task<IEnumerable<ShiftDispatchSetting>> GetByDepartmentIdAsync(int departmentId)
		{
			return QueryAsync<ShiftDispatchSetting>(
				$"SELECT * FROM {Tbl("ShiftDispatchSettings")} WHERE {Col("DepartmentId")} = {P}DepartmentId", new { DepartmentId = departmentId });
		}

		public Task<int> DeleteByShiftIdAsync(int shiftId, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync($"DELETE FROM {Tbl("ShiftDispatchSettings")} WHERE {Col("ShiftId")} = {P}ShiftId", new { ShiftId = shiftId }, cancellationToken);
		}
	}

	public class ShiftDispatchersRepository : RmsRepositoryBase<ShiftDispatcher>, IShiftDispatchersRepository
	{
		public ShiftDispatchersRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<ShiftDispatcher>> GetByShiftIdAsync(int shiftId)
		{
			return QueryAsync<ShiftDispatcher>(
				$"SELECT * FROM {Tbl("ShiftDispatchers")} WHERE {Col("ShiftId")} = {P}ShiftId", new { ShiftId = shiftId });
		}

		public Task<IEnumerable<ShiftDispatcher>> GetByDepartmentIdAsync(int departmentId)
		{
			return QueryAsync<ShiftDispatcher>(
				$"SELECT * FROM {Tbl("ShiftDispatchers")} WHERE {Col("DepartmentId")} = {P}DepartmentId", new { DepartmentId = departmentId });
		}

		public Task<IEnumerable<ShiftDispatcher>> GetByUserIdAsync(int departmentId, string userId)
		{
			return QueryAsync<ShiftDispatcher>(
				$"SELECT * FROM {Tbl("ShiftDispatchers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")}",
				new { DepartmentId = departmentId, UserId = userId });
		}

		private string DayTimesSelect =>
			$"SELECT d.{Col("ShiftId")} AS ShiftId, d.{Col("ShiftDayId")} AS ShiftDayId, d.{Col("Day")} AS Day, s.{Col("Name")} AS ShiftName, " +
			$"s.{Col("Color")} AS Color, s.{Col("StartTime")} AS StartTime, s.{Col("EndTime")} AS EndTime, s.{Col("Hours")} AS Hours, " +
			$"s.{Col("StartMinuteOfDay")} AS StartMinuteOfDay, s.{Col("DurationMinutes")} AS DurationMinutes, " +
			$"d.{Col("StartsOnUtc")} AS StartsOnUtc, d.{Col("EndsOnUtc")} AS EndsOnUtc, " +
			$"s.{Col("AssignmentType")} AS AssignmentType, s.{Col("RequireApproval")} AS RequireApproval " +
			$"FROM {Tbl("ShiftDays")} d INNER JOIN {Tbl("Shifts")} s ON s.{Col("ShiftId")} = d.{Col("ShiftId")} ";

		public Task<IEnumerable<ShiftDayTimesRow>> GetShiftDayTimesAsync(int departmentId, IEnumerable<int> shiftIds, DateTime fromLocalDate, DateTime toLocalDate)
		{
			var ids = InListValue(shiftIds);
			if (ids.Length == 0)
				return Task.FromResult(Enumerable.Empty<ShiftDayTimesRow>());

			var parameters = new DynamicParameters(new { DepartmentId = departmentId, ShiftIds = ids });
			DispatcherDeskSql.AddTimestamp(parameters, "From", fromLocalDate.Date);
			DispatcherDeskSql.AddTimestamp(parameters, "To", toLocalDate.Date.AddDays(1));

			return QueryAsync<ShiftDayTimesRow>(DayTimesSelect +
				$"WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND {InList("ShiftId", "ShiftIds", "d")} " +
				$"AND d.{Col("Day")} >= {P}From AND d.{Col("Day")} < {P}To", parameters);
		}

		public Task<ShiftDayTimesRow> GetShiftDayTimesByIdAsync(int shiftDayId)
		{
			return QueryFirstOrDefaultAsync<ShiftDayTimesRow>(DayTimesSelect + $"WHERE d.{Col("ShiftDayId")} = {P}ShiftDayId", new { ShiftDayId = shiftDayId });
		}

		public Task<int> DeleteByShiftIdAsync(int shiftId, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync($"DELETE FROM {Tbl("ShiftDispatchers")} WHERE {Col("ShiftId")} = {P}ShiftId", new { ShiftId = shiftId }, cancellationToken);
		}

		public async Task<bool> TryUpdateReviewWithSourceAsync(ShiftDispatcher row, int expectedSource, CancellationToken cancellationToken = default)
		{
			if (row == null || string.IsNullOrWhiteSpace(row.ShiftDispatcherId))
				return false;

			var parameters = new DynamicParameters(new
			{
				Id = row.ShiftDispatcherId,
				row.Status,
				row.ReviewedByUserId,
				row.Note,
				ExpectedSource = expectedSource
			});
			DispatcherDeskSql.AddTimestamp(parameters, "ReviewedOn", row.ReviewedOn);

			return await ExecuteAsync(
				$"UPDATE {Tbl("ShiftDispatchers")} SET {Col("Status")} = {P}Status, {Col("ReviewedByUserId")} = {P}ReviewedByUserId, " +
				$"{Col("ReviewedOn")} = {P}ReviewedOn, {Col("Note")} = {P}Note " +
				$"WHERE {Col("ShiftDispatcherId")} = {CaseInsensitive("Id")} AND {Col("Source")} = {P}ExpectedSource", parameters, cancellationToken) == 1;
		}
	}

	public class DispatcherBreaksRepository : RmsRepositoryBase<DispatcherBreak>, IDispatcherBreaksRepository
	{
		private static readonly HashSet<string> AlertColumns = new HashSet<string>(StringComparer.Ordinal)
		{
			"ReminderSentOn", "DueAlertSentOn", "ReturnAlertSentOn", "OverdueAlertSentOn"
		};

		public DispatcherBreaksRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<DispatcherBreak>> GetForDepartmentInRangeAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId, Active = (int)DispatcherBreakStates.Active });
			DispatcherDeskSql.AddTimestamp(parameters, "From", fromUtc);
			DispatcherDeskSql.AddTimestamp(parameters, "To", toUtc);

			return QueryAsync<DispatcherBreak>(
				$"SELECT * FROM {Tbl("DispatcherBreaks")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND (" +
				$"({Col("ScheduledStartOn")} >= {P}From AND {Col("ScheduledStartOn")} < {P}To) OR " +
				$"({Col("StartedOn")} >= {P}From AND {Col("StartedOn")} < {P}To) OR {Col("State")} = {P}Active)", parameters);
		}

		public Task<IEnumerable<DispatcherBreak>> GetForShiftDayAsync(int shiftDayId)
		{
			return QueryAsync<DispatcherBreak>(
				$"SELECT * FROM {Tbl("DispatcherBreaks")} WHERE {Col("ShiftDayId")} = {P}ShiftDayId", new { ShiftDayId = shiftDayId });
		}

		public Task<IEnumerable<DispatcherBreak>> GetOpenForUserAsync(int departmentId, string userId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters(new
			{
				DepartmentId = departmentId, UserId = userId, Scheduled = (int)DispatcherBreakStates.Scheduled, Active = (int)DispatcherBreakStates.Active
			});
			DispatcherDeskSql.AddTimestamp(parameters, "From", fromUtc);
			DispatcherDeskSql.AddTimestamp(parameters, "To", toUtc);

			return QueryAsync<DispatcherBreak>(
				$"SELECT * FROM {Tbl("DispatcherBreaks")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"AND ({Col("State")} = {P}Active OR ({Col("State")} = {P}Scheduled AND {Col("ScheduledStartOn")} >= {P}From AND {Col("ScheduledStartOn")} < {P}To))",
				parameters);
		}

		public Task<DispatcherBreak> GetActiveForUserAsync(int departmentId, string userId)
		{
			return QueryFirstOrDefaultAsync<DispatcherBreak>(
				$"SELECT * FROM {Tbl("DispatcherBreaks")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"AND {Col("State")} = {P}Active ORDER BY {Col("StartedOn")} DESC",
				new { DepartmentId = departmentId, UserId = userId, Active = (int)DispatcherBreakStates.Active });
		}

		public Task<IEnumerable<DispatcherBreak>> GetForTimersAsync(DateTime scheduledBeforeUtc, DateTime scheduledAfterUtc)
		{
			var parameters = new DynamicParameters(new { Scheduled = (int)DispatcherBreakStates.Scheduled, Active = (int)DispatcherBreakStates.Active });
			DispatcherDeskSql.AddTimestamp(parameters, "Before", scheduledBeforeUtc);
			DispatcherDeskSql.AddTimestamp(parameters, "After", scheduledAfterUtc);

			return QueryAsync<DispatcherBreak>(
				$"SELECT * FROM {Tbl("DispatcherBreaks")} WHERE {Col("State")} = {P}Active OR ({Col("State")} = {P}Scheduled " +
				$"AND {Col("ScheduledStartOn")} < {P}Before AND {Col("ScheduledStartOn")} >= {P}After)", parameters);
		}

		public Task<IEnumerable<DispatcherBreak>> GetOverdueScheduledAsync(DateTime scheduledBeforeUtc, int limit)
		{
			var parameters = new DynamicParameters(new { Scheduled = (int)DispatcherBreakStates.Scheduled, Limit = Math.Max(1, limit) });
			DispatcherDeskSql.AddTimestamp(parameters, "Before", scheduledBeforeUtc);

			var where = $"WHERE {Col("State")} = {P}Scheduled AND {Col("ScheduledStartOn")} < {P}Before ORDER BY {Col("ScheduledStartOn")}";
			return QueryAsync<DispatcherBreak>(IsPostgres
				? $"SELECT * FROM {Tbl("DispatcherBreaks")} {where} LIMIT {P}Limit"
				: $"SELECT TOP ({P}Limit) * FROM {Tbl("DispatcherBreaks")} {where}", parameters);
		}

		/// <summary>The state and plan the caller read: "still in this state, still planned for this start and length".</summary>
		private string ObservedFilter(DynamicParameters parameters, DispatcherBreak observed)
		{
			parameters.Add("ObservedState", observed.State);
			parameters.Add("ObservedDuration", observed.DurationMinutes);

			var filter = $"{Col("State")} = {P}ObservedState AND {Col("DurationMinutes")} = {P}ObservedDuration AND ";
			if (!observed.ScheduledStartOn.HasValue)
				return filter + $"{Col("ScheduledStartOn")} IS NULL";

			DispatcherDeskSql.AddTimestamp(parameters, "ObservedStart", observed.ScheduledStartOn);
			return filter + $"{Col("ScheduledStartOn")} = {P}ObservedStart";
		}

		public Task<bool> TryTransitionAsync(DispatcherBreak updated, int fromState, CancellationToken cancellationToken = default)
		{
			if (updated == null || string.IsNullOrWhiteSpace(updated.DispatcherBreakId))
				return Task.FromResult(false);

			var parameters = UpdateParameters(updated);
			parameters.Add("FromState", fromState);

			return UpdateWhereAsync(parameters, $"{Col("State")} = {P}FromState", false, cancellationToken);
		}

		public Task<bool> TryUpdateObservedAsync(DispatcherBreak updated, DispatcherBreak observed, bool resetPlanAlerts, CancellationToken cancellationToken = default)
		{
			if (updated == null || observed == null || string.IsNullOrWhiteSpace(updated.DispatcherBreakId))
				return Task.FromResult(false);

			var parameters = UpdateParameters(updated);
			return UpdateWhereAsync(parameters, ObservedFilter(parameters, observed), resetPlanAlerts, cancellationToken);
		}

		public async Task<bool> TryStartObservedAsync(DispatcherBreak started, DispatcherBreak observed, CancellationToken cancellationToken = default)
		{
			if (started == null || observed == null || string.IsNullOrWhiteSpace(started.DispatcherBreakId))
				return false;

			var parameters = new DynamicParameters(new
			{
				Id = started.DispatcherBreakId,
				started.State,
				started.DurationMinutes,
				started.UpdatedByUserId
			});
			DispatcherDeskSql.AddTimestamp(parameters, "StartedOn", started.StartedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "ExpectedReturnOn", started.ExpectedReturnOn);
			DispatcherDeskSql.AddTimestamp(parameters, "UpdatedOn", started.UpdatedOn);

			return await ExecuteAsync(
				$"UPDATE {Tbl("DispatcherBreaks")} SET {Col("State")} = {P}State, {Col("DurationMinutes")} = {P}DurationMinutes, " +
				$"{Col("StartedOn")} = {P}StartedOn, {Col("ExpectedReturnOn")} = {P}ExpectedReturnOn, {Col("UpdatedByUserId")} = {P}UpdatedByUserId, " +
				$"{Col("UpdatedOn")} = {P}UpdatedOn WHERE {Col("DispatcherBreakId")} = {CaseInsensitive("Id")} AND {ObservedFilter(parameters, observed)}",
				parameters, cancellationToken) == 1;
		}

		private async Task<bool> UpdateWhereAsync(DynamicParameters parameters, string condition, bool resetPlanAlerts, CancellationToken cancellationToken)
		{
			var sql = $"UPDATE {Tbl("DispatcherBreaks")} SET {Col("State")} = {P}State, {Col("BreakType")} = {P}BreakType, " +
					  $"{Col("DurationMinutes")} = {P}DurationMinutes, {Col("ScheduledStartOn")} = {P}ScheduledStartOn, {Col("StartedOn")} = {P}StartedOn, " +
					  $"{Col("ExpectedReturnOn")} = {P}ExpectedReturnOn, {Col("EndedOn")} = {P}EndedOn, {Col("EndReason")} = {P}EndReason, " +
					  $"{Col("EndedByUserId")} = {P}EndedByUserId, {Col("Note")} = {P}Note, {Col("UpdatedByUserId")} = {P}UpdatedByUserId, " +
					  $"{Col("UpdatedOn")} = {P}UpdatedOn, {Col("ShiftId")} = {P}ShiftId, {Col("ShiftDayId")} = {P}ShiftDayId" +
					  (resetPlanAlerts ? $", {Col("ReminderSentOn")} = NULL, {Col("DueAlertSentOn")} = NULL" : "") +
					  $" WHERE {Col("DispatcherBreakId")} = {CaseInsensitive("Id")} AND {condition}";

			return await ExecuteAsync(sql, parameters, cancellationToken) == 1;
		}

		private static DynamicParameters UpdateParameters(DispatcherBreak updated)
		{
			var parameters = new DynamicParameters(new
			{
				Id = updated.DispatcherBreakId,
				updated.State,
				updated.BreakType,
				updated.DurationMinutes,
				updated.EndReason,
				updated.EndedByUserId,
				updated.Note,
				updated.UpdatedByUserId,
				updated.ShiftId,
				updated.ShiftDayId
			});
			DispatcherDeskSql.AddTimestamp(parameters, "ScheduledStartOn", updated.ScheduledStartOn);
			DispatcherDeskSql.AddTimestamp(parameters, "StartedOn", updated.StartedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "ExpectedReturnOn", updated.ExpectedReturnOn);
			DispatcherDeskSql.AddTimestamp(parameters, "EndedOn", updated.EndedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "UpdatedOn", updated.UpdatedOn);
			return parameters;
		}

		public async Task<bool> TryMarkAlertAsync(DispatcherBreak observed, string column, DateTime sentOnUtc, CancellationToken cancellationToken = default)
		{
			if (!AlertColumns.Contains(column))
				throw new ArgumentOutOfRangeException(nameof(column));

			if (observed == null || string.IsNullOrWhiteSpace(observed.DispatcherBreakId))
				return false;

			var parameters = new DynamicParameters(new { Id = observed.DispatcherBreakId });
			DispatcherDeskSql.AddTimestamp(parameters, "SentOn", AlertStamp(sentOnUtc));

			return await ExecuteAsync(
				$"UPDATE {Tbl("DispatcherBreaks")} SET {Col(column)} = {P}SentOn WHERE {Col("DispatcherBreakId")} = {CaseInsensitive("Id")} AND {Col(column)} IS NULL " +
				$"AND {ObservedFilter(parameters, observed)}",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> TryClearAlertAsync(string dispatcherBreakId, string column, DateTime sentOnUtc, CancellationToken cancellationToken = default)
		{
			if (!AlertColumns.Contains(column))
				throw new ArgumentOutOfRangeException(nameof(column));

			if (string.IsNullOrWhiteSpace(dispatcherBreakId))
				return false;

			var parameters = new DynamicParameters(new { Id = dispatcherBreakId });
			DispatcherDeskSql.AddTimestamp(parameters, "SentOn", AlertStamp(sentOnUtc));

			return await ExecuteAsync(
				$"UPDATE {Tbl("DispatcherBreaks")} SET {Col(column)} = NULL WHERE {Col("DispatcherBreakId")} = {CaseInsensitive("Id")} AND {Col(column)} = {P}SentOn",
				parameters, cancellationToken) == 1;
		}

		/// <summary>
		/// An alert claim's stamp, whole milliseconds: PostgreSQL keeps microseconds, so a stamp with finer ticks would never compare
		/// equal to its own stored value when the claim is given back.
		/// </summary>
		private static DateTime AlertStamp(DateTime value) => new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, value.Kind);

		/// <summary>How long a break start waits for another start in the same department to finish.</summary>
		private const int BreakStartLockTimeoutMs = 10000;

		/// <summary>The first key of the PostgreSQL two-key advisory lock for break starts ("DBRK"); the second is the department id.</summary>
		private const int BreakStartLockSpace = 0x4442524B;

		public async Task LockDepartmentForBreakStartAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			if (UnitOfWork?.Transaction == null)
				throw new InvalidOperationException("Locking a department for a break start needs the unit of work's transaction.");

			var connection = UnitOfWork.Connection;
			var transaction = UnitOfWork.Transaction;

			if (IsPostgres)
			{
				// Transaction-scoped (released at commit or rollback) and polled, so a stuck start cannot hold the next one forever.
				var waited = System.Diagnostics.Stopwatch.StartNew();
				while (true)
				{
					var commandSeconds = Math.Max(1, (int)Math.Ceiling((BreakStartLockTimeoutMs - waited.ElapsedMilliseconds) / 1000.0));
					if (await connection.ExecuteScalarAsync<bool>(new Dapper.CommandDefinition("SELECT pg_try_advisory_xact_lock(@Space, @DepartmentId)",
							new { Space = BreakStartLockSpace, DepartmentId = departmentId }, transaction, commandTimeout: commandSeconds, cancellationToken: cancellationToken)))
						return;

					var remainingMs = BreakStartLockTimeoutMs - waited.ElapsedMilliseconds;
					if (remainingMs <= 0)
						throw new TimeoutException($"Another break start in department {departmentId} is still running.");

					await Task.Delay((int)Math.Min(250, remainingMs), cancellationToken);
				}
			}

			// sp_getapplock answers 0 or 1 when granted and a negative code on timeout, cancellation or deadlock.
			var result = await connection.ExecuteScalarAsync<int>(new Dapper.CommandDefinition(
				"DECLARE @Result int; EXEC @Result = sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @TimeoutMs; SELECT @Result;",
				new { Resource = "Resgrid.DispatcherBreakStart.Department." + departmentId.ToString(System.Globalization.CultureInfo.InvariantCulture), TimeoutMs = BreakStartLockTimeoutMs },
				transaction, cancellationToken: cancellationToken));
			if (result < 0)
				throw new TimeoutException($"Another break start in department {departmentId} is still running.");
		}

		public Task<int> PurgeBeforeAsync(DateTime beforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters(new { Scheduled = (int)DispatcherBreakStates.Scheduled, Active = (int)DispatcherBreakStates.Active });
			DispatcherDeskSql.AddTimestamp(parameters, "Before", beforeUtc);

			return ExecuteAsync(
				$"DELETE FROM {Tbl("DispatcherBreaks")} WHERE {Col("State")} <> {P}Active AND {Col("CreatedOn")} < {P}Before " +
				$"AND ({Col("State")} <> {P}Scheduled OR {Col("ScheduledStartOn")} IS NULL OR {Col("ScheduledStartOn")} < {P}Before)", parameters, cancellationToken);
		}
	}

	public class DispatcherPresencesRepository : RmsRepositoryBase<DispatcherPresence>, IDispatcherPresencesRepository
	{
		public DispatcherPresencesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<DispatcherPresence> GetForUserAsync(int departmentId, string userId) => GetForUserAsync(departmentId, userId, CancellationToken.None);

		public Task<DispatcherPresence> GetForUserAsync(int departmentId, string userId, CancellationToken cancellationToken)
		{
			return QueryFirstOrDefaultAsync<DispatcherPresence>(
				$"SELECT * FROM {Tbl("DispatcherPresences")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")}",
				new { DepartmentId = departmentId, UserId = userId }, cancellationToken);
		}

		public Task<IEnumerable<DispatcherPresence>> GetByDepartmentIdAsync(int departmentId)
		{
			return QueryAsync<DispatcherPresence>(
				$"SELECT * FROM {Tbl("DispatcherPresences")} WHERE {Col("DepartmentId")} = {P}DepartmentId", new { DepartmentId = departmentId });
		}

		public async Task<bool> SetLastOfferedOnAsync(string dispatcherPresenceId, DateTime offeredOnUtc, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(dispatcherPresenceId))
				return false;

			var parameters = new DynamicParameters(new { Id = dispatcherPresenceId });
			DispatcherDeskSql.AddTimestamp(parameters, "OfferedOn", offeredOnUtc);

			return await ExecuteAsync($"UPDATE {Tbl("DispatcherPresences")} SET {Col("LastOfferedOn")} = {P}OfferedOn " +
									  $"WHERE {Col("DispatcherPresenceId")} = {CaseInsensitive("Id")}", parameters, cancellationToken) == 1;
		}

		public Task<IEnumerable<DispatcherPresence>> GetSignedInAsync(CancellationToken cancellationToken = default)
		{
			return QueryAsync<DispatcherPresence>(
				$"SELECT * FROM {Tbl("DispatcherPresences")} WHERE {Col("State")} > {P}Offline", new { Offline = (int)DispatcherPresenceStates.Offline },
				cancellationToken);
		}

		public async Task<bool> TouchAsync(string dispatcherPresenceId, DateTime lastSeenOnUtc, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(dispatcherPresenceId))
				return false;

			var parameters = new DynamicParameters(new { Id = dispatcherPresenceId, Offline = (int)DispatcherPresenceStates.Offline });
			DispatcherDeskSql.AddTimestamp(parameters, "LastSeenOn", lastSeenOnUtc);

			return await ExecuteAsync(
				$"UPDATE {Tbl("DispatcherPresences")} SET {Col("LastSeenOn")} = {P}LastSeenOn " +
				$"WHERE {Col("DispatcherPresenceId")} = {CaseInsensitive("Id")} AND {Col("State")} > {P}Offline", parameters, cancellationToken) > 0;
		}

		public async Task<bool> TrySignOffAsync(string dispatcherPresenceId, DateTime? expectedSignedInOn, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(dispatcherPresenceId))
				return false;

			var parameters = new DynamicParameters(new { Id = dispatcherPresenceId, Offline = (int)DispatcherPresenceStates.Offline });
			DispatcherDeskSql.AddTimestamp(parameters, "Now", nowUtc);
			if (expectedSignedInOn.HasValue)
				DispatcherDeskSql.AddTimestamp(parameters, "SignedInOn", expectedSignedInOn);

			var session = expectedSignedInOn.HasValue ? $"{Col("SignedInOn")} = {P}SignedInOn" : $"{Col("SignedInOn")} IS NULL";

			return await ExecuteAsync(
				$"UPDATE {Tbl("DispatcherPresences")} SET {Col("State")} = {P}Offline, {Col("StateChangedOn")} = {P}Now, {Col("ActiveBreakId")} = NULL, " +
				$"{Col("AwayReason")} = NULL, {Col("MissedOffers")} = 0 " +
				$"WHERE {Col("DispatcherPresenceId")} = {CaseInsensitive("Id")} AND {Col("State")} > {P}Offline AND {session}", parameters, cancellationToken) > 0;
		}

		public async Task<bool> TrySetDutyAsync(DispatcherPresence observed, int dutyMode, int? dutyShiftId, int? dutyShiftDayId, DateTime? dutyEndsOn,
			CancellationToken cancellationToken = default)
		{
			if (observed == null || string.IsNullOrWhiteSpace(observed.DispatcherPresenceId))
				return false;

			var parameters = new DynamicParameters(new
			{
				Id = observed.DispatcherPresenceId,
				Offline = (int)DispatcherPresenceStates.Offline,
				DutyMode = dutyMode,
				DutyShiftId = dutyShiftId,
				DutyShiftDayId = dutyShiftDayId,
				ObservedDutyMode = observed.DutyMode
			});
			DispatcherDeskSql.AddTimestamp(parameters, "DutyEndsOn", dutyEndsOn);

			// The session and the duty the caller evaluated, nullable columns compared with IS NULL.
			var condition = $"{Col("State")} > {P}Offline AND {NullableTimestampEquals("SignedInOn", "ObservedSignedInOn", observed.SignedInOn, parameters)} " +
							$"AND {Col("DutyMode")} = {P}ObservedDutyMode " +
							$"AND {NullableIntEquals("DutyShiftId", "ObservedDutyShiftId", observed.DutyShiftId, parameters)} " +
							$"AND {NullableIntEquals("DutyShiftDayId", "ObservedDutyShiftDayId", observed.DutyShiftDayId, parameters)} " +
							$"AND {NullableTimestampEquals("DutyEndsOn", "ObservedDutyEndsOn", observed.DutyEndsOn, parameters)}";

			return await ExecuteAsync(
				$"UPDATE {Tbl("DispatcherPresences")} SET {Col("DutyMode")} = {P}DutyMode, {Col("DutyShiftId")} = {P}DutyShiftId, " +
				$"{Col("DutyShiftDayId")} = {P}DutyShiftDayId, {Col("DutyEndsOn")} = {P}DutyEndsOn " +
				$"WHERE {Col("DispatcherPresenceId")} = {CaseInsensitive("Id")} AND {condition}", parameters, cancellationToken) > 0;
		}

		public async Task<bool> TryReturnFromBreakAsync(DispatcherPresence observed, DateTime nowUtc, DateTime? lastSeenOnUtc, CancellationToken cancellationToken = default)
		{
			if (observed == null || string.IsNullOrWhiteSpace(observed.DispatcherPresenceId))
				return false;

			var parameters = new DynamicParameters(new
			{
				Id = observed.DispatcherPresenceId,
				Offline = (int)DispatcherPresenceStates.Offline,
				Available = (int)DispatcherPresenceStates.Available,
				ObservedState = observed.State
			});
			DispatcherDeskSql.AddTimestamp(parameters, "Now", nowUtc);
			if (lastSeenOnUtc.HasValue)
				DispatcherDeskSql.AddTimestamp(parameters, "LastSeenOn", lastSeenOnUtc);

			string activeBreak;
			if (string.IsNullOrWhiteSpace(observed.ActiveBreakId))
			{
				activeBreak = $"{Col("ActiveBreakId")} IS NULL";
			}
			else
			{
				parameters.Add("ObservedBreakId", observed.ActiveBreakId);
				activeBreak = $"{Col("ActiveBreakId")} = {CaseInsensitive("ObservedBreakId")}";
			}

			return await ExecuteAsync(
				$"UPDATE {Tbl("DispatcherPresences")} SET {Col("State")} = {P}Available, {Col("ActiveBreakId")} = NULL, {Col("StateChangedOn")} = {P}Now, " +
				$"{Col("MissedOffers")} = 0" + (lastSeenOnUtc.HasValue ? $", {Col("LastSeenOn")} = {P}LastSeenOn" : "") +
				$" WHERE {Col("DispatcherPresenceId")} = {CaseInsensitive("Id")} AND {Col("State")} > {P}Offline AND {Col("State")} = {P}ObservedState " +
				$"AND {NullableTimestampEquals("SignedInOn", "ObservedSignedInOn", observed.SignedInOn, parameters)} AND {activeBreak}",
				parameters, cancellationToken) > 0;
		}

		public async Task<bool> TrySignInAsync(DispatcherPresence updated, DispatcherPresence observed, CancellationToken cancellationToken = default)
		{
			if (updated == null || observed == null || string.IsNullOrWhiteSpace(updated.DispatcherPresenceId))
				return false;

			var parameters = new DynamicParameters(new
			{
				Id = updated.DispatcherPresenceId,
				updated.State,
				updated.ActiveBreakId,
				updated.DutyMode,
				updated.DutyShiftId,
				updated.DutyShiftDayId,
				updated.MissedOffers,
				updated.AwayReason,
				updated.DeviceKind,
				ObservedState = observed.State
			});
			DispatcherDeskSql.AddTimestamp(parameters, "StateChangedOn", updated.StateChangedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "SignedInOn", updated.SignedInOn);
			DispatcherDeskSql.AddTimestamp(parameters, "LastSeenOn", updated.LastSeenOn);
			DispatcherDeskSql.AddTimestamp(parameters, "DutyEndsOn", updated.DutyEndsOn);

			// A sign-in that supplies no callback number leaves the stored one alone (one saved since the row was read stands).
			var callbackNumber = "";
			if (updated.CallbackNumber != null)
			{
				parameters.Add("CallbackNumber", updated.CallbackNumber);
				callbackNumber = $", {Col("CallbackNumber")} = {P}CallbackNumber";
			}

			string activeBreak;
			if (string.IsNullOrWhiteSpace(observed.ActiveBreakId))
			{
				activeBreak = $"{Col("ActiveBreakId")} IS NULL";
			}
			else
			{
				parameters.Add("ObservedBreakId", observed.ActiveBreakId);
				activeBreak = $"{Col("ActiveBreakId")} = {CaseInsensitive("ObservedBreakId")}";
			}

			return await ExecuteAsync(
				$"UPDATE {Tbl("DispatcherPresences")} SET {Col("State")} = {P}State, {Col("ActiveBreakId")} = {P}ActiveBreakId, " +
				$"{Col("StateChangedOn")} = {P}StateChangedOn, {Col("SignedInOn")} = {P}SignedInOn, {Col("LastSeenOn")} = {P}LastSeenOn, " +
				$"{Col("DutyMode")} = {P}DutyMode, {Col("DutyShiftId")} = {P}DutyShiftId, {Col("DutyShiftDayId")} = {P}DutyShiftDayId, " +
				$"{Col("DutyEndsOn")} = {P}DutyEndsOn, {Col("MissedOffers")} = {P}MissedOffers, {Col("AwayReason")} = {P}AwayReason, " +
				$"{Col("DeviceKind")} = {P}DeviceKind{callbackNumber} " +
				$"WHERE {Col("DispatcherPresenceId")} = {CaseInsensitive("Id")} AND {Col("State")} = {P}ObservedState " +
				$"AND {NullableTimestampEquals("SignedInOn", "ObservedSignedInOn", observed.SignedInOn, parameters)} AND {activeBreak}",
				parameters, cancellationToken) > 0;
		}

		private string NullableTimestampEquals(string column, string parameter, DateTime? value, DynamicParameters parameters)
		{
			if (!value.HasValue)
				return $"{Col(column)} IS NULL";

			DispatcherDeskSql.AddTimestamp(parameters, parameter, value);
			return $"{Col(column)} = {P}{parameter}";
		}

		private string NullableIntEquals(string column, string parameter, int? value, DynamicParameters parameters)
		{
			if (!value.HasValue)
				return $"{Col(column)} IS NULL";

			parameters.Add(parameter, value.Value);
			return $"{Col(column)} = {P}{parameter}";
		}

		public async Task<bool> TryInsertAsync(DispatcherPresence presence, CancellationToken cancellationToken = default)
		{
			if (presence == null)
				return false;

			if (string.IsNullOrWhiteSpace(presence.DispatcherPresenceId))
				presence.DispatcherPresenceId = Guid.NewGuid().ToString();

			try
			{
				await InsertAsync(presence, cancellationToken, true);
				return true;
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				return false;
			}
		}
	}

	public class DispatcherQueueItemsRepository : RmsRepositoryBase<DispatcherQueueItem>, IDispatcherQueueItemsRepository
	{
		private static readonly int[] OpenStates =
		{
			(int)DispatcherQueueItemStates.Queued, (int)DispatcherQueueItemStates.Offered, (int)DispatcherQueueItemStates.Accepted
		};

		public DispatcherQueueItemsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<DispatcherQueueItem> GetItemAsync(string dispatcherQueueItemId) => GetItemAsync(dispatcherQueueItemId, CancellationToken.None);

		public Task<DispatcherQueueItem> GetItemAsync(string dispatcherQueueItemId, CancellationToken cancellationToken)
		{
			return QueryFirstOrDefaultAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DispatcherQueueItemId")} = {CaseInsensitive("Id")}", new { Id = dispatcherQueueItemId }, cancellationToken);
		}

		public Task<IEnumerable<DispatcherQueueItem>> GetOpenForDepartmentAsync(int departmentId)
		{
			return QueryAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} < {P}Completed " +
				$"ORDER BY {Col("CreatedOn")}", new { DepartmentId = departmentId, Completed = (int)DispatcherQueueItemStates.Completed });
		}

		public async Task<DispatcherQueueItem> GetLatestForCallAsync(int departmentId, int callId, CancellationToken token)
		{
			var top = IsPostgres ? string.Empty : "TOP 1 ";
			var limit = IsPostgres ? " LIMIT 1" : string.Empty;
			return (await QueryAsync<DispatcherQueueItem>($"""
				SELECT {top}* FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId
				ORDER BY {Col("CreatedOn")} DESC, {Col("DispatcherQueueItemId")}{limit}
				""", new { DepartmentId = departmentId, CallId = callId }, token)).SingleOrDefault();
		}

		public Task<IEnumerable<DispatcherQueueItem>> GetOpenForCallAsync(int departmentId, int callId)
		{
			return QueryAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId " +
				$"AND {Col("State")} < {P}Completed", new { DepartmentId = departmentId, CallId = callId, Completed = (int)DispatcherQueueItemStates.Completed });
		}

		public async Task<bool> AnyForCallAsync(int departmentId, int callId)
		{
			var count = await QueryFirstOrDefaultAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId",
				new { DepartmentId = departmentId, CallId = callId });
			return count > 0;
		}

		public async Task<IEnumerable<int>> GetCallIdsOnDeskAsync(int departmentId, IEnumerable<int> callIds)
		{
			var found = new List<int>();
			// SQL Server expands the list into one parameter per id (2100 at most), so large sweeps are read in chunks.
			foreach (var chunk in InListValue(callIds).Distinct().Chunk(500))
			{
				found.AddRange(await QueryAsync<int>(
					$"SELECT DISTINCT {Col("CallId")} FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("CallId", "CallIds")}",
					new { DepartmentId = departmentId, CallIds = chunk }));
			}

			return found;
		}

		public async Task<bool> TryInsertAsync(DispatcherQueueItem item, CancellationToken cancellationToken = default)
		{
			if (item == null)
				return false;

			if (string.IsNullOrWhiteSpace(item.DispatcherQueueItemId))
				item.DispatcherQueueItemId = Guid.NewGuid().ToString();

			try
			{
				await InsertAsync(item, cancellationToken, true);
				return true;
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// UX_DispatcherQueueItems_OpenCall / _OpenReference: another open item has this call or reference.
				return false;
			}
		}

		public Task<DispatcherQueueItem> GetOpenByConversationKeyAsync(int departmentId, string conversationKey, DateTime activeSinceUtc)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId, Key = conversationKey, Completed = (int)DispatcherQueueItemStates.Completed });
			DispatcherDeskSql.AddTimestamp(parameters, "Since", activeSinceUtc);

			return QueryFirstOrDefaultAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ConversationKey")} = {CaseInsensitive("Key")} " +
				$"AND {Col("State")} < {P}Completed AND {Col("LastActivityOn")} >= {P}Since ORDER BY {Col("LastActivityOn")} DESC", parameters);
		}

		public Task<DispatcherQueueItem> GetOpenByConversationKeyAnyDepartmentAsync(string conversationKey, DateTime activeSinceUtc)
		{
			var parameters = new DynamicParameters(new { Key = conversationKey, Completed = (int)DispatcherQueueItemStates.Completed });
			DispatcherDeskSql.AddTimestamp(parameters, "Since", activeSinceUtc);

			return QueryFirstOrDefaultAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("ConversationKey")} = {CaseInsensitive("Key")} " +
				$"AND {Col("State")} < {P}Completed AND {Col("LastActivityOn")} >= {P}Since ORDER BY {Col("LastActivityOn")} DESC", parameters);
		}

		public Task<DispatcherQueueItem> GetByExternalReferenceAsync(string externalReference)
		{
			return QueryFirstOrDefaultAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("ExternalReference")} = {CaseInsensitive("Ref")} ORDER BY {Col("CreatedOn")} DESC",
				new { Ref = externalReference });
		}

		public Task<DispatcherQueueItem> GetOpenByExternalReferenceAsync(int departmentId, string externalReference)
		{
			return QueryFirstOrDefaultAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ExternalReference")} = {CaseInsensitive("Ref")} " +
				$"AND {Col("State")} < {P}Completed ORDER BY {Col("CreatedOn")} DESC",
				new { DepartmentId = departmentId, Ref = externalReference, Completed = (int)DispatcherQueueItemStates.Completed });
		}

		public async Task<bool> TryUpdateAsync(DispatcherQueueItem item, int expectedVersion, CancellationToken cancellationToken = default)
		{
			if (item == null || string.IsNullOrWhiteSpace(item.DispatcherQueueItemId))
				return false;

			var parameters = new DynamicParameters(new
			{
				Id = item.DispatcherQueueItemId,
				Expected = expectedVersion,
				NewVersion = expectedVersion + 1,
				item.Kind,
				item.State,
				item.Outcome,
				item.CallId,
				item.Priority,
				item.SourceAddress,
				item.SourceName,
				item.TargetAddress,
				item.ReporterLanguage,
				item.PrivateVoiceFallbackNumber,
				item.Subject,
				item.Preview,
				item.ExternalReference,
				item.ConversationKey,
				item.AssignedUserId,
				item.OfferAttempts,
				item.DeclinedUserIds,
				item.CompletedByUserId,
				item.OverflowNote,
				item.PrivateVoiceConferenceState,
				item.PrivateVoiceHandoffUserId,
				item.Note
			});
			DispatcherDeskSql.AddTimestamp(parameters, "OfferedOn", item.OfferedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "OfferExpiresOn", item.OfferExpiresOn);
			DispatcherDeskSql.AddTimestamp(parameters, "AcceptedOn", item.AcceptedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "CompletedOn", item.CompletedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "DueOn", item.DueOn);
			DispatcherDeskSql.AddTimestamp(parameters, "LastActivityOn", item.LastActivityOn);
			DispatcherDeskSql.AddTimestamp(parameters, "OverflowedOn", item.OverflowedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "EscalatedOn", item.EscalatedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "PrivateVoiceCallbackRequestedOn", item.PrivateVoiceCallbackRequestedOn);
			DispatcherDeskSql.AddTimestamp(parameters, "PrivateVoiceHandoffExpiresOn", item.PrivateVoiceHandoffExpiresOn);

			var sets = new[]
			{
				"Kind", "State", "Outcome", "CallId", "Priority", "SourceAddress", "SourceName", "TargetAddress", "ReporterLanguage", "PrivateVoiceFallbackNumber", "Subject", "Preview",
				"ExternalReference", "ConversationKey", "AssignedUserId", "OfferedOn", "OfferExpiresOn", "OfferAttempts", "DeclinedUserIds",
				"AcceptedOn", "CompletedOn", "CompletedByUserId", "DueOn", "LastActivityOn", "OverflowedOn", "OverflowNote", "EscalatedOn", "Note",
				"PrivateVoiceCallbackRequestedOn", "PrivateVoiceConferenceState", "PrivateVoiceHandoffUserId", "PrivateVoiceHandoffExpiresOn"
			};

			var sql = $"UPDATE {Tbl("DispatcherQueueItems")} SET " + string.Join(", ", sets.Select(x => $"{Col(x)} = {P}{x}")) +
					  $", {Col("Version")} = {P}NewVersion WHERE {Col("DispatcherQueueItemId")} = {CaseInsensitive("Id")} AND {Col("Version")} = {P}Expected";

			var reservesVoice = item.Kind == (int)DispatcherQueueItemKinds.Voice &&
				(item.State == (int)DispatcherQueueItemStates.Offered || item.State == (int)DispatcherQueueItemStates.Accepted);
			var ownsTransaction = reservesVoice && UnitOfWork.Transaction == null;
			try
			{
				if (reservesVoice)
				{
					if (ownsTransaction)
						await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
					await LockRecordsDepartmentAsync(item.DepartmentId, cancellationToken);
					var now = IsPostgres ? "(clock_timestamp() AT TIME ZONE 'UTC')" : "SYSUTCDATETIME()";
					var table = Tbl("DispatcherQueueItems");
					var state = Col("State");
					var assigned = Col("AssignedUserId");
					var handoff = Col("PrivateVoiceHandoffUserId");
					var expiry = Col("PrivateVoiceHandoffExpiresOn");
					var id = Col("DispatcherQueueItemId");
					var offered = (int)DispatcherQueueItemStates.Offered;
					var accepted = (int)DispatcherQueueItemStates.Accepted;
					var voiceKind = (int)DispatcherQueueItemKinds.Voice;
					if (!string.IsNullOrWhiteSpace(item.PrivateVoiceHandoffUserId))
						await ReleaseExpiredHandoffsAsync(item, now, cancellationToken);
					// Under the same department lock, cross-check private and ordinary voice reservations together so one dispatcher cannot be double-booked on voice.
					sql += "\n" + $"""
						AND ({table}.{Col("PrivateVoiceFallbackNumber")} IS NULL OR {P}State <> {accepted} OR {table}.{state} <> {offered} OR {table}.{Col("OfferExpiresOn")} > {now})
						AND ({table}.{state} <> {accepted} OR {P}State <> {accepted} OR LOWER({table}.{assigned}) = LOWER({P}AssignedUserId)
							OR (LOWER({table}.{handoff}) = LOWER({P}AssignedUserId) AND {table}.{expiry} > {now}
								AND NOT EXISTS (SELECT 1 FROM {table} other WHERE other.{Col("DepartmentId")} = {table}.{Col("DepartmentId")}
									AND other.{id} <> {table}.{id} AND other.{state} IN ({offered}, {accepted})
									AND other.{Col("Kind")} = {voiceKind}
									AND LOWER(other.{assigned}) = LOWER({P}AssignedUserId))))
						AND (LOWER({table}.{assigned}) = LOWER({P}AssignedUserId) OR NOT EXISTS (
							SELECT 1 FROM {table} other WHERE other.{Col("DepartmentId")} = {table}.{Col("DepartmentId")}
							AND other.{id} <> {table}.{id} AND other.{state} = {accepted}
							AND other.{Col("Kind")} = {voiceKind} AND other.{Col("PrivateVoiceFallbackNumber")} IS NOT NULL AND other.{expiry} > {now}
							AND LOWER(other.{handoff}) = LOWER({P}AssignedUserId)))
						AND (LOWER({table}.{assigned}) = LOWER({P}AssignedUserId) OR NOT EXISTS (
							SELECT 1 FROM {table} other WHERE other.{Col("DepartmentId")} = {table}.{Col("DepartmentId")}
							AND other.{id} <> {table}.{id} AND other.{state} IN ({offered}, {accepted})
							AND other.{Col("Kind")} = {voiceKind}
							AND (other.{Col("PrivateVoiceFallbackNumber")} IS NOT NULL OR {table}.{Col("PrivateVoiceFallbackNumber")} IS NOT NULL)
							AND LOWER(other.{assigned}) = LOWER({P}AssignedUserId)))
						AND ({P}PrivateVoiceHandoffUserId IS NULL
							OR (LOWER({table}.{handoff}) = LOWER({P}PrivateVoiceHandoffUserId) AND {table}.{expiry} > {now}) OR NOT EXISTS (
							SELECT 1 FROM {table} other WHERE other.{Col("DepartmentId")} = {table}.{Col("DepartmentId")}
							AND other.{id} <> {table}.{id} AND other.{state} IN ({offered}, {accepted})
							AND other.{Col("Kind")} = {voiceKind}
							AND LOWER(other.{assigned}) = LOWER({P}PrivateVoiceHandoffUserId)))
						""";
				}
				if (await ExecuteAsync(sql, parameters, cancellationToken) != 1)
					return false;
				if (ownsTransaction)
					await UnitOfWork.CommitChangesAsync(cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// The write would give a second open item the department's call or reference: it loses like a stale version.
				return false;
			}
			finally
			{
				if (ownsTransaction && UnitOfWork.Transaction != null)
					UnitOfWork.DiscardChanges();
			}

			item.Version = expectedVersion + 1;
			return true;
		}

		private async Task ReleaseExpiredHandoffsAsync(DispatcherQueueItem item, string utcNow, CancellationToken token)
		{
			var table = Tbl("DispatcherQueueItems");
			var rowId = Col("DispatcherQueueItemId");
			var handoff = Col("PrivateVoiceHandoffUserId");
			var expires = Col("PrivateVoiceHandoffExpiresOn");
			var conference = Col("PrivateVoiceConferenceState");
			var version = Col("Version");
			var expired = await QueryAsync<DispatcherQueueItem>($"""
				SELECT {rowId}, {conference}, {version} FROM {table}
					WHERE {Col("DepartmentId")} = {P}Department AND {rowId} <> {CaseInsensitive("ItemId")}
						AND LOWER({handoff}) = LOWER({P}Candidate) AND {expires} <= {utcNow}
				""", new { Department = item.DepartmentId, ItemId = item.DispatcherQueueItemId, Candidate = item.PrivateVoiceHandoffUserId }, token);
			foreach (var row in expired)
			{
				var state = row.PrivateVoiceConferenceState == null ? null : JsonSerializer.Deserialize<PrivateVoiceConference>(row.PrivateVoiceConferenceState);
				var updated = state == null ? null : JsonSerializer.Serialize(state with
				{
					InviteToken = null, ReplacementLeg = null, ReplacementJoined = false,
					CancelledReplacementLeg = state.ReplacementLeg ?? state.CancelledReplacementLeg
				});
				await ExecuteAsync($"""
					UPDATE {table} SET {handoff} = NULL, {expires} = NULL, {conference} = {P}Conference, {version} = {version} + 1
						WHERE {rowId} = {CaseInsensitive("ItemId")} AND {version} = {P}Expected
					""", new { Conference = updated, ItemId = row.DispatcherQueueItemId, Expected = row.Version }, token);
			}
		}

		public Task<IEnumerable<int>> GetDepartmentsWithOpenItemsAsync()
		{
			return QueryAsync<int>(
				$"SELECT DISTINCT {Col("DepartmentId")} FROM {Tbl("DispatcherQueueItems")} WHERE {Col("State")} < {P}Completed",
				new { Completed = (int)DispatcherQueueItemStates.Completed });
		}

		public Task<IEnumerable<DispatcherQueueItem>> GetConferenceRecoveryItemsAsync(CancellationToken cancellationToken)
		{
			var conference = Col("PrivateVoiceConferenceState");
			return QueryAsync<DispatcherQueueItem>($"""
				SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {conference} IS NOT NULL AND
					(({Col("State")} < {P}Completed AND {conference} LIKE '%"Ended":false%') OR
					{conference} LIKE '%"ReporterRedirectPending":true%' OR {conference} LIKE '%"OwnerReleasePending":true%' OR
					{conference} LIKE '%"CancelledReplacementLeg":"%' OR {conference} LIKE '%"PreviousLeg":"%')
				""", new { Completed = (int)DispatcherQueueItemStates.Completed }, cancellationToken);
		}

		public Task<IEnumerable<DispatcherQueueItem>> GetCreatedInRangeAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId });
			DispatcherDeskSql.AddTimestamp(parameters, "From", fromUtc);
			DispatcherDeskSql.AddTimestamp(parameters, "To", toUtc);

			return QueryAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CreatedOn")} >= {P}From " +
				$"AND {Col("CreatedOn")} < {P}To ORDER BY {Col("CreatedOn")}", parameters);
		}

		public Task<IEnumerable<DispatcherQueueItem>> GetUnlinkedVoicemailClaimsAsync(DateTime createdSinceUtc)
		{
			// The claim prefix is DispatcherDeskPendingCalls.VoicemailClaimPrefix ("Voicemail recording "): no LIKE wildcard in it.
			var parameters = new DynamicParameters(new
			{
				Overflowed = (int)DispatcherQueueItemStates.Overflowed,
				Voice = (int)DispatcherQueueItemKinds.Voice,
				ClaimPrefix = "Voicemail recording %"
			});
			DispatcherDeskSql.AddTimestamp(parameters, "Since", createdSinceUtc);

			return QueryAsync<DispatcherQueueItem>(
				$"SELECT * FROM {Tbl("DispatcherQueueItems")} WHERE {Col("State")} = {P}Overflowed AND {Col("Kind")} = {P}Voice " +
				$"AND {Col("CallId")} IS NULL AND {Col("CreatedOn")} >= {P}Since AND {Col("OverflowNote")} LIKE {P}ClaimPrefix " +
				$"ORDER BY {Col("CreatedOn")}", parameters);
		}

		public async Task<int> PurgeClosedBeforeAsync(DateTime beforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters(new { Completed = (int)DispatcherQueueItemStates.Completed });
			DispatcherDeskSql.AddTimestamp(parameters, "Before", beforeUtc);

			var closed = $"SELECT {Col("DispatcherQueueItemId")} FROM {Tbl("DispatcherQueueItems")} WHERE {Col("State")} >= {P}Completed AND {Col("LastActivityOn")} < {P}Before";

			// One unit of work: an item never outlives its history (a cancellation after the first delete rolls all three back).
			var owns = UnitOfWork.Transaction == null;
			await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await ExecuteAsync($"DELETE FROM {Tbl("DispatcherConversationMessages")} WHERE {Col("DispatcherQueueItemId")} IN ({closed})", parameters, cancellationToken);
				await ExecuteAsync($"DELETE FROM {Tbl("DispatcherQueueEvents")} WHERE {Col("DispatcherQueueItemId")} IN ({closed})", parameters, cancellationToken);

				var purged = await ExecuteAsync(
					$"DELETE FROM {Tbl("DispatcherQueueItems")} WHERE {Col("State")} >= {P}Completed AND {Col("LastActivityOn")} < {P}Before", parameters, cancellationToken);

				if (owns)
					UnitOfWork.CommitChanges();

				return purged;
			}
			catch
			{
				if (owns)
					UnitOfWork.DiscardChanges();
				throw;
			}
		}
	}

	public class DispatcherQueueEventsRepository : RmsRepositoryBase<DispatcherQueueEvent>, IDispatcherQueueEventsRepository
	{
		public DispatcherQueueEventsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<bool> TryInsertAsync(DispatcherQueueEvent queueEvent, CancellationToken cancellationToken)
		{
			var table = Tbl("DispatcherQueueEvents");
			var id = Col("DispatcherQueueEventId");
			var columns = Cols("DispatcherQueueEventId", "DepartmentId", "DispatcherQueueItemId", "EventType", "UserId", "OccurredOn", "Detail");
			var parameters = $"({P}Id, {P}DepartmentId, {P}DispatcherQueueItemId, {P}EventType, {P}UserId, {P}OccurredOn, {P}Detail)";
			var sql = IsPostgres
				? $"INSERT INTO {table} ({columns}) VALUES {parameters} ON CONFLICT ({id}) DO NOTHING"
				: $"INSERT INTO {table} ({columns}) SELECT {parameters[1..^1]} WHERE NOT EXISTS " +
					$"(SELECT 1 FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE {id} = {P}Id)";
			return await ExecuteAsync(sql, new
			{
				Id = queueEvent.DispatcherQueueEventId, queueEvent.DepartmentId, queueEvent.DispatcherQueueItemId, queueEvent.EventType,
				queueEvent.UserId, OccurredOn = DatabaseTimestamp(queueEvent.OccurredOn), queueEvent.Detail
			}, cancellationToken) == 1;
		}

		public Task<IEnumerable<DispatcherQueueEvent>> GetForItemAsync(string dispatcherQueueItemId)
		{
			return QueryAsync<DispatcherQueueEvent>(
				$"SELECT * FROM {Tbl("DispatcherQueueEvents")} WHERE {Col("DispatcherQueueItemId")} = {CaseInsensitive("Id")} ORDER BY {Col("OccurredOn")}",
				new { Id = dispatcherQueueItemId });
		}

		public Task<IEnumerable<DispatcherQueueEvent>> GetForDepartmentInRangeAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId });
			DispatcherDeskSql.AddTimestamp(parameters, "From", fromUtc);
			DispatcherDeskSql.AddTimestamp(parameters, "To", toUtc);

			return QueryAsync<DispatcherQueueEvent>(
				$"SELECT * FROM {Tbl("DispatcherQueueEvents")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("OccurredOn")} >= {P}From " +
				$"AND {Col("OccurredOn")} < {P}To ORDER BY {Col("OccurredOn")}", parameters);
		}
	}

	public class DispatcherConversationMessagesRepository : RmsRepositoryBase<DispatcherConversationMessage>, IDispatcherConversationMessagesRepository
	{
		public DispatcherConversationMessagesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<DispatcherConversationMessage>> GetForItemAsync(string dispatcherQueueItemId)
		{
			return QueryAsync<DispatcherConversationMessage>(
				$"SELECT * FROM {Tbl("DispatcherConversationMessages")} WHERE {Col("DispatcherQueueItemId")} = {CaseInsensitive("Id")} ORDER BY {Col("CreatedOn")}",
				new { Id = dispatcherQueueItemId });
		}

		public Task<DispatcherConversationMessage> GetByProviderMessageIdAsync(string providerMessageId)
		{
			return QueryFirstOrDefaultAsync<DispatcherConversationMessage>(
				$"SELECT * FROM {Tbl("DispatcherConversationMessages")} WHERE {Col("ProviderMessageId")} = {CaseInsensitive("Pid")}",
				new { Pid = providerMessageId });
		}

		public async Task<bool> TryInsertAsync(DispatcherConversationMessage message, CancellationToken cancellationToken = default)
		{
			if (message == null)
				return false;

			if (string.IsNullOrWhiteSpace(message.DispatcherConversationMessageId))
				message.DispatcherConversationMessageId = Guid.NewGuid().ToString();

			try
			{
				await InsertAsync(message, cancellationToken, true);
				return true;
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// UX_DispatcherConversationMessages_Provider: another delivery of the same provider message is stored.
				return false;
			}
		}
	}
}
