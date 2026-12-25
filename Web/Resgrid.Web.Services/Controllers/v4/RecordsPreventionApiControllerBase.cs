using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Services.Records;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shared gate for the RMS-5 prevention/investigation and RMS-4 quality/health surfaces: the Records flag first, member
	/// principals only (a system principal's department-scoped Record_View grant covers Records, never prevention data or
	/// investigation cases), and one exception-to-status mapping so every module answers the same way.
	/// </summary>
	public abstract class RecordsPreventionApiControllerBase : V4AuthenticatedApiControllerbase, IActionFilter
	{
		protected readonly IRecordsCutoverService Cutover;

		protected RecordsPreventionApiControllerBase(IRecordsCutoverService cutover)
		{
			Cutover = cutover;
		}

		[NonAction]
		public void OnActionExecuting(ActionExecutingContext context)
		{
			if (RecordsSystemPrincipal.IsSystemPrincipal(User))
				context.Result = Problem(statusCode: StatusCodes.Status403Forbidden, title: "Prevention and investigation endpoints accept member principals only.", type: "record_prevention_member_only");
		}

		[NonAction]
		public void OnActionExecuted(ActionExecutedContext context)
		{
		}

		protected async Task<bool> FlagOnAsync() => (await Cutover.GetModuleStateAsync(DepartmentId)).FlagEnabled;

		protected string ClientIp => HttpContext?.Connection?.RemoteIpAddress?.ToString();

		protected T Done<T>(T result) where T : StandardApiResponseV4Base
		{
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>The 409 title a v4 client gets when an L2 signature point needs a fresh MFA check: step up, then retry.</summary>
		public const string SignatureStepUpRequired = "records_signature_step_up_required";

		/// <summary>
		/// e-Sign §20: takes a decision through its signature point (the point checks who may sign, signs through the shared layer and then
		/// records the decision, voiding the signature when the module refuses). Throws as <see cref="Fail"/> maps: step-up needed and
		/// refusals are 409 (the module's reason as the title), a subject the caller cannot see is 403.
		/// </summary>
		protected async Task SignAtPointAsync(ISignaturePointService points, IMfaEvidenceService mfaEvidence, IMfaPolicyService mfaPolicy,
			SignatureSubjectKinds kind, string subjectId, CancellationToken cancellationToken)
		{
			var proof = await ApiSignatureProof.BuildAsync(HttpContext, UserId, DepartmentId, mfaEvidence, mfaPolicy, cancellationToken);
			var signed = await points.SignAsync(DepartmentId, UserId, kind, subjectId, proof, cancellationToken);
			if (signed.Succeeded)
				return;
			if (signed.NeedsStepUp)
				throw new InvalidOperationException(SignatureStepUpRequired);
			if (signed.Refusal == SignaturePointRefusals.NotFound || signed.Refusal == SignaturePointRefusals.UnknownPoint)
				throw new UnauthorizedAccessException();
			throw new InvalidOperationException(string.IsNullOrWhiteSpace(signed.Error) ? "record_signature_refused_" + signed.Refusal.ToString().ToLowerInvariant() : signed.Error);
		}

		protected ActionResult Fail(Exception ex)
		{
			switch (ex)
			{
				case UnauthorizedAccessException _: return Forbid();
				case RecordsModuleDisabledException _: return NotFound();
				case RecordProtectedContentException protectedContent: return Problem(statusCode: StatusCodes.Status403Forbidden, title: protectedContent.Message, type: "record_protected_content", detail: protectedContent.Reason);
				case RecordAttachmentRejectedException rejected: return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: rejected.Message, type: "record_attachment_rejected");
				case ArgumentException argument: return Problem(statusCode: StatusCodes.Status400BadRequest, title: argument.Message, type: "record_prevention_validation");
				case InvalidOperationException invalid: return Problem(statusCode: StatusCodes.Status409Conflict, title: invalid.Message, type: "record_prevention_state");
				default: throw ex;
			}
		}
	}
}
