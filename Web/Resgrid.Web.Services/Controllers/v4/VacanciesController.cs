using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.Vacancies;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM5 vacancies and first-come callbacks for the apps (shifts plan §4.10): the vacancy board, one vacancy with its campaigns,
	/// offers and offer log, opening, cancelling and filling a vacancy by hand, the campaign preview, start and stop, and the member's own
	/// offers with the answer (by offer id, or by the token a "VO:{token}" push carried). Every action is 404 while the department's
	/// Shifts.Vacancies flag (or the Shifts module) is off; <see cref="IVacancyService"/> decides every right (Manage Shifts, group-scoped).
	/// Workforce Pro SM6 (shifts plan §4.11) adds ranked and posting campaigns (one vacancy or a multi-vacancy batch), forced hire and the
	/// member's batch offers. Starting a ranked or posting campaign and forced hire also need Workforce.HiringAssistant, the add-on in force
	/// and the caller's seat (forced hire also Manage Callback Lists), and answer a refusal in <c>Error</c> (snake_case HiringErrors, or
	/// VacancyErrors when the vacancy refused). A member's batch offers (GetBatchOffers) and the answer to any offer need only the vacancy
	/// gate above: an offer already sent stays answerable. The ranking lists themselves are on the CallbackLists controller.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class VacanciesController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private readonly IVacancyService _vacancies;
		private readonly IShiftsService _shiftsService;
		private readonly IPersonnelRolesService _rolesService;
		private readonly IDepartmentGroupsService _groupsService;
		private readonly IDepartmentsService _departmentsService;

		/// <summary>Shifts vacancies and callbacks for the apps.</summary>
		public VacanciesController(IVacancyService vacancies, IShiftsService shiftsService, IPersonnelRolesService rolesService,
			IDepartmentGroupsService groupsService, IDepartmentsService departmentsService)
		{
			_vacancies = vacancies;
			_shiftsService = shiftsService;
			_rolesService = rolesService;
			_groupsService = groupsService;
			_departmentsService = departmentsService;
		}
		#endregion Members and Constructors

		#region Vacancies

		/// <summary>
		/// The vacancies the caller manages (a group-locked manager sees their groups'), newest window first. Optional filters: status
		/// (VacancyStatuses), groupId, cause (VacancyCauses) and a from/to window (UTC).
		/// </summary>
		[HttpGet("GetVacancies")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetVacanciesResult>> GetVacancies(int? status = null, int? groupId = null, int? cause = null,
			DateTime? fromUtc = null, DateTime? toUtc = null)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var vacancies = await _vacancies.GetVacanciesAsync(DepartmentId, UserId, new VacancyFilter
			{
				Status = status,
				GroupId = groupId,
				Cause = cause,
				FromUtc = fromUtc,
				ToUtc = toUtc
			}) ?? new List<StaffingVacancy>();

			var lookups = await LookupsAsync();
			var result = new GetVacanciesResult { Data = vacancies.Select(v => ToVacancyData(v, lookups)).ToList() };
			return Reply(result, result.Data.Count);
		}

		/// <summary>One vacancy with its campaigns, offers (no tokens) and offer log, and the department chain status; 404 when not found or not the caller's to see.</summary>
		[HttpGet("GetVacancy")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetVacancyResult>> GetVacancy(int staffingVacancyId)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var detail = await _vacancies.GetVacancyAsync(DepartmentId, staffingVacancyId, UserId);
			if (detail?.Vacancy == null)
				return NotFound();

			var lookups = await LookupsAsync();
			var tampered = new HashSet<long>(detail.TamperedSequences ?? new List<long>());
			return Reply(new GetVacancyResult
			{
				Data = new VacancyDetailData
				{
					Vacancy = ToVacancyData(detail.Vacancy, lookups),
					Campaigns = (detail.Campaigns ?? new List<VacancyCampaign>()).Select(CampaignData).ToList(),
					Offers = (detail.Offers ?? new List<VacancyOffer>()).Select(o => new VacancyOfferData
					{
						VacancyOfferId = o.VacancyOfferId,
						VacancyCampaignId = o.VacancyCampaignId,
						UserId = o.UserId,
						Name = lookups.Person(o.UserId),
						Wave = o.Wave,
						ListPosition = o.ListPosition,
						Status = o.Status,
						StatusName = Name<VacancyOfferStatuses>(o.Status),
						SkipReason = o.SkipReason,
						SkipReasonName = Name<VacancySkipReasons>(o.SkipReason),
						ChannelsSent = o.ChannelsSent,
						SentOn = o.SentOn,
						ExpiresOn = o.ExpiresOn,
						RespondedOn = o.RespondedOn,
						ResponseChannel = o.ResponseChannel,
						CallbackListId = o.CallbackListId,
						CallbackListSnapshotId = o.CallbackListSnapshotId,
						ListRank = o.ListRank
					}).ToList(),
					Log = (detail.Log ?? new List<VacancyOfferEvent>()).Select(e => new VacancyOfferEventData
					{
						Sequence = e.Sequence,
						VacancyCampaignId = e.VacancyCampaignId,
						VacancyOfferId = e.VacancyOfferId,
						Action = e.Action,
						ActionName = Name<VacancyOfferActions>(e.Action),
						UserId = e.UserId,
						Name = lookups.Person(e.UserId),
						Channel = e.Channel,
						Wave = e.Wave,
						ListPosition = e.ListPosition,
						ReasonCode = e.ReasonCode,
						ActorUserId = e.ActorUserId,
						OccurredUtc = e.OccurredUtc,
						Hash = e.Hash,
						Tampered = tampered.Contains(e.Sequence)
					}).ToList(),
					Chain = detail.Chain == null ? null : new VacancyChainData
					{
						Verified = detail.Chain.Verified,
						IsBroken = detail.Chain.IsBroken,
						BrokenAtSequence = detail.Chain.BrokenAtSequence,
						Sequence = detail.Chain.Sequence,
						VerifiedOn = detail.Chain.VerifiedOn
					},
					CanManage = detail.CanManage
				}
			});
		}

		/// <summary>Opens a vacancy by hand: a shift day (and seat) or a window, a cause and who it replaces.</summary>
		[HttpPost("OpenVacancy")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<VacancyActionResult>> OpenVacancy([FromBody] OpenVacancyInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.OpenVacancyAsync(new VacancyOpenInput
			{
				DepartmentId = DepartmentId,
				ShiftDayId = input.ShiftDayId,
				ShiftPositionId = input.ShiftPositionId,
				RoleId = input.RoleId,
				DepartmentGroupId = input.DepartmentGroupId,
				StartsOnUtc = input.StartsOnUtc,
				EndsOnUtc = input.EndsOnUtc,
				Cause = input.Cause ?? (int)VacancyCauses.Understaffed,
				ReplacesUserId = input.ReplacesUserId
			}, Actor(), cancellationToken);
			return ActionReply(outcome.Error, outcome.LaborGate, outcome.Value?.StaffingVacancyId, outcome.Value?.VacancyCampaignId, outcome.Value?.Status);
		}

		/// <summary>Cancels an open vacancy with a reason code (VacancyReasonCodes); a running campaign stops and its open offers are withdrawn.</summary>
		[HttpPost("CancelVacancy")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<VacancyActionResult>> CancelVacancy([FromBody] VacancyReasonInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.CancelVacancyAsync(DepartmentId, input.StaffingVacancyId, (VacancyReasonCodes)input.ReasonCode, Actor(), cancellationToken);
			return ActionReply(outcome.Error, outcome.LaborGate, input.StaffingVacancyId, outcome.Value?.VacancyCampaignId, outcome.Value?.Status);
		}

		/// <summary>
		/// Fills an open vacancy by hand with a member and a reason code. A labor rule that needs a reason answers labor_rule_reason_required
		/// with NeedsReason and the findings (send LaborRuleReason to go ahead); a blocking rule answers labor_rule_blocked with the findings.
		/// </summary>
		[HttpPost("FillVacancy")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<VacancyActionResult>> FillVacancy([FromBody] FillVacancyInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.FillVacancyAsync(DepartmentId, input.StaffingVacancyId, input.UserId, (VacancyReasonCodes)input.ReasonCode,
				input.LaborRuleReason, Actor(), cancellationToken);
			return ActionReply(outcome.Error, outcome.LaborGate, input.StaffingVacancyId, outcome.Value?.VacancyCampaignId, outcome.Value?.Status);
		}

		#endregion Vacancies

		#region Campaigns

		/// <summary>What starting a campaign would do (no writes): candidates in order, skips with reasons, waves and SMS/voice counts against the caps.</summary>
		[HttpPost("PreviewCampaign")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<PreviewCampaignResult>> PreviewCampaign([FromBody] CampaignOptionsInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.PreviewCampaignAsync(DepartmentId, input.StaffingVacancyId, Options(input), UserId, cancellationToken);
			var success = outcome.Succeeded && outcome.Value != null;
			var result = new PreviewCampaignResult
			{
				Data = new PreviewCampaignResultData
				{
					Success = success,
					Error = success ? null : Code(outcome.Error == VacancyErrors.None ? VacancyErrors.NotFound : outcome.Error),
					Preview = success ? PreviewData(outcome.Value) : null
				},
				PageSize = 1,
				Status = success ? ResponseHelper.Success : ResponseHelper.Failure
			};
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>Starts a first-come campaign on the vacancy (offers snapshotted, wave 1 sent); options left null use the delivery policy.</summary>
		[HttpPost("StartCampaign")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<VacancyActionResult>> StartCampaign([FromBody] CampaignOptionsInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.StartCampaignAsync(DepartmentId, input.StaffingVacancyId, Options(input), Actor(), cancellationToken);
			return ActionReply(outcome.Error, outcome.LaborGate, input.StaffingVacancyId, outcome.Value?.VacancyCampaignId, outcome.Value?.Status);
		}

		/// <summary>Stops the vacancy's running campaign with a reason code; open offers are withdrawn and the vacancy is open again.</summary>
		[HttpPost("StopCampaign")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<VacancyActionResult>> StopCampaign([FromBody] VacancyReasonInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.StopCampaignAsync(DepartmentId, input.StaffingVacancyId, (VacancyReasonCodes)input.ReasonCode, Actor(), cancellationToken);
			return ActionReply(outcome.Error, outcome.LaborGate, input.StaffingVacancyId, outcome.Value?.VacancyCampaignId, outcome.Value?.Status);
		}

		#endregion Campaigns

		#region Member offers

		/// <summary>The caller's open offers with their vacancies, soonest seat first (with the caller's own token and "VO:" push code).</summary>
		[HttpGet("GetMyOffers")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetMyOffersResult>> GetMyOffers()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var result = new GetMyOffersResult { Data = await MyOffersDataAsync(await _vacancies.GetMyOffersAsync(DepartmentId, UserId)) };
			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// Workforce Pro SM6 multi-vacancy callbacks: the caller's own open offers of one batch (MyOfferData.BatchKey), soonest seat first: the
		/// seats to pick between. What an answer (RespondToOffer) does to the rest depends on the campaign mode:
		/// <list type="bullet">
		/// <item>ranked: accepting fills that seat and withdraws the caller's other seats of the batch (one seat per member);</item>
		/// <item>posting: accepting records a bid (outcome BidRecorded) and the other seats stay open, so the caller can bid on several; when
		/// bidding closes the first award to the caller withdraws the caller's other offers and bids of the batch;</item>
		/// <item>either mode: declining one declines the caller's unanswered seats of the batch and withdraws the caller's standing bids in it
		/// (one refusal, charged once).</item>
		/// </list>
		/// Only the vacancy gate applies (no Workforce.HiringAssistant, add-on or seat check), so offers already sent stay answerable.
		/// </summary>
		[HttpGet("GetBatchOffers")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetMyOffersResult>> GetBatchOffers(string batchKey)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (string.IsNullOrWhiteSpace(batchKey) || batchKey.Length > 64)
				return BadRequest("A batchKey is required.");
			var result = new GetMyOffersResult { Data = await MyOffersDataAsync(await _vacancies.GetBatchOffersAsync(DepartmentId, batchKey.Trim(), UserId)) };
			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// Answers one of the caller's offers: by VacancyOfferId, or by the token a "VO:{token}" push carried (the offer must be the caller's
		/// and still open). Accepting fills the seat when it is the first valid accept; on a Workforce Pro posting it records a bid
		/// (bid_recorded, a success: list order awards the seat when bidding closes). The outcome is snake_case OfferResponseOutcomes.
		/// </summary>
		[HttpPost("RespondToOffer")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RespondToOfferResult>> RespondToOffer([FromBody] RespondToOfferInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null || (!input.VacancyOfferId.HasValue && string.IsNullOrWhiteSpace(input.Token)))
				return BadRequest("A VacancyOfferId or a Token is required.");

			// The token path is owner-checked by the service: only the caller's own offer in this department answers.
			var response = input.VacancyOfferId.HasValue
				? await _vacancies.RespondAsync(DepartmentId, input.VacancyOfferId.Value, UserId, input.Accept, OutreachResponseChannels.Api, cancellationToken)
				: await _vacancies.RespondByTokenAsync(DepartmentId, input.Token, UserId, input.Accept, OutreachResponseChannels.Api, cancellationToken);
			var outcome = response?.Outcome ?? OfferResponseOutcomes.NotFound;
			// Workforce Pro SM6 posting: an accept records a bid (bid_recorded); the list order awards the seat when bidding closes.
			var answered = outcome == OfferResponseOutcomes.Filled || outcome == OfferResponseOutcomes.Declined || outcome == OfferResponseOutcomes.BidRecorded;
			var result = new RespondToOfferResult
			{
				Data = new OfferResponseData
				{
					Outcome = Code(outcome),
					StaffingVacancyId = response?.StaffingVacancyId,
					StartsOnUtc = response?.StartsOnUtc,
					EndsOnUtc = response?.EndsOnUtc,
					Label = response?.Label
				},
				PageSize = 1,
				Status = answered ? ResponseHelper.Success : ResponseHelper.Failure
			};
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		#endregion Member offers

		#region Workforce Pro SM6 ranked campaigns and forced hire

		/// <summary>
		/// What a ranked or posting start would do (no writes): the list and its fallback chain, the members in list order with their list
		/// place and wave, the skips with reasons (Exempt included), the posting close, and the delivery counts for the first vacancy.
		/// </summary>
		[HttpPost("PreviewRankedCampaign")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RankedPreviewResult>> PreviewRankedCampaign([FromBody] RankedCampaignInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.PreviewRankedCampaignAsync(RankedRequest(input), UserId, cancellationToken);
			var success = outcome != null && outcome.Succeeded && outcome.Value != null;
			var preview = success ? outcome.Value : null;
			var result = new RankedPreviewResult
			{
				Data = new RankedPreviewResultData
				{
					Success = success,
					Error = success ? null : HiringCode(outcome),
					Preview = preview == null ? null : new RankedCampaignPreviewData
					{
						List = ListRef(preview.List),
						Mode = preview.Mode,
						Chain = (preview.Chain ?? new List<CallbackList>()).Where(l => l != null).Select(ListRef).ToList(),
						Candidates = (preview.Candidates ?? new List<CampaignCandidate>()).Select(CandidateData).ToList(),
						Skipped = (preview.Skipped ?? new List<CampaignCandidate>()).Select(CandidateData).ToList(),
						PostingClosesOnUtc = preview.PostingClosesOnUtc,
						Delivery = preview.Delivery == null ? null : PreviewData(preview.Delivery),
						CanStart = preview.CanStart,
						Seats = (preview.Seats ?? new List<RankedSeatPreview>()).Where(s => s != null).Select(s => new RankedSeatPreviewData
						{
							StaffingVacancyId = s.StaffingVacancyId,
							Candidates = (s.Candidates ?? new List<CampaignCandidate>()).Select(CandidateData).ToList(),
							Skipped = (s.Skipped ?? new List<CampaignCandidate>()).Select(CandidateData).ToList()
						}).ToList()
					}
				},
				PageSize = 1,
				Status = success ? ResponseHelper.Success : ResponseHelper.Failure
			};
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>
		/// Starts a ranked (list order, wave by wave) or posting (members bid until the close; list order awards) campaign for one vacancy, or a
		/// batch of linked campaigns for several (each member hears once and picks a seat). Every list in the fallback chain is snapshotted.
		/// </summary>
		[HttpPost("StartRankedCampaign")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RankedCampaignResult>> StartRankedCampaign([FromBody] RankedCampaignInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.StartRankedCampaignAsync(RankedRequest(input), Actor(), cancellationToken);
			var success = outcome != null && outcome.Succeeded && outcome.Value != null;
			var campaigns = success ? outcome.Value.Where(c => c != null).ToList() : new List<VacancyCampaign>();
			var result = new RankedCampaignResult
			{
				Data = new RankedCampaignResultData
				{
					Success = success,
					Error = success ? null : HiringCode(outcome),
					Campaigns = campaigns.Select(CampaignData).ToList(),
					BatchKey = campaigns.Select(c => c.BatchKey).FirstOrDefault(k => !string.IsNullOrWhiteSpace(k))
				},
				PageSize = 1,
				Status = success ? ResponseHelper.Success : ResponseHelper.Failure
			};
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>What a forced hire would pick now (no writes): the mandatory list's next member who can sit in the seat, and who is passed over and why.</summary>
		[HttpPost("PreviewForcedHire")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<ForcedHireActionResult>> PreviewForcedHire([FromBody] ForcedHireInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.PreviewForcedHireAsync(ToForcedHireRequest(input), UserId, cancellationToken);
			return ForcedHireReply(outcome, input.StaffingVacancyId);
		}

		/// <summary>
		/// Forced hire (mandatory overtime, holdover order): fills the vacancy with the mandatory list's next member, or a chosen one with an
		/// override reason (members above are recorded Bypassed). Needs Manage Vacancies on the vacancy and Manage Callback Lists (not_allowed).
		/// A labor rule that needs a reason answers labor_rule_reason_required with NeedsReason and the findings (send LaborRuleReason to go
		/// ahead); a blocking rule answers labor_rule_blocked. With ExpectedUserId set and the list's pick now someone else, nobody is assigned
		/// and the answer is 409 with error conflict (preview again to see the new order).
		/// </summary>
		[HttpPost("ForceHire")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<ForcedHireActionResult>> ForceHire([FromBody] ForcedHireInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _vacancies.ForceHireAsync(ToForcedHireRequest(input), Actor(), cancellationToken);
			return ForcedHireReply(outcome, input.StaffingVacancyId);
		}

		#endregion Workforce Pro SM6 ranked campaigns and forced hire

		#region Helpers

		private async Task<bool> IsEnabledAsync() => await _vacancies.IsEnabledAsync(DepartmentId);

		private VacancyActor Actor() => new VacancyActor(UserId,
			HttpContext?.Request == null ? null : IpAddressHelper.GetRequestIP(HttpContext.Request, true),
			HttpContext?.Request?.Headers["User-Agent"].ToString());

		private static CampaignOptions Options(CampaignOptionsInput input) => new CampaignOptions
		{
			Channels = input.Channels,
			WaveSize = input.WaveSize,
			WaveMinutes = input.WaveMinutes,
			OfferMinutes = input.OfferMinutes,
			RespectQuietHours = input.RespectQuietHours,
			SmsCap = input.SmsCap,
			VoiceCap = input.VoiceCap
		};

		internal static string Code<T>(T value) where T : struct, Enum =>
			Regex.Replace(value.ToString(), "(?<!^)([A-Z])", "_$1").ToLowerInvariant();

		private static string Name<T>(int value) where T : struct, Enum =>
			Enum.IsDefined(typeof(T), value) ? ((T)Enum.ToObject(typeof(T), value)).ToString() : value.ToString();

		private static VacancyData ToVacancyData(StaffingVacancy v, Lookups lookups) => new VacancyData
		{
			StaffingVacancyId = v.StaffingVacancyId,
			ShiftId = v.ShiftId,
			ShiftName = lookups.Shift(v.ShiftId),
			ShiftDayId = v.ShiftDayId,
			ShiftPositionId = v.ShiftPositionId,
			RoleId = v.RoleId,
			RoleName = lookups.Role(v.RoleId),
			DepartmentGroupId = v.DepartmentGroupId,
			GroupName = lookups.Group(v.DepartmentGroupId),
			StartsOnUtc = v.StartsOnUtc,
			EndsOnUtc = v.EndsOnUtc,
			Cause = v.Cause,
			CauseName = Name<VacancyCauses>(v.Cause),
			Source = v.Source,
			SourceName = Name<VacancySources>(v.Source),
			Status = v.Status,
			StatusName = Name<VacancyStatuses>(v.Status),
			VacancyCampaignId = v.VacancyCampaignId,
			ReplacesUserId = v.ReplacesUserId,
			ReplacesName = lookups.Person(v.ReplacesUserId),
			FilledByUserId = v.FilledByUserId,
			FilledByName = lookups.Person(v.FilledByUserId),
			FilledVia = v.FilledVia,
			FilledOn = v.FilledOn,
			ReasonCode = v.ReasonCode,
			CreatedOn = v.CreatedOn
		};

		private static VacancyCampaignData CampaignData(VacancyCampaign c) => new VacancyCampaignData
		{
			VacancyCampaignId = c.VacancyCampaignId,
			StaffingVacancyId = c.StaffingVacancyId,
			Mode = c.Mode,
			Status = c.Status,
			StatusName = Name<VacancyCampaignStatuses>(c.Status),
			Channels = c.Channels,
			WaveSize = c.WaveSize,
			WaveMinutes = c.WaveMinutes,
			OfferMinutes = c.OfferMinutes,
			CurrentWave = c.CurrentWave,
			NextWaveOnUtc = c.NextWaveOnUtc,
			RespectQuietHours = c.RespectQuietHours,
			SmsCap = c.SmsCap,
			VoiceCap = c.VoiceCap,
			EstimatedSms = c.EstimatedSms,
			EstimatedVoice = c.EstimatedVoice,
			SmsSent = c.SmsSent,
			VoiceCalls = c.VoiceCalls,
			EmailsSent = c.EmailsSent,
			PushesSent = c.PushesSent,
			StartedOn = c.StartedOn,
			StartedByUserId = c.StartedByUserId,
			EndedOn = c.EndedOn,
			ReasonCode = c.ReasonCode,
			CallbackListId = c.CallbackListId,
			CallbackListSnapshotId = c.CallbackListSnapshotId,
			BatchKey = c.BatchKey,
			FillKind = c.FillKind,
			PostingClosesOnUtc = c.PostingClosesOnUtc
		};

		private static CampaignPreviewData PreviewData(CampaignPreview p) => new CampaignPreviewData
		{
			StaffingVacancyId = p.StaffingVacancyId,
			Channels = p.Channels,
			WaveSize = p.WaveSize,
			WaveMinutes = p.WaveMinutes,
			OfferMinutes = p.OfferMinutes,
			RespectQuietHours = p.RespectQuietHours,
			Waves = p.Waves,
			FirstWaveOnUtc = p.FirstWaveOnUtc,
			LastWaveOnUtc = p.LastWaveOnUtc,
			Candidates = (p.Candidates ?? new List<CampaignCandidate>()).Select(CandidateData).ToList(),
			Skipped = (p.Skipped ?? new List<CampaignCandidate>()).Select(CandidateData).ToList(),
			EstimatedPushes = p.EstimatedPushes,
			EstimatedSms = p.EstimatedSms,
			EstimatedVoice = p.EstimatedVoice,
			EstimatedEmails = p.EstimatedEmails,
			SmsCap = p.SmsCap,
			VoiceCap = p.VoiceCap,
			MonthlySmsRemaining = p.MonthlySmsRemaining,
			MonthlyVoiceRemaining = p.MonthlyVoiceRemaining,
			QuietNow = p.QuietNow,
			SmsCapped = p.SmsCapped,
			VoiceCapped = p.VoiceCapped
		};

		private static CampaignCandidateData CandidateData(CampaignCandidate c) => new CampaignCandidateData
		{
			UserId = c.UserId,
			Name = c.Name,
			ListPosition = c.ListPosition,
			Wave = c.Wave,
			SkipReason = (int)c.SkipReason,
			SkipReasonName = c.SkipReason.ToString(),
			ReachableChannels = c.ReachableChannels,
			Channels = c.Channels,
			AvailableWholeWindow = c.AvailableWholeWindow,
			InVacancyGroup = c.InVacancyGroup,
			LaborWarning = c.LaborWarning,
			CallbackListId = c.CallbackListId,
			ListRank = c.ListRank,
			Bypassed = c.Bypassed
		};

		/// <summary>The member's own offers as MyOfferData (owner-checked again), with the campaign's mode, batch and posting close.</summary>
		private async Task<List<MyOfferData>> MyOffersDataAsync(List<MyVacancyOffer> source)
		{
			var offers = (source ?? new List<MyVacancyOffer>())
				.Where(o => o?.Offer != null && o.Vacancy != null && o.Offer.DepartmentId == DepartmentId &&
				            string.Equals(o.Offer.UserId, UserId, StringComparison.OrdinalIgnoreCase))
				.ToList();
			if (offers.Count == 0)
				return new List<MyOfferData>();
			var lookups = await LookupsAsync(people: false);
			// The member's view of a campaign: its mode, batch and posting close only.
			return offers.Select(o =>
			{
				var campaign = o.Campaign != null && o.Campaign.DepartmentId == DepartmentId ? o.Campaign : null;
				return new MyOfferData
				{
					VacancyOfferId = o.Offer.VacancyOfferId,
					StaffingVacancyId = o.Vacancy.StaffingVacancyId,
					Token = o.Offer.Token,
					PushCode = VacancyOffer.PushCodePrefix + o.Offer.Token,
					SentOn = o.Offer.SentOn,
					ExpiresOn = o.Offer.ExpiresOn,
					ShiftId = o.Vacancy.ShiftId,
					ShiftName = lookups.Shift(o.Vacancy.ShiftId),
					ShiftDayId = o.Vacancy.ShiftDayId,
					ShiftPositionId = o.Vacancy.ShiftPositionId,
					RoleId = o.Vacancy.RoleId,
					RoleName = lookups.Role(o.Vacancy.RoleId),
					DepartmentGroupId = o.Vacancy.DepartmentGroupId,
					GroupName = lookups.Group(o.Vacancy.DepartmentGroupId),
					StartsOnUtc = o.Vacancy.StartsOnUtc,
					EndsOnUtc = o.Vacancy.EndsOnUtc,
					Cause = o.Vacancy.Cause,
					Status = o.Offer.Status,
					Mode = campaign?.Mode ?? (int)VacancyCampaignModes.FirstValidAccept,
					BatchKey = string.IsNullOrWhiteSpace(campaign?.BatchKey) ? null : campaign.BatchKey,
					PostingClosesOnUtc = campaign?.PostingClosesOnUtc,
					ListRank = o.Offer.ListRank
				};
			}).ToList();
		}

		private RankedCampaignRequest RankedRequest(RankedCampaignInput input) => new RankedCampaignRequest
		{
			DepartmentId = DepartmentId,
			StaffingVacancyIds = (input.StaffingVacancyIds ?? new List<int>()).ToList(),
			CallbackListId = input.CallbackListId,
			Mode = input.Mode,
			FillKind = input.FillKind,
			PostingMinutes = input.PostingMinutes,
			Options = new CampaignOptions
			{
				Channels = input.Channels,
				WaveSize = input.WaveSize,
				WaveMinutes = input.WaveMinutes,
				OfferMinutes = input.OfferMinutes,
				RespectQuietHours = input.RespectQuietHours,
				SmsCap = input.SmsCap,
				VoiceCap = input.VoiceCap
			}
		};

		private ForcedHireRequest ToForcedHireRequest(ForcedHireInput input) => new ForcedHireRequest
		{
			DepartmentId = DepartmentId,
			StaffingVacancyId = input.StaffingVacancyId,
			CallbackListId = input.CallbackListId,
			ChosenUserId = string.IsNullOrWhiteSpace(input.ChosenUserId) ? null : input.ChosenUserId,
			OverrideReason = input.OverrideReason,
			LaborRuleReason = string.IsNullOrWhiteSpace(input.LaborRuleReason) ? null : input.LaborRuleReason,
			IsHoldover = input.IsHoldover,
			ExpectedUserId = string.IsNullOrWhiteSpace(input.ExpectedUserId) ? null : input.ExpectedUserId
		};

		/// <summary>A Hiring Assistant refusal's code: the vacancy's own error when the SM5 action refused, else the HiringErrors.</summary>
		private static string HiringCode<T>(HiringOutcome<T> outcome)
		{
			if (outcome == null)
				return Code(HiringErrors.NotFound);
			if (outcome.Error == HiringErrors.Vacancy && outcome.VacancyError != VacancyErrors.None)
				return Code(outcome.VacancyError);
			return Code(outcome.Error == HiringErrors.None ? HiringErrors.NotFound : outcome.Error);
		}

		private static CallbackListRefData ListRef(CallbackList list) => list == null ? null : new CallbackListRefData
		{
			CallbackListId = list.CallbackListId,
			Name = list.Name,
			Style = list.Style,
			FillKinds = list.FillKinds
		};

		private ActionResult<ForcedHireActionResult> ForcedHireReply(HiringOutcome<Resgrid.Model.Hiring.ForcedHireResult> outcome, int staffingVacancyId)
		{
			var success = outcome != null && outcome.Succeeded && outcome.Value != null;
			var value = success ? outcome.Value : null;
			var vacancyError = outcome?.Error == HiringErrors.Vacancy ? outcome.VacancyError : VacancyErrors.None;
			var labor = vacancyError == VacancyErrors.LaborRuleReasonRequired || vacancyError == VacancyErrors.LaborRuleBlocked;
			var result = new ForcedHireActionResult
			{
				Data = new ForcedHireResultData
				{
					Success = success,
					Error = success ? null : HiringCode(outcome),
					NeedsReason = vacancyError == VacancyErrors.LaborRuleReasonRequired,
					Findings = labor && outcome.LaborGate != null
						? LaborRulesController.FindingsData(outcome.LaborGate)
						: new List<Models.v4.LaborRules.LaborRuleFindingData>(),
					Result = value == null ? null : new ForcedHireData
					{
						StaffingVacancyId = value.Vacancy?.StaffingVacancyId ?? staffingVacancyId,
						Status = value.Vacancy?.Status,
						UserId = value.UserId,
						Name = value.Name,
						ListPosition = value.ListPosition,
						CallbackListId = value.CallbackListId > 0 ? value.CallbackListId : value.Snapshot?.CallbackListId,
						CallbackListSnapshotId = value.Snapshot?.CallbackListSnapshotId,
						PassedOver = (value.PassedOver ?? new List<CampaignCandidate>()).Where(c => c != null).Select(CandidateData).ToList()
					}
				},
				PageSize = 1,
				Status = success ? ResponseHelper.Success : ResponseHelper.Failure
			};
			ResponseHelper.PopulateV4ResponseData(result);
			// The list's pick changed since the preview the manager confirmed (ExpectedUserId): the same body, with 409.
			if (!success && outcome?.Error == HiringErrors.Conflict)
				return StatusCode(StatusCodes.Status409Conflict, result);
			return Ok(result);
		}

		private ActionResult<VacancyActionResult> ActionReply(VacancyErrors error, LaborRuleGate gate, int? staffingVacancyId, int? campaignId, int? status)
		{
			var success = error == VacancyErrors.None;
			var labor = error == VacancyErrors.LaborRuleReasonRequired || error == VacancyErrors.LaborRuleBlocked;
			var data = new VacancyActionResultData
			{
				Success = success,
				Error = success ? null : Code(error),
				StaffingVacancyId = staffingVacancyId,
				VacancyCampaignId = success ? campaignId : null,
				Status = success ? status : null,
				NeedsReason = error == VacancyErrors.LaborRuleReasonRequired,
				Findings = labor || (success && gate != null) ? LaborRulesController.FindingsData(gate) : new List<Models.v4.LaborRules.LaborRuleFindingData>()
			};

			var result = new VacancyActionResult { Data = data, PageSize = 1, Status = success ? ResponseHelper.Success : ResponseHelper.Failure };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private OkObjectResult Reply<T>(T result, int count = 1) where T : StandardApiResponseV4Base
		{
			result.PageSize = count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private async Task<Lookups> LookupsAsync(bool people = true)
		{
			var lookups = new Lookups();
			foreach (var shift in await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>())
				if (shift != null)
					lookups.Shifts[shift.ShiftId] = shift.Name;
			foreach (var role in await _rolesService.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>())
				if (role != null)
					lookups.Roles[role.PersonnelRoleId] = role.Name;
			foreach (var group in await _groupsService.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				if (group != null)
					lookups.Groups[group.DepartmentGroupId] = group.Name;
			if (people)
				foreach (var name in await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
					if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
						lookups.People.TryAdd(name.UserId, name.Name);
			return lookups;
		}

		private sealed class Lookups
		{
			public static readonly Lookups Empty = new Lookups();

			public Dictionary<int, string> Shifts { get; } = new Dictionary<int, string>();

			public Dictionary<int, string> Roles { get; } = new Dictionary<int, string>();

			public Dictionary<int, string> Groups { get; } = new Dictionary<int, string>();

			public Dictionary<string, string> People { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			public string Shift(int? id) => id.HasValue && Shifts.TryGetValue(id.Value, out var name) ? name : null;

			public string Role(int? id) => id.HasValue && Roles.TryGetValue(id.Value, out var name) ? name : null;

			public string Group(int? id) => id.HasValue && Groups.TryGetValue(id.Value, out var name) ? name : null;

			public string Person(string userId) => !string.IsNullOrWhiteSpace(userId) && People.TryGetValue(userId, out var name) ? name : null;
		}

		#endregion Helpers
	}
}
