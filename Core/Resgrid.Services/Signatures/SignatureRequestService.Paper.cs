using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.Signatures;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// "Signed on paper" (owner decision 2026-12-07): typed customer and occupant names are no longer taken. When the person signed a paper
	/// copy instead of signing in Resgrid, the member records the person's name with their own attestation (L1), bound to the subject's
	/// revision hash like an external signature would be, and the module keeps the name in its existing field.
	/// </summary>
	public partial class SignatureRequestService
	{
		/// <summary>The longest name a module field keeps (the time report's customer and the inspection's occupant representative).</summary>
		public const int PaperSignerNameMaxLength = 200;

		private ISignaturePaperTarget PaperTargetFor(SignatureSubjectKinds kind) => _sources.OfType<ISignaturePaperTarget>().FirstOrDefault(t => t.Kind == kind);

		public bool SupportsPaperSignature(SignatureSubjectKinds kind) => PaperTargetFor(kind) != null;

		public async Task<PaperSignatureResult> RecordPaperSignatureAsync(int departmentId, SignatureSubjectKinds kind, string subjectId, string signerName, string userId,
			SignatureProof proof, CancellationToken cancellationToken = default)
		{
			var name = signerName?.Trim();
			if (string.IsNullOrEmpty(name) || name.Length > PaperSignerNameMaxLength)
				return new PaperSignatureResult { Error = PaperSignatures.NameRequired };

			var target = PaperTargetFor(kind);
			if (target == null || departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return new PaperSignatureResult { Error = PaperSignatures.Unsupported };

			var info = await DescribeAsync(departmentId, kind, subjectId, userId);
			var paperSubjectId = PaperSignatures.SubjectId(kind, info?.SubjectId ?? subjectId);
			if (info?.RevisionSha256 == null || paperSubjectId == null || paperSubjectId.Length > SignatureRecord.SubjectIdMaxLength)
				return new PaperSignatureResult { Error = PaperSignatures.SubjectNotFound };

			var culture = CultureInfo.CurrentUICulture.Name;
			var code = SignaturePolicy.ShortCode(info.RevisionSha256);
			var statement = target.NameIsProtected
				? SignatureTexts.Get("PointPaperSignatureAttestationProtectedStatement", culture, info.Title, code)
				: SignatureTexts.Get("PointPaperSignatureAttestationStatement", culture, name, info.Title, code);

			var signed = await _memberSignatures.SignAsync(new SignatureRequest
			{
				DepartmentId = departmentId,
				Use = SignatureUse.PaperSignatureAttestation,
				SubjectId = paperSubjectId,
				RevisionId = info.RevisionId,
				ArtifactSha256 = info.RevisionSha256,
				StatementText = statement
			}, proof, cancellationToken);
			if (signed?.Succeeded != true)
				return new PaperSignatureResult { Signature = signed, Error = (signed?.Outcome ?? SignatureOutcomes.InvalidRequest).ToString() };

			try
			{
				await target.RecordPaperSignerAsync(departmentId, info.SubjectId ?? subjectId, name, userId, cancellationToken);
			}
			catch (Exception ex)
			{
				// The module refused the name (the subject changed state or was removed): the attestation does not stand without it.
				Logging.LogException(ex, $"The paper signature on {kind} {subjectId} could not be kept by its module; the attestation is voided.");
				await OperationalSignatures.VoidQuietlyAsync(_memberSignatures, departmentId, signed, userId, "paper_signer_not_recorded");
				return new PaperSignatureResult { Signature = signed, Error = PaperSignatures.NotRecorded };
			}

			return new PaperSignatureResult { Signature = signed };
		}

		/// <summary>The subject's "signed on paper" attestations, newest first, checked against the subject's current hash.</summary>
		private async Task<List<SignatureVerification>> PaperAttestationsAsync(int departmentId, SignatureSubjectKinds kind, string subjectId, string currentSha256)
		{
			var paperSubjectId = PaperSignatures.SubjectId(kind, subjectId);
			if (paperSubjectId == null || PaperTargetFor(kind) == null)
				return new List<SignatureVerification>();
			var records = await _records.GetForSubjectAsync(departmentId, (int)SignatureSubjectKinds.PaperSignatureAttestation, paperSubjectId) ?? new List<SignatureRecord>();
			return records.Where(r => r.DepartmentId == departmentId).OrderByDescending(r => r.SignedOn).Select(r => Verify(r, currentSha256)).ToList();
		}
	}

	/// <summary>The paper attestation's subject id and refusal codes.</summary>
	public static class PaperSignatures
	{
		public const string NameRequired = "paper_signer_name_required";
		public const string Unsupported = "paper_signature_unsupported";
		public const string SubjectNotFound = "subject_not_found";
		public const string NotRecorded = "paper_signer_not_recorded";

		/// <summary>"{subject kind}:{subject id}", so one attestation kind serves every external signature subject.</summary>
		public static string SubjectId(SignatureSubjectKinds kind, string subjectId) =>
			string.IsNullOrWhiteSpace(subjectId) ? null : ((int)kind).ToString(CultureInfo.InvariantCulture) + ":" + subjectId.Trim();

		public static bool TryParse(string paperSubjectId, out SignatureSubjectKinds kind, out string subjectId)
		{
			kind = default;
			subjectId = null;
			var colon = paperSubjectId?.IndexOf(':') ?? -1;
			if (colon <= 0 || colon == paperSubjectId.Length - 1 ||
				!int.TryParse(paperSubjectId.Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
				return false;
			kind = (SignatureSubjectKinds)value;
			subjectId = paperSubjectId.Substring(colon + 1);
			return true;
		}
	}

	/// <summary>Verifies a "signed on paper" attestation: the subject's current revision hash, read as the attesting member.</summary>
	public sealed class PaperSignatureAttestationArtifactSource : ISignatureArtifactSource
	{
		private readonly Lazy<ISignatureRequestService> _requests;

		public PaperSignatureAttestationArtifactSource(Lazy<ISignatureRequestService> requests)
		{
			_requests = requests;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.PaperSignatureAttestation;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || !PaperSignatures.TryParse(record.SubjectId, out var kind, out var subjectId))
				return null;
			return (await _requests.Value.DescribeSubjectAsync(record.DepartmentId, kind, subjectId, record.SignerUserId))?.RevisionSha256;
		}
	}
}
