using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Services
{
	/// <summary>
	/// Whole-set reads of the Workforce Pro store for the round engine: the store serves at most <see cref="RowPageSize"/> rows a read
	/// (WorkforceRowRepository refuses a larger page), and the engine needs every bidder, ledger row and seat holder of a round to advance turns,
	/// count places and re-award seats, so these reads walk every page.
	/// </summary>
	public sealed partial class ShiftBidService
	{
		/// <summary>The most rows one read of the Workforce Pro store returns (WorkforceRowRepository.MaxPage).</summary>
		internal const int RowPageSize = 5000;

		/// <summary>
		/// Every row of <typeparamref name="T"/> matching <paramref name="filter"/>, read page by page in the store's (CreatedOn, Id) order until a
		/// short page. A row seen on two pages (a boundary that moved under a concurrent insert) is kept once, and a full page that brings nothing
		/// new ends the walk.
		/// </summary>
		private async Task<List<T>> ListEveryPageAsync<T>(int departmentId, object filter) where T : WorkforceRow
		{
			var rows = new List<T>();
			var seen = new HashSet<string>(StringComparer.Ordinal);
			for (var skip = 0; ; skip += RowPageSize)
			{
				var page = await _rows.ListAsync<T>(departmentId, filter, skip, RowPageSize) ?? new List<T>();
				var added = 0;
				foreach (var row in page)
				{
					if (row == null || (row.Id != null && !seen.Add(row.Id))) continue;
					rows.Add(row);
					added++;
				}
				if (page.Count < RowPageSize || added == 0)
					return rows;
			}
		}
	}
}
