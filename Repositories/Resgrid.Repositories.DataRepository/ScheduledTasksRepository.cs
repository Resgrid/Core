using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient;
using System.Linq;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Repositories.DataRepository.Transactions;
using System.Configuration;
using Dapper;
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries.ResourceOrders;
using Resgrid.Repositories.DataRepository.Queries.ScheduledTasks;
using Resgrid.Config;
using Npgsql;
using ProtoBuf.WellKnownTypes;

namespace Resgrid.Repositories.DataRepository
{
	public class ScheduledTasksRepository : RepositoryBase<ScheduledTask>, IScheduledTasksRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SqlConfiguration _sqlConfiguration;
		private readonly IQueryFactory _queryFactory;
		private readonly IUnitOfWork _unitOfWork;

		public ScheduledTasksRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connectionProvider = connectionProvider;
			_sqlConfiguration = sqlConfiguration;
			_queryFactory = queryFactory;
			_unitOfWork = unitOfWork;
		}

		public List<ScheduledTask> GetAllTasks()
		{
			//using (IDbConnection db = new SqlConnection(connectionString))
			//{
			//	return db.Query<ScheduledTask>($"SELECT * FROM ScheduledTasks").ToList();
			//}

			return null;
		}

		public Task<IEnumerable<ScheduledTask>> GetAllActiveTasksForTypesAsync(List<int> types) => GetTasksForTypesAsync(types, activeOnly: true);

		public Task<IEnumerable<ScheduledTask>> GetAllTasksForTypesAsync(List<int> types) => GetTasksForTypesAsync(types, activeOnly: false);

		private async Task<IEnumerable<ScheduledTask>> GetTasksForTypesAsync(List<int> types, bool activeOnly)
		{
			if (Config.DataConfig.DatabaseType == DatabaseTypes.Postgres)
			{
				var active = activeOnly ? " AND st.active = true" : string.Empty;
				using (IDbConnection db = new NpgsqlConnection(DataConfig.CoreConnectionString))
				{
					var knownDepartments = await db.QueryAsync<ScheduledTask>($@"SELECT st.*, d.departmentid as departmentid, d.timezone as departmenttimezone
																					FROM scheduledtasks st
																					INNER JOIN departments d ON d.departmentid = st.departmentid
																					WHERE st.departmentid > 0{active} AND st.tasktype = any (@types)", new { types = types });

					var unknownDepartments = await db.QueryAsync<ScheduledTask>($@"SELECT st.*, d.departmentid as departmentid, d.timezone as departmenttimezone
																					FROM scheduledtasks st
																					INNER JOIN departmentmembers dm ON dm.userid = st.userid
																					INNER JOIN departments d ON d.departmentid = dm.departmentid
																					WHERE st.departmentid = 0{active} AND st.tasktype = any (@types)
																						AND dm.isdeleted = false AND (dm.isdisabled IS NULL OR dm.isdisabled = false)", new { types = types });

					return knownDepartments.Concat(unknownDepartments);
				}
			}
			else
			{
				var active = activeOnly ? " AND st.Active = 1" : string.Empty;
				using (IDbConnection db = new SqlConnection(DataConfig.CoreConnectionString))
				{
					var knownDepartments = await db.QueryAsync<ScheduledTask>($@"SELECT st.*, d.DepartmentId as 'DepartmentId', d.TimeZone as 'DepartmentTimeZone'
																					FROM ScheduledTasks st
																					INNER JOIN Departments d ON d.DepartmentId = st.DepartmentId
																					WHERE st.DepartmentId > 0{active} AND st.TaskType IN @types", new { types = types });

					var unknownDepartments = await db.QueryAsync<ScheduledTask>($@"SELECT st.*, d.DepartmentId as 'DepartmentId', d.TimeZone as 'DepartmentTimeZone'
																					FROM ScheduledTasks st
																					INNER JOIN DepartmentMembers dm ON dm.UserId = st.UserId
																					INNER JOIN Departments d ON d.DepartmentId = dm.DepartmentId
																					WHERE st.DepartmentId = 0{active} AND st.TaskType IN @types
																						AND dm.IsDeleted = 0 AND (dm.IsDisabled IS NULL OR dm.IsDisabled = 0)", new { types = types });

					return knownDepartments.Concat(unknownDepartments);
				}
			}
		}

		public async Task<IEnumerable<ScheduledTask>> GetAllUpcomingOrRecurringReportDeliveryTasksAsync()
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<ScheduledTask>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					// A one-time date is the department's own wall clock, so it can be most of a day behind UTC; the query only drops
					// the ones long past and the scheduler decides, in the department's zone, what is due.
					dynamicParameters.Add("DateTime", DateTime.UtcNow.AddDays(-1));

					var query = _queryFactory.GetQuery<SelectAllUpcomingOrRecurringReportTasksQuery>();

					return await x.QueryAsync<ScheduledTask>(sql: query,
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

		public async Task<bool> DeleteAllTasksForUserAsync(string userId, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (Config.DataConfig.DatabaseType == DatabaseTypes.Postgres)
			{
				using (var db = new NpgsqlConnection(DataConfig.CoreConnectionString))
				{
					await db.OpenAsync(cancellationToken);

					// Logs and their tasks go together: never leave tasks whose logs are already gone.
					using (var transaction = db.BeginTransaction())
					{
						try
						{
							await db.ExecuteAsync(new Dapper.CommandDefinition(@"DELETE FROM scheduledtasklogs WHERE scheduledtaskid IN (SELECT scheduledtaskid FROM scheduledtasks WHERE userid = @userId)", new { userId = userId }, transaction: transaction, cancellationToken: cancellationToken));
							await db.ExecuteAsync(new Dapper.CommandDefinition(@"DELETE FROM scheduledtasks WHERE userid = @userId", new { userId = userId }, transaction: transaction, cancellationToken: cancellationToken));

							transaction.Commit();
						}
						catch
						{
							transaction.Rollback();
							throw;
						}
					}
				}
			}
			else
			{
				using (var db = new SqlConnection(DataConfig.CoreConnectionString))
				{
					await db.OpenAsync(cancellationToken);

					using (var transaction = db.BeginTransaction())
					{
						try
						{
							await db.ExecuteAsync(new Dapper.CommandDefinition(@"DELETE FROM ScheduledTaskLogs WHERE ScheduledTaskId IN (SELECT ScheduledTaskId FROM ScheduledTasks WHERE UserId = @userId)", new { userId = userId }, transaction: transaction, cancellationToken: cancellationToken));
							await db.ExecuteAsync(new Dapper.CommandDefinition(@"DELETE FROM ScheduledTasks WHERE UserId = @userId", new { userId = userId }, transaction: transaction, cancellationToken: cancellationToken));

							transaction.Commit();
						}
						catch
						{
							transaction.Rollback();
							throw;
						}
					}
				}
			}

			return true;
		}

		public async Task<bool> DeleteAllTasksForUserInDepartmentAsync(string userId, int departmentId, CancellationToken cancellationToken = default(CancellationToken))
		{
			// Fail closed: a non-positive id would match the legacy DepartmentId = 0 rows,
			// which belong to the user across departments and must survive a single-department revoke.
			if (departmentId <= 0)
			{
				Logging.LogWarning($"DeleteAllTasksForUserInDepartmentAsync called with non-positive departmentId {departmentId} for user {userId}; skipping delete.");
				return false;
			}

			if (Config.DataConfig.DatabaseType == DatabaseTypes.Postgres)
			{
				using (var db = new NpgsqlConnection(DataConfig.CoreConnectionString))
				{
					await db.OpenAsync(cancellationToken);

					// Logs and their tasks go together: never leave tasks whose logs are already gone.
					using (var transaction = db.BeginTransaction())
					{
						try
						{
							await db.ExecuteAsync(new Dapper.CommandDefinition(@"DELETE FROM scheduledtasklogs WHERE scheduledtaskid IN (SELECT scheduledtaskid FROM scheduledtasks WHERE userid = @userId AND departmentid = @departmentId)", new { userId = userId, departmentId = departmentId }, transaction: transaction, cancellationToken: cancellationToken));
							await db.ExecuteAsync(new Dapper.CommandDefinition(@"DELETE FROM scheduledtasks WHERE userid = @userId AND departmentid = @departmentId", new { userId = userId, departmentId = departmentId }, transaction: transaction, cancellationToken: cancellationToken));

							transaction.Commit();
						}
						catch
						{
							transaction.Rollback();
							throw;
						}
					}
				}
			}
			else
			{
				using (var db = new SqlConnection(DataConfig.CoreConnectionString))
				{
					await db.OpenAsync(cancellationToken);

					using (var transaction = db.BeginTransaction())
					{
						try
						{
							await db.ExecuteAsync(new Dapper.CommandDefinition(@"DELETE FROM ScheduledTaskLogs WHERE ScheduledTaskId IN (SELECT ScheduledTaskId FROM ScheduledTasks WHERE UserId = @userId AND DepartmentId = @departmentId)", new { userId = userId, departmentId = departmentId }, transaction: transaction, cancellationToken: cancellationToken));
							await db.ExecuteAsync(new Dapper.CommandDefinition(@"DELETE FROM ScheduledTasks WHERE UserId = @userId AND DepartmentId = @departmentId", new { userId = userId, departmentId = departmentId }, transaction: transaction, cancellationToken: cancellationToken));

							transaction.Commit();
						}
						catch
						{
							transaction.Rollback();
							throw;
						}
					}
				}
			}

			return true;
		}

		public List<Department> GetDepartmentsForSelectedTasks(List<int> scheduleTasksIds)
		{
			//using (IDbConnection db = new SqlConnection(connectionString))
			//{
			//	return db.Query<Department>($"SELECT d.* FROM Departments d INNER JOIN DepartmentMembers dm on dm.DepartmentId = d.DepartmentId INNER JOIN ScheduledTasks st ON st.UserId = dm.UserId WHERE st.ScheduledTaskId IN @scheduleTasksIds", new { scheduleTasksIds = scheduleTasksIds }).ToList();
			//}

			return null;
		}
	}
}
