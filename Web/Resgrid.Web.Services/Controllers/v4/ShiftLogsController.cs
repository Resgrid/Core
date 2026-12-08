using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.ShiftLogs;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Workforce Pro SM12 Shift log and handover for Omni and integrations (shifts-scheduling-modernization-plan.md §11.6 "Omni: open my crew's
	/// log, add entries, acknowledge the handover"): the module access, the logs list, a log with its digest, entries and per-log action flags
	/// (<see cref="ShiftLogPermissions"/>), and each command. The service enforces the same gate as the web (§11.3): 404 ShiftLogUnavailable
	/// while Workforce.Pro or Workforce.ShiftLog is off, 402 WorkforceProRequired for writes after a lapse, 403 SeatRequired / CrewRequired /
	/// CrewLeadRequired / NextCrewRequired. Entry text and the handover summary are protected Records fields: revealed only when the request
	/// carries the protected-data grant. Errors are ProblemDetails with the service's stable code in <c>code</c>.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Department_View)]
	public class ShiftLogsController : V4AuthenticatedApiControllerbase, IAsyncActionFilter
	{
		private readonly IShiftLogService _logs;

		public ShiftLogsController(IShiftLogService logs)
		{
			_logs = logs;
		}

		private DepartmentTaskActor Actor => new DepartmentTaskActor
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
			var result = new ShiftLogsApiResult<T> { Data = data, Status = ResponseHelper.Success, PageSize = count };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private static string RequiredId(string id) => string.IsNullOrWhiteSpace(id) ? throw new ShiftLogException(400, "InvalidInput") : id;

		private static T Required<T>(T input) where T : class => input ?? throw new ShiftLogException(400, "InvalidInput");

		[NonAction]
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";
			if (!context.ModelState.IsValid) { context.Result = Failure(400, "InvalidInput"); return; }
			var executed = await next();
			if (executed.Exception is ShiftLogException ex)
			{
				executed.ExceptionHandled = true;
				executed.Result = Failure(ex.StatusCode, ex.Code);
			}
		}

		/// <summary>The service's status and code as ProblemDetails.</summary>
		[NonAction]
		public static ObjectResult Failure(int status, string code)
		{
			var problem = new ProblemDetails { Status = status, Type = "shift_log_" + code, Title = code };
			problem.Extensions["code"] = code;
			return new ObjectResult(problem) { StatusCode = status };
		}

		/// <summary>What the member may do in the module: offered, writable or read-only after a lapse, seat, manager.</summary>
		[HttpGet("GetAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogModuleAccess>>> GetAccess() => Reply(await _logs.GetAccessAsync(Actor));

		/// <summary>The current and recent logs the member can see (their crews and groups), newest first.</summary>
		[HttpGet("GetLogs")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<List<ShiftLogSummary>>>> GetLogs(string anchorId = null, int perAnchor = 5)
		{
			var logs = await _logs.ListLogsAsync(Actor, NullIfEmpty(anchorId), perAnchor);
			return Reply(logs, logs.Count);
		}

		/// <summary>One log: header, crew, activity digest, entries, handover and the member's action flags.</summary>
		[HttpGet("GetLog/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> GetLog(string id) => Reply(await _logs.GetLogAsync(Actor, RequiredId(id)));

		/// <summary>The activity digest of a shift-log record (live while open, frozen once finalized).</summary>
		[HttpGet("GetDigest/{recordId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDigestView>>> GetDigest(string recordId) =>
			Reply(await _logs.GetDigestAsync(Actor, RequiredId(recordId)) ?? throw new ShiftLogException(404, "LogNotFound"));

		/// <summary>The department's log schedule (anchors) the member can see.</summary>
		[HttpGet("GetAnchors")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<List<ShiftLogAnchorView>>>> GetAnchors()
		{
			var anchors = await _logs.ListAnchorsAsync(Actor);
			return Reply(anchors, anchors.Count);
		}

		/// <summary>Creates or edits an anchor (a seated department administrator).</summary>
		[HttpPost("SaveAnchor")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogAnchorView>>> SaveAnchor([FromBody] ShiftLogAnchorApiInput input)
		{
			Required(input);
			return Reply(await _logs.SaveAnchorAsync(Actor, NullIfEmpty(input.AnchorId), new ShiftLogAnchorInput
			{
				Kind = input.Kind, ShiftId = input.ShiftId, GroupId = input.GroupId, DailyStartMinute = input.DailyStartMinute, Crew = NullIfEmpty(input.Crew)?.Trim(),
				IsActive = input.IsActive, Revision = input.Revision
			}));
		}

		/// <summary>The SM3 crew labels a Crew anchor (Kind 3) can follow now; empty while the rotations bind none.</summary>
		[HttpGet("GetCrews")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<List<string>>>> GetCrews()
		{
			var crews = await _logs.GetCrewLabelsAsync(Actor) ?? new List<string>();
			return Reply(crews, crews.Count);
		}

		/// <summary>Opens the anchor's current window by hand (a seated manager), when the sweep did not.</summary>
		[HttpPost("OpenCurrent/{anchorId}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> OpenCurrent(string anchorId) => Reply(await _logs.OpenCurrentAsync(Actor, RequiredId(anchorId)));

		/// <summary>Adds a timestamped entry (a crew member or a seated manager).</summary>
		[HttpPost("AddEntry")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> AddEntry([FromBody] ShiftLogEntryApiInput input)
		{
			Required(input);
			return Reply(await _logs.AddEntryAsync(Actor, RequiredId(input.LogId), new ShiftLogEntryInput { TimeUtc = input.TimeUtc, Category = input.Category, Text = input.Text }));
		}

		/// <summary>Saves the handover summary (before the sign-off).</summary>
		[HttpPost("SaveSummary")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> SaveSummary([FromBody] ShiftLogSummaryApiInput input)
		{
			Required(input);
			return Reply(await _logs.SaveHandoverSummaryAsync(Actor, RequiredId(input.LogId), input.Summary));
		}

		/// <summary>Signs the outgoing handover (L1 attest of the signed-in session; the crew lead or a seated manager).</summary>
		[HttpPost("SignHandover")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> SignHandover([FromBody] ShiftLogCommandApiInput input)
		{
			Required(input);
			var proof = SignatureProof.SessionOnly(UserId, RequestIp(), NullIfEmpty(Request.Headers["User-Agent"].ToString()));
			return Reply(await _logs.SignHandoverAsync(Actor, RequiredId(input.LogId), proof, input.Statement));
		}

		/// <summary>Acknowledges a signed handover (a member of the next window's crew, or a seated manager).</summary>
		[HttpPost("AcknowledgeHandover")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> AcknowledgeHandover([FromBody] ShiftLogCommandApiInput input) =>
			Reply(await _logs.AcknowledgeHandoverAsync(Actor, RequiredId(Required(input).LogId)));

		/// <summary>Finalizes the log (a seated crew lead or manager): its digest is frozen into the record.</summary>
		[HttpPost("Finalize")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> Finalize([FromBody] ShiftLogCommandApiInput input) =>
			Reply(await _logs.FinalizeAsync(Actor, RequiredId(Required(input).LogId)));

		/// <summary>Reopens a finalized log as a Records amendment (a seated manager).</summary>
		[HttpPost("Reopen")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> Reopen([FromBody] ShiftLogCommandApiInput input) =>
			Reply(await _logs.ReopenAsync(Actor, RequiredId(Required(input).LogId)));

		/// <summary>
		/// Marks a finalized log reviewed (a seated manager of its group who neither signed its handover off nor finalized it, 403
		/// SeparationOfDuties) at the log's revision as read (409 Conflict when it changed; 409 LogNotFinalized / AlreadyReviewed).
		/// </summary>
		[HttpPost("MarkReviewed")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftLogsApiResult<ShiftLogDetail>>> MarkReviewed([FromBody] ShiftLogReviewApiInput input)
		{
			Required(input);
			if (!input.Revision.HasValue) throw new ShiftLogException(400, "InvalidInput");
			return Reply(await _logs.MarkReviewedAsync(Actor, RequiredId(input.LogId), input.Revision.Value));
		}
	}
}
