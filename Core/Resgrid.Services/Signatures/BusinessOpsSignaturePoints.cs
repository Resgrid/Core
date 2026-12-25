using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.CostRecovery.CalOesMars;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// Whether a member holds a Business Ops permission (DeploymentPermissionCatalog: deployments, contracts, mutual aid reimbursement) the way
	/// the pages' claims grant it: department administrators always, otherwise the department's permission row (or its no-row default)
	/// evaluated against the member's roles and group. The signature points cannot read the request's claims, so they ask this instead.
	/// </summary>
	public sealed class BusinessOpsSignerPermissions
	{
		private readonly IDepartmentsService _departments;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;

		public BusinessOpsSignerPermissions(IDepartmentsService departments, IPermissionsService permissions, IDepartmentGroupsService groups, IPersonnelRolesService roles)
		{
			_departments = departments;
			_permissions = permissions;
			_groups = groups;
			_roles = roles;
		}

		public async Task<bool> HoldsAsync(string userId, int departmentId, PermissionTypes type)
		{
			if (string.IsNullOrWhiteSpace(userId) || departmentId <= 0)
				return false;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			if (member == null || member.DepartmentId != departmentId || member.IsDeleted || member.IsDisabled.GetValueOrDefault())
				return false;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, true);
			if (member.IsAdmin.GetValueOrDefault() || string.Equals(department?.ManagingUserId, userId, StringComparison.OrdinalIgnoreCase))
				return true;

			var descriptor = DeploymentPermissionCatalog.All.FirstOrDefault(d => d.Type == type);
			if (descriptor == null)
				return false;
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, type);
			var group = await _groups.GetGroupForUserAsync(userId, departmentId);
			var roles = await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>();
			return RecordPermissionEvaluation.IsSatisfied(permission?.Action ?? (int)descriptor.NoRowDefault, permission?.Data, false, group != null && group.IsUserGroupAdmin(userId), roles);
		}
	}

	/// <summary>Reads shared by the Business Ops points.</summary>
	internal static class BusinessOpsPointReads
	{
		/// <summary>A valid signature already stands on this revision of the subject (the decision it makes has been recorded).</summary>
		public static async Task<bool> SignedOnRevisionAsync(ISignatureRecordsRepository signatures, int departmentId, SignatureSubjectKinds kind, string subjectId, string revisionId)
		{
			var records = await signatures.GetForSubjectAsync(departmentId, (int)kind, subjectId) ?? new List<SignatureRecord>();
			return records.Any(r => r != null && !r.VoidedOn.HasValue && string.Equals(r.RevisionId ?? string.Empty, revisionId ?? string.Empty, StringComparison.Ordinal));
		}

		/// <summary>The name a signature records in a module's signer field: the name the signature captured, else the member's profile name.</summary>
		public static async Task<string> SignerNameAsync(IUserProfileService profiles, SignatureRecord record, string userId)
		{
			if (!string.IsNullOrWhiteSpace(record?.SignerNameSnapshot))
				return record.SignerNameSnapshot.Trim();
			var profile = await profiles.GetProfileByUserIdAsync(userId);
			var name = profile?.FullName?.AsFirstNameLastName?.Trim();
			return string.IsNullOrWhiteSpace(name) ? userId : name;
		}

		public static bool DomainError(InvalidOperationException ex, string prefix) => ex?.Message != null && ex.Message.StartsWith(prefix, StringComparison.Ordinal);
	}

	/// <summary>
	/// §20: the contractor's signature on a deployment time report is an L2 signature that replaces the "sign as contractor" checkbox
	/// (TimeTrackingService records ContractorSignedBy/On after the signature is stored; the customer's signer is untouched). The artifact is the
	/// report as signed — its number, deployment, date, scope and every time entry's subject, type, times, breaks, mileage and allowances — and
	/// never the status, approvals or signer stamps, so approval and billing keep it valid; editing an entry is a new revision, signed again.
	/// A member who may act on the whole report (managers, or the crew or member the report covers) signs while it is not void or billed.
	/// </summary>
	public sealed class TimeReportContractorSignatureSource : SignaturePointSourceBase
	{
		private readonly Lazy<ITimeTrackingService> _timeTracking;
		private readonly Lazy<IDeploymentService> _deployments;
		private readonly Lazy<IFeatureToggleService> _flags;
		private readonly BusinessOpsSignerPermissions _permissions;
		private readonly ISignatureRecordsRepository _signatures;

		public TimeReportContractorSignatureSource(Lazy<ITimeTrackingService> timeTracking, Lazy<IDeploymentService> deployments, Lazy<IFeatureToggleService> flags,
			BusinessOpsSignerPermissions permissions, ISignatureRecordsRepository signatures)
		{
			_timeTracking = timeTracking;
			_deployments = deployments;
			_flags = flags;
			_permissions = permissions;
			_signatures = signatures;
		}

		public override SignatureUse Use => SignatureUse.TimeReportContractorSignature;

		private SignaturePointSubject Build(DeploymentTimeReport report)
		{
			var entries = (report.Entries ?? new List<DeploymentTimeEntry>()).Where(e => e != null)
				.OrderBy(e => e.SortOrder).ThenBy(e => e.DeploymentTimeEntryId, StringComparer.Ordinal).ToList();
			var parts = new List<(string, object)>
			{
				("kind", "time-report-contractor-signature/1"),
				("report", SignaturePointParts.Key(report.DeploymentTimeReportId)),
				("number", report.NumberText()),
				("deployment", SignaturePointParts.Key(report.DeploymentId)),
				("date", SignaturePointParts.Day(report.ReportDate)),
				("unit", SignaturePointParts.Key(report.DeploymentUnitId)),
				("personnel", SignaturePointParts.Key(report.DeploymentPersonnelId)),
				("incident", report.IncidentNumber),
				("resourceOrder", report.ResourceOrderNumber),
				("request", report.RequestNumber),
				("costCode", report.CostCode),
				("pointOfHire", report.PointOfHire),
				("noClear8", report.NoClear8),
				("standDown", report.UnsafeConditionsStandDown)
			};
			foreach (var e in entries)
				parts.Add(("entry", string.Join("|", SignaturePointParts.Key(e.DeploymentTimeEntryId), e.SubjectType, SignaturePointParts.Key(e.SubjectId), e.EntryType,
					SignaturePointParts.Time(e.StartTime), SignaturePointParts.Time(e.EndTime), e.PaidBreakMinutes, e.UnpaidBreakMinutes, SignaturePointParts.Number(e.Hours),
					SignaturePointParts.Number(e.MileageKm), SignaturePointParts.Number(e.FuelDeductionLitres), e.AgencySuppliedMeals ? 1 : 0, e.AgencySuppliedAccommodation ? 1 : 0,
					e.CrewSizeSnapshot, (e.CertificationCode ?? string.Empty).Trim())));
			parts.Add(("totalHours", SignaturePointParts.Number(entries.Sum(e => e.Hours))));

			var artifact = Artifact(parts.ToArray());
			return Subject(SignaturePointParts.Revision(artifact), artifact, report.NumberText(), false, hidden: true);
		}

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(subjectId))
				return null;
			var report = await _timeTracking.Value.GetTimeReportByIdAsync(subjectId, departmentId);
			if (report == null || report.DepartmentId != departmentId || report.IsDeleted)
				return null;

			var subject = Build(report);
			if (string.IsNullOrWhiteSpace(userId))
				return subject;

			if (!await _flags.Value.IsEnabledAsync(FeatureFlagKeys.Deployments, departmentId))
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			var deployment = await _deployments.Value.GetDeploymentByIdAsync(report.DeploymentId, departmentId);
			if (deployment == null)
				return null;
			var canManage = await _permissions.HoldsAsync(userId, departmentId, PermissionTypes.ManageDeployments);
			var access = await _deployments.Value.GetTimeAccessAsync(deployment, userId, canManage);
			if (!canManage && access?.CanRead != true)
				return null;
			if (report.Status is (int)DeploymentTimeReportStatuses.Void or (int)DeploymentTimeReportStatuses.Billed)
				return WorkOrderPointReads.Deny(subject, Reason("NotReady"), true);
			if (await BusinessOpsPointReads.SignedOnRevisionAsync(_signatures, departmentId, Use.SubjectKind, subjectId, subject.RevisionId))
				return WorkOrderPointReads.Deny(subject, Reason("Decided"), true);
			if (access == null || !access.CanActOn(report))
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			return WorkOrderPointReads.Allow(subject);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var report = await _timeTracking.Value.GetTimeReportByIdAsync(subjectId, departmentId);
			if (report == null || !SignaturePointParts.Unchanged(Build(report), record))
				throw new InvalidOperationException(Reason("NotReady"));
			try
			{
				// The contractor signs; the customer's signer (typed or e-signed by request) is left as it is.
				await _timeTracking.Value.SignTimeReportAsync(subjectId, departmentId, true, null, userId, record.IpAddress, record.UserAgent, cancellationToken);
			}
			catch (InvalidOperationException ex) when (BusinessOpsPointReads.DomainError(ex, "timereports_"))
			{
				throw SignaturePointParts.Refused(typeof(Resgrid.Localization.Areas.User.Deployments.Deployments), ex.Message, ex);
			}
		}
	}

	/// <summary>
	/// §20: attesting that a Business Ops compliance document is current and accurate is an L1 signature (no module decision). The artifact
	/// is the document as uploaded — its type, name, number, issuer, effective and expiry dates and the SHA-256 of the file — so replacing the
	/// file or changing its dates shows earlier attestations as changed, which is intended. A member who manages contracts attests while the
	/// document has not expired; several members may each attest.
	/// </summary>
	public sealed class ComplianceDocumentAttestationSignatureSource : SignaturePointSourceBase
	{
		private readonly Lazy<IServiceContractService> _contracts;
		private readonly Lazy<IBusinessOperationsAccessService> _access;
		private readonly BusinessOpsSignerPermissions _permissions;

		public ComplianceDocumentAttestationSignatureSource(Lazy<IServiceContractService> contracts, Lazy<IBusinessOperationsAccessService> access, BusinessOpsSignerPermissions permissions)
		{
			_contracts = contracts;
			_access = access;
			_permissions = permissions;
		}

		public override SignatureUse Use => SignatureUse.ComplianceDocumentAttestation;

		private SignaturePointSubject Build(DepartmentComplianceDocument document)
		{
			var file = document.Data != null && document.Data.Length > 0 ? Convert.ToHexString(SHA256.HashData(document.Data)).ToLowerInvariant() : string.Empty;
			var artifact = Artifact(("kind", "compliance-document-attestation/1"), ("document", document.DepartmentComplianceDocumentId), ("type", document.DocumentType),
				("name", document.Name), ("number", document.DocumentNumber), ("issuer", document.Issuer), ("effective", SignaturePointParts.Day(document.EffectiveOn)),
				("expires", SignaturePointParts.Day(document.ExpiresOn)), ("file", document.FileName), ("size", document.FileSize),
				// The file's own hash when it has one; a document without a stored file binds to when it was added.
				file.Length > 0 ? ("sha256", file) : ("added", SignaturePointParts.Time(document.AddedOn)));
			var label = string.IsNullOrWhiteSpace(document.Name) ? document.DepartmentComplianceDocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture) : document.Name.Trim();
			return Subject(SignaturePointParts.Revision(artifact), artifact, label, false, hidden: true);
		}

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			if (departmentId <= 0 || !int.TryParse(subjectId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
				return null;
			var document = await _contracts.Value.GetComplianceDocumentAsync(id, departmentId, includeData: true);
			if (document == null || document.DepartmentId != departmentId || document.IsDeleted)
				return null;

			var subject = Build(document);
			if (string.IsNullOrWhiteSpace(userId))
				return subject;

			if (!await _access.Value.CanUseContractorBillingAsync(departmentId) || !await _permissions.HoldsAsync(userId, departmentId, PermissionTypes.ManageContracts))
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			if (document.ExpiresOn.HasValue && document.ExpiresOn.Value.Date < DateTime.UtcNow.Date)
				return WorkOrderPointReads.Deny(subject, Reason("NotReady"), false);
			return WorkOrderPointReads.Allow(subject);
		}
	}

	/// <summary>
	/// §20: signing a reviewed Cal OES MARS rate profile is an L2 signature that replaces the typed "signed by" name: the profile moves to
	/// SignedLocally with the signer's own name after the signature is stored. The artifact is the submission — year, type, dates, base-rate
	/// choice, administrative rate and every rate line — and never the status, signer, observation or version, so submitting and accepting it
	/// keep it valid. A member who manages mutual aid reimbursement signs while the profile is Reviewed.
	/// </summary>
	public sealed class CalOesRateProfileSignatureSource : SignaturePointSourceBase
	{
		private readonly Lazy<ICalOesMarsService> _mars;
		private readonly Lazy<IBusinessOperationsAccessService> _access;
		private readonly BusinessOpsSignerPermissions _permissions;
		private readonly Lazy<IUserProfileService> _profiles;

		public CalOesRateProfileSignatureSource(Lazy<ICalOesMarsService> mars, Lazy<IBusinessOperationsAccessService> access, BusinessOpsSignerPermissions permissions,
			Lazy<IUserProfileService> profiles)
		{
			_mars = mars;
			_access = access;
			_permissions = permissions;
			_profiles = profiles;
		}

		public override SignatureUse Use => SignatureUse.CalOesRateProfileSignature;

		private SignaturePointSubject Build(CalOesMarsRateProfile profile)
		{
			var parts = new List<(string, object)>
			{
				("kind", "cal-oes-rate-profile-signature/1"),
				("profile", SignaturePointParts.Key(profile.CalOesMarsRateProfileId)),
				("year", profile.SubmissionYear),
				("type", profile.SubmissionType),
				("effective", SignaturePointParts.Day(profile.EffectiveOn)),
				("expires", SignaturePointParts.Day(profile.ExpiresOn)),
				("baseRateAccepted", profile.BaseRateAccepted),
				("administrativeMethod", profile.AdministrativeRateMethod),
				("administrativeRate", SignaturePointParts.Number(profile.AdministrativeRateValue)),
				("authority", profile.AuthorityProfileCode),
				("sourceUrl", profile.SourceUrl),
				("sourceDate", SignaturePointParts.Day(profile.SourceDate)),
				("sourceChecksum", profile.SourceChecksum)
			};
			foreach (var line in (profile.Lines ?? new List<CalOesMarsRateLine>()).Where(l => l != null && !l.IsDeleted)
				.OrderBy(l => l.SortOrder).ThenBy(l => l.CalOesMarsRateLineId, StringComparer.Ordinal))
				parts.Add(("line", string.Join("|", SignaturePointParts.Key(line.CalOesMarsRateLineId), line.LineKind, (line.ClassificationCode ?? string.Empty).Trim(),
					(line.ResourceCode ?? string.Empty).Trim(), (line.FemaCode ?? string.Empty).Trim(), line.Basis, SignaturePointParts.Number(line.StraightRate),
					SignaturePointParts.Number(line.OvertimeRate), line.IncludesWorkersComp ? 1 : 0, line.IncludesUnemploymentInsurance ? 1 : 0, line.PortalToPortalEligible ? 1 : 0,
					line.OvertimeEligible ? 1 : 0, line.Authority, (line.Description ?? string.Empty).Trim())));

			var artifact = Artifact(parts.ToArray());
			var type = (CalOesMarsSubmissionTypes)profile.SubmissionType;
			var label = (SignaturePointParts.ModuleText(typeof(Resgrid.Localization.Areas.User.CalOesMars.CalOesMars), "SubmissionType" + type) ?? type.ToString()) + " " +
				profile.SubmissionYear.ToString(System.Globalization.CultureInfo.InvariantCulture);
			return Subject(SignaturePointParts.Revision(artifact), artifact, label, false, hidden: true);
		}

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(subjectId))
				return null;
			var profile = await _mars.Value.GetRateProfileAsync(subjectId, departmentId);
			if (profile == null || profile.DepartmentId != departmentId || profile.IsDeleted)
				return null;

			var subject = Build(profile);
			if (string.IsNullOrWhiteSpace(userId))
				return subject;

			if (!await _access.Value.CanUseCostRecoveryAsync(departmentId) || !await _permissions.HoldsAsync(userId, departmentId, PermissionTypes.ManageMutualAidReimbursement))
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			return (CalOesMarsRateProfileStatuses)profile.Status switch
			{
				CalOesMarsRateProfileStatuses.Reviewed => WorkOrderPointReads.Allow(subject),
				CalOesMarsRateProfileStatuses.SignedLocally or CalOesMarsRateProfileStatuses.SubmittedExternal or CalOesMarsRateProfileStatuses.Accepted =>
					WorkOrderPointReads.Deny(subject, Reason("Decided"), true),
				_ => WorkOrderPointReads.Deny(subject, Reason("NotReady"), true)
			};
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var profile = await _mars.Value.GetRateProfileAsync(subjectId, departmentId);
			if (profile == null || !SignaturePointParts.Unchanged(Build(profile), record))
				throw new InvalidOperationException(Reason("NotReady"));
			var signer = await BusinessOpsPointReads.SignerNameAsync(_profiles.Value, record, userId);
			try
			{
				await _mars.Value.SetRateProfileStatusAsync(subjectId, departmentId, CalOesMarsRateProfileStatuses.SignedLocally, signer, userId, record.IpAddress, record.UserAgent, cancellationToken);
			}
			catch (InvalidOperationException ex) when (BusinessOpsPointReads.DomainError(ex, "calmars_"))
			{
				throw SignaturePointParts.Refused(typeof(Resgrid.Localization.Areas.User.CalOesMars.CalOesMars), ex.Message, ex);
			}
		}
	}

	/// <summary>
	/// §20: the responding agency's signer on a Cal OES F-42 is an L2 signature that replaces the typed RespondingSignerName: after the
	/// signature is stored the F-42 records the signer's name and the signing time. The artifact is the F-42 as prepared — the work item,
	/// the order and incident boxes, every vehicle, person, daily hours and rotation, comments and documentation-only — and never the two
	/// signer fields it writes, the incident authorizer (another party, signing later) or the attachment list. Editing the F-42 afterwards is
	/// a new revision, signed again. A member who manages mutual aid reimbursement, or who is rostered on the work item, signs while the
	/// F-42 is still prepared locally.
	/// </summary>
	public sealed class CalOesF42ResponderSignatureSource : SignaturePointSourceBase
	{
		private readonly Lazy<ICalOesMarsService> _mars;
		private readonly Lazy<IBusinessOperationsAccessService> _access;
		private readonly BusinessOpsSignerPermissions _permissions;
		private readonly Lazy<IUserProfileService> _profiles;
		private readonly ISignatureRecordsRepository _signatures;

		public CalOesF42ResponderSignatureSource(Lazy<ICalOesMarsService> mars, Lazy<IBusinessOperationsAccessService> access, BusinessOpsSignerPermissions permissions,
			Lazy<IUserProfileService> profiles, ISignatureRecordsRepository signatures)
		{
			_mars = mars;
			_access = access;
			_permissions = permissions;
			_profiles = profiles;
			_signatures = signatures;
		}

		public override SignatureUse Use => SignatureUse.CalOesF42ResponderSignature;

		private static string T(string value) => (value ?? string.Empty).Trim();

		private SignaturePointSubject Build(CalOesMarsWorkItem item, CalOesMarsF42Snapshot f)
		{
			var parts = new List<(string, object)>
			{
				("kind", "cal-oes-f42-responder-signature/1"),
				("workItem", SignaturePointParts.Key(item.CalOesMarsWorkItemId)),
				("deployment", SignaturePointParts.Key(item.DeploymentId)),
				("authority", T(f.AuthorityProfileCode)),
				("macs", T(f.MacsDesignator)),
				("agency", T(f.AgencyName)),
				("incident", T(f.IncidentName)),
				("incidentNumber", T(f.IncidentNumber)),
				("order", T(f.OrderNumber)),
				("request", T(f.RequestNumber)),
				("parentRequest", T(f.ParentRequestNumber)),
				("resourceKind", T(f.ResourceKind)),
				("resourceType", T(f.ResourceType)),
				("strikeTeam", T(f.StrikeTeamOrTaskForce)),
				("reportingLocation", T(f.ReportingLocation)),
				("pointOfHire", T(f.PointOfHire)),
				("dispatched", SignaturePointParts.Time(f.DispatchedOn)),
				("committed", SignaturePointParts.Time(f.CommittedOn)),
				("released", SignaturePointParts.Time(f.ReleasedOn)),
				("returned", SignaturePointParts.Time(f.ReturnedOn)),
				("redispatch", f.IsRedispatch),
				("previousOrder", T(f.PreviousOrderNumber)),
				("previousRequest", T(f.PreviousRequestNumber)),
				("overheadPosition", T(f.OverheadPosition)),
				("comments", T(f.Comments)),
				("lossDamage", T(f.LossDamage)),
				("supplyNumbers", T(f.SupplyNumbers)),
				("documentationOnly", f.DocumentationOnly)
			};
			foreach (var v in (f.Vehicles ?? new List<CalOesMarsF42Vehicle>()).Where(v => v != null)
				.OrderBy(v => SignaturePointParts.Key(v.DeploymentUnitId), StringComparer.Ordinal).ThenBy(v => SignaturePointParts.Key(v.DeploymentEquipmentId), StringComparer.Ordinal))
				parts.Add(("vehicle", string.Join("|", SignaturePointParts.Key(v.DeploymentUnitId), SignaturePointParts.Key(v.DeploymentEquipmentId), T(v.Kind), T(v.Designator),
					T(v.ResourceCode), T(v.FemaCode), T(v.LicensePlate), T(v.Vin), T(v.SerialNumber), SignaturePointParts.Number(v.StartOdometer), SignaturePointParts.Number(v.EndOdometer),
					SignaturePointParts.Number(v.Miles), SignaturePointParts.Number(v.CommittedHours))));
			foreach (var p in (f.Personnel ?? new List<CalOesMarsF42Person>()).Where(p => p != null)
				.OrderBy(p => SignaturePointParts.Key(p.DeploymentPersonnelId), StringComparer.Ordinal).ThenBy(p => SignaturePointParts.Key(p.UserId), StringComparer.Ordinal))
			{
				// Committed hours are derived from the committed/released times (recomputed on save), so the times are what is bound.
				parts.Add(("person", string.Join("|", SignaturePointParts.Key(p.DeploymentPersonnelId), SignaturePointParts.Key(p.UserId), T(p.Name), T(p.Rank), T(p.ClassificationCode),
					SignaturePointParts.Time(p.CommittedOn), SignaturePointParts.Time(p.ReleasedOn))));
				foreach (var day in (p.ActualHours ?? new List<CalOesMarsDailyHours>()).Where(d => d != null).OrderBy(d => d.Date))
					parts.Add(("hours", SignaturePointParts.Key(p.DeploymentPersonnelId) + "|" + SignaturePointParts.Day(day.Date) + "|" + SignaturePointParts.Number(day.Hours)));
			}
			foreach (var r in (f.Rotations ?? new List<CalOesMarsF42Rotation>()).Where(r => r != null).OrderBy(r => r.On)
				.ThenBy(r => SignaturePointParts.Key(r.OutgoingUserId), StringComparer.Ordinal).ThenBy(r => SignaturePointParts.Key(r.IncomingUserId), StringComparer.Ordinal))
				parts.Add(("rotation", SignaturePointParts.Day(r.On) + "|" + SignaturePointParts.Key(r.OutgoingUserId) + "|" + SignaturePointParts.Key(r.IncomingUserId) + "|" + r.ApprovalAttachmentId));

			var artifact = Artifact(parts.ToArray());
			var label = string.Join(" · ", new[] { T(f.RequestNumber), T(f.IncidentName).Length > 0 ? T(f.IncidentName) : T(f.IncidentNumber) }.Where(x => x.Length > 0));
			return Subject(SignaturePointParts.Revision(artifact), artifact, label.Length > 0 ? label : item.CalOesMarsWorkItemId, false, hidden: true);
		}

		private async Task<(CalOesMarsWorkItem Item, CalOesMarsF42Snapshot Snapshot)> ReadAsync(int departmentId, string subjectId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(subjectId))
				return (null, null);
			var item = await _mars.Value.GetWorkItemAsync(subjectId, departmentId);
			if (item == null || item.DepartmentId != departmentId || item.IsDeleted || item.RecordType != (int)CalOesMarsRecordTypes.F42)
				return (null, null);
			var snapshot = SignaturePointParts.Json<CalOesMarsF42Snapshot>(item.SnapshotJson);
			return snapshot == null ? (null, null) : (item, snapshot);
		}

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var (item, snapshot) = await ReadAsync(departmentId, subjectId);
			if (item == null)
				return null;

			var subject = Build(item, snapshot);
			if (string.IsNullOrWhiteSpace(userId))
				return subject;

			if (!await _access.Value.CanUseCostRecoveryAsync(departmentId))
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			var permitted = await _permissions.HoldsAsync(userId, departmentId, PermissionTypes.ManageMutualAidReimbursement) ||
				await _mars.Value.IsRosteredForWorkItemAsync(subjectId, departmentId, userId);
			if (!permitted)
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			if (!item.IsLocallyEditable)
				return WorkOrderPointReads.Deny(subject, Reason("NotReady"), true);
			if (await BusinessOpsPointReads.SignedOnRevisionAsync(_signatures, departmentId, Use.SubjectKind, subjectId, subject.RevisionId))
				return WorkOrderPointReads.Deny(subject, Reason("Decided"), true);
			return WorkOrderPointReads.Allow(subject);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var (item, current) = await ReadAsync(departmentId, subjectId);
			if (item == null || !SignaturePointParts.Unchanged(Build(item, current), record))
				throw new InvalidOperationException(Reason("NotReady"));
			var signer = await BusinessOpsPointReads.SignerNameAsync(_profiles.Value, record, userId);

			// SaveF42SnapshotAsync takes the locally authored boxes from the snapshot it is given: hand back the stored ones unchanged (no
			// personnel or vehicle edits, so nothing is recomputed) with only the responding signer and the signing time set.
			var snapshot = new CalOesMarsF42Snapshot
			{
				Comments = current.Comments,
				LossDamage = current.LossDamage,
				SupplyNumbers = current.SupplyNumbers,
				StrikeTeamOrTaskForce = current.StrikeTeamOrTaskForce,
				ReportingLocation = current.ReportingLocation,
				OverheadPosition = current.OverheadPosition,
				ResourceType = current.ResourceType,
				RespondingSignerName = signer,
				RespondingSignedOn = record.SignedOn,
				IncidentAuthorizerName = current.IncidentAuthorizerName,
				IncidentAuthorizedOn = current.IncidentAuthorizedOn,
				DocumentationOnly = current.DocumentationOnly,
				Rotations = current.Rotations ?? new List<CalOesMarsF42Rotation>(),
				ReturnedOn = current.ReturnedOn,
				Personnel = new List<CalOesMarsF42Person>(),
				Vehicles = new List<CalOesMarsF42Vehicle>()
			};
			try
			{
				await _mars.Value.SaveF42SnapshotAsync(subjectId, departmentId, snapshot, userId, record.IpAddress, record.UserAgent, cancellationToken);
			}
			catch (InvalidOperationException ex) when (BusinessOpsPointReads.DomainError(ex, "calmars_"))
			{
				throw SignaturePointParts.Refused(typeof(Resgrid.Localization.Areas.User.CalOesMars.CalOesMars), ex.Message, ex);
			}
		}
	}
}
