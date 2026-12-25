using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Services.Signatures;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// "Signed on paper" (owner decision 2026-12-07): typed customer and occupant names are no longer taken. A member who may request a
	/// signature on the subject records the name of the person who signed a paper copy, with their own L1 attestation bound to the subject's
	/// current revision; the module keeps the name in its existing field.
	/// </summary>
	public partial class SignaturesController
	{
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> RecordPaperSignature(SignatureSubjectKinds kind, string subjectId, string signerName, string returnUrl,
			CancellationToken cancellationToken)
		{
			var back = LocalReturn(returnUrl);
			if (!_requests.SupportsPaperSignature(kind))
				return NotFound();
			if (!await CanActOnAsync(kind, subjectId))
				return Unauthorized();

			var proof = SignatureProof.SessionOnly(UserId, Ip, Agent);
			WebStepUpProof.Apply(proof, HttpContext);
			var result = await _requests.RecordPaperSignatureAsync(DepartmentId, kind, subjectId, signerName, UserId, proof, cancellationToken);
			TempData["SignatureMessage"] = PaperSignatureText(result);
			return Redirect(back);
		}

		private string PaperSignatureText(PaperSignatureResult result)
		{
			if (result.Succeeded)
				return _text["PaperSignatureRecorded"].Value;
			if (result.Signature != null && !result.Signature.Succeeded)
				return _text["Outcome" + result.Signature.Outcome].Value;
			return result.Error switch
			{
				PaperSignatures.NameRequired => _text["PaperSignatureNameRequired"].Value,
				PaperSignatures.NotRecorded => _text["PaperSignatureNotRecorded"].Value,
				_ => _text["PaperSignatureUnavailable"].Value
			};
		}
	}
}
