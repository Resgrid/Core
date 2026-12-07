using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened in the trade ledger (<see cref="ShiftTradeLedgerWorkflowEvent"/>). The trigger is 336 + the value (337).</summary>
	public enum ShiftTradeLedgerWorkflowChanges
	{
		Overdue = 1
	}

	/// <summary>
	/// Family "trade_ledger_event" (Shifts SM4, shifts plan §12.2 F7, trigger 337): hours owed for a trade passed the department's repayment
	/// window with hours still owed. Raised once per debt by the trade ledger sweep after its marker row is stored (a re-run raises nothing).
	/// Ids, hours, dates and counts only: never the trade note or a reason (D38).
	/// </summary>
	public class ShiftTradeLedgerWorkflowEvent
	{
		/// <summary>The first trigger value of the family; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 336;

		public int DepartmentId { get; set; }

		public ShiftTradeLedgerWorkflowChanges Change { get; set; }

		/// <summary>The trade the hours come from (0 for an adjustment).</summary>
		public int ShiftSignupTradeId { get; set; }

		/// <summary>The ledger row of the debt.</summary>
		public int LedgerEntryId { get; set; }

		/// <summary>The member who owes the hours.</summary>
		public string OwedByUserId { get; set; }

		/// <summary>The member the hours are owed to.</summary>
		public string OwedToUserId { get; set; }

		/// <summary>Hours still owed on the debt.</summary>
		public decimal HoursOwed { get; set; }

		public int DaysOverdue { get; set; }

		/// <summary>The department-local date the shift was worked on.</summary>
		public DateTime WorkDate { get; set; }

		/// <summary>The department-local date the hours were due back by.</summary>
		public DateTime DueOn { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>TradeLedgerOverdue (337).</summary>
		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
