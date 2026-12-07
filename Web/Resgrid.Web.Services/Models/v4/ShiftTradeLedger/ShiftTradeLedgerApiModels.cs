using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.ShiftTradeLedger
{
	// Shifts SM4 trade ledger (v4). Department-local dates are "yyyy-MM-dd" strings; moments are UTC. Hours are decimal hours. The ledger
	// is informational (FLSA 7(p)(3) does not require payback); nothing on it is free text, so no field carries a note or a trade reason.

	/// <summary>What the caller may do with the trade ledger (the apps show the Department ledger and rules screens from this).</summary>
	public class GetTradeLedgerAccessResult : StandardApiResponseV4Base
	{
		public TradeLedgerAccessResultData Data { get; set; }
	}

	public class TradeLedgerAccessResultData
	{
		/// <summary>The department's Shifts.TradeLedger flag is on (always true here: the API is 404 while it is off).</summary>
		public bool Enabled { get; set; }

		/// <summary>Manage Trade Ledger (146) or a department admin: every member's balances, adjustments, forgiving on a member's behalf.</summary>
		public bool CanManage { get; set; }

		/// <summary>The holder's permission is locked to their group (debts where either member is in the holder's group).</summary>
		public bool LockedToGroup { get; set; }

		/// <summary>Department admins edit the trade rules.</summary>
		public bool CanEditRules { get; set; }
	}

	/// <summary>One ledger row.</summary>
	public class TradeLedgerEntryResultData
	{
		public int EntryId { get; set; }

		/// <summary>ShiftTradeLedgerEntryKinds: 1 Worked, 2 Reversed, 3 Forgiven, 4 Adjusted, 5 OverdueNotified.</summary>
		public int Kind { get; set; }

		public string KindName { get; set; }

		/// <summary>The trade (Worked rows and the rows acting on them); null for adjustments.</summary>
		public int? ShiftSignupTradeId { get; set; }

		/// <summary>ShiftTradeLedgerLegs: 0 None, 1 Source (the taker worked the requester's day), 2 SwapBack.</summary>
		public int Leg { get; set; }

		public string LegName { get; set; }

		public string OwedByUserId { get; set; }

		public string OwedByName { get; set; }

		public string OwedToUserId { get; set; }

		public string OwedToName { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftSignupId { get; set; }

		public string WorkshiftDayId { get; set; }

		/// <summary>Department-local date of the shift worked (or the adjustment's date), yyyy-MM-dd.</summary>
		public string WorkDate { get; set; }

		public DateTime? StartsOnUtc { get; set; }

		public DateTime? EndsOnUtc { get; set; }

		public decimal Hours { get; set; }

		/// <summary>Reversed, Forgiven and OverdueNotified: the Worked or Adjusted row they act on.</summary>
		public int? RelatedEntryId { get; set; }

		/// <summary>Department-local due date, yyyy-MM-dd; null without a repayment window.</summary>
		public string DueOn { get; set; }

		/// <summary>Adjusted: ShiftTradeAdjustmentReasons (1 Correction, 2 Duplicate, 3 PaidOut, 4 Agreement, 5 CarriedOver, 6 Other).</summary>
		public int? ReasonCode { get; set; }

		public string ReasonName { get; set; }

		public DateTime OccurredOnUtc { get; set; }
	}

	/// <summary>A debt (a Worked or Adjusted row) and where it stands.</summary>
	public class TradeLedgerDebtResultData
	{
		public TradeLedgerEntryResultData Entry { get; set; }

		/// <summary>Hours the other member later worked in return (oldest debt first).</summary>
		public decimal RepaidHours { get; set; }

		public decimal ForgivenHours { get; set; }

		public decimal RemainingHours { get; set; }

		/// <summary>ShiftTradeDebtStates: 0 Owed, 1 Overdue, 2 PartlyRepaid, 3 Repaid, 4 Forgiven.</summary>
		public int State { get; set; }

		public string StateName { get; set; }

		public int DaysOverdue { get; set; }

		/// <summary>The caller may forgive what is still owed (the member owed, or a ledger manager with the pair in scope).</summary>
		public bool CanForgive { get; set; }
	}

	/// <summary>A member's balance with one other member, from the member's side.</summary>
	public class TradeLedgerBalanceResultData
	{
		public string OtherUserId { get; set; }

		public string OtherName { get; set; }

		/// <summary>Hours the member owes the other member.</summary>
		public decimal Owes { get; set; }

		/// <summary>Hours the other member owes the member.</summary>
		public decimal IsOwed { get; set; }

		/// <summary>IsOwed less Owes.</summary>
		public decimal Net { get; set; }

		public decimal OverdueHours { get; set; }

		/// <summary>Every hour worked between the two, paid back or not.</summary>
		public decimal TradedHours { get; set; }
	}

	/// <summary>The department's trade rules (null fields: no limit).</summary>
	public class TradeRulesData
	{
		/// <summary>ShiftTradeApprovalModes: 0 ShiftSetting (each shift's Require Approval decides), 1 Always.</summary>
		public int ApprovalMode { get; set; }

		public decimal? ApprovalAboveHoursOwed { get; set; }

		public int? MaxOpenRequests { get; set; }

		public decimal? MaxHoursOwed { get; set; }

		public int? LeadTimeHours { get; set; }

		public int? RepaymentDays { get; set; }

		public bool NotifyOverdue { get; set; } = true;
	}

	/// <summary>A member's ledger (GetMyTradeLedger, GetMemberTradeLedger).</summary>
	public class GetMemberTradeLedgerResult : StandardApiResponseV4Base
	{
		public MemberTradeLedgerResultData Data { get; set; }
	}

	public class MemberTradeLedgerResultData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public decimal HoursOwed { get; set; }

		public decimal HoursOwedToMember { get; set; }

		public decimal OverdueHours { get; set; }

		public TradeRulesData Rules { get; set; }

		public List<TradeLedgerBalanceResultData> Balances { get; set; } = new List<TradeLedgerBalanceResultData>();

		/// <summary>Debts both ways, newest first.</summary>
		public List<TradeLedgerDebtResultData> Debts { get; set; } = new List<TradeLedgerDebtResultData>();

		/// <summary>Every row naming the member, newest first (overdue notice markers left out).</summary>
		public List<TradeLedgerEntryResultData> History { get; set; } = new List<TradeLedgerEntryResultData>();
	}

	/// <summary>The department ledger (ledger managers).</summary>
	public class GetDepartmentTradeLedgerResult : StandardApiResponseV4Base
	{
		public DepartmentTradeLedgerResultData Data { get; set; }
	}

	public class DepartmentTradeLedgerResultData
	{
		public TradeRulesData Rules { get; set; }

		public List<TradeLedgerMemberTotalResultData> Members { get; set; } = new List<TradeLedgerMemberTotalResultData>();

		/// <summary>Debts with hours still owed.</summary>
		public List<TradeLedgerDebtResultData> OpenDebts { get; set; } = new List<TradeLedgerDebtResultData>();
	}

	public class TradeLedgerMemberTotalResultData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public decimal Owes { get; set; }

		public decimal IsOwed { get; set; }

		public decimal OverdueHours { get; set; }

		public int OpenDebts { get; set; }
	}

	/// <summary>The ledger rows of one trade.</summary>
	public class GetTradeLedgerEntriesResult : StandardApiResponseV4Base
	{
		public List<TradeLedgerEntryResultData> Data { get; set; } = new List<TradeLedgerEntryResultData>();
	}

	public class GetTradeRulesResult : StandardApiResponseV4Base
	{
		public TradeRulesData Data { get; set; }
	}

	/// <summary>Forgive hours still owed on one debt (all of them when Hours is null).</summary>
	public class ForgiveTradeHoursInput
	{
		public int EntryId { get; set; }

		public decimal? Hours { get; set; }
	}

	/// <summary>Record hours owed directly (ledger managers).</summary>
	public class AdjustTradeLedgerInput
	{
		public string OwedByUserId { get; set; }

		public string OwedToUserId { get; set; }

		public decimal Hours { get; set; }

		/// <summary>ShiftTradeAdjustmentReasons.</summary>
		public int Reason { get; set; }

		/// <summary>Department-local date, yyyy-MM-dd; empty is today.</summary>
		public string WorkDate { get; set; }
	}

	/// <summary>Reverse an adjustment recorded in error (ledger managers).</summary>
	public class ReverseTradeAdjustmentInput
	{
		public int EntryId { get; set; }
	}

	/// <summary>The outcome of a ledger write. Error is one of the documented codes when Success is false.</summary>
	public class TradeLedgerActionResult : StandardApiResponseV4Base
	{
		public TradeLedgerActionResultData Data { get; set; }
	}

	public class TradeLedgerActionResultData
	{
		public bool Success { get; set; }

		/// <summary>
		/// trade_ledger_disabled, not_found, not_allowed, hours_invalid, reason_invalid, members_invalid, nothing_owed, date_invalid, or a rules
		/// validation code (approval_mode_invalid, approval_hours_invalid, max_open_invalid, max_hours_invalid, lead_time_invalid,
		/// repayment_days_invalid).
		/// </summary>
		public string Error { get; set; }

		public List<string> Errors { get; set; } = new List<string>();

		/// <summary>The row written (forgive, adjust, reverse); null for rule saves and failures.</summary>
		public TradeLedgerEntryResultData Entry { get; set; }

		/// <summary>The saved rules (SaveTradeRules).</summary>
		public TradeRulesData Rules { get; set; }
	}
}
