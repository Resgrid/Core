using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.ShiftBids;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority for integrations and mobile clients (shifts-scheduling-modernization-plan.md §4.16, SM8): the module
	/// access, the member's own rounds and turn (pick or finish), the rounds a manager runs (set up, open, pause, resume, close, cancel; skip a
	/// bidder, extend a turn, void a pick, pick or finish on a bidder's behalf) and the seniority list (dates, list numbers, ranks, tie-breaks).
	/// <see cref="IShiftBidService"/> enforces the same gate as the web: 404 BidsUnavailable while Workforce.Pro or Workforce.Bids is off, 402
	/// WorkforceProRequired for writes after a lapse, 403 SeatRequired / PermissionRequired (Manage bids and seniority) for running rounds and
	/// editing seniority; any member placed in a round bids without either. Errors are ProblemDetails with the service's code in <c>code</c>
	/// (type <c>shift_bids_{code}</c>); SlotsFull also carries the full days (<c>fullDays</c>, local dates <c>yyyy-MM-dd</c>).
	/// Not the Business Ops contractor bids (<see cref="BidsController"/>).
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Department_View)]
	public class ShiftBidsController : V4AuthenticatedApiControllerbase, IAsyncActionFilter
	{
		private const int MaxUserAgentLength = 500;

		private readonly IShiftBidService _bids;

		public ShiftBidsController(IShiftBidService bids)
		{
			_bids = bids;
		}

		private ShiftBidActor Actor => new ShiftBidActor
		{
			DepartmentId = DepartmentId,
			UserId = UserId,
			IpAddress = RequestIp(),
			UserAgent = Truncate(NullIfEmpty(Request.Headers["User-Agent"].ToString()), MaxUserAgentLength)
		};

		private static string NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

		private static string Truncate(string value, int max) => value != null && value.Length > max ? value.Substring(0, max) : value;

		private string RequestIp()
		{
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; } // audit metadata only
		}

		private OkObjectResult Reply<T>(T data, int count = 1)
		{
			var result = new ShiftBidsApiResult<T> { Data = data, Status = ResponseHelper.Success, PageSize = count };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private static string RequiredId(string id) => string.IsNullOrWhiteSpace(id) ? throw new ShiftBidException(400, ShiftBidCodes.InvalidInput) : id;

		private static T Required<T>(T input) where T : class => input ?? throw new ShiftBidException(400, ShiftBidCodes.InvalidInput);

		/// <summary>A round's open and close times are UTC: an offset the client sent is honoured, a time without one is taken as UTC.</summary>
		private static DateTime? Utc(DateTime? value) =>
			value.HasValue && value.Value.Kind == DateTimeKind.Local ? value.Value.ToUniversalTime() : value;

		[NonAction]
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";
			if (!context.ModelState.IsValid) { context.Result = Failure(400, ShiftBidCodes.InvalidInput); return; }
			var executed = await next();
			if (executed.Exception is ShiftBidException ex)
			{
				executed.ExceptionHandled = true;
				executed.Result = Failure(ex.StatusCode, ex.Code, ex.FullDays);
			}
		}

		/// <summary>The service's status and code as ProblemDetails; SlotsFull carries the days that were full (local dates, yyyy-MM-dd).</summary>
		[NonAction]
		public static ObjectResult Failure(int status, string code, IReadOnlyList<DateTime> fullDays = null)
		{
			var problem = new ProblemDetails { Status = status, Type = "shift_bids_" + code, Title = code };
			problem.Extensions["code"] = code;
			if (string.Equals(code, ShiftBidCodes.SlotsFull, StringComparison.Ordinal) || (fullDays != null && fullDays.Count > 0))
				problem.Extensions["fullDays"] = (fullDays ?? Array.Empty<DateTime>()).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList();
			return new ObjectResult(problem) { StatusCode = status };
		}

		// ---------------------------------------------------------------- the member (bidding)

		/// <summary>What the member may see and do: offered, writable or read-only, seat, Manage bids and seniority.</summary>
		[HttpGet("GetAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<ShiftBidModuleAccess>>> GetAccess() => Reply(await _bids.GetAccessAsync(Actor));

		/// <summary>The rounds the member bids in (their turn first).</summary>
		[HttpGet("GetMyRounds")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<List<BidRoundSummaryView>>>> GetMyRounds()
		{
			var rounds = await _bids.GetMyRoundsAsync(Actor) ?? new List<BidRoundSummaryView>();
			return Reply(rounds, rounds.Count);
		}

		/// <summary>The member's own view of a round: their place, turn and picks, and what is still open to pick.</summary>
		[HttpGet("GetTurn/{roundId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<BidTurnView>>> GetTurn(string roundId) => Reply(await _bids.GetTurnAsync(Actor, RequiredId(roundId)));

		/// <summary>A pick on the member's turn, or (OnBehalfOfUserId) a manager's pick for a bidder. RequestId makes a resubmit return the first pick.</summary>
		[HttpPost("Pick")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<BidPickResult>>> Pick([FromBody] BidPickApiInput input) =>
			Reply(await _bids.PickAsync(Actor, new BidPickInput
			{
				RoundId = RequiredId(Required(input).RoundId),
				OptionId = NullIfEmpty(input.OptionId),
				StartDate = input.StartDate?.Date,
				EndDate = input.EndDate?.Date,
				OnBehalfOfUserId = NullIfEmpty(input.OnBehalfOfUserId),
				RequestId = NullIfEmpty(input.RequestId)
			}));

		/// <summary>Finishes the member's turn (fewer picks than allowed, or none), or (OnBehalfOfUserId) a bidder's turn for a manager.</summary>
		[HttpPost("FinishTurn")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<BidderView>>> FinishTurn([FromBody] BidTurnApiInput input) =>
			Reply(await _bids.FinishTurnAsync(Actor, RequiredId(Required(input).RoundId), NullIfEmpty(input.OnBehalfOfUserId)));

		// ---------------------------------------------------------------- rounds (Manage bids and seniority)

		/// <summary>The department's rounds; closed and cancelled ones unless <paramref name="includeFinished"/> is false.</summary>
		[HttpGet("GetRounds")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<List<BidRoundSummaryView>>>> GetRounds(bool includeFinished = true)
		{
			var rounds = await _bids.GetRoundsAsync(Actor, includeFinished) ?? new List<BidRoundSummaryView>();
			return Reply(rounds, rounds.Count);
		}

		/// <summary>A round with its options, bidders (in order; a draft previews the order) and the pick ledger.</summary>
		[HttpGet("GetRound/{roundId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<BidRoundView>>> GetRound(string roundId) => Reply(await _bids.GetRoundAsync(Actor, RequiredId(roundId)));

		/// <summary>Creates (RoundId empty) or changes a round: drafts take everything; scheduled or live rounds only the name, deadline, turn length
		/// and notify. OpensOn and ClosesOn are UTC; PeriodStart, PeriodEnd and ApplyFrom are department-local dates.</summary>
		[HttpPost("SaveRound")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<WorkforceBidRound>>> SaveRound([FromBody] BidRoundInput input)
		{
			Required(input);
			input.RoundId = NullIfEmpty(input.RoundId);
			input.OpensOn = Utc(input.OpensOn);
			input.ClosesOn = Utc(input.ClosesOn);
			input.PeriodStart = input.PeriodStart?.Date;
			input.PeriodEnd = input.PeriodEnd?.Date;
			input.ApplyFrom = input.ApplyFrom?.Date;
			input.AudienceIds = input.AudienceIds ?? new List<int>();
			input.Options = (input.Options ?? new List<BidOptionInput>()).Where(o => o != null).ToList();
			return Reply(await _bids.SaveRoundAsync(Actor, input));
		}

		/// <summary>Deletes a draft round (409 NotDraft once it has opened or been scheduled).</summary>
		[HttpPost("DeleteDraft/{roundId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<bool>>> DeleteDraft(string roundId)
		{
			await _bids.DeleteDraftAsync(Actor, RequiredId(roundId));
			return Reply(true);
		}

		/// <summary>Fixes the bidders and their order; opens at once (turns start) or schedules for OpensOn.</summary>
		[HttpPost("OpenRound/{roundId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<WorkforceBidRound>>> OpenRound(string roundId) => Reply(await _bids.OpenRoundAsync(Actor, RequiredId(roundId)));

		/// <summary>Pauses a running round (turn clocks stop).</summary>
		[HttpPost("PauseRound/{roundId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<WorkforceBidRound>>> PauseRound(string roundId) => Reply(await _bids.PauseRoundAsync(Actor, RequiredId(roundId)));

		/// <summary>Resumes a paused round (turns on the clock are extended by the pause).</summary>
		[HttpPost("ResumeRound/{roundId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<WorkforceBidRound>>> ResumeRound(string roundId) => Reply(await _bids.ResumeRoundAsync(Actor, RequiredId(roundId)));

		/// <summary>Closes a live round: every bidder still waiting or on turn is skipped with reason RoundClosed.</summary>
		[HttpPost("CloseRound/{roundId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<WorkforceBidRound>>> CloseRound(string roundId) => Reply(await _bids.CloseRoundAsync(Actor, RequiredId(roundId)));

		/// <summary>Cancels a round.</summary>
		[HttpPost("CancelRound/{roundId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<WorkforceBidRound>>> CancelRound(string roundId) => Reply(await _bids.CancelRoundAsync(Actor, RequiredId(roundId)));

		/// <summary>Skips a bidder in a live round.</summary>
		[HttpPost("SkipBidder")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<BidderView>>> SkipBidder([FromBody] BidBidderApiInput input) =>
			Reply(await _bids.SkipBidderAsync(Actor, RequiredId(Required(input).RoundId), RequiredId(input.BidderId)));

		/// <summary>Extends a bidder's turn by Minutes (never past the round's close).</summary>
		[HttpPost("ExtendTurn")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<BidderView>>> ExtendTurn([FromBody] BidExtendApiInput input) =>
			Reply(await _bids.ExtendTurnAsync(Actor, RequiredId(Required(input).RoundId), RequiredId(input.BidderId),
				input.Minutes ?? throw new ShiftBidException(400, ShiftBidCodes.InvalidInput)));

		/// <summary>Voids a pick: what it applied is undone. While the round is live (running or paused) a bidder who had finished gets a turn again at the
		/// end of their lane; a bidder still waiting or on turn keeps their place. Voiding a pick in a closed or cancelled round gives no further turn.</summary>
		[HttpPost("VoidPick")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<BidPickView>>> VoidPick([FromBody] BidVoidApiInput input) =>
			Reply(await _bids.VoidPickAsync(Actor, RequiredId(Required(input).RoundId), RequiredId(input.PickId)));

		// ---------------------------------------------------------------- seniority (Manage bids and seniority)

		/// <summary>The seniority list: members most senior first, the ranks and their order, the default and the tie-breaks.</summary>
		[HttpGet("GetSeniority")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<SeniorityListView>>> GetSeniority() => Reply(await _bids.GetSeniorityListAsync(Actor));

		/// <summary>A member's seniority date (a department-local date; null uses the default), list number and rank (null or 0 clears it).</summary>
		[HttpPost("SaveSeniority")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<SeniorityMemberView>>> SaveSeniority([FromBody] SeniorityEditInput input)
		{
			RequiredId(Required(input).UserId);
			input.RankId = input.RankId > 0 ? input.RankId : null;
			input.SeniorityDate = input.SeniorityDate?.Date;
			return Reply(await _bids.SaveSeniorityAsync(Actor, input));
		}

		/// <summary>The department's seniority default (Business Ops employment start) and tie-breaks.</summary>
		[HttpPost("SaveSeniorityPolicy")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<bool>>> SaveSeniorityPolicy([FromBody] SeniorityPolicyInput input)
		{
			Required(input);
			input.TieBreaks = input.TieBreaks ?? new List<SeniorityTieBreaks>();
			await _bids.SaveSeniorityPolicyAsync(Actor, input);
			return Reply(true);
		}

		/// <summary>Creates (RankId empty) or changes a rank and its order (lower first: 1 is the highest rank).</summary>
		[HttpPost("SaveRank")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<SeniorityRankView>>> SaveRank([FromBody] RankInput input)
		{
			Required(input);
			input.RankId = input.RankId > 0 ? input.RankId : null;
			return Reply(await _bids.SaveRankAsync(Actor, input));
		}

		/// <summary>Deletes a rank (the members holding it lose it first).</summary>
		[HttpPost("DeleteRank/{rankId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftBidsApiResult<bool>>> DeleteRank(int rankId)
		{
			await _bids.DeleteRankAsync(Actor, rankId);
			return Reply(true);
		}
	}
}
