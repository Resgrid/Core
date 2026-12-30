using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// e-Sign §20 signature points for apps: read a point (statement, content code, level, who signed) and sign it. The proof is the session's
	/// recent step-up or reauthentication (<see cref="ApiSignatureProof"/>); a use that needs L2 without one answers 403 "step_up_required"
	/// so the app runs its step-up and retries. Built for Omni; the older apps are not changed.
	/// </summary>
	public partial class SignaturesController
	{
		/// <summary>The signature point of one subject for this member; 404 when the kind has no point or the subject is not theirs to see.</summary>
		[HttpGet("GetSignaturePoint")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<SignaturePointApiResult>> GetSignaturePoint(int kind, string subjectId)
		{
			if (_points == null || !Enum.IsDefined(typeof(SignatureSubjectKinds), kind))
				return NotFound();
			var point = await _points.GetAsync(DepartmentId, UserId, (SignatureSubjectKinds)kind, subjectId);
			if (point?.Subject == null || (point.Subject.Hidden && point.Signatures.Count == 0))
				return NotFound();

			var result = new SignaturePointApiResult { Data = ToData(point) };
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>Signs the subject's current content at the point (the content code the member saw must still match).</summary>
		[HttpPost("SignPoint")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<SignaturePointApiResult>> SignPoint([FromBody] SignPointInput input, CancellationToken cancellationToken)
		{
			if (_points == null || input == null || !Enum.IsDefined(typeof(SignatureSubjectKinds), input.Kind))
				return NotFound();
			var kind = (SignatureSubjectKinds)input.Kind;
			var before = await _points.GetAsync(DepartmentId, UserId, kind, input.SubjectId);
			if (before?.Subject == null)
				return NotFound();
			// The app shows the content code; a subject that changed since then is signed only after the member sees the new content.
			if (!string.IsNullOrWhiteSpace(input.ArtifactSha256) && !string.Equals(input.ArtifactSha256.Trim(), before.Subject.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
				return Conflict();

			var proof = await ApiSignatureProof.BuildAsync(HttpContext, UserId, DepartmentId, _evidence, _mfaPolicy, cancellationToken);
			var signed = await _points.SignAsync(DepartmentId, UserId, kind, input.SubjectId, proof, cancellationToken);
			if (signed.NeedsStepUp)
				return StatusCode(StatusCodes.Status403Forbidden, new { error = "step_up_required" });
			if (!signed.Succeeded)
				return signed.Refusal switch
				{
					SignaturePointRefusals.NotFound or SignaturePointRefusals.UnknownPoint => NotFound(),
					SignaturePointRefusals.AlreadySigned => Conflict(),
					_ => StatusCode(StatusCodes.Status403Forbidden, new { error = "signature_refused" })
				};

			var result = new SignaturePointApiResult { Data = ToData(await _points.GetAsync(DepartmentId, UserId, kind, input.SubjectId) ?? before) };
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private static SignaturePointData ToData(SignaturePointView point) => new SignaturePointData
		{
			Kind = (int)point.Kind,
			SubjectId = point.SubjectId,
			UseKey = point.Use?.Key,
			Title = point.Subject.Title,
			StatementText = point.Subject.Statement,
			RevisionId = point.Subject.RevisionId,
			ArtifactSha256 = point.Subject.ArtifactSha256,
			ContentCode = SignaturePolicy.ShortCode(point.Subject.ArtifactSha256),
			RequiredLevel = (int)point.RequiredLevel,
			CanSign = point.Subject.CanSign && !point.SignedByMember,
			CannotSignReason = point.Subject.CannotSignReason,
			SignedByMember = point.SignedByMember,
			Signatures = point.Signatures.Select(s => new SignaturePointSignatureData
			{
				SignatureRecordId = s.Record.SignatureRecordId,
				SignerName = s.Record.SignerNameSnapshot,
				Level = s.Record.Level,
				SignedOn = s.Record.SignedOn,
				State = (int)s.State
			}).ToList()
		};
	}

	public class SignPointInput
	{
		public int Kind { get; set; }
		public string SubjectId { get; set; }
		/// <summary>The content hash the member saw (optional; a mismatch answers 409).</summary>
		public string ArtifactSha256 { get; set; }
	}

	public class SignaturePointApiResult : Resgrid.Web.Services.Models.v4.StandardApiResponseV4Base
	{
		public SignaturePointData Data { get; set; }
	}

	public class SignaturePointData
	{
		public int Kind { get; set; }
		public string SubjectId { get; set; }
		public string UseKey { get; set; }
		public string Title { get; set; }
		public string StatementText { get; set; }
		public string RevisionId { get; set; }
		public string ArtifactSha256 { get; set; }
		public string ContentCode { get; set; }
		public int RequiredLevel { get; set; }
		public bool CanSign { get; set; }
		public string CannotSignReason { get; set; }
		public bool SignedByMember { get; set; }
		public List<SignaturePointSignatureData> Signatures { get; set; } = new List<SignaturePointSignatureData>();
	}

	public class SignaturePointSignatureData
	{
		public int SignatureRecordId { get; set; }
		public string SignerName { get; set; }
		public int Level { get; set; }
		public DateTime SignedOn { get; set; }
		public int State { get; set; }
	}
}
