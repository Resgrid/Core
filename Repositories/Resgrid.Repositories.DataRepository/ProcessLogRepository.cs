using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading;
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
	public class ProcessLogRepository : RepositoryBase<ProcessLog>, IProcessLogRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SqlConfiguration _sqlConfiguration;
		private readonly IQueryFactory _queryFactory;
		private readonly IUnitOfWork _unitOfWork;

		public ProcessLogRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connectionProvider = connectionProvider;
			_sqlConfiguration = sqlConfiguration;
			_queryFactory = queryFactory;
			_unitOfWork = unitOfWork;
		}

		public async Task<IEnumerable<ProcessLog>> GetByTypeAndSourcesAsync(ProcessLogTypes type, IEnumerable<int> sourceIds, CancellationToken cancellationToken = default)
		{
			var ids = (sourceIds ?? Enumerable.Empty<int>()).Distinct().ToArray();
			if (ids.Length == 0)
				return Enumerable.Empty<ProcessLog>();

			// One JSON parameter on SQL Server, so a long list cannot pass its parameter ceiling.
			var isSqlServer = DataConfig.DatabaseType != DatabaseTypes.Postgres;
			var filter = isSqlServer ? "SourceId IN (SELECT Id FROM OPENJSON(@Ids) WITH (Id int '$'))" : "sourceid = ANY(@Ids)";
			var values = isSqlServer
				? (object)new { Type = (int)type, Ids = JsonSerializer.Serialize(ids) }
				: new { Type = (int)type, Ids = ids };
			var sql = $"SELECT * FROM {_sqlConfiguration.SchemaName}.ProcessLogs WHERE Type = @Type AND {filter} ORDER BY ProcessLogId";

			Task<IEnumerable<ProcessLog>> ReadAsync(DbConnection connection) =>
				connection.QueryAsync<ProcessLog>(new Dapper.CommandDefinition(sql, values, _unitOfWork.Transaction, cancellationToken: cancellationToken));

			if (_unitOfWork?.Connection != null)
				return await ReadAsync(_unitOfWork.CreateOrGetConnection());

			await using var own = _connectionProvider.Create();
			await own.OpenAsync(cancellationToken);
			return await ReadAsync(own);
		}
	}
}
