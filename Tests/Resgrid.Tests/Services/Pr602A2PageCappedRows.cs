using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #602 (fork A2): an IWorkforceRowRepository over <see cref="ShiftLogRows"/> with WorkforceRowRepository's limits. A page over 5,000 rows
	/// is refused before any read, as the store refuses it, and a filter array over 2,000 items is refused (SQL Server's 2,100-parameter limit
	/// on the IN list the generic filter expands). Every page read is recorded, and <see cref="FailPage"/> lets a test fail one.
	/// </summary>
	public sealed class Pr602A2PageCappedRows : IWorkforceRowRepository
	{
		public const int MaxPage = 5000;
		public const int MaxInList = 2000;

		public readonly ShiftLogRows Inner;
		public readonly List<(Type Type, int Skip, int Take)> Pages = new List<(Type Type, int Skip, int Take)>();
		public readonly List<(Type Type, int Count)> GetManyCalls = new List<(Type Type, int Count)>();

		/// <summary>(row type, skip) to the exception that page throws; null reads normally.</summary>
		public Func<Type, int, Exception> FailPage;

		public Pr602A2PageCappedRows(ShiftLogRows inner = null)
		{
			Inner = inner ?? new ShiftLogRows();
		}

		public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow => Inner.GetAsync<T>(departmentId, id);

		public Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow
		{
			GetManyCalls.Add((typeof(T), ids?.Count ?? 0));
			return Inner.GetManyAsync<T>(departmentId, ids);
		}

		public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow
		{
			if (skip < 0 || take <= 0 || take > MaxPage) throw new ArgumentException("Invalid workforce page.");
			if (filter != null)
				foreach (var property in filter.GetType().GetProperties())
					if (property.GetValue(filter) is IEnumerable sequence && !(sequence is string) && sequence.Cast<object>().Count() > MaxInList)
						throw new InvalidOperationException("The incoming request has too many parameters.");
			Pages.Add((typeof(T), skip, take));
			var failure = FailPage?.Invoke(typeof(T), skip);
			if (failure != null) throw failure;
			return Inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
		}

		public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow => Inner.CountAsync<T>(departmentId, filter);
		public Task InsertAsync<T>(T row) where T : WorkforceRow => Inner.InsertAsync(row);
		public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow => Inner.UpdateAsync(row, expectedRevision);
		public Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow => Inner.DeleteAsync<T>(departmentId, id);
		public Task LockDepartmentAsync(int departmentId) => Inner.LockDepartmentAsync(departmentId);

		public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states, IReadOnlyCollection<(int Kind, string Id)> audiences,
			string claimedBy, string createdBy, bool unclaimedOnly, string categoryId, DateTime? dueBefore, int skip, int take) =>
			Inner.QueryTasksAsync(departmentId, states, audiences, claimedBy, createdBy, unclaimedOnly, categoryId, dueBefore, skip, take);

		public Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000) => Inner.DueTasksAsync(departmentId, horizon, take);
		public Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Inner.DepartmentsWithDueTasksAsync(horizon, afterDepartmentId, take);
		public Task<int> NextTaskNumberAsync(int departmentId, int year) => Inner.NextTaskNumberAsync(departmentId, year);
		public Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000) => Inner.EventsForTaskAsync(departmentId, taskId, take);
		public Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds) => Inner.SentStepsAsync(departmentId, taskIds);
	}
}
