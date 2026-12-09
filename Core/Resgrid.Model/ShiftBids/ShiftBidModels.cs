using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.ShiftBids
{
	// Workforce Pro SM8 bids and seniority (shifts plan §4.16, SM8, §12). Rows ride the generic Workforce Pro store (IWorkforceRowRepository):
	// GUID text ids, no foreign keys (UnlinkedDepartmentCleanup removes them with the department). Every column is operational (§12.5: seniority
	// dates, rank order, rounds and picks); no free text is stored, so nothing here is catalogued in ADP. Never indexed in Search.

	/// <summary>
	/// A member's place on the seniority list (D11, SF-37): the seniority date (null: the default from Business Ops employment start or the
	/// Workforce Pro service start, when present) and the list number used as a tie-break. Rank order comes from the member's rank
	/// (<see cref="Rank.SortWeight"/>, lower first). Department admins (Manage bids and seniority) edit it, audited (SeniorityChanged).
	/// </summary>
	public sealed class WorkforceMemberSeniority : WorkforceRow
	{
		public string UserId { get; set; }

		/// <summary>The seniority date (a local date, no time); null uses the default.</summary>
		public DateTime? SeniorityDate { get; set; }

		/// <summary>The seniority list number (lower first), a tie-break; null when none.</summary>
		public int? ListNumber { get; set; }

		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>A department's seniority rules (one row per department; absent = the defaults).</summary>
	public sealed class WorkforceSeniorityPolicy : WorkforceRow
	{
		/// <summary>Use Business Ops employment start (or the Workforce Pro service start) when no seniority date was entered.</summary>
		public bool DefaultFromEmployment { get; set; } = true;

		/// <summary>The tie-breaks after rank order and date, as <see cref="SeniorityTieBreaks"/> names, comma separated.</summary>
		public string TieBreaks { get; set; } = SeniorityOrdering.DefaultTieBreaks;

		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>
	/// One bid round (shifts plan §4.16): its kind, window, order, picks per member, slot limits and timeout behaviour. Set up as a draft;
	/// opening (or scheduling) fixes the bidders and their order in <see cref="WorkforceBidder"/> rows.
	/// </summary>
	public sealed class WorkforceBidRound : WorkforceRow
	{
		public const int MaxNameLength = 100;
		public const int MinTurnMinutes = 5;
		public const int MaxTurnMinutes = 10080;
		public const int MaxPicksPerMember = 20;

		/// <summary>The round's name (operational, like a task title: "2027 vacation, round 1").</summary>
		public string Name { get; set; }

		/// <summary><see cref="ShiftBidRoundKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary><see cref="ShiftBidRoundStatuses"/>.</summary>
		public int Status { get; set; }

		/// <summary><see cref="ShiftBidOrderModes"/>.</summary>
		public int OrderMode { get; set; }

		/// <summary><see cref="ShiftBidLaneModes"/>.</summary>
		public int LaneMode { get; set; }

		/// <summary><see cref="ShiftBidAudienceKinds"/>.</summary>
		public int AudienceKind { get; set; }

		/// <summary>The group, shift or role ids of the audience, comma separated (empty for the whole department).</summary>
		public string AudienceIds { get; set; }

		/// <summary>When turns start (UTC); null opens when a manager opens it.</summary>
		public DateTime? OpensOn { get; set; }

		/// <summary>The deadline (UTC): bidders still waiting then are skipped with reason RoundClosed; null for none.</summary>
		public DateTime? ClosesOn { get; set; }

		/// <summary>How long each turn lasts, in minutes.</summary>
		public int TurnMinutes { get; set; } = 1440;

		/// <summary><see cref="ShiftBidTimeoutBehaviors"/>.</summary>
		public int TimeoutBehavior { get; set; }

		/// <summary>Picks each bidder may make in this round.</summary>
		public int PicksPerMember { get; set; } = 1;

		/// <summary>Vacation: the first day that can be picked (local date).</summary>
		public DateTime? PeriodStart { get; set; }

		/// <summary>Vacation: the last day that can be picked (local date).</summary>
		public DateTime? PeriodEnd { get; set; }

		/// <summary>Shift, position and relief rounds: the local day the picks take effect (today or later when applied).</summary>
		public DateTime? ApplyFrom { get; set; }

		/// <summary>Vacation: the time-off type the picks become (SM4; its leave bank is checked, SM7).</summary>
		public int? TimeOffTypeId { get; set; }

		/// <summary>Vacation: the fewest and most days one pick may take.</summary>
		public int MinDaysPerPick { get; set; } = 1;
		public int MaxDaysPerPick { get; set; } = 14;

		/// <summary>Vacation: the most days one member may take across their picks in this round; null for no limit.</summary>
		public int? MaxDaysPerMember { get; set; }

		/// <summary>Vacation: <see cref="ShiftBidSlotScopes"/> of the daily slot limit.</summary>
		public int SlotScope { get; set; }

		/// <summary>Vacation: the most members off per scope per day; null for no limit.</summary>
		public int? SlotLimitPerDay { get; set; }

		/// <summary>Vacation: approved time off from outside the round takes places too (pending requests do not).</summary>
		public bool CountExistingTimeOff { get; set; } = true;

		/// <summary>Relief rounds: the SM3 relief rule whose groups are bid.</summary>
		public int? ReliefRuleId { get; set; }

		/// <summary>Tell bidders by push and email when the round opens and when their turn starts.</summary>
		public bool Notify { get; set; } = true;

		public DateTime? OpenedOn { get; set; }
		public string OpenedBy { get; set; }
		public DateTime? ClosedOn { get; set; }
		public string ClosedBy { get; set; }

		/// <summary><see cref="ShiftBidReasons"/> the round closed for (PicksUsed when everyone finished, RoundClosed at the deadline or by a manager, RoundCancelled).</summary>
		public int CloseReason { get; set; }

		/// <summary>When a manager paused the round (UTC); null while it runs.</summary>
		public DateTime? PausedOn { get; set; }

		/// <summary>Relief rounds: the first local day whose relief days a pick or void changed and that are not rewritten yet (set with the group
		/// change, cleared once the rewrite completes; the bid sweep retries it). Null when nothing is pending.</summary>
		public DateTime? ReliefRefreshFrom { get; set; }

		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;

		public bool IsDraft => Status == (int)ShiftBidRoundStatuses.Draft;
		public bool IsLive => Status == (int)ShiftBidRoundStatuses.Running || Status == (int)ShiftBidRoundStatuses.Paused;
		public bool IsFinished => Status == (int)ShiftBidRoundStatuses.Closed || Status == (int)ShiftBidRoundStatuses.Cancelled;

		public IReadOnlyList<int> AudienceIdList() => (AudienceIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
			.Select(x => int.TryParse(x.Trim(), out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();
	}

	/// <summary>
	/// One choice of a shift, position or relief round: a shift (and the group on it), a position, or a relief group; with the number of
	/// places (null for no limit). Vacation rounds have none (each pick is a date range).
	/// </summary>
	public sealed class WorkforceBidOption : WorkforceRow
	{
		public string RoundId { get; set; }

		/// <summary>ShiftAssignment: the shift; Position: the position's shift (filled from the position).</summary>
		public int? ShiftId { get; set; }

		/// <summary>ShiftAssignment: the group on the shift the member joins (required when the shift has groups).</summary>
		public int? GroupId { get; set; }

		public int? ShiftPositionId { get; set; }

		/// <summary>ReliefDay: the relief group (1..the rule's every-Nth-tour).</summary>
		public int? ReliefGroup { get; set; }

		/// <summary>Places; null for no limit.</summary>
		public int? Capacity { get; set; }

		public int SortOrder { get; set; }

		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>
	/// A member in a round with their place: the lane and position fixed when the round opened (from the seniority snapshot kept here), their
	/// state, picks made and the current turn's window.
	/// </summary>
	public sealed class WorkforceBidder : WorkforceRow
	{
		public string RoundId { get; set; }
		public string UserId { get; set; }

		/// <summary>The lane key ("all", "shift:12", "group:4", "none").</summary>
		public string Lane { get; set; }

		/// <summary>The place in the lane (1 first); a member moved to the end gets the lane's last place plus one.</summary>
		public int Position { get; set; }

		// The seniority snapshot the order was computed from (kept so the order can be explained later).
		public DateTime? SeniorityDate { get; set; }
		public int SeniorityDateSource { get; set; }
		public int? RankOrder { get; set; }
		public int? ListNumber { get; set; }
		public DateTime? EmploymentStart { get; set; }

		/// <summary><see cref="ShiftBidderStates"/>.</summary>
		public int State { get; set; }

		public int PicksMade { get; set; }

		/// <summary>Turns started for this bidder (a second turn after MoveToEnd or a voided pick).</summary>
		public int TurnsTaken { get; set; }

		public DateTime? TurnStartedOn { get; set; }
		public DateTime? TurnDueOn { get; set; }
		public DateTime? FinishedOn { get; set; }

		/// <summary>The <see cref="ShiftBidReasons"/> of the last finish or skip.</summary>
		public int LastReason { get; set; }

		/// <summary>The bidder was moved to the end of the lane once (MoveToEnd); the next timeout skips.</summary>
		public bool MovedToEnd { get; set; }

		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;

		public bool IsWaiting => State == (int)ShiftBidderStates.Waiting;
		public bool IsOnTurn => State == (int)ShiftBidderStates.OnTurn;
		public bool IsFinished => State == (int)ShiftBidderStates.Done || State == (int)ShiftBidderStates.Skipped;
	}

	/// <summary>
	/// One row of the append-only pick ledger (§12.3: never updated or deleted; a correction is a Void row). A pick records the choice and what
	/// it applied (<see cref="AppliedKind"/>, <see cref="AppliedRef"/>), written in the same transaction as the change it made. Passes and skips
	/// carry their reason, so no bidder is passed over without one.
	/// </summary>
	public sealed class WorkforceBidPick : WorkforceRow
	{
		public string RoundId { get; set; }
		public string BidderId { get; set; }

		/// <summary>The member the row is about (the bidder).</summary>
		public string UserId { get; set; }

		/// <summary>The row's place in the round's ledger (1, 2, ...; unique per round).</summary>
		public int Sequence { get; set; }

		/// <summary><see cref="ShiftBidPickKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary><see cref="ShiftBidReasons"/> (passes, skips and voids; None for a pick).</summary>
		public int Reason { get; set; }

		public string OptionId { get; set; }

		/// <summary>Vacation: the first and last day (local dates).</summary>
		public DateTime? StartDate { get; set; }
		public DateTime? EndDate { get; set; }

		public int? ShiftId { get; set; }
		public int? ShiftPositionId { get; set; }
		public int? ReliefRuleId { get; set; }
		public int? ReliefGroup { get; set; }

		/// <summary>Undo data for a void: the relief group the member had before the pick (null when none).</summary>
		public int? PreviousReliefGroup { get; set; }

		/// <summary>Undo data for a void: the standing shift the pick moved the member off (null when none).</summary>
		public int? PreviousShiftId { get; set; }

		/// <summary>Undo data for a void: the member's group on <see cref="PreviousShiftId"/> (null when none or a shift without groups).</summary>
		public int? PreviousGroupId { get; set; }

		/// <summary>Undo data for a void of a shift pick: a <see cref="ShiftBidRosterUndo"/> as JSON (the member's rows on each shift the pick
		/// changed, before and after, with their effective dates). Null on other picks and rows.</summary>
		public string RosterUndo { get; set; }

		/// <summary>Void rows: the pick they undo.</summary>
		public string VoidsPickId { get; set; }

		/// <summary>A manager recorded it for the member (a phone or paper bid), or passed over the bidder.</summary>
		public bool OnBehalf { get; set; }

		/// <summary>Who recorded the row ("system" for the sweep).</summary>
		public string ActorUserId { get; set; }

		/// <summary>The client's idempotency key: a resubmitted pick with the same key returns the first one.</summary>
		public string RequestId { get; set; }

		/// <summary><see cref="ShiftBidApplyKinds"/>.</summary>
		public int AppliedKind { get; set; }

		public string AppliedRef { get; set; }

		/// <summary>The apply key of the record a pick made: time-off requests carry it as their SourceKey.</summary>
		public static string ApplyKey(string pickId) => "bid:" + pickId;
	}

	/// <summary>
	/// The standing holder of a position (seat) from a day on (SM8 position bids): the seat evaluator sits the holder in that seat first when
	/// they are on the roster and eligible for it (they still need the seat's role or a covering one; qualification rules apply).
	/// </summary>
	public sealed class WorkforcePositionHolder : WorkforceRow
	{
		public int ShiftId { get; set; }
		public int ShiftPositionId { get; set; }
		public string UserId { get; set; }

		/// <summary>The first local day held.</summary>
		public DateTime EffectiveFrom { get; set; }

		/// <summary>The last local day held; null while held.</summary>
		public DateTime? EffectiveTo { get; set; }

		/// <summary>The pick that made the holder (null when set another way).</summary>
		public string SourcePickId { get; set; }

		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;

		public bool IsEffectiveOn(DateTime localDay) => EffectiveFrom.Date <= localDay.Date && (!EffectiveTo.HasValue || EffectiveTo.Value.Date >= localDay.Date);
	}

	/// <summary>The SM8 tables of the Workforce Pro store (registered in <see cref="WorkforceTables"/>).</summary>
	public static class ShiftBidTables
	{
		public static readonly IReadOnlyDictionary<Type, string> All = new Dictionary<Type, string>
		{
			[typeof(WorkforceMemberSeniority)] = "WorkforceMemberSeniorities",
			[typeof(WorkforceSeniorityPolicy)] = "WorkforceSeniorityPolicies",
			[typeof(WorkforceBidRound)] = "WorkforceBidRounds",
			[typeof(WorkforceBidOption)] = "WorkforceBidOptions",
			[typeof(WorkforceBidder)] = "WorkforceBidders",
			[typeof(WorkforceBidPick)] = "WorkforceBidPicks",
			[typeof(WorkforcePositionHolder)] = "WorkforcePositionHolders"
		};

		/// <summary>The pick ledger is append-only (§12.3).</summary>
		public static readonly IReadOnlyCollection<Type> AppendOnly = new[] { typeof(WorkforceBidPick) };
	}
}
