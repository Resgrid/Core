using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;

namespace Resgrid.Web.Services.Models.v4.FireProtection
{
	public sealed class FireProtectionApiResult<T> : StandardApiResponseV4Base
	{
		public T Data { get; set; }
		public int ContractVersion { get; set; } = 1;
		/// <summary>On a paged list: another page follows (request Page + 1).</summary>
		public bool HasMore { get; set; }
	}

	public sealed class FireWatchCommandInput
	{
		public string WatchId { get; set; }
		public int Revision { get; set; }
		public string UserId { get; set; }
	}
}

namespace Resgrid.Web.Services.Controllers.v4
{
	using Resgrid.Web.Services.Models.v4.FireProtection;

	/// <summary>
	/// Industrial ERT G3 (Readiness Pro + flag Readiness.FireWatch): fire protection for Omni (FW3). The board, impairments (read on
	/// phones; edit on the web), my watches, a watch with its rounds, and the watcher's commands: accept, record a round (offline rounds
	/// keep their device time and are stored once per request id), hand over and close. Errors are ProblemDetails with a value-free code.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class FireProtectionController : V4AuthenticatedApiControllerbase, IAsyncActionFilter
	{
		private readonly IFireProtectionService _fire;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection> _strings;

		public FireProtectionController(IFireProtectionService fire, IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection> strings)
		{
			_fire = fire; _strings = strings;
		}

		private FireProtectionActor Actor => new FireProtectionActor { DepartmentId = DepartmentId, UserId = UserId };

		private OkObjectResult Reply<T>(T data)
		{
			var result = new FireProtectionApiResult<T> { Data = data, Status = ResponseHelper.Success, PageSize = 1 };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>A whole (unpaged) list: PageSize is the number of records sent, as the response contract defines it.</summary>
		private OkObjectResult ReplyList<T>(List<T> rows)
		{
			var data = rows ?? new List<T>();
			var result = new FireProtectionApiResult<List<T>> { Data = data, Status = ResponseHelper.Success, PageSize = data.Count };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>
		/// One page of a list. The service reads PageSize + 1 rows to know whether another page follows; the extra row is not sent (it is the
		/// first row of the next page) and becomes HasMore, which stops at the service's last accepted page.
		/// </summary>
		private OkObjectResult ReplyPage<T>(List<T> rows, int page)
		{
			var data = (rows ?? new List<T>()).Take(Resgrid.Services.FireProtectionService.PageSize).ToList();
			var result = new FireProtectionApiResult<List<T>> { Data = data, Status = ResponseHelper.Success, PageSize = data.Count, Page = page, HasMore = Resgrid.Services.FireProtectionService.HasNextPage(rows?.Count ?? 0, page) };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		[NonAction]
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";
			if (!context.ModelState.IsValid) { context.Result = Failure(400, "InvalidInput"); return; }
			var executed = await next();
			if (executed.Exception is FireProtectionException ex)
			{
				executed.ExceptionHandled = true;
				executed.Result = Failure(ex.StatusCode, ex.Code);
			}
		}

		private ObjectResult Failure(int status, string code)
		{
			var message = _strings["Error" + code];
			var problem = new ProblemDetails { Status = status, Type = "fire_protection_" + code, Title = message.ResourceNotFound ? _strings["ErrorGeneric"].Value : message.Value };
			return new ObjectResult(problem) { StatusCode = status };
		}

		/// <summary>Open impairments and active watches with the department's counts.</summary>
		[HttpGet("Board")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<FireProtectionBoard>>> Board() => Reply(await _fire.BoardAsync(Actor));

		[HttpGet("Impairments")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<List<FireImpairmentSummary>>>> Impairments(bool includeClosed = false, int page = 0) => ReplyPage(await _fire.ImpairmentsAsync(Actor, includeClosed, page), page);

		[HttpGet("Impairment/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<FireImpairmentView>>> Impairment(string id) => Reply(await _fire.ImpairmentAsync(Actor, id));

		/// <summary>The watches the member is assigned to (accepted or waiting for acceptance).</summary>
		[HttpGet("MyWatches")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<List<FireWatchSummary>>>> MyWatches() => ReplyList(await _fire.MyWatchesAsync(Actor));

		[HttpGet("Watches")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<List<FireWatchSummary>>>> Watches(bool includeClosed = false, int page = 0) => ReplyPage(await _fire.WatchesAsync(Actor, includeClosed, page), page);

		[HttpGet("Watch/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<FireWatchView>>> Watch(string id) => Reply(await _fire.WatchAsync(Actor, id));

		[HttpPost("AcceptWatch")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<FireWatchView>>> AcceptWatch([FromBody] FireWatchCommandInput input)
		{
			if (input == null) throw new FireProtectionException(400, "InvalidInput");
			await _fire.AcceptWatchAsync(Actor, input.WatchId);
			return Reply(await _fire.WatchAsync(Actor, input.WatchId));
		}

		[HttpPost("HandOver")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<FireWatchView>>> HandOver([FromBody] FireWatchCommandInput input)
		{
			if (input == null) throw new FireProtectionException(400, "InvalidInput");
			await _fire.HandOverAsync(Actor, input.WatchId, input.UserId);
			return Reply(await _fire.WatchAsync(Actor, input.WatchId));
		}

		/// <summary>Records a round. Send a GUID RequestId: a resent round (offline sync) returns the stored one.</summary>
		[HttpPost("RecordRound")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<FireWatchRound>>> RecordRound([FromBody] FireWatchRoundInput input) =>
			Reply(await _fire.RecordRoundAsync(Actor, input ?? throw new FireProtectionException(400, "InvalidInput")));

		[HttpPost("CloseWatch")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<FireWatchView>>> CloseWatch([FromBody] FireWatchCommandInput input)
		{
			if (input == null) throw new FireProtectionException(400, "InvalidInput");
			await _fire.CloseWatchAsync(Actor, input.WatchId, input.Revision);
			return Reply(await _fire.WatchAsync(Actor, input.WatchId));
		}
	}

	/// <summary>
	/// Scan labels (Industrial ERT G5 M3 / RDY2, core): resolve a scanned code or /r/{code} URL to its target for Omni's scanner. Another
	/// department's code reads as not found.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class LabelsController : V4AuthenticatedApiControllerbase
	{
		private readonly IReadinessLabelService _labels;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection> _strings;

		public LabelsController(IReadinessLabelService labels, IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection> strings) { _labels = labels; _strings = strings; }

		[HttpGet("Resolve")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<FireProtectionApiResult<ReadinessLabelResolution>>> Resolve(string code)
		{
			Response.Headers["Cache-Control"] = "no-store";
			try
			{
				var result = new FireProtectionApiResult<ReadinessLabelResolution> { Data = await _labels.ResolveAsync(DepartmentId, UserId, code), Status = ResponseHelper.Success, PageSize = 1 };
				ResponseHelper.PopulateV4ResponseData(result);
				return Ok(result);
			}
			catch (ReadinessLabelException ex)
			{
				var title = _strings[ex.StatusCode == 404 ? "LabelNotFound" : "LabelNoAccess"];
				return StatusCode(ex.StatusCode, new ProblemDetails { Status = ex.StatusCode, Type = "label_" + ex.Code, Title = title.ResourceNotFound ? null : title.Value });
			}
		}
	}
}
