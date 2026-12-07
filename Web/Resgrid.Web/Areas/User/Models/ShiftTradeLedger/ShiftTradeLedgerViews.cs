using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Resgrid.Web.Areas.User.Models.ShiftTradeLedger
{
	/// <summary>The trade ledger pages' heading data: which tabs show and the banners left by the last post.</summary>
	public sealed class TradeLedgerShellView
	{
		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Manage Trade Ledger (146) or a department admin: the Department tab.</summary>
		public bool CanManage { get; set; }

		public string Message { get; set; }

		public string Error { get; set; }
	}

	/// <summary>One member's balance with another member, from the member's side.</summary>
	public sealed class TradeLedgerBalanceRow
	{
		public string OtherUserId { get; set; }
		public string OtherName { get; set; }
		public decimal Owes { get; set; }
		public decimal IsOwed { get; set; }
		public decimal Net { get; set; }
		public decimal OverdueHours { get; set; }
		public decimal TradedHours { get; set; }
	}

	/// <summary>One debt (a Worked or Adjusted row) and where it stands.</summary>
	public sealed class TradeLedgerDebtRow
	{
		public int EntryId { get; set; }
		public int? TradeId { get; set; }
		public string KindText { get; set; }
		public string OwedByUserId { get; set; }
		public string OwedByName { get; set; }
		public string OwedToUserId { get; set; }
		public string OwedToName { get; set; }
		public string WorkDate { get; set; }
		public decimal Hours { get; set; }
		public decimal RepaidHours { get; set; }
		public decimal ForgivenHours { get; set; }
		public decimal RemainingHours { get; set; }
		public string StateText { get; set; }
		public string StateCss { get; set; }
		public string DueOn { get; set; }
		public int DaysOverdue { get; set; }
		public bool CanForgive { get; set; }
	}

	/// <summary>The debt table partial's model: its rows and where its forms return to (empty: My ledger, "department", or a member id).</summary>
	public sealed class TradeLedgerDebtTable
	{
		public string TableId { get; set; }
		public List<TradeLedgerDebtRow> Rows { get; set; } = new List<TradeLedgerDebtRow>();
		public string ReturnTo { get; set; }
	}

	/// <summary>One ledger row in a history list.</summary>
	public sealed class TradeLedgerHistoryRow
	{
		public int EntryId { get; set; }
		public string When { get; set; }
		public string KindText { get; set; }
		public string Detail { get; set; }
		public int? TradeId { get; set; }
		public string OwedByName { get; set; }
		public string OwedToName { get; set; }
		public string WorkDate { get; set; }
		public decimal Hours { get; set; }
		public bool CanReverse { get; set; }
	}

	/// <summary>A member's ledger: My ledger, or a member's ledger opened by a ledger manager.</summary>
	public sealed class TradeLedgerMemberView
	{
		public string UserId { get; set; }
		public string MemberName { get; set; }
		public bool IsSelf { get; set; }
		public decimal HoursOwed { get; set; }
		public decimal HoursOwedToMember { get; set; }
		public decimal OverdueHours { get; set; }
		public List<TradeLedgerBalanceRow> Balances { get; set; } = new List<TradeLedgerBalanceRow>();
		public List<TradeLedgerDebtRow> Debts { get; set; } = new List<TradeLedgerDebtRow>();
		public List<TradeLedgerHistoryRow> History { get; set; } = new List<TradeLedgerHistoryRow>();

		/// <summary>The department's trade rules as sentences (empty when the department set none).</summary>
		public List<string> Rules { get; set; } = new List<string>();
	}

	/// <summary>Per-member totals on the department ledger.</summary>
	public sealed class TradeLedgerMemberTotalRow
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public decimal Owes { get; set; }
		public decimal IsOwed { get; set; }
		public decimal OverdueHours { get; set; }
		public int OpenDebts { get; set; }
	}

	/// <summary>The department ledger (ledger managers): member totals, open debts and the adjustment form.</summary>
	public sealed class TradeLedgerDepartmentView
	{
		public List<TradeLedgerMemberTotalRow> Members { get; set; } = new List<TradeLedgerMemberTotalRow>();
		public List<TradeLedgerDebtRow> OpenDebts { get; set; } = new List<TradeLedgerDebtRow>();
		public List<SelectListItem> People { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Reasons { get; set; } = new List<SelectListItem>();
		public List<string> Rules { get; set; } = new List<string>();
		public string Today { get; set; }
	}

	/// <summary>The department's trade rules form (department admins).</summary>
	public sealed class TradeLedgerRulesView
	{
		public int ApprovalMode { get; set; }
		public string ApprovalAboveHoursOwed { get; set; }
		public string MaxOpenRequests { get; set; }
		public string MaxHoursOwed { get; set; }
		public string LeadTimeHours { get; set; }
		public string RepaymentDays { get; set; }
		public bool NotifyOverdue { get; set; } = true;
		public List<SelectListItem> ApprovalModes { get; set; } = new List<SelectListItem>();
		public List<string> Errors { get; set; } = new List<string>();
	}
}
