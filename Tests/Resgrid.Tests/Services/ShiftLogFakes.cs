using System;
using Resgrid.Model.WorkforcePay;
using System.Collections;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;

namespace Resgrid.Tests.Services
{
	/// <summary>A unique-key violation as a database raises it (the service treats any DbException on the link insert as a lost race).</summary>
	public sealed class FakeUniqueViolation : DbException
	{
		public FakeUniqueViolation() : base("duplicate key (DepartmentId, AnchorId, WindowStartUtc)") { }
	}

	/// <summary>
	/// In-memory IWorkforceRowRepository with the contract's semantics (filters AND, arrays IN, append-only, conditional revision) plus the
	/// M0430 unique index on ShiftLogLinks (DepartmentId, AnchorId, WindowStartUtc). <see cref="BeforeLinkInsert"/> runs before a link is
	/// stored, so a test can let a second sweep pass its existence check first (a real race).
	/// </summary>
	public sealed class ShiftLogRows : IWorkforceRowRepository
	{
		public readonly List<WorkforceRow> All = new List<WorkforceRow>();
		public Func<ShiftLogLink, Task> BeforeLinkInsert;
		public Task<List<WorkforceTimePunch>> EffectivePunchesAsync(int departmentId, string userId, DateTime? fromUtc, DateTime? untilUtc, bool single = false, bool newestFirst = false)
		{
			var rows = All.OfType<WorkforceTimePunch>().Where(p => p.DepartmentId == departmentId).ToList();
			var replaced = rows.Select(p => p.ReplacesPunchId).ToHashSet(StringComparer.OrdinalIgnoreCase);
			var ordered = rows.Where(p => string.Equals(userId, p.UserId, StringComparison.OrdinalIgnoreCase) && !p.IsVoid && !replaced.Contains(p.Id)
				&& (!fromUtc.HasValue || p.PunchedOn >= fromUtc) && (!untilUtc.HasValue || p.PunchedOn < untilUtc))
				.OrderBy(p => p.PunchedOn).ThenBy(p => p.CreatedOn).ThenBy(p => p.Id).AsEnumerable();
			if (newestFirst) ordered = ordered.Reverse();
			return Task.FromResult((single ? ordered.Take(1) : ordered).Select(Copy).ToList());
		}

		public int Locks;

		private static T Copy<T>(T row) where T : WorkforceRow => (T)JsonConvert.DeserializeObject(JsonConvert.SerializeObject(row), row.GetType());

		private static bool Matches(WorkforceRow row, object filter)
		{
			if (filter == null) return true;
			foreach (var property in filter.GetType().GetProperties())
			{
				var column = row.GetType().GetProperty(property.Name) ?? throw new ArgumentException("Unknown column " + property.Name);
				var expected = property.GetValue(filter); var actual = column.GetValue(row);
				if (expected == null) { if (actual != null) return false; continue; }
				if (expected is IEnumerable sequence && !(expected is string)) { if (!sequence.Cast<object>().Any(i => Equals(i, actual))) return false; continue; }
				if (expected is string text && actual is string value) { if (!string.Equals(text, value, StringComparison.OrdinalIgnoreCase)) return false; continue; }
				if (!Equals(expected, actual)) return false;
			}
			return true;
		}

