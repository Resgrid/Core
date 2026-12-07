using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.TimePay;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Workforce Pro SM7 time and pay for integrations and mobile clients (shifts-scheduling-modernization-plan.md §4.7-§4.17): the module
	/// access, the member's own timecard and any card in the caller's scope, the period board, sign-off and approval, manual lines, the time
	/// clock and corrections, leave balances, payroll export batches and their files, the labor cost report and the pay setup. The service
	/// enforces the same gate as the web: 404 PayUnavailable while Workforce.Pro or Workforce.Timecards is off, 402 WorkforceProRequired for
	/// writes after a lapse, 403 SeatRequired / PermissionRequired. Notes and pay amounts are protected (revealed only with the protected-data
	/// grant header; money only for the member themself and pay setup managers). Errors are ProblemDetails with the service's code in
	/// <c>code</c>. "Resgrid calculates; your department confirms": every figure is a calculation for the department to review.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Department_View)]
	public class TimePayController : V4AuthenticatedApiControllerbase, IAsyncActionFilter
	{
		private readonly IWorkforcePayService _pay;

		public TimePayController(IWorkforcePayService pay)
		{
			_pay = pay;
		}

		private WorkforcePayActor Actor => new WorkforcePayActor
		{
			DepartmentId = DepartmentId,
			UserId = UserId,
			GrantToken = NullIfEmpty(Request.Headers[DataProtectionController.GrantHeader].ToString()),
			IpAddress = RequestIp(),
			UserAgent = NullIfEmpty(Request.Headers["User-Agent"].ToString())
		};

		private static string NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

		private string RequestIp()
		{
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; } // audit metadata only
		}

		private OkObjectResult Reply<T>(T data, int count = 1)
		{
			var result = new TimePayApiResult<T> { Data = data, Status = ResponseHelper.Success, PageSize = count };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private static string RequiredId(string id) => string.IsNullOrWhiteSpace(id) ? throw new WorkforcePayException(400, "InvalidInput") : id;

		private static T Required<T>(T input) where T : class => input ?? throw new WorkforcePayException(400, "InvalidInput");

		private static int RequiredRevision(TimecardCommandApiInput input) => Required(input).Revision ?? throw new WorkforcePayException(400, "InvalidInput");

		/// <summary>An omitted period date would bind as DateTime.MinValue and reach the period calculator; it is refused instead.</summary>
		private static DateTime RequiredDate(DateTime? date) => date ?? throw new WorkforcePayException(400, "InvalidInput");

		/// <summary>Where a punch came from: a correction is always the supervisor's; the member's own punch is Mobile when the Resgrid apps say so,
		/// otherwise Api (an integration cannot claim Web, Kiosk or Supervisor).</summary>
		private static int PunchSource(bool correction, int? requested) =>
			correction ? (int)TimePunchSources.Supervisor : requested == (int)TimePunchSources.Mobile ? (int)TimePunchSources.Mobile : (int)TimePunchSources.Api;

		[NonAction]
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";
			if (!context.ModelState.IsValid) { context.Result = Failure(400, "InvalidInput"); return; }
			var executed = await next();
			if (executed.Exception is WorkforcePayException ex)
			{
				executed.ExceptionHandled = true;
				executed.Result = Failure(ex.StatusCode, ex.Code, ex.Errors);
			}
		}

		/// <summary>The service's status and code (and validation codes) as ProblemDetails.</summary>
		[NonAction]
		public static ObjectResult Failure(int status, string code, IReadOnlyList<string> errors = null)
		{
			var problem = new ProblemDetails { Status = status, Type = "time_pay_" + code, Title = code };
			problem.Extensions["code"] = code;
			if (errors != null && errors.Count > 0) problem.Extensions["errors"] = errors;
			return new ObjectResult(problem) { StatusCode = status };
		}

		/// <summary>What the member may see and do: offered, writable or read-only, seat, the three pay permissions and the child flags.</summary>
		[HttpGet("GetAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforcePayModuleAccess>>> GetAccess() => Reply(await _pay.GetAccessAsync(Actor));

		/// <summary>The pay setup (pay codes, calendars, rule sets, banks, accrual rules, export profiles, presets).</summary>
		[HttpGet("GetSetup")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforcePaySetupView>>> GetSetup() => Reply(await _pay.GetSetupAsync(Actor));

		/// <summary>The member's own timecard for the period containing <paramref name="date"/> (department local; today when empty).</summary>
		[HttpGet("GetMyTimecard")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> GetMyTimecard(DateTime? date = null) => Reply(await _pay.GetMyTimecardAsync(Actor, date));

		/// <summary>A timecard in the caller's scope: totals, lines, pay lines, findings, history and the caller's action flags.</summary>
		[HttpGet("GetTimecard/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> GetTimecard(string id) => Reply(await _pay.GetTimecardAsync(Actor, RequiredId(id)));

		/// <summary>The period board: every seated member in the caller's scope with hours, findings and state.</summary>
		[HttpGet("GetBoard")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardBoardView>>> GetBoard(string payCalendarId = null, DateTime? date = null)
		{
			var board = await _pay.GetBoardAsync(Actor, NullIfEmpty(payCalendarId), date);
			return Reply(board, board.Rows.Count);
		}

		/// <summary>Builds or rebuilds every seated member's card for the period (approvers, pay setup managers, payroll exporters).</summary>
		[HttpPost("GenerateTimecards")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<int>>> GenerateTimecards([FromBody] TimecardPeriodApiInput input) =>
			Reply(await _pay.GenerateTimecardsAsync(Actor, NullIfEmpty(Required(input).PayCalendarId), RequiredDate(input.PeriodDate)));

		/// <summary>Rebuilds an open card from the roster, approved time off and punches.</summary>
		[HttpPost("RefreshTimecard/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> RefreshTimecard(string id) => Reply(await _pay.RefreshTimecardAsync(Actor, RequiredId(id)));

		/// <summary>Adds or changes a manual line (callback, holdover, stipend, training, call response, adjustment).</summary>
		[HttpPost("SaveEntry")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> SaveEntry([FromBody] TimeEntryApiInput input) =>
			Reply(await _pay.SaveEntryAsync(Actor, RequiredId(Required(input).TimecardId), Required(input.Entry)));

		/// <summary>Takes a line off an open card (kept for the record, not paid; a reason is required) or puts it back.</summary>
		[HttpPost("ExcludeEntry")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> ExcludeEntry([FromBody] TimeEntryExcludeApiInput input) =>
			Reply(await _pay.ExcludeEntryAsync(Actor, RequiredId(Required(input).TimecardId), RequiredId(input.EntryId), input.Excluded, input.Reason));

		/// <summary>The overtime hours the member takes as comp time (409 CompTimeUnavailable when the card's rule set has no comp time).</summary>
		[HttpPost("SetCompElection")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> SetCompElection([FromBody] CompElectionApiInput input) =>
			Reply(await _pay.SetCompElectionAsync(Actor, RequiredId(Required(input).TimecardId), input.Hours ?? throw new WorkforcePayException(400, "InvalidInput")));

		/// <summary>A supervisor overrides a compliance finding with a reason, so a card it blocked can be approved.</summary>
		[HttpPost("OverrideFinding")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> OverrideFinding([FromBody] FindingOverrideApiInput input) =>
			Reply(await _pay.OverrideFindingAsync(Actor, RequiredId(Required(input).TimecardId), RequiredId(input.FindingKey), input.Reason));

		/// <summary>The member signs their own card (Open to Submitted).</summary>
		[HttpPost("SubmitTimecard")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> SubmitTimecard([FromBody] TimecardCommandApiInput input) =>
			Reply(await _pay.SubmitTimecardAsync(Actor, RequiredId(Required(input).TimecardId), RequiredRevision(input)));

		/// <summary>A supervisor approves a card (never their own unless a department administrator).</summary>
		[HttpPost("ApproveTimecard")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> ApproveTimecard([FromBody] TimecardCommandApiInput input) =>
			Reply(await _pay.ApproveTimecardAsync(Actor, RequiredId(Required(input).TimecardId), RequiredRevision(input)));

		/// <summary>A supervisor returns a card to the member with a reason.</summary>
		[HttpPost("ReturnTimecard")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> ReturnTimecard([FromBody] TimecardCommandApiInput input) =>
			Reply(await _pay.ReturnTimecardAsync(Actor, RequiredId(Required(input).TimecardId), input.Reason, RequiredRevision(input)));

		/// <summary>Locks the approved cards of a period (posts their leave and comp time and publishes their hours to Business Ops costing).</summary>
		[HttpPost("LockPeriod")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<int>>> LockPeriod([FromBody] TimecardPeriodApiInput input) =>
			Reply(await _pay.LockPeriodAsync(Actor, NullIfEmpty(Required(input).PayCalendarId), RequiredDate(input.PeriodDate)));

		/// <summary>Reopens a locked card that was not exported, with a reason.</summary>
		[HttpPost("ReopenTimecard")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceTimecardDetailView>>> ReopenTimecard([FromBody] TimecardCommandApiInput input) =>
			Reply(await _pay.ReopenTimecardAsync(Actor, RequiredId(Required(input).TimecardId), input.Reason));

		/// <summary>The member's clock state and today's punches.</summary>
		[HttpGet("GetPunchStatus")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforcePunchStatus>>> GetPunchStatus() => Reply(await _pay.GetPunchStatusAsync(Actor));

		/// <summary>Clocks the member in or out, or (with UserId) records a supervisor's correction.</summary>
		[HttpPost("Punch")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforcePunchStatus>>> Punch([FromBody] PunchApiInput input)
		{
			Required(input);
			var correction = !string.IsNullOrWhiteSpace(input.UserId);
			// A correction without its time would be stamped now by the service; only a void stands without one.
			if (correction && !input.Void && !input.PunchedOnLocal.HasValue) throw new WorkforcePayException(400, "InvalidInput");
			return Reply(await _pay.PunchAsync(Actor, new WorkforcePunchInput
			{
				UserId = NullIfEmpty(input.UserId), Kind = input.Kind, PunchedOnLocal = correction ? input.PunchedOnLocal : null,
				Source = PunchSource(correction, input.Source),
				Latitude = input.Latitude, Longitude = input.Longitude, AccuracyMeters = input.AccuracyMeters,
				ReplacesPunchId = NullIfEmpty(input.ReplacesPunchId), Void = input.Void, Reason = input.Reason
			}));
		}

		/// <summary>A member's punches between two department-local dates (the caller's own, or a member in their scope; at most 62 days).</summary>
		[HttpGet("GetPunches")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<List<WorkforceTimePunch>>>> GetPunches(DateTime from, DateTime to, string userId = null)
		{
			var punches = await _pay.GetPunchesAsync(Actor, NullIfEmpty(userId) ?? UserId, from, to);
			return Reply(punches, punches.Count);
		}

		/// <summary>A member's leave and comp-time balances, and one bank's ledger when <paramref name="bankId"/> is given.</summary>
		[HttpGet("GetBalances")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceAccrualLedgerView>>> GetBalances(string userId = null, string bankId = null) =>
			Reply(await _pay.GetLedgerAsync(Actor, NullIfEmpty(userId) ?? UserId, NullIfEmpty(bankId)));

		/// <summary>The payroll export batches (newest first), optionally for one calendar.</summary>
		[HttpGet("GetExportBatches")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<List<WorkforcePayrollExportBatch>>>> GetExportBatches(string payCalendarId = null)
		{
			var batches = await _pay.GetExportBatchesAsync(Actor, NullIfEmpty(payCalendarId));
			return Reply(batches, batches.Count);
		}

		/// <summary>Previews a period's export in a profile's layout (counts, warnings and a sample).</summary>
		[HttpGet("PreviewExport")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforcePayrollExportPreview>>> PreviewExport(string profileId, string payCalendarId, DateTime periodDate) =>
			Reply(await _pay.PreviewExportAsync(Actor, RequiredId(profileId), NullIfEmpty(payCalendarId), periodDate));

		/// <summary>Writes an immutable export batch of the period's locked cards (marks them exported; a re-export supersedes the last batch).</summary>
		[HttpPost("CreateExportBatch")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforcePayrollExportBatch>>> CreateExportBatch([FromBody] ExportBatchApiInput input) =>
			Reply(await _pay.CreateExportBatchAsync(Actor, RequiredId(Required(input).ProfileId), NullIfEmpty(input.PayCalendarId), RequiredDate(input.PeriodDate)));

		/// <summary>A batch's file, checked against its stored checksum (every download is audited).</summary>
		[HttpGet("DownloadExportBatch/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<IActionResult> DownloadExportBatch(string id)
		{
			var file = await _pay.DownloadExportBatchAsync(Actor, RequiredId(id));
			Response.Headers["X-Resgrid-Checksum"] = file.Checksum ?? string.Empty;
			return File(file.Content, string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType, file.FileName);
		}

		/// <summary>Labor cost and overtime from the timecards of a range (at most 400 days), by member, group, paycode or costcenter.</summary>
		[HttpGet("GetLaborCost")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<TimePayApiResult<WorkforceLaborCostReport>>> GetLaborCost(DateTime from, DateTime to, string groupBy = "member") =>
			Reply(await _pay.GetLaborCostReportAsync(Actor, from, to, NullIfEmpty(groupBy) ?? "member"));
	}
}
