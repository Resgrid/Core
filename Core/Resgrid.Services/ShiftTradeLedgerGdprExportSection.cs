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
	/// member. Read through <see cref="IShiftTradeLedgerService.GetMemberLedgerForExportAsync"/>: the rows of this department naming the member,
	/// whether or not the ledger is on now and whether or not they are still an active member (the archive is a legal duty and never gated,
	/// as the other sections). The other member of a row is an id, as on the ledger page; nothing on the ledger is free text. Empty when no
	/// row names the member.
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
			var ledger = await _ledger.GetMemberLedgerForExportAsync(departmentId, userId);
			if (ledger == null || ledger.History == null || !ledger.History.Any())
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