		public IEnumerable<T> Of<T>() where T : WorkforceRow => All.OfType<T>();
		public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow => Task.FromResult(Of<T>().Where(r => r.DepartmentId == departmentId && r.Id == id).Select(Copy).FirstOrDefault());
		public Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow => Task.FromResult(Of<T>().Where(r => r.DepartmentId == departmentId && ids.Contains(r.Id)).Select(Copy).ToList());
		public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow
		{
			var rows = Of<T>().Where(r => r.DepartmentId == departmentId && Matches(r, filter));
			rows = newestFirst ? rows.OrderByDescending(r => r.CreatedOn) : rows.OrderBy(r => r.CreatedOn);
			return Task.FromResult(rows.Skip(skip).Take(take).Select(Copy).ToList());
		}
		public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow => Task.FromResult(Of<T>().Count(r => r.DepartmentId == departmentId && Matches(r, filter)));
		public async Task InsertAsync<T>(T row) where T : WorkforceRow
		{
			if (row is ShiftLogLink link)
			{
				if (BeforeLinkInsert != null) await BeforeLinkInsert(link);
				if (Of<ShiftLogLink>().Any(l => l.DepartmentId == link.DepartmentId && string.Equals(l.AnchorId, link.AnchorId, StringComparison.OrdinalIgnoreCase) && l.WindowStartUtc == link.WindowStartUtc))
					throw new FakeUniqueViolation();
			}
			if (All.Any(r => r.GetType() == row.GetType() && r.Id == row.Id)) throw new FakeUniqueViolation();
			All.Add(Copy(row));
		}
		public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow
		{
			if (WorkforceTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException("append-only");
			var index = All.FindIndex(r => r.GetType() == typeof(T) && r.Id == row.Id && r.DepartmentId == row.DepartmentId);
			if (index < 0) return Task.FromResult(false);
			if (expectedRevision.HasValue && (int)typeof(T).GetProperty("Revision").GetValue(All[index]) != expectedRevision.Value) return Task.FromResult(false);
			All[index] = Copy(row); return Task.FromResult(true);
		}
		public Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow => Task.FromResult(All.RemoveAll(r => r is T && r.DepartmentId == departmentId && r.Id == id));
		/// <summary>Runs when a transaction takes the department lock (before its reads), so a test can land another member's write at that point.</summary>
		public Func<Task> OnLock;
		public async Task LockDepartmentAsync(int departmentId) { Interlocked.Increment(ref Locks); if (OnLock != null) await OnLock(); }

		public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states, IReadOnlyCollection<(int Kind, string Id)> audiences,
			string claimedBy, string createdBy, bool unclaimedOnly, string categoryId, DateTime? dueBefore, int skip, int take)
		{
			var wanted = states ?? new[] { 1, 2, 3, 4 };
			var rows = Of<DepartmentTask>().Where(t => t.DepartmentId == departmentId && wanted.Contains(t.State)
				&& (audiences == null || audiences.Any(a => a.Kind == t.AudienceKind && string.Equals(a.Id, t.AudienceId, StringComparison.OrdinalIgnoreCase)))
				&& (claimedBy == null || string.Equals(t.ClaimedByUserId, claimedBy, StringComparison.OrdinalIgnoreCase)) && (createdBy == null || t.CreatedBy == createdBy)
				&& (categoryId == null || t.CategoryId == categoryId) && (dueBefore == null || t.DueOn != null && t.DueOn <= dueBefore)).ToList();
			return Task.FromResult((rows.Skip(skip).Take(take).Select(Copy).ToList(), rows.Count));
		}
		public Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000) => Task.FromResult(new List<DepartmentTask>());
		public Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Task.FromResult(new List<int>());
		public Task<int> NextTaskNumberAsync(int departmentId, int year) => Task.FromResult(1);
		public Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000) => Task.FromResult(new List<DepartmentTaskEvent>());
		public Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds) => Task.FromResult(new List<(string, int, int)>());

		/// <summary>The extended task query the digest reads (positional filters plus the completion window), with the store's true total.</summary>
		public async Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, DepartmentTaskRowQuery query, int skip, int take, CancellationToken cancellationToken = default)
		{
			query ??= new DepartmentTaskRowQuery();
			var (all, _) = await QueryTasksAsync(departmentId, query.States, query.Audiences, query.ClaimedBy, query.CreatedBy, query.UnclaimedOnly, query.CategoryId, query.DueBefore, 0, int.MaxValue);
			var rows = all.Where(t => (query.CompletedFrom == null || t.CompletedOn != null && t.CompletedOn >= query.CompletedFrom)
				&& (query.CompletedBefore == null || t.CompletedOn != null && t.CompletedOn < query.CompletedBefore)).ToList();
			return (rows.Skip(skip).Take(take).ToList(), rows.Count);
		}
	}

	/// <summary>In-memory IShiftLogRepository over <see cref="ShiftLogRows"/> with ShiftLogRepository's semantics (the review queue's window,
	/// group scope, case-insensitive separation of duties, oldest finalized first, true count).</summary>
	public sealed class ShiftLogStore : IShiftLogRepository
	{
		private readonly ShiftLogRows _rows;
		public ShiftLogStore(ShiftLogRows rows) { _rows = rows; }

		public Task<List<int>> DepartmentsWithActiveAnchorsAsync(int afterDepartmentId, int take = 500) =>
			Task.FromResult(_rows.Of<ShiftLogAnchor>().Where(a => a.IsActive && a.DepartmentId > afterDepartmentId).Select(a => a.DepartmentId).Distinct().OrderBy(d => d).Take(take).ToList());

		public async Task<(List<ShiftLogLink> Items, int Total)> AwaitingReviewAsync(int departmentId, DateTime finalizedSinceUtc, IReadOnlyCollection<int> groupIds, string excludeUserId, int take)
		{
			bool Same(string a) => !string.IsNullOrWhiteSpace(excludeUserId) && string.Equals(a, excludeUserId, StringComparison.OrdinalIgnoreCase);
			var all = await _rows.ListAsync<ShiftLogLink>(departmentId, null, 0, 5000);
			var matching = all.Where(l => l.FinalizedOn != null && l.FinalizedOn >= finalizedSinceUtc && l.ReviewedOn == null && (groupIds == null || groupIds.Contains(l.GroupId))
				&& !Same(l.HandoverSignedByUserId) && !Same(l.FinalizedByUserId)).OrderBy(l => l.FinalizedOn).ThenBy(l => l.Id, StringComparer.Ordinal).ToList();
			return (matching.Take(take).ToList(), matching.Count);
		}

		/// <summary>Work orders the digest's closed-in-window read sees (ShiftLogRepository's semantics: live, Closed, ClosedOn in the window, the
		/// group or one of its units, earliest closed first, whether more match than the page).</summary>
		public readonly List<Resgrid.Model.WorkOrders.WorkOrder> WorkOrders = new List<Resgrid.Model.WorkOrders.WorkOrder>();

		/// <summary>The tokens the closed-in-window read was given (the digest passes its own).</summary>
		public readonly List<CancellationToken> ClosedWorkOrderTokens = new List<CancellationToken>();

		public Task<(List<Resgrid.Model.WorkOrders.WorkOrder> Items, bool Truncated)> ClosedWorkOrdersAsync(int departmentId, int groupId, IReadOnlyCollection<int> unitIds, DateTime fromUtc,
			DateTime untilUtc, int take, CancellationToken cancellationToken = default)
		{
			ClosedWorkOrderTokens.Add(cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
			var units = new HashSet<int>(unitIds ?? Array.Empty<int>());
			var matching = WorkOrders.Where(o => o.DepartmentId == departmentId && !o.IsDeleted && o.Status == (int)Resgrid.Model.WorkOrders.WorkOrderStatus.Closed
				&& o.ClosedOn.HasValue && o.ClosedOn >= fromUtc && o.ClosedOn < untilUtc && (o.TargetGroupId == groupId || o.TargetUnitId.HasValue && units.Contains(o.TargetUnitId.Value)))
				.OrderBy(o => o.ClosedOn).ThenBy(o => o.Id, StringComparer.Ordinal).Take(take + 1).ToList();
			return Task.FromResult((matching.Take(take).ToList(), matching.Count > take));
		}
	}
}
