using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftBids;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// The seniority order (D11, SF-37) for any feature that needs it: SM8 bid rounds, SM6 seniority-style callback lists and forced-overtime
	/// order. A system read with no actor and no add-on gate (the caller gates its own feature): members most senior first, by rank order when
	/// <paramref name="rankFirst"/>, then the effective seniority date (entered, else Business Ops employment start, else the Workforce Pro
	/// service start), then the department's tie-breaks, then the user id. Members not in <paramref name="userIds"/> are left out; unknown ones
	/// are placed after everyone with a date.
	/// </summary>
	public interface ISeniorityOrderSource
	{
		Task<IReadOnlyList<SeniorityStanding>> GetSeniorityOrderAsync(int departmentId, IReadOnlyCollection<string> userIds, bool rankFirst = false,
			CancellationToken cancellationToken = default);
	}

	/// <summary>
	/// Workforce Pro SM8 bids and seniority (shifts plan §4.16, SM8, §11.3, §12). Gate: the Workforce.Pro flag offered and Workforce.Bids on to
	/// read (404 BidsUnavailable), licensed to write (402, read-only after a lapse, D27/D34), and for running rounds and editing seniority the
	/// acting member's seat (403 SeatRequired, D33) and Manage bids and seniority (403 PermissionRequired). Any member in a round bids (D33).
	/// </summary>
	public interface IShiftBidService : ISeniorityOrderSource
	{
		Task<ShiftBidModuleAccess> GetAccessAsync(ShiftBidActor actor);

		// Seniority list (Manage bids and seniority).
		Task<SeniorityListView> GetSeniorityListAsync(ShiftBidActor actor);
		Task<SeniorityMemberView> SaveSeniorityAsync(ShiftBidActor actor, SeniorityEditInput input);
		Task SaveSeniorityPolicyAsync(ShiftBidActor actor, SeniorityPolicyInput input);
		Task<SeniorityRankView> SaveRankAsync(ShiftBidActor actor, RankInput input);
		Task DeleteRankAsync(ShiftBidActor actor, int rankId);

		// Rounds (Manage bids and seniority).
		Task<List<BidRoundSummaryView>> GetRoundsAsync(ShiftBidActor actor, bool includeFinished = true);
		Task<BidRoundView> GetRoundAsync(ShiftBidActor actor, string roundId);
		Task<WorkforceBidRound> SaveRoundAsync(ShiftBidActor actor, BidRoundInput input);
		Task DeleteDraftAsync(ShiftBidActor actor, string roundId);

		/// <summary>Fixes the bidders and their order; opens at once (turns start) or schedules for <c>OpensOn</c>.</summary>
		Task<WorkforceBidRound> OpenRoundAsync(ShiftBidActor actor, string roundId);
		Task<WorkforceBidRound> PauseRoundAsync(ShiftBidActor actor, string roundId);
		Task<WorkforceBidRound> ResumeRoundAsync(ShiftBidActor actor, string roundId);

		/// <summary>Closes a live round: every bidder still waiting or on turn is skipped with reason RoundClosed.</summary>
		Task<WorkforceBidRound> CloseRoundAsync(ShiftBidActor actor, string roundId);
		Task<WorkforceBidRound> CancelRoundAsync(ShiftBidActor actor, string roundId);
		Task<BidderView> SkipBidderAsync(ShiftBidActor actor, string roundId, string bidderId);
		Task<BidderView> ExtendTurnAsync(ShiftBidActor actor, string roundId, string bidderId, int minutes);

		/// <summary>Voids a pick: a compensating ledger row; what it applied is undone. While the round is live (running or paused) a bidder who had
		/// finished gets a turn again at the end of their lane; in a closed or cancelled round no further turn is given.</summary>
		Task<BidPickView> VoidPickAsync(ShiftBidActor actor, string roundId, string pickId);

		// Bidding (the bidder on their turn, or a manager on their behalf).
		Task<List<BidRoundSummaryView>> GetMyRoundsAsync(ShiftBidActor actor);
		Task<BidTurnView> GetTurnAsync(ShiftBidActor actor, string roundId);
		Task<BidPickResult> PickAsync(ShiftBidActor actor, BidPickInput input);

		/// <summary>Finishes the bidder's turn (fewer picks than allowed, or none).</summary>
		Task<BidderView> FinishTurnAsync(ShiftBidActor actor, string roundId, string onBehalfOfUserId = null);

		/// <summary>The worker pass (103): opens scheduled rounds, times out turns, starts the next turns, closes finished rounds. Licensed only.</summary>
		Task<ShiftBidSweepResult> SweepAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken = default);
	}
}
