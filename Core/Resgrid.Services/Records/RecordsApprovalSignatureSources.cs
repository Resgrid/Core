using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Signatures;

namespace Resgrid.Services.Records
{
	/// <summary>
	/// S0: verifies an incident report approval signature (SignatureSubjectKinds.IncidentReportApproval): the signed revision's checksum, which
	/// never changes once written. SubjectId is the report id, RevisionId the revision the approver finalized.
	/// </summary>
	public sealed class IncidentReportApprovalArtifactSource : ISignatureArtifactSource
	{
		private readonly IRmsRevisionsRepository _revisions;

		public IncidentReportApprovalArtifactSource(IRmsRevisionsRepository revisions)
		{
			_revisions = revisions;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.IncidentReportApproval;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || string.IsNullOrWhiteSpace(record.RevisionId) || record.RevisionId.Length > 64)
				return null;
			var revision = await _revisions.GetByIdForDepartmentAsync(record.DepartmentId, record.RevisionId.Trim());
			if (revision == null || revision.DepartmentId != record.DepartmentId || !string.Equals(revision.RecordId, record.SubjectId, StringComparison.Ordinal))
				return null;
			return revision.Checksum?.ToLowerInvariant();
		}
	}

	/// <summary>
	/// S0: approving an operational record is an L2 signature; the signature is the approval (the record moves to Approved after it is stored).
	/// The artifact is the record's identity and review (definition, number, author, when it went for review) — the parts approval never
	/// changes, so a later read still verifies. A reviewer who is not the author and holds ApproveRecords signs while the record can move to
	/// Approved; RecordsService re-checks the definition's approver roles when it records the approval.
	/// </summary>
	public sealed class RecordApprovalSignatureSource : SignaturePointSourceBase
	{
		private readonly Lazy<IRecordsService> _records;
		private readonly IRecordsAuthorizationService _authorization;

		public RecordApprovalSignatureSource(Lazy<IRecordsService> records, IRecordsAuthorizationService authorization)
		{
			_records = records;
			_authorization = authorization;
		}

		public override SignatureUse Use => SignatureUse.RecordApproval;

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var record = (await _records.Value.GetAsync(departmentId, subjectId))?.Record;
			if (record == null || record.DepartmentId != departmentId)
				return null;

			var subject = new SignaturePointSubject
			{
				RevisionId = record.RowVersion.ToString(CultureInfo.InvariantCulture),
				Artifact = Artifact(("record", record.RmsOperationalRecordId), ("definition", record.DefinitionKey), ("number", record.RecordNumber),
					("author", record.AuthorUserId), ("submittedForReview", record.SubmittedForReviewOn)),
				Title = Text("Title", record.RecordNumber ?? record.RmsOperationalRecordId),
				Statement = Text("Statement", record.RecordNumber ?? record.RmsOperationalRecordId, SignaturePolicy.ShortCode(SignaturePolicy.HashArtifact(
					Artifact(("record", record.RmsOperationalRecordId), ("definition", record.DefinitionKey), ("number", record.RecordNumber),
						("author", record.AuthorUserId), ("submittedForReview", record.SubmittedForReviewOn)))))
			};
			if (string.IsNullOrWhiteSpace(userId))
				return subject;

			var approvable = RmsLifecycle.CanTransition((RmsLifecyclePreset)record.LifecyclePreset, (RmsRecordState)record.State, RmsRecordState.Approved);
			var author = string.Equals(record.AuthorUserId, userId, StringComparison.Ordinal);
			var permitted = approvable && !author && (await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.ApproveRecords) ||
				await _authorization.IsDepartmentAdminAsync(userId, departmentId));
			subject.CanSign = permitted;
			subject.Hidden = !permitted;
			if (!permitted && author && approvable)
				subject.CannotSignReason = Text("AuthorCannotApprove");
			return subject;
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			await _records.Value.ApproveAsync(departmentId, userId, subjectId, cancellationToken);
		}
	}
}
