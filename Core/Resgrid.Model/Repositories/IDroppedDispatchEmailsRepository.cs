using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>Dispatch emails that did not become a call (DroppedDispatchEmails, M0503).</summary>
	public interface IDroppedDispatchEmailsRepository : IRepository<DroppedDispatchEmail>
	{
		/// <summary>The department's newest <paramref name="take"/> rows, newest first.</summary>
		Task<IEnumerable<DroppedDispatchEmail>> GetRecentForDepartmentAsync(int departmentId, int take, CancellationToken cancellationToken = default);

		Task<int> PurgeReceivedBeforeAsync(DateTime before, CancellationToken cancellationToken = default);
	}
}
