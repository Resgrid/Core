using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries.Calls;

namespace Resgrid.Repositories.DataRepository
{
	public partial class CallsRepository : RepositoryBase<Call>, ICallsRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SqlConfiguration _sqlConfiguration;
		private readonly IQueryFactory _queryFactory;
		private readonly IUnitOfWork _unitOfWork;

		public CallsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connectionProvider = connectionProvider;
			_sqlConfiguration = sqlConfiguration;
			_queryFactory = queryFactory;
			_unitOfWork = unitOfWork;
		}
		private bool IsSqlServer => _sqlConfiguration is Servers.SqlServer.SqlServerConfiguration;

		public async Task<List<Call>> GetCallRowsByIdsAsync(int departmentId, int[] callIds, CancellationToken cancellationToken)
		{
			if (callIds.Length == 0)
				return [];

			var filter = IsSqlServer ? "CallId IN (SELECT Id FROM OPENJSON(@Ids) WITH (Id int '$'))" : "callid = ANY(@Ids)";
			var values = IsSqlServer
				? (object)new { DepartmentId = departmentId, Ids = JsonSerializer.Serialize(callIds) }
				: new { DepartmentId = departmentId, Ids = callIds };
			// Authorization reads the current rows, independently of the call-number cache.
			var transaction = _unitOfWork.Transaction;
			var command = new Dapper.CommandDefinition($"SELECT * FROM {_sqlConfiguration.SchemaName}.Calls WHERE DepartmentId = @DepartmentId AND {filter}",
				values, transaction, cancellationToken: cancellationToken);
			if (transaction != null)
			{
				var transactionConnection = transaction.Connection ?? throw new InvalidOperationException("The call lookup transaction has no connection.");
				return (await transactionConnection.QueryAsync<Call>(command)).AsList();
			}

			await using var connection = _connectionProvider.Create();
			await connection.OpenAsync(cancellationToken);
			return (await connection.QueryAsync<Call>(command)).AsList();
		}

		public Task<Call> GetCallForProjectionAsync(int departmentId, int callId, CancellationToken cancellationToken)
		{
			var transaction = _unitOfWork.Transaction;
			var connection = transaction?.Connection ?? throw new InvalidOperationException("Reading a call for projection requires an active transaction.");

			var table = _sqlConfiguration.SchemaName + ".Calls";
			var sql = IsSqlServer
				? $"SELECT * FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE DepartmentId = @DepartmentId AND CallId = @CallId"
				: $"SELECT * FROM {table} WHERE departmentid = @DepartmentId AND callid = @CallId FOR UPDATE";
			return connection.QuerySingleOrDefaultAsync<Call>(new Dapper.CommandDefinition(sql,
				new { DepartmentId = departmentId, CallId = callId }, transaction, cancellationToken: cancellationToken));
		}

		public async Task<IEnumerable<Call>> GetAllCallsByDepartmentDateRangeAsync(int departmentId, DateTime startDate, DateTime endDate)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);
					dynamicParameters.Add("StartDate", startDate);
					dynamicParameters.Add("EndDate", endDate);

					var query = _queryFactory.GetQuery<SelectAllCallsByDidDateQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public async Task<int> GetCallsCountByDepartmentDateRangeAsync(int departmentId, DateTime startDate, DateTime endDate)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<int>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);
					dynamicParameters.Add("StartDate", startDate);
					dynamicParameters.Add("EndDate", endDate);

					var query = _queryFactory.GetQuery<SelectCallsCountByDidDateQuery>();

					return await x.ExecuteScalarAsync<int>(sql: query,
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

		public async Task<int> GetActiveCallsCountByDepartmentIdAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<int>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectActiveCallsCountByDidQuery>();

					return await x.ExecuteScalarAsync<int>(sql: query,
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

		public async Task<int> GetActiveCallsCountDispatchedToUserAsync(int departmentId, string userId, int statusCallId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<int>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);
					dynamicParameters.Add("UserId", userId);
					dynamicParameters.Add("Now", DateTime.UtcNow);
					dynamicParameters.Add("StatusCallId", statusCallId);

					var query = _queryFactory.GetQuery<SelectActiveCallsCountDispatchedToUserQuery>();

					return await x.ExecuteScalarAsync<int>(sql: query,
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

		public async Task<IEnumerable<int>> GetActiveCallIdsDispatchedToUserAsync(int departmentId, string userId, int statusCallId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<int>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);
					dynamicParameters.Add("UserId", userId);
					dynamicParameters.Add("Now", DateTime.UtcNow);
					dynamicParameters.Add("StatusCallId", statusCallId);

					var query = _queryFactory.GetQuery<SelectActiveCallIdsDispatchedToUserQuery>();

					return await x.QueryAsync<int>(sql: query,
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

		public async Task<IEnumerable<Call>> GetAllClosedCallsByDepartmentAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectAllClosedCallsByDidDateQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public async Task<IEnumerable<Call>> GetAllClosedCallsByDepartmentYearAsync(int departmentId, string year)
		{
			try
			{
				// Bounds instead of year(LoggedOn) so the (DepartmentId, LoggedOn) index can be used. SQL Server's datetime starts at 1753.
				var calendarYear = int.Parse(year.Trim());
				if (calendarYear < 1753 || calendarYear >= DateTime.MaxValue.Year)
					return new List<Call>();

				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);
					dynamicParameters.Add("YearStart", new DateTime(calendarYear, 1, 1));
					dynamicParameters.Add("YearEnd", new DateTime(calendarYear + 1, 1, 1));

					var query = _queryFactory.GetQuery<SelectAllClosedCallsByDidYearQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public async Task<IEnumerable<Call>> GetAllOpenCallsByDepartmentAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectAllOpenCallsByDidDateQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public async Task<IEnumerable<Call>> GetAllCallsByDepartmentIdLoggedOnAsync(int departmentId, DateTime loggedOn)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);
					dynamicParameters.Add("Date", loggedOn);

					var query = _queryFactory.GetQuery<SelectAllCallsByDidLoggedOnQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public async Task<IEnumerable<string>> SelectCallYearsByDeptAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<string>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectCallYearsByDeptQuery>();

					return await x.QueryAsync<string>(sql: query,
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

		public async Task<IEnumerable<Call>> GetAllNonDispatchedScheduledCallsWithinDateRange(DateTime startDate, DateTime endDate)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("StartDate", startDate);
					dynamicParameters.Add("EndDate", endDate);
					// Also calls marked sent by a dispatch claim whose process died before the broadcast went out.
					dynamicParameters.Add("StaleBefore", DateTime.UtcNow - CallDispatchClaims.Lease);

					var query = _queryFactory.GetQuery<SelectNonDispatchedScheduledCallsByDateQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public async Task<IEnumerable<Call>> GetAllNonDispatchedScheduledCallsByDepartmentIdAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectNonDispatchedScheduledCallsByDidQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public async Task<IEnumerable<Call>> GetPendingCallsByDepartmentIdAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectPendingCallsByDidQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public async Task<IEnumerable<Call>> GetAllCallsByContactIdAsync(string contactId, int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("ContactId", contactId);
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectCallsByContactQuery>();

					return await x.QueryAsync<Call>(sql: query,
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

		public void CleanUpCallDispatchAudio()
		{
			//var lastestDate = DateTime.UtcNow.AddDays(-14);

			//db.SqlQuery<IdentityUser>(@"DELETE FROM CallAttachments
			//							WHERE CallAttachmentType = 1 AND
			//							CallId IN (SELECT CallId FROM Calls
			//							WHERE LoggedOn < @DeleteBeforeDate)",
			//		new SqlParameter("@DeleteBeforeDate", lastestDate));

		}

		public async Task<IEnumerable<(int DepartmentId, int CallId)>> GetOpenCallIdsWithCheckInTimersAsync(CancellationToken cancellationToken)
		{
			await using var connection = _connectionProvider.Create();
			await connection.OpenAsync(cancellationToken);
			return await connection.QueryAsync<(int DepartmentId, int CallId)>(new Dapper.CommandDefinition(
				$"SELECT DepartmentId, CallId FROM {_sqlConfiguration.SchemaName}.Calls WHERE State = 0 AND IsDeleted = @No AND CheckInTimersEnabled = @Yes ORDER BY DepartmentId, CallId",
				new { No = false, Yes = true }, cancellationToken: cancellationToken));
		}

		public async Task<IEnumerable<Call>> GetActiveCallsWithCheckInTimersForUserAsync(string userId, int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<Call>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("UserId", userId);
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectActiveCallsWithCheckInTimersForUserQuery>();

					return await x.QueryAsync<Call>(sql: query,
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
	}
}
