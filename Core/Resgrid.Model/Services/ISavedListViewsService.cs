using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>Saved views of list pages (§18.2): a member's own views and the department's shared ones.</summary>
	public interface ISavedListViewsService
	{
		/// <summary>The views the member sees on the list: shared first, then their own, by name. Never throws (empty on failure).</summary>
		Task<List<SavedListView>> GetVisibleAsync(int departmentId, string userId, string listKey);

		/// <summary>
		/// Saves the list's current filters under a name. Only the list's allowed query keys are kept. Sharing needs
		/// <paramref name="managesList"/>. A member keeps at most 25 views per list; a list at most 50 shared ones.
		/// </summary>
		Task<(SavedListView View, SavedListViewErrors Error)> SaveAsync(int departmentId, string userId, string listKey, string name, string queryString,
			bool share, bool managesList, CancellationToken cancellationToken = default);

		/// <summary>Deletes a view the member saved (or, for a manager of the list, a shared one). False when not found or not theirs.</summary>
		Task<bool> DeleteAsync(int departmentId, string userId, string listKey, int savedListViewId, bool managesList, CancellationToken cancellationToken = default);
	}
}
