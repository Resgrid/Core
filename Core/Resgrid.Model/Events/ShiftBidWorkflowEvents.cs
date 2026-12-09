using System;

namespace Resgrid.Model.Events
{
	/// <summary>What happened in a bid round (<see cref="ShiftBidWorkflowEvent"/>); the trigger is 357 + the value (358-361).</summary>
	public enum ShiftBidWorkflowChanges
	{
		RoundOpened = 1,
		TurnStarted = 2,
		Picked = 3,
		RoundClosed = 4
	}

	/// <summary>
	/// Family "bid_event" (Workforce Pro SM8, §12.2 F11, triggers 358-361): a bid round opened (its turns began), a member's turn started,
	/// a member picked (also a pass, a timeout or manager skip, or a voided pick: <see cref="PickKind"/> says which), or a round closed or was
	/// cancelled. Raised by ShiftBidService after the change is stored, only while the add-on is licensed. Ids, kinds, counts and instants
	/// only: never names, notes or the dates a member picked beyond the pick's own range.
	/// </summary>
	public class ShiftBidWorkflowEvent
	{
		/// <summary>The trigger before the family's first; <see cref="Trigger"/> is this plus <see cref="Change"/>.</summary>
		public const int TriggerBase = 357;

		public int DepartmentId { get; set; }

		public ShiftBidWorkflowChanges Change { get; set; }

		public string BidRoundId { get; set; }

		/// <summary>The round's kind (ShiftBidRoundKinds name: Vacation, ShiftAssignment, ReliefDay, Position).</summary>
		public string RoundKind { get; set; }

		/// <summary>The bidder (TurnStarted, Picked); empty for round events.</summary>
		public string MemberUserId { get; set; }

		/// <summary>TurnStarted: when the turn runs out, UTC.</summary>
		public DateTime? TurnDueOn { get; set; }

		/// <summary>Picked: the ledger row's kind (ShiftBidPickKinds name: Pick, Pass, Skip, Void) and reason (ShiftBidReasons name).</summary>
		public string PickKind { get; set; }

		public string PickReason { get; set; }

		/// <summary>Picked: the vacation pick's first and last local day (vacation rounds only).</summary>
		public DateTime? StartDate { get; set; }

		public DateTime? EndDate { get; set; }

		public int PicksMade { get; set; }

		public int PicksRemaining { get; set; }

		/// <summary>RoundOpened / RoundClosed: bidders in the round, and how many finished (done or skipped).</summary>
		public int Bidders { get; set; }

		public int Finished { get; set; }

		/// <summary>RoundClosed: Closed or Cancelled (ShiftBidRoundStatuses name).</summary>
		public string Status { get; set; }

		/// <summary>Who acted: the member, a manager on their behalf, or empty for the round timers.</summary>
		public string ActorUserId { get; set; }

		public DateTime OccurredOn { get; set; }

		public WorkflowTriggerEventType Trigger => (WorkflowTriggerEventType)(TriggerBase + (int)Change);
	}
}
