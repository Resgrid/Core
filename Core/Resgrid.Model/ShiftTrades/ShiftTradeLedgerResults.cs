using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model
{
	/// <summary>Error codes of the trade ledger calls (also the v4 API's error strings).</summary>
	public static class ShiftTradeLedgerErrors
	{
		public const string Disabled = "trade_ledger_disabled";
		public const string NotFound = "not_found";
		public const string NotAllowed = "not_allowed";
		public const string HoursInvalid = "hours_invalid";
		public const string ReasonInvalid = "reason_invalid";
		public const string MembersInvalid = "members_invalid";
		public const string NothingOwed = "nothing_owed";

		/// <summary>Another write recorded the row this one would have (nothing was recorded); the caller reads the ledger again and retries.</summary>
		public const string Changed = "ledger_changed";
	}

	/// <summary>The outcome of a trade ledger call: a value, or an error code from <see cref="ShiftTradeLedgerErrors"/> or <see cref="ShiftTradeRules.Validate"/>.</summary>
	public sealed class ShiftTradeLedgerOutcome<T>
	{
		public T Value { get; private set; }

		public string Error { get; private set; }

		/// <summary>Every validation error (a policy save can fail on several fields at once).</summary>
		public List<string> Errors { get; private set; } = new List<string>();

		public bool Succeeded => Error == null;

		public static ShiftTradeLedgerOutcome<T> Ok(T value) => new ShiftTradeLedgerOutcome<T> { Value = value };

		public static ShiftTradeLedgerOutcome<T> Fail(string error) => new ShiftTradeLedgerOutcome<T> { Error = error, Errors = new List<string> { error } };

		public static ShiftTradeLedgerOutcome<T> Fail(IEnumerable<string> errors)
		{
			var list = (errors ?? Enumerable.Empty<string>()).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct().ToList();
			return new ShiftTradeLedgerOutcome<T> { Error = list.FirstOrDefault() ?? ShiftTradeLedgerErrors.NotAllowed, Errors = list };
		}
	}

	/// <summary>
	/// What the acting member may do with the trade ledger: always their own ledger (and forgiving what they are owed); with Manage Trade
	/// Ledger (146) or as a department admin, every member's balances, adjustments and forgiving on a member's behalf; the trade rules only
	/// as a department admin.
	/// </summary>
	public class ShiftTradeLedgerAccess
	{
		public string UserId { get; set; }

		/// <summary>The department's Shifts.TradeLedger flag is on.</summary>
		public bool Enabled { get; set; }

		/// <summary>An active member of the department.</summary>
		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Holds Manage Trade Ledger (or is a department admin).</summary>
		public bool CanManage { get; set; }

		/// <summary>The holder's row is locked to group (never for a department admin).</summary>
		public bool LockedToGroup { get; set; }

		/// <summary>The groups the holder belongs to or administers (the lock's scope).</summary>
		public HashSet<int> GroupIds { get; set; } = new HashSet<int>();

		/// <summary>Each department member's group (for the lock).</summary>
		public Dictionary<string, int> GroupOfUser { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		public bool CanEditRules => Enabled && IsDepartmentAdmin;

		/// <summary>Whether a ledger manager may work with a debt between these two members (the group lock needs either one in scope).</summary>
		public bool CanManagePair(string userA, string userB)
		{
			if (!Enabled || !CanManage)
				return false;
			if (IsDepartmentAdmin || !LockedToGroup)
				return true;
			return InScope(userA) || InScope(userB);
		}

		/// <summary>Whether the member is in the holder's scope (always true without the lock).</summary>
		public bool CanManageMember(string userId)
		{
			if (!Enabled || !CanManage)
				return false;
			if (IsDepartmentAdmin || !LockedToGroup)
				return true;
			return InScope(userId);
		}

		private bool InScope(string userId) =>
			!string.IsNullOrWhiteSpace(userId) && GroupOfUser.TryGetValue(userId, out var group) && group > 0 && GroupIds.Contains(group);
	}

	/// <summary>One side of a trade as the ledger records it (built from the trade and its shift windows).</summary>
	public class ShiftTradeLeg
	{
		public ShiftTradeLedgerLegs Leg { get; set; }

		/// <summary>The member whose shift was worked (owes the hours back).</summary>
		public string OwedByUserId { get; set; }

		/// <summary>The member who worked it (is owed the hours).</summary>
		public string OwedToUserId { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftSignupId { get; set; }

		public string WorkshiftDayId { get; set; }

		/// <summary>The department-local day of the shift.</summary>
		public DateTime WorkDate { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public decimal Hours { get; set; }
	}

	/// <summary>What one sweep run did.</summary>
	public class ShiftTradeLedgerSweepResult
	{
		public int Departments { get; set; }

		public int TradesChecked { get; set; }

		public int RowsAdded { get; set; }

		public int Reversed { get; set; }

		public int OverdueNotices { get; set; }

		public int Errors { get; set; }
	}

	/// <summary>A member's ledger page: their balances with each other member, their debts both ways and the rows behind them.</summary>
	public class ShiftTradeMemberLedger
	{
		public string UserId { get; set; }

		public ShiftTradePolicy Policy { get; set; }

		/// <summary>One row per other member, from this member's side (Owes = this member owes them).</summary>
		public List<ShiftTradeBalance> Balances { get; set; } = new List<ShiftTradeBalance>();

		/// <summary>Debts where this member owes or is owed, newest first.</summary>
		public List<ShiftTradeDebt> Debts { get; set; } = new List<ShiftTradeDebt>();

		/// <summary>Every row naming this member (the history), newest first.</summary>
		public List<ShiftTradeLedgerEntry> History { get; set; } = new List<ShiftTradeLedgerEntry>();

		public decimal HoursOwed { get; set; }

		public decimal HoursOwedToMember { get; set; }

		public decimal OverdueHours { get; set; }
	}

	/// <summary>The department view for ledger managers: every pair in scope and every member's totals.</summary>
	public class ShiftTradeDepartmentLedger
	{
		public ShiftTradePolicy Policy { get; set; }

		public List<ShiftTradeBalance> Pairs { get; set; } = new List<ShiftTradeBalance>();

		public List<ShiftTradeDebt> Debts { get; set; } = new List<ShiftTradeDebt>();

		/// <summary>Per member: hours they owe, hours owed to them and overdue hours.</summary>
		public List<ShiftTradeMemberTotal> Members { get; set; } = new List<ShiftTradeMemberTotal>();
	}

	public class ShiftTradeMemberTotal
	{
		public string UserId { get; set; }

		public decimal Owes { get; set; }

		public decimal IsOwed { get; set; }

		public decimal OverdueHours { get; set; }

		public int OpenDebts { get; set; }
	}
}
