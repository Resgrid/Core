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
	/// gated by the add-on or the flag (the archive is a legal duty). Empty when no row names the member.
	/// </summary>
	public class CallbackListsGdprExportSection : IGdprExportSection
	{
		/// <summary>Most ledger rows exported (newest first).</summary>
		public const int MaxRows = 20000;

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
			var rows = (await _ledger.GetForUserAsync(departmentId, userId, MaxRows) ?? new List<CallbackListCharge>()).Where(r => r.DepartmentId == departmentId).ToList();
			if (settings.Count == 0 && rows.Count == 0)
				return new List<object>();
			var names = (await _lists.GetForDepartmentAsync(departmentId, true) ?? new List<CallbackList>()).ToDictionary(l => l.CallbackListId, l => l.Name);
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
				}).ToList()
			};
		}
	}
}
