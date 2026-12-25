using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Onboarding;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// Plan §20, department import: the second approval of an import run is an L2 signature (<see cref="SignatureUse.ImportSecondApproval"/>)
	/// bound to the run's frozen approval digest. Once stored, the import approves it as the checker (ApproveAsCheckerAsync re-checks the
	/// administrator right, that the checker is not the first approver and that the digest still matches the data — a stale run refuses and the
	/// signature is voided). The artifact is the run as the first approver approved it: kind, datasets, write mode, the digest, the stated
	/// consequences and who approved it when; never the status or the second-approval stamps.
	/// </summary>
	public sealed class ImportSecondApprovalSignatureSource : SignaturePointSourceBase
	{
		private readonly IImportRunsRepository _runs;
		private readonly IDepartmentImportAccessService _access;
		private readonly Lazy<IImportApprovalService> _approval;

		public ImportSecondApprovalSignatureSource(IImportRunsRepository runs, IDepartmentImportAccessService access, Lazy<IImportApprovalService> approval)
		{
			_runs = runs;
			_access = access;
			_approval = approval;
		}

		public override SignatureUse Use => SignatureUse.ImportSecondApproval;

		public static string Artifact(ImportRun run) => Artifact(
			("kind", "import-second-approval/1"),
			("run", IncidentPointParts.Key(run.Id)),
			("workspace", IncidentPointParts.Key(run.WorkspaceId)),
			("runKind", run.Kind),
			("parent", IncidentPointParts.Key(run.ParentRunId)),
			("datasets", string.Join(",", Datasets(run))),
			("writeMode", run.WriteMode),
			("digest", IncidentPointParts.Key(run.ApprovalDigest)),
			("consequences", run.ConsequenceDecisions),
			("requestedBy", IncidentPointParts.Key(run.RequestedBy)),
			("approvedBy", IncidentPointParts.Key(run.ApprovedBy)),
			("approved", IncidentPointParts.Stamp(run.ApprovedOn)));

		private static IEnumerable<string> Datasets(ImportRun run)
		{
			try
			{
				return (JsonConvert.DeserializeObject<List<string>>(run?.DatasetIds ?? "[]") ?? new List<string>())
					.Where(d => !string.IsNullOrWhiteSpace(d)).Select(IncidentPointParts.Key).OrderBy(d => d, StringComparer.Ordinal).ToList();
			}
			catch (JsonException)
			{
				return new[] { (run?.DatasetIds ?? string.Empty).Trim() };
			}
		}

		private static ImportAuthority Authority(ImportRun run)
		{
			try
			{
				return string.IsNullOrWhiteSpace(run?.Authority) ? null : JsonConvert.DeserializeObject<ImportAuthority>(run.Authority);
			}
			catch (JsonException)
			{
				return null;
			}
		}

		/// <summary>A run the department signs off: a commit, or a staff-run rollback (the administrator's own rollback needs no checker).</summary>
		private static bool Signable(ImportRun run, ImportAuthority authority) =>
			run.Kind == (int)ImportRunKind.Commit || run.Kind == (int)ImportRunKind.Rollback && authority?.IsStaff == true;

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var run = await _runs.GetByIdAsync(departmentId, subjectId);
			if (run == null || run.DepartmentId != departmentId)
				return null;
			var authority = Authority(run);
			if (!Signable(run, authority))
				return null;

			var artifact = Artifact(run);
			var revision = IncidentPointParts.Revision(artifact);
			var label = IncidentPointParts.Short(run.Id);
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revision, artifact, label, false, hidden: true);
			if (run.Status != (int)ImportRunStatus.AwaitingChecker)
				return Subject(revision, artifact, label, false, Reason(string.IsNullOrWhiteSpace(run.SecondApprovedBy) ? "NotReady" : "Decided"), hidden: true);
			if (!await _access.CanManageAsync(departmentId, userId))
				return Subject(revision, artifact, label, false, Reason("NotAllowed"), hidden: true);
			// A staff-run import needs its staff checker first; the department's sign-off is the third signature (section 17.8).
			if (authority?.IsStaff == true && string.IsNullOrWhiteSpace(authority.StaffChecker))
				return Subject(revision, artifact, label, false, Reason("NotReady"), hidden: true);
			// Two people, not one person twice.
			if (string.Equals(run.ApprovedBy, userId, StringComparison.OrdinalIgnoreCase))
				return Subject(revision, artifact, label, false, Reason("Separation"));
			return Subject(revision, artifact, label, true);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var current = await _runs.GetByIdAsync(departmentId, subjectId, cancellationToken);
			if (current == null || !string.Equals(SignaturePolicy.HashArtifact(Artifact(current)), record?.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException(ImportText("import_run_not_awaiting_checker"));
			try
			{
				await _approval.Value.ApproveAsCheckerAsync(departmentId, userId, subjectId, cancellationToken);
			}
			catch (DepartmentImportException ex)
			{
				throw new InvalidOperationException(ImportText(ex.Code), ex);
			}
		}

		/// <summary>The import's own text for a refusal code (DepartmentImport "Error.{code}").</summary>
		public static string ImportText(string code) =>
			IncidentPointParts.ModuleText(typeof(Resgrid.Localization.Areas.User.DepartmentImport.DepartmentImport), "Error." + code) ??
			IncidentPointParts.ModuleText(typeof(Resgrid.Localization.Areas.User.DepartmentImport.DepartmentImport), "Error.Generic") ?? code;
	}

	/// <summary>
	/// Plan §20, training: a reviewer's verification of a member's training submission is an L2 signature
	/// (<see cref="SignatureUse.TrainingSubmissionVerification"/>) taken inside the approval (TrainingSubmissionService) before the record is
	/// verified, because the decision carries the reviewer's corrected hours. The artifact is the submission as approved: the record, the member,
	/// what and when, the hours as approved, the CE details and the evidence files' hashes. Verification stores exactly those hours and changes
	/// none of the rest, so the artifact recomputed from the stored record matches.
	/// </summary>
	public static class TrainingSubmissionSignature
	{
		public const string StepUpRequired = "training_submission_step_up_required";

		/// <summary>The hours the approval stores: the reviewer's correction (rounded as the ledger rounds it) or the submitted hours.</summary>
		public static decimal ApprovedHours(LearningRecord record, decimal? hours) =>
			hours.HasValue ? Math.Round(hours.Value, 2, MidpointRounding.AwayFromZero) : record?.Hours ?? 0m;

		/// <summary>The evidence of a submission among <paramref name="files"/> (linked files, or the legacy single evidence file).</summary>
		public static IEnumerable<LearningRecordFile> EvidenceOf(LearningRecord record, IEnumerable<LearningRecordFile> files) =>
			record == null ? Enumerable.Empty<LearningRecordFile>() : (files ?? Enumerable.Empty<LearningRecordFile>()).Where(f => f != null &&
				(f.LearningRecordId == record.LearningRecordId || !f.LearningRecordId.HasValue && record.EvidenceFileId == f.LearningRecordFileId));

		/// <summary>The canonical submission text (pure).</summary>
		public static string Artifact(LearningRecord record, decimal hours, IEnumerable<LearningRecordFile> evidence)
		{
			var parts = new List<(string, object)>
			{
				("kind", "training-submission-verification/1"),
				("record", record?.LearningRecordId),
				("member", IncidentPointParts.Key(record?.UserId)),
				("title", record?.Title),
				("course", record?.CourseCode),
				("completed", IncidentPointParts.Stamp(record?.CompletedOn)),
				("started", IncidentPointParts.Stamp(record?.StartedOn)),
				("ended", IncidentPointParts.Stamp(record?.EndedOn)),
				("hours", IncidentPointParts.Number(hours)),
				("category", record?.CategoryId),
				("method", record?.MethodOfTraining),
				("ceProvider", record?.CeProvider),
				("ceCourse", record?.CeCourseNumber),
				("ceHours", IncidentPointParts.Number(record?.CeHours))
			};
			foreach (var file in EvidenceOf(record, evidence).GroupBy(f => f.LearningRecordFileId).Select(g => g.First()).OrderBy(f => f.LearningRecordFileId))
				parts.Add(("evidence", string.IsNullOrWhiteSpace(file.Sha256)
					? "file:" + file.LearningRecordFileId.ToString(CultureInfo.InvariantCulture) + "|" + file.SizeBytes.ToString(CultureInfo.InvariantCulture)
					: file.Sha256.Trim().ToLowerInvariant()));
			return SignaturePointSourceBase.Artifact(parts.ToArray());
		}

		public static string Hash(LearningRecord record, decimal hours, IEnumerable<LearningRecordFile> evidence) =>
			SignaturePolicy.HashArtifact(Artifact(record, hours, evidence));

		/// <summary>The submission as the statement names it.</summary>
		public static string Label(LearningRecord record) =>
			string.IsNullOrWhiteSpace(record?.Title) ? "#" + (record?.LearningRecordId ?? 0).ToString(CultureInfo.InvariantCulture) : record.Title.Trim();

		/// <summary>
		/// Signs the verification of <paramref name="record"/> with <paramref name="hours"/> as approved (L2: the proof must carry a fresh step-up
		/// or passkey). The caller checks <see cref="SignatureResult.Succeeded"/> before it verifies and voids the signature when it does not.
		/// </summary>
		public static Task<SignatureResult> SignAsync(ISignatureService signatures, int departmentId, LearningRecord record, decimal hours,
			IEnumerable<LearningRecordFile> evidence, SignatureProof proof, CancellationToken cancellationToken = default)
		{
			var artifact = Artifact(record, hours, evidence);
			var hash = SignaturePolicy.HashArtifact(artifact);
			var statement = Resgrid.Localization.Areas.User.Signatures.SignatureTexts.Get("PointTrainingSubmissionVerificationStatement",
				CultureInfo.CurrentUICulture.Name, Label(record), SignaturePolicy.ShortCode(hash));
			if (statement.Length > SignatureRecord.StatementMaxLength)
				statement = statement.Substring(0, SignatureRecord.StatementMaxLength);
			return signatures.SignAsync(new SignatureRequest
			{
				DepartmentId = departmentId,
				Use = SignatureUse.TrainingSubmissionVerification,
				SubjectId = record.LearningRecordId.ToString(CultureInfo.InvariantCulture),
				RevisionId = IncidentPointParts.Revision(artifact),
				ArtifactSha256 = hash,
				StatementText = statement
			}, proof, cancellationToken);
		}
	}

	/// <summary>Verifies a training submission verification: recomputes the submission artifact from the stored record and its evidence.</summary>
	public sealed class TrainingSubmissionVerificationArtifactSource : ISignatureArtifactSource
	{
		private readonly Lazy<ILearningRecordService> _records;

		public TrainingSubmissionVerificationArtifactSource(Lazy<ILearningRecordService> records)
		{
			_records = records;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.TrainingSubmissionVerification;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || !int.TryParse(record.SubjectId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
				return null;
			var stored = await _records.Value.GetRecordAsync(record.DepartmentId, id);
			if (stored == null || stored.DepartmentId != record.DepartmentId || !TrainingSubmissionRules.IsSubmission(stored))
				return null;
			var files = await _records.Value.GetEvidenceFilesAsync(record.DepartmentId, new[] { id }) ?? new List<LearningRecordFile>();
			return TrainingSubmissionSignature.Hash(stored, stored.Hours, files);
		}
	}
}
