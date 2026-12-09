using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.ShiftBids
{
	/// <summary>The refusal codes of bids and seniority (the web flashes "Error{code}", the v4 API answers ProblemDetails "shift_bids_{code}").</summary>
	public static class ShiftBidCodes
	{
		public const string Unavailable = "BidsUnavailable";
		public const string WorkforceProRequired = "WorkforceProRequired";
		public const string SeatRequired = "SeatRequired";
		public const string PermissionRequired = "PermissionRequired";
		public const string MembershipRequired = "MembershipRequired";
		public const string NotFound = "NotFound";
		public const string InvalidInput = "InvalidInput";
		public const string Conflict = "Conflict";
		public const string NotDraft = "NotDraft";
		public const string NotRunning = "NotRunning";
		public const string NotYourTurn = "NotYourTurn";
		public const string NoPicksLeft = "NoPicksLeft";
		public const string OutsidePeriod = "OutsidePeriod";
		public const string TooShort = "TooShort";
		public const string TooLong = "TooLong";
		public const string MemberLimitReached = "MemberLimitReached";
		public const string SlotsFull = "SlotsFull";
		public const string OptionFull = "OptionFull";
		public const string OptionNotFound = "OptionNotFound";
		public const string AlreadyPicked = "AlreadyPicked";
		public const string Overlaps = "Overlaps";
		public const string InsufficientBalance = "InsufficientBalance";
		public const string TimeOffRefused = "TimeOffRefused";
		public const string NotEligible = "NotEligible";
		public const string LaborRuleBlocked = "LaborRuleBlocked";
		public const string RosterRefused = "RosterRefused";
		public const string ReliefRefused = "ReliefRefused";
		public const string NoBidders = "NoBidders";
		public const string NoOptions = "NoOptions";
		public const string SetupIncomplete = "SetupIncomplete";
		public const string ApplyDateInPast = "ApplyDateInPast";
		public const string CannotVoid = "CannotVoid";
	}

	/// <summary>A member placed into a round: the seniority key and the lane they bid in.</summary>
	public sealed class BidderSeed
	{
		public SeniorityKey Key { get; set; }
		public string Lane { get; set; }
	}

	/// <summary>
	/// The bid round engine as pure functions (shifts plan §4.16, SM8): ordering by seniority (within rank, shift or group lanes), which turns
	/// start, timeouts, vacation pick checks and slot caps. The service applies the results in one transaction under the department lock.
	/// </summary>
	public static class ShiftBidRules
	{
		public const string AllLane = "all";
		public const string NoLane = "none";

		public static string LaneKey(ShiftBidLaneModes mode, int? shiftId, int? groupId)
		{
			switch (mode)
			{
				case ShiftBidLaneModes.ByShift:
					return shiftId.HasValue && shiftId.Value > 0 ? "shift:" + shiftId.Value : NoLane;
				case ShiftBidLaneModes.ByGroup:
					return groupId.HasValue && groupId.Value > 0 ? "group:" + groupId.Value : NoLane;
				default:
					return AllLane;
			}
		}

		/// <summary>The shift or group id a lane key names (null for "all" and "none").</summary>
		public static int? LaneTarget(string lane)
		{
			if (string.IsNullOrWhiteSpace(lane)) return null;
			var colon = lane.IndexOf(':');
			return colon > 0 && int.TryParse(lane.Substring(colon + 1), out var id) ? id : (int?)null;
		}

		/// <summary>
		/// The bidders of a round, most senior first in each lane (positions 1..n per lane), from <paramref name="seeds"/>. Rank order comes
		/// first in <see cref="ShiftBidOrderModes.RankThenSeniority"/>.
		/// </summary>
		public static List<WorkforceBidder> Place(WorkforceBidRound round, IEnumerable<BidderSeed> seeds, IReadOnlyList<SeniorityTieBreaks> tieBreaks, Func<string> newId, DateTime nowUtc)
		{
			var rankFirst = round.OrderMode == (int)ShiftBidOrderModes.RankThenSeniority;
			var list = new List<WorkforceBidder>();
			var unique = (seeds ?? Enumerable.Empty<BidderSeed>()).Where(s => s?.Key != null && !string.IsNullOrWhiteSpace(s.Key.UserId))
				.GroupBy(s => s.Key.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First());
			foreach (var lane in unique.GroupBy(s => string.IsNullOrWhiteSpace(s.Lane) ? AllLane : s.Lane, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
			{
				var position = 0;
				var byUser = lane.ToDictionary(s => s.Key.UserId, s => s, StringComparer.OrdinalIgnoreCase);
				foreach (var key in SeniorityOrdering.Order(lane.Select(s => s.Key), rankFirst, tieBreaks))
				{
					list.Add(new WorkforceBidder
					{
						Id = newId(), DepartmentId = round.DepartmentId, RoundId = round.Id, UserId = key.UserId, Lane = lane.Key, Position = ++position,
						SeniorityDate = key.SeniorityDate, SeniorityDateSource = (int)key.DateSource, RankOrder = key.RankOrder, ListNumber = key.ListNumber,
						EmploymentStart = key.EmploymentStart, State = (int)ShiftBidderStates.Waiting, CreatedOn = nowUtc, UpdatedOn = nowUtc
					});
				}
			}
			return list;
		}

		/// <summary>For each lane with nobody on turn, its next waiting bidder (lowest position); lanes in key order.</summary>
		public static List<WorkforceBidder> TurnsToStart(IEnumerable<WorkforceBidder> bidders)
		{
			var result = new List<WorkforceBidder>();
			foreach (var lane in (bidders ?? Enumerable.Empty<WorkforceBidder>()).Where(b => b != null).GroupBy(b => b.Lane ?? AllLane, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
			{
				if (lane.Any(b => b.IsOnTurn)) continue;
				var next = lane.Where(b => b.IsWaiting).OrderBy(b => b.Position).ThenBy(b => b.CreatedOn).ThenBy(b => b.Id, StringComparer.Ordinal).FirstOrDefault();
				if (next != null) result.Add(next);
			}
			return result;
		}

		/// <summary>Every bidder is done or skipped.</summary>
		public static bool IsFinished(IEnumerable<WorkforceBidder> bidders) => (bidders ?? Enumerable.Empty<WorkforceBidder>()).All(b => b == null || b.IsFinished);

		/// <summary>When a turn started at <paramref name="startUtc"/> ends: the turn length, never past the round's deadline.</summary>
		public static DateTime DueOn(DateTime startUtc, int turnMinutes, DateTime? closesOnUtc)
		{
			var due = startUtc.AddMinutes(Math.Clamp(turnMinutes, WorkforceBidRound.MinTurnMinutes, WorkforceBidRound.MaxTurnMinutes));
			return closesOnUtc.HasValue && closesOnUtc.Value < due ? (closesOnUtc.Value > startUtc ? closesOnUtc.Value : startUtc) : due;
		}

		/// <summary>The turn has run out.</summary>
		public static bool IsOverdue(WorkforceBidder bidder, DateTime nowUtc) => bidder != null && bidder.IsOnTurn && bidder.TurnDueOn.HasValue && bidder.TurnDueOn.Value <= nowUtc;

		/// <summary>
		/// What a timeout does to <paramref name="bidder"/>: MoveToEnd moves a first-time bidder after the lane's last place (Waiting, reason
		/// MovedToEnd); otherwise the bidder is skipped (reason TimedOut). The returned reason is never None.
		/// </summary>
		public static (ShiftBidderStates State, ShiftBidReasons Reason, int Position) OnTimeout(WorkforceBidder bidder, ShiftBidTimeoutBehaviors behavior, int laneLastPosition)
		{
			if (behavior == ShiftBidTimeoutBehaviors.MoveToEnd && !bidder.MovedToEnd)
				return (ShiftBidderStates.Waiting, ShiftBidReasons.MovedToEnd, Math.Max(laneLastPosition, bidder.Position) + 1);
			return (ShiftBidderStates.Skipped, ShiftBidReasons.TimedOut, bidder.Position);
		}

		/// <summary>Picks still open to the bidder.</summary>
		public static int PicksRemaining(WorkforceBidRound round, WorkforceBidder bidder) =>
			Math.Max(0, Math.Max(1, round?.PicksPerMember ?? 1) - Math.Max(0, bidder?.PicksMade ?? 0));

		/// <summary>The days of a vacation pick (inclusive).</summary>
		public static IEnumerable<DateTime> Days(DateTime start, DateTime end)
		{
			for (var day = start.Date; day <= end.Date; day = day.AddDays(1))
				yield return day;
		}

		/// <summary>
		/// Checks a vacation pick against the round: inside the period, the pick's length, and the member's total days in the round
		/// (<paramref name="memberDaysSoFar"/>: days of their live picks). Null when it passes; otherwise a <see cref="ShiftBidCodes"/> value.
		/// </summary>
		public static string CheckVacation(WorkforceBidRound round, DateTime start, DateTime end, int memberDaysSoFar)
		{
			if (round == null || end.Date < start.Date) return ShiftBidCodes.InvalidInput;
			if (!round.PeriodStart.HasValue || !round.PeriodEnd.HasValue) return ShiftBidCodes.SetupIncomplete;
			if (start.Date < round.PeriodStart.Value.Date || end.Date > round.PeriodEnd.Value.Date) return ShiftBidCodes.OutsidePeriod;
			var days = (int)(end.Date - start.Date).TotalDays + 1;
			if (days < Math.Max(1, round.MinDaysPerPick)) return ShiftBidCodes.TooShort;
			if (days > Math.Max(Math.Max(1, round.MinDaysPerPick), round.MaxDaysPerPick)) return ShiftBidCodes.TooLong;
			if (round.MaxDaysPerMember.HasValue && memberDaysSoFar + days > round.MaxDaysPerMember.Value) return ShiftBidCodes.MemberLimitReached;
			return null;
		}

		/// <summary>
		/// The days of [<paramref name="start"/>, <paramref name="end"/>] with no place left under the daily slot limit: <paramref name="taken"/>
		/// counts the members already off in the bidder's scope per day (the round's live picks, and outside time off when the round counts it).
		/// Empty when the round has no limit.
		/// </summary>
		public static List<DateTime> FullDays(int? limitPerDay, DateTime start, DateTime end, IReadOnlyDictionary<DateTime, int> taken)
		{
			var full = new List<DateTime>();
			if (!limitPerDay.HasValue || limitPerDay.Value <= 0) return full;
			foreach (var day in Days(start, end))
				if ((taken != null && taken.TryGetValue(day, out var count) ? count : 0) >= limitPerDay.Value)
					full.Add(day);
			return full;
		}

		/// <summary>The places left on an option (null for no limit).</summary>
		public static int? PlacesLeft(WorkforceBidOption option, int livePicks) =>
			option?.Capacity is int capacity ? Math.Max(0, capacity - Math.Max(0, livePicks)) : (int?)null;

		/// <summary>The picks of a round still standing: picks not voided by a later Void row.</summary>
		public static List<WorkforceBidPick> LivePicks(IEnumerable<WorkforceBidPick> ledger)
		{
			var rows = (ledger ?? Enumerable.Empty<WorkforceBidPick>()).Where(p => p != null).ToList();
			var voided = new HashSet<string>(rows.Where(p => p.Kind == (int)ShiftBidPickKinds.Void && !string.IsNullOrWhiteSpace(p.VoidsPickId)).Select(p => p.VoidsPickId),
				StringComparer.Ordinal);
			return rows.Where(p => p.Kind == (int)ShiftBidPickKinds.Pick && !voided.Contains(p.Id)).OrderBy(p => p.Sequence).ToList();
		}

		/// <summary>
		/// Fairness (§4.16): every bidder who was passed over has a ledger row saying why. Returns the bidders skipped without a Skip row
		/// carrying a reason (empty when the ledger accounts for every one).
		/// </summary>
		public static List<WorkforceBidder> SkippedWithoutReason(IEnumerable<WorkforceBidder> bidders, IEnumerable<WorkforceBidPick> ledger)
		{
			var reasons = (ledger ?? Enumerable.Empty<WorkforceBidPick>()).Where(p => p != null && p.Kind == (int)ShiftBidPickKinds.Skip && p.Reason != (int)ShiftBidReasons.None)
				.Select(p => p.BidderId).ToHashSet(StringComparer.Ordinal);
			return (bidders ?? Enumerable.Empty<WorkforceBidder>()).Where(b => b != null && b.State == (int)ShiftBidderStates.Skipped && !reasons.Contains(b.Id)).ToList();
		}

		/// <summary>A round's setup is complete enough to open (null) or the code of what is missing.</summary>
		public static string CheckSetup(WorkforceBidRound round, IReadOnlyCollection<WorkforceBidOption> options, DateTime localToday)
		{
			if (round == null || string.IsNullOrWhiteSpace(round.Name)) return ShiftBidCodes.SetupIncomplete;
			if (round.PicksPerMember < 1 || round.PicksPerMember > WorkforceBidRound.MaxPicksPerMember) return ShiftBidCodes.InvalidInput;
			if (round.TurnMinutes < WorkforceBidRound.MinTurnMinutes || round.TurnMinutes > WorkforceBidRound.MaxTurnMinutes) return ShiftBidCodes.InvalidInput;
			switch ((ShiftBidRoundKinds)round.Kind)
			{
				case ShiftBidRoundKinds.Vacation:
					if (!round.TimeOffTypeId.HasValue || !round.PeriodStart.HasValue || !round.PeriodEnd.HasValue || round.PeriodEnd.Value.Date < round.PeriodStart.Value.Date)
						return ShiftBidCodes.SetupIncomplete;
					if (round.MinDaysPerPick < 1 || round.MaxDaysPerPick < round.MinDaysPerPick) return ShiftBidCodes.InvalidInput;
					return null;
				case ShiftBidRoundKinds.ShiftAssignment:
				case ShiftBidRoundKinds.Position:
					if (!round.ApplyFrom.HasValue) return ShiftBidCodes.SetupIncomplete;
					if (round.ApplyFrom.Value.Date < localToday.Date) return ShiftBidCodes.ApplyDateInPast;
					if (options == null || options.Count == 0) return ShiftBidCodes.NoOptions;
					return null;
				case ShiftBidRoundKinds.ReliefDay:
					// A relief group applies when it is picked: the rule's relief days from tomorrow on follow it (no apply date).
					if (!round.ReliefRuleId.HasValue) return ShiftBidCodes.SetupIncomplete;
					if (options == null || options.Count == 0) return ShiftBidCodes.NoOptions;
					return null;
				default:
					return ShiftBidCodes.InvalidInput;
			}
		}
	}
}
