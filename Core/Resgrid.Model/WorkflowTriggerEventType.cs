namespace Resgrid.Model
{
	public enum WorkflowTriggerEventType
	{
		ChecklistCompleted = 67,
		ChecklistFailed = 68,
		ChecklistMissed = 69,
		ChecklistScheduleChanged = 164,
		ChecklistOccurrenceSkipped = 165,
		CallAdded = 0,
		CallUpdated = 1,
		CallClosed = 2,
		UnitStatusChanged = 3,
		PersonnelStaffingChanged = 4,
		PersonnelStatusChanged = 5,
		UserCreated = 6,
		UserAssignedToGroup = 7,
		DocumentAdded = 8,
		NoteAdded = 9,
		UnitAdded = 10,
		LogAdded = 11,
		CalendarEventAdded = 12,
		CalendarEventUpdated = 13,
		ShiftCreated = 14,
		ShiftUpdated = 15,
		ResourceOrderAdded = 16,
		ShiftTradeRequested = 17,
		ShiftTradeFilled = 18,
		MessageSent = 19,
		TrainingAdded = 20,
		TrainingUpdated = 21,
		InventoryAdjusted = 22,
		CertificationExpiring = 23,
		FormSubmitted = 24,
		PersonnelRoleChanged = 25,
		GroupAdded = 26,
		GroupUpdated = 27,

		// Incident Command (§3.12)
		CommandEstablished = 28,
		ResourceAssigned = 29,
		ResourceReleased = 30,
		ObjectiveCompleted = 31,
		CriticalParDetected = 32,
		CommandTransferred = 33,
		IncidentRoleAssigned = 34,
		AdHocResourceCreated = 35,
		IncidentChannelOpened = 36,
		IncidentClosed = 37,
		PublicIncidentNoteAdded = 38,
		InternalIncidentNoteAdded = 39,
		PublicIncidentDocumentAdded = 40,
		InternalIncidentDocumentAdded = 41,
		IncidentNoteRemoved = 42,
		IncidentDocumentRemoved = 43,
		IncidentActionPlanUpdated = 44,
		IncidentCommandPostUpdated = 45,
		IncidentPublicSharingEnabled = 46,
		IncidentPublicSharingDisabled = 47,

		// Run card dispatch system
		RunCardActivated = 48,
		CallAlarmEscalated = 49,
		DispatchShortfallDetected = 50,
		StationCoverageGapDetected = 51,

		// Workforce & Business Operations plan Phase B: customer invoice lifecycle (registry 52-57; plan decision 22).
		InvoiceCreated = 52,
		InvoiceSent = 53,
		InvoicePaymentRecorded = 54,
		InvoicePaid = 55,
		InvoiceOverdue = 56,
		InvoiceVoided = 57,
		// Phase B2 online payments (registry 94-95, taken from the buffer on 2026-09-18).
		InvoicePaymentRefunded = 94,
		InvoicePaymentDisputed = 95,

		// Workforce & Business Operations plan Phase C: bids, contracts, deployments, time reports (registry 74-86; plan C8).
		// 81-86 are published by the deployment core (C-M1); 74-80 are registered here and published by the contractor milestone.
		BidCreated = 74,
		BidSent = 75,
		BidAccepted = 76,
		BidDeclined = 77,
		BidExpired = 78,
		ContractStatusChanged = 79,
		ContractExpiring = 80,
		DeploymentCreated = 81,
		DeploymentStatusChanged = 82,
		DeploymentRosterChanged = 83,
		DeploymentExpenseAdded = 84,
		TimeReportSubmitted = 85,
		TimeReportApproved = 86,

		// Workforce & Business Operations plan Phase D: certifications & role qualification (registry 87-93; plan D7).
		// CertificationExpiring = 23 (above) is activated by the same worker.
		CertificationAdded = 87,
		CertificationRenewed = 88,
		CertificationExpired = 89,
		CertificationRoleRemoved = 90,
		CertificationStatusChanged = 91,
		UnitCertificationExpiring = 92,
		UnitCertificationExpired = 93,

		// -- Records (RMS) block 100-115 -- Identifier Allocation Registry section 3.2. Values 52-99 are
		// reserved by other pending plans and must not be taken here. Workflow definitions persist the
		// integer, so these are append-only and never renumbered. 103 (RecordApproved) and 113-114 are
		// RMS-1B, 108-111 RMS-2, 112 RMS-3; they are appended when their package lands.
		// Emitted after commit through the DomainEventOutbox, never on a draft autosave.

		/// <summary>A new non-legacy Record is first persisted (once, not per autosave).</summary>
		RecordCreated = 100,

		/// <summary>An author explicitly sent a Record to review.</summary>
		RecordSubmittedForReview = 101,

		/// <summary>A reviewer returned a Record with a reason code.</summary>
		RecordReturnedForCorrection = 102,

		/// <summary>An approver completed the Approval/Acknowledgement preset's approve step, before finalization.</summary>
		RecordApproved = 103,

		/// <summary>A Record revision was finalized/attested. One-step Records emit Created then Finalized.</summary>
		RecordFinalized = 104,

		/// <summary>An amendment revision was finalized, referencing the prior revision.</summary>
		RecordAmended = 105,

		/// <summary>An authorized void completed with a reason code.</summary>
		RecordVoided = 106,

		/// <summary>A non-finalized Record was abandoned; carries the reserved-number disposition.</summary>
		RecordCancelled = 107,

		// RMS-2 reporting-destination triggers (plan section 5.6). Emitted by the submission worker (41), never
		// from the Records transaction; payloads carry sanitized submission.* data and never the destination payload.

		/// <summary>A finalized revision was queued for NERIS or another configured reporting destination.</summary>
		RecordSubmissionQueued = 108,

		/// <summary>The destination accepted the immutable revision.</summary>
		RecordSubmissionAccepted = 109,

		/// <summary>The destination rejected it with normalized, non-sensitive error codes.</summary>
		RecordSubmissionRejected = 110,

		/// <summary>Delivery exhausted its retries or requires operator attention.</summary>
		RecordSubmissionFailed = 111,

		// RMS-3 obligation trigger (plan section 4.7). Emitted by the due-state evaluation worker (42) on the
		// transition into overdue only, from a persisted RmsRecordDueState row, so a missed or repeated worker run
		// can neither double-emit nor silently skip.

		/// <summary>A Record passed the due time of a review, correction or resubmission obligation.</summary>
		RecordOverdue = 112,

		// RMS-1B definition lifecycle (plan section 4.1). One trigger per lifecycle outcome, never a trigger per
		// department definition; the definition key/version travels in the definition.* block.

		/// <summary>A department Record definition version was published and new Records may start on it.</summary>
		RecordDefinitionPublished = 113,

		/// <summary>A department Record definition was retired; historical Records stay usable, new ones cannot start.</summary>
		RecordDefinitionRetired = 114,

		/// <summary>An attachment was added to a Record draft or amendment; carries safe metadata only, never bytes or names.</summary>
		RecordAttachmentAdded = 115,

		// -- Records (RMS) block 2, 152-163 -- Identifier Allocation Registry section 3.2 (allocated 2026-09-05). The
		// first block ran out with 113/114 reserved for RMS-1B definitions; 116-151 belong to Incident Back Office
		// and AI Dispatch. These cover the RMS-3 capabilities (disclosures, legal holds, evidence, retention) and the
		// department-authored export schedule so every RMS capability has a subscribable outcome.

		/// <summary>A public-records request was logged and its statutory clock started.</summary>
		RecordDisclosureRequested = 152,

		/// <summary>An immutable disclosure packet was produced for a request.</summary>
		RecordDisclosureProduced = 153,

		/// <summary>A produced packet was released to the requester.</summary>
		RecordDisclosureReleased = 154,

		/// <summary>A disclosure request was closed with a disposition.</summary>
		RecordDisclosureClosed = 155,

		/// <summary>A legal hold was placed on a record, a definition or a period.</summary>
		RecordLegalHoldPlaced = 156,

		/// <summary>A legal hold was released.</summary>
		RecordLegalHoldReleased = 157,

		/// <summary>An immutable evidence artifact was captured against a record.</summary>
		RecordEvidenceCaptured = 158,

		/// <summary>The retention sweep purged a record's content, leaving a tombstone.</summary>
		RecordPurged = 159,

		/// <summary>A department export template's schedule came due and its file was rendered for delivery.</summary>
		RecordExportScheduled = 160,

		/// <summary>A prevention inspection was completed (RMS-5); carries the inspection identity, result and violation counts, never the notes.</summary>
		RecordInspectionCompleted = 161,

		/// <summary>A code violation passed its correction due date without being corrected (RMS-5); raised once per violation by the daily sweep.</summary>
		RecordViolationOverdue = 162,

		/// <summary>An issued permit is inside its expiry notice window (RMS-5); raised once per permit by the daily sweep.</summary>
RecordPermitExpiring = 163,
		WorkOrderCreated = 70,
		WorkOrderStatusChanged = 71,
		WorkOrderAssigned = 72,
		WorkOrderOverdue = 73,
		WorkOrderSafetyHoldApplied = 167,
		WorkOrderSafetyHoldReleased = 168,
		WorkOrderRecurrenceChanged = 169,
		WorkOrderThresholdReached = 170,
		WorkOrderDeferred = 171,
		WorkOrderPartChanged = 172,
		WorkOrderApprovalChanged = 173,
		WorkOrderSlaBreached = 174,
		WorkOrderVendorChargeChanged = 175,
		WorkOrderPolicyChanged = 176,

		// Inventory modernization: persisted registry allocations; InventoryAdjusted retains value 22.
		InventoryTransferCompleted = 58,
		InventoryIssued = 59,
		InventoryReturned = 60,
		InventoryLowStock = 61,
		InventoryExpiring = 62,
		InventoryCountCompleted = 63,
		InventoryReturnOverdue = 166,
		InventoryAssetStatusChanged = 64,
		InventoryPurchaseOrderReceived = 65,
		ControlledSubstanceRecorded = 66,

		// Workforce & Business Operations lifecycle completion (registry 180-187, 2026-09-19): the Phase D and Phase C
		// mutations the original blocks left without a trigger. 180-184 ride the in-process certification events;
		// 185-187 ride the Deployments outbox producer.
		UnitCertificationAdded = 180,
		UnitCertificationStatusChanged = 181,
		UnitCertificationRemoved = 182,
		CertificationRemoved = 183,
		CertificationCreditAdded = 184,
		TimeReportCreated = 185,
		TimeReportVoided = 186,
		DeploymentAttachmentAdded = 187,

		// Inventory held by a removed, disabled or hidden member (registry 188, 2026-09-22): raised with the DepartedHolder alert.
		InventoryDepartedHolder = 188,
		AdminAssistFindingOpened = 189,
		AdminAssistFindingResolved = 190,
		AdminAssistFindingReopened = 191,

		// Incident Back Office (registry section 4C; large-incident-logistics-finance-plan.md §13.7). Emitted through the
		// DomainEventOutbox (producer "IncidentBackOffice"); payload variables in IncidentBackOfficeWorkflowPayload. No
		// Restricted PII or ADP-catalogued field ever enters a payload. 149-151 are AI Dispatch's.
		IncidentPeriodStarted = 116,
		IncidentPlanApproved = 117,
		IncidentPositionAssigned = 118,
		IncidentParticipantCheckedIn = 119,
		IncidentSnapshotStale = 120,
		IncidentRequestStatusChanged = 121,
		IncidentResourceArrivalDue = 122,
		IncidentResourceStatusChanged = 123,
		IncidentDemobBlocked = 124,
		IncidentDemobCompleted = 125,
		IncidentFacilityCapacityThreshold = 126,
		IncidentLodgingShortfall = 127,
		IncidentLodgingAssignmentChanged = 128,
		IncidentMealCutoffApproaching = 129,
		IncidentWaterBelowThreshold = 130,
		IncidentServiceRequestStatusChanged = 131,
		IncidentVendorEngagementChanged = 132,
		IncidentVendorCapacityConflict = 133,
		IncidentVendorComplianceExpiring = 134,
		IncidentTransportMovementChanged = 135,
		IncidentBudgetThreshold = 136,
		IncidentAgreementCeilingRisk = 137,
		IncidentUnapprovedSpendDetected = 138,
		IncidentCommitmentRecorded = 139,
		IncidentInvoiceException = 140,
		IncidentPaymentPackageStatusChanged = 141,
		IncidentTimeMissing = 142,
		IncidentTimeApproved = 143,
		IncidentShiftTicketMissing = 144,
		IncidentCostThreshold = 145,
		IncidentClaimStatusChanged = 146,
		IncidentWorkRestViolation = 147,
		IncidentCloseoutMilestone = 148,
		IncidentResourceTimeoutApproaching = 192,
		IncidentActivationChanged = 193,
		CoordinationLaneStale = 194,
		IncidentLifelineStatusChanged = 195,
		IncidentCoordinationItemDue = 196,
		IncidentSituationalFeatureChanged = 197,
		IncidentTeamReadinessChanged = 198,
		IncidentEnrollmentBacklog = 199,
		IncidentReceivingDiscrepancy = 200,
		IncidentAccountabilityException = 201,
		IncidentHoldExpiring = 202,
		IncidentProcurementStatusChanged = 203,
		IncidentBudgetAuthorityChanged = 204,
		IncidentCostShareApportioned = 205,
		IncidentIntakeBacklog = 206,
		IncidentRecoveryDeadlineApproaching = 207,

		// Recurring calls (registry 2026-11-17, 208-217): schedule lifecycle, occurrences and dispatcher alerts. Raised in process
		// by RecurringCallsService (web, API and the scheduled-calls worker 12); payloads in Events/RecurringCallEvents.cs.
		RecurringCallScheduleCreated = 208,
		RecurringCallScheduleUpdated = 209,
		RecurringCallSchedulePaused = 210,
		RecurringCallScheduleResumed = 211,
		RecurringCallScheduleDeleted = 212,
		RecurringCallOccurrenceCreated = 213,
		RecurringCallOccurrenceSkipped = 214,
		RecurringCallOccurrenceDispatched = 215,
		RecurringCallAlertRaised = 216,
		RecurringCallAlertResolved = 217,

		// e-Signature S2 (round 3, 220-223): external-signer requests. Raised in process by SignatureRequestService (web, API and
		// worker 90); payload Events/SignatureRequestEvent.cs carries no signer name, e-mail or phone.
		SignatureRequested = 220,
		SignatureCompleted = 221,
		SignatureDeclined = 222,
		SignatureExpired = 223,

		// Training T3 (round 4 B, 224-229): LMS assignments, completions, failed assessments, overdue and at-risk requirements and
		// training-backed enforcement. Raised in process by the LMS requirement engine (web, API and worker 93) and the LMS learner
		// runtime; payload Events/TrainingWorkflowEvent.cs carries ids, names of the training and dates, never a member's contact data.
		TrainingAssigned = 224,
		TrainingCompleted = 225,
		TrainingFailed = 226,
		TrainingOverdue = 227,
		RequirementAtRisk = 228,
		RequirementEnforced = 229,

		// e-Signature S4 (round 5 E, 236-239): approval chains. Raised in process by ApprovalChainService (web, API and worker 97); payload
		// Events/ApprovalWorkflowEvent.cs carries ids, the subject's title, amount and step, never a member's or outside party's contact data.
		ApprovalRequested = 236,
		ApprovalGranted = 237,
		ApprovalRejected = 238,
		ApprovalEscalated = 239,

		// Protocols, Training/LMS, signing and knowledge (round 7C, 218-219, 230-235, 248-269): every state change of that build a
		// department automates on. Raised in process after the change is stored (web, API and workers 83, 84, 86, 88, 90, 96, 99); one
		// event family per area in Events/ContentWorkflowEvents.cs, variables and samples from Events/ContentWorkflowTriggers.cs. The
		// payloads carry ids, content names, dates and statuses only: never contact details, protected (ADP) values, wellness or health
		// data, answer keys or free-text comments. Wellness (WL0/WL1) and restricted Records content raise no workflow event at all.
		DocumentSealed = 218,
		DocumentSealingFailed = 219,
		ProtocolVersionPublished = 230,
		ProtocolRetired = 231,
		ProtocolVersionExpired = 232,
		ProtocolReviewDue = 233,
		ProtocolReviewOverdue = 234,
		ProtocolBulletinIssued = 235,
		ProtocolBulletinWithdrawn = 248,
		ProtocolTranslationApproved = 249,
		ProtocolPublicLinkChanged = 250,
		ProtocolAcknowledgmentAssigned = 251,
		ProtocolAcknowledgmentCompleted = 252,
		ProtocolAcknowledgmentOverdue = 253,
		CallDeterminantChanged = 254,
		DispatchCaseReviewSent = 255,
		DispatchCaseReviewAcknowledged = 256,
		ExchangeListingReviewed = 257,
		KnowledgeGapRecorded = 258,
		CourseVersionPublished = 259,
		CourseCompleted = 260,
		AssessmentGraded = 261,
		SkillEvaluationCompleted = 262,
		TaskBookClosed = 263,
		RequirementEnforcementUndone = 264,
		TrainingRequestSubmitted = 265,
		TrainingRequestDecided = 266,
		LmsAddonLapsed = 267,
		LmsAddonReactivated = 268,
		LmsDataExportReady = 269,

		// Round 7C follow-up (270-274, from the 270-279 block): a member's turn to sign, a direct course assignment, an attempt waiting
		// for a grader, a retired course and LMS seat or pack changes (counts only). Same families and rules as 218-269.
		SignatureStepAssigned = 270,
		CourseAssigned = 271,
		AssessmentAwaitingGrading = 272,
		CourseRetired = 273,
		LmsSeatsChanged = 274,

		// Certifications backed by training (round 9A, 275-278 of 275-279): a certification issued or renewed by its requirement set, an LMS
		// course or path completion, or a cycle's hours; taken back by a void of the completion behind it; and its requirements due soon.
		// Family "certification_event" in Events/ContentWorkflowTriggers.cs; ids, the type's name and code, dates and counts only.
		CertificationIssuedByTraining = 275,
		CertificationRenewedByTraining = 276,
		CertificationRevokedByVoid = 277,
		CertificationRequirementsDue = 278,
		// Training classes, recorded completions and external learners (round 7B, 240-247). Raised in process by the class service (web, API
		// and worker 95), the recorded-completion services and the external-learner service; payloads Events/TrainingClassWorkflowEvents.cs
		// carry ids, the class or course title, dates and counts, never a member's or learner's name, e-mail address or phone number.
		ClassSessionScheduled = 240,
		ClassSessionCancelled = 241,
		ClassSessionSignedOff = 242,
		ClassWaitlistPromoted = 243,
		TrainingCompletionRecorded = 244,
		ExternalLearnerRegistered = 245,
		ExternalLearnerEnrolled = 246,
		ExternalLearnerCompletedCourse = 247,
		// Training hours submissions (round 9B, 280-285): a member's submission received (waiting for review, or accepted as self-reported),
		// approved, denied, more information asked for, resubmitted; and a completion an instructor recorded voided. Raised in process by
		// ITrainingSubmissionService and the recorded-completion service; payload Events/ContentWorkflowEvents.cs TrainingSubmissionWorkflowEvent
		// carries ids, the title, category, hours, states and counts only, never a note, file name, member name or contact detail.
		TrainingSubmissionReceived = 280,
		TrainingSubmissionApproved = 281,
		TrainingSubmissionDenied = 282,
		TrainingSubmissionInfoRequested = 283,
		TrainingSubmissionResubmitted = 284,
		TrainingCompletionRecordingVoided = 285,
		// Round 10 A3 (286-295): protocol and course sets over Department Links (an update arrived in the subscriber's inbox or went into
		// force, a department subscribed, a proposal reached the publisher or was answered), LMS sponsorship started or ended, and a mutual-aid
		// agreement's partner countersignature requested, given or declined. Raised in process by IContentSetService, ILmsSponsorshipService
		// and IMutualAidCountersignService; payloads Events/ContentWorkflowEvents.cs carry ids, names of sets and items, labels and states
		// only, never a change summary, proposal text, member name or contact detail.
		ContentSetUpdateArrived = 286,
		ContentSetUpdateApplied = 287,
		ContentSetSubscribed = 288,
		ContentSetProposalReceived = 289,
		ContentSetProposalAnswered = 290,
		LmsSponsorshipStarted = 291,
		LmsSponsorshipEnded = 292,
		MutualAidCountersignRequested = 293,
		MutualAidAgreementCountersigned = 294,
		MutualAidCountersignDeclined = 295,

		// Round 10 A3 follow-up (296-297): a Records deployment fill's acceptance by the linked partner department (e-Sign §20), raised in both
		// departments: the L2 request went to the partner, and the partner decided (State Signed, Declined or Lapsed).
		RecordDeploymentPartnerSignRequested = 296,
		RecordDeploymentPartnerSignDecided = 297,

		// Industrial ERT G12i (RF-4), 2026-11-28: a manager resolved an older checklist failure in Work Orders → Failure review, either
		// by creating a work order (no hold) or by dismissing it. Producer "WorkOrders"; payload in WorkOrderWorkflowPayload.
		WorkOrderFailureReviewResolved = 298,

		// Industrial ERT G3 FW1/FW2 (Readiness Pro, flag Readiness.FireWatch), 2026-11-28: a fire-protection impairment went out of service
		// (planned start or emergency), its out-of-service time reached the threshold in a rolling 24 hours, or it was restored; a fire watch
		// started, a round was missed (once per miss, when the grace ends) or the watch was closed. Producer "FireProtection" (a readiness
		// producer); payload FireProtectionWorkflowPayload: ids, states, counts, minutes, the tag number and UTC times only.
		FireImpairmentOpened = 299,
		FireImpairmentThresholdExceeded = 300,
		FireImpairmentRestored = 301,
		FireWatchStarted = 302,
		FireWatchRoundMissed = 303,
		FireWatchClosed = 304,

		// Industrial ERT G6 RDY4-WE (Readiness Pro), 2026-11-28: a confirmed asset service requirement entered its lead window (once per due
		// date, worker 102) or a service event recorded a fail or missing result. Producer "AssetLifecycle" (a readiness producer); payload
		// AssetLifecycleWorkflowPayload: ids, the requirement code, the result and UTC dates only.
		AssetServiceDue = 305,
		AssetServiceFailed = 306,

		// Workforce Pro SM10 Tasks (shifts-scheduling-modernization-plan.md §11.4, §12.2 family F12 "task_event"): a task was assigned
		// (created for or reassigned to an audience), became overdue (once per task, the sweep), was completed, verified or cancelled.
		// Raised in process after the change is stored; only while the department's Workforce Pro is licensed. Payload
		// Events/WorkforceProWorkflowEvents.cs DepartmentTaskWorkflowEvent: ids, the category's name, states, dates and counts; never the
		// task's title, description, notes or comments.
		TaskAssigned = 307,
		TaskOverdue = 308,
		TaskCompleted = 309,
		TaskVerified = 310,
		TaskCancelled = 311,

		// Workforce Pro add-on administration (§12.2 family F15 "workforce_pro_admin"): a failed renewal entered the dunning grace, the
		// add-on lapsed (read-only) or came back, or member seats were switched on or off (counts only, never who). Raised once per transition.
		WorkforceProGraceStarted = 312,
		WorkforceProAddonLapsed = 313,
		WorkforceProAddonReactivated = 314,
		WorkforceProSeatsChanged = 315,

		// Workforce Pro SM11 Supervisor review (§12.2 family F13 "checklist_review"): a submitted checklist run needs review, its review
		// became overdue (once), or a reviewer acknowledged, returned or approved it. Synchronous rail (not the Checklists outbox, whose
		// whitelist forbids personnel ids). Payload ChecklistReviewWorkflowEvent: ids, states, counts and UTC times; never a comment.
		ChecklistReviewRequested = 316,
		ChecklistReviewOverdue = 317,
		ChecklistReviewAcknowledged = 318,
		ChecklistReturned = 319,
		ChecklistApproved = 320,

		// Workforce Pro SM12 Shift log and handover (§12.2 family F14 "shift_log_event"): a crew's shift log was opened (auto-created for its
		// window or opened by hand), its handover was signed off by the outgoing crew, or acknowledged by the incoming crew. Finalize uses the
		// Records lifecycle triggers (100-107). Payload ShiftLogWorkflowEvent: ids, kinds, counts and UTC times; never entry text.
		ShiftLogOpened = 321,
		ShiftLogHandoverSigned = 322,
		ShiftLogHandoverAcknowledged = 323,

		// People Counts (generic people-count ingest; lifeguard use case G2b): an area's occupancy count reached its nearly-full threshold,
		// its capacity, or fell back below nearly full. Payload PeopleCountWorkflowEvent: area and station ids and names, counts and UTC times.
		PeopleCountNearlyFull = 324,
		PeopleCountFull = 325,
		PeopleCountBackToNormal = 326,

		// Shifts SM4 time off (free tier, shifts plan §12.2): ids, instants, states and counts only; never the type, reason or note.
		TimeOffRequested = 327,
		TimeOffDecided = 328,
		TimeOffCancelled = 329,

		// Workforce Pro SM7 time and pay (§12.2 family F10 "timecard_event"): a member signed their timecard, a supervisor approved or
		// returned it, a pay period's card was locked or reopened, a submitted card carried a blocking compliance finding, or a payroll
		// export batch was written. Payload TimecardWorkflowEvent: ids, states, dates, hours and counts; never notes, rates or amounts.
		TimecardSubmitted = 330,
		TimecardApproved = 331,
		TimecardReturned = 332,
		TimecardLocked = 333,
		TimecardReopened = 334,
		TimecardComplianceFlagged = 335,
		PayrollExported = 336,

		// Shifts SM4 trade ledger (free tier, §12.2 family F7 "trade_ledger_event"): hours owed for a trade passed the department's
		// repayment window. Payload ShiftTradeLedgerWorkflowEvent: ids, hours and dates; never the trade note (D38).
		TradeLedgerOverdue = 337,

		// Shifts SM3 rotations (free tier, §12.2 family F2 "rotation_event"): a rotation added shift days, or a pattern changed. Payload
		// RotationWorkflowEvent: ids, counts and dates.
		RotationDaysGenerated = 338,
		RotationPatternChanged = 339,

		// Shifts SM4 coverage look-ahead (free tier, §12.2 family F3 "coverage_event"): an upcoming shift day is short of a required role,
		// position or minimum complement, or a shortfall reported earlier is filled. Payload ShiftCoverageWorkflowEvent: ids, counts, times.
		ShiftUnderstaffed = 340,
		ShiftCoverageRestored = 341,

		// Shifts SM4 availability (free tier, §12.2 family F5 "availability_event"): a member's availability or stand-by window was added,
		// changed or removed. Payload AvailabilityWorkflowEvent: member, kind, window, response minutes, who changed it.
		AvailabilityChanged = 342,

		// Shifts SM4 labor rules (free tier, §12.2 family F6 "labor_rule_event"): someone went ahead with a Block or RequireReason finding, or a
		// rule set was activated. Payload LaborRuleWorkflowEvent: ids, kind, severity, subject; never the override reason.
		LaborRuleOverridden = 343,
		LaborRuleSetActivated = 344,

		// Shifts SM5 open shifts and recall (free tier, §12.2 family F8 "vacancy_event"): a vacancy opened, a member accepted an offer, a
		// vacancy filled or went unfilled, or an emergency recall or deployment poll started or closed. Payload VacancyWorkflowEvent: ids,
		// cause, mode, wave and counts; never a reason or an answer's text.
		VacancyCreated = 345,
		VacancyOfferAccepted = 346,
		VacancyFilled = 347,
		VacancyUnfilled = 348,
		RecallStarted = 349,
		RecallClosed = 350,

		// Shifts SM0-SM1 shift events (free tier, §12.2 family F1 "shift_event"): a shift was deleted, days were added or removed, a shift
		// day's roster changed, a member was added to or removed from a day, or a day is about to start (the department's reminder lead).
		// Payload ShiftWorkflowEvent: ids, names, counts, kinds and instants; never trade note or reason text (D38).
		ShiftDeleted = 351,
		ShiftDaysChanged = 352,
		ShiftRosterChanged = 353,
		ShiftSignupAdded = 354,
		ShiftSignupRemoved = 355,
		ShiftDayStarting = 356,
		// Workforce Pro SM7 time and pay (§12.2 family F10 "timecard_event", continued): leave-bank entries were posted for a member (a card's
		// leave, comp time and accruals when its period locked, or the sweep's grants and year-end expiry). Payload TimecardWorkflowEvent with
		// AccrualBankId and PostedEntries: ids and a count; never the hours or the balance.
		AccrualPosted = 357,

		// Workforce Pro SM8 bids and seniority (§12.2 family F11 "bid_event"): a bid round opened, a member's turn started, a pick was made
		// (or voided, or a turn passed or skipped), or a round closed. Payload ShiftBidWorkflowEvent: ids, kind, counts and instants; never
		// a name or a note.
		BidRoundOpened = 358,
		BidTurnStarted = 359,
		BidPicked = 360,
		BidRoundClosed = 361,

		// Workforce Pro SM6 hiring assistant (§12.2 family F9 "callback_event"): a ranking list was created or changed, a list was reset, or a
		// forced hire filled a vacancy. Payload CallbackWorkflowEvent: ids, the list version and ordering, counts and instants; never a reason,
		// hours or a note. Raised only while the add-on is in force.
		CallbackListChanged = 362,
		CallbackListReset = 363,
		ForcedHireAssigned = 364
	}

	public static class WorkflowTriggerEventTypes
	{
		/// <summary>The Records (RMS) trigger block, 100-115, assigned by the Identifier Allocation Registry section 3.2.</summary>
		public const int RecordsBlockFirst = 100;
		public const int RecordsBlockLast = 115;

		/// <summary>The second Records block, 152-163 (registry section 3.2, allocated 2026-09-05); 161-163 were taken by RMS-5 on 2026-09-07.</summary>
		public const int RecordsBlock2First = 152;
		public const int RecordsBlock2Last = 163;

		public static bool IsRecordsTrigger(WorkflowTriggerEventType type)
		{
			var value = (int)type;
			return value >= RecordsBlockFirst && value <= RecordsBlockLast || value >= RecordsBlock2First && value <= RecordsBlock2Last;
		}
	}
}
