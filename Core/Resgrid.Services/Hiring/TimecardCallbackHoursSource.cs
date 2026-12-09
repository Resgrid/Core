using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>Callback and holdover hours worked from Workforce Pro timecard lines (hours lists that count worked time).</summary>
	public class TimecardCallbackHoursSource : ICallbackHoursSource
	{
		/// <summary>Lines one page reads (the row store's largest page).</summary>
		public const int Page = 5000;

		private readonly IWorkforceRowRepository _rows;

		public TimecardCallbackHoursSource(IWorkforceRowRepository rows)
		{
			_rows = rows;
		}

		public async Task<Dictionary<string, decimal>> GetWorkedHoursAsync(int departmentId, DateTime fromLocal, DateTime toLocal,
			CancellationToken cancellationToken = default)
		{
			var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
			if (toLocal.Date <= fromLocal.Date)
				return result;
			// The period is filtered in the database before paging, and every page of it is read: the department's older lines never crowd the
			// period's lines out of a capped read, and the totals the ranking and equalization use are complete.
			var filter = new
			{
				Source = new[] { (int)TimeEntrySources.Callback, (int)TimeEntrySources.Holdover },
				IsExcluded = false,
				WorkDate = new WorkforceRowRange(fromLocal.Date, toLocal.Date)
			};
			for (var skip = 0; ; skip += Page)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var page = await _rows.ListAsync<WorkforceTimeEntry>(departmentId, filter, skip, Page, false, cancellationToken) ?? new List<WorkforceTimeEntry>();
				foreach (var line in page)
				{
					if (line == null || string.IsNullOrWhiteSpace(line.UserId) || line.WorkDate.Date < fromLocal.Date || line.WorkDate.Date >= toLocal.Date)
						continue;
					result[line.UserId] = (result.TryGetValue(line.UserId, out var h) ? h : 0m) + line.Hours;
				}
				if (page.Count < Page)
					break;
			}
			return result;
		}
	}
}
