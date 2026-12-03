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
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>Public conditions boards (lifeguard use case G1, M0435): one per department, found by department or by token.</summary>
	public class PublicConditionBoardsRepository : RmsRepositoryBase<PublicConditionBoard>, IPublicConditionBoardsRepository
	{
		public PublicConditionBoardsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<PublicConditionBoard> GetByDepartmentIdAsync(int departmentId)
		{
			return QueryFirstOrDefaultAsync<PublicConditionBoard>(
				$"SELECT * FROM {Tbl("PublicConditionBoards")} WHERE {Col("DepartmentId")} = {P}DepartmentId", new { DepartmentId = departmentId });
		}

		public Task<PublicConditionBoard> GetByTokenAsync(string token)
		{
			if (!ProtocolPublicPages.IsTokenShape(token))
				return Task.FromResult<PublicConditionBoard>(null);
			var parameters = new DynamicParameters();
			parameters.Add("Token", token, System.Data.DbType.AnsiString, size: ProtocolPublicLink.TokenLength);
			return QueryFirstOrDefaultAsync<PublicConditionBoard>($"SELECT * FROM {Tbl("PublicConditionBoards")} WHERE {Col("Token")} = {P}Token", parameters);
		}
	}

	public class PublicConditionLocationsRepository : RmsRepositoryBase<PublicConditionLocation>, IPublicConditionLocationsRepository
	{
		public PublicConditionLocationsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<PublicConditionLocation>> GetForDepartmentAsync(int departmentId)
		{
			return (await QueryAsync<PublicConditionLocation>(
				$"SELECT * FROM {Tbl("PublicConditionLocations")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("SortOrder")}, {Col("PublicConditionLocationId")}",
				new { DepartmentId = departmentId })).ToList();
		}

		public Task<PublicConditionLocation> GetByIdForDepartmentAsync(int departmentId, int locationId)
		{
			return QueryFirstOrDefaultAsync<PublicConditionLocation>(
				$"SELECT * FROM {Tbl("PublicConditionLocations")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PublicConditionLocationId")} = {P}Id",
				new { DepartmentId = departmentId, Id = locationId });
		}

		// Column-scoped writes: the settings page and the condition form edit different columns of one row, and a full-row update from
		// either would write back the other's columns as they were when it read the row.
		public async Task<bool> UpdatePlacementAsync(int departmentId, int locationId, string publicName, int sortOrder, bool isVisible, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", locationId);
			parameters.Add("PublicName", publicName, System.Data.DbType.String);
			parameters.Add("SortOrder", sortOrder);
			parameters.Add("IsVisible", isVisible);
			return await ExecuteAsync(
				$"UPDATE {Tbl("PublicConditionLocations")} SET {Col("PublicName")} = {P}PublicName, {Col("SortOrder")} = {P}SortOrder, {Col("IsVisible")} = {P}IsVisible " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PublicConditionLocationId")} = {P}Id",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> UpdateConditionAsync(int departmentId, int locationId, string level, string hazards, string note, DateTime updatedOnUtc, string updatedByUserId,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", locationId);
			parameters.Add("Level", level, System.Data.DbType.String);
			parameters.Add("Hazards", hazards, System.Data.DbType.String);
			parameters.Add("Note", note, System.Data.DbType.String);
			parameters.Add("On", DatabaseTimestamp(updatedOnUtc));
			parameters.Add("UserId", updatedByUserId, System.Data.DbType.String);
			return await ExecuteAsync(
				$"UPDATE {Tbl("PublicConditionLocations")} SET {Col("Level")} = {P}Level, {Col("Hazards")} = {P}Hazards, {Col("Note")} = {P}Note, " +
				$"{Col("ConditionUpdatedOn")} = {P}On, {Col("ConditionUpdatedByUserId")} = {P}UserId " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PublicConditionLocationId")} = {P}Id",
				parameters, cancellationToken) == 1;
		}

		public async Task<bool> ClearLevelAsync(int departmentId, int locationId, string level, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", locationId);
			parameters.Add("Level", level, System.Data.DbType.String);
			return await ExecuteAsync(
				$"UPDATE {Tbl("PublicConditionLocations")} SET {Col("Level")} = NULL " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PublicConditionLocationId")} = {P}Id AND {Col("Level")} = {P}Level",
				parameters, cancellationToken) == 1;
		}
	}

	public class PublicConditionNoticesRepository : RmsRepositoryBase<PublicConditionNotice>, IPublicConditionNoticesRepository
	{
		public PublicConditionNoticesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<PublicConditionNotice>> GetCurrentForDepartmentAsync(int departmentId, DateTime utcNow)
		{
			return (await QueryAsync<PublicConditionNotice>(
				$"SELECT * FROM {Tbl("PublicConditionNotices")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RemovedOn")} IS NULL " +
				$"AND ({Col("ExpiresOn")} IS NULL OR {Col("ExpiresOn")} > {P}Now) ORDER BY {Col("Severity")} DESC, {Col("StartsOn")} DESC, {Col("PublicConditionNoticeId")} DESC",
				new { DepartmentId = departmentId, Now = DatabaseTimestamp(utcNow) })).ToList();
		}

		public Task<PublicConditionNotice> GetByIdForDepartmentAsync(int departmentId, int noticeId)
		{
			return QueryFirstOrDefaultAsync<PublicConditionNotice>(
				$"SELECT * FROM {Tbl("PublicConditionNotices")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PublicConditionNoticeId")} = {P}Id",
				new { DepartmentId = departmentId, Id = noticeId });
		}

		public async Task<bool> TryRemoveAsync(int departmentId, int noticeId, string userId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", noticeId);
			parameters.Add("UserId", userId, System.Data.DbType.String);
			parameters.Add("On", DatabaseTimestamp(utcNow));
			var changed = await ExecuteAsync(
				$"UPDATE {Tbl("PublicConditionNotices")} SET {Col("RemovedOn")} = {P}On, {Col("RemovedByUserId")} = {P}UserId " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PublicConditionNoticeId")} = {P}Id AND {Col("RemovedOn")} IS NULL",
				parameters, cancellationToken);
			return changed == 1;
		}
	}

	public class PublicConditionChangesRepository : RmsRepositoryBase<PublicConditionChange>, IPublicConditionChangesRepository
	{
		public PublicConditionChangesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<PublicConditionChange>> GetForLocationAsync(int departmentId, int locationId, int take)
		{
			var limit = Math.Clamp(take, 1, 500);
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl("PublicConditionChanges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PublicConditionLocationId")} = {P}LocationId " +
				  $"ORDER BY {Col("ChangedOn")} DESC, {Col("PublicConditionChangeId")} DESC LIMIT {limit}"
				: $"SELECT TOP ({limit}) * FROM {Tbl("PublicConditionChanges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PublicConditionLocationId")} = {P}LocationId " +
				  $"ORDER BY {Col("ChangedOn")} DESC, {Col("PublicConditionChangeId")} DESC";
			return (await QueryAsync<PublicConditionChange>(sql, new { DepartmentId = departmentId, LocationId = locationId })).ToList();
		}
	}

	/// <summary>Marine data sources per station group (lifeguard use case G5, M0436).</summary>
	public class MarineConditionSourcesRepository : RmsRepositoryBase<MarineConditionSource>, IMarineConditionSourcesRepository
	{
		public MarineConditionSourcesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<MarineConditionSource>> GetForDepartmentAsync(int departmentId)
		{
			return (await QueryAsync<MarineConditionSource>(
				$"SELECT * FROM {Tbl("MarineConditionSources")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("DepartmentGroupId")}",
				new { DepartmentId = departmentId })).ToList();
		}
	}
}
