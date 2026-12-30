using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// One place in a module where a member signs (e-Sign §20 "signature points"): the subject, what the signer signs and whether this member
	/// may sign it now. A source is also the subject's <see cref="ISignatureArtifactSource"/>, so verification recomputes the same artifact
	/// from the stored subject. Register a source against both interfaces; the shared panel, the web action and the v4 endpoint do the rest.
	/// </summary>
	public interface ISignaturePointSource : ISignatureArtifactSource
	{
		/// <summary>The use signed (subject kind, intent, floor, statement version).</summary>
		SignatureUse Use { get; }

		/// <summary>
		/// The subject as it stands: its revision, the canonical artifact text (hashed with <see cref="SignaturePolicy.HashArtifact"/>), the
		/// statement and whether <paramref name="userId"/> may sign it now. A null <paramref name="userId"/> asks only for the artifact
		/// (verification). Null when the subject does not exist in the department.
		/// </summary>
		Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId);

		/// <summary>
		/// Runs after the signature is stored (the module's own step, such as recording the decision the signature makes). Never called for a
		/// refused signature. A source with nothing to do returns a completed task.
		/// </summary>
		Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default);
	}

	/// <summary>What a signature point shows and signs.</summary>
	public sealed class SignaturePointSubject
	{
		/// <summary>The revision the signature binds to (a row version, a decision time, a revision id).</summary>
		public string RevisionId { get; set; }

		/// <summary>The canonical artifact text; its SHA-256 is what the signature covers.</summary>
		public string Artifact { get; set; }

		/// <summary>The panel's heading ("Approve work order WO-0042").</summary>
		public string Title { get; set; }

		/// <summary>The exact statement the signer agrees to (stored with the signature).</summary>
		public string Statement { get; set; }

		/// <summary>True when this member may sign now.</summary>
		public bool CanSign { get; set; }

		/// <summary>Why not (shown on the panel), when <see cref="CanSign"/> is false and the member should still see the panel.</summary>
		public string CannotSignReason { get; set; }

		/// <summary>Hide the panel from this member entirely (not theirs to sign, nothing signed yet).</summary>
		public bool Hidden { get; set; }

		/// <summary>The department's level for this use when it raises the floor (null: the floor).</summary>
		public int? DepartmentLevel { get; set; }

		public string ArtifactSha256 => SignaturePolicy.HashArtifact(Artifact ?? string.Empty);
	}

	/// <summary>The signature point as a page or app shows it.</summary>
	public sealed class SignaturePointView
	{
		public SignatureSubjectKinds Kind { get; set; }

		public string SubjectId { get; set; }

		public SignatureUse Use { get; set; }

		public SignaturePointSubject Subject { get; set; }

		/// <summary>The level this signature needs (the use's floor or the department's higher level).</summary>
		public SignatureLevels RequiredLevel { get; set; }

		/// <summary>The subject's signatures on this revision (valid ones first), so the panel shows "Signed".</summary>
		public List<SignatureVerification> Signatures { get; set; } = new List<SignatureVerification>();

		/// <summary>This member already signed the current revision.</summary>
		public bool SignedByMember { get; set; }
	}

	/// <summary>Why a signature point refused (beyond the shared layer's <see cref="SignatureOutcomes"/>).</summary>
	public enum SignaturePointRefusals
	{
		None = 0,
		UnknownPoint = 1,
		NotFound = 2,
		NotAllowed = 3,
		AlreadySigned = 4,
		Refused = 5,

		/// <summary>The signature was stored but the module refused the decision it makes; the signature was voided.</summary>
		ModuleRefused = 6
	}

	/// <summary>The outcome of signing at a signature point.</summary>
	public sealed class SignaturePointResult
	{
		public SignaturePointRefusals Refusal { get; set; }

		public SignatureResult Signature { get; set; }

		/// <summary>The module's reason when it refused the decision (<see cref="SignaturePointRefusals.ModuleRefused"/>).</summary>
		public string Error { get; set; }

		public bool Succeeded => Refusal == SignaturePointRefusals.None && Signature?.Succeeded == true;

		/// <summary>The member must step up (or use a passkey) and try again.</summary>
		public bool NeedsStepUp => Signature?.Outcome is SignatureOutcomes.StepUpRequired or SignatureOutcomes.PasskeyRequired;
	}

	/// <summary>Signs at any registered signature point (§20) through the shared layer (<see cref="ISignatureService"/>).</summary>
	public interface ISignaturePointService
	{
		bool IsRegistered(SignatureSubjectKinds kind);

		/// <summary>The point for the member; null when the kind has no source or the subject does not exist.</summary>
		Task<SignaturePointView> GetAsync(int departmentId, string userId, SignatureSubjectKinds kind, string subjectId);

		/// <summary>
		/// Signs the subject's current artifact for the member. The shared layer applies the level rule (step-up or passkey for L2), and the
		/// source's <see cref="ISignaturePointSource.OnSignedAsync"/> runs only after the signature is stored.
		/// </summary>
		Task<SignaturePointResult> SignAsync(int departmentId, string userId, SignatureSubjectKinds kind, string subjectId, SignatureProof proof,
			CancellationToken cancellationToken = default);
	}
}
