using System;
using System.Collections.Generic;
using System.Threading;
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

		/// <summary>
		/// The shift log digest's "work orders closed" (SM12): a department's live work orders in Closed status with a ClosedOn in
		/// [<paramref name="fromUtc"/>, <paramref name="untilUtc"/>) that target <paramref name="groupId"/> or one of <paramref name="unitIds"/>,
		/// earliest closed first (at most <paramref name="take"/>; Id, DepartmentId and ClosedOn only), and whether more match than that. One
		/// statement reads one row past the page, so the answer never mixes two snapshots (an order closed or reopened between a page and a
		/// separate count). Ordered by closing time, unlike the work-order list (number order), so no closure in the window sits behind orders
		/// closed before it.
		/// </summary>
		Task<(List<Resgrid.Model.WorkOrders.WorkOrder> Items, bool Truncated)> ClosedWorkOrdersAsync(int departmentId, int groupId, IReadOnlyCollection<int> unitIds, DateTime fromUtc,
			DateTime untilUtc, int take, CancellationToken cancellationToken = default);
	}
}
