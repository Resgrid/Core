using System;
using System.Collections.Generic;

namespace Resgrid.Model.ShiftBids
{
	/// <summary>A refusal with the HTTP status the web and API layers map it to and a stable code (<see cref="ShiftBidCodes"/>).</summary>
	public sealed class ShiftBidException : Exception
	{
		public int StatusCode { get; }
		public string Code { get; }

		/// <summary>Days that were full (SlotsFull), local dates.</summary>
		public IReadOnlyList<DateTime> FullDays { get; }

		public ShiftBidException(int statusCode, string code, IReadOnlyList<DateTime> fullDays = null) : base(code)
		{
			StatusCode = statusCode;
			Code = code;
			FullDays = fullDays ?? Array.Empty<DateTime>();
		}
	}

	/// <summary>The member acting on bids and seniority, with audit metadata.</summary>
	public sealed class ShiftBidActor
	{
		public int DepartmentId { get; set; }
		public string UserId { get; set; }
		public string IpAddress { get; set; }
		public string UserAgent { get; set; }
	}

	/// <summary>What the acting member may see and do (navigation and buttons; the service enforces every action itself).</summary>
	public sealed class ShiftBidModuleAccess
	{
		public bool Offered { get; set; }
		public bool Writable { get; set; }
		public bool ReadOnly { get; set; }
		public bool InDunningGrace { get; set; }
		public bool HoldsSeat { get; set; }
		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Holds Manage bids and seniority (the seat is still needed to act: <see cref="CanRunRounds"/>).</summary>
		public bool HoldsManagePermission { get; set; }

		/// <summary>Runs rounds and edits seniority: licensed, a seat held by the acting member and the permission (D33).</summary>
		public bool CanRunRounds => Writable && HoldsSeat && HoldsManagePermission;
	}

	/// <summary>A member's seniority standing (the seniority source SM6 ranking lists read too).</summary>
	public sealed class SeniorityStanding
	{
		public string UserId { get; set; }

		/// <summary>1 for the most senior.</summary>
		public int Position { get; set; }

		public DateTime? SeniorityDate { get; set; }
		public SeniorityDateSources DateSource { get; set; }
		public int? RankId { get; set; }
		public string RankName { get; set; }
		public int? RankOrder { get; set; }
		public int? ListNumber { get; set; }
		public DateTime? EmploymentStart { get; set; }
	}

	public sealed class SeniorityMemberView
	{
		public SeniorityStanding Standing { get; set; }
		public string Name { get; set; }

		/// <summary>The date entered on the list (null when the default applies).</summary>
		public DateTime? EnteredDate { get; set; }

		public int Revision { get; set; }
	}

	public sealed class SeniorityRankView
	{
		public int RankId { get; set; }
		public string Name { get; set; }
		public string Code { get; set; }
		public int SortOrder { get; set; }
		public int Members { get; set; }
	}

	public sealed class SeniorityListView
	{
		public ShiftBidModuleAccess Access { get; set; }
		public bool DefaultFromEmployment { get; set; }
		public List<SeniorityTieBreaks> TieBreaks { get; set; } = new List<SeniorityTieBreaks>();
		public bool BusinessOpsEmployment { get; set; }
		public List<SeniorityRankView> Ranks { get; set; } = new List<SeniorityRankView>();
		public List<SeniorityMemberView> Members { get; set; } = new List<SeniorityMemberView>();
	}

	public sealed class SeniorityEditInput
	{
		public string UserId { get; set; }
		public DateTime? SeniorityDate { get; set; }
		public int? ListNumber { get; set; }

		/// <summary>The member's rank; null clears it.</summary>
		public int? RankId { get; set; }
	}

	public sealed class SeniorityPolicyInput
	{
		public bool DefaultFromEmployment { get; set; } = true;
		public List<SeniorityTieBreaks> TieBreaks { get; set; } = new List<SeniorityTieBreaks>();
	}

	public sealed class RankInput
	{
		public int? RankId { get; set; }
		public string Name { get; set; }
		public string Code { get; set; }

