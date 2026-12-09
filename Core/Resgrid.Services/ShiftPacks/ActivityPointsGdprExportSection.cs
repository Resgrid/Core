using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM9 activity points in a member's GDPR export ("activity_points.json"): the member's credit ledger rows (category, date, quantity,
	/// source, reversals) and their correction requests with their own reason and the decision. Read straight from the store: whether or not the
	/// pack is on now or the member is still active (the archive is a legal duty and never gated, as the other sections). Points are not stored
	/// (the report computes them from the program), so the export carries quantities. Empty when the member has neither.
	/// </summary>
	public sealed class ActivityPointsGdprExportSection : IGdprExportSection
	{
		private const int Page = 5000;

		private readonly IWorkforceRowRepository _rows;

		public ActivityPointsGdprExportSection(IWorkforceRowRepository rows)
		{
			_rows = rows;
		}

		public string EntryName => "activity_points.json";

		/// <summary>Every row of the member, page by page to the last (the archive is complete: no row cap).</summary>
		private async Task<List<T>> AllAsync<T>(int departmentId, string userId) where T : WorkforceRow
		{
			var rows = new List<T>();
			for (var skip = 0; ; skip += Page)
			{
				var page = await _rows.ListAsync<T>(departmentId, new { UserId = userId }, skip, Page) ?? new List<T>();
				rows.AddRange(page);
				if (page.Count < Page) break;
			}
			return rows;
		}

		public async Task<object> BuildAsync(string userId, int departmentId)
		{
			if (string.IsNullOrWhiteSpace(userId) || departmentId <= 0) return new List<object>();
			var entries = await AllAsync<ActivityCreditEntry>(departmentId, userId);
			var corrections = await AllAsync<ActivityCreditCorrection>(departmentId, userId);
			if (entries.Count == 0 && corrections.Count == 0) return new List<object>();

			return new
			{
				Credits = entries.OrderBy(e => e.OccurredOn).ThenBy(e => e.CreatedOn).Select(e => new
				{
					e.Id,
					e.CategoryKey,
					OccurredOn = e.OccurredOn.Date,
					e.Quantity,
					Source = ((ActivityCreditSourceKinds)e.SourceKind).ToString(),
					e.SourceRef,
					e.ReversesEntryId,
					e.Label,
					e.CreatedOn,
					e.CreatedBy
				}).ToList(),
				Corrections = corrections.OrderBy(c => c.CreatedOn).Select(c => new
				{
					c.Id,
					c.EntryId,
					c.CategoryKey,
					OccurredOn = c.OccurredOn.Date,
					c.Quantity,
					c.Reason,
					State = ((ActivityCorrectionStates)c.State).ToString(),
					c.DecidedByUserId,
					c.DecidedOn,
					c.ResultEntryId,
					c.CreatedOn
				}).ToList()
			};
		}
	}
}
