using System;

namespace Resgrid.Web.Services.Models.v4.ShiftBids
{
	/// <summary>The Workforce Pro bids and seniority v4 envelope: the standard response fields plus the payload and the contract version clients check.</summary>
	public sealed class ShiftBidsApiResult<T> : StandardApiResponseV4Base
	{
		public T Data { get; set; }
		public int ContractVersion { get; set; } = 1;
	}

	/// <summary>A pick in a round: vacation rounds send StartDate and EndDate (department-local dates, <c>yyyy-MM-dd</c>); shift, position and relief
	/// rounds send OptionId. A manager sets OnBehalfOfUserId to record a bidder's choice. RequestId is the client's idempotency key (at most 64
	/// characters, e.g. a UUID per pick attempt): a resubmitted pick returns the first one.</summary>
	public sealed class BidPickApiInput
	{
		public string RoundId { get; set; }
		public string OptionId { get; set; }
		public DateTime? StartDate { get; set; }
		public DateTime? EndDate { get; set; }
		public string OnBehalfOfUserId { get; set; }
		public string RequestId { get; set; }
	}

	/// <summary>Finishes the caller's turn in a round (fewer picks than allowed, or none), or a bidder's turn on their behalf (managers).</summary>
	public sealed class BidTurnApiInput
	{
		public string RoundId { get; set; }
		public string OnBehalfOfUserId { get; set; }
	}

	/// <summary>One bidder in a round (skip).</summary>
	public sealed class BidBidderApiInput
	{
		public string RoundId { get; set; }
		public string BidderId { get; set; }
	}

	/// <summary>Extends a bidder's turn by Minutes (required).</summary>
	public sealed class BidExtendApiInput
	{
		public string RoundId { get; set; }
		public string BidderId { get; set; }
		public int? Minutes { get; set; }
	}

	/// <summary>Voids one pick in a round (a compensating ledger row). While the round is live a bidder who had finished gets a turn again at the end
	/// of their lane; in a closed or cancelled round the pick is undone without a further turn.</summary>
	public sealed class BidVoidApiInput
	{
		public string RoundId { get; set; }
		public string PickId { get; set; }
	}
}