		/// <summary>The rank order (lower first: 1 is the highest rank).</summary>
		public int SortOrder { get; set; }
	}

	/// <summary>A round as a manager saves it (drafts: everything; scheduled or live: name, deadline, turn length and notify only).</summary>
	public sealed class BidRoundInput
	{
		public string RoundId { get; set; }
		public int Revision { get; set; }
		public string Name { get; set; }
		public ShiftBidRoundKinds Kind { get; set; }
		public ShiftBidOrderModes OrderMode { get; set; }
		public ShiftBidLaneModes LaneMode { get; set; }
		public ShiftBidAudienceKinds AudienceKind { get; set; }
		public List<int> AudienceIds { get; set; } = new List<int>();
		public DateTime? OpensOn { get; set; }
		public DateTime? ClosesOn { get; set; }
		public int TurnMinutes { get; set; } = 1440;
		public ShiftBidTimeoutBehaviors TimeoutBehavior { get; set; }
		public int PicksPerMember { get; set; } = 1;
		public DateTime? PeriodStart { get; set; }
		public DateTime? PeriodEnd { get; set; }
		public DateTime? ApplyFrom { get; set; }
		public int? TimeOffTypeId { get; set; }
		public int MinDaysPerPick { get; set; } = 1;
		public int MaxDaysPerPick { get; set; } = 14;
		public int? MaxDaysPerMember { get; set; }
		public ShiftBidSlotScopes SlotScope { get; set; }
		public int? SlotLimitPerDay { get; set; }
		public bool CountExistingTimeOff { get; set; } = true;
		public int? ReliefRuleId { get; set; }
		public bool Notify { get; set; } = true;
		public List<BidOptionInput> Options { get; set; } = new List<BidOptionInput>();
	}

	public sealed class BidOptionInput
	{
		public int? ShiftId { get; set; }
		public int? GroupId { get; set; }
		public int? ShiftPositionId { get; set; }
		public int? ReliefGroup { get; set; }
		public int? Capacity { get; set; }
	}

	/// <summary>A pick: a vacation date range, or an option. Managers set <see cref="OnBehalfOfUserId"/> to record a bidder's choice.</summary>
	public sealed class BidPickInput
	{
		public string RoundId { get; set; }
		public string OptionId { get; set; }
		public DateTime? StartDate { get; set; }
		public DateTime? EndDate { get; set; }
		public string OnBehalfOfUserId { get; set; }

		/// <summary>The client's idempotency key (a resubmitted pick returns the first one).</summary>
		public string RequestId { get; set; }
	}

	public sealed class BidOptionView
	{
		public string OptionId { get; set; }
		public string Label { get; set; }
		public int? ShiftId { get; set; }
		public int? GroupId { get; set; }
		public int? ShiftPositionId { get; set; }
		public int? ReliefGroup { get; set; }
		public int? Capacity { get; set; }
		public int Taken { get; set; }
		public int? PlacesLeft { get; set; }

		/// <summary>The viewing bidder may take it (eligible for the seat, places left, not already theirs).</summary>
		public bool CanPick { get; set; }
	}

	public sealed class BidderView
	{
		public string BidderId { get; set; }
		public string UserId { get; set; }
		public string Name { get; set; }
		public string Lane { get; set; }
		public string LaneLabel { get; set; }
		public int Position { get; set; }
		public ShiftBidderStates State { get; set; }
		public int PicksMade { get; set; }
		public int PicksRemaining { get; set; }
		public DateTime? TurnStartedOn { get; set; }
		public DateTime? TurnDueOn { get; set; }
		public ShiftBidReasons LastReason { get; set; }
		public DateTime? SeniorityDate { get; set; }
		public int? RankOrder { get; set; }
		public int? ListNumber { get; set; }
		public int Revision { get; set; }
	}

