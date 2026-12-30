using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Services.Signatures;
using Resgrid.Web.Services.Helpers;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// "Signed on paper" for apps (owner decision 2026-12-07): typed customer and occupant names are no longer taken. A member who may act on
	/// the subject records the name of the person who signed a paper copy, with their own L1 attestation bound to the subject's current
	/// revision; the module keeps the name in its existing field. GetSubjectSignatures says whether a subject takes one (PaperAvailable).
	/// </summary>
	public partial class SignaturesController
	{
		/// <summary>Records who signed a paper copy of the subject, with the member's own attestation bound to its current revision.</summary>
		[HttpPost("RecordPaperSignature")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<PaperSignatureApiResult>> RecordPaperSignature([FromBody] PaperSignatureInput input, CancellationToken cancellationToken)
		{
			if (input == null || !Enum.IsDefined(typeof(SignatureSubjectKinds), input.Kind))
				return NotFound();
			var kind = (SignatureSubjectKinds)input.Kind;
			if (!_requests.SupportsPaperSignature(kind) || !await CanActOnAsync(kind, input.SubjectId))
				return NotFound();

			// The app shows the content code; a subject that changed since then is attested only after the member sees the new content.
			if (!string.IsNullOrWhiteSpace(input.BoundRevisionSha256))
			{
				var current = await _requests.DescribeSubjectAsync(DepartmentId, kind, input.SubjectId, UserId);
				if (current?.RevisionSha256 == null)
					return NotFound();
				if (!string.Equals(input.BoundRevisionSha256.Trim(), current.RevisionSha256, StringComparison.OrdinalIgnoreCase))
					return Conflict();
			}

			var proof = await ApiSignatureProof.BuildAsync(HttpContext, UserId, DepartmentId, _evidence, _mfaPolicy, cancellationToken);
			var outcome = await _requests.RecordPaperSignatureAsync(DepartmentId, kind, input.SubjectId, input.SignerName, UserId, proof, cancellationToken);

			var result = new PaperSignatureApiResult { Data = new PaperSignatureData
			{
				Succeeded = outcome.Succeeded,
				Error = outcome.Succeeded ? null : outcome.Error,
				SignatureRecordId = outcome.Succeeded ? outcome.Signature?.Record?.SignatureRecordId : null
			}};
			result.Status = outcome.Succeeded ? ResponseHelper.Success : ResponseHelper.Failure;
			ResponseHelper.PopulateV4ResponseData(result);
			if (outcome.Succeeded)
				return Ok(result);
			return outcome.Error == PaperSignatures.SubjectNotFound || outcome.Error == PaperSignatures.Unsupported ? NotFound() : BadRequest(result);
		}
	}

	public class PaperSignatureInput
	{
		public int Kind { get; set; }
		public string SubjectId { get; set; }
		/// <summary>The name of the person who signed the paper copy (up to 200 characters).</summary>
		public string SignerName { get; set; }
		/// <summary>Optional: the revision hash the app showed; a different current revision answers 409.</summary>
		public string BoundRevisionSha256 { get; set; }
	}

	public class PaperSignatureApiResult : Resgrid.Web.Services.Models.v4.StandardApiResponseV4Base
	{
		public PaperSignatureData Data { get; set; }
	}

	public class PaperSignatureData
	{
		public bool Succeeded { get; set; }
		/// <summary>paper_signer_name_required, paper_signer_not_recorded, or a signature outcome (StepUpRequired, PasskeyRequired, InvalidRequest…).</summary>
		public string Error { get; set; }
		public int? SignatureRecordId { get; set; }
	}
}
