using System;
using Resgrid.Model.WorkforcePay;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// The Workforce Pro tables' store (SM10 on): one generic access path for the <see cref="WorkforceRow"/> tables, the twin of
	/// <c>IReadinessRowRepository</c>. Filters are anonymous objects whose property names are columns of the row type (checked against the
	/// type; nothing else reaches the SQL): a value matches by equality, a null value by IS NULL, an array by IN, and a
	/// <see cref="WorkforceRowRange"/> (date columns) by the half-open range. Append-only tables
	/// (<see cref="WorkforceTables.AppendOnly"/>) refuse update and delete.
	/// </summary>
	public interface IWorkforceRowRepository
	{
		Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow;
		Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow;
		Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow;
		/// <summary><see cref="ListAsync{T}(int, object, int, int, bool)"/> whose read stops when <paramref name="cancellationToken"/> is cancelled (a
		/// caller paging through a list stops with its request). The default body keeps test doubles compiling (it reads without the token).</summary>
		Task<List<T>> ListAsync<T>(int departmentId, object filter, int skip, int take, bool newestFirst, CancellationToken cancellationToken) where T : WorkforceRow
		{
			cancellationToken.ThrowIfCancellationRequested();
			return ListAsync<T>(departmentId, filter, skip, take, newestFirst);
		}
		/// <summary>
		/// <see cref="ListAsync{T}(int, object, int, int, bool)"/> (oldest created first) narrowed in the database to rows whose
		/// <paramref name="dateColumn"/> (a DateTime column of the row type) is in [<paramref name="fromInclusive"/>, <paramref name="untilExclusive"/>)
		/// before the page is taken, so rows outside the range never fill a capped read. The default body keeps test doubles compiling (it filters
		/// the unranged pages in memory).
		/// </summary>
		async Task<List<T>> ListInRangeAsync<T>(int departmentId, object filter, string dateColumn, DateTime fromInclusive, DateTime untilExclusive, int skip, int take,
			CancellationToken cancellationToken = default) where T : WorkforceRow
		{
			var property = typeof(T).GetProperty(dateColumn ?? string.Empty);
			if (property == null || property.PropertyType != typeof(DateTime) && property.PropertyType != typeof(DateTime?))
				throw new ArgumentException("Unknown workforce date column " + dateColumn + ".");
			var rows = new List<T>();
			for (var page = 0; ; page += 5000)
			{
				var chunk = await ListAsync<T>(departmentId, filter, page, 5000, false, cancellationToken) ?? new List<T>();
				rows.AddRange(chunk.Where(r => property.GetValue(r) is DateTime value && value >= fromInclusive && value < untilExclusive));
				if (chunk.Count < 5000) break;
			}
			return rows.Skip(Math.Max(0, skip)).Take(Math.Max(0, take)).ToList();
		}

		/// <summary>
		/// <see cref="ListAsync{T}(int, object, int, int, bool)"/>'s order and paging over the rows whose span touches [<paramref name="from"/>,
		/// <paramref name="until"/>): <paramref name="startColumn"/> before <paramref name="until"/> and <paramref name="endColumn"/> on or after
		/// <paramref name="from"/> (two DateTime columns of the row type, checked against it). The range runs in the database, so a report over a
		/// short range never reads the department's whole history (a pay period's timecards: PeriodStart and PeriodEnd). The default body keeps
		/// test doubles compiling: it filters the department's rows in memory.
		/// </summary>
		async Task<List<T>> ListOverlappingAsync<T>(int departmentId, string startColumn, string endColumn, DateTime from, DateTime until, int skip = 0, int take = 500,
			bool newestFirst = false, CancellationToken cancellationToken = default) where T : WorkforceRow
		{
			var start = typeof(T).GetProperty(startColumn ?? string.Empty);
			var end = typeof(T).GetProperty(endColumn ?? string.Empty);
			if (start?.PropertyType != typeof(DateTime) || end?.PropertyType != typeof(DateTime)) throw new ArgumentException("Unknown workforce date column.");
			const int page = 5000;
			var rows = new List<T>();
			for (var offset = 0; ; offset += page)
			{
				var batch = await ListAsync<T>(departmentId, null, offset, page, newestFirst, cancellationToken) ?? new List<T>();
				rows.AddRange(batch.Where(r => (DateTime)start.GetValue(r) < until && (DateTime)end.GetValue(r) >= from));
				if (batch.Count < page) break;
			}
			return rows.Skip(skip).Take(take).ToList();
		}

		/// <summary>Effective punches in [fromUtc, untilUtc), accounting for replacements anywhere in history.
		/// Request a single row for the nearest boundary punch or the current clock state.</summary>
		Task<List<WorkforceTimePunch>> EffectivePunchesAsync(int departmentId, string userId, DateTime? fromUtc, DateTime? untilUtc, bool single = false, bool newestFirst = false) =>
			throw new NotSupportedException("This store does not support time punches.");

		Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow;
		Task InsertAsync<T>(T row) where T : WorkforceRow;
		/// <summary>Writes every column. With <paramref name="expectedRevision"/>, only when the stored Revision still equals it; the caller sets
		/// the new Revision on the row. False when no row was written.</summary>
		Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow;

		/// <summary>
		/// <see cref="UpdateAsync{T}(T, int?)"/> that leaves <paramref name="keepColumns"/> as stored: a metadata-only edit of a row whose sealed
		/// columns an ADP sweep may rewrite without touching Revision (a full-row write would put back what the edit read). Revision cannot be kept.
		/// The default body keeps test doubles compiling: it copies those columns from the stored row onto <paramref name="row"/>, then writes it.
		/// </summary>
		async Task<bool> UpdateKeepingColumnsAsync<T>(T row, int? expectedRevision, IReadOnlyCollection<string> keepColumns) where T : WorkforceRow
		{
			if (row == null) throw new ArgumentException("A workforce row needs an id and a department.");
			if (keepColumns != null && keepColumns.Count > 0)
			{
				var stored = await GetAsync<T>(row.DepartmentId, row.Id);
				if (stored == null) return false;
				foreach (var name in keepColumns)
				{
					var property = typeof(T).GetProperty(name);
					if (property == null || !property.CanWrite || name == "Revision") throw new ArgumentException("Unknown workforce column " + name + ".");
					property.SetValue(row, property.GetValue(stored));
				}
			}
			return await UpdateAsync(row, expectedRevision);
		}

		Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow;
		/// <summary>Serializes a department's Workforce Pro writes inside the caller's transaction.</summary>
		Task LockDepartmentAsync(int departmentId);

		/// <summary><see cref="LockDepartmentAsync(int)"/> whose wait for the lock stops when <paramref name="cancellationToken"/> is cancelled (the
		/// caller's transaction is then discarded). The default body keeps test doubles compiling.</summary>
		Task LockDepartmentAsync(int departmentId, CancellationToken cancellationToken) => LockDepartmentAsync(departmentId);

		/// <summary>
		/// Tasks for list pages, soonest due first (no due date last), then newest created: open work (Open, InProgress, Blocked) and Done when
		/// <paramref name="states"/> is null. <paramref name="audiences"/> limits to (AudienceKind, AudienceId) pairs; <paramref name="claimedBy"/>
		/// / <paramref name="createdBy"/> limit by member; <paramref name="unclaimedOnly"/> keeps shared tasks nobody took.
		/// </summary>
		Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states,
			IReadOnlyCollection<(int Kind, string Id)> audiences, string claimedBy, string createdBy, bool unclaimedOnly, string categoryId,
			DateTime? dueBefore, int skip, int take);

		/// <summary>
		/// The list above with every <see cref="DepartmentTaskRowQuery"/> filter applied in the database before the count and the page, so the total
		/// and every page describe the whole matching set. The default body keeps test doubles compiling: it serves the positional filters only.
		/// </summary>
		Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, DepartmentTaskRowQuery query, int skip, int take, CancellationToken cancellationToken = default)
		{
			query ??= new DepartmentTaskRowQuery();
			if (query.HasExtendedFilters) throw new NotSupportedException("This task store does not implement the extended task filters.");
			return QueryTasksAsync(departmentId, query.States, query.Audiences, query.ClaimedBy, query.CreatedBy, query.UnclaimedOnly, query.CategoryId, query.DueBefore, skip, take);
		}

		/// <summary>The query's tasks counted per owner (the claimer, else the Person audience; null for an unclaimed shared task): one row per
		/// owner, never a page of tasks, so a tile counts the whole set.</summary>
		Task<List<DepartmentTaskOwnerCount>> TaskOwnerCountsAsync(int departmentId, DepartmentTaskRowQuery query, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException("This task store does not count owners.");

		/// <summary>The distinct categories of the department's tasks opened from <paramref name="sourceKinds"/>.</summary>
		Task<List<string>> TaskCategoryIdsAsync(int departmentId, IReadOnlyCollection<int> sourceKinds, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException("This task store does not list task categories.");

		/// <summary>Open tasks with a due date on or before <paramref name="horizon"/> (the sweep's work list for one department).</summary>
		Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000);

		/// <summary>One page of <see cref="DueTasksAsync"/> in its (DueOn, Id) order, after the key of the previous page's last task (both null for
		/// the first page), so a sweep reaches every open due task however many there are. The default body keeps test doubles compiling.</summary>
		async Task<List<DepartmentTask>> DueTasksPageAsync(int departmentId, DateTime horizon, DateTime? afterDueOn, string afterId, int take, CancellationToken cancellationToken = default)
		{
			var rows = await DueTasksAsync(departmentId, horizon, 5000) ?? new List<DepartmentTask>();
			return rows.Where(t => t?.DueOn != null && (!afterDueOn.HasValue || afterId == null || t.DueOn.Value > afterDueOn.Value
					|| t.DueOn.Value == afterDueOn.Value && string.CompareOrdinal(t.Id, afterId) > 0))
				.OrderBy(t => t.DueOn.Value).ThenBy(t => t.Id, StringComparer.Ordinal).Take(take).ToList();
		}

		/// <summary>Departments with an open task due on or before <paramref name="horizon"/>, after <paramref name="afterDepartmentId"/>.</summary>
		Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500);

		/// <summary>The next task number in the department's numbering year (call under the department lock).</summary>
		Task<int> NextTaskNumberAsync(int departmentId, int year);

		/// <summary>The newest <paramref name="take"/> event rows of one task, returned oldest first (a long timeline shows its latest entries).</summary>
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

		/// <summary>
		/// A shift's days whose local date is in [fromDay, untilDay), for shift-day anchors (D37): each day with its stored instants (StartsOnUtc,
		/// EndsOnUtc) and, on <see cref="ShiftDay.Shift"/>, the shift's times (StartTime, EndTime, Hours, StartMinuteOfDay, DurationMinutes), so
		/// <see cref="Roster.ShiftTimes.UtcWindowIn"/> reads the window (SM1).
		/// </summary>
		Task<List<ShiftDay>> ShiftDaysAsync(int departmentId, int shiftId, DateTime fromDay, DateTime untilDay) => Task.FromResult(new List<ShiftDay>());

		Task<bool> ShiftExistsAsync(int departmentId, int shiftId) => Task.FromResult(false);

		/// <summary>The report's tasks within <paramref name="audiences"/> (null: the whole department), the scope applied before the
		/// <paramref name="take"/> limit. The default body keeps test doubles compiling (it filters the unscoped read).</summary>
		async Task<List<DepartmentTask>> TasksForReportAsync(int departmentId, DateTime fromUtc, DateTime untilUtc, IReadOnlyCollection<(int Kind, string Id)> audiences, int take,
			CancellationToken cancellationToken = default)
		{
			var rows = await TasksForReportAsync(departmentId, fromUtc, untilUtc, audiences == null ? take : int.MaxValue) ?? new List<DepartmentTask>();
			return audiences == null ? rows
				: rows.Where(t => t != null && audiences.Any(a => a.Kind == t.AudienceKind && string.Equals(a.Id, t.AudienceId, StringComparison.OrdinalIgnoreCase))).Take(take).ToList();
		}

		/// <summary>The report's tasks: created, due or completed in [from, until), without Content, at most <paramref name="take"/>.</summary>
		Task<List<DepartmentTask>> TasksForReportAsync(int departmentId, DateTime fromUtc, DateTime untilUtc, int take) => Task.FromResult(new List<DepartmentTask>());
	}
}
