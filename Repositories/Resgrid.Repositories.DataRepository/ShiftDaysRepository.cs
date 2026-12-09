using System;
using System.Collections.Generic;
using System.Data.Common;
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
			var transaction = _unitOfWork.Transaction ?? throw new InvalidOperationException("Admission requires a transaction.");
			var resource = $"ShiftAdmission:{departmentId.ToString(CultureInfo.InvariantCulture)}:{userId.ToUpperInvariant()}";
			if (Config.DataConfig.DatabaseType == Config.DatabaseTypes.Postgres)
			{
				if (!wait)
					return await transaction.Connection.ExecuteScalarAsync<bool>(new CommandDefinition(
						"SELECT pg_try_advisory_xact_lock(hashtextextended(@resource, 0));", new { resource }, transaction, cancellationToken: cancellationToken));

				await transaction.Connection.ExecuteAsync(new CommandDefinition(
					"SELECT pg_advisory_xact_lock(hashtextextended(@resource, 0));", new { resource }, transaction, cancellationToken: cancellationToken));
				return true;
			}

			const string sql = """
				DECLARE @result int;
				EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @timeout;
				SELECT @result;
				""";
			var result = await transaction.Connection.ExecuteScalarAsync<int>(new CommandDefinition(
				sql, new { resource, timeout = wait ? 15000 : 0 }, transaction, cancellationToken: cancellationToken));
			if (!wait && result == -1)
				return false;
			if (result < 0)
				throw new InvalidOperationException($"Could not lock the member for shift admission (sp_getapplock returned {result}).");
			return true;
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
