using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Signatures;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>
	/// e-Sign §20 signature points: the shared signature panel for one subject of a registered <see cref="ISignaturePointSource"/>. The source
	/// decides what is signed and who may sign; L2 uses post to the step-up action (the form is held and replayed across the step-up), L1 uses
	/// post to the attest action. Renders nothing when the kind has no source, the subject is gone, or the source hides it from this member.
	/// </summary>
	public sealed class SignaturePointViewComponent(ISignaturePointService points, IStringLocalizer<Resgrid.Localization.Areas.User.Signatures.Signatures> text) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync(SignatureSubjectKinds kind, string subjectId, string returnUrl = null)
		{
			try
			{
				var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
				var userId = ClaimsAuthorizationHelper.GetUserId();
				var point = await points.GetAsync(departmentId, userId, kind, subjectId);
				if (point?.Subject == null || (point.Subject.Hidden && point.Signatures.Count == 0))
					return Content(string.Empty);

				var signedBy = point.Signatures.Where(s => s.State == SignatureVerificationStates.Valid).Select(s => s.Record).ToList();
				var stepUp = point.RequiredLevel >= SignatureLevels.StepUp;
				var back = Url.IsLocalUrl(returnUrl) ? returnUrl : Request.Path + Request.QueryString;
				var model = new SignaturePanelModel
				{
					Title = point.Subject.Title,
					Statement = point.Subject.Statement,
					ArtifactSha256 = point.Subject.ArtifactSha256,
					RequiredLevel = (int)point.RequiredLevel,
					SignAction = Url.Action(stepUp ? "SignPoint" : "AttestPoint", "Signatures", new { area = "User" }),
					Fields = { ["kind"] = ((int)kind).ToString(CultureInfo.InvariantCulture), ["subjectId"] = point.SubjectId, ["returnUrl"] = back },
					SubmitLabel = text["SignButton"].Value,
					Signed = point.SignedByMember || (!point.Subject.CanSign && signedBy.Count > 0),
					SignedNote = signedBy.Count == 0 ? null : string.Join("; ", signedBy.Select(r =>
						string.Format(text["SignedByOn"].Value, r.SignerNameSnapshot ?? r.SignerUserId, r.SignedOn.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC"))),
					Disabled = !point.Subject.CanSign && signedBy.Count == 0,
					DisabledReason = point.Subject.CannotSignReason ?? text["SignaturePointNotYours"].Value,
					// The result of the last sign on this page (one panel per page reads it).
					Note = TempData?["SignaturePointError"] as string ?? TempData?["SignaturePointMessage"] as string
				};
				return View("~/Areas/User/Views/Shared/_SignaturePanel.cshtml", model);
			}
			catch (Exception ex)
			{
				// A module page still renders without its signature panel.
				Logging.LogException(ex, $"The signature panel for {kind} could not be shown.");
				return Content(string.Empty);
			}
		}
	}
}
