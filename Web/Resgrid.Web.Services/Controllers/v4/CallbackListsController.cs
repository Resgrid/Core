using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.CallbackLists;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Workforce Pro SM6 Hiring Assistant ranking lists for integrations and the apps (shifts plan §4.11, SM6): the lists, one list with its
	/// ranking now, presets and policy validation, saving, archiving, member tiers and exemptions, manual moves, resets and charge corrections,
	/// the charge ledger, snapshots and replay, the ledger chain check, the fill and equalization metrics, and each member's own picklist and
	/// offer history (Omni). <see cref="ICallbackListService"/> decides every right, as on the web: 404 unavailable while Workforce.Pro or
	/// Workforce.HiringAssistant is off; manager reads need Manage Callback Lists (156, department admins always) and stay readable after a
	/// lapse; writes answer 402 workforce_pro_required after a lapse and 403 seat_required / not_allowed. The member routes return the
	/// caller's own rows only. Refusals are ProblemDetails with the snake_case HiringErrors in <c>code</c> (policy errors in <c>errors</c> by
	/// CallbackPolicyErrors name). Ranked and posting campaigns, forced hire and batch offers are on the Vacancies controller.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class CallbackListsController : V4AuthenticatedApiControllerbase, IAsyncActionFilter
	{
		/// <summary>
		/// Shown wherever a preset (or a number from one) is offered, in the request's language (the CallbackLists LegalNotice text; English
		/// when the language has none).
		/// </summary>
		public static string PresetLegalNotice =>
			Resgrid.Localization.Areas.User.CallbackLists.CallbackListsText.Get("LegalNotice", System.Globalization.CultureInfo.CurrentUICulture);

		private const int MaxPage = 200;

		#region Members and Constructors
		private readonly ICallbackListService _lists;
		private readonly IHiringMetricsService _metrics;
		private readonly IShiftsService _shiftsService;
		private readonly IPersonnelRolesService _rolesService;
		private readonly IDepartmentGroupsService _groupsService;

		/// <summary>Workforce Pro SM6 ranking lists for the apps.</summary>
		public CallbackListsController(ICallbackListService lists, IHiringMetricsService metrics, IShiftsService shiftsService, IPersonnelRolesService rolesService,
			IDepartmentGroupsService groupsService)
		{
			_lists = lists;
			_metrics = metrics;
			_shiftsService = shiftsService;
			_rolesService = rolesService;
			_groupsService = groupsService;
		}
		#endregion Members and Constructors

		[NonAction]
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			// Positions, hours and charges are personal: never cached by a proxy or the client's HTTP cache.
			Response.Headers["Cache-Control"] = "no-store";
			if (!context.ModelState.IsValid)
			{
				context.Result = Failure(StatusCodes.Status400BadRequest, "invalid_input");
				return;
			}
			await next();
		}

		#region Access and lists

		/// <summary>What the caller may do with ranking lists (404 while the Hiring Assistant is not offered).</summary>
		[HttpGet("GetAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackListAccessData>>> GetAccess()
		{
			var access = await _lists.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.Offered)
				return Refuse(HiringErrors.Unavailable);
			return Reply(AccessData(access));
		}

		/// <summary>The department's lists by priority then name (archived ones too when asked), with member and exempt counts.</summary>
		[HttpGet("GetLists")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<List<CallbackListData>>>> GetLists(bool includeArchived = false)
		{
			var outcome = await _lists.GetListsAsync(DepartmentId, UserId, includeArchived);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			var data = (outcome.Value ?? new List<CallbackListSummary>()).Where(s => s?.List != null).Select(s => ListData(s.List, s.Policy, s)).ToList();
			return Reply(data, data.Count);
		}

		/// <summary>One list with its ranking now, exempt and ineligible members, the newest ledger rows, the chain status and the caller's access.</summary>
		[HttpGet("GetList")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackListDetailData>>> GetList(int callbackListId, CancellationToken cancellationToken)
		{
			var outcome = await _lists.GetListAsync(DepartmentId, callbackListId, UserId, cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			var detail = outcome.Value;
			if (detail?.List == null)
				return Refuse(HiringErrors.NotFound);
			return Reply(new CallbackListDetailData
			{
				List = ListData(detail.List, detail.Policy, null),
				Ranking = (detail.Ranking ?? new List<CallbackListLine>()).Select(LineData).ToList(),
				Others = (detail.Others ?? new List<CallbackListLine>()).Select(LineData).ToList(),
				Recent = (detail.Recent ?? new List<CallbackChargeView>()).Where(v => v?.Charge != null).Select(ChargeData).ToList(),
				Chain = ChainData(detail.Chain),
				PeriodStartedOn = detail.PeriodStartedOn,
				Access = detail.Access == null ? null : AccessData(detail.Access)
			});
		}

		/// <summary>The neutral presets a new list can start from, with the notice every preset shows (examples, not legal or contract advice).</summary>
		[HttpGet("GetPresets")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListPresetsResult>> GetPresets()
		{
			var refusal = await ViewerRefusalAsync();
			if (refusal != null)
				return refusal;
			var result = new CallbackListPresetsResult
			{
				Data = (_lists.GetPresets() ?? new List<CallbackListPreset>()).Where(p => p != null)
					.Select(p => new CallbackListPresetData { Key = p.Key, Policy = PolicyData(p.Policy) }).ToList(),
				LegalNotice = PresetLegalNotice
			};
			result.PageSize = result.Data.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>Validates a policy without saving it: every problem by CallbackPolicyErrors code and name (empty: it can be saved).</summary>
		[HttpPost("ValidatePolicy")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackPolicyValidationData>>> ValidatePolicy([FromBody] ValidateCallbackPolicyInput input)
		{
			var refusal = await ViewerRefusalAsync();
			if (refusal != null)
				return refusal;
			if (input?.Policy == null)
				return Failure(StatusCodes.Status400BadRequest, "invalid_input");
			var errors = (_lists.ValidatePolicy(ToPolicy(input.Policy), Math.Max(0, input.CallbackListId)) ?? new List<CallbackPolicyErrors>())
				.Where(e => e != CallbackPolicyErrors.None).Distinct().ToList();
			return Reply(new CallbackPolicyValidationData
			{
				Valid = errors.Count == 0,
				Errors = errors.Select(e => new CallbackPolicyErrorData { Code = (int)e, Name = e.ToString() }).ToList()
			});
		}

		/// <summary>
		/// Creates (CallbackListId 0) or edits a list: a new version; the policy is validated (400 invalid_policy with the codes in
		/// <c>errors</c>) and a stale Version is refused (409 conflict). A new list may start from a PresetKey instead of a policy.
		/// </summary>
		[HttpPost("SaveList")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status402PaymentRequired)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackListData>>> SaveList([FromBody] SaveCallbackListInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return Failure(StatusCodes.Status400BadRequest, "invalid_input");
			var outcome = await _lists.SaveListAsync(DepartmentId, new CallbackListInput
			{
				CallbackListId = Math.Max(0, input.CallbackListId),
				Version = input.Version,
				Name = input.Name,
				Priority = input.Priority,
				ShiftId = input.ShiftId,
				Policy = input.Policy == null ? null : ToPolicy(input.Policy),
				PresetKey = string.IsNullOrWhiteSpace(input.PresetKey) ? null : input.PresetKey.Trim()
			}, Actor(), cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			return Reply(ListData(outcome.Value, null, null));
		}

		/// <summary>Archives (Active false) or restores a list; archived lists rank nothing and are skipped in fallback chains.</summary>
		[HttpPost("SetActive")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status402PaymentRequired)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackListData>>> SetActive([FromBody] SetCallbackListActiveInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return Failure(StatusCodes.Status400BadRequest, "invalid_input");
			var outcome = await _lists.SetActiveAsync(DepartmentId, input.CallbackListId, input.Active, Actor(), cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			return Reply(ListData(outcome.Value, null, null));
		}

		/// <summary>Sets a member's tier (tiered call lists) and exemption with its reason code (CallbackExemptReasons).</summary>
		[HttpPost("SetMember")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status402PaymentRequired)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackListMemberData>>> SetMember([FromBody] SetCallbackListMemberInput input, CancellationToken cancellationToken)
		{
			if (input == null || string.IsNullOrWhiteSpace(input.UserId))
				return Failure(StatusCodes.Status400BadRequest, "invalid_input");
			var outcome = await _lists.SetMemberAsync(DepartmentId, input.CallbackListId, input.UserId, input.Tier, input.Exempt, input.ExemptReasonCode, Actor(),
				cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			var member = outcome.Value;
			return Reply(member == null ? null : new CallbackListMemberData
			{
				CallbackListMemberId = member.CallbackListMemberId,
				CallbackListId = member.CallbackListId,
				UserId = member.UserId,
				Tier = member.Tier,
				IsExempt = member.IsExempt,
				ExemptReasonCode = member.ExemptReasonCode
			});
		}

		/// <summary>Moves a member to a 1-based place on a rotating or static list with a reason code (CallbackOverrideReasons).</summary>
		[HttpPost("MoveMember")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status402PaymentRequired)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackChargeData>>> MoveMember([FromBody] MoveCallbackListMemberInput input, CancellationToken cancellationToken)
		{
			if (input == null || string.IsNullOrWhiteSpace(input.UserId))
				return Failure(StatusCodes.Status400BadRequest, "invalid_input");
			var outcome = await _lists.MoveMemberAsync(DepartmentId, input.CallbackListId, input.UserId, input.Position, input.ReasonCode, Actor(), cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			return Reply(ChargeData(outcome.Value));
		}

		/// <summary>Resets a list now: hours go to zero and the order is kept or re-seeded by the policy (a snapshot is taken first).</summary>
		[HttpPost("ResetList")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status402PaymentRequired)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackChargeData>>> ResetList([FromBody] ResetCallbackListInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return Failure(StatusCodes.Status400BadRequest, "invalid_input");
			var outcome = await _lists.ResetListAsync(DepartmentId, input.CallbackListId, Actor(), cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			return Reply(ChargeData(outcome.Value));
		}

		/// <summary>
		/// Corrects a ledger row with a compensating row: void it, or adjust its hours, with a reason code (CallbackCorrectionReasons). Never
		/// by the member the row charges (403 own_charge).
		/// </summary>
		[HttpPost("CorrectCharge")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status402PaymentRequired)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackChargeData>>> CorrectCharge([FromBody] CorrectCallbackChargeInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return Failure(StatusCodes.Status400BadRequest, "invalid_input");
			var outcome = await _lists.CorrectChargeAsync(DepartmentId, input.CallbackListChargeId, input.Void, input.HoursDelta, input.ReasonCode, Actor(), cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			return Reply(ChargeData(outcome.Value));
		}

		/// <summary>A list's ledger rows, newest first (optionally one member's), with names and whether each was corrected or voided.</summary>
		[HttpGet("GetCharges")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<List<CallbackChargeData>>>> GetCharges(int callbackListId, string memberUserId = null, int skip = 0, int take = 50)
		{
			var outcome = await _lists.GetChargesAsync(DepartmentId, callbackListId, UserId, string.IsNullOrWhiteSpace(memberUserId) ? null : memberUserId,
				Math.Max(0, skip), Math.Max(1, Math.Min(MaxPage, take)));
			if (!outcome.Succeeded)
				return Refuse(outcome);
			var data = (outcome.Value ?? new List<CallbackChargeView>()).Where(v => v?.Charge != null).Select(ChargeData).ToList();
			return Reply(data, data.Count);
		}

		#endregion Access and lists

		#region Snapshots, replay and the chain

		/// <summary>The list snapshots taken for one vacancy (campaign starts, posting awards and forced hires).</summary>
		[HttpGet("GetSnapshotsForVacancy")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<List<CallbackListSnapshotData>>>> GetSnapshotsForVacancy(int staffingVacancyId)
		{
			var outcome = await _lists.GetSnapshotsForVacancyAsync(DepartmentId, staffingVacancyId, UserId);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			var data = (outcome.Value ?? new List<CallbackListSnapshot>()).Where(s => s != null && s.DepartmentId == DepartmentId).Select(SnapshotData).ToList();
			return Reply(data, data.Count);
		}

		/// <summary>
		/// Replays a snapshot (a grievance check): the stored order re-ranked, whether its hash and the ledger agree, the campaign's ledger rows
		/// and the members above the winner with no recorded outcome (empty: fair).
		/// </summary>
		[HttpGet("Replay")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackReplayData>>> Replay(int callbackListSnapshotId, CancellationToken cancellationToken)
		{
			var outcome = await _lists.ReplayAsync(DepartmentId, callbackListSnapshotId, UserId, cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			var replay = outcome.Value;
			if (replay?.Snapshot == null)
				return Refuse(HiringErrors.NotFound);
			var lines = (replay.Lines ?? new List<CallbackListLine>()).Where(l => l != null).ToList();
			var names = lines.Where(l => !string.IsNullOrWhiteSpace(l.UserId)).GroupBy(l => l.UserId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
			return Reply(new CallbackReplayData
			{
				Snapshot = SnapshotData(replay.Snapshot),
				HashMatches = replay.Result?.HashMatches == true,
				OrderMatches = replay.Result?.OrderMatches == true,
				LedgerMatches = replay.Result?.LedgerMatches,
				IsIntact = replay.Result?.IsIntact == true,
				Mismatched = (replay.Result?.Mismatched ?? new List<string>()).ToList(),
				Policy = replay.Result?.Policy == null ? null : PolicyData(replay.Result.Policy),
				Lines = lines.Select(LineData).ToList(),
				Charges = (replay.Charges ?? new List<CallbackChargeView>()).Where(v => v?.Charge != null).Select(ChargeData).ToList(),
				Gaps = (replay.Gaps ?? new List<CallbackFairnessGap>()).Where(g => g != null).Select(g => new CallbackFairnessGapData
				{
					UserId = g.UserId,
					Name = g.UserId != null && names.TryGetValue(g.UserId, out var name) ? name : null,
					Position = g.Position
				}).ToList(),
				FilledByUserId = replay.FilledByUserId
			});
		}

		/// <summary>Verifies the department's whole charge ledger now against its checkpoint (and moves the checkpoint when intact).</summary>
		[HttpPost("VerifyChain")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackChainData>>> VerifyChain(CancellationToken cancellationToken)
		{
			var outcome = await _lists.VerifyChainAsync(DepartmentId, UserId, cancellationToken);
			if (!outcome.Succeeded)
				return Refuse(outcome);
			return Reply(ChainData(outcome.Value));
		}

		#endregion Snapshots, replay and the chain

		#region Metrics

		/// <summary>
		/// Fill metrics over a UTC window (default the last 90 days, at most 366): fill rate, time to fill, offers per fill, answers and hours
		/// offered and charged by rank, for one list or every list. Managers only (Manage Callback Lists).
		/// </summary>
		[HttpGet("GetFillMetrics")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<HiringFillMetricsData>>> GetFillMetrics(DateTime? fromUtc = null, DateTime? toUtc = null, int? callbackListId = null,
			CancellationToken cancellationToken = default)
		{
			// The metrics service is an actor-free system read: the list read right is checked here first.
			var refusal = await ViewerRefusalAsync();
			if (refusal != null)
				return refusal;
			var to = toUtc ?? DateTime.UtcNow;
			// A window end with no representable default start (90 days before it) is a bad window, not a server error.
			if (!fromUtc.HasValue && to < DateTime.MinValue.AddDays(DefaultMetricsDays))
				return Failure(StatusCodes.Status400BadRequest, "invalid_window");
			var from = fromUtc ?? to.AddDays(-DefaultMetricsDays);
			if (from >= to || (to - from).TotalDays > 366)
				return Failure(StatusCodes.Status400BadRequest, "invalid_window");
			var metrics = await _metrics.GetFillMetricsAsync(DepartmentId, from, to, callbackListId, cancellationToken);
			if (metrics == null)
				return Refuse(HiringErrors.NotFound);
			return Reply(new HiringFillMetricsData
			{
				FromUtc = metrics.FromUtc,
				ToUtc = metrics.ToUtc,
				CallbackListId = metrics.CallbackListId,
				Vacancies = metrics.Vacancies,
				Filled = metrics.Filled,
				FilledVoluntary = metrics.FilledVoluntary,
				FilledByPosting = metrics.FilledByPosting,
				ForcedHires = metrics.ForcedHires,
				Unfilled = metrics.Unfilled,
				FillRate = metrics.FillRate,
				MedianHoursToFill = metrics.MedianHoursToFill,
				OffersPerFill = metrics.OffersPerFill,
				Offers = metrics.Offers,
				Accepted = metrics.Accepted,
				Declined = metrics.Declined,
				NoAnswer = metrics.NoAnswer,
				ContactErrors = metrics.ContactErrors,
				Skipped = metrics.Skipped,
				Bypassed = metrics.Bypassed,
				MedianResponseMinutes = metrics.MedianResponseMinutes,
				ByRank = (metrics.ByRank ?? new List<HiringRankHours>()).Where(r => r != null).Select(r => new HiringRankHoursData
				{
					RankId = r.RankId,
					RankName = r.RankName,
					SortWeight = r.SortWeight,
					Members = r.Members,
					HoursOffered = r.HoursOffered,
					HoursCharged = r.HoursCharged
				}).ToList()
			});
		}

		/// <summary>
		/// Equalization of one list as of a moment (default now): each member's hours this period, the spread and standard deviation, members in
		/// the list's ranked order (exempt members last, position 0). Managers only. An as-of moment within two days of the calendar's ends is a
		/// 400 (invalid_date): the worked-hours window runs to the end of the as-of day in the department's time zone.
		/// </summary>
		[HttpGet("GetEqualization")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<CallbackEqualizationData>>> GetEqualization(int callbackListId, DateTime? asOfUtc = null,
			CancellationToken cancellationToken = default)
		{
			var refusal = await ViewerRefusalAsync();
			if (refusal != null)
				return refusal;
			if (asOfUtc.HasValue && !IsSupportedAsOf(asOfUtc.Value))
				return Failure(StatusCodes.Status400BadRequest, "invalid_date");
			var equalization = await _metrics.GetEqualizationAsync(DepartmentId, callbackListId, asOfUtc ?? DateTime.UtcNow, cancellationToken);
			if (equalization == null)
				return Refuse(HiringErrors.NotFound);
			return Reply(new CallbackEqualizationData
			{
				CallbackListId = equalization.CallbackListId,
				ListName = equalization.ListName,
				AsOfUtc = equalization.AsOfUtc,
				PeriodStartedOn = equalization.PeriodStartedOn,
				Members = (equalization.Members ?? new List<CallbackListLine>()).Where(l => l != null).Select(LineData).ToList(),
				Spread = equalization.Spread,
				StandardDeviation = equalization.StandardDeviation,
				Average = equalization.Average
			});
		}

		/// <summary>The default fill-metrics window, in days before its end.</summary>
		internal const int DefaultMetricsDays = 90;

		/// <summary>
		/// An as-of moment the equalization can read around: the department's local day and the day after it must exist, so the first and
		/// last two days of the calendar are refused (a time zone can move the local day by up to one).
		/// </summary>
		internal static bool IsSupportedAsOf(DateTime asOfUtc) =>
			asOfUtc >= DateTime.MinValue.AddDays(2) && asOfUtc <= DateTime.MaxValue.AddDays(-2);

		#endregion Metrics

		#region The member's own rows

		/// <summary>
		/// The caller's own place, tier, hours and ledger rows on every list they are on (the picklist). Never another member's place, hours or
		/// charges: RankedMembers is a count only. 404 while the Hiring Assistant is not offered.
		/// </summary>
		[HttpGet("GetMyLists")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<List<MyCallbackPositionData>>>> GetMyLists(CancellationToken cancellationToken)
		{
			if (!await OfferedAsync())
				return Refuse(HiringErrors.Unavailable);
			var positions = await _lists.GetMyListsAsync(DepartmentId, UserId, cancellationToken) ?? new List<MyCallbackPosition>();
			var data = positions.Where(p => p != null).Select(p =>
			{
				// Belt and braces: only the caller's own rows, whatever the service hands back.
				var own = (p.Charges ?? new List<CallbackListCharge>())
					.Where(c => c != null && c.DepartmentId == DepartmentId && c.CallbackListId == p.CallbackListId && Same(c.UserId, UserId)).ToList();
				return new MyCallbackPositionData
				{
					CallbackListId = p.CallbackListId,
					ListName = p.ListName,
					Style = p.Style,
					StyleName = Name<CallbackListStyles>(p.Style),
					FillKinds = p.FillKinds,
					Position = p.Position,
					RankedMembers = p.RankedMembers,
					Tier = p.Tier,
					Hours = p.Hours,
					IsExempt = p.IsExempt,
					PeriodStartedOn = p.PeriodStartedOn,
					Charges = own.Select(c => MyChargeData(c, own)).ToList()
				};
			}).ToList();
			return Reply(data, data.Count);
		}

		/// <summary>
		/// The caller's own past offers and forced hires on ranking lists (newest first, at most <paramref name="take"/>, 200 max), each with the
		/// list, the caller's own list place and the charge it was recorded with. 404 while the Hiring Assistant is not offered.
		/// </summary>
		[HttpGet("GetMyOfferHistory")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CallbackListsApiResult<List<MyOfferHistoryData>>>> GetMyOfferHistory(int take = 50)
		{
			if (!await OfferedAsync())
				return Refuse(HiringErrors.Unavailable);
			var items = (await _lists.GetMyOfferHistoryAsync(DepartmentId, UserId, Math.Max(1, Math.Min(MaxPage, take))) ?? new List<MyOfferHistoryItem>())
				.Where(i => i?.Charge != null && i.Charge.DepartmentId == DepartmentId && Same(i.Charge.UserId, UserId)).ToList();
			var lookups = items.Count > 0 ? await LookupsAsync() : Lookups.Empty;
			var data = items.Select(i =>
			{
				// The offer is shown only when it is the caller's own (never its token).
				var offer = i.Offer != null && i.Offer.DepartmentId == DepartmentId && Same(i.Offer.UserId, UserId) ? i.Offer : null;
				var vacancy = i.Vacancy != null && i.Vacancy.DepartmentId == DepartmentId ? i.Vacancy : null;
				return new MyOfferHistoryData
				{
					VacancyOfferId = offer?.VacancyOfferId,
					OfferStatus = offer?.Status,
					OfferStatusName = offer == null ? null : Name<VacancyOfferStatuses>(offer.Status),
					SentOn = offer?.SentOn,
					RespondedOn = offer?.RespondedOn,
					ListRank = offer?.ListRank,
					CallbackListId = i.Charge.CallbackListId,
					ListName = i.ListName,
					StaffingVacancyId = vacancy?.StaffingVacancyId ?? i.Charge.StaffingVacancyId,
					ShiftId = vacancy?.ShiftId,
					ShiftName = lookups.Shift(vacancy?.ShiftId),
					RoleId = vacancy?.RoleId,
					RoleName = lookups.Role(vacancy?.RoleId),
					DepartmentGroupId = vacancy?.DepartmentGroupId,
					GroupName = lookups.Group(vacancy?.DepartmentGroupId),
					StartsOnUtc = vacancy?.StartsOnUtc,
					EndsOnUtc = vacancy?.EndsOnUtc,
					CallbackListChargeId = i.Charge.CallbackListChargeId,
					ChargeKind = i.Charge.Kind,
					ChargeKindName = Name<CallbackChargeKinds>(i.Charge.Kind),
					ChargeHours = i.Charge.Hours,
					ChargeMoves = i.Charge.Moves,
					ChargeReasonCode = i.Charge.ReasonCode,
					ChargedOnUtc = i.Charge.OccurredUtc
				};
			}).ToList();
			return Reply(data, data.Count);
		}

		#endregion The member's own rows

		#region Helpers

		private VacancyActor Actor() => new VacancyActor(UserId,
			HttpContext?.Request == null ? null : IpAddressHelper.GetRequestIP(HttpContext.Request, true),
			HttpContext?.Request?.Headers["User-Agent"].ToString());

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		/// <summary>The department's offer only (no member read): Workforce.Pro and Workforce.HiringAssistant on.</summary>
		private async Task<bool> OfferedAsync() => (await _lists.GetAccessAsync(DepartmentId, null))?.Offered == true;

		/// <summary>The manager read right (offered and Manage Callback Lists); null to proceed, else the refusal.</summary>
		private async Task<ObjectResult> ViewerRefusalAsync()
		{
			var access = await _lists.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.Offered)
				return Refuse(HiringErrors.Unavailable);
			return access.HasPermission ? null : Refuse(HiringErrors.NotAllowed);
		}

		private OkObjectResult Reply<T>(T data, int count = 1)
		{
			var result = new CallbackListsApiResult<T> { Data = data, PageSize = count, Status = ResponseHelper.Success };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>The HTTP status a refusal maps to (the Workforce Pro convention: 404 not offered, 402 lapsed, 403 seat or permission).</summary>
		internal static int StatusFor(HiringErrors error)
		{
			switch (error)
			{
				case HiringErrors.Unavailable:
				case HiringErrors.NotFound:
					return StatusCodes.Status404NotFound;
				case HiringErrors.WorkforceProRequired:
					return StatusCodes.Status402PaymentRequired;
				case HiringErrors.SeatRequired:
				case HiringErrors.NotAllowed:
				case HiringErrors.OwnCharge:
					return StatusCodes.Status403Forbidden;
				case HiringErrors.Conflict:
				case HiringErrors.Inactive:
				case HiringErrors.NoCandidates:
					return StatusCodes.Status409Conflict;
				default:
					return StatusCodes.Status400BadRequest;
			}
		}

		private ObjectResult Refuse<T>(HiringOutcome<T> outcome) =>
			Refuse(outcome?.Error ?? HiringErrors.NotFound, outcome?.PolicyErrors, outcome?.VacancyError ?? VacancyErrors.None);

		private ObjectResult Refuse(HiringErrors error, IEnumerable<CallbackPolicyErrors> policyErrors = null, VacancyErrors vacancyError = VacancyErrors.None)
		{
			if (error == HiringErrors.None)
				error = HiringErrors.NotFound;
			var problem = Failure(StatusFor(error), VacanciesController.Code(error));
			var details = (ProblemDetails)problem.Value;
			var codes = (policyErrors ?? Enumerable.Empty<CallbackPolicyErrors>()).Where(e => e != CallbackPolicyErrors.None).Distinct().Select(e => e.ToString()).ToList();
			if (codes.Count > 0)
				details.Extensions["errors"] = codes;
			if (error == HiringErrors.Vacancy && vacancyError != VacancyErrors.None)
				details.Extensions["vacancyError"] = VacanciesController.Code(vacancyError);
			return problem;
		}

		/// <summary>A refusal as ProblemDetails with the snake_case code in <c>code</c>.</summary>
		[NonAction]
		public static ObjectResult Failure(int status, string code)
		{
			var problem = new ProblemDetails { Status = status, Type = "callback_lists_" + code, Title = code };
			problem.Extensions["code"] = code;
			return new ObjectResult(problem) { StatusCode = status };
		}

		private static string Name<T>(int value) where T : struct, Enum =>
			Enum.IsDefined(typeof(T), value) ? ((T)Enum.ToObject(typeof(T), value)).ToString() : value.ToString();

		private static CallbackListAccessData AccessData(CallbackListAccess access) => new CallbackListAccessData
		{
			Offered = access.Offered,
			Licensed = access.Licensed,
			IsReadOnly = access.IsReadOnly,
			IsMember = access.IsMember,
			IsDepartmentAdmin = access.IsDepartmentAdmin,
			HoldsSeat = access.HoldsSeat,
			HasPermission = access.HasPermission,
			CanManage = access.CanManage,
			CanView = access.CanView
		};

		internal static CallbackListPolicyData PolicyData(CallbackListPolicy p)
		{
			if (p == null)
				return null;
			return new CallbackListPolicyData
			{
				Style = p.Style,
				SeedSource = p.SeedSource,
				RankFirst = p.RankFirst,
				FillKinds = p.FillKinds,
				RoleIds = (p.RoleIds ?? new List<int>()).ToList(),
				GroupIds = (p.GroupIds ?? new List<int>()).ToList(),
				LaborClassKinds = (p.LaborClassKinds ?? new List<int>()).ToList(),
				ProbationDays = p.ProbationDays,
				UseTiers = p.UseTiers,
				HoursBasis = p.HoursBasis,
				MoveIf = p.MoveIf,
				AcceptedHours = p.AcceptedHours,
				DeclinedHours = p.DeclinedHours,
				NoAnswerHours = p.NoAnswerHours,
				ContactErrorHours = p.ContactErrorHours,
				ForcedHireHours = p.ForcedHireHours,
				ResetSchedule = p.ResetSchedule,
				ResetMonth = p.ResetMonth,
				ResetKeepsOrder = p.ResetKeepsOrder,
				NewMemberPlacement = p.NewMemberPlacement,
				Fallback = (p.Fallback ?? new List<CallbackFallbackStep>()).Where(f => f != null)
					.Select(f => new CallbackFallbackStepData { Kind = f.Kind, CallbackListId = f.CallbackListId }).ToList(),
				MandatoryListId = p.MandatoryListId,
				EscalationMode = p.EscalationMode,
				EscalationLeadHours = p.EscalationLeadHours,
				AutoStart = p.AutoStart,
				CampaignMode = p.CampaignMode,
				PostingMinutes = p.PostingMinutes
			};
		}

		internal static CallbackListPolicy ToPolicy(CallbackListPolicyData d) => new CallbackListPolicy
		{
			Style = d.Style,
			SeedSource = d.SeedSource,
			RankFirst = d.RankFirst,
			FillKinds = d.FillKinds,
			RoleIds = (d.RoleIds ?? new List<int>()).ToList(),
			GroupIds = (d.GroupIds ?? new List<int>()).ToList(),
			LaborClassKinds = (d.LaborClassKinds ?? new List<int>()).ToList(),
			ProbationDays = d.ProbationDays,
			UseTiers = d.UseTiers,
			HoursBasis = d.HoursBasis,
			MoveIf = d.MoveIf,
			AcceptedHours = d.AcceptedHours,
			DeclinedHours = d.DeclinedHours,
			NoAnswerHours = d.NoAnswerHours,
			ContactErrorHours = d.ContactErrorHours,
			ForcedHireHours = d.ForcedHireHours,
			ResetSchedule = d.ResetSchedule,
			ResetMonth = d.ResetMonth,
			ResetKeepsOrder = d.ResetKeepsOrder,
			NewMemberPlacement = d.NewMemberPlacement,
			Fallback = (d.Fallback ?? new List<CallbackFallbackStepData>()).Where(f => f != null)
				.Select(f => new CallbackFallbackStep { Kind = f.Kind, CallbackListId = f.CallbackListId }).ToList(),
			MandatoryListId = d.MandatoryListId,
			EscalationMode = d.EscalationMode,
			EscalationLeadHours = d.EscalationLeadHours,
			AutoStart = d.AutoStart,
			CampaignMode = d.CampaignMode,
			PostingMinutes = d.PostingMinutes
		};

		private static CallbackListData ListData(CallbackList list, CallbackListPolicy policy, CallbackListSummary summary)
		{
			if (list == null)
				return null;
			return new CallbackListData
			{
				CallbackListId = list.CallbackListId,
				Name = list.Name,
				Style = list.Style,
				StyleName = Name<CallbackListStyles>(list.Style),
				SeedSource = list.SeedSource,
				FillKinds = list.FillKinds,
				Priority = list.Priority,
				ShiftId = list.ShiftId,
				ShiftName = summary?.ShiftName,
				IsActive = list.IsActive,
				Version = list.Version,
				LastResetOn = list.LastResetOn,
				NextResetOnUtc = list.NextResetOnUtc,
				Members = summary?.Members ?? 0,
				Exempt = summary?.Exempt ?? 0,
				LastChargedOn = summary?.LastChargedOn,
				Policy = PolicyData(policy ?? CallbackListPolicy.FromJson(list.Policy)),
				CreatedOn = list.CreatedOn,
				UpdatedOn = list.UpdatedOn
			};
		}

		private static CallbackListLineData LineData(CallbackListLine line) => new CallbackListLineData
		{
			Position = line.Position,
			UserId = line.UserId,
			Name = line.Name,
			Tier = line.Tier,
			Hours = line.Hours,
			ChargedHours = line.ChargedHours,
			WorkedHours = line.WorkedHours,
			IsExempt = line.IsExempt,
			ExemptReasonCode = line.ExemptReasonCode,
			IsIneligible = line.IsIneligible,
			LastChargedOn = line.LastChargedOn,
			SeniorityDate = line.SeniorityDate,
			SeniorityPosition = line.SeniorityPosition,
			RankName = line.RankName
		};

		private static CallbackChargeData ChargeData(CallbackChargeView view)
		{
			var data = ChargeData(view.Charge);
			data.MemberName = view.MemberName;
			data.ActorName = view.ActorName;
			data.IsCorrected = view.IsCorrected;
			data.IsVoided = view.IsVoided;
			return data;
		}

		private static CallbackChargeData ChargeData(CallbackListCharge c)
		{
			if (c == null)
				return null;
			return new CallbackChargeData
			{
				CallbackListChargeId = c.CallbackListChargeId,
				Sequence = c.Sequence,
				CallbackListId = c.CallbackListId,
				ListVersion = c.ListVersion,
				UserId = c.UserId,
				Kind = c.Kind,
				KindName = Name<CallbackChargeKinds>(c.Kind),
				Moves = c.Moves,
				Hours = c.Hours,
				SortValue = c.SortValue,
				Flags = c.Flags,
				StaffingVacancyId = c.StaffingVacancyId,
				VacancyCampaignId = c.VacancyCampaignId,
				VacancyOfferId = c.VacancyOfferId,
				CallbackListSnapshotId = c.CallbackListSnapshotId,
				CorrectsChargeId = c.CorrectsChargeId,
				ReasonCode = c.ReasonCode,
				ActorUserId = c.ActorUserId,
				OccurredUtc = c.OccurredUtc,
				Hash = c.Hash
			};
		}

		/// <summary>One of the member's own rows; corrected / voided from the member's own correction rows (corrections carry the member).</summary>
		private static MyCallbackChargeData MyChargeData(CallbackListCharge c, List<CallbackListCharge> own)
		{
			var corrections = own.Where(r => r.Kind == (int)CallbackChargeKinds.Correction && r.CorrectsChargeId == c.CallbackListChargeId).ToList();
			return new MyCallbackChargeData
			{
				CallbackListChargeId = c.CallbackListChargeId,
				Kind = c.Kind,
				KindName = Name<CallbackChargeKinds>(c.Kind),
				Moves = c.Moves,
				Hours = c.Hours,
				Flags = c.Flags,
				StaffingVacancyId = c.StaffingVacancyId,
				VacancyOfferId = c.VacancyOfferId,
				CorrectsChargeId = c.CorrectsChargeId,
				ReasonCode = c.ReasonCode,
				OccurredUtc = c.OccurredUtc,
				IsCorrected = corrections.Count > 0,
				IsVoided = corrections.Any(r => (r.Flags & (int)CallbackChargeFlags.Void) != 0)
			};
		}

		private static CallbackChainData ChainData(CallbackChainStatus chain) => chain == null ? null : new CallbackChainData
		{
			Verified = chain.Verified,
			IsBroken = chain.IsBroken,
			BrokenAtSequence = chain.BrokenAtSequence,
			Sequence = chain.Sequence,
			VerifiedOn = chain.VerifiedOn,
			RowsChecked = chain.RowsChecked
		};

		private static CallbackListSnapshotData SnapshotData(CallbackListSnapshot s) => new CallbackListSnapshotData
		{
			CallbackListSnapshotId = s.CallbackListSnapshotId,
			CallbackListId = s.CallbackListId,
			ListVersion = s.ListVersion,
			Purpose = s.Purpose,
			PurposeName = Name<CallbackSnapshotPurposes>(s.Purpose),
			StaffingVacancyId = s.StaffingVacancyId,
			VacancyCampaignId = s.VacancyCampaignId,
			ChargeSequence = s.ChargeSequence,
			TakenOn = s.TakenOn,
			TakenByUserId = s.TakenByUserId,
			Hash = s.Hash
		};

		private async Task<Lookups> LookupsAsync()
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
			return lookups;
		}

		private sealed class Lookups
		{
			public static readonly Lookups Empty = new Lookups();

			public Dictionary<int, string> Shifts { get; } = new Dictionary<int, string>();

			public Dictionary<int, string> Roles { get; } = new Dictionary<int, string>();

			public Dictionary<int, string> Groups { get; } = new Dictionary<int, string>();

			public string Shift(int? id) => id.HasValue && Shifts.TryGetValue(id.Value, out var name) ? name : null;

			public string Role(int? id) => id.HasValue && Roles.TryGetValue(id.Value, out var name) ? name : null;

			public string Group(int? id) => id.HasValue && Groups.TryGetValue(id.Value, out var name) ? name : null;
		}

		#endregion Helpers
	}
}
