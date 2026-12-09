using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM6 ranking lists in a member's GDPR export ("callback_lists.json"): the member's own settings on each list (tier,
	/// exemption with its reason code) and every charge ledger row naming them (offers, answers, skips and bypasses with their reason code,
	/// placements, moves and corrections). The member's own rows only, never another member's place; nothing on the ledger is free text. Not
	/// gated by the add-on or the flag (the archive is a legal duty). Empty when no row names the member. The ledger is read list by list in
	/// repository pages (a single member read stops at the repository's cap), newest first up to <see cref="MaxRows"/>; ChargesTruncated says
	/// when older rows remain beyond it.
	/// </summary>
	public class CallbackListsGdprExportSection : IGdprExportSection
	{
		/// <summary>Most ledger rows exported (newest first).</summary>
		public const int MaxRows = 20000;

		/// <summary>The repository's largest page of one list's rows (it clamps a bigger one).</summary>
		internal const int ListPage = 500;

		private readonly ICallbackListsRepository _lists;
		private readonly ICallbackListMembersRepository _members;
		private readonly ICallbackListChargesRepository _ledger;

		public CallbackListsGdprExportSection(ICallbackListsRepository lists, ICallbackListMembersRepository members, ICallbackListChargesRepository ledger)
		{
			_lists = lists;
			_members = members;
			_ledger = ledger;
		}

		public string EntryName => "callback_lists.json";

		public async Task<object> BuildAsync(string userId, int departmentId)
		{
			if (string.IsNullOrWhiteSpace(userId) || departmentId <= 0)
				return new List<object>();
			var settings = (await _members.GetForUserAsync(departmentId, userId) ?? new List<CallbackListMember>()).Where(m => m.DepartmentId == departmentId).ToList();
			var lists = await _lists.GetForDepartmentAsync(departmentId, true) ?? new List<CallbackList>();
			var (rows, truncated) = await ChargesAsync(departmentId, userId, lists, settings);
			if (settings.Count == 0 && rows.Count == 0)
				return new List<object>();
			var names = lists.Where(l => l != null).GroupBy(l => l.CallbackListId).ToDictionary(g => g.Key, g => g.First().Name);
			string Name(int id) => names.TryGetValue(id, out var name) ? name : null;

			return new
			{
				Lists = settings.Select(m => new
				{
					m.CallbackListId,
					ListName = Name(m.CallbackListId),
					m.Tier,
					m.IsExempt,
					ExemptReason = m.IsExempt ? ((CallbackExemptReasons)m.ExemptReasonCode).ToString() : null
				}).ToList(),
				Charges = rows.Select(r => new
				{
					r.CallbackListChargeId,
					r.CallbackListId,
					ListName = Name(r.CallbackListId),
					Kind = ((CallbackChargeKinds)r.Kind).ToString(),
					r.Moves,
					r.Hours,
					r.StaffingVacancyId,
					r.VacancyOfferId,
					r.CorrectsChargeId,
					r.ReasonCode,
					r.OccurredUtc
				}).ToList(),
				ChargesTruncated = truncated
			};
		}

		/// <summary>
		/// The member's ledger rows, newest first (the sequence is department-wide), at most <see cref="MaxRows"/>: every list the department has
		/// (archived ones too), each paged to its end or past the cap, plus any list the member's own newest rows or settings name. True when
		/// more rows remain than were exported.
		/// </summary>
		private async Task<(List<CallbackListCharge> Rows, bool Truncated)> ChargesAsync(int departmentId, string userId, IEnumerable<CallbackList> lists,
			IEnumerable<CallbackListMember> settings)
		{
			var all = new Dictionary<int, CallbackListCharge>();
			void Add(IEnumerable<CallbackListCharge> page)
			{
				foreach (var row in page ?? Enumerable.Empty<CallbackListCharge>())
					if (row != null && row.DepartmentId == departmentId)
						all[row.CallbackListChargeId] = row;
			}

			// The newest rows across every list in one read: also names a list the department list no longer carries.
			var newest = await _ledger.GetForUserAsync(departmentId, userId, MaxRows) ?? new List<CallbackListCharge>();
			Add(newest);
			var listIds = lists.Where(l => l != null).Select(l => l.CallbackListId)
				.Concat(settings.Select(m => m.CallbackListId))
				.Concat(newest.Where(r => r != null).Select(r => r.CallbackListId))
				.Distinct().ToList();
			foreach (var listId in listIds)
			{
				var read = 0;
				for (var skip = 0; read <= MaxRows; skip += ListPage)
				{
					var page = await _ledger.GetPageForListAsync(departmentId, listId, userId, skip, ListPage) ?? new List<CallbackListCharge>();
					Add(page);
					read += page.Count;
					if (page.Count < ListPage)
						break;
				}
			}
			var ordered = all.Values.OrderByDescending(r => r.Sequence).ThenByDescending(r => r.CallbackListChargeId).ToList();
			return ordered.Count > MaxRows ? (ordered.Take(MaxRows).ToList(), true) : (ordered, false);
		}
	}
}
