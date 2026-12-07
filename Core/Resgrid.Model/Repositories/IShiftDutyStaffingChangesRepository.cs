using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Shift-driven staffing's duty windows (M0440, shifts plan §13.5). A start is claimed by inserting the window's row (the unique
	/// key refuses a second one); an end by a conditional update of the open row. Every write is scoped to the department.
	/// </summary>
	public interface IShiftDutyStaffingChangesRepository : IRepository<ShiftDutyStaffingChange>
	{
		/// <summary>The department's open rows, and every row whose window started on or after <paramref name="windowsStartedFromUtc"/>.</summary>
		Task<List<ShiftDutyStaffingChange>> GetOpenAndRecentAsync(int departmentId, DateTime windowsStartedFromUtc, CancellationToken cancellationToken = default);

		/// <summary>
		/// Rows whose window started in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>), newest first, at most <paramref name="take"/>;
		/// only <paramref name="userId"/>'s and <paramref name="shiftId"/>'s when given (filtered before the limit).
		/// </summary>
		Task<List<ShiftDutyStaffingChange>> GetHistoryAsync(int departmentId, DateTime fromUtc, DateTime toUtc, int take, string userId = null, int? shiftId = null,
			CancellationToken cancellationToken = default);

		/// <summary>The distinct members and shifts of the rows whose window started in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>).</summary>
		Task<(List<string> UserIds, List<int> ShiftIds)> GetHistoryFiltersAsync(int departmentId, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);

		/// <summary>Inserts a window's row; null when the window already has one (another pass claimed it).</summary>
		Task<ShiftDutyStaffingChange> TryInsertAsync(ShiftDutyStaffingChange row, CancellationToken cancellationToken = default);

		/// <summary>Records a decided start (outcome, when, the staffing row written, attempts).</summary>
		Task<bool> UpdateStartAsync(int departmentId, int rowId, int outcome, DateTime? startedOnUtc, int? userStateId, int attempts, DateTime nowUtc,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Claims an open end (or one a stopped pass left claimed before <paramref name="staleBeforeUtc"/>); false when another pass has it
		/// or it is already decided.
		/// </summary>
		Task<bool> TryClaimEndAsync(int departmentId, int rowId, DateTime endDueOnUtc, DateTime nowUtc, DateTime staleBeforeUtc, CancellationToken cancellationToken = default);

		/// <summary>Records a decided end on a claimed row.</summary>
		Task<bool> CompleteEndAsync(int departmentId, int rowId, int outcome, DateTime? endedOnUtc, int? userStateId, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Gives a claimed end back after a failed write, counting the attempt.</summary>
		Task<bool> ReleaseEndAsync(int departmentId, int rowId, int attempts, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Closes an open row without a staffing change (switched off, shift taken out).</summary>
		Task<bool> CloseAsync(int departmentId, int rowId, int outcome, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Records when the end first waited for the member to come off a call.</summary>
		Task<bool> SetDeferredAsync(int departmentId, int rowId, DateTime deferredSinceUtc, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Keeps an open row's window end current and clears a removal seen earlier.</summary>
		Task<bool> RefreshAsync(int departmentId, int rowId, DateTime windowEndsOnUtc, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Records that the roster stopped listing a running window's member (ended only if a later pass agrees).</summary>
		Task<bool> MarkRemovedAsync(int departmentId, int rowId, DateTime seenOnUtc, CancellationToken cancellationToken = default);

		/// <summary>Of <paramref name="userStateIds"/>, the staffing rows this automation wrote for the department.</summary>
		Task<List<int>> GetWrittenUserStateIdsAsync(int departmentId, IEnumerable<int> userStateIds, CancellationToken cancellationToken = default);

		/// <summary>Departments that have a saved shift staffing automation setting (on or off).</summary>
		Task<List<int>> GetDepartmentIdsWithSettingAsync(CancellationToken cancellationToken = default);

		/// <summary>Deletes closed rows whose window ended before <paramref name="cutoffUtc"/>, at most <paramref name="take"/>; the count deleted.</summary>
		Task<int> DeleteClosedBeforeAsync(DateTime cutoffUtc, int take, CancellationToken cancellationToken = default);
	}
}
