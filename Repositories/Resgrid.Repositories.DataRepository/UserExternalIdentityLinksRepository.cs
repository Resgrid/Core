using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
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
	public class UserExternalIdentityLinksRepository : RepositoryBase<UserExternalIdentityLink>, IUserExternalIdentityLinksRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly IUnitOfWork _unitOfWork;
		private readonly string _table;
		private readonly string _membersTable;
		private readonly bool _isPostgres;

		public UserExternalIdentityLinksRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration,
			IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connectionProvider = connectionProvider;
			_unitOfWork = unitOfWork;
			_isPostgres = DataConfig.DatabaseType == DatabaseTypes.Postgres;
			_table = _isPostgres
				? $"{sqlConfiguration.SchemaName}.userexternalidentitylinks"
				: $"{sqlConfiguration.SchemaName}.[UserExternalIdentityLinks]";
			_membersTable = _isPostgres
				? $"{sqlConfiguration.SchemaName}.departmentmembers"
				: $"{sqlConfiguration.SchemaName}.[DepartmentMembers]";
		}

		public Task<UserExternalIdentityLink> GetActiveBySubjectAsync(string departmentSsoConfigId, string externalSubject)
		{
			var where = _isPostgres
				? "departmentssoconfigid = @ConfigId AND externalsubject = @ExternalSubject AND isactive = TRUE"
				: "[DepartmentSsoConfigId] = @ConfigId AND [ExternalSubject] = @ExternalSubject AND [IsActive] = 1";
			return QuerySingleAsync(where, new { ConfigId = departmentSsoConfigId, ExternalSubject = externalSubject });
		}

		public Task<UserExternalIdentityLink> GetActiveByUserAndConfigAsync(string userId, string departmentSsoConfigId)
		{
			var where = _isPostgres
				? "userid = @UserId AND departmentssoconfigid = @ConfigId AND isactive = TRUE"
				: "[UserId] = @UserId AND [DepartmentSsoConfigId] = @ConfigId AND [IsActive] = 1";
			return QuerySingleAsync(where, new { UserId = userId, ConfigId = departmentSsoConfigId });
		}

		public async Task<IReadOnlyList<UserExternalIdentityLink>> GetActiveByUserAsync(string userId)
		{
			var where = _isPostgres ? "userid = @UserId AND isactive = TRUE" : "[UserId] = @UserId AND [IsActive] = 1";
			var links = await WithConnectionAsync(connection => connection.QueryAsync<UserExternalIdentityLink>(
				$"SELECT * FROM {_table} WHERE {where}", new { UserId = userId }, _unitOfWork?.Transaction));
			return links.ToList();
		}

		public async Task<IReadOnlyList<string>> GetSsoManagedUserIdsAsync(int departmentId)
		{
			// ExternalIdentityLinkService.GetSsoManagementStateAsync's IsSsoManaged, for a whole department.
			var sql = _isPostgres
				? $@"SELECT DISTINCT dm.userid FROM {_membersTable} dm
					WHERE dm.departmentid = @DepartmentId AND (
						EXISTS (SELECT 1 FROM {_table} l WHERE l.userid = dm.userid AND l.isactive = TRUE)
						OR EXISTS (SELECT 1 FROM {_membersTable} m WHERE m.userid = dm.userid AND m.isdeleted = FALSE
							AND (btrim(m.externalssoid) <> '' OR m.ssolinkedon IS NOT NULL)))"
				: $@"SELECT DISTINCT dm.[UserId] FROM {_membersTable} dm
					WHERE dm.[DepartmentId] = @DepartmentId AND (
						EXISTS (SELECT 1 FROM {_table} l WHERE l.[UserId] = dm.[UserId] AND l.[IsActive] = 1)
						OR EXISTS (SELECT 1 FROM {_membersTable} m WHERE m.[UserId] = dm.[UserId] AND m.[IsDeleted] = 0
							AND (LTRIM(RTRIM(m.[ExternalSsoId])) <> '' OR m.[SsoLinkedOn] IS NOT NULL)))";
			var ids = await WithConnectionAsync(connection => connection.QueryAsync<string>(sql, new { DepartmentId = departmentId }, _unitOfWork?.Transaction));
			return ids.ToList();
		}

		private Task<UserExternalIdentityLink> QuerySingleAsync(string where, object parameters) =>
			WithConnectionAsync(connection => connection.QueryFirstOrDefaultAsync<UserExternalIdentityLink>(
				$"SELECT * FROM {_table} WHERE {where}", parameters, _unitOfWork?.Transaction));

		private async Task<TResult> WithConnectionAsync<TResult>(Func<DbConnection, Task<TResult>> operation)
		{
			if (_unitOfWork?.Connection != null)
				return await operation(_unitOfWork.CreateOrGetConnection());

			using var connection = _connectionProvider.Create();
			await connection.OpenAsync();
			return await operation(connection);
		}
	}
}
