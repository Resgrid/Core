using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.IncidentLogistics;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.IncidentLogistics;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// Plan §20, Incident Back Office: the ledger decisions that are signatures. The generic ledger desk hides these status changes and refuses
	/// them (<see cref="IsSignedTransition"/>); the signature point records them after the signature is stored, so the decision exists only
	/// with its signature. The conflict-of-interest attestation has no status change: its flag is read-only on the desk and set by the point.
	/// </summary>
	public static class IncidentSignaturePoints
	{
		private static readonly Dictionary<Type, (SignatureSubjectKinds Kind, int? SignedStatus)> Points = new Dictionary<Type, (SignatureSubjectKinds, int?)>
		{
			[typeof(IncidentTimeRecord)] = (SignatureSubjectKinds.IncidentTimeApproval, (int)IncidentTimeStatuses.Approved),
			[typeof(IncidentDemobPlan)] = (SignatureSubjectKinds.DemobReleaseApproval, (int)IncidentDemobStatuses.Approved),
			[typeof(PurchaseRequisition)] = (SignatureSubjectKinds.ProcurementConflictAttestation, null),
			[typeof(PurchaseReceipt)] = (SignatureSubjectKinds.PurchaseReceiptAcceptance, (int)IncidentReceiptStatuses.Accepted)
		};

		/// <summary>The signature point a ledger row of <paramref name="entityType"/> shows, if any.</summary>
		public static SignatureSubjectKinds? KindFor(Type entityType) =>
			entityType != null && Points.TryGetValue(entityType, out var point) ? point.Kind : (SignatureSubjectKinds?)null;

		/// <summary>True when moving a row of <paramref name="entityType"/> to <paramref name="status"/> is recorded only by its signature point.</summary>
		public static bool IsSignedTransition(Type entityType, int status) =>
			entityType != null && Points.TryGetValue(entityType, out var point) && point.SignedStatus == status;
	}

	/// <summary>Canonical value forms and shared reads of the Incident Back Office, import and training signature points.</summary>
	internal static class IncidentPointParts
	{
		/// <summary>A time without its DateTime kind (a cached read may lose it), to the second.</summary>
		public static string Stamp(DateTime? value) => value?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty;

		/// <summary>A number without its scale ("2.50" and "2.5" are the same amount).</summary>
		public static string Number(decimal? value) => value?.ToString("0.######", CultureInfo.InvariantCulture) ?? string.Empty;

		public static string Key(string value) => (value ?? string.Empty).Trim().ToLowerInvariant();

		/// <summary>The revision a point binds to: the artifact's own checksum (the decision never changes it; a content change does).</summary>
		public static string Revision(string artifact) => SignaturePolicy.HashArtifact(artifact ?? string.Empty).Substring(0, 16);

		/// <summary>A short, readable id for a statement ("3F2A91C0").</summary>
		public static string Short(string id) =>
			string.IsNullOrWhiteSpace(id) ? string.Empty : id.Trim().Length <= 8 ? id.Trim().ToUpperInvariant() : id.Trim().Substring(0, 8).ToUpperInvariant();

		/// <summary>A module's own text for a key (its resx, the member's language), or null when it has none.</summary>
		public static string ModuleText(Type resourceMarker, string key, params object[] arguments)
		{
			if (resourceMarker == null || string.IsNullOrWhiteSpace(key))
				return null;
			try
			{
				var resources = new ResourceManager(resourceMarker.FullName!, resourceMarker.Assembly);
				var culture = CultureInfo.CurrentUICulture;
				var text = resources.GetString(key, culture) ?? resources.GetString(key, CultureInfo.GetCultureInfo("en"));
				return text == null || arguments == null || arguments.Length == 0 ? text : string.Format(culture, text, arguments);
			}
			catch (Exception ex) when (ex is MissingManifestResourceException or FormatException)
			{
				return null;
			}
		}

		/// <summary>An Incident Back Office rule refusal as the member reads it (the desk's "Rule.{key}" text), for the signature panel.</summary>
		public static InvalidOperationException RuleRefusal(IncidentRuleException ex) =>
			new InvalidOperationException(ModuleText(typeof(Resgrid.Localization.Areas.User.IncidentBackOffice.IncidentBackOffice), "Rule." + ex.MessageKey, ex.Args) ??
				ModuleText(typeof(Resgrid.Localization.Areas.User.IncidentBackOffice.IncidentBackOffice), "SaveFailed") ?? ex.MessageKey, ex);

		/// <summary>The subject changed between the panel and the decision: the signature does not stand for the new content.</summary>
		public static IncidentRuleException Changed() => new IncidentRuleException("Concurrency");

		/// <summary>The incident row a signature acts for (the signer, from where they signed).</summary>
		public static IncidentActor Actor(int departmentId, string userId, bool isAdmin, SignatureRecord record) => new IncidentActor
		{
			DepartmentId = departmentId,
			UserId = userId,
			IsDepartmentAdmin = isAdmin,
			IpAddress = record?.IpAddress ?? "signature",
			UserAgent = record?.UserAgent ?? "Resgrid.Signatures"
		};
	}

	/// <summary>
	/// Who may sign an Incident Back Office point: an active member, the Incident Back Office add-on licensed for writes, and the permission the
	/// desk's claim reads, evaluated exactly as the sign-in claims are (ClaimsLogic.AddRecordClaims: the department's row or the catalog's no-row
	/// default, against the admin flag, group-admin flag and roles). Unknown permission types fail closed.
	/// </summary>
	internal sealed class IncidentSignerCheck
	{
		private readonly IDepartmentsService _departments;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IIncidentBackOfficeAccessService _access;

		public IncidentSignerCheck(IDepartmentsService departments, IPermissionsService permissions, IDepartmentGroupsService groups, IPersonnelRolesService roles,
			IIncidentBackOfficeAccessService access)
		{
			_departments = departments;
			_permissions = permissions;
			_groups = groups;
			_roles = roles;
			_access = access;
		}

		public sealed class Signer
		{
			public bool IsAdmin { get; set; }
			public bool Licensed { get; set; }
			public HashSet<PermissionTypes> Holds { get; } = new HashSet<PermissionTypes>();
			public bool HoldsAny(params PermissionTypes[] types) => types.Any(Holds.Contains);
		}

		/// <summary>The member's standing for these permissions; null when they are not an active member of the department.</summary>
		public async Task<Signer> GetAsync(int departmentId, string userId, bool business, params PermissionTypes[] types)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return null;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return null;

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var signer = new Signer { IsAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true };
			var access = await _access.GetAccessAsync(departmentId) ?? IncidentBackOfficeAccess.Denied;
			signer.Licensed = business ? access.CanWriteBusiness : access.CanWrite;

			var group = await _groups.GetGroupForUserAsync(userId, departmentId);
			var isGroupAdmin = group != null && group.IsUserGroupAdmin(userId);
			var roles = await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>();
			var rows = await _permissions.GetAllPermissionsForDepartmentAsync(departmentId) ?? new List<Permission>();
			foreach (var type in types.Append(PermissionTypes.ViewIncidentBackOffice).Distinct())
			{
				var descriptor = IncidentBackOfficePermissionCatalog.All.FirstOrDefault(d => d.Type == type);
				if (descriptor == null)
					continue;
				var row = rows.FirstOrDefault(p => p != null && p.PermissionType == (int)type);
				if (RecordPermissionEvaluation.IsSatisfied(row?.Action ?? (int)descriptor.NoRowDefault, row?.Data, signer.IsAdmin, isGroupAdmin, roles))
					signer.Holds.Add(type);
			}
			return signer;
		}

		/// <summary>The add-on is writable and the member sees the back office and holds one of <paramref name="types"/>.</summary>
		public static bool Permitted(Signer signer, params PermissionTypes[] types) =>
			signer != null && signer.Licensed && signer.Holds.Contains(PermissionTypes.ViewIncidentBackOffice) && signer.HoldsAny(types);

		/// <summary>A label from the incident lookups (a participant's or resource's name), or null.</summary>
		public static async Task<string> LabelAsync(IIncidentLookupService lookups, int departmentId, string table, string id)
		{
			if (lookups == null || string.IsNullOrWhiteSpace(table) || string.IsNullOrWhiteSpace(id))
				return null;
			try
			{
				var labels = await lookups.GetLabelsAsync(new IncidentActor { DepartmentId = departmentId }, table, new[] { id });
				return labels != null && labels.TryGetValue(id, out var label) && !string.IsNullOrWhiteSpace(label) ? label.Trim() : null;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, $"The label of {table} {id} could not be read for a signature point.");
				return null;
			}
		}
	}

	/// <summary>
	/// Plan §20: approving a certified Incident Back Office time record is an L2 signature (<see cref="SignatureUse.IncidentTimeApproval"/>); the
	/// signature is the approval — once stored, the record moves to Approved through the ledger (its rule stamps the approver and keeps the
	/// certifier out unless single-person operation is acknowledged). Certified time is immutable, so the artifact is the record as certified:
	/// whose time, the span, breaks, pay class, rate and the certification. The approval changes none of it. The revision is the certification.
	/// </summary>
	public sealed class IncidentTimeApprovalSignatureSource : SignaturePointSourceBase
	{
		private readonly IIncidentLedgerRepository<IncidentTimeRecord> _records;
		private readonly Lazy<IIncidentLedgerService<IncidentTimeRecord>> _ledger;
		private readonly IIncidentBackOfficeSettingsService _settings;
		private readonly IIncidentLookupService _lookups;
		private readonly IncidentSignerCheck _signers;

		public IncidentTimeApprovalSignatureSource(IIncidentLedgerRepository<IncidentTimeRecord> records, Lazy<IIncidentLedgerService<IncidentTimeRecord>> ledger,
			IIncidentBackOfficeSettingsService settings, IIncidentLookupService lookups, IIncidentBackOfficeAccessService access, IDepartmentsService departments,
			IPermissionsService permissions, IDepartmentGroupsService groups, IPersonnelRolesService roles)
		{
			_records = records;
			_ledger = ledger;
			_settings = settings;
			_lookups = lookups;
			_signers = new IncidentSignerCheck(departments, permissions, groups, roles, access);
		}

		public override SignatureUse Use => SignatureUse.IncidentTimeApproval;

		public static string Artifact(IncidentTimeRecord r) => Artifact(
			("kind", "incident-time-approval/1"),
			("record", IncidentPointParts.Key(r.IncidentTimeRecordId)),
			("activation", IncidentPointParts.Key(r.IncidentActivationId)),
			("period", IncidentPointParts.Key(r.IncidentOperationalPeriodId)),
			("subjectType", r.SubjectType),
			("participant", IncidentPointParts.Key(r.IncidentParticipantId)),
			("resource", IncidentPointParts.Key(r.IncidentResourceId)),
			("position", IncidentPointParts.Key(r.IncidentPositionAssignmentId)),
			("recovery", IncidentPointParts.Key(r.IncidentRecoveryProjectId)),
			("member", IncidentPointParts.Key(r.MemberActivationId)),
			("entry", r.EntryType),
			("start", IncidentPointParts.Stamp(r.StartOn)),
			("end", IncidentPointParts.Stamp(r.EndOn)),
			("paidBreak", r.PaidBreakMinutes),
			("unpaidBreak", r.UnpaidBreakMinutes),
			("payment", r.PaymentClass),
			("rate", IncidentPointParts.Key(r.RateSnapshotId)),
			("currency", (r.Currency ?? string.Empty).Trim().ToUpperInvariant()),
			("adjusts", IncidentPointParts.Key(r.AdjustsTimeRecordId)),
			("certifiedBy", IncidentPointParts.Key(r.CertifiedByUserId)),
			("certified", IncidentPointParts.Stamp(r.CertifiedOn)));

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var record = await _records.GetForDepartmentAsync(departmentId, subjectId);
			if (record == null || record.DepartmentId != departmentId || record.IsDeleted)
				return null;

			var artifact = Artifact(record);
			var revision = record.CertifiedOn.HasValue ? "certified:" + record.CertifiedOn.Value.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) : "uncertified";
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revision, artifact, IncidentPointParts.Short(record.IncidentTimeRecordId), false, hidden: true);

			var who = record.IncidentParticipantId != null
				? await IncidentSignerCheck.LabelAsync(_lookups, departmentId, "IncidentParticipants", record.IncidentParticipantId)
				: await IncidentSignerCheck.LabelAsync(_lookups, departmentId, "IncidentResources", record.IncidentResourceId);
			var label = (who == null ? IncidentPointParts.Short(record.IncidentTimeRecordId) : who) + " " + record.StartOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

			if (record.Status != (int)IncidentTimeStatuses.Certified)
				return Subject(revision, artifact, label, false, Reason(record.Status is (int)IncidentTimeStatuses.Approved or (int)IncidentTimeStatuses.Adjusted
					or (int)IncidentTimeStatuses.Void ? "Decided" : "NotReady"), hidden: true);

			var signer = await _signers.GetAsync(departmentId, userId, true, PermissionTypes.ApproveIncidentTime);
			if (!IncidentSignerCheck.Permitted(signer, PermissionTypes.ApproveIncidentTime))
				return Subject(revision, artifact, label, false, Reason("NotAllowed"), hidden: true);
			if (string.Equals(record.CertifiedByUserId, userId, StringComparison.OrdinalIgnoreCase) && !await IncidentProcurementRule.SinglePersonAsync(_settings, departmentId))
				return Subject(revision, artifact, label, false, Reason("Separation"));
			return Subject(revision, artifact, label, true);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var current = await _records.GetForDepartmentAsync(departmentId, subjectId, false, cancellationToken);
			try
			{
				if (current == null || !string.Equals(SignaturePolicy.HashArtifact(Artifact(current)), record?.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
					throw IncidentPointParts.Changed();
				var signer = await _signers.GetAsync(departmentId, userId, true, PermissionTypes.ApproveIncidentTime);
				await _ledger.Value.TransitionAsync(IncidentPointParts.Actor(departmentId, userId, signer?.IsAdmin == true, record), subjectId,
					(int)IncidentTimeStatuses.Approved, null, current.RowVersion, cancellationToken);
			}
			catch (IncidentRuleException ex)
			{
				throw IncidentPointParts.RuleRefusal(ex);
			}
			catch (IncidentConcurrencyException ex)
			{
				throw new InvalidOperationException(IncidentPointParts.RuleRefusal(new IncidentRuleException("Concurrency")).Message, ex);
			}
		}
	}

	/// <summary>
	/// Plan §20: approving a demobilization release is an L2 signature (<see cref="SignatureUse.DemobReleaseApproval"/>); once stored, the plan
	/// moves from Tentative to Approved through the ledger (its rule stamps the approver and the approved release time). The artifact is the
	/// plan as planned — who is released, the tentative release, the departure window, destination, travel mode and reassignment — not the
	/// approved release time or status, which the approval sets. Approvers are the desk's writers (Receive requests or Manage participants).
	/// </summary>
	public sealed class DemobReleaseApprovalSignatureSource : SignaturePointSourceBase
	{
		private static readonly PermissionTypes[] Approvers = { PermissionTypes.ReceiveIncidentRequest, PermissionTypes.ManageIncidentParticipants };

		private readonly IIncidentLedgerRepository<IncidentDemobPlan> _plans;
		private readonly Lazy<IIncidentLedgerService<IncidentDemobPlan>> _ledger;
		private readonly IIncidentLookupService _lookups;
		private readonly IncidentSignerCheck _signers;

		public DemobReleaseApprovalSignatureSource(IIncidentLedgerRepository<IncidentDemobPlan> plans, Lazy<IIncidentLedgerService<IncidentDemobPlan>> ledger,
			IIncidentLookupService lookups, IIncidentBackOfficeAccessService access, IDepartmentsService departments, IPermissionsService permissions,
			IDepartmentGroupsService groups, IPersonnelRolesService roles)
		{
			_plans = plans;
			_ledger = ledger;
			_lookups = lookups;
			_signers = new IncidentSignerCheck(departments, permissions, groups, roles, access);
		}

		public override SignatureUse Use => SignatureUse.DemobReleaseApproval;

		public static string Artifact(IncidentDemobPlan p) => Artifact(
			("kind", "demob-release-approval/1"),
			("plan", IncidentPointParts.Key(p.IncidentDemobPlanId)),
			("activation", IncidentPointParts.Key(p.IncidentActivationId)),
			("subjectType", p.SubjectType),
			("subject", IncidentPointParts.Key(p.SubjectId)),
			("tentativeRelease", IncidentPointParts.Stamp(p.TentativeReleaseOn)),
			("windowStart", IncidentPointParts.Stamp(p.DepartureWindowStart)),
			("windowEnd", IncidentPointParts.Stamp(p.DepartureWindowEnd)),
			("destination", p.Destination),
			("travel", p.TravelMode),
			("reassignable", p.ReassignmentEligible ? "yes" : "no"));

		private static string LookupTable(int subjectType) => subjectType switch
		{
			(int)IncidentSubjectTypes.Participant => "IncidentParticipants",
			(int)IncidentSubjectTypes.Resource => "IncidentResources",
			(int)IncidentSubjectTypes.Facility => "IncidentFacilities",
			_ => null
		};

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var plan = await _plans.GetForDepartmentAsync(departmentId, subjectId);
			if (plan == null || plan.DepartmentId != departmentId || plan.IsDeleted)
				return null;

			var artifact = Artifact(plan);
			var revision = IncidentPointParts.Revision(artifact);
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revision, artifact, plan.SubjectId, false, hidden: true);

			var label = await IncidentSignerCheck.LabelAsync(_lookups, departmentId, LookupTable(plan.SubjectType), plan.SubjectId) ?? plan.SubjectId;
			if (plan.Status != (int)IncidentDemobStatuses.Tentative)
				return Subject(revision, artifact, label, false, Reason("Decided"), hidden: true);

			var signer = await _signers.GetAsync(departmentId, userId, false, Approvers);
			if (!IncidentSignerCheck.Permitted(signer, Approvers))
				return Subject(revision, artifact, label, false, Reason("NotAllowed"), hidden: true);
			return Subject(revision, artifact, label, true);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var current = await _plans.GetForDepartmentAsync(departmentId, subjectId, false, cancellationToken);
			try
			{
				if (current == null || !string.Equals(SignaturePolicy.HashArtifact(Artifact(current)), record?.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
					throw IncidentPointParts.Changed();
				var signer = await _signers.GetAsync(departmentId, userId, false, Approvers);
				await _ledger.Value.TransitionAsync(IncidentPointParts.Actor(departmentId, userId, signer?.IsAdmin == true, record), subjectId,
					(int)IncidentDemobStatuses.Approved, null, current.RowVersion, cancellationToken);
			}
			catch (IncidentRuleException ex)
			{
				throw IncidentPointParts.RuleRefusal(ex);
			}
			catch (IncidentConcurrencyException ex)
			{
				throw new InvalidOperationException(IncidentPointParts.RuleRefusal(new IncidentRuleException("Concurrency")).Message, ex);
			}
		}
	}

	/// <summary>
	/// Plan §20: the requester's conflict-of-interest attestation on a purchase requisition is an L2 signature
	/// (<see cref="SignatureUse.ProcurementConflictAttestation"/>) taken while the requisition is a draft or awaits approval. Once stored, the
	/// requisition's ConflictOfInterestAttested flag is set through the ledger (the flag is read-only on the desk). The artifact is what the
	/// requester attests about — number, vendor, engagement, request, budget line, method, description, amount and justification — never the
	/// flag, status or approval stamps. The S4 approval chain's own content hash includes the flag, so approvers see the attestation.
	/// </summary>
	public sealed class ProcurementConflictAttestationSignatureSource : SignaturePointSourceBase
	{
		private readonly IIncidentLedgerRepository<PurchaseRequisition> _requisitions;
		private readonly Lazy<IIncidentLedgerService<PurchaseRequisition>> _ledger;
		private readonly IncidentSignerCheck _signers;

		public ProcurementConflictAttestationSignatureSource(IIncidentLedgerRepository<PurchaseRequisition> requisitions, Lazy<IIncidentLedgerService<PurchaseRequisition>> ledger,
			IIncidentBackOfficeAccessService access, IDepartmentsService departments, IPermissionsService permissions, IDepartmentGroupsService groups, IPersonnelRolesService roles)
		{
			_requisitions = requisitions;
			_ledger = ledger;
			_signers = new IncidentSignerCheck(departments, permissions, groups, roles, access);
		}

		public override SignatureUse Use => SignatureUse.ProcurementConflictAttestation;

		public static string Artifact(PurchaseRequisition r) => Artifact(
			("kind", "procurement-conflict-attestation/1"),
			("requisition", IncidentPointParts.Key(r.PurchaseRequisitionId)),
			("activation", IncidentPointParts.Key(r.IncidentActivationId)),
			("number", r.RequisitionNumber),
			("requester", IncidentPointParts.Key(r.RequestedByUserId)),
			("vendor", IncidentPointParts.Key(r.VendorId)),
			("engagement", IncidentPointParts.Key(r.IncidentVendorEngagementId)),
			("request", IncidentPointParts.Key(r.IncidentResourceRequestId)),
			("budgetLine", IncidentPointParts.Key(r.IncidentBudgetLineId)),
			("method", r.Method),
			("description", r.Description),
			("amount", IncidentPointParts.Number(r.EstimatedAmount)),
			("currency", (r.Currency ?? string.Empty).Trim().ToUpperInvariant()),
			("justification", r.Justification));

		private static bool Attestable(PurchaseRequisition r) => r.Status is (int)IncidentRequisitionStatuses.Draft or (int)IncidentRequisitionStatuses.Submitted;

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var requisition = await _requisitions.GetForDepartmentAsync(departmentId, subjectId);
			if (requisition == null || requisition.DepartmentId != departmentId || requisition.IsDeleted)
				return null;

			var artifact = Artifact(requisition);
			var revision = IncidentPointParts.Revision(artifact);
			var label = string.IsNullOrWhiteSpace(requisition.RequisitionNumber) ? IncidentPointParts.Short(requisition.PurchaseRequisitionId) : requisition.RequisitionNumber.Trim();
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revision, artifact, label, false, hidden: true);
			if (!Attestable(requisition))
				return Subject(revision, artifact, label, false, Reason("Decided"), hidden: true);
			// The attesting party is the requester (the desk defaults it to whoever created the requisition).
			if (!string.Equals(requisition.RequestedByUserId, userId, StringComparison.OrdinalIgnoreCase))
				return Subject(revision, artifact, label, false, Reason("NotAllowed"), hidden: true);

			var signer = await _signers.GetAsync(departmentId, userId, true, PermissionTypes.ManageIncidentProcurement);
			if (!IncidentSignerCheck.Permitted(signer, PermissionTypes.ManageIncidentProcurement))
				return Subject(revision, artifact, label, false, Reason("NotAllowed"), hidden: true);
			return Subject(revision, artifact, label, true);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var current = await _requisitions.GetForDepartmentAsync(departmentId, subjectId, false, cancellationToken);
			try
			{
				if (current == null || current.IsDeleted || !Attestable(current) ||
					!string.Equals(SignaturePolicy.HashArtifact(Artifact(current)), record?.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
					throw IncidentPointParts.Changed();
				if (current.ConflictOfInterestAttested)
					return;
				var signer = await _signers.GetAsync(departmentId, userId, true, PermissionTypes.ManageIncidentProcurement);
				current.ConflictOfInterestAttested = true;
				await _ledger.Value.SaveAsync(IncidentPointParts.Actor(departmentId, userId, signer?.IsAdmin == true, record), current, current.RowVersion, cancellationToken);
			}
			catch (IncidentRuleException ex)
			{
				throw IncidentPointParts.RuleRefusal(ex);
			}
			catch (IncidentConcurrencyException ex)
			{
				throw new InvalidOperationException(IncidentPointParts.RuleRefusal(new IncidentRuleException("Concurrency")).Message, ex);
			}
		}
	}

	/// <summary>
	/// Plan §20: accepting a purchase receipt is an L2 signature (<see cref="SignatureUse.PurchaseReceiptAcceptance"/>); once stored, the
	/// receipt moves to Accepted through the ledger, whose rule stamps the acceptor and the time and keeps the commitment's committer out
	/// unless single-person operation is acknowledged. The artifact is the receipt as recorded — the commitment and requisition it is against,
	/// the logistics receipt and its received time, quantity, amount and who recorded it when — never the status or acceptance stamps.
	/// </summary>
	public sealed class PurchaseReceiptAcceptanceSignatureSource : SignaturePointSourceBase
	{
		private readonly IIncidentLedgerRepository<PurchaseReceipt> _receipts;
		private readonly IIncidentLedgerRepository<IncidentCommitment> _commitments;
		private readonly IIncidentLedgerRepository<IncidentReceipt> _logisticsReceipts;
		private readonly Lazy<IIncidentLedgerService<PurchaseReceipt>> _ledger;
		private readonly IIncidentBackOfficeSettingsService _settings;
		private readonly IncidentSignerCheck _signers;

		public PurchaseReceiptAcceptanceSignatureSource(IIncidentLedgerRepository<PurchaseReceipt> receipts, IIncidentLedgerRepository<IncidentCommitment> commitments,
			IIncidentLedgerRepository<IncidentReceipt> logisticsReceipts, Lazy<IIncidentLedgerService<PurchaseReceipt>> ledger, IIncidentBackOfficeSettingsService settings,
			IIncidentBackOfficeAccessService access, IDepartmentsService departments, IPermissionsService permissions, IDepartmentGroupsService groups, IPersonnelRolesService roles)
		{
			_receipts = receipts;
			_commitments = commitments;
			_logisticsReceipts = logisticsReceipts;
			_ledger = ledger;
			_settings = settings;
			_signers = new IncidentSignerCheck(departments, permissions, groups, roles, access);
		}

		public override SignatureUse Use => SignatureUse.PurchaseReceiptAcceptance;

		public static string Artifact(PurchaseReceipt r, IncidentCommitment commitment, IncidentReceipt logistics) => Artifact(
			("kind", "purchase-receipt-acceptance/1"),
			("receipt", IncidentPointParts.Key(r.PurchaseReceiptId)),
			("activation", IncidentPointParts.Key(r.IncidentActivationId)),
			("commitment", IncidentPointParts.Key(r.IncidentCommitmentId)),
			("commitmentNumber", commitment?.CommitmentNumber),
			("requisition", IncidentPointParts.Key(commitment?.PurchaseRequisitionId)),
			("purchaseOrder", IncidentPointParts.Key(commitment?.InventoryPurchaseOrderId)),
			("logisticsReceipt", IncidentPointParts.Key(r.IncidentReceiptId)),
			("received", IncidentPointParts.Stamp(logistics?.ReceivedOn)),
			("quantity", IncidentPointParts.Number(r.Quantity)),
			("amount", IncidentPointParts.Number(r.Amount)),
			("currency", (r.Currency ?? string.Empty).Trim().ToUpperInvariant()),
			("recorded", IncidentPointParts.Stamp(r.AddedOn)),
			("recordedBy", IncidentPointParts.Key(r.AddedByUserId)));

		private static bool Acceptable(PurchaseReceipt r) => r.Status is (int)IncidentReceiptStatuses.Received or (int)IncidentReceiptStatuses.Partial;

		private async Task<(PurchaseReceipt Receipt, IncidentCommitment Commitment, string Artifact)> ReadAsync(int departmentId, string subjectId, CancellationToken cancellationToken)
		{
			var receipt = await _receipts.GetForDepartmentAsync(departmentId, subjectId, false, cancellationToken);
			if (receipt == null || receipt.DepartmentId != departmentId || receipt.IsDeleted)
				return (null, null, null);
			var commitment = string.IsNullOrWhiteSpace(receipt.IncidentCommitmentId) ? null
				: await _commitments.GetForDepartmentAsync(departmentId, receipt.IncidentCommitmentId, true, cancellationToken);
			var logistics = string.IsNullOrWhiteSpace(receipt.IncidentReceiptId) ? null
				: await _logisticsReceipts.GetForDepartmentAsync(departmentId, receipt.IncidentReceiptId, true, cancellationToken);
			return (receipt, commitment, Artifact(receipt, commitment, logistics));
		}

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var (receipt, commitment, artifact) = await ReadAsync(departmentId, subjectId, CancellationToken.None);
			if (receipt == null)
				return null;

			var revision = IncidentPointParts.Revision(artifact);
			var label = string.IsNullOrWhiteSpace(commitment?.CommitmentNumber)
				? IncidentPointParts.Short(receipt.PurchaseReceiptId)
				: commitment.CommitmentNumber.Trim() + " / " + IncidentPointParts.Short(receipt.PurchaseReceiptId);
			if (string.IsNullOrWhiteSpace(userId))
				return Subject(revision, artifact, label, false, hidden: true);
			if (!Acceptable(receipt))
				return Subject(revision, artifact, label, false, Reason("Decided"), hidden: true);
			if (commitment == null || commitment.IsDeleted || commitment.Status == (int)IncidentCommitmentStatuses.Void)
				return Subject(revision, artifact, label, false, Reason("NotReady"), hidden: true);

			var signer = await _signers.GetAsync(departmentId, userId, true, PermissionTypes.ManageIncidentProcurement);
			if (!IncidentSignerCheck.Permitted(signer, PermissionTypes.ManageIncidentProcurement))
				return Subject(revision, artifact, label, false, Reason("NotAllowed"), hidden: true);
			if (string.Equals(commitment.CommittedByUserId, userId, StringComparison.OrdinalIgnoreCase) && !await IncidentProcurementRule.SinglePersonAsync(_settings, departmentId))
				return Subject(revision, artifact, label, false, Reason("Separation"));
			return Subject(revision, artifact, label, true);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var (current, _, artifact) = await ReadAsync(departmentId, subjectId, cancellationToken);
			try
			{
				if (current == null || !Acceptable(current) ||
					!string.Equals(SignaturePolicy.HashArtifact(artifact), record?.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
					throw IncidentPointParts.Changed();
				var signer = await _signers.GetAsync(departmentId, userId, true, PermissionTypes.ManageIncidentProcurement);
				await _ledger.Value.TransitionAsync(IncidentPointParts.Actor(departmentId, userId, signer?.IsAdmin == true, record), subjectId,
					(int)IncidentReceiptStatuses.Accepted, null, current.RowVersion, cancellationToken);
			}
			catch (IncidentRuleException ex)
			{
				throw IncidentPointParts.RuleRefusal(ex);
			}
			catch (IncidentConcurrencyException ex)
			{
				throw new InvalidOperationException(IncidentPointParts.RuleRefusal(new IncidentRuleException("Concurrency")).Message, ex);
			}
		}
	}
}
