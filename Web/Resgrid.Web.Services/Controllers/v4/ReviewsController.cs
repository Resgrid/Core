using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Reviews;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Workforce Pro SM11 Supervisor review for Omni and integrations (shifts-scheduling-modernization-plan.md §11.5): the "My reviews" inbox, a
	/// run's review with its history and per-item action flags (Omni gates every button by CanAcknowledge / CanApprove / CanReturn), the reviewer
	/// decisions, batch acknowledge, the submitter's correction run, and a checklist's review policy. The service enforces the same gate as the web
	/// (§11.3): 404 ReviewsUnavailable while Workforce.Pro or Workforce.Reviews is off, 402 WorkforceProRequired for writes after a lapse, 403
	/// PermissionRequired / SeatRequired / SeparationOfDuties for reviewing. Comments are revealed only with the X-Resgrid-Protected-Grant header
	/// for protected departments. Errors are ProblemDetails with the service's stable code in <c>code</c>, as the v4 Tasks controller answers.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Department_View)]
	public class ReviewsController : V4AuthenticatedApiControllerbase, IAsyncActionFilter
	{
		public const int MaxPerLane = 200;

		private readonly IChecklistReviewService _reviews;
		// An approval signature reads this session's step-up evidence (ApiSignatureProof), as task completion does; without it L2 is refused.
		private readonly IMfaEvidenceService _evidence;
		private readonly IMfaPolicyService _mfaPolicy;

		public ReviewsController(IChecklistReviewService reviews, IMfaEvidenceService evidence = null, IMfaPolicyService mfaPolicy = null)
		{
			_reviews = reviews;
			_evidence = evidence;
			_mfaPolicy = mfaPolicy;
		}

		/// <summary>The acting member, with the ADP grant from the request (null without one) and the request metadata for audit rows.</summary>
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
			try
			{
				return IpAddressHelper.GetRequestIP(Request, true);
			}
			catch (Exception)
			{
				return null; // Audit metadata only; never a reason to refuse the request.
			}
		}

		private OkObjectResult Reply<T>(T data, int count = 1)
		{
			var result = new ReviewsApiResult<T> { Data = data, Status = ResponseHelper.Success, PageSize = count };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private static T Required<T>(T input) where T : class => input ?? throw new DepartmentTaskException(400, "InvalidInput");

		private static string RequiredId(string id) => string.IsNullOrWhiteSpace(id) ? throw new DepartmentTaskException(400, "InvalidInput") : id.Trim();

		[NonAction]
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";
			if (!context.ModelState.IsValid) { context.Result = TasksController.Failure(400, "InvalidInput"); return; }
			var executed = await next();
			if (executed.Exception is DepartmentTaskException ex)
			{
				executed.ExceptionHandled = true;
				executed.Result = TasksController.Failure(ex.StatusCode, ex.Code);
			}
		}

		/// <summary>My reviews: every lane the member may see (each keeps its module's gate), the first <paramref name="perLane"/> items of each (at most 200).</summary>
		[HttpGet("GetInbox")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ReviewInbox>>> GetInbox([FromQuery] int perLane = 10)
		{
			var inbox = await _reviews.GetInboxAsync(Actor, Math.Clamp(perLane, 1, MaxPerLane)) ?? new ReviewInbox();
			return Reply(inbox, inbox.Lanes.Sum(l => l.Items.Count));
		}

		/// <summary>A checklist run's review with its history and the actions the member has; Data is null when the run has no review.</summary>
		[HttpGet("GetForCompletion")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ChecklistReviewView>>> GetForCompletion([FromQuery] string completionId)
		{
			var view = await _reviews.GetForCompletionAsync(Actor, RequiredId(completionId));
			return Reply(view, view == null ? 0 : 1);
		}

		[HttpPost("Acknowledge")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ChecklistReview>>> Acknowledge([FromBody] ReviewDecisionInput input)
		{
			Required(input);
			return Reply(await _reviews.AcknowledgeAsync(Actor, RequiredId(input.ReviewId), input.Revision, NullIfEmpty(input.Note)?.Trim()));
		}

		/// <summary>Approve. When the policy asks for a signature the reviewer signs in this call (Statement; L2 needs this session's fresh step-up
		/// evidence, 403 SignatureStepUpRequired otherwise), as task completion signs; a SignatureId made elsewhere is bound instead.</summary>
		[HttpPost("Approve")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ChecklistReview>>> Approve([FromBody] ReviewDecisionInput input, CancellationToken cancellationToken = default)
		{
			Required(input);
			var signatureId = NullIfEmpty(input.SignatureId)?.Trim();
			if (signatureId != null)
				return Reply(await _reviews.ApproveAsync(Actor, RequiredId(input.ReviewId), input.Revision, NullIfEmpty(input.Note)?.Trim(), signatureId));
			var proof = await ApiSignatureProof.BuildAsync(HttpContext, UserId, DepartmentId, _evidence, _mfaPolicy, cancellationToken);
			return Reply(await _reviews.ApproveSignedAsync(Actor, RequiredId(input.ReviewId), input.Revision, NullIfEmpty(input.Note)?.Trim(), proof, NullIfEmpty(input.Statement)?.Trim(),
				cancellationToken));
		}

		/// <summary>Return a run for correction (a comment is required); the submitter is told and starts a correction run.</summary>
		[HttpPost("Return")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ChecklistReview>>> Return([FromBody] ReviewDecisionInput input)
		{
			Required(input);
			return Reply(await _reviews.ReturnAsync(Actor, RequiredId(input.ReviewId), input.Revision, NullIfEmpty(input.Note)?.Trim()));
		}

		/// <summary>Acknowledge several clean runs (at most 200); runs with a failed item, or that the member may not review, are skipped.</summary>
		[HttpPost("BatchAcknowledge")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ReviewBatchResult>>> BatchAcknowledge([FromBody] ReviewBatchInput input)
		{
			Required(input);
			var ids = (input.ReviewIds ?? new List<string>()).Where(i => !string.IsNullOrWhiteSpace(i)).ToList();
			return Reply(new ReviewBatchResult { Acknowledged = await _reviews.BatchAcknowledgeAsync(Actor, ids) });
		}

		/// <summary>The submitter of a returned run starts its correction run (the same run on a retry); open it with the Checklists run routes.</summary>
		[HttpPost("StartCorrection")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ReviewCorrectionResult>>> StartCorrection([FromBody] ReviewCorrectionInput input)
		{
			Required(input);
			return Reply(new ReviewCorrectionResult { CompletionId = await _reviews.StartCorrectionAsync(Actor, RequiredId(input.ReviewId)) });
		}

		/// <summary>A checklist's review policy (Revision 0 and Policy None when it has none).</summary>
		[HttpGet("GetPolicy")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ChecklistReviewPolicy>>> GetPolicy([FromQuery] string definitionId) =>
			Reply(await _reviews.GetPolicyAsync(Actor, RequiredId(definitionId)));

		/// <summary>The SM3 crew labels a CrewLead reviewer (ReviewerKind 4) can name now, besides "*" for whichever crew is on duty; empty while
		/// the rotations bind none.</summary>
		[HttpGet("GetCrews")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<List<string>>>> GetCrews()
		{
			var crews = await _reviews.GetCrewLabelsAsync(Actor) ?? new List<string>();
			return Reply(crews, crews.Count);
		}

		/// <summary>Save a checklist's review policy (Manage Checklists and a Workforce Pro seat); it applies to runs submitted afterwards.</summary>
		[HttpPost("SavePolicy")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ReviewsApiResult<ChecklistReviewPolicy>>> SavePolicy([FromBody] ReviewPolicySaveInput input)
		{
			Required(input);
			return Reply(await _reviews.SavePolicyAsync(Actor, RequiredId(input.DefinitionId), new ChecklistReviewPolicyInput
			{
				Policy = input.Policy, ReviewerKind = input.ReviewerKind, ReviewerId = NullIfEmpty(input.ReviewerId)?.Trim(), DueMinutes = input.DueMinutes,
				AllowSubmitterReview = input.AllowSubmitterReview, ApprovalSignatureLevel = input.ApprovalSignatureLevel, Revision = input.Revision
			}));
		}
	}
}
