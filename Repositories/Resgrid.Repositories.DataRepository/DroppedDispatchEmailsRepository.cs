using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>Dispatch emails that did not become a call (M0503). Rows are inserted with the base <c>InsertAsync</c>.</summary>
	public class DroppedDispatchEmailsRepository : RmsRepositoryBase<DroppedDispatchEmail>, IDroppedDispatchEmailsRepository
	{
		private const string Table = "DroppedDispatchEmails";

		public DroppedDispatchEmailsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<DroppedDispatchEmail>> GetRecentForDepartmentAsync(int departmentId, int take, CancellationToken cancellationToken = default)
		{
			// IX_DroppedDispatchEmails_Department_ReceivedOn serves both the filter and the order.
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("ReceivedOn")} DESC LIMIT {P}Take"
				: $"SELECT TOP ({P}Take) * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("ReceivedOn")} DESC";

			return QueryAsync<DroppedDispatchEmail>(sql, new { DepartmentId = departmentId, Take = take }, cancellationToken);
		}

		public Task<int> PurgeReceivedBeforeAsync(DateTime before, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync(
				$"DELETE FROM {Tbl(Table)} WHERE {Col("ReceivedOn")} < {P}Before",
				new { Before = DatabaseTimestamp(before) },
				cancellationToken);
		}
	}
}
