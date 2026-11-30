using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Reviews;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Workforce Pro SM11 Supervisor review (shifts-scheduling-modernization-plan.md §11.5): the "My reviews" inbox and the review commands posted
	/// from a checklist completion page (acknowledge, approve, return, start a correction run), the inbox's batch acknowledge and the review policy
	/// form on a checklist's edit page. The pages 404 while Workforce.Pro or Workforce.Reviews is off (WorkforceProRequestGate, then the service).
	/// IChecklistReviewService enforces every rule (gate, reviewer rule, seat, separation of duties, revisions, ADP); this controller only shapes
	/// pages and maps refusals. Plain forms with post-redirect-get; a refused command comes back as a message on the page it was sent from.
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None), RequestSizeLimit(256 * 1024)]
	[DepartmentLocalTime]
	public sealed class ReviewsController : SecureBaseController
	{
		public const string ErrorKey = "ReviewsError";
		public const string MessageKey = "ReviewsMessage";
		public const string ShellKey = "ReviewShell";
		public const int LanePreview = 10;

		private readonly IChecklistReviewService _reviews;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IProtectedGrantContext _grant;
		private readonly IDepartmentDataProtectionService _protection;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Reviews.Reviews> _strings;

		private WorkforceProAccess _access;

		public ReviewsController(IChecklistReviewService reviews, IWorkforceProAccessService workforcePro, IProtectedGrantContext grant, IDepartmentDataProtectionService protection,
			IStringLocalizer<Resgrid.Localization.Areas.User.Reviews.Reviews> strings)
		{
			_reviews = reviews; _workforcePro = workforcePro; _grant = grant; _protection = protection; _strings = strings;
		}

		/// <summary>The acting member, with the ADP grant the request carried and the audit metadata.</summary>
		internal DepartmentTaskActor Actor => new DepartmentTaskActor
		{
			DepartmentId = DepartmentId, UserId = UserId, GrantToken = _grant?.GrantToken, IpAddress = RequestIp(),
			UserAgent = Request?.Headers["User-Agent"].ToString() is { Length: > 0 } agent ? (agent.Length > 500 ? agent.Substring(0, 500) : agent) : null
		};

		private string RequestIp()
		{
			if (Request == null) return null;
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; }
		}

		private bool Writable => _access?.Licensed == true;

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";

			// Workforce Pro (§11.3): invisible while Workforce.Pro is off; the service adds Workforce.Reviews (fresh) on every call.
			_access = await WorkforceProRequestGate.GetAccessAsync(HttpContext, _workforcePro, DepartmentId);
			if (_access == null || !_access.Offered)
			{
				context.Result = NotFound();
				return;
			}

			ViewData[ShellKey] = new ReviewShellView
			{
				ReadOnly = _access.IsReadOnly,
				SeatMissing = _access.Licensed && !_access.HoldsSeat(UserId),
				IsDepartmentAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
				Message = TempData?[MessageKey] as string,
				Error = TempData?[ErrorKey] as string
			};
			ViewBag.ProtectionEnforced = await _protection.IsProtectionEnforcedAsync(DepartmentId);
			ViewBag.ProtectedGrant = _grant?.GrantToken;
			ViewBag.GrantExpiresOn = Request != null && Request.HasFormContentType ? HttpProtectedGrantContext.ReadExpiry(Request) : null;

			var executed = await next();
			if (executed?.Exception is not DepartmentTaskException ex || executed.ExceptionHandled)
				return;

			executed.ExceptionHandled = true;
			if (IsGet)
				executed.Result = ex.StatusCode == 404 ? NotFound() : Unavailable(ex);
			else
			{
				Flash(error: Message(ex.Code));
				executed.Result = Back();
			}
		}

		private bool IsGet => string.Equals(Request?.Method, "GET", StringComparison.OrdinalIgnoreCase);

		/// <summary>The refusal page, answered with the refusal's own HTTP status (402, 403, 409...), not 200.</summary>
		private ViewResult Unavailable(DepartmentTaskException ex)
		{
			var view = View("Unavailable", new ReviewUnavailableView { Message = Message(ex.Code), StatusCode = ex.StatusCode });
			view.StatusCode = ex.StatusCode;
			return view;
		}

		/// <summary>A refusal's localized message ("Error{code}"), or the generic one.</summary>
		internal string Message(string code)
		{
			if (!string.IsNullOrWhiteSpace(code))
			{
				var text = _strings["Error" + code];
				if (text != null && !text.ResourceNotFound)
					return text.Value;
			}
			return _strings["ErrorGeneric"].Value;
		}

		private string L(string key) => _strings[key].Value;

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null) return;
			if (!string.IsNullOrWhiteSpace(message)) TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error)) TempData[ErrorKey] = error;
		}

		/// <summary>Back to the page the form was posted from (same host, a Reviews or Checklists page), else My reviews.</summary>
		private IActionResult Back()
		{
			var back = Request?.Headers.Referer.ToString();
			if (!string.IsNullOrEmpty(back) && Uri.TryCreate(back, UriKind.Absolute, out var uri) && string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase)
				&& (uri.AbsolutePath.StartsWith("/User/Reviews", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.StartsWith("/User/Checklists", StringComparison.OrdinalIgnoreCase)))
				return Redirect(uri.PathAndQuery);
			return RedirectToAction("Index");
		}

		private static bool IsGuid(string value) => Guid.TryParseExact(value ?? string.Empty, "D", out _);

		/// <summary>After a command on a completion page: back to that run; from the inbox: the inbox.</summary>
		private IActionResult AfterCommand(string completionId) =>
			IsGuid(completionId) ? RedirectToAction("CompletionDetail", "Checklists", new { area = "User", id = completionId }) : RedirectToAction("Index");

		private void RequireWritable()
		{
			if (!Writable) throw new DepartmentTaskException(402, "WorkforceProRequired");
		}

		// ---------------------------------------------------------------- my reviews

		[HttpGet]
		public async Task<IActionResult> Index(int? lane = null)
		{
			ReviewInboxLanes? single = lane.HasValue && Enum.IsDefined(typeof(ReviewInboxLanes), lane.Value) ? (ReviewInboxLanes)lane.Value : null;
			var inbox = await _reviews.GetInboxAsync(Actor, single.HasValue ? ChecklistReviewServiceLimits.MaxPerLane : LanePreview) ?? new ReviewInbox();
			if (single.HasValue)
				inbox.Lanes = inbox.Lanes.Where(l => l.Lane == single.Value).ToList();
			return View("Index", new ReviewIndexView { Inbox = inbox, Lane = single, CanWrite = Writable });
		}

		// ---------------------------------------------------------------- review commands

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Acknowledge(string id, int revision, string note, string completionId = null)
		{
			RequireWritable();
			await _reviews.AcknowledgeAsync(Actor, id, revision, Trim(note));
			Flash(L("ReviewRecorded"));
			return AfterCommand(completionId);
		}

		private SignatureProof SessionProof() => SignatureProof.SessionOnly(UserId, RequestIp(), Request?.Headers["User-Agent"].ToString());

		/// <summary>Approve; when the policy asks for a signature the reviewer signs here (L1 this session), as completing a task signs. A posted
		/// signature id (a record made by the shared signing pages) is bound instead.</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public Task<IActionResult> Approve(string id, int revision, string note, string signatureId = null, string completionId = null, string statement = null) =>
			ApproveCoreAsync(id, revision, note, signatureId, completionId, statement, SessionProof());

		/// <summary>Approve under a policy that asks for an L2 signature: the fresh step-up RequiresRecentTwoFactor put on this request.</summary>
		[HttpPost, ValidateAntiForgeryToken]
		[Resgrid.Web.Attributes.RequiresRecentTwoFactor(RequireForOperation = true, StepUpArea = Resgrid.Model.Security.StepUpArea.Signatures)]
		public Task<IActionResult> ApproveSigned(string id, int revision, string note, string completionId = null, string statement = null) =>
			ApproveCoreAsync(id, revision, note, null, completionId, statement, WebStepUpProof.Apply(SessionProof(), HttpContext));

		private async Task<IActionResult> ApproveCoreAsync(string id, int revision, string note, string signatureId, string completionId, string statement, SignatureProof proof)
		{
			RequireWritable();
			if (!string.IsNullOrWhiteSpace(signatureId)) await _reviews.ApproveAsync(Actor, id, revision, Trim(note), signatureId.Trim());
			else await _reviews.ApproveSignedAsync(Actor, id, revision, Trim(note), proof, Trim(statement));
			Flash(L("ReviewRecorded"));
			return AfterCommand(completionId);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Return(string id, int revision, string note, string completionId = null)
		{
			RequireWritable();
			if (string.IsNullOrWhiteSpace(note)) throw new DepartmentTaskException(400, "NoteRequired");
			await _reviews.ReturnAsync(Actor, id, revision, note.Trim());
			Flash(L("RunReturned"));
			return AfterCommand(completionId);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> BatchAcknowledge(List<string> reviewIds)
		{
			RequireWritable();
			var ids = (reviewIds ?? new List<string>()).Where(i => !string.IsNullOrWhiteSpace(i)).ToList();
			if (ids.Count == 0) throw new DepartmentTaskException(400, "NothingSelected");
			var count = await _reviews.BatchAcknowledgeAsync(Actor, ids);
			if (count == 0) Flash(error: L("NothingAcknowledged"));
			else Flash(string.Format(System.Globalization.CultureInfo.CurrentCulture, L("BatchAcknowledged"), count));
			return Back();
		}

		/// <summary>The submitter of a returned run opens its correction run (created once, the same run on a retry).</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> StartCorrection(string id)
		{
			RequireWritable();
			var run = await _reviews.StartCorrectionAsync(Actor, id);
			if (!IsGuid(run)) throw new DepartmentTaskException(409, "CorrectionUnavailable");
			return RedirectToAction("Run", "Checklists", new { area = "User", id = run });
		}

		// ---------------------------------------------------------------- the review policy (a checklist's edit page)

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SavePolicy(ReviewPolicyFormInput input)
		{
			RequireWritable();
			if (input == null || !IsGuid(input.DefinitionId)) throw new DepartmentTaskException(404, "ChecklistNotFound");
			// A value the binder could not read (Policy=invalid binds 0, None) is refused, never saved as a default.
			if (!ModelState.IsValid) throw new DepartmentTaskException(400, "InvalidInput");
			await _reviews.SavePolicyAsync(Actor, input.DefinitionId, ToPolicyInput(input));
			Flash(L("PolicySaved"));
			return RedirectToAction("Edit", "Checklists", new { area = "User", id = input.DefinitionId });
		}

		/// <summary>The form as the service's input: the reviewer "kind:id" split, blank for no review.</summary>
		public static ChecklistReviewPolicyInput ToPolicyInput(ReviewPolicyFormInput input)
		{
			var kind = (int)ChecklistReviewerKinds.Role;
			string reviewerId = null;
			if (!string.IsNullOrWhiteSpace(input.Reviewer))
			{
				if (!ReviewerValue.TryParse(input.Reviewer, out kind, out reviewerId)) throw new DepartmentTaskException(400, "ReviewerNotFound");
			}
			else if (input.Policy != (int)ChecklistReviewPolicies.None) throw new DepartmentTaskException(400, "ReviewerNotFound");
			return new ChecklistReviewPolicyInput
			{
				Policy = input.Policy, ReviewerKind = kind, ReviewerId = reviewerId, DueMinutes = Math.Max(0, input.DueMinutes), AllowSubmitterReview = input.AllowSubmitterReview,
				ApprovalSignatureLevel = input.ApprovalSignatureLevel is > 0 ? input.ApprovalSignatureLevel : null, Revision = input.Revision
			};
		}

		private static string Trim(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
	}

	/// <summary>The full-lane page size (the service clamps a lane to 200 items).</summary>
	internal static class ChecklistReviewServiceLimits
	{
		public const int MaxPerLane = 200;
	}
}
