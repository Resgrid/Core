using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Shifts SM4 trade ledger (free tier; shifts plan §4.9, R06, VS37, §12.3 rule 4, §12.5). Every enum is stored as an int: append only,
	// never renumber. The ledger is informational: FLSA 7(p)(3) does not require trade time to be paid back, and departments may still ask
	// for it within a window. Nothing on these tables is free text (D38 keeps the trade note on ShiftSignupTrades only), so no column is
	// catalogued for Advanced Data Protection.

	/// <summary>What a trade ledger row records.</summary>
	public enum ShiftTradeLedgerEntryKinds
	{
		/// <summary>A completed trade put <see cref="ShiftTradeLedgerEntry.OwedToUserId"/> on <see cref="ShiftTradeLedgerEntry.OwedByUserId"/>'s
		/// shift: the scheduled member owes those hours back.</summary>
		Worked = 1,

		/// <summary>The trade behind a Worked row no longer stands (undone, its day removed): the Worked row stops counting.</summary>
		Reversed = 2,

		/// <summary>The member owed forgave what was still owed on one Worked or Adjusted row (or a ledger manager did, audited).</summary>
		Forgiven = 3,

		/// <summary>A ledger manager recorded hours owed directly (opening balances, corrections), with a reason code (audited).</summary>
		Adjusted = 4,

		/// <summary>The overdue notice for one row went out (the sweep's marker, so a re-run raises nothing). Zero hours.</summary>
		OverdueNotified = 5
	}

	/// <summary>Which side of a trade a Worked row is.</summary>
	public enum ShiftTradeLedgerLegs
	{
		None = 0,

		/// <summary>The taker worked the requester's day.</summary>
		Source = 1,

		/// <summary>Swap-back: the requester worked the taker's day in return.</summary>
		SwapBack = 2
	}

	/// <summary>Why a ledger manager recorded an adjustment (a code, never free text).</summary>
	public enum ShiftTradeAdjustmentReasons
	{
		Correction = 1,
		Duplicate = 2,
		PaidOut = 3,
		Agreement = 4,
		CarriedOver = 5,
		Other = 6
	}

	/// <summary>When a picked trade needs a supervisor's approval before it changes the roster.</summary>
	public enum ShiftTradeApprovalModes
	{
		/// <summary>The shift's own Require Approval setting decides (the behaviour before the ledger).</summary>
		ShiftSetting = 0,

		/// <summary>Every trade waits for an approver.</summary>
		Always = 1
	}

	/// <summary>Where one debt (a Worked or Adjusted row) stands, computed from the ledger.</summary>
	public enum ShiftTradeDebtStates
	{
		Owed = 0,
		Overdue = 1,
		PartlyRepaid = 2,
		Repaid = 3,
		Forgiven = 4
	}

	/// <summary>
	/// One trade ledger row. Append only: rows are never edited or deleted (except with the department); a correction is a new row
	/// (<see cref="ShiftTradeLedgerEntryKinds.Reversed"/>, <see cref="ShiftTradeLedgerEntryKinds.Forgiven"/>,
	/// <see cref="ShiftTradeLedgerEntryKinds.Adjusted"/>). <see cref="EntryKey"/> is unique per department, so a retried or concurrent write
	/// records once.
	/// </summary>
	[Table("ShiftTradeLedgerEntries")]
	public class ShiftTradeLedgerEntry : IEntity
	{
		public const int MaxEntryKeyLength = 100;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftTradeLedgerEntryId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>Idempotency key, unique per department ("w:{trade}:{leg}:{n}", "r:{entry}", "f:{entry}:{n}", "o:{entry}", "a:{guid}").</summary>
		public string EntryKey { get; set; }

		/// <summary><see cref="ShiftTradeLedgerEntryKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>The trade (Worked rows; Reversed, Forgiven and OverdueNotified rows of a trade's Worked row).</summary>
		public int? ShiftSignupTradeId { get; set; }

		/// <summary><see cref="ShiftTradeLedgerLegs"/>.</summary>
		public int Leg { get; set; }

		/// <summary>Who owes the hours: the member whose shift was worked (Worked), or the member an adjustment charges.</summary>
		public string OwedByUserId { get; set; }

		/// <summary>Who is owed: the member who worked the shift (Worked), or the member an adjustment credits.</summary>
		public string OwedToUserId { get; set; }

		public int? ShiftId { get; set; }

		/// <summary>The sign-up slot that was worked (shift trades).</summary>
		public int? ShiftSignupId { get; set; }

		/// <summary>Static shift (workshift) day trades.</summary>
		public string WorkshiftDayId { get; set; }

		/// <summary>Department-local date the shift was worked on (Worked), or the adjustment's date.</summary>
		public DateTime? WorkDate { get; set; }

		public DateTime? StartsOnUtc { get; set; }

		public DateTime? EndsOnUtc { get; set; }

		/// <summary>Hours owed (Worked, Adjusted) or forgiven (Forgiven); zero on Reversed and OverdueNotified rows.</summary>
		public decimal Hours { get; set; }

		/// <summary>Reversed, Forgiven and OverdueNotified: the Worked or Adjusted row they act on.</summary>
		public int? RelatedEntryId { get; set; }

		/// <summary>Department-local date the hours are due back by (the department's repayment window when recorded); null when no window applies.</summary>
		public DateTime? DueOn { get; set; }

		/// <summary>Adjusted: <see cref="ShiftTradeAdjustmentReasons"/>.</summary>
		public int? ReasonCode { get; set; }

		/// <summary>Who caused the row: the approver or picker of the trade, the forgiving member, the ledger manager; null for the sweep.</summary>
		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftTradeLedgerEntryId; }
			set { ShiftTradeLedgerEntryId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftTradeLedgerEntries";

		[NotMapped]
		public string IdName => "ShiftTradeLedgerEntryId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };

		/// <summary>A row that charges hours to <see cref="OwedByUserId"/> (Worked or Adjusted).</summary>
		public bool IsDebt() => Kind == (int)ShiftTradeLedgerEntryKinds.Worked || Kind == (int)ShiftTradeLedgerEntryKinds.Adjusted;
	}

	/// <summary>
	/// A department's trade rules (one row per department; none means the defaults: the shift's own approval setting, no limits, no
	/// repayment window). Free tier. Changes are audited (ShiftTradeRulesChanged).
	/// </summary>
	[Table("ShiftTradePolicies")]
	public class ShiftTradePolicy : IEntity
	{
		public const int MaxOpenRequestsLimit = 100;
		public const decimal MaxHoursLimit = 2000m;
		public const int MaxLeadTimeHours = 24 * 60;
		public const int MaxRepaymentDays = 3660;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftTradePolicyId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary><see cref="ShiftTradeApprovalModes"/>.</summary>
		public int ApprovalMode { get; set; }

		/// <summary>A pick that would leave the requester owing more than this many hours waits for an approver (null: no threshold).</summary>
		public decimal? ApprovalAboveHoursOwed { get; set; }

		/// <summary>Open (not yet completed) trade requests one member may have at once (null: no limit).</summary>
		public int? MaxOpenRequests { get; set; }

		/// <summary>Hours a member may owe across everyone before they can ask for another trade (null: no limit).</summary>
		public decimal? MaxHoursOwed { get; set; }

		/// <summary>A trade must be asked for at least this many hours before the shift starts (null: until it starts).</summary>
		public int? LeadTimeHours { get; set; }

		/// <summary>Hours owed are due back within this many days of the shift worked (null: no window; the ledger is informational).</summary>
		public int? RepaymentDays { get; set; }

		/// <summary>Raise TradeLedgerOverdue (337) once per debt that passes its due date.</summary>
		public bool NotifyOverdue { get; set; } = true;

		public DateTime CreatedOn { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return ShiftTradePolicyId; }
			set { ShiftTradePolicyId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftTradePolicies";

		[NotMapped]
		public string IdName => "ShiftTradePolicyId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };

		/// <summary>The defaults a department without a row runs under.</summary>
		public static ShiftTradePolicy Default(int departmentId) => new ShiftTradePolicy { DepartmentId = departmentId, NotifyOverdue = true };
	}
}
