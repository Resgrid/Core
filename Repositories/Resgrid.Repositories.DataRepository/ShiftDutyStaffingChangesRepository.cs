using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Shift-driven staffing's duty windows (M0440, shifts plan §13.5). Explicit SQL in both dialects. Optional values are written as
	/// SQL NULL rather than bound as untyped null parameters (which PostgreSQL refuses), and timestamps are bound without a kind and
	/// read back as UTC. A start is claimed by the insert itself (the unique window key refuses a second row); an end by an update
	/// that only matches an open row, so two passes never change one member twice.
	/// </summary>
	public class ShiftDutyStaffingChangesRepository : RmsRepositoryBase<ShiftDutyStaffingChange>, IShiftDutyStaffingChangesRepository
	{
		private const string Table = "ShiftDutyStaffingChanges";

		public ShiftDutyStaffingChangesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		private static void AddTimestamp(DynamicParameters parameters, string name, DateTime value)
		{
			if (IsPostgres)
				parameters.Add(name, DateTime.SpecifyKind(value, DateTimeKind.Unspecified));
			else
				parameters.Add(name, DateTime.SpecifyKind(value, DateTimeKind.Unspecified), DbType.DateTime2);
		}

		/// <summary>A nullable timestamp: a parameter when set, SQL NULL otherwise.</summary>
		private string TimestampOrNull(DynamicParameters parameters, string name, DateTime? value)
		{
			if (!value.HasValue)
				return "NULL";
			AddTimestamp(parameters, name, value.Value);
			return P + name;
		}

		/// <summary>A nullable integer: an invariant literal when set, SQL NULL otherwise (integers need no parameter).</summary>
		private static string IntOrNull(int? value) => value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : "NULL";

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		private static ShiftDutyStaffingChange AsUtc(ShiftDutyStaffingChange row)
		{
			if (row == null) return null;
			row.WindowStartsOnUtc = Utc(row.WindowStartsOnUtc);
			row.WindowEndsOnUtc = Utc(row.WindowEndsOnUtc);
			row.StartDueOnUtc = Utc(row.StartDueOnUtc);
			row.StartedOnUtc = row.StartedOnUtc.HasValue ? Utc(row.StartedOnUtc.Value) : null;
			row.EndDueOnUtc = row.EndDueOnUtc.HasValue ? Utc(row.EndDueOnUtc.Value) : null;
			row.EndedOnUtc = row.EndedOnUtc.HasValue ? Utc(row.EndedOnUtc.Value) : null;
			row.DeferredSinceUtc = row.DeferredSinceUtc.HasValue ? Utc(row.DeferredSinceUtc.Value) : null;
			row.UpdatedOnUtc = Utc(row.UpdatedOnUtc);
			return row;
		}

		private string Open => $"({Col("EndOutcome")} IS NULL OR {Col("EndOutcome")} = {(int)ShiftDutyStaffingOutcomes.Pending})";

		private string ByRow => $"{Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftDutyStaffingChangeId")} = {P}RowId";

		public async Task<List<ShiftDutyStaffingChange>> GetOpenAndRecentAsync(int departmentId, DateTime windowsStartedFromUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "From", windowsStartedFromUtc);

			var rows = await QueryAsync<ShiftDutyStaffingChange>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND ({Open} OR {Col("WindowStartsOnUtc")} >= {P}From)",
				parameters, cancellationToken);
			return rows.Select(AsUtc).ToList();
		}

		public async Task<List<ShiftDutyStaffingChange>> GetHistoryAsync(int departmentId, DateTime fromUtc, DateTime toUtc, int take, string userId = null,
			int? shiftId = null, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Take", Math.Max(1, take));
			AddTimestamp(parameters, "From", fromUtc);
			AddTimestamp(parameters, "To", toUtc);

			var where = $"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("WindowStartsOnUtc")} >= {P}From AND {Col("WindowStartsOnUtc")} < {P}To";
			if (!String.IsNullOrWhiteSpace(userId))
			{
				parameters.Add("UserId", userId, DbType.String);
				where += $" AND {Col("UserId")} = {CaseInsensitive("UserId")}";
			}

			if (shiftId.HasValue)
			{
				parameters.Add("ShiftId", shiftId.Value);
				where += $" AND {Col("ShiftId")} = {P}ShiftId";
			}

			var order = $"ORDER BY {Col("WindowStartsOnUtc")} DESC, {Col("ShiftDutyStaffingChangeId")} DESC";
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl(Table)} {where} {order} LIMIT {P}Take"
				: $"SELECT TOP ({P}Take) * FROM {Tbl(Table)} {where} {order}";

			return (await QueryAsync<ShiftDutyStaffingChange>(sql, parameters, cancellationToken)).Select(AsUtc).ToList();
		}

		public async Task<(List<string> UserIds, List<int> ShiftIds)> GetHistoryFiltersAsync(int departmentId, DateTime fromUtc, DateTime toUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "From", fromUtc);
			AddTimestamp(parameters, "To", toUtc);

			var where = $"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("WindowStartsOnUtc")} >= {P}From AND {Col("WindowStartsOnUtc")} < {P}To";
			var userIds = await QueryAsync<string>($"SELECT DISTINCT {Col("UserId")} FROM {Tbl(Table)} {where}", parameters, cancellationToken);
			var shiftIds = await QueryAsync<int>($"SELECT DISTINCT {Col("ShiftId")} FROM {Tbl(Table)} {where}", parameters, cancellationToken);
			return (userIds.Where(x => x != null).ToList(), shiftIds.ToList());
		}

		public async Task<ShiftDutyStaffingChange> TryInsertAsync(ShiftDutyStaffingChange row, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", row.DepartmentId);
			parameters.Add("SourceKind", row.SourceKind);
			parameters.Add("SourceId", row.SourceId);
			parameters.Add("SourceKey", row.SourceKey ?? String.Empty, DbType.String);
			parameters.Add("ShiftId", row.ShiftId);
			parameters.Add("UserId", row.UserId, DbType.String);
			parameters.Add("StartOutcome", row.StartOutcome);
			parameters.Add("Attempts", row.Attempts);
			AddTimestamp(parameters, "WindowStartsOnUtc", row.WindowStartsOnUtc);
			AddTimestamp(parameters, "WindowEndsOnUtc", row.WindowEndsOnUtc);
			AddTimestamp(parameters, "StartDueOnUtc", row.StartDueOnUtc);
			AddTimestamp(parameters, "UpdatedOnUtc", row.UpdatedOnUtc);
			var startedOn = TimestampOrNull(parameters, "StartedOnUtc", row.StartedOnUtc);

			var columns = Cols("DepartmentId", "SourceKind", "SourceId", "SourceKey", "ShiftId", "UserId", "WindowStartsOnUtc", "WindowEndsOnUtc", "StartOutcome",
				"StartDueOnUtc", "StartedOnUtc", "StartUserStateId", "Attempts", "UpdatedOnUtc");
			var values = $"{P}DepartmentId, {P}SourceKind, {P}SourceId, {P}SourceKey, {P}ShiftId, {P}UserId, {P}WindowStartsOnUtc, {P}WindowEndsOnUtc, {P}StartOutcome, " +
				$"{P}StartDueOnUtc, {startedOn}, {IntOrNull(row.StartUserStateId)}, {P}Attempts, {P}UpdatedOnUtc";
			var sql = IsPostgres
				? $"INSERT INTO {Tbl(Table)} ({columns}) VALUES ({values}) RETURNING {Col("ShiftDutyStaffingChangeId")}"
				: $"INSERT INTO {Tbl(Table)} ({columns}) OUTPUT inserted.{Col("ShiftDutyStaffingChangeId")} VALUES ({values})";

			try
			{
				row.ShiftDutyStaffingChangeId = await ScalarAsync<int>(sql, parameters, cancellationToken);
				return row;
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// Another pass inserted this window first; it owns the start.
				return null;
			}
		}

		public async Task<bool> UpdateStartAsync(int departmentId, int rowId, int outcome, DateTime? startedOnUtc, int? userStateId, int attempts, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("RowId", rowId);
			parameters.Add("Outcome", outcome);
			parameters.Add("Attempts", attempts);
			AddTimestamp(parameters, "Now", nowUtc);
			var startedOn = TimestampOrNull(parameters, "StartedOnUtc", startedOnUtc);

			return await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("StartOutcome")} = {P}Outcome, {Col("StartedOnUtc")} = {startedOn}, " +
				$"{Col("StartUserStateId")} = {IntOrNull(userStateId)}, {Col("Attempts")} = {P}Attempts, {Col("UpdatedOnUtc")} = {P}Now WHERE {ByRow}",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> TryClaimEndAsync(int departmentId, int rowId, DateTime endDueOnUtc, DateTime nowUtc, DateTime staleBeforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("RowId", rowId);
			AddTimestamp(parameters, "Due", endDueOnUtc);
			AddTimestamp(parameters, "Now", nowUtc);
			AddTimestamp(parameters, "Stale", staleBeforeUtc);

			var pending = (int)ShiftDutyStaffingOutcomes.Pending;
			return await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("EndOutcome")} = {pending}, {Col("EndDueOnUtc")} = {P}Due, {Col("UpdatedOnUtc")} = {P}Now " +
				$"WHERE {ByRow} AND ({Col("EndOutcome")} IS NULL OR ({Col("EndOutcome")} = {pending} AND {Col("UpdatedOnUtc")} < {P}Stale))",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> CompleteEndAsync(int departmentId, int rowId, int outcome, DateTime? endedOnUtc, int? userStateId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("RowId", rowId);
			parameters.Add("Outcome", outcome);
			AddTimestamp(parameters, "Now", nowUtc);
			var endedOn = TimestampOrNull(parameters, "EndedOnUtc", endedOnUtc);

			return await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("EndOutcome")} = {P}Outcome, {Col("EndedOnUtc")} = {endedOn}, {Col("EndUserStateId")} = {IntOrNull(userStateId)}, " +
				$"{Col("UpdatedOnUtc")} = {P}Now WHERE {ByRow} AND {Col("EndOutcome")} = {(int)ShiftDutyStaffingOutcomes.Pending}",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> ReleaseEndAsync(int departmentId, int rowId, int attempts, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("RowId", rowId);
			parameters.Add("Attempts", attempts);
			AddTimestamp(parameters, "Now", nowUtc);

			return await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("EndOutcome")} = NULL, {Col("Attempts")} = {P}Attempts, {Col("UpdatedOnUtc")} = {P}Now " +
				$"WHERE {ByRow} AND {Col("EndOutcome")} = {(int)ShiftDutyStaffingOutcomes.Pending}",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> CloseAsync(int departmentId, int rowId, int outcome, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("RowId", rowId);
			parameters.Add("Outcome", outcome);
			AddTimestamp(parameters, "Now", nowUtc);

			return await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("EndOutcome")} = {P}Outcome, {Col("EndedOnUtc")} = {P}Now, {Col("UpdatedOnUtc")} = {P}Now " +
				$"WHERE {ByRow} AND {Open}",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> SetDeferredAsync(int departmentId, int rowId, DateTime deferredSinceUtc, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("RowId", rowId);
			AddTimestamp(parameters, "Since", deferredSinceUtc);
			AddTimestamp(parameters, "Now", nowUtc);

			return await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("DeferredSinceUtc")} = {P}Since, {Col("UpdatedOnUtc")} = {P}Now " +
				$"WHERE {ByRow} AND {Col("EndOutcome")} IS NULL AND {Col("DeferredSinceUtc")} IS NULL",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> RefreshAsync(int departmentId, int rowId, DateTime windowEndsOnUtc, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("RowId", rowId);
			AddTimestamp(parameters, "End", windowEndsOnUtc);
			AddTimestamp(parameters, "Now", nowUtc);

			return await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("WindowEndsOnUtc")} = {P}End, {Col("EndDueOnUtc")} = NULL, {Col("UpdatedOnUtc")} = {P}Now " +
				$"WHERE {ByRow} AND {Col("EndOutcome")} IS NULL",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> MarkRemovedAsync(int departmentId, int rowId, DateTime seenOnUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("RowId", rowId);
			AddTimestamp(parameters, "Seen", seenOnUtc);

			return await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("EndDueOnUtc")} = {P}Seen, {Col("UpdatedOnUtc")} = {P}Seen " +
				$"WHERE {ByRow} AND {Col("EndOutcome")} IS NULL AND {Col("EndDueOnUtc")} IS NULL",
				parameters, cancellationToken) == 1;
		}

		public async Task<List<int>> GetWrittenUserStateIdsAsync(int departmentId, IEnumerable<int> userStateIds, CancellationToken cancellationToken = default)
		{
			var ids = InListValue((userStateIds ?? Enumerable.Empty<int>()).Where(x => x > 0).Distinct());
			if (ids.Length == 0)
				return new List<int>();

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Ids", ids);

			var rows = await QueryAsync<int>(
				$"SELECT {Col("StartUserStateId")} FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("StartUserStateId", "Ids")} " +
				$"UNION SELECT {Col("EndUserStateId")} FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("EndUserStateId", "Ids")}",
				parameters, cancellationToken);
			return rows.Distinct().ToList();
		}

		public async Task<List<int>> GetDepartmentIdsWithSettingAsync(CancellationToken cancellationToken = default)
		{
			var rows = await QueryAsync<int>(
				$"SELECT DISTINCT {Col("DepartmentId")} FROM {Tbl("DepartmentSettings")} WHERE {Col("SettingType")} = {P}SettingType",
				new { SettingType = (int)DepartmentSettingTypes.ShiftStaffingAutomation }, cancellationToken);
			return rows.ToList();
		}

		public async Task<int> DeleteClosedBeforeAsync(DateTime cutoffUtc, int take, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Take", Math.Max(1, take));
			AddTimestamp(parameters, "Cutoff", cutoffUtc);

			var closed = $"{Col("EndOutcome")} IS NOT NULL AND {Col("EndOutcome")} <> {(int)ShiftDutyStaffingOutcomes.Pending} AND {Col("WindowEndsOnUtc")} < {P}Cutoff";
			var sql = IsPostgres
				? $"DELETE FROM {Tbl(Table)} WHERE {Col("ShiftDutyStaffingChangeId")} IN (SELECT {Col("ShiftDutyStaffingChangeId")} FROM {Tbl(Table)} WHERE {closed} LIMIT {P}Take)"
				: $"DELETE TOP ({P}Take) FROM {Tbl(Table)} WHERE {closed}";

			return await ExecuteAsync(sql, parameters, cancellationToken);
		}
	}
}
