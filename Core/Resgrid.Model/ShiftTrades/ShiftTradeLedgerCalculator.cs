using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model
{
	/// <summary>One debt (a Worked or Adjusted row) and where it stands.</summary>
	public class ShiftTradeDebt
	{
		public ShiftTradeLedgerEntry Entry { get; set; }

		public string OwedByUserId => Entry?.OwedByUserId;

		public string OwedToUserId => Entry?.OwedToUserId;

		public decimal Hours => Entry?.Hours ?? 0m;

		/// <summary>Hours paid back by shifts worked the other way (the oldest debts are paid back first).</summary>
		public decimal RepaidHours { get; set; }

		public decimal ForgivenHours { get; set; }

		public decimal RemainingHours { get; set; }

		public ShiftTradeDebtStates State { get; set; }

		public DateTime? DueOn => Entry?.DueOn;

		/// <summary>Whole days past <see cref="DueOn"/> while hours remain (0 when not overdue).</summary>
		public int DaysOverdue { get; set; }

		/// <summary>The rows (the other way) that paid this one back.</summary>
		public List<int> RepaidByEntryIds { get; set; } = new List<int>();

		/// <summary>The overdue notice already went out (an OverdueNotified row exists).</summary>
		public bool OverdueNotified { get; set; }
	}

	/// <summary>The running position between two members: what each still owes the other.</summary>
	public class ShiftTradeBalance
	{
		public string UserId { get; set; }

		public string OtherUserId { get; set; }

		/// <summary>Hours <see cref="UserId"/> still owes <see cref="OtherUserId"/>.</summary>
		public decimal Owes { get; set; }

		/// <summary>Hours <see cref="OtherUserId"/> still owes <see cref="UserId"/>.</summary>
		public decimal IsOwed { get; set; }

		/// <summary>Positive: <see cref="UserId"/> is owed; negative: they owe.</summary>
		public decimal Net => IsOwed - Owes;

		public decimal OverdueHours { get; set; }

		/// <summary>Hours traded between the two in either direction (worked or adjusted, not reversed).</summary>
		public decimal TradedHours { get; set; }
	}

	/// <summary>A department's (or a member's) ledger worked out: every debt and the balance of every pair.</summary>
	public class ShiftTradeLedgerView
	{
		public List<ShiftTradeDebt> Debts { get; set; } = new List<ShiftTradeDebt>();

		/// <summary>One row per pair (UserId is the lower id, case-insensitively).</summary>
		public List<ShiftTradeBalance> Pairs { get; set; } = new List<ShiftTradeBalance>();

		/// <summary>The member's balances, one per counterpart, from the member's side.</summary>
		public List<ShiftTradeBalance> BalancesFor(string userId)
		{
			var result = new List<ShiftTradeBalance>();
			foreach (var pair in Pairs)
			{
				if (Same(pair.UserId, userId))
					result.Add(pair);
				else if (Same(pair.OtherUserId, userId))
					result.Add(new ShiftTradeBalance
					{
						UserId = pair.OtherUserId, OtherUserId = pair.UserId, Owes = pair.IsOwed, IsOwed = pair.Owes,
						OverdueHours = Debts.Where(d => Same(d.OwedByUserId, userId) && Same(d.OwedToUserId, pair.UserId)).Sum(d => d.State == ShiftTradeDebtStates.Overdue ? d.RemainingHours : 0m),
						TradedHours = pair.TradedHours
					});
			}
			return result.OrderByDescending(b => Math.Abs(b.Net)).ThenBy(b => b.OtherUserId, StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>Hours the member still owes everyone.</summary>
		public decimal HoursOwedBy(string userId) => Debts.Where(d => Same(d.OwedByUserId, userId)).Sum(d => d.RemainingHours);

		/// <summary>Hours everyone still owes the member.</summary>
		public decimal HoursOwedTo(string userId) => Debts.Where(d => Same(d.OwedToUserId, userId)).Sum(d => d.RemainingHours);

		public List<ShiftTradeDebt> DebtsFor(string userId) =>
			Debts.Where(d => Same(d.OwedByUserId, userId) || Same(d.OwedToUserId, userId)).ToList();

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Works out the trade ledger from its append-only rows (shifts plan §4.9). Pure: no I/O, deterministic.
	/// <list type="number">
	/// <item>Worked and Adjusted rows are debts: OwedBy owes OwedTo the hours. A Reversed row removes its debt.</item>
	/// <item>A Forgiven row takes its hours off its debt first (never below zero).</item>
	/// <item>Between two members, debts one way pay back debts the other way, oldest first on both sides (a swap pays itself back at once).</item>
	/// <item>A debt with hours left past its due date (department-local) is overdue.</item>
	/// </list>
	/// </summary>
	public static class ShiftTradeLedgerCalculator
	{
		public static ShiftTradeLedgerView Build(IEnumerable<ShiftTradeLedgerEntry> entries, DateTime todayLocal)
		{
			var view = new ShiftTradeLedgerView();
			var rows = (entries ?? Enumerable.Empty<ShiftTradeLedgerEntry>()).Where(e => e != null).ToList();
			var reversed = new HashSet<int>(rows.Where(e => e.Kind == (int)ShiftTradeLedgerEntryKinds.Reversed && e.RelatedEntryId.HasValue).Select(e => e.RelatedEntryId.Value));
			var notified = new HashSet<int>(rows.Where(e => e.Kind == (int)ShiftTradeLedgerEntryKinds.OverdueNotified && e.RelatedEntryId.HasValue).Select(e => e.RelatedEntryId.Value));
			var forgiven = rows.Where(e => e.Kind == (int)ShiftTradeLedgerEntryKinds.Forgiven && e.RelatedEntryId.HasValue)
				.GroupBy(e => e.RelatedEntryId.Value).ToDictionary(g => g.Key, g => g.Sum(e => Math.Max(0m, e.Hours)));

			var debts = rows.Where(e => e.IsDebt() && !reversed.Contains(e.ShiftTradeLedgerEntryId) && e.Hours > 0
			                            && !string.IsNullOrWhiteSpace(e.OwedByUserId) && !string.IsNullOrWhiteSpace(e.OwedToUserId)
			                            && !Same(e.OwedByUserId, e.OwedToUserId))
				.Select(e =>
				{
					forgiven.TryGetValue(e.ShiftTradeLedgerEntryId, out var f);
					var forgivenHours = Math.Min(e.Hours, f);
					return new ShiftTradeDebt { Entry = e, ForgivenHours = forgivenHours, RemainingHours = e.Hours - forgivenHours, OverdueNotified = notified.Contains(e.ShiftTradeLedgerEntryId) };
				})
				.ToList();

			foreach (var pair in debts.GroupBy(d => PairKey(d.OwedByUserId, d.OwedToUserId)))
			{
				// The ids as stored (the key is upper-cased only to group them).
				var ids = pair.SelectMany(d => new[] { d.OwedByUserId, d.OwedToUserId }).ToList();
				var low = ids.First(id => id.ToUpperInvariant() == pair.Key.Low);
				var high = ids.First(id => id.ToUpperInvariant() == pair.Key.High);
				var oneWay = Order(pair.Where(d => Same(d.OwedByUserId, low)));
				var otherWay = Order(pair.Where(d => !Same(d.OwedByUserId, low)));

				// Oldest first on both sides: each hour worked the other way pays back the oldest hour still owed.
				int i = 0, j = 0;
				while (i < oneWay.Count && j < otherWay.Count)
				{
					var a = oneWay[i];
					var b = otherWay[j];
					if (a.RemainingHours <= 0) { i++; continue; }
					if (b.RemainingHours <= 0) { j++; continue; }
					var offset = Math.Min(a.RemainingHours, b.RemainingHours);
					a.RemainingHours -= offset; a.RepaidHours += offset; a.RepaidByEntryIds.Add(b.Entry.ShiftTradeLedgerEntryId);
					b.RemainingHours -= offset; b.RepaidHours += offset; b.RepaidByEntryIds.Add(a.Entry.ShiftTradeLedgerEntryId);
				}

				var balance = new ShiftTradeBalance
				{
					UserId = low,
					OtherUserId = high,
					Owes = oneWay.Sum(d => d.RemainingHours),
					IsOwed = otherWay.Sum(d => d.RemainingHours),
					TradedHours = pair.Sum(d => d.Hours)
				};

				foreach (var debt in pair)
				{
					debt.RemainingHours = Round(debt.RemainingHours);
					debt.RepaidHours = Round(debt.RepaidHours);
					debt.ForgivenHours = Round(debt.ForgivenHours);
					debt.State = StateOf(debt, todayLocal);
					debt.DaysOverdue = debt.State == ShiftTradeDebtStates.Overdue ? (todayLocal.Date - debt.DueOn.Value.Date).Days : 0;
				}

				balance.Owes = Round(balance.Owes);
				balance.IsOwed = Round(balance.IsOwed);
				balance.OverdueHours = Round(oneWay.Where(d => d.State == ShiftTradeDebtStates.Overdue).Sum(d => d.RemainingHours));
				view.Pairs.Add(balance);
				view.Debts.AddRange(pair);
			}

			view.Debts = view.Debts.OrderByDescending(d => d.Entry.WorkDate ?? d.Entry.OccurredOn).ThenByDescending(d => d.Entry.ShiftTradeLedgerEntryId).ToList();
			view.Pairs = view.Pairs.OrderBy(p => p.UserId, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.OtherUserId, StringComparer.OrdinalIgnoreCase).ToList();
			return view;
		}

		/// <summary>The debts whose overdue notice is due now: overdue, hours left, no notice yet.</summary>
		public static List<ShiftTradeDebt> NoticesDue(ShiftTradeLedgerView view) =>
			(view?.Debts ?? new List<ShiftTradeDebt>()).Where(d => d.State == ShiftTradeDebtStates.Overdue && d.RemainingHours > 0 && !d.OverdueNotified).ToList();

		private static ShiftTradeDebtStates StateOf(ShiftTradeDebt debt, DateTime todayLocal)
		{
			if (debt.RemainingHours <= 0)
				return debt.ForgivenHours > 0 ? ShiftTradeDebtStates.Forgiven : ShiftTradeDebtStates.Repaid;
			if (debt.DueOn.HasValue && todayLocal.Date > debt.DueOn.Value.Date)
				return ShiftTradeDebtStates.Overdue;
			return debt.RepaidHours > 0 || debt.ForgivenHours > 0 ? ShiftTradeDebtStates.PartlyRepaid : ShiftTradeDebtStates.Owed;
		}

		private static List<ShiftTradeDebt> Order(IEnumerable<ShiftTradeDebt> debts) =>
			debts.OrderBy(d => d.Entry.StartsOnUtc ?? d.Entry.WorkDate ?? d.Entry.OccurredOn).ThenBy(d => d.Entry.ShiftTradeLedgerEntryId).ToList();

		private static (string Low, string High) PairKey(string a, string b)
		{
			var x = a.ToUpperInvariant();
			var y = b.ToUpperInvariant();
			return string.CompareOrdinal(x, y) <= 0 ? (x, y) : (y, x);
		}

		private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
	}
}
