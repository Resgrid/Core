using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Resgrid.Model.Events
{
	/// <summary>One template variable of a content workflow family: the payload property it reads, its type, what it means and a sample.</summary>
	public sealed class ContentWorkflowVariable
	{
		public ContentWorkflowVariable(string property, string dataType, string description, object sample)
		{
			Property = property;
			DataType = dataType;
			Description = description;
			Sample = sample;
			Variable = ContentWorkflowTriggers.ToSnakeCase(property);
		}

		/// <summary>The payload's property name ("ProtocolVersionId").</summary>
		public string Property { get; }

		/// <summary>The variable under the family's prefix ("protocol_version_id").</summary>
		public string Variable { get; }

		/// <summary>int, string, datetime, bool or decimal (the catalog's types).</summary>
		public string DataType { get; }

		public string Description { get; }

		public object Sample { get; }
	}

	/// <summary>
	/// One event family: the payload type, the template prefix it maps to, its triggers with the change each one means, and its variables.
	/// </summary>
	public sealed class ContentWorkflowFamily
	{
		public ContentWorkflowFamily(string prefix, Type payloadType, string userIdProperty, string changeDescription,
			IReadOnlyDictionary<WorkflowTriggerEventType, string> changes, IReadOnlyList<ContentWorkflowVariable> variables)
		{
			Prefix = prefix;
			PayloadType = payloadType;
			UserIdProperty = userIdProperty;
			ChangeDescription = changeDescription;
			Changes = changes;
			Variables = variables;
		}

		/// <summary>The Scriban object the variables sit under ("protocol_event").</summary>
		public string Prefix { get; }

		public Type PayloadType { get; }

		/// <summary>The payload property whose member fills the common user.* block (null: none).</summary>
		public string UserIdProperty { get; }

		public string ChangeDescription { get; }

		/// <summary>Trigger to the change it means ("Published").</summary>
		public IReadOnlyDictionary<WorkflowTriggerEventType, string> Changes { get; }

		public IReadOnlyList<ContentWorkflowVariable> Variables { get; }
	}

	/// <summary>
	/// The round-7C workflow triggers of the Protocols, Training/LMS, signing and knowledge build (218-219, 230-235, 248-274), one table
	/// that drives the variable catalog, the template context, the sample data and the trigger names in the workflow picker. Each
	/// family's payload is its event class in Events/ContentWorkflowEvents.cs; <c>change</c> comes from the run's trigger.
	/// </summary>
	public static class ContentWorkflowTriggers
	{
		private const string Member = "4b8e1c2d-7a90-4f3e-b1d2-6c5a4e3f2b1a";
		private const string Officer = "6c5a4e3f-2b1a-4b8e-9c2d-7a904f3eb1d2";

		private static readonly DateTime SampleDay = new DateTime(2026, 11, 24, 15, 0, 0, DateTimeKind.Utc);

		private static ContentWorkflowVariable V(string property, string dataType, string description, object sample) =>
			new ContentWorkflowVariable(property, dataType, description, sample);

		private static IReadOnlyDictionary<WorkflowTriggerEventType, string> Map(params (WorkflowTriggerEventType Trigger, string Change)[] pairs) =>
			pairs.ToDictionary(p => p.Trigger, p => p.Change);

		public static readonly IReadOnlyList<ContentWorkflowFamily> Families = new List<ContentWorkflowFamily>
		{
			new ContentWorkflowFamily("protocol_event", typeof(ProtocolWorkflowEvent), "UserId",
				"Published, Retired, Expired, ReviewDue, ReviewOverdue, BulletinIssued, BulletinWithdrawn, TranslationApproved or PublicLinkChanged",
				Map((WorkflowTriggerEventType.ProtocolVersionPublished, "Published"), (WorkflowTriggerEventType.ProtocolRetired, "Retired"),
					(WorkflowTriggerEventType.ProtocolVersionExpired, "Expired"), (WorkflowTriggerEventType.ProtocolReviewDue, "ReviewDue"),
					(WorkflowTriggerEventType.ProtocolReviewOverdue, "ReviewOverdue"), (WorkflowTriggerEventType.ProtocolBulletinIssued, "BulletinIssued"),
					(WorkflowTriggerEventType.ProtocolBulletinWithdrawn, "BulletinWithdrawn"), (WorkflowTriggerEventType.ProtocolTranslationApproved, "TranslationApproved"),
					(WorkflowTriggerEventType.ProtocolPublicLinkChanged, "PublicLinkChanged")),
				new[]
				{
					V("ProtocolId", "int", "Protocol ID (0 for a category public link)", 42),
					V("ProtocolVersionId", "int", "Protocol version ID (0 when none)", 118),
					V("ProtocolCode", "string", "Protocol code", "SOG-12"),
					V("ProtocolNumber", "string", "Protocol number", "4.12"),
					V("ProtocolName", "string", "Protocol name (a category public link: the category's name)", "Mayday procedures"),
					V("ProtocolKind", "string", "Dispatch, Sog, ClinicalGuideline, Policy, Procedure, Reference or Bulletin", "Sog"),
					V("CategoryId", "int", "Protocol category ID (0 when none)", 3),
					V("VersionLabel", "string", "Version number (\"2.0\")", "2.0"),
					V("IsMajorVersion", "bool", "True for a major version (x.0)", true),
					V("RequiresAcknowledgment", "bool", "True when members must read and sign the version", true),
					V("EffectiveOn", "datetime", "When the version took effect (UTC)", SampleDay),
					V("ExpiresOn", "datetime", "When the version expires (UTC), when it does", SampleDay.AddDays(365)),
					V("NextReviewOn", "datetime", "When the protocol's next review is due (UTC)", SampleDay.AddDays(365)),
					V("ReviewStage", "string", "Review reminders: ThirtyDays, SevenDays or Overdue", "ThirtyDays"),
					V("Locale", "string", "Translation approved: the translation's language (\"es\")", "es"),
					V("TranslationId", "int", "Translation ID (0 when none)", 0),
					V("PublicLinkId", "int", "Public link ID (0 when none)", 0),
					V("PublicLinkKind", "string", "Public link: Protocol or Category", null),
					V("PublicLinkAction", "string", "Public link: Created or Revoked", null),
					V("EmbedEnabled", "bool", "Public link: whether it may be embedded on the department's site", false),
					V("OwnerUserId", "string", "The protocol owner's user ID", Officer),
					V("UserId", "string", "The member who acted (empty for the scheduled worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("acknowledgment", typeof(ProtocolAcknowledgmentWorkflowEvent), "UserId",
				"Assigned, Completed or Overdue",
				Map((WorkflowTriggerEventType.ProtocolAcknowledgmentAssigned, "Assigned"), (WorkflowTriggerEventType.ProtocolAcknowledgmentCompleted, "Completed"),
					(WorkflowTriggerEventType.ProtocolAcknowledgmentOverdue, "Overdue")),
				new[]
				{
					V("AcknowledgmentId", "int", "Acknowledgment ID", 901),
					V("ProtocolId", "int", "Protocol ID", 42),
					V("ProtocolVersionId", "int", "Protocol version ID", 118),
					V("ProtocolCode", "string", "Protocol code", "SOG-12"),
					V("ProtocolName", "string", "Protocol name", "Mayday procedures"),
					V("VersionLabel", "string", "Version number", "2.0"),
					V("IsBulletin", "bool", "True for a priority bulletin", false),
					V("UserId", "string", "The member who owes (or signed) it", Member),
					V("AssignmentSource", "string", "Publish, AudienceEntry or Bulletin", "Publish"),
					V("AssignedOn", "datetime", "When it was assigned (UTC)", SampleDay.AddDays(-14)),
					V("DueOn", "datetime", "When it is due (UTC)", SampleDay.AddDays(-7)),
					V("CompletedOn", "datetime", "When it was signed and complete (UTC)", null),
					V("ReminderStage", "string", "Overdue: Overdue, or Escalated when the supervisor was told", "Overdue"),
					V("DaysOverdue", "int", "Days past the due date (overdue only)", 7),
					V("QuizRequired", "bool", "True when a quiz must be passed to complete it", false),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("dispatch_case", typeof(DispatchCaseWorkflowEvent), "UserId",
				"DeterminantChanged, ReviewSent or ReviewAcknowledged",
				Map((WorkflowTriggerEventType.CallDeterminantChanged, "DeterminantChanged"), (WorkflowTriggerEventType.DispatchCaseReviewSent, "ReviewSent"),
					(WorkflowTriggerEventType.DispatchCaseReviewAcknowledged, "ReviewAcknowledged")),
				new[]
				{
					V("CallId", "int", "Call ID", 1001),
					V("CallNumber", "string", "Call number", "26-1001"),
					V("CallProtocolId", "int", "The protocol's row on the call", 77),
					V("ProtocolId", "int", "Protocol ID", 42),
					V("ProtocolVersionId", "int", "Protocol version the call cites (0 when none)", 118),
					V("ProtocolCode", "string", "Protocol code", "EMD-26"),
					V("ProtocolName", "string", "Protocol name", "Sick person"),
					V("VersionLabel", "string", "Version number", "2.0"),
					V("Determinant", "string", "The determinant on the call now", "26-C-1"),
					V("PreviousDeterminant", "string", "Determinant changed: the determinant before", "26-A-1"),
					V("ComputedDeterminant", "string", "What the case flow reached on its own", "26-A-1"),
					V("Overridden", "bool", "True when a dispatcher's override stands", true),
					V("ReviewId", "int", "Dispatch case review ID (0 when none)", 0),
					V("ReviewScore", "int", "The review's overall score, 0-100 (0 when none)", 0),
					V("QuestionCount", "int", "Questions scored", 0),
					V("QuestionPoints", "int", "Question compliance points", 0),
					V("InstructionCount", "int", "Instructions scored", 0),
					V("InstructionPoints", "int", "Instruction compliance points", 0),
					V("UserId", "string", "The dispatcher (who changed the determinant, or whose case was reviewed)", Member),
					V("ReviewerUserId", "string", "The reviewing officer's user ID", null),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("exchange_listing", typeof(ExchangeListingWorkflowEvent), "UserId",
				"Reviewed",
				Map((WorkflowTriggerEventType.ExchangeListingReviewed, "Reviewed")),
				new[]
				{
					V("ListingId", "int", "Community exchange listing ID", 15),
					V("ItemKind", "string", "Protocol, Training, SkillSheet or LessonPlan", "Protocol"),
					V("ListingTitle", "string", "The listing's title", "Mayday procedures"),
					V("VersionLabel", "string", "The submitted version", "2.0"),
					V("Decision", "string", "Listed, Rejected or Removed", "Listed"),
					V("UserId", "string", "The member who submitted it", Officer),
					V("SubmittedOn", "datetime", "When it was submitted (UTC)", SampleDay.AddDays(-3)),
					V("ReviewedOn", "datetime", "When it was reviewed (UTC)", SampleDay),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("knowledge_gap", typeof(KnowledgeGapWorkflowEvent), null,
				"Recorded",
				Map((WorkflowTriggerEventType.KnowledgeGapRecorded, "Recorded")),
				new[]
				{
					V("KnowledgeGapId", "int", "Knowledge gap ID (the question itself is read in Knowledge, never sent)", 33),
					V("GapReason", "string", "NotCovered or ThumbsDown", "NotCovered"),
					V("Surface", "string", "Where it was asked: Library, Protocol, Training, Assistant, Call, Api, Help or Course", "Library"),
					V("NearestSourceCount", "int", "Sources that came close", 2),
					V("AskedOn", "datetime", "When it was asked (UTC)", SampleDay),
					V("OccurredOn", "datetime", "When it was recorded (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("sealed_document", typeof(DocumentSealingWorkflowEvent), "UserId",
				"Sealed or Failed",
				Map((WorkflowTriggerEventType.DocumentSealed, "Sealed"), (WorkflowTriggerEventType.DocumentSealingFailed, "Failed")),
				new[]
				{
					V("SealedDocumentId", "int", "Sealed document ID", 7),
					V("SubjectKind", "string", "What was sealed (ProtocolVersion, ProtocolBook, TimeReport, SkillEvaluation...)", "ProtocolVersion"),
					V("SubjectId", "string", "The sealed item's ID", "118"),
					V("DocumentTitle", "string", "The document's title", "SOG-12 Mayday procedures v2.0"),
					V("DocumentRole", "string", "Sealed, ProviderCompleted, ProviderAuditCertificate or SealedExternalPdf", "Sealed"),
					V("SignatureRequestId", "int", "The signature request it closes (0 when none)", 0),
					V("Status", "string", "Sealed or Failed", "Sealed"),
					V("PadesLevel", "string", "BaselineT, BaselineLT or BaselineLTA", "BaselineLTA"),
					V("Attempts", "int", "Sealing attempts made", 1),
					V("ErrorCode", "string", "Failed: a short error code", null),
					V("SealedOn", "datetime", "When it was sealed (UTC)", SampleDay),
					V("UserId", "string", "The member who asked for the document (empty for the system)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("course_event", typeof(CourseWorkflowEvent), "UserId",
				"VersionPublished, Completed, AssessmentGraded, Assigned, AwaitingGrading or Retired",
				Map((WorkflowTriggerEventType.CourseVersionPublished, "VersionPublished"), (WorkflowTriggerEventType.CourseCompleted, "Completed"),
					(WorkflowTriggerEventType.AssessmentGraded, "AssessmentGraded"), (WorkflowTriggerEventType.CourseAssigned, "Assigned"),
					(WorkflowTriggerEventType.AssessmentAwaitingGrading, "AwaitingGrading"), (WorkflowTriggerEventType.CourseRetired, "Retired")),
				new[]
				{
					V("CourseId", "int", "LMS course ID", 31),
					V("CourseVersionId", "int", "LMS course version ID (0 when none)", 64),
					V("CourseCode", "string", "Course code", "SCBA-26"),
					V("CourseTitle", "string", "Course title", "SCBA refresher 2026"),
					V("VersionLabel", "string", "Version number", "1.0"),
					V("IsMajorVersion", "bool", "Version published: true for a major version", false),
					V("IsAcademy", "bool", "True for Resgrid Academy content", false),
					V("Hours", "decimal", "Credit hours", 2m),
					V("DueOn", "datetime", "Assigned: the due date the officer set (UTC), when there is one", null),
					V("UserId", "string", "The learner (empty for a version published or a course retired)", Member),
					V("ActorUserId", "string", "The member who published, assigned, graded or retired it", Officer),
					V("EnrollmentId", "int", "Enrollment ID (0 when none)", 512),
					V("AttemptId", "int", "Graded attempt ID (0 when none)", 0),
					V("LessonId", "int", "Graded lesson ID (0 when none)", 0),
					V("LessonTitle", "string", "Graded lesson title", null),
					V("Passed", "bool", "Assessment graded: whether it passed", true),
					V("Score", "decimal", "Assessment graded: the score (percent)", 85m),
					V("TestedOut", "bool", "Completed: true when a pre-test was passed instead", false),
					V("CertificationTypeId", "int", "The certification type a completion issues (0 when none)", 0),
					V("CompletedOn", "datetime", "When the course was completed (UTC)", SampleDay),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("skill_event", typeof(SkillWorkflowEvent), "UserId",
				"EvaluationCompleted or TaskBookClosed",
				Map((WorkflowTriggerEventType.SkillEvaluationCompleted, "EvaluationCompleted"), (WorkflowTriggerEventType.TaskBookClosed, "TaskBookClosed")),
				new[]
				{
					V("EvaluationId", "int", "Skill evaluation ID (0 when none)", 88),
					V("SkillSheetId", "int", "Skill sheet ID (0 when none)", 9),
					V("TaskBookId", "int", "Position task book ID (0 when none)", 0),
					V("SkillCode", "string", "Skill sheet code, or the task book's position code", "SS-SCBA"),
					V("SkillTitle", "string", "Evaluation title, or the task book's name", "SCBA donning"),
					V("UserId", "string", "The member evaluated, or the task book's trainee", Member),
					V("ActorUserId", "string", "The evaluator, or the certifying official", Officer),
					V("Result", "string", "Passed or Failed (evaluation); Certified, Expired or Cancelled (task book)", "Passed"),
					V("Score", "decimal", "Evaluation score (percent)", 92m),
					V("CriticalFailed", "bool", "True when a critical step failed", false),
					V("MemberCount", "int", "Members evaluated together", 1),
					V("CertificationTypeId", "int", "Task book: the certification type it certifies (0 when none)", 0),
					V("CompletedOn", "datetime", "When it was completed or closed (UTC)", SampleDay),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("enforcement", typeof(RequirementEnforcementWorkflowEvent), "UserId",
				"Undone",
				Map((WorkflowTriggerEventType.RequirementEnforcementUndone, "Undone")),
				new[]
				{
					V("EnforcementId", "int", "Enforcement ID", 14),
					V("RequirementId", "int", "Learning requirement ID", 12),
					V("RequirementName", "string", "Learning requirement name", "Annual SCBA refresher"),
					V("UserId", "string", "The member whose certification was restored", Member),
					V("CertificationId", "int", "The member's certification record ID", 301),
					V("CertificationTypeId", "int", "Certification type ID", 5),
					V("UndoReason", "string", "Completed, Lapse, NoLongerApplies or Manual", "Completed"),
					V("RestoredRoleCount", "int", "Roles given back", 1),
					V("EnforcedOn", "datetime", "When it was enforced (UTC)", SampleDay.AddDays(-10)),
					V("ActorUserId", "string", "The officer who undid it (empty for the system)", null),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("training_request", typeof(TrainingRequestWorkflowEvent), "UserId",
				"Submitted or Decided",
				Map((WorkflowTriggerEventType.TrainingRequestSubmitted, "Submitted"), (WorkflowTriggerEventType.TrainingRequestDecided, "Decided")),
				new[]
				{
					V("RequestId", "int", "Training request ID", 21),
					V("UserId", "string", "The requesting member", Member),
					V("RequestTitle", "string", "What the member asked to attend", "Fire Officer I"),
					V("Provider", "string", "Training provider", "State Fire Academy"),
					V("CourseCode", "string", "Course code", "FO-1"),
					V("CategoryId", "int", "Training category ID (0 when none)", 2),
					V("StartsOn", "datetime", "Start date", SampleDay.AddDays(30)),
					V("EndsOn", "datetime", "End date", SampleDay.AddDays(34)),
					V("Hours", "decimal", "Hours", 40m),
					V("TotalCost", "decimal", "Tuition, travel and other costs", 1250m),
					V("Currency", "string", "Currency", "USD"),
					V("Status", "string", "Submitted, Approved or Rejected", "Submitted"),
					V("AwaitingStep", "string", "Submitted: Supervisor or TrainingOfficer", "Supervisor"),
					V("DecidedByUserId", "string", "Decided: the approver's user ID", null),
					V("SubmittedOn", "datetime", "When it was submitted (UTC)", SampleDay),
					V("DecidedOn", "datetime", "When it was decided (UTC)", null),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("training_admin", typeof(TrainingAdminWorkflowEvent), "UserId",
				"AddonLapsed, AddonReactivated, DataExportReady or SeatsChanged",
				Map((WorkflowTriggerEventType.LmsAddonLapsed, "AddonLapsed"), (WorkflowTriggerEventType.LmsAddonReactivated, "AddonReactivated"),
					(WorkflowTriggerEventType.LmsDataExportReady, "DataExportReady"), (WorkflowTriggerEventType.LmsSeatsChanged, "SeatsChanged")),
				new[]
				{
					V("LapseReason", "string", "Lapsed: RenewalCancelled, PaymentFailed, Revoked or Unknown", "PaymentFailed"),
					V("LapsedSince", "datetime", "When the lapse began (UTC)", SampleDay.AddDays(-2)),
					V("PaidThrough", "datetime", "The add-on's paid-through date (UTC)", SampleDay.AddDays(-9)),
					V("Packs", "int", "Seat packs (seats changed by an officer: 0 when not read)", 2),
					V("PreviousPacks", "int", "Seats changed by a renewal: the packs before (0 otherwise)", 0),
					V("SeatsAdded", "int", "Seats changed: member seats enabled (a count, never who)", 3),
					V("SeatsRemoved", "int", "Seats changed: member seats disabled (a count, never who)", 0),
					V("EnabledSeats", "int", "Seats changed: member seats in use afterwards (0 when not read)", 18),
					V("ExportId", "int", "Data export ID (0 when none)", 0),
					V("ExportScope", "string", "Data export: Full or RecordsOnly", null),
					V("IncludesMedia", "bool", "Data export: true when course media is included", false),
					V("SizeBytes", "int", "Data export size in bytes", 0),
					V("ExpiresOn", "datetime", "Data export: when the download expires (UTC)", null),
					V("UserId", "string", "The member who asked for the export or changed the seats (empty otherwise)", null),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("signature_step", typeof(SignatureStepWorkflowEvent), "UserId",
				"Assigned",
				Map((WorkflowTriggerEventType.SignatureStepAssigned, "Assigned")),
				new[]
				{
					V("SignatureRequestId", "int", "Signature request ID", 42),
					V("SignerId", "int", "The step's signer row ID", 7),
					V("SubjectKind", "string", "What is signed (SkillEvaluation, TimeReport, ChecklistWitness...)", "SkillEvaluation"),
					V("SubjectId", "string", "The signed item's ID", "evaluation:88"),
					V("RequestTitle", "string", "The request's title", "SCBA donning evaluation"),
					V("StepOrder", "int", "The step's place in the order", 2),
					V("SignerRole", "string", "Member, CertifyingOfficial, Evaluator, Vendor or Recipient", "CertifyingOfficial"),
					V("UserId", "string", "The member whose turn it is", Officer),
					V("RequestedByUserId", "string", "The member who asked for the signatures", Member),
					V("ExpiresOn", "datetime", "When the request expires (UTC)", SampleDay.AddDays(14)),
					V("OccurredOn", "datetime", "When the turn started (UTC)", SampleDay)
				}),

			// Round 9A (275-278): certifications backed by training.
			new ContentWorkflowFamily("certification_event", typeof(CertificationTrainingWorkflowEvent), "UserId",
				"Issued, Renewed, RevokedByVoid or RequirementsDue",
				Map((WorkflowTriggerEventType.CertificationIssuedByTraining, "Issued"), (WorkflowTriggerEventType.CertificationRenewedByTraining, "Renewed"),
					(WorkflowTriggerEventType.CertificationRevokedByVoid, "RevokedByVoid"), (WorkflowTriggerEventType.CertificationRequirementsDue, "RequirementsDue")),
				new[]
				{
					V("CertificationId", "int", "The member's certification record ID", 301),
					V("CertificationTypeId", "int", "Certification type ID", 5),
					V("CertificationTypeName", "string", "Certification type name", "Vehicle operator"),
					V("CertificationTypeCode", "string", "Certification type code", "VEH-OP"),
					V("UserId", "string", "The holder", Member),
					V("Source", "string", "CourseCompletion, PathCompletion, RequirementSet or CycleAutoRenew", "RequirementSet"),
					V("Outcome", "string", "Issued, Renewed or NextCycle; a void: Withdrawn or Restored", "Renewed"),
					V("ExpiresOn", "datetime", "The expiry now (UTC date), when it expires", SampleDay.AddDays(365)),
					V("PreviousExpiresOn", "datetime", "The expiry before (UTC date), when there was one", SampleDay.AddDays(30)),
					V("ItemsDone", "int", "Requirement items complete", 4),
					V("ItemsTotal", "int", "Requirement items in the set (0 when no set is involved)", 4),
					V("DaysUntilExpiry", "int", "Requirements due: days until the expiry (negative in the grace period)", 30),
					V("IssuanceId", "int", "The issuance ledger row (0 when none)", 77),
					V("ActorUserId", "string", "The member who caused it (empty for the scheduled worker)", null),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Round 9B (280-285): members' training hours submissions with evidence, their optional review, and voided recorded completions.
			new ContentWorkflowFamily("training_submission", typeof(TrainingSubmissionWorkflowEvent), "UserId",
				"Received, Approved, Denied, InfoRequested or Resubmitted",
				Map((WorkflowTriggerEventType.TrainingSubmissionReceived, "Received"), (WorkflowTriggerEventType.TrainingSubmissionApproved, "Approved"),
					(WorkflowTriggerEventType.TrainingSubmissionDenied, "Denied"), (WorkflowTriggerEventType.TrainingSubmissionInfoRequested, "InfoRequested"),
					(WorkflowTriggerEventType.TrainingSubmissionResubmitted, "Resubmitted")),
				new[]
				{
					V("LearningRecordId", "int", "Transcript record ID of the submission", 1204),
					V("UserId", "string", "The member who submitted it", Member),
					V("RecordTitle", "string", "What the member completed", "Hazardous materials refresher"),
					V("CourseCode", "string", "Course or CE / CPD number", "HM-8-2026"),
					V("CategoryId", "int", "Training category ID (0 when none)", 2),
					V("Hours", "decimal", "Hours", 8m),
					V("CeHours", "decimal", "CE / CPD hours (0 when none)", 8m),
					V("ReviewState", "string", "AwaitingReview, InfoRequested, Approved, Denied or SelfReported", "AwaitingReview"),
					V("ReviewRequired", "bool", "Received: true when it waits for a reviewer, false when accepted as self-reported", true),
					V("EvidenceFiles", "int", "Evidence files attached (a count)", 2),
					V("ReviewerUserId", "string", "The reviewer who decided or asked for more information (empty otherwise)", null),
					V("CompletedOn", "datetime", "When the training was completed", SampleDay.AddDays(-3)),
					V("SubmittedOn", "datetime", "When it was (re)submitted (UTC)", SampleDay),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("completion_void", typeof(TrainingCompletionVoidedWorkflowEvent), "UserId",
				"Voided",
				Map((WorkflowTriggerEventType.TrainingCompletionRecordingVoided, "Voided")),
				new[]
				{
					V("RecordingId", "int", "Recorded completion ID", 88),
					V("UserId", "string", "The member whose recorded completion was voided", Member),
					V("VoidedByUserId", "string", "The member who voided it", Officer),
					V("TargetKind", "string", "Training (baseline training) or Course (LMS course)", "Training"),
					V("TargetId", "int", "Training or course ID", 31),
					V("TargetName", "string", "Training or course name", "CPR and AED recertification"),
					V("LearningRecordId", "int", "Transcript record ID (0 when none)", 1204),
					V("CompletedOn", "datetime", "The completion date that was voided", SampleDay.AddDays(-7)),
					V("OccurredOn", "datetime", "When it was voided (UTC)", SampleDay)
				}),

			// Round 10 A3 (286-295): protocol and course sets over Department Links, LMS sponsorship, and mutual-aid countersignature.
			new ContentWorkflowFamily("content_set", typeof(ContentSetWorkflowEvent), "ActorUserId",
				"UpdateArrived, UpdateApplied, Subscribed, ProposalReceived or ProposalAnswered",
				Map((WorkflowTriggerEventType.ContentSetUpdateArrived, "UpdateArrived"), (WorkflowTriggerEventType.ContentSetUpdateApplied, "UpdateApplied"),
					(WorkflowTriggerEventType.ContentSetSubscribed, "Subscribed"), (WorkflowTriggerEventType.ContentSetProposalReceived, "ProposalReceived"),
					(WorkflowTriggerEventType.ContentSetProposalAnswered, "ProposalAnswered")),
				new[]
				{
					V("SetId", "int", "Set ID", 12),
					V("SetName", "string", "Set name", "County EMS protocols"),
					V("SetKind", "string", "Protocols or Training", "Protocols"),
					V("ItemKind", "string", "Protocol, LmsCourse or Training (empty for a subscription)", "Protocol"),
					V("ItemTitle", "string", "The protocol, course or training", "Stroke"),
					V("PublisherDepartmentId", "int", "The publishing department ID", 40),
					V("SubscriberDepartmentId", "int", "The subscribing department ID", 1),
					V("VersionLabel", "string", "The publisher's version", "3.1"),
					V("EffectiveOn", "datetime", "When the update goes (or went) into force (UTC)", SampleDay.AddDays(2)),
					V("State", "string", "NewVersion or NewItem; Open, Accepted or Declined; Active", "NewVersion"),
					V("ActorUserId", "string", "The member who caused it (empty for the scheduled worker or an automatic acceptance)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("lms_sponsorship", typeof(LmsSponsorshipWorkflowEvent), "ActorUserId",
				"Started or Ended",
				Map((WorkflowTriggerEventType.LmsSponsorshipStarted, "Started"), (WorkflowTriggerEventType.LmsSponsorshipEnded, "Ended")),
				new[]
				{
					V("SponsorshipId", "int", "Sponsorship ID", 5),
					V("SponsorDepartmentId", "int", "The department that pays", 40),
					V("SponsoredDepartmentId", "int", "The sponsored department", 1),
					V("OtherDepartment", "string", "The other party's department name", "Lakeside Volunteer Fire"),
					V("SeatLimit", "int", "The seat limit (0 when none)", 25),
					V("EndReason", "string", "Ended: EndedBySponsor, DeclinedBySponsored or LinkRevoked", null),
					V("ActorUserId", "string", "The member who caused it (empty for the scheduled worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("mutual_aid_countersign", typeof(MutualAidCountersignWorkflowEvent), "ActorUserId",
				"Requested, Countersigned or Declined",
				Map((WorkflowTriggerEventType.MutualAidCountersignRequested, "Requested"), (WorkflowTriggerEventType.MutualAidAgreementCountersigned, "Countersigned"),
					(WorkflowTriggerEventType.MutualAidCountersignDeclined, "Declined")),
				new[]
				{
					V("MutualAidAgreementId", "int", "Agreement ID (in the originating department)", 9),
					V("AgreementTitle", "string", "Agreement title", "Automatic aid: north county"),
					V("OriginDepartmentId", "int", "The department whose agreement it is", 1),
					V("PartnerDepartmentId", "int", "The partner department that countersigns", 40),
					V("DepartmentLinkId", "int", "The Department Link it was routed over", 3),
					V("SignatureRequestId", "int", "The partner's signature request (0 when none)", 77),
					V("State", "string", "Requested, Countersigned, Declined or Lapsed", "Requested"),
					V("ActorUserId", "string", "The member who caused it (empty for the scheduled worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("deployment_partner_sign", typeof(RecordDeploymentPartnerWorkflowEvent), "ActorUserId",
				"Requested or Decided",
				Map((WorkflowTriggerEventType.RecordDeploymentPartnerSignRequested, "Requested"), (WorkflowTriggerEventType.RecordDeploymentPartnerSignDecided, "Decided")),
				new[]
				{
					V("OriginDepartmentId", "int", "The department filling the order", 1),
					V("PartnerDepartmentId", "int", "The linked partner department that accepts the assignment", 40),
					V("OrderNumber", "string", "The order number", "CA-XXX-012345"),
					V("RequestNumber", "string", "The request number the fill answers", "O-12"),
					V("ResourceType", "string", "The resource type", "Type 3 Engine"),
					V("SignatureRequestId", "int", "The partner's signature request (0 when none)", 77),
					V("State", "string", "Requested, Signed, Declined or Lapsed", "Requested"),
					V("ActorUserId", "string", "The member who caused it (empty for the scheduled worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Workforce Pro (shifts plan §12.2), payloads in Events/WorkforceProWorkflowEvents.cs.
			new ContentWorkflowFamily("task_event", typeof(DepartmentTaskWorkflowEvent), "AssigneeUserId",
				"Assigned, Overdue, Completed, Verified or Cancelled",
				Map((WorkflowTriggerEventType.TaskAssigned, "Assigned"), (WorkflowTriggerEventType.TaskOverdue, "Overdue"),
					(WorkflowTriggerEventType.TaskCompleted, "Completed"), (WorkflowTriggerEventType.TaskVerified, "Verified"),
					(WorkflowTriggerEventType.TaskCancelled, "Cancelled")),
				new[]
				{
					V("TaskId", "string", "Task ID", "3f2b1a4b-8e1c-4d7a-9c2d-7a904f3eb1d2"),
					V("TaskNumber", "string", "The task's number as issued", "TSK-2026-000012"),
					V("CategoryId", "string", "Category ID", "9c2d7a90-4f3e-4b1d-a26c-5a4e3f2b1a4b"),
					V("CategoryName", "string", "The category's name", "Corrective action"),
					V("Priority", "string", "Low, Normal, High or Urgent", "High"),
					V("State", "string", "Open, InProgress, Blocked, Done, Verified or Cancelled", "Open"),
					V("AudienceKind", "string", "Person, Role, Group or Unit", "Role"),
					V("AudienceId", "string", "The member's user ID, or the role, group or unit ID", "12"),
					V("AssigneeUserId", "string", "The member the task is with (empty for an unclaimed shared task)", Member),
					V("DueOn", "datetime", "When it is due (UTC)", SampleDay.AddDays(1)),
					V("SourceKind", "string", "Manual, ChecklistItem, RecordRow, InspectionViolation, Call or Recurrence", "Manual"),
					V("SourceId", "string", "The source's ID (a checklist run, record, violation or call)", null),
					V("CallId", "int", "The call it came from (0 when none)", 0),
					V("WorkOrderId", "string", "Cancelled as Promoted: the work order it became", null),
					V("RecurrenceId", "string", "The recurrence that created it", null),
					V("CancelKind", "string", "Cancelled: Cancelled, Skipped or Promoted", null),
					V("ActorUserId", "string", "The member who caused it (empty for the scheduled worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("checklist_review", typeof(ChecklistReviewWorkflowEvent), "ForUserId",
				"Requested, Overdue, Acknowledged, Returned or Approved",
				Map((WorkflowTriggerEventType.ChecklistReviewRequested, "Requested"), (WorkflowTriggerEventType.ChecklistReviewOverdue, "Overdue"),
					(WorkflowTriggerEventType.ChecklistReviewAcknowledged, "Acknowledged"), (WorkflowTriggerEventType.ChecklistReturned, "Returned"),
					(WorkflowTriggerEventType.ChecklistApproved, "Approved")),
				new[]
				{
					V("ReviewId", "string", "Review ID", "5a4e3f2b-1a4b-4e8c-9d7a-904f3eb1d26c"),
					V("CompletionId", "string", "The checklist run (completion) ID", "7a904f3e-b1d2-4c5a-8e3f-2b1a4b8e1c2d"),
					V("DefinitionId", "string", "The checklist ID", "1a4b8e1c-2d7a-4904-af3e-b1d26c5a4e3f"),
					V("VersionId", "string", "The checklist version ID", null),
					V("OccurrenceId", "string", "The scheduled occurrence ID (empty for an on-demand run)", null),
					V("ReviewState", "string", "Pending, Acknowledged, Returned or Approved", "Pending"),
					V("ReviewPolicy", "string", "FailedOnly or All", "FailedOnly"),
					V("ForUserId", "string", "The member it concerns: the reviewer when requested or overdue, the submitter otherwise", Member),
					V("ReviewerUserId", "string", "The member who reviewed (empty while pending)", null),
					V("SubmitterUserId", "string", "The member who submitted the run", Member),
					V("ReviewDueOn", "datetime", "When the review is due (UTC)", SampleDay.AddHours(4)),
					V("FailedItemCount", "int", "Failed items on the run", 1),
					V("CorrectsCompletionId", "string", "A correction run: the returned run it corrects", null),
					V("SignatureLevel", "int", "Approved: signature level (0 none, 1 attest, 2 step-up)", 0),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("shift_log_event", typeof(ShiftLogWorkflowEvent), "SignedByUserId",
				"Opened, HandoverSigned or HandoverAcknowledged",
				Map((WorkflowTriggerEventType.ShiftLogOpened, "Opened"), (WorkflowTriggerEventType.ShiftLogHandoverSigned, "HandoverSigned"),
					(WorkflowTriggerEventType.ShiftLogHandoverAcknowledged, "HandoverAcknowledged")),
				new[]
				{
					V("RecordId", "string", "The log's record ID", "2b1a4b8e-1c2d-47a9-84f3-eb1d26c5a4e3"),
					V("AnchorId", "string", "The log schedule (anchor) ID", "6c5a4e3f-2b1a-4b8e-9c2d-7a904f3eb1d2"),
					V("AnchorKind", "string", "ShiftGroup, DailyGroup or Crew", "ShiftGroup"),
					V("ShiftId", "int", "Shift ID (0 for a daily group log)", 12),
					V("ShiftDayId", "int", "Shift day ID (0 for a daily group log)", 340),
					V("GroupId", "int", "Group ID", 4),
					V("WindowStart", "datetime", "The log's window start (UTC)", SampleDay),
					V("WindowEnd", "datetime", "The log's window end (UTC)", SampleDay.AddHours(12)),
					V("EntryCount", "int", "Log entries so far", 3),
					V("OpenTasksCarried", "int", "Open tasks carried over at handover", 1),
					V("SignedByUserId", "string", "The member who signed the handover off (empty when opened)", Member),
					V("AcknowledgedByUserId", "string", "The member who acknowledged the handover", null),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("workforce_pro_admin", typeof(WorkforceProAdminWorkflowEvent), "UserId",
				"GraceStarted, AddonLapsed, AddonReactivated or SeatsChanged",
				Map((WorkflowTriggerEventType.WorkforceProGraceStarted, "GraceStarted"), (WorkflowTriggerEventType.WorkforceProAddonLapsed, "AddonLapsed"),
					(WorkflowTriggerEventType.WorkforceProAddonReactivated, "AddonReactivated"), (WorkflowTriggerEventType.WorkforceProSeatsChanged, "SeatsChanged")),
				new[]
				{
					V("LapseReason", "string", "Lapsed: RenewalCancelled, PaymentFailed, Refunded or Unknown", "PaymentFailed"),
					V("LapsedSince", "datetime", "When the lapse began (UTC)", SampleDay.AddDays(-2)),
					V("PaidThrough", "datetime", "The add-on's paid-through date (UTC)", SampleDay.AddDays(-9)),
					V("GraceEndsOn", "datetime", "Grace started: when the dunning grace ends (UTC)", null),
					V("Packs", "int", "Seat packs in force", 2),
					V("PreviousPacks", "int", "The packs before (0 when not read)", 0),
					V("SeatsAdded", "int", "Seats changed: member seats switched on (a count, never who)", 3),
					V("SeatsRemoved", "int", "Seats changed: member seats switched off (a count, never who)", 0),
					V("EnabledSeats", "int", "Seats changed: member seats in use afterwards (0 when not read)", 18),
					V("UserId", "string", "The admin who changed the seats (empty otherwise)", null),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			new ContentWorkflowFamily("people_count_event", typeof(PeopleCountWorkflowEvent), null,
				"NearlyFull, Full or BackToNormal",
				Map((WorkflowTriggerEventType.PeopleCountNearlyFull, "NearlyFull"), (WorkflowTriggerEventType.PeopleCountFull, "Full"),
					(WorkflowTriggerEventType.PeopleCountBackToNormal, "BackToNormal")),
				new[]
				{
					V("AreaId", "int", "Area ID", 7),
					V("AreaName", "string", "The area's name", "Hall A"),
					V("AreaCode", "string", "The area's code (what counting systems send)", "hall-a"),
					V("StationGroupId", "int", "The area's station or venue group ID (0 when none)", 4),
					V("StationName", "string", "The station or venue's name", "Convention Center"),
					V("Occupancy", "int", "People in the area at the count", 1710),
					V("Capacity", "int", "The area's capacity", 1800),
					V("WarningPercent", "int", "Percent of capacity at which the area is nearly full", 85),
					V("PercentOfCapacity", "decimal", "Occupancy as a percent of capacity", 95.0m),
					V("CountedOn", "datetime", "When the count was taken (UTC)", SampleDay),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Shifts SM4 time off: never the type, reason or note (shifts plan §12.2, D14).
			new ContentWorkflowFamily("time_off_event", typeof(TimeOffWorkflowEvent), "UserId",
				"Requested, Decided or Cancelled",
				Map((WorkflowTriggerEventType.TimeOffRequested, "Requested"), (WorkflowTriggerEventType.TimeOffDecided, "Decided"),
					(WorkflowTriggerEventType.TimeOffCancelled, "Cancelled")),
				new[]
				{
					V("TimeOffRequestId", "int", "Time-off request ID", 41),
					V("UserId", "string", "The member the time off is for", Member),
					V("ActorUserId", "string", "Who acted (the member, an approver; empty for automation)", Officer),
					V("State", "string", "The request's state after the change (Pending, Approved, Denied, Cancelled, Withdrawn)", "Approved"),
					V("StartsOnUtc", "datetime", "When the time off starts (UTC)", SampleDay),
					V("EndsOnUtc", "datetime", "When the time off ends (UTC, exclusive)", SampleDay.AddDays(3)),
					V("IsPartial", "bool", "Hours within one day rather than whole days", false),
					V("Hours", "decimal", "Rostered hours the time off takes", 72.0m),
					V("ShiftDays", "int", "Rostered shift days the time off covers", 3),
					V("GroupId", "int", "The member's group ID (0 when none)", 4),
					V("OutsideChain", "bool", "Decided outside the approver chain by an Approve Time Off holder", false),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Workforce Pro SM7 time and pay (F10): never notes, reasons, rates or amounts (shifts plan §12.2).
			new ContentWorkflowFamily("timecard_event", typeof(TimecardWorkflowEvent), "UserId",
				"Submitted, Approved, Returned, Locked, Reopened, ComplianceFlagged, PayrollExported or AccrualPosted",
				Map((WorkflowTriggerEventType.TimecardSubmitted, "Submitted"), (WorkflowTriggerEventType.TimecardApproved, "Approved"),
					(WorkflowTriggerEventType.TimecardReturned, "Returned"), (WorkflowTriggerEventType.TimecardLocked, "Locked"),
					(WorkflowTriggerEventType.TimecardReopened, "Reopened"), (WorkflowTriggerEventType.TimecardComplianceFlagged, "ComplianceFlagged"),
					(WorkflowTriggerEventType.PayrollExported, "PayrollExported"), (WorkflowTriggerEventType.AccrualPosted, "AccrualPosted")),
				new[]
				{
					V("TimecardId", "string", "Timecard ID (empty for a payroll export)", "8f0c1d2e-3a4b-4c5d-9e6f-7a8b9c0d1e2f"),
					V("UserId", "string", "The member the timecard belongs to (empty for a payroll export)", Member),
					V("ActorUserId", "string", "Who acted (the member, a supervisor; empty for automation)", Officer),
					V("State", "string", "The card's state after the change (Open, Submitted, Approved, Locked, Exported)", "Approved"),
					V("PayCalendarId", "string", "Pay calendar ID", "2b3c4d5e-6f70-4a81-92a3-b4c5d6e7f809"),
					V("PeriodStart", "datetime", "The pay period's first day", SampleDay),
					V("PeriodEnd", "datetime", "The pay period's last day", SampleDay.AddDays(13)),
					V("TotalHours", "decimal", "Paid hours on the card", 96.0m),
					V("RegularHours", "decimal", "Regular hours", 80.0m),
					V("OvertimeHours", "decimal", "Overtime hours", 16.0m),
					V("LeaveHours", "decimal", "Leave hours", 0.0m),
					V("FindingCount", "int", "Pay and compliance findings on the card", 1),
					V("BlockingCount", "int", "Findings that block approval until overridden", 0),
					V("GroupId", "int", "The member's group ID (0 when none)", 4),
					V("ExportBatchId", "string", "Payroll export batch ID (payroll export only)", ""),
					V("TimecardCount", "int", "Cards in the export batch (payroll export only)", 0),
					V("AccrualBankId", "string", "Leave bank the entries were posted to (accrual posted only)", ""),
					V("PostedEntries", "int", "Leave-bank entries posted (accrual posted only)", 0),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Shifts SM4 trade ledger (F7): ids, hours and dates; never the trade note (shifts plan §12.2, D38).
			new ContentWorkflowFamily("trade_ledger_event", typeof(ShiftTradeLedgerWorkflowEvent), "OwedByUserId",
				"Overdue",
				Map((WorkflowTriggerEventType.TradeLedgerOverdue, "Overdue")),
				new[]
				{
					V("ShiftSignupTradeId", "int", "Trade ID (0 for an adjustment)", 512),
					V("LedgerEntryId", "int", "Trade ledger entry ID of the hours owed", 77),
					V("OwedByUserId", "string", "The member who owes the hours", Member),
					V("OwedToUserId", "string", "The member the hours are owed to", Officer),
					V("HoursOwed", "decimal", "Hours still owed", 24.0m),
					V("DaysOverdue", "int", "Days past the due date", 3),
					V("WorkDate", "datetime", "The date the shift was worked (department local)", SampleDay),
					V("DueOn", "datetime", "The date the hours were due back by (department local)", SampleDay.AddDays(30)),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Shifts SM3 rotations (F2): ids, counts and dates (shifts plan §12.2).
			new ContentWorkflowFamily("rotation_event", typeof(RotationWorkflowEvent), "ActorUserId",
				"DaysGenerated or PatternChanged",
				Map((WorkflowTriggerEventType.RotationDaysGenerated, "DaysGenerated"), (WorkflowTriggerEventType.RotationPatternChanged, "PatternChanged")),
				new[]
				{
					V("PatternId", "int", "Rotation pattern ID", 3),
					V("PatternVersion", "int", "Pattern version", 2),
					V("ShiftId", "int", "Shift ID of the crew that gained days (0 for a pattern change)", 12),
					V("Crew", "string", "Crew label (A, B, C...)", "A"),
					V("DaysGenerated", "int", "Shift days added", 14),
					V("GeneratedThrough", "datetime", "Last date generated (department local)", SampleDay.AddDays(400)),
					V("EffectiveFrom", "datetime", "First date the change applies to (department local)", SampleDay),
					V("ActorUserId", "string", "Who made the change (empty for the daily worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Shifts SM4 coverage look-ahead (F3): ids, counts and times (shifts plan §12.2).
			new ContentWorkflowFamily("coverage_event", typeof(ShiftCoverageWorkflowEvent), null,
				"Understaffed or Restored",
				Map((WorkflowTriggerEventType.ShiftUnderstaffed, "Understaffed"), (WorkflowTriggerEventType.ShiftCoverageRestored, "Restored")),
				new[]
				{
					V("AlertId", "int", "Coverage alert ID", 41),
					V("ShiftId", "int", "Shift ID", 12),
					V("ShiftDayId", "int", "Shift day ID", 9031),
					V("Kind", "int", "What is short: 0 a group's required role, 1 a position, 2 a minimum complement", 1),
					V("GroupId", "int", "Group (station) ID, when the need is a group's", 4),
					V("PositionId", "int", "Shift position ID, when the need is a position", 7),
					V("RoleId", "int", "Personnel role ID needed, when there is one", 3),
					V("StartsOn", "datetime", "When the shift day starts (UTC)", SampleDay.AddDays(2)),
					V("EndsOn", "datetime", "When the shift day ends (UTC)", SampleDay.AddDays(3)),
					V("Required", "int", "Members required", 2),
					V("Filled", "int", "Members on the roster for it", 1),
					V("Shortfall", "int", "Members still needed", 1),
					V("HoursAhead", "int", "Hours until the day starts", 48),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Shifts SM4 availability (F5): member, kind and window (shifts plan §12.2).
			new ContentWorkflowFamily("availability_event", typeof(AvailabilityWorkflowEvent), "MemberUserId",
				"Changed",
				Map((WorkflowTriggerEventType.AvailabilityChanged, "Changed")),
				new[]
				{
					V("AvailabilityId", "int", "Availability window ID", 88),
					V("MemberUserId", "string", "The member", Member),
					V("Kind", "int", "0 Available, 1 Unavailable, 2 Preferred, 3 Stand-by", 3),
					V("StartsOn", "datetime", "Start (UTC) of a one-off window, or the first date a weekly one applies", SampleDay),
					V("EndsOn", "datetime", "End (UTC) of a one-off window, or the last date a weekly one applies", SampleDay.AddHours(12)),
					V("IsRecurring", "bool", "Whether the window repeats weekly", false),
					V("ResponseMinutes", "int", "Stand-by response time in minutes", 15),
					V("Action", "string", "Added, Changed or Removed", "Added"),
					V("ChangedBy", "string", "Member, Supervisor, Integration or Converted", "Member"),
					V("ActorUserId", "string", "Who made the change", Member),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Shifts SM4 labor rules (F6): ids, kind, severity and subject; never the override reason (shifts plan §12.2).
			new ContentWorkflowFamily("labor_rule_event", typeof(LaborRuleWorkflowEvent), "MemberUserId",
				"Overridden or SetActivated",
				Map((WorkflowTriggerEventType.LaborRuleOverridden, "Overridden"), (WorkflowTriggerEventType.LaborRuleSetActivated, "SetActivated")),
				new[]
				{
					V("RuleSetId", "int", "Labor rule set ID", 5),
					V("RuleSetVersion", "int", "Rule set version", 2),
					V("PackKey", "string", "Rule pack (NWCG-WorkRest, EU-WTD, UK-WTR, CA-Federal, CA-ON-ESA, Fatigue-Basics, Custom)", "NWCG-WorkRest"),
					V("RuleKind", "string", "The rule kind overridden (empty for an activation)", "MaxContinuousHours"),
					V("Severity", "string", "Block or RequireReason (empty for an activation)", "Block"),
					V("AppliesAt", "string", "Where it happened: SignUp, Assign, Trade, Offer", "Assign"),
					V("SubjectKind", "string", "What was being done (ShiftDay, Trade, Offer)", "ShiftDay"),
					V("SubjectId", "string", "Its ID", "9031"),
					V("MemberUserId", "string", "The member the rule protects (empty for an activation)", Member),
					V("ImpactedMembers", "int", "Activation: members with a finding in the next 28 days", 0),
					V("ActorUserId", "string", "Who did it", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Shifts SM5 open shifts and recall (F8): ids, cause, mode, wave and counts; never a reason or an answer's text (shifts plan §12.2).
			new ContentWorkflowFamily("vacancy_event", typeof(VacancyWorkflowEvent), "FilledByUserId",
				"VacancyCreated, OfferAccepted, VacancyFilled, VacancyUnfilled, RecallStarted or RecallClosed",
				Map((WorkflowTriggerEventType.VacancyCreated, "VacancyCreated"), (WorkflowTriggerEventType.VacancyOfferAccepted, "OfferAccepted"),
					(WorkflowTriggerEventType.VacancyFilled, "VacancyFilled"), (WorkflowTriggerEventType.VacancyUnfilled, "VacancyUnfilled"),
					(WorkflowTriggerEventType.RecallStarted, "RecallStarted"), (WorkflowTriggerEventType.RecallClosed, "RecallClosed")),
				new[]
				{
					V("VacancyId", "int", "Vacancy ID (empty for a recall)", 412),
					V("CampaignId", "int", "Callback campaign ID, when one is running", 88),
					V("RecallId", "int", "Recall ID (recalls only)", 0),
					V("ShiftId", "int", "Shift ID", 12),
					V("ShiftDayId", "int", "Shift day ID", 9031),
					V("PositionId", "int", "Shift position ID", 7),
					V("RoleId", "int", "Personnel role ID the seat needs", 3),
					V("GroupId", "int", "Group (station) ID", 21),
					V("StartsOn", "datetime", "Seat start (UTC)", SampleDay),
					V("EndsOn", "datetime", "Seat end (UTC)", SampleDay),
					V("VacancyCause", "string", "Absence, Understaffed, Deployment, Upstaff or Event (time off and sick calls both read Absence)", "Absence"),
					V("Mode", "string", "FirstValidAccept or Ranked; for recalls Emergency or DeploymentPoll", "FirstValidAccept"),
					V("Wave", "int", "Waves sent so far", 1),
					V("OffersSent", "int", "Offers sent so far", 10),
					V("FilledByUserId", "string", "The member who accepted or was placed", Member),
					V("FilledVia", "string", "Offer, Manual or ForcedHire", "Offer"),
					V("ComingCount", "int", "Recall: members coming", 0),
					V("CantCount", "int", "Recall: members who can't", 0),
					V("ActorUserId", "string", "Who did it (empty for the worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Shifts SM0-SM1 shift events (F1): ids, names, counts, kinds and instants; never trade note or reason text (shifts plan §12.2, D38).
			new ContentWorkflowFamily("shift_event", typeof(ShiftWorkflowEvent), "MemberUserId",
				"ShiftDeleted, ShiftDaysChanged, ShiftRosterChanged, ShiftSignupAdded, ShiftSignupRemoved or ShiftDayStarting",
				Map((WorkflowTriggerEventType.ShiftDeleted, "ShiftDeleted"), (WorkflowTriggerEventType.ShiftDaysChanged, "ShiftDaysChanged"),
					(WorkflowTriggerEventType.ShiftRosterChanged, "ShiftRosterChanged"), (WorkflowTriggerEventType.ShiftSignupAdded, "ShiftSignupAdded"),
					(WorkflowTriggerEventType.ShiftSignupRemoved, "ShiftSignupRemoved"), (WorkflowTriggerEventType.ShiftDayStarting, "ShiftDayStarting")),
				new[]
				{
					V("ShiftId", "int", "Shift ID", 12),
					V("ShiftDayId", "int", "Shift day ID (empty for ShiftDeleted and ShiftDaysChanged)", 9031),
					V("ShiftName", "string", "Shift name", "A Shift"),
					V("ShiftCode", "string", "Shift code", "A"),
					V("AssignmentType", "string", "Assigned or Signup", "Assigned"),
					V("GroupId", "int", "Group (station) ID, when the change is for one group", 21),
					V("StartsOn", "datetime", "Shift day start (UTC)", SampleDay),
					V("EndsOn", "datetime", "Shift day end (UTC)", SampleDay),
					V("MemberUserId", "string", "The member added or removed", Member),
					V("Source", "string", "Standing, Signup, SupervisorAssigned, Trade, Static or Dispatcher", "SupervisorAssigned"),
					V("RemovalKind", "string", "Removed: Withdrawn, RemovedBySupervisor or Denied", ""),
					V("DaysAdded", "int", "ShiftDaysChanged: days added", 0),
					V("DaysRemoved", "int", "ShiftDaysChanged: days removed", 0),
					V("FirstDay", "datetime", "ShiftDaysChanged: first day changed", SampleDay),
					V("LastDay", "datetime", "ShiftDaysChanged: last day changed", SampleDay),
					V("MembersAdded", "int", "ShiftRosterChanged: members added", 1),
					V("MembersRemoved", "int", "ShiftRosterChanged: members removed", 0),
					V("LeadMinutes", "int", "ShiftDayStarting: minutes before the start", 60),
					V("ActorUserId", "string", "Who did it (empty for the worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Workforce Pro SM8 bids and seniority (F11): ids, kinds, codes, counts and instants; never a name or a note (shifts plan §12.2).
			new ContentWorkflowFamily("bid_event", typeof(ShiftBidWorkflowEvent), "MemberUserId",
				"RoundOpened, TurnStarted, Picked or RoundClosed",
				Map((WorkflowTriggerEventType.BidRoundOpened, "RoundOpened"), (WorkflowTriggerEventType.BidTurnStarted, "TurnStarted"),
					(WorkflowTriggerEventType.BidPicked, "Picked"), (WorkflowTriggerEventType.BidRoundClosed, "RoundClosed")),
				new[]
				{
					V("BidRoundId", "string", "Bid round ID", "5d6e7f80-9a1b-4c2d-8e3f-4a5b6c7d8e9f"),
					V("RoundKind", "string", "What the round bids for: Vacation, ShiftAssignment, ReliefDay or Position", "Vacation"),
					V("MemberUserId", "string", "The bidder (turn started, picked; empty when a round opens or closes)", Member),
					V("TurnDueOn", "datetime", "Turn started: when the member's turn runs out (UTC)", SampleDay.AddHours(24)),
					V("PickKind", "string", "Picked: Pick, Pass, Skip or Void (a manager voided an earlier pick)", "Pick"),
					V("PickReason", "string", "Picked: the reason code of a pass, skip or void (MemberFinished, PicksUsed, TimedOut, SkippedByManager, NotAMember, VoidedByManager, MovedToEnd, FinishedByManager, RoundClosed, RoundCancelled; None for a pick)", "None"),
					V("StartDate", "datetime", "Picked: the vacation pick's first day (department local; vacation rounds only)", SampleDay.Date.AddDays(45)),
					V("EndDate", "datetime", "Picked: the vacation pick's last day (department local; vacation rounds only)", SampleDay.Date.AddDays(51)),
					V("PicksMade", "int", "Turn started, picked: picks the member has made in the round", 1),
					V("PicksRemaining", "int", "Turn started, picked: picks the member has left", 2),
					V("Bidders", "int", "Round opened, round closed: bidders in the round", 24),
					V("Finished", "int", "Round closed: bidders who finished (done or skipped)", 0),
					V("Status", "string", "Round closed: Closed or Cancelled", ""),
					V("ActorUserId", "string", "Who acted (the member, a manager on their behalf; empty for the round timers)", Member),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				}),

			// Workforce Pro SM6 hiring assistant (F9): ids, the list version and ordering, counts and instants; never a reason, hours or a note
			// (shifts plan §12.2).
			new ContentWorkflowFamily("callback_event", typeof(CallbackWorkflowEvent), "MemberUserId",
				"CallbackListChanged, CallbackListReset or ForcedHireAssigned",
				Map((WorkflowTriggerEventType.CallbackListChanged, "CallbackListChanged"), (WorkflowTriggerEventType.CallbackListReset, "CallbackListReset"),
					(WorkflowTriggerEventType.ForcedHireAssigned, "ForcedHireAssigned")),
				new[]
				{
					V("CallbackListId", "int", "Ranking list ID", 4),
					V("ListVersion", "int", "The list's version after the change", 3),
					V("Ordering", "string", "Rotating, HoursBased, Seniority or Static", "HoursBased"),
					V("VacancyId", "int", "ForcedHireAssigned: the vacancy filled", 412),
					V("MemberUserId", "string", "ForcedHireAssigned: the member placed", Member),
					V("MembersReset", "int", "CallbackListReset: members on the list", 0),
					V("ActorUserId", "string", "Who did it (empty for the worker)", Officer),
					V("OccurredOn", "datetime", "When it happened (UTC)", SampleDay)
				})
		};

		private static readonly Dictionary<WorkflowTriggerEventType, ContentWorkflowFamily> ByTrigger =
			Families.SelectMany(f => f.Changes.Keys.Select(t => (t, f))).ToDictionary(p => p.t, p => p.f);

		/// <summary>Every round-7C trigger.</summary>
		public static IReadOnlyCollection<WorkflowTriggerEventType> Triggers => ByTrigger.Keys;

		public static bool IsContent(int trigger) => ByTrigger.ContainsKey((WorkflowTriggerEventType)trigger);

		/// <summary>The family a trigger belongs to, or null.</summary>
		public static ContentWorkflowFamily For(WorkflowTriggerEventType trigger) => ByTrigger.TryGetValue(trigger, out var family) ? family : null;

		/// <summary>The variable catalog entries of a round-7C trigger (empty for any other).</summary>
		public static IEnumerable<TemplateVariableDescriptor> Catalog(WorkflowTriggerEventType trigger)
		{
			var family = For(trigger);
			if (family == null)
				yield break;

			yield return new TemplateVariableDescriptor(family.Prefix + ".change", family.ChangeDescription, "string", false);
			foreach (var variable in family.Variables)
				yield return new TemplateVariableDescriptor(family.Prefix + "." + variable.Variable, variable.Description, variable.DataType, false);
		}

		/// <summary>"ProtocolVersionId" to "protocol_version_id".</summary>
		public static string ToSnakeCase(string name)
		{
			if (string.IsNullOrEmpty(name))
				return name;

			var builder = new StringBuilder(name.Length + 8);
			for (var i = 0; i < name.Length; i++)
			{
				var c = name[i];
				if (char.IsUpper(c) && i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])))
					builder.Append('_');
				builder.Append(char.ToLowerInvariant(c));
			}

			return builder.ToString();
		}
	}
}
