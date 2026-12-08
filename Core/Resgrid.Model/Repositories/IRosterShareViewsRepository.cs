using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Views of live roster links and station displays per department-local day (M0455 RosterShareViews; shifts plan §12.3 "share-link views,
	/// count per day, no viewer data"). One row per token and day, counted with an atomic upsert on both engines.
	/// </summary>
	public interface IRosterShareViewsRepository : IRepository<RosterShareView>
	{
		/// <summary>Adds one view to the token's row for <paramref name="day"/> (the date part only), creating it at 1. Returns the new count.</summary>
		Task<int> IncrementAsync(int rosterShareTokenId, int departmentId, DateTime day, CancellationToken cancellationToken = default);

		/// <summary>The department's rows on or after <paramref name="fromDay"/>, oldest first.</summary>
		Task<List<RosterShareView>> GetForDepartmentAsync(int departmentId, DateTime fromDay);

		/// <summary>One token's rows on or after <paramref name="fromDay"/> (only when it is the department's), oldest first.</summary>
		Task<List<RosterShareView>> GetForTokenAsync(int departmentId, int rosterShareTokenId, DateTime fromDay);
	}
}
