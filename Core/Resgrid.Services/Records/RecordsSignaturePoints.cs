using System;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Signatures;

namespace Resgrid.Services.Records
{
	/// <summary>Shared pieces of the Records signature points (e-Sign §20).</summary>
	internal static class RecordsSignaturePointText
	{
		private static readonly ResourceManager Strings = new ResourceManager(typeof(Resgrid.Localization.Areas.User.Records.Records).FullName, typeof(Resgrid.Localization.Areas.User.Records.Records).Assembly);

		/// <summary>A Records resx string in the member's language (English when the language has none).</summary>
		public static string Get(string key)
		{
			string value = null;
			try { value = Strings.GetString(key, CultureInfo.CurrentUICulture); }
			catch (MissingManifestResourceException) { }
			return value ?? Strings.GetString(key, CultureInfo.GetCultureInfo("en")) ?? key;
		}

		/// <summary>A time in an artifact, to the second and without its kind (a stored value reads back the same on every provider).</summary>
		public static string Stamp(DateTime? value) => value?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

		/// <summary>
		/// The module records the decision only for the content that was signed: the subject is described again and its artifact must still
		/// hash to what the signature covers (a change committed between the panel and the signature refuses the decision, voiding the signature).
		/// </summary>
		public static async Task RequireUnchangedAsync(ISignaturePointSource source, int departmentId, string subjectId, SignatureRecord record)
		{
			var current = await source.DescribeAsync(departmentId, null, subjectId);
			if (current == null || record == null || !string.Equals(current.ArtifactSha256, record.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("The subject changed while it was being signed. Reload it and sign again.");
		}
	}

	/// <summary>
	/// §20: a Signature field of a department Record definition signed at L1 (attest). SubjectId is "{recordId}:{fieldKey}" (a field of a
	/// non-repeating section of the record's pinned definition version). The artifact binds the record, the field (key and label as pinned)
	/// and the record's current revision and its checksum; a record with no revision yet (a draft) binds its draft reference instead, so the
	/// signature on a draft stands for that draft and the first finalized revision asks for its own. The signature is the evidence: nothing
	/// changes on the record. Members who may view and edit the record sign (its author or owner, a department administrator, or an amender
	/// while an amendment is open, all holding Record_Create), never on a voided or cancelled record. The draft form's checkbox stays the
	/// author's own acknowledgement.
	/// </summary>
	public sealed class RecordFieldSignatureSource : SignaturePointSourceBase
	{
		private readonly IRmsOperationalRecordsRepository _records;
		private readonly IRmsRecordDefinitionVersionsRepository _versions;
		private readonly IRmsRevisionsRepository _revisions;
		private readonly IRecordsAuthorizationService _authorization;

		public RecordFieldSignatureSource(IRmsOperationalRecordsRepository records, IRmsRecordDefinitionVersionsRepository versions, IRmsRevisionsRepository revisions,
			IRecordsAuthorizationService authorization)
		{
			_records = records;
			_versions = versions;
			_revisions = revisions;
			_authorization = authorization;
		}

		public override SignatureUse Use => SignatureUse.RecordFieldSignature;

		/// <summary>The subject id of a record's Signature field.</summary>
		public static string SubjectIdFor(string recordId, string fieldKey) => recordId + ":" + fieldKey;

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var separator = subjectId?.IndexOf(':') ?? -1;
			if (separator <= 0 || separator >= subjectId.Length - 1)
				return null;
			var recordId = subjectId.Substring(0, separator);
			var fieldKey = subjectId.Substring(separator + 1);

			var record = await _records.GetByIdForDepartmentAsync(departmentId, recordId);
			if (record == null || record.DepartmentId != departmentId || record.DeletedOn.HasValue || record.RecordType != null || RmsDefinitionKeys.IsSystemKey(record.DefinitionKey))
				return null;
			var version = await _versions.GetAsync(departmentId, RecordDefinitionKeys.NormalizeKey(record.DefinitionKey), record.DefinitionVersion);
			var schema = version?.Schema;
			var field = schema?.FindField(fieldKey);
			// One signature per field: a Signature field in a repeating section has a value per row, which this subject cannot name.
			if (field == null || field.Type != RmsFieldType.Signature || !string.Equals(field.Key, fieldKey, StringComparison.Ordinal) || schema.SectionOf(fieldKey)?.Repeating != false)
				return null;

			RmsRevision revision = null;
			if (!string.IsNullOrWhiteSpace(record.CurrentRevisionId))
			{
				revision = await _revisions.GetByIdForDepartmentAsync(departmentId, record.CurrentRevisionId);
				if (revision != null && !string.Equals(revision.RecordId, record.RmsOperationalRecordId, StringComparison.Ordinal))
					revision = null;
			}

			var artifact = Artifact(("record", record.RmsOperationalRecordId), ("definition", record.DefinitionKey), ("definitionVersion", record.DefinitionVersion),
				("field", field.Key), ("fieldLabel", field.Label), ("number", record.RecordNumber), ("draftReference", record.DraftReference),
				("revision", revision?.RmsRevisionId), ("revisionChecksum", revision?.Checksum?.ToLowerInvariant()));
			var label = (field.Label ?? field.Key) + " (" + (record.RecordNumber ?? record.DraftReference ?? record.RmsOperationalRecordId) + ")";
			var revisionId = revision?.RmsRevisionId ?? "draft";
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revisionId, artifact, label, false);

			var state = (RmsRecordState)record.State;
			if (RmsLifecycle.IsTerminal(state) || record.PurgedOn.HasValue)
				return Subject(revisionId, artifact, label, false, Reason("NotReady"), hidden: true);

			var canSign = await CanViewAndEditAsync(departmentId, userId, record);
			return Subject(revisionId, artifact, label, canSign, Reason("NotAllowed"), hidden: !canSign);
		}

