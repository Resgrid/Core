using System;
using System.Data.Common;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries.Permissions;

namespace Resgrid.Repositories.DataRepository
{
	public class PermissionsRepository : RepositoryBase<Permission>, IPermissionsRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SqlConfiguration _sqlConfiguration;
		private readonly IQueryFactory _queryFactory;
		private readonly IUnitOfWork _unitOfWork;

		public PermissionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connectionProvider = connectionProvider;
			_sqlConfiguration = sqlConfiguration;
			_queryFactory = queryFactory;
			_unitOfWork = unitOfWork;
		}

		public async Task<Permission> GetPermissionByDepartmentTypeAsync(int departmentId, int type)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<Permission>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);
					dynamicParameters.Add("Type", type);

					var query = _queryFactory.GetQuery<SelectPermissionByDepartmentTypeQuery>();

					return await x.QueryFirstOrDefaultAsync<Permission>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction);
				});

				DbConnection conn = null;
				if (_unitOfWork?.Connection == null)
				{
					using (conn = _connectionProvider.Create())
					{
						await conn.OpenAsync();

						return await selectFunction(conn);
					}
				}
				else
				{
					conn = _unitOfWork.CreateOrGetConnection();

					return await selectFunction(conn);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);

				throw;
			}
		}

		public Task<int> UpdatePermissionActionAsync(int departmentId, int type, int action, bool? lockToGroup, string updatedBy, DateTime updatedOn) =>
			ExecutePermissionUpdateAsync(_queryFactory.GetQuery<UpdatePermissionActionQuery>(), departmentId, type, "Action", action, lockToGroup, updatedBy, updatedOn);

		public Task<int> UpdatePermissionDataAsync(int departmentId, int type, string data, bool? lockToGroup, string updatedBy, DateTime updatedOn) =>
			ExecutePermissionUpdateAsync(_queryFactory.GetQuery<UpdatePermissionDataQuery>(), departmentId, type, "Data", data, lockToGroup, updatedBy, updatedOn);

		/// <summary>One column-scoped UPDATE of an existing row; returns the rows changed (0 when the department has no row of this type).</summary>
		private async Task<int> ExecutePermissionUpdateAsync(string query, int departmentId, int type, string column, object value, bool? lockToGroup, string updatedBy, DateTime updatedOn)
		{
			try
			{
				var updateFunction = new Func<DbConnection, Task<int>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);
					dynamicParameters.Add("Type", type);
					dynamicParameters.Add(column, value);
					// Typed even when null (null = keep the stored lock via COALESCE), so the provider sends a boolean null, not an untyped one.
					dynamicParameters.Add("LockToGroup", lockToGroup, System.Data.DbType.Boolean);
					dynamicParameters.Add("UpdatedBy", updatedBy);
					dynamicParameters.Add("UpdatedOn", updatedOn);

					return await x.ExecuteAsync(sql: query, param: dynamicParameters, transaction: _unitOfWork.Transaction);
				});

				if (_unitOfWork?.Connection == null)
				{
					using (var conn = _connectionProvider.Create())
					{
						await conn.OpenAsync();

						return await updateFunction(conn);
					}
				}

				return await updateFunction(_unitOfWork.CreateOrGetConnection());
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);

				throw;
			}
		}
	}
}
