using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Framework;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Extensions;
using Resgrid.Repositories.DataRepository.Queries.Routes;

namespace Resgrid.Repositories.DataRepository
{
	public class RouteStopsRepository : RepositoryBase<RouteStop>, IRouteStopsRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SqlConfiguration _sqlConfiguration;
		private readonly IQueryFactory _queryFactory;
		private readonly IUnitOfWork _unitOfWork;

		public RouteStopsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration,
			IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connectionProvider = connectionProvider;
			_sqlConfiguration = sqlConfiguration;
			_queryFactory = queryFactory;
			_unitOfWork = unitOfWork;
		}

		public async Task<IEnumerable<RouteStop>> GetStopsByRoutePlanIdAsync(string routePlanId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<RouteStop>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("RoutePlanId", routePlanId);

					var query = _queryFactory.GetQuery<SelectRouteStopsByRoutePlanIdQuery>();

					return await x.QueryAsync<RouteStop>(sql: query, param: dynamicParameters, transaction: _unitOfWork.Transaction);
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

		public async Task<IEnumerable<RouteStop>> GetStopsByCallIdAsync(int callId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<RouteStop>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("CallId", callId);

					var query = _queryFactory.GetQuery<SelectRouteStopsByCallIdQuery>();

					return await x.QueryAsync<RouteStop>(sql: query, param: dynamicParameters, transaction: _unitOfWork.Transaction);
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

		public async Task<IEnumerable<RouteStop>> GetStopsByContactIdAsync(string contactId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<RouteStop>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("ContactId", contactId);

					var query = _queryFactory.GetQuery<SelectRouteStopsByContactIdQuery>();

					return await x.QueryAsync<RouteStop>(sql: query, param: dynamicParameters, transaction: _unitOfWork.Transaction);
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

		public async Task<IEnumerable<(string RoutePlanId, int Stops)>> GetStopCountsByDepartmentIdAsync(int departmentId)
		{
			var schema = _sqlConfiguration.SchemaName;
			var sql = DataConfig.DatabaseType == DatabaseTypes.Postgres
				? $"SELECT s.routeplanid, COUNT(*)::int FROM {schema}.routestops s INNER JOIN {schema}.routeplans p ON p.routeplanid = s.routeplanid " +
				  "WHERE p.departmentid = @DepartmentId AND p.isdeleted = FALSE AND s.isdeleted = FALSE GROUP BY s.routeplanid"
				: $"SELECT s.[RoutePlanId], COUNT(*) FROM {schema}.[RouteStops] s INNER JOIN {schema}.[RoutePlans] p ON p.[RoutePlanId] = s.[RoutePlanId] " +
				  "WHERE p.[DepartmentId] = @DepartmentId AND p.[IsDeleted] = 0 AND s.[IsDeleted] = 0 GROUP BY s.[RoutePlanId]";

			try
			{
				if (_unitOfWork?.Connection != null)
					return await _unitOfWork.CreateOrGetConnection().QueryAsync<(string RoutePlanId, int Stops)>(sql, new { DepartmentId = departmentId }, _unitOfWork.Transaction);

				using (var conn = _connectionProvider.Create())
				{
					await conn.OpenAsync();
					return await conn.QueryAsync<(string RoutePlanId, int Stops)>(sql, new { DepartmentId = departmentId });
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				throw;
			}
		}
	}
}
