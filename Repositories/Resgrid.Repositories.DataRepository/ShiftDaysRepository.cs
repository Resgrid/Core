using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries.Shifts;
using CommandDefinition = Dapper.CommandDefinition;

namespace Resgrid.Repositories.DataRepository
{
	public class ShiftDaysRepository : AuditedConfigurationRepository<ShiftDay>, IShiftDaysRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SqlConfiguration _sqlConfiguration;
		private readonly IQueryFactory _queryFactory;
		private readonly IUnitOfWork _unitOfWork;

		public ShiftDaysRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory, Resgrid.Model.AdminAssist.IConfigurationChangeJournal configurationJournal = null)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory, configurationJournal)
		{
			_connectionProvider = connectionProvider;
			_sqlConfiguration = sqlConfiguration;
			_queryFactory = queryFactory;
			_unitOfWork = unitOfWork;
		}

		public async Task LockForAdmissionAsync(int shiftDayId, System.Threading.CancellationToken cancellationToken)
		{
			var transaction = _unitOfWork.Transaction ?? throw new InvalidOperationException("Admission requires a transaction.");
			var table = $"{_sqlConfiguration.SchemaName}.{_sqlConfiguration.ShiftDaysTable}";
			var sql = Config.DataConfig.DatabaseType == Config.DatabaseTypes.Postgres
				? $"SELECT ShiftDayId FROM {table} WHERE ShiftDayId = @shiftDayId FOR UPDATE"
				: $"SELECT ShiftDayId FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE ShiftDayId = @shiftDayId";
			await transaction.Connection.ExecuteScalarAsync<int?>(new CommandDefinition(sql, new { shiftDayId }, transaction, cancellationToken: cancellationToken));
		}

		public async Task<bool> LockMemberForAdmissionAsync(int departmentId, string userId, bool wait, CancellationToken cancellationToken)
		{
			const int timeoutMs = 15000;
			var transaction = _unitOfWork.Transaction ?? throw new InvalidOperationException("Admission requires a transaction.");
			var resource = $"ShiftAdmission:{departmentId.ToString(CultureInfo.InvariantCulture)}:{userId.ToUpperInvariant()}";
			if (Config.DataConfig.DatabaseType == Config.DatabaseTypes.Postgres)
			{
				var started = Stopwatch.GetTimestamp();
				var command = new CommandDefinition("SELECT pg_try_advisory_xact_lock(hashtextextended(@resource, 0));",
					new { resource }, transaction, cancellationToken: cancellationToken);
				while (!await transaction.Connection.ExecuteScalarAsync<bool>(command))
				{
					var remaining = timeoutMs - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
					if (!wait || remaining <= 0)
						return false;
					await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(100, remaining)), cancellationToken);
				}
				return true;
			}

			const string sql = """
				DECLARE @result int;
				EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @timeout;
				SELECT @result;
				""";
			var result = await transaction.Connection.ExecuteScalarAsync<int>(new CommandDefinition(
				sql, new { resource, timeout = wait ? timeoutMs : 0 }, transaction, cancellationToken: cancellationToken));
			if (result == -1)
				return false;
			if (result < 0)
				throw new InvalidOperationException($"Could not lock the member for shift admission (sp_getapplock returned {result}).");
			return true;
		}

		public async Task<List<int>> GetDaysWithWaitlistsAsync(DateTime fromDate, int afterDayId, int limit, CancellationToken cancellationToken)
		{
			var days = $"{_sqlConfiguration.SchemaName}.{_sqlConfiguration.ShiftDaysTable}";
			var signups = $"{_sqlConfiguration.SchemaName}.{_sqlConfiguration.ShiftSignupsTable}";
			var postgres = Config.DataConfig.DatabaseType == Config.DatabaseTypes.Postgres;
			var top = postgres ? "" : "TOP (@limit) ";
			var limitClause = postgres ? " LIMIT @limit" : "";
			var sql = $"""
				SELECT {top}d.ShiftDayId FROM {days} d
				WHERE d.ShiftDayId > @afterDayId AND d.Day >= @fromDate
					AND EXISTS (SELECT 1 FROM {signups} s WHERE s.ShiftId = d.ShiftId AND s.Kind = @waitlist
						AND s.ShiftDay >= CAST(d.Day AS date) AND s.ShiftDay < {(postgres ? "CAST(d.Day AS date) + INTERVAL '1 day'" : "DATEADD(day, 1, CAST(d.Day AS date))")})
				ORDER BY d.ShiftDayId{limitClause}
				""";
			await using var connection = _connectionProvider.Create();
			await connection.OpenAsync(cancellationToken);
			return (await connection.QueryAsync<int>(new CommandDefinition(sql,
				new { fromDate, afterDayId, limit, waitlist = (int)ShiftSignupKinds.Waitlist }, cancellationToken: cancellationToken))).AsList();
		}

		public async Task<IEnumerable<ShiftDay>> GetAllShiftDaysByShiftIdAsync(int shiftId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<ShiftDay>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("ShiftId", shiftId);

					var query = _queryFactory.GetQuery<SelectShiftDaysByShiftIdQuery>();

					return await x.QueryAsync<ShiftDay>(sql: query,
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

		public async Task<ShiftDay> GetShiftDayByIdAsync(int shiftDayId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<ShiftDay>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("ShiftDayId", shiftDayId);

					var query = _queryFactory.GetQuery<SelectShiftDayByIdQuery>();

					return (await x.QueryAsync<ShiftDay, Shift, ShiftDay>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction,
						map: (sd, s) => { sd.Shift = s; return sd; },
						splitOn: "ShiftId")).FirstOrDefault();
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
