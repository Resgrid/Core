using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>Saved views of list pages (§18.2): a member's own views and the department's shared ones. Free; no plan gate.</summary>
	public class SavedListViewsService : ISavedListViewsService
	{
		private readonly ISavedListViewsRepository _views;

		public SavedListViewsService(ISavedListViewsRepository views)
		{
			_views = views;
		}

		public async Task<List<SavedListView>> GetVisibleAsync(int departmentId, string userId, string listKey)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || !SavedListKeys.IsKnown(listKey))
				return new List<SavedListView>();
			try
			{
				return SavedListViewRules.Visible(await _views.GetForListAsync(departmentId, userId, listKey), userId);
			}
			catch (Exception ex)
			{
				// A list page still renders without its saved views.
				Logging.LogException(ex, "Saved list views could not be loaded.");
				return new List<SavedListView>();
			}
		}

		public async Task<(SavedListView View, SavedListViewErrors Error)> SaveAsync(int departmentId, string userId, string listKey, string name, string queryString,
			bool share, bool managesList, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || !SavedListKeys.IsKnown(listKey))
				return (null, SavedListViewErrors.UnknownList);

			var cleanName = SavedListViewRules.CleanName(name);
			if (cleanName == null)
				return (null, SavedListViewErrors.NameRequired);

			var query = SavedListViewRules.Normalize(queryString, SavedListKeys.AllowedKeys(listKey));
			if (query == null)
				return (null, SavedListViewErrors.NothingToSave);

			if (share && !managesList)
				return (null, SavedListViewErrors.NotAllowedToShare);

			var existing = await _views.GetForListAsync(departmentId, userId, listKey) ?? new List<SavedListView>();
			var own = existing.Where(v => string.Equals(v.UserId, userId, StringComparison.OrdinalIgnoreCase)).ToList();
			// Saving under a name the member already used replaces that view (same sharing rule applies), so it never adds to the limits.
			var same = own.FirstOrDefault(v => v.IsShared == share && string.Equals(v.Name, cleanName, StringComparison.CurrentCultureIgnoreCase));
			if (same == null && (own.Count >= SavedListViewRules.MaxPerMember || (share && existing.Count(v => v.IsShared) >= SavedListViewRules.MaxSharedPerList)))
				return (null, SavedListViewErrors.TooMany);

			if (same != null)
				await _views.DeleteViewAsync(departmentId, same.SavedListViewId, CancellationToken.None);

			var view = new SavedListView
			{
				DepartmentId = departmentId,
				UserId = userId,
				ListKey = listKey,
				Name = cleanName,
				QueryString = query,
				IsShared = share,
				CreatedOn = DateTime.UtcNow
			};
			// Runs to completion even if the member navigates away: the view either exists or it does not.
			return (await _views.InsertAsync(view, CancellationToken.None), SavedListViewErrors.None);
		}

		public async Task<bool> DeleteAsync(int departmentId, string userId, string listKey, int savedListViewId, bool managesList, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || savedListViewId <= 0 || string.IsNullOrWhiteSpace(userId) || !SavedListKeys.IsKnown(listKey))
				return false;

			var view = (await _views.GetForListAsync(departmentId, userId, listKey) ?? new List<SavedListView>())
				.FirstOrDefault(v => v.SavedListViewId == savedListViewId);
			if (!SavedListViewRules.CanDelete(view, userId, managesList))
				return false;

			return await _views.DeleteViewAsync(departmentId, savedListViewId, CancellationToken.None) > 0;
		}
	}
}
