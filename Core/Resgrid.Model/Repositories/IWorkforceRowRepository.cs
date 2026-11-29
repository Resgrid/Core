using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// The Workforce Pro tables' store (SM10 on): one generic access path for the <see cref="WorkforceRow"/> tables, the twin of
	/// <c>IReadinessRowRepository</c>. Filters are anonymous objects whose property names are columns of the row type (checked against the
	/// type; nothing else reaches the SQL): a value matches by equality, a null value by IS NULL, and an array by IN. Append-only tables
	/// (<see cref="WorkforceTables.AppendOnly"/>) refuse update and delete.
	/// </summary>
	public interface IWorkforceRowRepository
	{
		Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow;
		Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow;
		Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow;
		Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow;
		Task InsertAsync<T>(T row) where T : WorkforceRow;
		/// <summary>Writes every column. With <paramref name="expectedRevision"/>, only when the stored Revision still equals it; the caller sets
		/// the new Revision on the row. False when no row was written.</summary>
		Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow;
		Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow;
		/// <summary>Serializes a department's Workforce Pro writes inside the caller's transaction.</summary>
		Task LockDepartmentAsync(int departmentId);

		/// <summary>
		/// Tasks for list pages, soonest due first (no due date last), then newest created: open work (Open, InProgress, Blocked) and Done when
		/// <paramref name="states"/> is null. <paramref name="audiences"/> limits to (AudienceKind, AudienceId) pairs; <paramref name="claimedBy"/>
		/// / <paramref name="createdBy"/> limit by member; <paramref name="unclaimedOnly"/> keeps shared tasks nobody took.
		/// </summary>
		Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states,
			IReadOnlyCollection<(int Kind, string Id)> audiences, string claimedBy, string createdBy, bool unclaimedOnly, string categoryId,
			DateTime? dueBefore, int skip, int take);

		/// <summary>Open tasks with a due date on or before <paramref name="horizon"/> (the sweep's work list for one department).</summary>
		Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000);

		/// <summary>Departments with an open task due on or before <paramref name="horizon"/>, after <paramref name="afterDepartmentId"/>.</summary>
		Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500);

		/// <summary>The next task number in the department's numbering year (call under the department lock).</summary>
		Task<int> NextTaskNumberAsync(int departmentId, int year);

		/// <summary>Event rows of one task, oldest first.</summary>
		Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000);

		/// <summary>For the sweep: (TaskId, Kind, Step) already recorded for the given tasks, so each reminder or rung is sent once.</summary>
		Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds);

		// SM11 supervisor review (M0429). Default bodies keep test doubles of this interface compiling; WorkforceRowRepository implements both.

		/// <summary>Pending checklist reviews due on or before <paramref name="horizon"/> whose overdue step was not raised yet, soonest due first
		/// (the review sweep's work list for one department).</summary>
		Task<List<ChecklistReview>> DueReviewsAsync(int departmentId, DateTime horizon, int take = 1000) => Task.FromResult(new List<ChecklistReview>());

		/// <summary>Departments with such a review, after <paramref name="afterDepartmentId"/>, in department order.</summary>
		Task<List<int>> DepartmentsWithDueReviewsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Task.FromResult(new List<int>());

		// SM10b recurrence and files (M0431). Default bodies keep test doubles compiling; WorkforceRowRepository implements them.

		/// <summary>Departments with an active task recurrence, after <paramref name="afterDepartmentId"/>, in department order.</summary>
		Task<List<int>> DepartmentsWithActiveRecurrencesAsync(int afterDepartmentId, int take = 500) => Task.FromResult(new List<int>());

		/// <summary>A task's files without their bytes (the list never loads a blob), oldest first.</summary>
		Task<List<DepartmentTaskFile>> FileMetadataForTaskAsync(int departmentId, string taskId) => Task.FromResult(new List<DepartmentTaskFile>());

		/// <summary>A static workshift's day starts (UTC) in [from, until), as the checklist store reads them.</summary>
		Task<List<DateTime>> WorkshiftStartsAsync(int departmentId, string workshiftId, DateTime fromUtc, DateTime untilUtc) => Task.FromResult(new List<DateTime>());

		Task<bool> WorkshiftExistsAsync(int departmentId, string workshiftId) => Task.FromResult(false);

		/// <summary>A shift's days whose local date is in [fromDay, untilDay), with the shift's times, for shift-day anchors (D37).</summary>
		Task<List<(DateTime Day, string StartTime, string EndTime, int? Hours)>> ShiftDaysAsync(int departmentId, int shiftId, DateTime fromDay, DateTime untilDay) =>
			Task.FromResult(new List<(DateTime Day, string StartTime, string EndTime, int? Hours)>());

		Task<bool> ShiftExistsAsync(int departmentId, int shiftId) => Task.FromResult(false);

		/// <summary>The report's tasks: created, due or completed in [from, until), without Content, at most <paramref name="take"/>.</summary>
		Task<List<DepartmentTask>> TasksForReportAsync(int departmentId, DateTime fromUtc, DateTime untilUtc, int take) => Task.FromResult(new List<DepartmentTask>());
	}
}
