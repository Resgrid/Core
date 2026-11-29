using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// The reads of the Workforce Pro shift log tables (SM12, M0430) that the generic IWorkforceRowRepository (equality filters, one department
	/// at a time) cannot answer: the sweep's cross-department work list and the review queue (a time range and a not-equal member test).
	/// </summary>
	public interface IShiftLogRepository
	{
		/// <summary>Departments with at least one active anchor, after <paramref name="afterDepartmentId"/>, ascending.</summary>
		Task<List<int>> DepartmentsWithActiveAnchorsAsync(int afterDepartmentId, int take = 500);

		/// <summary>
		/// A department's links finalized at or after <paramref name="finalizedSinceUtc"/> and not reviewed, oldest finalized first (at most
		/// <paramref name="take"/>) with the true count: in <paramref name="groupIds"/> (null for every group, empty for none) and, when
		/// <paramref name="excludeUserId"/> is set, never a link that member signed off or finalized (case-insensitive member ids).
		/// </summary>
		Task<(List<ShiftLogLink> Items, int Total)> AwaitingReviewAsync(int departmentId, DateTime finalizedSinceUtc, IReadOnlyCollection<int> groupIds, string excludeUserId, int take);
	}
}
