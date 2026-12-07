using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM4 trade ledger in a member's GDPR export ("shift_trade_ledger.json"): the ledger rows naming the member (hours they owe and
	/// are owed from trades, forgiveness, adjustments with their reason code, overdue notices) and their current balance with each other
	/// member. Read through <see cref="IShiftTradeLedgerService.GetMemberLedgerAsync"/> as the member, so the export shows what the member's
	/// own ledger page shows. The other member of a row is an id, as on the page; nothing on the ledger is free text. Empty when the ledger
	/// is off for the department.
	/// </summary>
	public class ShiftTradeLedgerGdprExportSection : IGdprExportSection
	{
		private readonly IShiftTradeLedgerService _ledger;

		public ShiftTradeLedgerGdprExportSection(IShiftTradeLedgerService ledger)
		{
			_ledger = ledger;
		}

		public string EntryName => "shift_trade_ledger.json";

		public async Task<object> BuildAsync(string userId, int departmentId)
		{
			var ledger = await _ledger.GetMemberLedgerAsync(departmentId, userId, userId);
			if (ledger == null)
				return new List<object>();

			return new
			{
				ledger.HoursOwed,
				ledger.HoursOwedToMember,
				ledger.OverdueHours,
				Balances = ledger.Balances.Select(b => new { b.OtherUserId, b.Owes, b.IsOwed, b.OverdueHours, b.TradedHours }).ToList(),
				Rows = ledger.History.Where(r => r.DepartmentId == departmentId).Select(r => new
				{
					r.ShiftTradeLedgerEntryId,
					Kind = ((ShiftTradeLedgerEntryKinds)r.Kind).ToString(),
					r.ShiftSignupTradeId,
					Side = ((ShiftTradeLedgerLegs)r.Leg).ToString(),
					r.OwedByUserId,
					r.OwedToUserId,
					r.WorkDate,
					r.StartsOnUtc,
					r.EndsOnUtc,
					r.Hours,
					r.DueOn,
					Reason = r.ReasonCode.HasValue ? ((ShiftTradeAdjustmentReasons)r.ReasonCode.Value).ToString() : null,
					r.OccurredOn
				}).ToList()
			};
		}
	}
}
