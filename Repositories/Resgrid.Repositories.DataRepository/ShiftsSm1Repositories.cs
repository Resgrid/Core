using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Model.ShiftSharing;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	// Shifts SM1 notification preferences and queue, and roster share tokens (M0454). No foreign keys; rows go with the department
	// (UnlinkedDepartmentCleanup). Every *Utc column comes back with DateTimeKind.Utc on both engines (SQL Server and Npgsql read them
	// Unspecified), so a value read and written again, cached or serialized ("O") stays the same instant.

	internal static class ShiftsSm1Rows
	{
		internal static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		internal static DateTime? Utc(DateTime? value) => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : null;

		internal static ShiftNotificationPreference AsUtc(ShiftNotificationPreference row)
		{
			if (row != null) row.UpdatedOnUtc = Utc(row.UpdatedOnUtc);
			return row;
		}

		internal static ShiftNotificationQueueEntry AsUtc(ShiftNotificationQueueEntry row)
		{
			if (row == null) return null;
			row.CreatedOnUtc = Utc(row.CreatedOnUtc);
			row.DueOnUtc = Utc(row.DueOnUtc);
			return row;
		}

		internal static RosterShareToken AsUtc(RosterShareToken row)
		{
			if (row == null) return null;
			row.CreatedOnUtc = Utc(row.CreatedOnUtc);
			row.ExpiresOnUtc = Utc(row.ExpiresOnUtc);
			row.RevokedOnUtc = Utc(row.RevokedOnUtc);
			row.LastUsedOnUtc = Utc(row.LastUsedOnUtc);
			return row;
		}
	}

	public class ShiftNotificationPreferencesRepository : RmsRepositoryBase<ShiftNotificationPreference>, IShiftNotificationPreferencesRepository
	{
		public ShiftNotificationPreferencesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<ShiftNotificationPreference> GetForUserAsync(int departmentId, string userId) =>
			ShiftsSm1Rows.AsUtc(await QueryFirstOrDefaultAsync<ShiftNotificationPreference>(
				$"SELECT * FROM {Tbl("ShiftNotificationPreferences")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")}",
				new { DepartmentId = departmentId, UserId = userId }));

		public async Task<List<ShiftNotificationPreference>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<ShiftNotificationPreference>(
				$"SELECT * FROM {Tbl("ShiftNotificationPreferences")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("ShiftNotificationPreferenceId")}",
				new { DepartmentId = departmentId })).Select(ShiftsSm1Rows.AsUtc).ToList();
	}

	public class ShiftNotificationQueueRepository : RmsRepositoryBase<ShiftNotificationQueueEntry>, IShiftNotificationQueueRepository
	{
		public ShiftNotificationQueueRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftNotificationQueueEntry>> GetDueAsync(DateTime nowUtc, int max, CancellationToken cancellationToken = default)
		{
			// The limit is in the query (it used to read every due row and keep the first max in memory: a backlog loaded whole each pass).
			var parameters = new DynamicParameters();
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			parameters.Add("Skip", 0);
			parameters.Add("Take", Math.Max(1, max));
			var rows = await QueryAsync<ShiftNotificationQueueEntry>(
				$"SELECT * FROM {Tbl("ShiftNotificationQueue")} WHERE {Col("DueOnUtc")} <= {P}Now ORDER BY {Col("DueOnUtc")}, {Col("ShiftNotificationQueueEntryId")} {Paging()}",
				parameters, cancellationToken);
			return rows.Select(ShiftsSm1Rows.AsUtc).ToList();
		}

		public async Task<List<ShiftNotificationQueueEntry>> GetForUserAsync(int departmentId, string userId) =>
			(await QueryAsync<ShiftNotificationQueueEntry>(
				$"SELECT * FROM {Tbl("ShiftNotificationQueue")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"ORDER BY {Col("DueOnUtc")}, {Col("ShiftNotificationQueueEntryId")}",
				new { DepartmentId = departmentId, UserId = userId })).Select(ShiftsSm1Rows.AsUtc).ToList();

		public async Task<int> DeleteByIdsAsync(IEnumerable<int> ids, CancellationToken cancellationToken = default)
		{
			var values = InListValue(ids?.Distinct());
			if (values.Length == 0)
				return 0;

			var deleted = 0;
			foreach (var chunk in values.Chunk(1000))
				deleted += await ExecuteAsync(
					$"DELETE FROM {Tbl("ShiftNotificationQueue")} WHERE {InList("ShiftNotificationQueueEntryId", "Ids")}",
					new { Ids = chunk }, cancellationToken);
			return deleted;
		}

		public async Task<int> DeleteOlderThanAsync(DateTime beforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Before", DatabaseTimestamp(beforeUtc), System.Data.DbType.DateTime2);
			return await ExecuteAsync($"DELETE FROM {Tbl("ShiftNotificationQueue")} WHERE {Col("CreatedOnUtc")} < {P}Before", parameters, cancellationToken);
		}
	}

	public class RosterShareTokensRepository : RmsRepositoryBase<RosterShareToken>, IRosterShareTokensRepository
	{
		public RosterShareTokensRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<RosterShareToken> GetByHashAsync(string tokenHash) =>
			String.IsNullOrWhiteSpace(tokenHash)
				? null
				: ShiftsSm1Rows.AsUtc(await QueryFirstOrDefaultAsync<RosterShareToken>(
					$"SELECT * FROM {Tbl("RosterShareTokens")} WHERE {Col("TokenHash")} = {P}Hash",
					new { Hash = tokenHash }));

		public async Task<RosterShareToken> GetByIdForDepartmentAsync(int departmentId, int rosterShareTokenId) =>
			ShiftsSm1Rows.AsUtc(await QueryFirstOrDefaultAsync<RosterShareToken>(
				$"SELECT * FROM {Tbl("RosterShareTokens")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RosterShareTokenId")} = {P}Id",
				new { DepartmentId = departmentId, Id = rosterShareTokenId }));

		public async Task<List<RosterShareToken>> GetForDepartmentAsync(int departmentId, int kind) =>
			(await QueryAsync<RosterShareToken>(
				$"SELECT * FROM {Tbl("RosterShareTokens")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Kind")} = {P}Kind " +
				$"ORDER BY {Col("CreatedOnUtc")} DESC, {Col("RosterShareTokenId")} DESC",
				new { DepartmentId = departmentId, Kind = kind })).Select(ShiftsSm1Rows.AsUtc).ToList();

		public async Task<List<RosterShareToken>> GetForUserAsync(int departmentId, string userId, int kind) =>
			(await QueryAsync<RosterShareToken>(
				$"SELECT * FROM {Tbl("RosterShareTokens")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Kind")} = {P}Kind " +
				$"AND {Col("UserId")} = {CaseInsensitive("UserId")} ORDER BY {Col("CreatedOnUtc")} DESC, {Col("RosterShareTokenId")} DESC",
				new { DepartmentId = departmentId, Kind = kind, UserId = userId })).Select(ShiftsSm1Rows.AsUtc).ToList();

		public async Task<int> TouchAsync(int rosterShareTokenId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Id", rosterShareTokenId);
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			return await ExecuteAsync(
				$"UPDATE {Tbl("RosterShareTokens")} SET {Col("LastUsedOnUtc")} = {P}Now, {Col("UseCount")} = {Col("UseCount")} + 1 " +
				$"WHERE {Col("RosterShareTokenId")} = {P}Id",
				parameters, cancellationToken);
		}
	}
}
