using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>Saved views of list pages (SavedListViews, §18.2).</summary>
	public interface ISavedListViewsRepository : IRepository<SavedListView>
	{
		/// <summary>Every view on one list in the department: the member's own and every shared one.</summary>
		Task<List<SavedListView>> GetForListAsync(int departmentId, string userId, string listKey);

		Task<int> DeleteViewAsync(int departmentId, int savedListViewId, CancellationToken cancellationToken = default);
	}
}
