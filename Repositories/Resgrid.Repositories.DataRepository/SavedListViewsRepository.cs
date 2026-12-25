using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>Saved views of list pages (SavedListViews, §18.2).</summary>
	public class SavedListViewsRepository : RmsRepositoryBase<SavedListView>, ISavedListViewsRepository
	{
		public SavedListViewsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<SavedListView>> GetForListAsync(int departmentId, string userId, string listKey)
		{
			return (await QueryAsync<SavedListView>(
				$"SELECT * FROM {Tbl("SavedListViews")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ListKey")} = {P}ListKey " +
				$"AND ({Col("IsShared")} = {P}Shared OR {Col("UserId")} = {CaseInsensitive("UserId")})",
				new { DepartmentId = departmentId, ListKey = listKey ?? string.Empty, UserId = userId ?? string.Empty, Shared = true })).ToList();
		}

		public Task<int> DeleteViewAsync(int departmentId, int savedListViewId, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync($"DELETE FROM {Tbl("SavedListViews")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SavedListViewId")} = {P}Id",
				new { DepartmentId = departmentId, Id = savedListViewId }, cancellationToken);
		}
	}
}
