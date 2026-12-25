using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Attributes;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// e-Sign §20 signature points: one signing action for every registered <see cref="ISignaturePointSource"/>. The source re-checks the
	/// member's right to sign the subject; the shared layer applies the level rule. "SignPoint" requires a fresh step-up (L2, the department's
	/// Signatures rule); "AttestPoint" is the L1 path (the shared layer still refuses it for a use that needs L2).
	/// </summary>
	public partial class SignaturesController
	{
		[HttpPost, ValidateAntiForgeryToken]
		[RequiresRecentTwoFactor(RequireForOperation = true, StepUpArea = Resgrid.Model.Security.StepUpArea.Signatures)]
		public Task<IActionResult> SignPoint(int kind, string subjectId, string returnUrl, CancellationToken cancellationToken) =>
			SignPointAsync(kind, subjectId, returnUrl, cancellationToken);

		[HttpPost, ValidateAntiForgeryToken]
		public Task<IActionResult> AttestPoint(int kind, string subjectId, string returnUrl, CancellationToken cancellationToken) =>
			SignPointAsync(kind, subjectId, returnUrl, cancellationToken);

		private async Task<IActionResult> SignPointAsync(int kind, string subjectId, string returnUrl, CancellationToken cancellationToken)
		{
			var back = Url.IsLocalUrl(returnUrl) ? returnUrl : Url.Action("Index", "Home", new { area = "User" });
			if (_points == null || !Enum.IsDefined(typeof(SignatureSubjectKinds), kind) || !_points.IsRegistered((SignatureSubjectKinds)kind))
				return NotFound();

			var proof = SignatureProof.SessionOnly(UserId, Ip, Agent);
			WebStepUpProof.Apply(proof, HttpContext);
			var result = await _points.SignAsync(DepartmentId, UserId, (SignatureSubjectKinds)kind, subjectId, proof, cancellationToken);

			if (result.Succeeded)
				TempData["SignaturePointMessage"] = _text["SignaturePointSigned"].Value;
			else
				TempData["SignaturePointError"] = _text[result.NeedsStepUp ? "SignaturePointStepUpRequired" : "SignaturePointRefused" + result.Refusal].Value +
					(result.Refusal == SignaturePointRefusals.ModuleRefused && !string.IsNullOrWhiteSpace(result.Error) ? " (" + result.Error + ")" : string.Empty);
			return LocalRedirect(back);
		}
	}
}