		/// <summary>The web editor's rule (RecordsController.CanEditRecord) plus the per-record visibility check.</summary>
		private async Task<bool> CanViewAndEditAsync(int departmentId, string userId, RmsOperationalRecord record)
		{
			if (!await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.CreateRecord))
				return false;
			if (!await _authorization.CanUserViewRecordAsync(userId, record.RmsOperationalRecordId, departmentId))
				return false;
			if (string.Equals(record.OwnerUserId, userId, StringComparison.OrdinalIgnoreCase) || string.Equals(record.AuthorUserId, userId, StringComparison.OrdinalIgnoreCase))
				return true;
			if (await _authorization.IsDepartmentAdminAsync(userId, departmentId))
				return true;
			return record.AmendsRevisionId != null && await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.AmendRecords);
		}
	}

	/// <summary>
	/// §20: issuing an approved permit is an L2 signature; the signature is the issuance (the permit moves to Issued after it is stored, with
	/// the effective and expiry dates saved on the permit, or from the signing day for the permit type's validity when none are saved). The
	/// artifact is what was approved and what issuance never changes: the permit's identity, type, occupancy, description, conditions, hot work
	/// assignments and the approval (who, when). The applicant's details and review notes are ADP-protected and stay out of it. A prevention
	/// administrator signs while the permit is Approved.
	/// </summary>
	public sealed class PermitIssuanceSignatureSource : SignaturePointSourceBase
	{
		private readonly IRmsPermitsRepository _permits;
		private readonly IRecordsAuthorizationService _authorization;
		private readonly Lazy<RecordsPreventionGate> _gate;
		private readonly Lazy<IRecordsPermitsService> _service;

		public PermitIssuanceSignatureSource(IRmsPermitsRepository permits, IRecordsAuthorizationService authorization, Lazy<RecordsPreventionGate> gate, Lazy<IRecordsPermitsService> service)
		{
			_permits = permits;
			_authorization = authorization;
			_gate = gate;
			_service = service;
		}

		public override SignatureUse Use => SignatureUse.PermitIssuance;

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var permit = await _permits.GetByIdForDepartmentAsync(departmentId, subjectId);
			if (permit == null || permit.DepartmentId != departmentId || permit.DeletedOn.HasValue)
				return null;

			var artifact = Artifact(("permit", permit.RmsPermitId), ("number", permit.PermitNumber), ("type", permit.RmsPermitTypeId), ("occupancy", permit.RmsOccupancyId),
				("description", permit.Description), ("conditions", permit.Conditions), ("workArea", permit.WorkArea), ("operator", permit.OperatorUserId),
				("authorizedBy", permit.AuthorizedByUserId), ("appliedOn", RecordsSignaturePointText.Stamp(permit.AppliedOn)), ("approvedBy", permit.ReviewedByUserId),
				("approvedOn", RecordsSignaturePointText.Stamp(permit.ReviewedOn)));
			var revisionId = "approved:" + (RecordsSignaturePointText.Stamp(permit.ReviewedOn) ?? "none");
			var label = permit.PermitNumber ?? permit.RmsPermitId;
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revisionId, artifact, label, false);

			var state = (RmsPermitState)permit.State;
			if (state != RmsPermitState.Approved)
			{
				var decided = state == RmsPermitState.Issued || state == RmsPermitState.Expired || state == RmsPermitState.Revoked || (state == RmsPermitState.Closed && permit.IssuedOn.HasValue);
				return Subject(revisionId, artifact, label, false, Reason(decided ? "Decided" : "NotReady"), hidden: true);
			}

			var admin = await _gate.Value.IsEnabledAsync(departmentId, RecordsPreventionModule.Permits) && await _authorization.IsActiveMemberAsync(userId, departmentId) &&
				await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.RecordsPreventionAdmin);
			return Subject(revisionId, artifact, label, admin, Reason("NotAllowed"), hidden: !admin);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			await RecordsSignaturePointText.RequireUnchangedAsync(this, departmentId, subjectId, record);
			await _service.Value.TransitionAsync(departmentId, userId, subjectId, RmsPermitState.Issued, null, null, null, cancellationToken);
		}
	}

	/// <summary>
	/// §20: approving an investigation case's findings is an L2 signature; the signature is the approval (RecordsInvestigationsService
	/// .ApproveFindingsAsync runs after it is stored). The findings text is ADP-protected (Tier 1), so the artifact binds the findings version
	/// instead of the text: who recorded them and when (recording findings always restamps both and clears an approval), with the cause
	/// classification and the amendment recommendation recorded with them. A Lead or Reviewer on the case with RecordRestricted_View signs
	/// while the findings await approval; their author never does.
	/// </summary>
	public sealed class InvestigationFindingsApprovalSignatureSource : SignaturePointSourceBase
	{
		private readonly IRmsInvestigationCasesRepository _cases;
		private readonly IRmsInvestigationCaseMembersRepository _members;
		private readonly IRecordsAuthorizationService _authorization;
		private readonly Lazy<RecordsPreventionGate> _gate;
		private readonly Lazy<IRecordsInvestigationsService> _service;

		public InvestigationFindingsApprovalSignatureSource(IRmsInvestigationCasesRepository cases, IRmsInvestigationCaseMembersRepository members, IRecordsAuthorizationService authorization,
			Lazy<RecordsPreventionGate> gate, Lazy<IRecordsInvestigationsService> service)
		{
			_cases = cases;
			_members = members;
			_authorization = authorization;
			_gate = gate;
			_service = service;
		}

		public override SignatureUse Use => SignatureUse.InvestigationFindingsApproval;

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var investigation = await _cases.GetByIdForDepartmentAsync(departmentId, subjectId);
			if (investigation == null || investigation.DepartmentId != departmentId || investigation.DeletedOn.HasValue)
				return null;

			var artifact = Artifact(("case", investigation.RmsInvestigationCaseId), ("number", investigation.CaseNumber), ("findingsAuthor", investigation.FindingsAuthorUserId),
				("findingsRecordedOn", RecordsSignaturePointText.Stamp(investigation.FindingsRecordedOn)), ("cause", investigation.CauseClassification),
				("recommendsIncidentAmendment", investigation.RecommendsIncidentAmendment));
			var revisionId = "findings:" + (RecordsSignaturePointText.Stamp(investigation.FindingsRecordedOn) ?? "none");
			var label = investigation.CaseNumber ?? investigation.RmsInvestigationCaseId;
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revisionId, artifact, label, false);

			// Case-level authorization as the service applies it: the module on, RecordRestricted_View, an active Lead or Reviewer membership.
			var role = await RoleAsync(departmentId, userId, investigation.RmsInvestigationCaseId);
			var reviewer = role == RmsInvestigationRole.Lead || role == RmsInvestigationRole.Reviewer;
			if (!reviewer)
				return Subject(revisionId, artifact, label, false, Reason("NotAllowed"), hidden: true);
			if (investigation.IsClosed || investigation.State != (int)RmsInvestigationCaseState.PendingReview || !investigation.FindingsRecordedOn.HasValue)
				return Subject(revisionId, artifact, label, false, Reason(investigation.FindingsApprovedOn.HasValue ? "Decided" : "NotReady"), hidden: true);
			if (string.Equals(investigation.FindingsAuthorUserId, userId, StringComparison.Ordinal))
				return Subject(revisionId, artifact, label, false, Reason("Separation"));
			return Subject(revisionId, artifact, label, true);
		}

		private async Task<RmsInvestigationRole?> RoleAsync(int departmentId, string userId, string caseId)
		{
			if (!await _gate.Value.IsEnabledAsync(departmentId, RecordsPreventionModule.Investigations))
				return null;
			if (!await _authorization.IsActiveMemberAsync(userId, departmentId) || !await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.ViewRestrictedRecords))
				return null;
			var membership = (await _members.GetForCaseAsync(departmentId, caseId) ?? Enumerable.Empty<RmsInvestigationCaseMember>())
				.FirstOrDefault(m => m != null && m.UserId == userId && m.IsActive);
			return membership == null ? null : (RmsInvestigationRole)membership.Role;
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			await RecordsSignaturePointText.RequireUnchangedAsync(this, departmentId, subjectId, record);
			await _service.Value.ApproveFindingsAsync(departmentId, userId, subjectId, cancellationToken);
		}
	}

	/// <summary>
	/// §20: the department's release approver (setting 77, RecordsDisclosureConfig.ReleaseApproverUserId) approves a disclosure production at
	/// L2, bound to the production's checksum (a production is immutable; release only stamps who released it and how). The signature changes
	/// nothing itself: RecordsDisclosureService.ReleaseAsync refuses the release until the approver has signed the production's current
	/// checksum. Hidden when no approver is set; other custodians see why the release waits.
	/// </summary>
	public sealed class DisclosureReleaseApprovalSignatureSource : SignaturePointSourceBase
	{
		private readonly IRmsDisclosureProductionsRepository _productions;
		private readonly IRmsDisclosureRequestsRepository _requests;
		private readonly IDepartmentSettingsService _settings;
		private readonly IRecordsAuthorizationService _authorization;

		public DisclosureReleaseApprovalSignatureSource(IRmsDisclosureProductionsRepository productions, IRmsDisclosureRequestsRepository requests, IDepartmentSettingsService settings,
			IRecordsAuthorizationService authorization)
		{
			_productions = productions;
			_requests = requests;
			_settings = settings;
			_authorization = authorization;
		}

		public override SignatureUse Use => SignatureUse.DisclosureReleaseApproval;

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var production = await _productions.GetByIdForDepartmentAsync(departmentId, subjectId);
			if (production == null || production.DepartmentId != departmentId || string.IsNullOrWhiteSpace(production.Checksum))
				return null;
			var request = await _requests.GetByIdForDepartmentAsync(departmentId, production.DisclosureRequestId);
			if (request == null || request.DepartmentId != departmentId || request.DeletedOn.HasValue)
				return null;

			var checksum = production.Checksum.ToLowerInvariant();
			var artifact = Artifact(("production", production.RmsDisclosureProductionId), ("request", production.DisclosureRequestId), ("requestNumber", request.RequestNumber),
				("productionNumber", production.ProductionNumber), ("redactionProfile", production.RedactionProfile), ("recordCount", production.RecordCount),
				("withheldFieldCount", production.WithheldFieldCount), ("checksum", checksum), ("preparedBy", production.PreparedByUserId),
				("preparedOn", RecordsSignaturePointText.Stamp(production.PreparedOn)));
			var label = (request.RequestNumber ?? production.DisclosureRequestId) + " #" + production.ProductionNumber.ToString(CultureInfo.InvariantCulture);
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(checksum, artifact, label, false);

			var approver = (await _settings.GetRecordsDisclosureConfigAsync(departmentId))?.ReleaseApproverUserId?.Trim();
			if (string.IsNullOrEmpty(approver))
				return Subject(checksum, artifact, label, false, Reason("NotAllowed"), hidden: true);
			if (production.ReleasedOn.HasValue)
				return Subject(checksum, artifact, label, false, Reason("Decided"), hidden: true);
			if (request.ClosedOn.HasValue)
				return Subject(checksum, artifact, label, false, Reason("NotReady"), hidden: true);

			if (!string.Equals(approver, userId, StringComparison.OrdinalIgnoreCase))
			{
				// A custodian sees that the release waits for the approver; anyone else is not shown the production at all.
				var custodian = await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.ManageRecordDisclosures);
				return Subject(checksum, artifact, label, false, RecordsSignaturePointText.Get("DisclosureReleaseApprovalRequired"), hidden: !custodian);
			}

			var active = await _authorization.IsActiveMemberAsync(userId, departmentId);
			return Subject(checksum, artifact, label, active, Reason("NotAllowed"), hidden: !active);
		}
	}

	/// <summary>
	/// §20: a department administrator accepts an external order connector's source terms at L1; the signature is the acknowledgment
	/// (RecordDeploymentConnectorsService.AcknowledgeTermsAsync runs after it is stored). The artifact is what the terms are accepted for: the
	/// connector, its provider, the feed root and where the terms are. Pointing the connector at another feed root clears the acknowledgment
	/// (the module's rule) and the new feed root is a new artifact to sign. Signable while the terms are unacknowledged and recorded.
	/// </summary>
	public sealed class ConnectorTermsAcceptanceSignatureSource : SignaturePointSourceBase
	{
		private readonly IRmsExternalOrderConnectorsRepository _connectors;
		private readonly IRecordsAuthorizationService _authorization;
		private readonly Lazy<IRecordDeploymentConnectorsService> _service;

		public ConnectorTermsAcceptanceSignatureSource(IRmsExternalOrderConnectorsRepository connectors, IRecordsAuthorizationService authorization, Lazy<IRecordDeploymentConnectorsService> service)
		{
			_connectors = connectors;
			_authorization = authorization;
			_service = service;
		}

		public override SignatureUse Use => SignatureUse.ConnectorTermsAcceptance;

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var connector = await _connectors.GetByIdForDepartmentAsync(departmentId, subjectId);
			if (connector == null || connector.DepartmentId != departmentId || connector.DeletedOn.HasValue)
				return null;

			var artifact = Artifact(("connector", connector.RmsExternalOrderConnectorId), ("provider", connector.ProviderKey), ("baseUrl", connector.BaseUrl),
				("termsReference", connector.TermsReference));
			var revisionId = SignaturePolicy.HashArtifact(artifact);
			var label = connector.Name ?? connector.RmsExternalOrderConnectorId;
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revisionId, artifact, label, false);

			if (!await _authorization.IsDepartmentAdminAsync(userId, departmentId))
				return Subject(revisionId, artifact, label, false, Reason("NotAllowed"), hidden: true);
			if (connector.TermsAcknowledgedOn.HasValue)
				return Subject(revisionId, artifact, label, false, Reason("Decided"), hidden: true);
			if (string.IsNullOrWhiteSpace(connector.TermsReference))
				return Subject(revisionId, artifact, label, false, RecordsSignaturePointText.Get("ConnectorTermsReferenceRequired"));
			return Subject(revisionId, artifact, label, true);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			await RecordsSignaturePointText.RequireUnchangedAsync(this, departmentId, subjectId, record);
			await _service.Value.AcknowledgeTermsAsync(departmentId, userId, subjectId, cancellationToken);
		}
	}
}