	public sealed class BidPickView
	{
		public string PickId { get; set; }
		public int Sequence { get; set; }
		public string BidderId { get; set; }
		public string UserId { get; set; }
		public string Name { get; set; }
		public ShiftBidPickKinds Kind { get; set; }
		public ShiftBidReasons Reason { get; set; }
		public string OptionId { get; set; }
		public string OptionLabel { get; set; }
		public DateTime? StartDate { get; set; }
		public DateTime? EndDate { get; set; }
		public bool OnBehalf { get; set; }
		public bool Voided { get; set; }
		public string VoidsPickId { get; set; }
		public ShiftBidApplyKinds AppliedKind { get; set; }
		public string AppliedRef { get; set; }
		public DateTime CreatedOn { get; set; }
	}

	public sealed class BidRoundSummaryView
	{
		public string RoundId { get; set; }
		public string Name { get; set; }
		public ShiftBidRoundKinds Kind { get; set; }
		public ShiftBidRoundStatuses Status { get; set; }
		public DateTime? OpensOn { get; set; }
		public DateTime? ClosesOn { get; set; }
		public int Bidders { get; set; }
		public int Finished { get; set; }
		public int Picks { get; set; }

		/// <summary>For the viewing member: they bid in it, it is their turn, and when it ends.</summary>
		public bool IsBidder { get; set; }
		public bool MyTurn { get; set; }
		public DateTime? MyTurnDueOn { get; set; }
		public int? MyPosition { get; set; }
		public ShiftBidderStates? MyState { get; set; }
	}

	public sealed class BidRoundView
	{
		public ShiftBidModuleAccess Access { get; set; }
		public WorkforceBidRound Round { get; set; }
		public string TimeOffTypeName { get; set; }
		public string ReliefRuleName { get; set; }
		public List<BidOptionView> Options { get; set; } = new List<BidOptionView>();
		public List<BidderView> Bidders { get; set; } = new List<BidderView>();
		public List<BidPickView> Picks { get; set; } = new List<BidPickView>();

		/// <summary>Drafts: the order the bidders would have if it opened now (from the live seniority list).</summary>
		public bool OrderIsPreview { get; set; }

		public bool CanManage { get; set; }
	}

	/// <summary>A bidder's own view of a round: their place, turn and picks, and what is still open to pick.</summary>
	public sealed class BidTurnView
	{
		public ShiftBidModuleAccess Access { get; set; }
		public WorkforceBidRound Round { get; set; }
		public string TimeOffTypeName { get; set; }
		public BidderView Me { get; set; }

		/// <summary>The bidders ahead of the member in their lane who have not finished.</summary>
		public int AheadOfMe { get; set; }

		/// <summary>Who is bidding now in the member's lane (name only).</summary>
		public string NowBidding { get; set; }

		public bool MyTurn { get; set; }
		public List<BidOptionView> Options { get; set; } = new List<BidOptionView>();

		/// <summary>Vacation: places left per day in the member's scope (days without a limit are absent).</summary>
		public Dictionary<DateTime, int> PlacesLeft { get; set; } = new Dictionary<DateTime, int>();

		public List<DateTime> FullDays { get; set; } = new List<DateTime>();
		public List<BidPickView> MyPicks { get; set; } = new List<BidPickView>();
		public int DaysPicked { get; set; }
	}

	public sealed class BidPickResult
	{
		public BidPickView Pick { get; set; }
		public BidderView Bidder { get; set; }

		/// <summary>Labor rule warnings on the pick (warnings never block; blocking findings refuse).</summary>
		public int LaborWarnings { get; set; }
	}

	/// <summary>What one sweep pass of a department did.</summary>
	public sealed class ShiftBidSweepResult
	{
		public int RoundsOpened { get; set; }
		public int TurnsStarted { get; set; }
		public int TimedOut { get; set; }
		public int RoundsClosed { get; set; }

		/// <summary>Rounds (or pending relief-day rewrites) the pass could not move on: each is logged and retried by the next pass, and the rounds
		/// it did move on keep their counts.</summary>
		public int Failed { get; set; }

		/// <summary>Relief rounds whose pending relief-day rewrite the pass completed.</summary>
		public int ReliefRefreshed { get; set; }
	}
}
