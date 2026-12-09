namespace Resgrid.Model.ShiftBids
{
	// Workforce Pro SM8 bids and seniority (shifts plan §4.16, SM8). Every enum here is persisted: append only, never renumber.

	/// <summary>What a bid round hands out.</summary>
	public enum ShiftBidRoundKinds
	{
		/// <summary>Vacation days: each pick is a date range inside the round's period, applied as time off (SM4) of the round's type.</summary>
		Vacation = 0,

		/// <summary>A shift (platoon or crew, D8): each pick moves the member onto that shift's standing roster from the apply date.</summary>
		ShiftAssignment = 1,

		/// <summary>A relief (Kelly) group of one relief rule (SM3 §4.4): each pick sets the member's relief group.</summary>
		ReliefDay = 2,

		/// <summary>A position (seat) on a shift (SM3 §4.5): each pick makes the member the standing holder of the seat from the apply date.</summary>
		Position = 3
	}

	public enum ShiftBidRoundStatuses
	{
		/// <summary>Being set up: options, audience and rules can change; nobody bids.</summary>
		Draft = 0,

		/// <summary>Opening at <c>OpensOn</c>: the bidders and their order are fixed; the sweep opens it.</summary>
		Scheduled = 1,

		/// <summary>Turns run.</summary>
		Running = 2,

		/// <summary>A manager paused it: no turn starts or times out.</summary>
		Paused = 3,

		/// <summary>Finished: every bidder done or skipped (each skip with its reason), or closed by a manager or the deadline.</summary>
		Closed = 4,

		/// <summary>Cancelled before it finished; picks already applied stay unless a manager voids them.</summary>
		Cancelled = 5
	}

	/// <summary>How bidders are ordered within a lane.</summary>
	public enum ShiftBidOrderModes
	{
		/// <summary>Seniority date first (then the tie-breaks).</summary>
		Seniority = 0,

		/// <summary>Rank order first (the rank's sort order, D11), then seniority within the rank.</summary>
		RankThenSeniority = 1
	}

	/// <summary>Lanes run their turns side by side: seniority counts within the lane.</summary>
	public enum ShiftBidLaneModes
	{
		/// <summary>One queue for the whole round.</summary>
		None = 0,

		/// <summary>One queue per shift (crew): a member bids in the queue of the standing shift they are on when the round opens.</summary>
		ByShift = 1,

		/// <summary>One queue per group (company or station).</summary>
		ByGroup = 2
	}

	/// <summary>What happens when a bidder's turn runs out.</summary>
	public enum ShiftBidTimeoutBehaviors
	{
		/// <summary>The bidder is skipped (reason TimedOut) and the next bidder's turn starts.</summary>
		Skip = 0,

		/// <summary>The bidder moves once to the end of their lane (reason MovedToEnd) and the next bidder's turn starts; a second timeout skips.</summary>
		MoveToEnd = 1
	}

	/// <summary>Where a vacation round's daily slot limit counts (for example "at most 2 off per company per day").</summary>
	public enum ShiftBidSlotScopes
	{
		Department = 0,

		/// <summary>Per group (company or station) of the member.</summary>
		Group = 1,

		/// <summary>Per standing shift (crew) of the member.</summary>
		Shift = 2
	}

	/// <summary>Who takes part in a round (fixed when it opens or is scheduled; D33: any member may bid).</summary>
	public enum ShiftBidAudienceKinds
	{
		/// <summary>Every active member.</summary>
		Department = 0,

		/// <summary>Members of the listed groups.</summary>
		Groups = 1,

		/// <summary>The standing rosters of the listed shifts.</summary>
		Shifts = 2,

		/// <summary>Members holding any of the listed personnel roles.</summary>
		Roles = 3
	}

	public enum ShiftBidderStates
	{
		Waiting = 0,
		OnTurn = 1,

		/// <summary>Finished: used every pick or finished early.</summary>
		Done = 2,

		/// <summary>Passed over with a recorded reason (timed out, skipped by a manager, the round closed, no longer a member).</summary>
		Skipped = 3
	}

	/// <summary>What a row of the append-only pick ledger records.</summary>
	public enum ShiftBidPickKinds
	{
		/// <summary>A choice, applied when it was recorded.</summary>
		Pick = 0,

		/// <summary>The bidder finished their turn (with fewer picks than allowed, or none).</summary>
		Pass = 1,

		/// <summary>The bidder was passed over; <c>Reason</c> says why (never None).</summary>
		Skip = 2,

		/// <summary>A manager voided an earlier pick (<c>VoidsPickId</c>); what it applied is undone.</summary>
		Void = 3
	}

	/// <summary>The recorded reason of a pass, skip or void (codes only; no free text is stored, so nothing here is private).</summary>
	public enum ShiftBidReasons
	{
		None = 0,
		MemberFinished = 1,
		PicksUsed = 2,
		TimedOut = 3,
		SkippedByManager = 4,
		RoundClosed = 5,
		NotAMember = 6,
		VoidedByManager = 7,
		MovedToEnd = 8,
		RoundCancelled = 9,
		FinishedByManager = 10
	}

	/// <summary>What a pick applied (the <c>AppliedRef</c> of the pick row says which record).</summary>
	public enum ShiftBidApplyKinds
	{
		None = 0,

		/// <summary>An approved SM4 time-off request (Source = Bid, keyed "bid:{pickId}"); ref = TimeOffRequestId.</summary>
		TimeOff = 1,

		/// <summary>A standing roster change; ref = the ShiftId joined.</summary>
		StandingRoster = 2,

		/// <summary>A relief group on a relief rule; ref = the ReliefRuleId.</summary>
		ReliefGroup = 3,

		/// <summary>A standing seat holder row; ref = the WorkforcePositionHolder id.</summary>
		PositionHolder = 4
	}

	/// <summary>Where a member's effective seniority date came from.</summary>
	public enum SeniorityDateSources
	{
		None = 0,

		/// <summary>Entered on the seniority list.</summary>
		Manual = 1,

		/// <summary>Business Ops employment start (D11 default when Business Ops workforce records are in use).</summary>
		Employment = 2,

		/// <summary>The member's Workforce Pro pay setup service start (SM7).</summary>
		ServiceStart = 3
	}

	/// <summary>The tie-breaks after rank order and seniority date, in the department's order (stored as their names, comma separated).</summary>
	public enum SeniorityTieBreaks
	{
		/// <summary>The member's seniority list number (lower first).</summary>
		ListNumber = 0,

		/// <summary>Business Ops employment start or Workforce Pro service start, earlier first (when the seniority date was entered by hand).</summary>
		EmploymentStart = 1,

		/// <summary>Last name, then first name (alphabetical).</summary>
		Name = 2
	}
}
