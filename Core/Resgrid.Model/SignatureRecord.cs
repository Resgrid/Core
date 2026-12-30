using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	/// <summary>
	/// What a signature is about (SignatureRecords.SubjectKind). Persisted: append only, never renumber. The plan's later
	/// subjects (Records revisions, time reports, skill evaluations, certificates, work orders...) are added here as their
	/// modules adopt the shared signing layer (plan §21.3).
	/// </summary>
	public enum SignatureSubjectKinds
	{
		/// <summary>A protocol version approval step (P1). SubjectId is the ProtocolVersionId.</summary>
		ProtocolVersion = 0,

		/// <summary>"Reviewed, no change" on a protocol's current version (R-P9). SubjectId is the ProtocolVersionId.</summary>
		ProtocolReview = 1,

		/// <summary>An officer verifying a member's certification record. SubjectId is the PersonnelCertificationId.</summary>
		CertificationVerification = 2,

		/// <summary>A member's read-and-sign acknowledgment of a protocol version (P2). SubjectId is the ProtocolVersionId.</summary>
		ProtocolAcknowledgment = 3,

		/// <summary>S1: a training certificate of completion (sealed at L3). SubjectId is the LearningRecordId.</summary>
		TrainingCertificate = 4,

		/// <summary>S1: a member's training transcript (sealed at L3). SubjectId is the member's user id.</summary>
		TrainingTranscript = 5,

		/// <summary>S2: a Business Operations deployment time report's customer signature. SubjectId is the DeploymentTimeReportId.</summary>
		TimeReport = 6,

		/// <summary>S2: a Business Operations bid's customer acceptance. SubjectId is the BidId.</summary>
		Bid = 7,

		/// <summary>S2: a Business Operations service contract's counterparty signature. SubjectId is the ServiceContractId.</summary>
		ServiceContract = 8,

		/// <summary>S2: a Records inspection's occupant representative signature. SubjectId is the RmsInspectionId.</summary>
		RecordsInspection = 9,

		/// <summary>S2: an evidence custody transfer to an external party. SubjectId is the RmsInvestigationCustodyId.</summary>
		CustodyTransfer = 10,

		/// <summary>S1: a Records revision export (sealed copy); its RmsSignatures are projected read-only. SubjectId is the RecordId.</summary>
		RecordsDocument = 11,

		/// <summary>S1: a Records disclosure (public-records) copy as released. SubjectId is the production id.</summary>
		RecordsDisclosure = 12,

		/// <summary>An LMS course version approval step (T2, the shared content core). SubjectId is the LmsCourseVersionId.</summary>
		CourseVersion = 13,

		/// <summary>A protocol version translation approval (P3; bound to the translation's own hash). SubjectId is the ProtocolVersionTranslationId.</summary>
		ProtocolTranslation = 14,

		/// <summary>A PDF book of protocols (P3, sealed at L3 when sealing is configured). SubjectId is "library" or "category-{id}".</summary>
		ProtocolBook = 15,

		// 14-15: round 4 A (P3) ProtocolTranslation and ProtocolBook; the orchestrator unions the appends on merge.

		/// <summary>S3: an independent witness's L2 signature on a checklist completion (free, Checklists). SubjectId is the completion id.</summary>
		ChecklistWitness = 16,

		/// <summary>S3 (Readiness Pro): a vendor's acceptance of a work order's completed work. SubjectId is the work order id.</summary>
		WorkOrderVendorAcceptance = 17,

		/// <summary>S3 (Readiness Pro): the receipt for equipment issued to a member or unit. SubjectId is the inventory issuance id.</summary>
		InventoryIssueReceipt = 18,

		/// <summary>
		/// S3 evaluator mode: an evaluation of a subject (T4 skill sheets and task-book tasks register the source). SubjectId is the
		/// evaluation id the owning module gives.
		/// </summary>
		SkillEvaluation = 19,

		// 20-25: e-Signature S4 (round 5 E) approval chains; the orchestrator renumbers appends on merge. Each is approved by a chain of
		// member steps at L2 bound to the subject's content hash (Resgrid.Model.Approvals).

		/// <summary>S4 (Incident Back Office): a purchase requisition's approval chain. SubjectId is the PurchaseRequisitionId.</summary>
		PurchaseRequisitionApproval = 20,

		/// <summary>S4 (Incident Back Office): an Incident Action Plan version's approval. SubjectId is the IncidentPlanVersionId.</summary>
		IncidentPlanApproval = 21,

		/// <summary>S4 (Business Ops): an invoice approved before it is sent. SubjectId is the InvoiceId.</summary>
		InvoiceApproval = 22,

		/// <summary>S4 (Workforce Pro SM7): a payroll run's approval. SubjectId is the WorkforcePayrollExportBatch id; its download waits for the approval.</summary>
		PayrollRunApproval = 23,

		/// <summary>S4 (Business Ops, Cal OES MARS): an F-42 or expense claim package approved, then sealed. SubjectId is the CalOesMarsWorkItemId.</summary>
		CalOesMarsPackageApproval = 24,

		/// <summary>S4: a mutual-aid agreement document approved by the department's chain. SubjectId is the MutualAidAgreementId.</summary>
		MutualAidAgreementApproval = 25,

		/// <summary>
		/// Round 10 (A3): the partner department's countersignature of a mutual-aid agreement, routed over the Department Link. The request
		/// lives in the partner department; SubjectId is "{originDepartmentId}:{MutualAidAgreementId}". Appended; renumber on merge if taken.
		/// </summary>
		MutualAidAgreementCountersignature = 26,

		/// <summary>
		/// Round 10 (A3): a linked partner department's acceptance of a Records deployment fill (e-Sign §20 "Deployments (Records)", L2 for a
		/// partner on Resgrid). The request lives in the partner department; SubjectId is "{originDepartmentId}:{RmsExternalOrderFillId}".
		/// Appended; renumber on merge if taken.
		/// </summary>
		RecordDeploymentPartnerAcceptance = 27,

		/// <summary>
		/// Round 10 (A3): a department admin accepting a Department Link (e-Sign §20 "Department Links", L2). SubjectId is the DepartmentLinkId.
		/// Appended; renumber on merge if taken.
		/// </summary>
		DepartmentLinkAcceptance = 28,

		/// <summary>
		/// Workforce Pro SM12: the outgoing crew's L1 sign-off of a shift log handover. SubjectId is the ShiftLogLink id. Appended; renumber on
		/// merge if taken.
		/// </summary>
		ShiftLogHandover = 29,

		/// <summary>
		/// Workforce Pro SM10b: the completer's signature on a task whose category asks for one (L1 attest or L2 step-up). SubjectId is the
		/// DepartmentTask id. Appended (29 was taken by ShiftLogHandover); renumber on merge if taken.
		/// </summary>
		DepartmentTaskCompletion = 30,

		/// <summary>
		/// Workforce Pro SM11: a supervisor's approval of a checklist run under a review policy that asks for a signature (L1 attest or L2
		/// step-up, intent Review), bound to the approval artifact (the review, the run and its submission hash). SubjectId is the ChecklistReview
		/// id. Appended; renumber on merge if taken.
		/// </summary>
		ChecklistReview = 31,

		/// <summary>
		/// Shifts SM4 (free tier): a member's time-off request decided by the department's approval chain for time off (when the department
		/// has one; otherwise the request's policy routes it to supervisors). SubjectId is the TimeOffRequestId. Appended; renumber on merge if taken.
		/// </summary>
		TimeOffRequestApproval = 32,

		/// <summary>
		/// Workforce Pro SM7: a member's submitted timecard decided by the department's approval chain for timecards (shifts plan §12.4 rule 5),
		/// when the department has one; otherwise approvers with the Approve timecards permission decide it. SubjectId is the timecard id.
		/// Hours only: the approval document never carries rates or amounts. Appended; renumber on merge if taken.
		/// </summary>
		TimecardApproval = 33,

		// e-Sign completion (protocols-esign-finish, 2026-12-07): 34-57.

		/// <summary>S0: an approver finalizing another member's incident report (L2), bound to the revision's checksum. SubjectId is the report id.</summary>
		IncidentReportApproval = 34,

		/// <summary>S0: approving an operational record (L2); the signature is the approval. SubjectId is the record id.</summary>
		RecordApproval = 35,

		/// <summary>S3: an instructor's sign-off of an LMS class roster (L2), bound to the attendance. SubjectId is the class id.</summary>
		LmsClassRosterSignOff = 36,

		/// <summary>§20: a Records definition Signature field signed (L1; the department may raise it). SubjectId is "{recordId}:{fieldKey}".</summary>
		RecordFieldSignature = 37,

		/// <summary>§20: issuing an approved Records permit (L2); the signature is the issuance. SubjectId is the RmsPermitId.</summary>
		PermitIssuance = 38,

		/// <summary>§20: approving an investigation case's findings (L2); the signature is the approval. SubjectId is the case id.</summary>
		InvestigationFindingsApproval = 39,

		/// <summary>§20: the release approver approving a disclosure production (L2), bound to its checksum; release waits for it when an approver is set. SubjectId is the production id.</summary>
		DisclosureReleaseApproval = 40,

		/// <summary>§20: an administrator accepting an external order connector's terms (L1); the signature is the acknowledgment. SubjectId is the connector id.</summary>
		ConnectorTermsAcceptance = 41,

		/// <summary>§20: approving a work order's requested spending (L2); the signature is the approval. SubjectId is the work order id.</summary>
		WorkOrderSpendApproval = 42,

		/// <summary>§20: verifying a completed work order (L2); the signature closes it as verified. SubjectId is the work order id.</summary>
		WorkOrderVerification = 43,

		/// <summary>§20: witnessing an inventory count (L2); the signature is the witness step. SubjectId is the operation request id.</summary>
		InventoryCountWitness = 44,

		/// <summary>§20: the contractor's signature on a deployment time report (L2), replacing the checkbox. SubjectId is the time report id.</summary>
		TimeReportContractorSignature = 45,

		/// <summary>§20: attesting a Business Ops compliance document as current (L1). SubjectId is the document id.</summary>
		ComplianceDocumentAttestation = 46,

		/// <summary>§20: signing a reviewed Cal OES MARS rate profile (L2), replacing the typed SignedByName. SubjectId is the rate profile id.</summary>
		CalOesRateProfileSignature = 47,

		/// <summary>§20: the responding agency's signer on a Cal OES F-42 (L2), replacing the typed RespondingSignerName. SubjectId is the work item id.</summary>
		CalOesF42ResponderSignature = 48,

		/// <summary>§20: approving a certified Incident Back Office time record (L2); the signature is the approval. SubjectId is the time record id.</summary>
		IncidentTimeApproval = 49,

		/// <summary>§20: approving an Incident Back Office demobilization release (L2); the signature is the approval. SubjectId is the demob plan id.</summary>
		DemobReleaseApproval = 50,

		/// <summary>§20: the requester's conflict-of-interest attestation on a purchase requisition (L2). SubjectId is the requisition id.</summary>
		ProcurementConflictAttestation = 51,

		/// <summary>§20: accepting an Incident Back Office purchase receipt (L2); the signature is the acceptance. SubjectId is the receipt id.</summary>
		PurchaseReceiptAcceptance = 52,

		/// <summary>§20: the second approver of a department import run (L2), bound to the run's approval digest. SubjectId is the run id.</summary>
		ImportSecondApproval = 53,

		/// <summary>§20: verifying an external training submission (L2), signed inside the approval. SubjectId is the learning record id.</summary>
		TrainingSubmissionVerification = 54,

		/// <summary>§20: approving a shift trade (L1); the signature is the approval. SubjectId is the ShiftSignupTradeId.</summary>
		ShiftTradeApproval = 55,

		/// <summary>§20: a dispatcher signing off the desk at the end of duty (L1); the signature is the sign-off. SubjectId is the DispatcherPresenceId.</summary>
		DispatcherDeskSignOff = 56,

		/// <summary>
		/// "Signed on paper" (owner decision 2026-12-07): a member's own attestation (L1) that a named person signed a paper copy of an external
		/// signature subject, bound to that subject's revision hash. SubjectId is "{subject kind}:{subject id}" (<c>PaperSignatures.SubjectId</c>).
		/// </summary>
		PaperSignatureAttestation = 57
	}

	/// <summary>What the signer means by signing (SignatureRecords.Intent). Persisted: append only.</summary>
	public enum SignatureIntents
	{
		Attest = 0,
		Approve = 1,
		Review = 2,
		Witness = 3,
		Verify = 4,
		/// <summary>S3 evaluator mode: the evaluator signs the evaluation's result.</summary>
		Evaluate = 5,
		/// <summary>S3: a certifying official certifies (task books, final sign-off).</summary>
		Certify = 6,
		/// <summary>S3: an outside party accepts (a vendor accepting completed work).</summary>
		Accept = 7
	}

	/// <summary>
	/// The signature levels of plan §21.1. Only L1 and L2 exist in S0; L3 (sealed document) and L4 (external signer) come with
	/// S1 and S2. Persisted as the number.
	/// </summary>
	public enum SignatureLevels
	{
		/// <summary>L1 attest: an authenticated session, the statement and the artifact hash.</summary>
		Attest = 1,

		/// <summary>L2 step-up: as L1, plus the signer re-proved identity for this signature (step-up or a hash-bound passkey).</summary>
		StepUp = 2,

		/// <summary>L3 sealed document: a PAdES seal with an RFC 3161 timestamp over the rendered PDF (S1). Not a signer's level.</summary>
		Sealed = 3,

		/// <summary>L4 external signer: a named non-member signed, by link with a Resgrid OTP or in person on a member's device (S2).</summary>
		External = 4
	}

	/// <summary>How the signer proved who they were (SignatureRecords.Method). Persisted: append only.</summary>
	public enum SignatureMethods
	{
		/// <summary>The signed-in session alone (L1).</summary>
		Session = 0,

		/// <summary>A fresh step-up (TOTP, passkey or provider step-up) recorded as this session's second-factor evidence (L2).</summary>
		StepUp = 1,

		/// <summary>A passkey assertion whose WebAuthn challenge embeds the artifact hash (L2, the strongest method).</summary>
		Passkey = 2,

		/// <summary>L4 in person on a signed-in member's device ("Hand device to signer"): drawn signature + printed name.</summary>
		InPersonOnline = 3,

		/// <summary>L4 in person captured offline (Omni) against a revision hash and accepted on sync only if the revision is unchanged.</summary>
		InPersonOffline = 4,

		/// <summary>L4 by a Resgrid signing link: consent, a Resgrid email or SMS one-time code, then the embedded e-sign platform.</summary>
		ExternalLink = 5
	}

	/// <summary>
	/// One signature (plan §21.3, the generalized RmsSignature): who signed which artifact, meaning what, at which level and by
	/// which method. It binds to <see cref="ArtifactSha256"/>, never to a live row: changing the subject invalidates nothing in
	/// place, and <see cref="Services.ISignatureService.VerifyAsync"/> recomputes the hash to show whether the artifact still
	/// matches. Records keeps its own RmsSignatures (decision 21). No foreign keys: the department purge removes the rows
	/// (UnlinkedDepartmentCleanup).
	/// </summary>
	[Table("SignatureRecords")]
	public class SignatureRecord : IEntity
	{
		public const int StatementMaxLength = 2000;
		public const int SubjectIdMaxLength = 128;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int SignatureRecordId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary><see cref="SignatureSubjectKinds"/>.</summary>
		public int SubjectKind { get; set; }

		[MaxLength(SubjectIdMaxLength)]
		public string SubjectId { get; set; }

		/// <summary>The revision of the subject the artifact was taken from (a version number, a status change), when it has one.</summary>
		[MaxLength(SubjectIdMaxLength)]
		public string RevisionId { get; set; }

		public string SignerUserId { get; set; }

		/// <summary>The signer's name when they signed (a later rename does not change the signature).</summary>
		public string SignerNameSnapshot { get; set; }

		/// <summary>The signer's roles when they signed, comma separated.</summary>
		public string SignerRoleSnapshot { get; set; }

		/// <summary><see cref="SignatureIntents"/>.</summary>
		public int Intent { get; set; }

		/// <summary>Which wording of the statement the signer saw (e.g. "protocol-approval/1").</summary>
		public string StatementVersion { get; set; }

		/// <summary>The exact statement the signer saw, stored with the signature.</summary>
		public string StatementText { get; set; }

		/// <summary><see cref="SignatureLevels"/>.</summary>
		public int Level { get; set; }

		/// <summary><see cref="SignatureMethods"/>.</summary>
		public int Method { get; set; }

		/// <summary>SHA-256 of the artifact the signature covers, 64 lower-case hex characters.</summary>
		[MaxLength(64)]
		public string ArtifactSha256 { get; set; }

		public DateTime SignedOn { get; set; }

		public string IpAddress { get; set; }

		public string UserAgent { get; set; }

		/// <summary>The passkey that signed (Method Passkey): the stored passkey id, never key material.</summary>
		public string PasskeyCredentialId { get; set; }

		/// <summary>What proved the step-up: the evidence time and method, or the passkey challenge the assertion answered.</summary>
		public string StepUpEvidenceReference { get; set; }

		public DateTime? VoidedOn { get; set; }

		public string VoidedByUserId { get; set; }

		public string VoidReason { get; set; }

		public DateTime CreatedOn { get; set; }

		/// <summary>S2 (M0358): the signature request an external (L4) signature answered, when it answered one.</summary>
		public int? SignatureRequestId { get; set; }

		/// <summary>S2 (M0358): an external signer's printed name (SignerUserId is null for them).</summary>
		public string ExternalSignerName { get; set; }

		/// <summary>S2 (M0358): the masked address the signer's one-time code went to ("j***@example.com"); never the full address.</summary>
		public string ExternalSignerContact { get; set; }

		/// <summary>S2 (M0358): the member whose device captured an in-person signature.</summary>
		public string CapturedByUserId { get; set; }

		/// <summary>S2 (M0358): where the provider's evidence for this signature is (envelope id, stored certificate key).</summary>
		public string ProviderEvidenceKey { get; set; }

		[NotMapped]
		[JsonIgnore]
		public bool IsExternal => string.IsNullOrWhiteSpace(SignerUserId) && !string.IsNullOrWhiteSpace(ExternalSignerName);

		[NotMapped]
		[JsonIgnore]
		public bool IsVoided => VoidedOn.HasValue;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return SignatureRecordId; }
			set { SignatureRecordId = (int)value; }
		}

		[NotMapped]
		public string TableName => "SignatureRecords";

		[NotMapped]
		public string IdName => "SignatureRecordId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsVoided", "IsExternal" };
	}

	/// <summary>
	/// A signature use: where a signature is asked for, what it means and its minimum level (plan §21.1 "level is configured per
	/// use, with a floor"). A department may raise a use's level, never lower it (<see cref="SignaturePolicy.RequiredLevel"/>).
	/// </summary>
	public sealed class SignatureUse
	{
		private SignatureUse(string key, SignatureSubjectKinds subjectKind, SignatureIntents intent, SignatureLevels floor, string statementVersion)
		{
			Key = key;
			SubjectKind = subjectKind;
			Intent = intent;
			Floor = floor;
			StatementVersion = statementVersion;
		}

		public string Key { get; }
		public SignatureSubjectKinds SubjectKind { get; }
		public SignatureIntents Intent { get; }
		public SignatureLevels Floor { get; }
		public string StatementVersion { get; }

		/// <summary>A protocol version approval step: at least L2, bound to the version's content hash.</summary>
		public static readonly SignatureUse ProtocolApproval = new SignatureUse("protocol-approval", SignatureSubjectKinds.ProtocolVersion, SignatureIntents.Approve, SignatureLevels.StepUp, "protocol-approval/1");

		/// <summary>"Reviewed, no change" on the current version: at least L2.</summary>
		public static readonly SignatureUse ProtocolReviewStamp = new SignatureUse("protocol-review", SignatureSubjectKinds.ProtocolReview, SignatureIntents.Review, SignatureLevels.StepUp, "protocol-review/1");

		/// <summary>An officer verifying a certification record: at least L2.</summary>
		public static readonly SignatureUse CertificationVerification = new SignatureUse("certification-verification", SignatureSubjectKinds.CertificationVerification, SignatureIntents.Verify, SignatureLevels.StepUp, "certification-verification/1");

		/// <summary>Read-and-sign of a protocol version (P2): at least L1.</summary>
		public static readonly SignatureUse ReadAndSign = new SignatureUse("read-and-sign", SignatureSubjectKinds.ProtocolAcknowledgment, SignatureIntents.Attest, SignatureLevels.Attest, "read-and-sign/1");

		/// <summary>An LMS course version approval step (T2): at least L2, bound to the version's canonical hash.</summary>
		public static readonly SignatureUse CourseApproval = new SignatureUse("course-approval", SignatureSubjectKinds.CourseVersion, SignatureIntents.Approve, SignatureLevels.StepUp, "course-approval/1");

		/// <summary>Approving a protocol version translation (P3): at least L2, bound to the translation's hash, never the source's.</summary>
		public static readonly SignatureUse ProtocolTranslationApproval = new SignatureUse("protocol-translation-approval", SignatureSubjectKinds.ProtocolTranslation, SignatureIntents.Approve, SignatureLevels.StepUp, "protocol-translation-approval/1");

		/// <summary>S3: an independent witness on a checklist completion (free with Checklists): at least L2, bound to the completion's operational hash.</summary>
		public static readonly SignatureUse ChecklistWitness = new SignatureUse("checklist-witness", SignatureSubjectKinds.ChecklistWitness, SignatureIntents.Witness, SignatureLevels.StepUp, "checklist-witness/1");

		/// <summary>
		/// Accepting a Department Link (round 10 A3, e-Sign §20): L2, bound to the link's parties and share settings. Not department-configurable
		/// (the floor is the level), so it is not listed in <see cref="All"/>.
		/// </summary>
		public static readonly SignatureUse DepartmentLinkAcceptance = new SignatureUse("department-link-acceptance", SignatureSubjectKinds.DepartmentLinkAcceptance, SignatureIntents.Accept, SignatureLevels.StepUp, "department-link-acceptance/1");

		/// <summary>
		/// Workforce Pro SM12: the outgoing crew's handover sign-off on a shift log (§11.6): L1 attest, bound to the handover artifact (ids,
		/// window, entry count, digest fingerprint). Not department-configurable, so it is not listed in <see cref="All"/>.
		/// </summary>
		public static readonly SignatureUse ShiftLogHandover = new SignatureUse("shift-log-handover", SignatureSubjectKinds.ShiftLogHandover, SignatureIntents.Attest, SignatureLevels.Attest, "shift-log-handover/1");

		/// <summary>
		/// Workforce Pro SM10b: completing a task whose category asks for a signature: L1 attest floor; the category raises it to L2 (passed as the
		/// request's DepartmentLevel). Bound to the completion artifact (task, number, completer, files). Configured per category, so it is not in
		/// <see cref="All"/>.
		/// </summary>
		public static readonly SignatureUse DepartmentTaskCompletion = new SignatureUse("department-task-completion", SignatureSubjectKinds.DepartmentTaskCompletion, SignatureIntents.Attest, SignatureLevels.Attest, "department-task-completion/1");

		/// <summary>
		/// Workforce Pro SM11: a reviewer approving a checklist run whose review policy asks for a signature: L1 attest floor; the policy's
		/// ApprovalSignatureLevel raises it to L2 (passed as the request's DepartmentLevel). Intent Review, bound to the approval artifact (review,
		/// run, submission hash). Configured per review policy, so it is not in <see cref="All"/>.
		/// </summary>
		public static readonly SignatureUse ChecklistReview = new SignatureUse("checklist-review-approval", SignatureSubjectKinds.ChecklistReview, SignatureIntents.Review, SignatureLevels.Attest, "checklist-review-approval/1");

		/// <summary>S0: an approver finalizing another member's incident report (L2, bound to the revision checksum). Not configurable.</summary>
		public static readonly SignatureUse IncidentReportApproval = new SignatureUse("incident-report-approval", SignatureSubjectKinds.IncidentReportApproval, SignatureIntents.Approve, SignatureLevels.StepUp, "incident-report-approval/1");

		/// <summary>S0: approving an operational record (L2); the signature is the approval. Not configurable.</summary>
		public static readonly SignatureUse RecordApproval = new SignatureUse("record-approval", SignatureSubjectKinds.RecordApproval, SignatureIntents.Approve, SignatureLevels.StepUp, "record-approval/1");

		/// <summary>S3: an instructor signing off an LMS class roster (L2, bound to the attendance). Not configurable.</summary>
		public static readonly SignatureUse LmsClassRosterSignOff = new SignatureUse("lms-class-roster-sign-off", SignatureSubjectKinds.LmsClassRosterSignOff, SignatureIntents.Certify, SignatureLevels.StepUp, "lms-class-roster-sign-off/1");

		/// <summary>§20: a Records definition Signature field signed (L1; the department may raise it). Not configurable.</summary>
		public static readonly SignatureUse RecordFieldSignature = new SignatureUse("record-field-signature", SignatureSubjectKinds.RecordFieldSignature, SignatureIntents.Attest, SignatureLevels.Attest, "record-field-signature/1");

		/// <summary>§20: issuing an approved Records permit (L2); the signature is the issuance. Not configurable.</summary>
		public static readonly SignatureUse PermitIssuance = new SignatureUse("permit-issuance", SignatureSubjectKinds.PermitIssuance, SignatureIntents.Approve, SignatureLevels.StepUp, "permit-issuance/1");

		/// <summary>§20: approving an investigation case's findings (L2); the signature is the approval. Not configurable.</summary>
		public static readonly SignatureUse InvestigationFindingsApproval = new SignatureUse("investigation-findings-approval", SignatureSubjectKinds.InvestigationFindingsApproval, SignatureIntents.Approve, SignatureLevels.StepUp, "investigation-findings-approval/1");

		/// <summary>§20: the release approver approving a disclosure production (L2), bound to its checksum; release waits for it when an approver is set. Not configurable.</summary>
		public static readonly SignatureUse DisclosureReleaseApproval = new SignatureUse("disclosure-release-approval", SignatureSubjectKinds.DisclosureReleaseApproval, SignatureIntents.Approve, SignatureLevels.StepUp, "disclosure-release-approval/1");

		/// <summary>§20: an administrator accepting an external order connector's terms (L1); the signature is the acknowledgment. Not configurable.</summary>
		public static readonly SignatureUse ConnectorTermsAcceptance = new SignatureUse("connector-terms-acceptance", SignatureSubjectKinds.ConnectorTermsAcceptance, SignatureIntents.Accept, SignatureLevels.Attest, "connector-terms-acceptance/1");

		/// <summary>§20: approving a work order's requested spending (L2); the signature is the approval. Not configurable.</summary>
		public static readonly SignatureUse WorkOrderSpendApproval = new SignatureUse("work-order-spend-approval", SignatureSubjectKinds.WorkOrderSpendApproval, SignatureIntents.Approve, SignatureLevels.StepUp, "work-order-spend-approval/1");

		/// <summary>§20: verifying a completed work order (L2); the signature closes it as verified. Not configurable.</summary>
		public static readonly SignatureUse WorkOrderVerification = new SignatureUse("work-order-verification", SignatureSubjectKinds.WorkOrderVerification, SignatureIntents.Verify, SignatureLevels.StepUp, "work-order-verification/1");

		/// <summary>§20: witnessing an inventory count (L2); the signature is the witness step. Not configurable.</summary>
		public static readonly SignatureUse InventoryCountWitness = new SignatureUse("inventory-count-witness", SignatureSubjectKinds.InventoryCountWitness, SignatureIntents.Witness, SignatureLevels.StepUp, "inventory-count-witness/1");

		/// <summary>§20: the contractor's signature on a deployment time report (L2), replacing the checkbox. Not configurable.</summary>
		public static readonly SignatureUse TimeReportContractorSignature = new SignatureUse("time-report-contractor-signature", SignatureSubjectKinds.TimeReportContractorSignature, SignatureIntents.Attest, SignatureLevels.StepUp, "time-report-contractor-signature/1");

		/// <summary>§20: attesting a Business Ops compliance document as current (L1). Not configurable.</summary>
		public static readonly SignatureUse ComplianceDocumentAttestation = new SignatureUse("compliance-document-attestation", SignatureSubjectKinds.ComplianceDocumentAttestation, SignatureIntents.Attest, SignatureLevels.Attest, "compliance-document-attestation/1");

		/// <summary>§20: signing a reviewed Cal OES MARS rate profile (L2), replacing the typed SignedByName. Not configurable.</summary>
		public static readonly SignatureUse CalOesRateProfileSignature = new SignatureUse("cal-oes-rate-profile-signature", SignatureSubjectKinds.CalOesRateProfileSignature, SignatureIntents.Certify, SignatureLevels.StepUp, "cal-oes-rate-profile-signature/1");

		/// <summary>§20: the responding agency's signer on a Cal OES F-42 (L2), replacing the typed RespondingSignerName. Not configurable.</summary>
		public static readonly SignatureUse CalOesF42ResponderSignature = new SignatureUse("cal-oes-f42-responder-signature", SignatureSubjectKinds.CalOesF42ResponderSignature, SignatureIntents.Certify, SignatureLevels.StepUp, "cal-oes-f42-responder-signature/1");

		/// <summary>§20: approving a certified Incident Back Office time record (L2); the signature is the approval. Not configurable.</summary>
		public static readonly SignatureUse IncidentTimeApproval = new SignatureUse("incident-time-approval", SignatureSubjectKinds.IncidentTimeApproval, SignatureIntents.Approve, SignatureLevels.StepUp, "incident-time-approval/1");

		/// <summary>§20: approving an Incident Back Office demobilization release (L2); the signature is the approval. Not configurable.</summary>
		public static readonly SignatureUse DemobReleaseApproval = new SignatureUse("demob-release-approval", SignatureSubjectKinds.DemobReleaseApproval, SignatureIntents.Approve, SignatureLevels.StepUp, "demob-release-approval/1");

		/// <summary>§20: the requester's conflict-of-interest attestation on a purchase requisition (L2). Not configurable.</summary>
		public static readonly SignatureUse ProcurementConflictAttestation = new SignatureUse("procurement-conflict-attestation", SignatureSubjectKinds.ProcurementConflictAttestation, SignatureIntents.Attest, SignatureLevels.StepUp, "procurement-conflict-attestation/1");

		/// <summary>§20: accepting an Incident Back Office purchase receipt (L2); the signature is the acceptance. Not configurable.</summary>
		public static readonly SignatureUse PurchaseReceiptAcceptance = new SignatureUse("purchase-receipt-acceptance", SignatureSubjectKinds.PurchaseReceiptAcceptance, SignatureIntents.Accept, SignatureLevels.StepUp, "purchase-receipt-acceptance/1");

		/// <summary>§20: the second approver of a department import run (L2), bound to the run's approval digest. Not configurable.</summary>
		public static readonly SignatureUse ImportSecondApproval = new SignatureUse("import-second-approval", SignatureSubjectKinds.ImportSecondApproval, SignatureIntents.Approve, SignatureLevels.StepUp, "import-second-approval/1");

		/// <summary>§20: verifying an external training submission (L2), signed inside the approval. Not configurable.</summary>
		public static readonly SignatureUse TrainingSubmissionVerification = new SignatureUse("training-submission-verification", SignatureSubjectKinds.TrainingSubmissionVerification, SignatureIntents.Verify, SignatureLevels.StepUp, "training-submission-verification/1");

		/// <summary>§20: approving a shift trade (L1); the signature is the approval. Not configurable.</summary>
		public static readonly SignatureUse ShiftTradeApproval = new SignatureUse("shift-trade-approval", SignatureSubjectKinds.ShiftTradeApproval, SignatureIntents.Approve, SignatureLevels.Attest, "shift-trade-approval/1");

		/// <summary>§20: a dispatcher signing off the desk at the end of duty (L1); the signature is the sign-off. Not configurable.</summary>
		public static readonly SignatureUse DispatcherDeskSignOff = new SignatureUse("dispatcher-desk-sign-off", SignatureSubjectKinds.DispatcherDeskSignOff, SignatureIntents.Attest, SignatureLevels.Attest, "dispatcher-desk-sign-off/1");

		/// <summary>"Signed on paper": the member attests that a named person signed a paper copy of an external signature subject (L1).</summary>
		public static readonly SignatureUse PaperSignatureAttestation = new SignatureUse("paper-signature-attestation", SignatureSubjectKinds.PaperSignatureAttestation, SignatureIntents.Attest, SignatureLevels.Attest, "paper-signature-attestation/1");

		public static IReadOnlyList<SignatureUse> All { get; } = new[] { ProtocolApproval, ProtocolReviewStamp, CertificationVerification, ReadAndSign, CourseApproval, ProtocolTranslationApproval, ChecklistWitness };

		/// <summary>
		/// S3: a member's step in a multi-signer request. The step's level is the floor (L1 or L2, never lower than its role needs);
		/// the statement version is the request's. Not a configurable use, so it is not listed in <see cref="All"/>.
		/// </summary>
		public static SignatureUse ForRequestStep(SignatureSubjectKinds subjectKind, SignatureIntents intent, SignatureLevels floor, string statementVersion) =>
			new SignatureUse("request-step:" + ((int)subjectKind).ToString(System.Globalization.CultureInfo.InvariantCulture), subjectKind, intent,
				floor >= SignatureLevels.StepUp ? SignatureLevels.StepUp : SignatureLevels.Attest, statementVersion);
	}

	/// <summary>The per-use floor rule and the artifact hashing every signature uses.</summary>
	public static class SignaturePolicy
	{
		/// <summary>
		/// The level a signature for <paramref name="use"/> needs: the use's floor, or the department's level when it is higher. A
		/// department level below the floor (or one that does not exist) never lowers it.
		/// </summary>
		public static SignatureLevels RequiredLevel(SignatureUse use, int? departmentLevel)
		{
			if (use == null)
				throw new ArgumentNullException(nameof(use));

			var floor = (int)use.Floor;
			// The highest level a member's own signature can reach: L3 is a document seal and L4 an outside signer, never a level a
			// department can demand of an internal signer (S1/S2 appended them to the enum).
			var highest = (int)SignatureLevels.StepUp;
			if (departmentLevel.HasValue && departmentLevel.Value > floor)
				return (SignatureLevels)Math.Min(departmentLevel.Value, highest);

			return use.Floor;
		}

		/// <summary>Whether a signature of <paramref name="level"/> and <paramref name="method"/> meets what the use needs.</summary>
		public static bool Satisfies(SignatureLevels required, bool requirePasskey, SignatureLevels level, SignatureMethods method)
		{
			if ((int)level < (int)required)
				return false;
			if (level >= SignatureLevels.StepUp && method == SignatureMethods.Session)
				return false;
			if (requirePasskey && method != SignatureMethods.Passkey)
				return false;
			return true;
		}

		/// <summary>SHA-256 over the UTF-8 bytes of the canonical artifact text, 64 lower-case hex characters.</summary>
		public static string HashArtifact(string canonicalArtifact)
		{
			var bytes = Encoding.UTF8.GetBytes(canonicalArtifact ?? string.Empty);
			return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
		}

		/// <summary>The first eight characters of a hash, upper case and split in two, as the signature panel shows it ("3F2A-91C0").</summary>
		public static string ShortCode(string sha256)
		{
			if (string.IsNullOrWhiteSpace(sha256) || sha256.Length < 8)
				return string.Empty;
			var head = sha256.Substring(0, 8).ToUpperInvariant();
			return head.Substring(0, 4) + "-" + head.Substring(4, 4);
		}

		/// <summary>True for 64 hex characters.</summary>
		public static bool IsSha256(string value) =>
			!string.IsNullOrEmpty(value) && value.Length == 64 && value.All(Uri.IsHexDigit);

		/// <summary>
		/// The WebAuthn challenge of a signing passkey assertion: 16 random bytes followed by the artifact hash's 32 bytes, so the
		/// authenticator's signature over the client data covers the exact content signed.
		/// </summary>
		public static byte[] PasskeyChallengeFor(string artifactSha256, byte[] random16)
		{
			if (!IsSha256(artifactSha256))
				throw new ArgumentException("A SHA-256 hex digest is required.", nameof(artifactSha256));
			if (random16 == null || random16.Length != 16)
				throw new ArgumentException("Sixteen random bytes are required.", nameof(random16));

			var hash = Convert.FromHexString(artifactSha256);
			var challenge = new byte[48];
			Buffer.BlockCopy(random16, 0, challenge, 0, 16);
			Buffer.BlockCopy(hash, 0, challenge, 16, 32);
			return challenge;
		}

		/// <summary>Whether a signing challenge embeds the artifact hash (its last 32 bytes).</summary>
		public static bool ChallengeEmbeds(byte[] challenge, string artifactSha256)
		{
			if (challenge == null || challenge.Length != 48 || !IsSha256(artifactSha256))
				return false;
			var hash = Convert.FromHexString(artifactSha256);
			return challenge.AsSpan(16, 32).SequenceEqual(hash);
		}
	}

	/// <summary>
	/// What a caller proves when asking for a signature. Built by the web or API layer from server-side evidence only (never from
	/// the request body): the signing service decides the level from it.
	/// </summary>
	public sealed class SignatureProof
	{
		public string UserId { get; set; }

		/// <summary>When this session last completed a second factor, from server-side evidence; null when it has not.</summary>
		public DateTime? StepUpVerifiedOnUtc { get; set; }

		/// <summary>The evidence's method (MfaEvidenceMethod), for the record.</summary>
		public int? StepUpMethod { get; set; }

		/// <summary>
		/// When this session last entered its password or signed in at the department's provider again (server-side first-factor
		/// reauthentication evidence); null when it has not. Counts only where the department's step-up policy allows that kind for the area.
		/// </summary>
		public DateTime? ReauthenticatedOnUtc { get; set; }

		/// <summary>The reauthentication's method (MfaEvidenceMethod Password or Sso).</summary>
		public int? ReauthenticationMethod { get; set; }

		/// <summary>A verified signing passkey assertion: the passkey's id.</summary>
		public string PasskeyId { get; set; }

		/// <summary>The challenge id the passkey assertion answered.</summary>
		public string PasskeyChallengeId { get; set; }

		/// <summary>The artifact hash the passkey assertion's challenge embedded (checked against the artifact being signed).</summary>
		public string PasskeyBoundSha256 { get; set; }

		public DateTime? PasskeyVerifiedOnUtc { get; set; }

		public string IpAddress { get; set; }

		public string UserAgent { get; set; }

		public static SignatureProof SessionOnly(string userId, string ipAddress = null, string userAgent = null) =>
			new SignatureProof { UserId = userId, IpAddress = ipAddress, UserAgent = userAgent };
	}

	/// <summary>A request to sign one artifact.</summary>
	public sealed class SignatureRequest
	{
		public int DepartmentId { get; set; }
		public SignatureUse Use { get; set; }
		public string SubjectId { get; set; }
		public string RevisionId { get; set; }
		public string ArtifactSha256 { get; set; }
		public string StatementText { get; set; }

		/// <summary>A department level above the use's floor (never below it).</summary>
		public int? DepartmentLevel { get; set; }

		/// <summary>The department requires a passkey for this use.</summary>
		public bool RequirePasskey { get; set; }

		/// <summary>S3: the multi-signer request a member's step signature answers (stored on the record), when it answers one.</summary>
		public int? SignatureRequestId { get; set; }

		/// <summary>
		/// The department step-up area this signature belongs to (approvals name theirs); null = from the use (read-and-sign is
		/// acknowledgments, everything else signatures).
		/// </summary>
		public Security.StepUpArea? StepUpArea { get; set; }
	}

	public enum SignatureOutcomes
	{
		Signed = 0,
		/// <summary>The use needs L2 and the session has no fresh step-up or hash-bound passkey assertion.</summary>
		StepUpRequired = 1,
		/// <summary>The department requires a passkey for this use.</summary>
		PasskeyRequired = 2,
		/// <summary>The passkey assertion was bound to different content.</summary>
		ArtifactMismatch = 3,
		InvalidRequest = 4
	}

	public sealed class SignatureResult
	{
		public SignatureOutcomes Outcome { get; set; }
		public SignatureRecord Record { get; set; }
		public bool Succeeded => Outcome == SignatureOutcomes.Signed && Record != null;

		public static SignatureResult Of(SignatureOutcomes outcome) => new SignatureResult { Outcome = outcome };
	}

	/// <summary>The outcome of re-checking a signature against the artifact as it is now.</summary>
	public enum SignatureVerificationStates
	{
		/// <summary>The artifact still hashes to what was signed.</summary>
		Valid = 0,
		/// <summary>The artifact has changed since it was signed (the signature still stands for the old content).</summary>
		ArtifactChanged = 1,
		/// <summary>The signature was voided.</summary>
		Voided = 2,
		/// <summary>The subject no longer exists, so nothing can be recomputed.</summary>
		SubjectMissing = 3
	}

	public sealed class SignatureVerification
	{
		public SignatureRecord Record { get; set; }
		public SignatureVerificationStates State { get; set; }
		public string CurrentSha256 { get; set; }
		public bool IsValid => State == SignatureVerificationStates.Valid;
	}
}
