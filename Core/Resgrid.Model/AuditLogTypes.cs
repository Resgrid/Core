namespace Resgrid.Model
{
	public enum AuditLogTypes
	{
		DepartmentSettingsChanged,
		UserAdded,
		UserRemoved,
		GroupAdded,
		GroupRemoved,
		GroupChanged,
		UnitAdded,
		UnitRemoved,
		UnitChanged,
		ProfileUpdated,
		PermissionsChanged,
		SubscriptionUpdated,
		SubscriptionCreated,
		SubscriptionCancelled,
		SubscriptionBillingInfoUpdated,
		// New
		CallReactivated,
		UserAccountDeleted,
		AddonSubscriptionModified,
		DeleteDepartmentRequested,
		DeleteDepartmentRequestedCancelled,
		DeleteStaticShift,
		UpdateStaticShift,
		// New 7-13-2024
		CustomStatusAdded,
		CustomStatusRemoved,
		CustomStatusUpdated,
		CustomStatusDetailUpdated,
		CallTypeAdded,
		CallTypeEdited,
		CallTypeRemoved,
		CallPriorityAdded,
		CallPriorityEdited,
		CallPriorityRemoved,
		UnitTypeAdded,
		UnitTypeEdited,
		UnitTypeRemoved,
		CertificationTypeAdded,
		CertificationTypeEdited,
		CertificationTypeRemoved,
		DocumentCategoryAdded,
		DocumentCategoryEdited,
		DocumentCategoryRemoved,
		DocumentAdded,
		DocumentEdited,
		DocumentRemoved,
		NoteCategoryAdded,
		NoteCategoryEdited,
		NoteCategoryRemoved,
		NoteAdded,
		NoteEdited,
		NoteRemoved,
		ContactAdded,
		ContactEdited,
		ContactRemoved,
		ContactCategoryAdded,
		ContactCategoryEdited,
		ContactCategoryRemoved,
		ContactNoteTypeAdded,
		ContactNoteTypeEdited,
		ContactNoteTypeRemoved,
		// Workflow operations
		WorkflowAdded,
		WorkflowEdited,
		WorkflowDeleted,
		WorkflowStepAdded,
		WorkflowStepEdited,
		WorkflowStepDeleted,
		WorkflowCredentialAdded,
		WorkflowCredentialEdited,
		WorkflowCredentialDeleted,
		// Contact verification
		ContactVerificationCodeSent,
		ContactVerificationConfirmed,
		ContactVerificationFailed,
		// Two-factor authentication
		TwoFactorEnabled,
		TwoFactorDisabled,
		TwoFactorLoginVerified,
		TwoFactorRecoveryCodeUsed,
		TwoFactorStepUpVerified,
		// SSO / SAML / OIDC
		SsoConfigCreated,
		SsoConfigUpdated,
		SsoConfigDeleted,
		SsoLoginSucceeded,
		SsoLoginFailed,
		SsoUserProvisioned,
		// SCIM 2.0
		ScimUserCreated,
		ScimUserUpdated,
		ScimUserDeactivated,
		ScimUserDeleted,
		ScimAuthFailed,
		ScimUserReactivated,
		ScimGroupListed,
		ScimUserListed,
		ScimUserRetrieved,
		// SCIM bearer token lifecycle
		ScimBearerTokenProvisioned,
		ScimBearerTokenRotated,
		// User Defined Fields
		UdfDefinitionCreated,
		UdfDefinitionUpdated,
		UdfDefinitionDeleted,
		UdfFieldAdded,
		UdfFieldUpdated,
		UdfFieldRemoved,
		UdfFieldValueSaved,
		// Route Planning
		RouteCreated,
		RouteUpdated,
		RouteDeleted,
		RouteStarted,
		RouteCompleted,
		RouteCancelled,
		RoutePaused,
		RouteResumed,
		RouteStopCheckedIn,
		RouteStopCheckedOut,
		RouteStopSkipped,
		RouteDeviationDetected,
		RouteDeviationAcknowledged,
		// Check-In Timers
		CheckInTimerConfigCreated,
		CheckInTimerConfigUpdated,
		CheckInTimerConfigDeleted,
		CheckInTimerOverrideCreated,
		CheckInTimerOverrideUpdated,
		CheckInTimerOverrideDeleted,
		CheckInPerformed,
		CheckInTimerEnabledOnCall,
		CheckInTimerDisabledOnCall,
		// Calendar Check-In Attendance
		CalendarCheckInPerformed,
		CalendarCheckOutPerformed,
		CalendarCheckInUpdated,
		CalendarCheckInDeleted,
		CalendarAdminCheckInPerformed,
		// Log operations
		LogCreated,
		LogDeleted,
		// Communication Test operations
		CommunicationTestCreated,
		CommunicationTestUpdated,
		CommunicationTestDeleted,
		CommunicationTestRunStarted,
		// Weather Alerts
		WeatherAlertSourceCreated,
		WeatherAlertSourceUpdated,
		WeatherAlertSourceDeleted,
		WeatherAlertSourceEnabled,
		WeatherAlertSourceDisabled,
		WeatherAlertZoneCreated,
		WeatherAlertZoneUpdated,
		WeatherAlertZoneDeleted,
		WeatherAlertZoneEnabled,
		WeatherAlertZoneDisabled,
		WeatherAlertSettingsChanged,
		// Feature Toggles
		FeatureFlagChanged,
		FeatureFlagOverrideChanged,
		// Unit hardware tracking
		UnitTrackingDeviceCreated,
		UnitTrackingDeviceUpdated,
		UnitTrackingDeviceDisabled,
		UnitTrackingDeviceDeleted,
		UnitTrackingCredentialCreated,
		UnitTrackingCredentialRotated,
		UnitTrackingCredentialRevoked,
		// Department deletion lifecycle
		DeleteDepartmentRequestExecuted,
		// Chat moderation
		ChatMessageDeletedByModerator,
		ChatUserMuted,
		ChatUserUnmuted,
		ChatUserBanned,
		ChatUserUnbanned,
		ChatChannelLocked,
		ChatChannelUnlocked,
		ChatChannelArchived,
		ChatFlagResolved,
		ChatSettingsChanged,
		ChatExportRequested,
		ChatExportDownloaded,
		// General moderation
		ModerationReportSubmitted,
		ModerationRequestReopened,
		ModerationRequestCompleted,
		ModerationEvidenceDownloaded,
		PasswordResetByAdministrator,
		UserAuthenticationSessionsRevoked,
		// Advanced Data Protection: a department releasing (or restoring) the step-up prompt for a
		// client app. Weakening a protection control is exactly the kind of change that has to be
		// answerable later, so it is audited with the before and after mask.
		DataProtectionStepUpExemptionsChanged,
		// Contact pre-plans and site attachments (Contacts plan Phase A, A7)
		ContactPreplanAdded,
		ContactPreplanUpdated,
		ContactPreplanRemoved,
		ContactAttachmentAdded,
		ContactAttachmentRemoved,
		ChecklistDefinitionAdded,
		ChecklistDefinitionUpdated,
		ChecklistDefinitionPublished,
		ChecklistDefinitionRetired,
		ChecklistDefinitionRemoved,
		ChecklistCompletionStarted,
		ChecklistProgressSaved,
		ChecklistCompletionSubmitted,
		ChecklistWitnessAttested,
		ChecklistFileAdded,
		ChecklistFileRemoved,
		ChecklistScheduleAdded,
		ChecklistScheduleUpdated,
		ChecklistOccurrenceMissed,
		ChecklistOccurrenceSkipped,
ChecklistReminderSettingsUpdated,
		WorkOrderChanged,
		InventoryChanged,

		// Workforce & Business Operations plan Phase B (customer invoicing). Append-only.
		BillingProfileChanged,
		RateCardChanged,
		InvoiceCreated,
		InvoiceUpdated,
		InvoiceSent,
		InvoiceVoided,
		InvoicePaymentRecorded,
		DepartmentBillingIdentityChanged,

		// Phase B2 online payments.
		PaymentConnectionConnected,
		PaymentConnectionDisconnected,
		PaymentConnectionRevoked,
		PaymentConnectionActionRequired,
		InvoicePaymentRequestCreated,
		InvoicePaymentRefunded,
		InvoicePaymentDisputed,
		PaymentWebhookRejected,
		InvoicePaymentRequestFailed,
		InvoicePaymentRequestExpired,

		// Workforce & Business Operations plan Phase D (certifications & role qualification). Append-only.
		CertificationAdded,
		CertificationUpdated,
		CertificationRemoved,
		CertificationStatusChanged,
		CertificationVerified,
		CertificationCreditAdded,
		CertificationCreditRemoved,
		RoleCertificationRequirementChanged,
		DepartmentCertificationSettingsChanged,
		RoleMemberAdded,
		RoleMemberRemoved,
		RoleMemberRemovedByCertification,
		UnitCertificationAdded,
		UnitCertificationUpdated,
		UnitCertificationRemoved,
		UnitCertificationStatusChanged,

		// Workforce & Business Operations plan Phase C (deployment core). Append-only; the contractor-billing and
		// Cal OES MARS milestones append their own entries after these.
		DeploymentCreated,
		DeploymentUpdated,
		DeploymentStatusChanged,
		DeploymentRosterChanged,
		DeploymentEquipmentChanged,
		DeploymentAttachmentAdded,
		DeploymentAttachmentRemoved,
		TimeReportCreated,
		TimeReportUpdated,
		TimeReportSubmitted,
		TimeReportApproved,
		TimeReportVoided,
		DeploymentExpenseAdded,
		DeploymentExpenseUpdated,
		DeploymentExpenseRemoved,

		// Workforce & Business Operations plan Phase C-M2 (contractor path). Append-only.
		RateScheduleCreated,
		RateScheduleUpdated,
		RateScheduleDeleted,
		RateScheduleEntryChanged,
		RatePremiumChanged,
		ServiceContractCreated,
		ServiceContractUpdated,
		ServiceContractStatusChanged,
		ServiceContractDeleted,
		ComplianceDocumentAdded,
		ComplianceDocumentUpdated,
		ComplianceDocumentRemoved,
		BidCreated,
		BidUpdated,
		BidSent,
		BidAccepted,
		BidDeclined,
		BidWithdrawn,
		BidExpired,
		BidConverted,
		BidDeleted,
		TimeReportBilled,
		DeploymentInvoiceGenerated,

		// Workforce & Business Operations plan Phase C-M3 (Cal OES MARS cost recovery). Append-only.
		CalOesMarsAgencyProfileChanged,
		CalOesMarsResourceProfileChanged,
		CalOesMarsRateProfileChanged,
		CalOesMarsRateDraftBuilt,
		CalOesMarsRateReviewed,
		CalOesMarsAgreementChanged,
		CalOesMarsAgreementObserved,
		CalOesMarsWorkItemPrepared,
		CalOesMarsWorkItemValidated,
		CalOesMarsReimbursementCalculated,
		CalOesMarsWorkItemOpenedForHandoff,
		CalOesMarsExternalStatusObserved,
		CalOesMarsInvoiceApproved,
		CalOesMarsInvoiceRejected,
		CalOesMarsPaymentReconciled,
		CalOesMarsWorkItemDeleted,

		// Workforce & Business Operations plan Phase E (protected workforce pay data, field costing, California pay data reporting). Append-only.
		WorkforceEmployerProfileChanged,
		WorkforceEstablishmentChanged,
		WorkforceEmploymentChanged,
		WorkforceCompensationChanged,
		WorkforceAnnualPayFactImported,
		PayDataDemographicChanged,
		PayDataReportCreated,
		PayDataReportValidated,
		PayDataReportFrozen,
		PayDataReportExported,
		PayDataReportMarkedCertified,
		PayDataReportCorrected,
		ResourceCostProfileChanged,
		ResourceUsageChanged,
		FieldCostRunCreated,
		FieldCostRunFrozen,

		// Member removal lifecycle (2026-09-22): a removed membership brought back; it returns without its old admin standing. Append-only.
		UserReactivated,
		DepartmentConfigurationChanged,
		AdminAssistReviewChanged,
		AdminAssistDiagnosticAccess,
		/// <summary>AI dispatch department settings saved (enhanced-ai-addon-plan.md §4). Append-only.</summary>
		AiDispatchSettingsUpdated,
		AdminAssistPlanAccess,
		/// <summary>The department security policy changed, including which second factors it accepts (passkey plan section 10.1). Append-only.</summary>
		DepartmentSecurityPolicyChanged,
		/// <summary>A department API key was issued (pending-calls integration work, 2026-10-06). Append-only.</summary>
		DepartmentApiKeyCreated,
		/// <summary>A department API key was revoked. Append-only.</summary>
		DepartmentApiKeyRevoked,
		// Department Import (wizard plan section 18.3 I9). Append-only.
		/// <summary>An import run's preview was approved (approval digest frozen).</summary>
		DepartmentImportApproved,
		/// <summary>An import commit run finished; one summary entry per run, never per row.</summary>
		DepartmentImportCommitted,
		/// <summary>An import commit run was rolled back.</summary>
		DepartmentImportRolledBack,
		/// <summary>An import activation item was completed (activation sign-off, enablement or administrator flags).</summary>
		DepartmentImportActivated,
		/// <summary>Invitations for imported people were scheduled or sent.</summary>
		DepartmentImportInvitationsSent,
		/// <summary>Resgrid support access to an import workspace was granted or raised.</summary>
		DepartmentImportSupportAccessGranted,
		/// <summary>Resgrid support access to an import workspace was revoked or expired.</summary>
		DepartmentImportSupportAccessRevoked,
		/// <summary>Resgrid staff viewed sampled values of an import workspace under a grant.</summary>
		DepartmentImportStaffValuesViewed,
		/// <summary>A raw import artifact or a report containing values was downloaded.</summary>
		DepartmentImportArtifactDownloaded,
		/// <summary>Import artifacts were purged early on request.</summary>
		DepartmentImportArtifactsPurged,

		// Incident Back Office (large-incident-logistics-finance-plan.md §10 R10, §15.4): ledger mutations through AuditLog with the
		// acting incident position in the audit body; record access stays RmsAccessAudit.
		/// <summary>An Incident Back Office activation was opened (plan §9.0).</summary>
		IncidentActivationOpened,
		/// <summary>An activation header, link or complex membership changed.</summary>
		IncidentActivationUpdated,
		/// <summary>An activation moved through its lifecycle (demobilizing, closed, sealed, reopened).</summary>
		IncidentActivationStatusChanged,
		/// <summary>An Incident Back Office ledger or catalog row was created (table, id and acting position in the audit body).</summary>
		IncidentRecordCreated,
		/// <summary>An Incident Back Office ledger or catalog row was changed.</summary>
		IncidentRecordUpdated,
		/// <summary>An Incident Back Office row was soft-deleted.</summary>
		IncidentRecordDeleted,
		/// <summary>A fixed-lifecycle transition (request, fill, demob, engagement, requisition, time, claim) was recorded.</summary>
		IncidentStatusTransition,
		/// <summary>A standing team roster was activated into an incident in one action.</summary>
		IncidentTeamActivated,
		/// <summary>A financial obligation was committed, an invoice accepted or funding authorized.</summary>
		IncidentFinancialCommitment,
		/// <summary>A participant or vendor self-service link was issued.</summary>
		IncidentSelfServiceLinkIssued,
		/// <summary>A self-service link was revoked.</summary>
		IncidentSelfServiceLinkRevoked,
		/// <summary>A self-service page was opened or acted on through its link.</summary>
		IncidentSelfServiceAccessed,
		/// <summary>A coordination board or lane was shared with a partner agency.</summary>
		CoordinationBoardShared,
		/// <summary>A coordination board share grant was revoked.</summary>
		CoordinationBoardShareRevoked,
		/// <summary>A partner agency read a shared coordination board.</summary>
		CoordinationBoardShareAccessed,
		/// <summary>A read of protected Incident Back Office data was refused (plan §15.4: denied attempts are audited).</summary>
		IncidentProtectedAccessDenied,
		/// <summary>An Incident Back Office department policy (settings 85-97, 120) changed.</summary>
		IncidentBackOfficeSettingsChanged,
		// Recurring calls (2026-11-17)
		RecurringCallCreated,
		RecurringCallUpdated,
		RecurringCallPaused,
		RecurringCallResumed,
		RecurringCallDeleted,
		RecurringCallOccurrenceSkipped,
		RecurringCallOccurrenceRestored,
		/// <summary>A dispatcher created (and possibly sent) an occurrence's call by hand.</summary>
		RecurringCallOccurrenceCreated,
		RecurringCallAlertAcknowledged,
		RecurringCallAlertDismissed,
		// Protocols P0 (2026-11-24): authoring and the call record
		ProtocolCreated,
		ProtocolUpdated,
		ProtocolDisabled,
		ProtocolEnabled,
		ProtocolDeleted,
		/// <summary>A protocol was taken off a call, with a reason; the row stays on the call.</summary>
		CallProtocolRemoved,
		// Training T0 (2026-11-24): archive instead of delete (T-D21), copy, assignee removal, extensions, exemptions and leave
		TrainingArchived,
		TrainingRestored,
		TrainingDeleted,
		TrainingCopied,
		TrainingAssigneeRemoved,
		TrainingAssignmentExtended,
		TrainingAssignmentExempted,
		MemberLeavePeriodChanged,
		// S0 signatures and Protocols P1 library and lifecycle (2026-11-24)
		SignatureRecorded,
		SignatureVoided,
		ProtocolVersionSubmitted,
		ProtocolVersionWithdrawn,
		ProtocolVersionApproved,
		ProtocolVersionRejected,
		ProtocolVersionPublished,
		ProtocolVersionScheduled,
		ProtocolRetired,
		ProtocolReviewRecorded,
		ProtocolsImported,
		ProtocolCategoryChanged,
		ProtocolLibrarySettingsChanged,
		// Training T1 (2026-11-24): the transcript (learning records), categories, credit mappings, backfill and history import
		LearningRecordVerified,
		LearningRecordRejected,
		LearningRecordVoided,
		LearningRecordsCategorized,
		LearningRecordDuplicateResolved,
		ExternalTrainingSubmitted,
		TrainingCategoryChanged,
		CategoryCreditMappingChanged,
		TrainingHistoryApplied,
		TrainingHistoryBackfillRequested,
		TrainingHistoryImported,
		TrainingRecordSettingsChanged,
		// LMS general availability (2026-11-24): per-member seats and the pack quantity
		LmsSeatsChanged,
		LmsPacksChanged,
		// Member wellness WL0 (2026-11-24): the exposure and critical-incident log. Audit data carries ids, categories and
		// statuses only, never a protected value.
		ResponderExposureRecorded,
		ResponderExposureUpdated,
		ResponderExposureConfirmed,
		ResponderExposureDismissed,
		ResponderExposureVoided,
		ResponderExposuresExported,
		CallExposureFlagChanged,
		ResponderScreeningFlagChanged,
		ResponderFollowUpChanged,
		WellnessSettingsChanged,
		KnowledgeSettingsChanged,
		KnowledgeIndexRebuildRequested,
		KnowledgeGapStatusChanged,
		// e-Signature S1/S2 (round 3)
		SignatureRequestCreated,
		SignatureRequestResent,
		SignatureRequestVoided,
		SignatureRequestCompleted,
		SignatureRequestDeclined,
		SignatureRequestExpired,
		ExternalSignatureCaptured,
		DocumentSealed,
		DocumentSealingFailed,
		ESignAccountChanged,
		// Protocols P1 wave-2 remainder and P2 (round 3 A, 2026-11-24): document-backed versions, the move from Documents,
		// read-and-sign, acknowledgment settings and priority bulletins
		ProtocolDocumentUploaded,
		ProtocolDocumentMoved,
		ProtocolAcknowledged,
		ProtocolAcknowledgmentSettingsChanged,
		ProtocolBulletinIssued,
		ProtocolBulletinCountersigned,
		ProtocolBulletinWithdrawn,
		// Training T2 LMS courses and assessments, and the Academy course set (A1)
		LmsCourseCreated,
		LmsCourseChanged,
		LmsCourseVersionSubmitted,
		LmsCourseVersionWithdrawn,
		LmsCourseVersionApproved,
		LmsCourseVersionRejected,
		LmsCourseVersionPublished,
		LmsCourseRetired,
		LmsCourseAssigned,
		LmsEnrollmentWithdrawn,
		LmsQuestionBankChanged,
		LmsAttemptGraded,
		LmsMediaUploaded,
		LmsCrewViewingStarted,
		AcademyPathAssigned,
		// Protocols P3 (round 4 A, 2026-11-25): structured content conversion, content translations and the PDF book
		ProtocolContentConverted,
		ProtocolTranslationSaved,
		ProtocolTranslationApproved,
		ProtocolTranslationWithdrawn,
		ProtocolBookExported,
		// Member wellness WL1 (2026-11-25): BBP / infectious-disease exposure cases, injuries and return to duty, NFPA 1582 clearances and
		// the OSHA 300/301 export. Audit data carries ids, stages, statuses and dates, never a protected value.
		ExposureIncidentReported,
		ExposureIncidentStageChanged,
		ExposureIncidentUpdated,
		ExposureIncidentFollowUpChanged,
		MemberInjuryReported,
		MemberInjuryUpdated,
		MemberDutyStatusChanged,
		MemberReturnedToDuty,
		MemberInjuryVoided,
		MedicalClearanceRecorded,
		MedicalClearanceVoided,
		OshaLogExported,
		// e-Signature S3 (round 4 D, 2026-11-25): multi-signer ordered requests, member steps, the checklist witness signature
		SignatureStepSigned,
		SignatureStepDeclined,
		ChecklistWitnessSigned,
		// Training T3 part 2 (round 4C): annual training plan, competency frameworks, training requests, saved and scheduled reports,
		// certification cycle rules and automatic renewals, program settings
		LmsTrainingPlanChanged,
		LmsCompetencyFrameworkChanged,
		LmsCompetencyFrameworkImported,
		LmsTrainingRequestSubmitted,
		LmsTrainingRequestDecided,
		LmsTrainingRequestCompleted,
		LmsReportDefinitionChanged,
		LmsCertificationCycleRuleChanged,
		LmsCertificationCycleAutoRenewed,
		LmsProgramSettingsChanged,
		// Training T3 (round 4 B): learning requirements, the compliance matrix's exemptions and extensions, training-backed
		// enforcement (each action, its undo and a blast-radius refusal, R-L11), learning paths and onboarding
		LearningRequirementCreated,
		LearningRequirementChanged,
		LearningRequirementDeleted,
		LearningRequirementMemberChanged,
		LearningRequirementSettingsChanged,
		LearningRequirementEnforced,
		LearningRequirementEnforcementUndone,
		LearningRequirementEnforcementRefused,
		LmsPathChanged,
		LmsPathAssigned,
		LmsPathCompleted,
		// e-Signature S4 (round 5 E): approval chains (definitions, delegates, submissions, decisions, escalation) and mutual-aid
		// agreement documents
		ApprovalChainChanged,
		ApprovalDelegateChanged,
		ApprovalSubmitted,
		ApprovalGranted,
		ApprovalRejected,
		ApprovalWithdrawn,
		ApprovalEscalated,
		ApprovalSuperseded,
		MutualAidAgreementChanged,
		// Round 5F (P2 LMS parts): a protocol's question-bank acknowledgment quiz and micro-learning settings, and the micro-learning selection
		ProtocolLearningSettingsChanged,
		// Training T4 part 1 (round 5B): class sessions, rosters, attendance, sign-off, the roster retention purge, lesson plans and
		// training resources
		LmsClassSessionChanged,
		LmsClassSessionCancelled,
		LmsClassSessionDeleted,
		LmsClassRosterChanged,
		LmsClassAttendanceChanged,
		LmsClassSignedOff,
		LmsClassRosterPurged,
		LmsLessonPlanChanged,
		LmsLessonPlanSubmitted,
		LmsLessonPlanDecided,
		LmsLessonPlanPublished,
		LmsTrainingResourceChanged,
		// Protocols P4 (round 5 A): dispatch decision engine — a determinant overridden on a call (reason recorded), an instruction texted
		// to the caller over the intake thread, an Enhanced AI protocol suggestion confirmed by a dispatcher
		ProtocolDeterminantOverridden,
		ProtocolCallerInstructionSent,
		ProtocolAiSuggestionConfirmed,
		// Training T4 part 2 (round 5C): skill sheets and their versions, skill evaluations (start, submit, completion, split, void),
		// position task books (definitions, initiation, the certification request, certification, closing) and the skill settings
		LmsSkillSheetChanged,
		LmsSkillSheetPublished,
		LmsSkillEvaluationStarted,
		LmsSkillEvaluationSubmitted,
		LmsSkillEvaluationCompleted,
		LmsSkillEvaluationSplit,
		LmsSkillEvaluationVoided,
		LmsTaskBookDefinitionChanged,
		LmsTaskBookInitiated,
		LmsTaskBookCertificationRequested,
		LmsTaskBookCertified,
		LmsTaskBookClosed,
		LmsSkillSettingsChanged,
		// Protocols P5 QA (round 6 B): dispatch case review — a sample queued, a review taken out of the queue, a review sent to the
		// dispatcher, the dispatcher's acknowledgment and reply, and a dispatch case rubric saved
		DispatchCasesSampled,
		DispatchCaseReviewRemoved,
		DispatchCaseReviewSent,
		DispatchCaseReviewAcknowledged,
		DispatchCaseReviewReplied,
		DispatchCaseRubricSaved,
		// Training T5 data exit and CE reporting (round 6D): a department data export requested and downloaded, the CE reporting settings
		// and column maps changed, a CE file (CAPCE, state CE, state roster) downloaded
		LmsDataExportRequested,
		LmsDataExportDownloaded,
		LmsCeReportingSettingsChanged,
		LmsCeExportDownloaded,
		// Protocols P5 (round 6 A): opt-in public pages (a link made or revoked), a template library set cloned into the department, the
		// community exchange (a submission, the reviewer's decision, a withdrawal, an import, a comment hidden) and the analytics CSV export
		ProtocolPublicLinkCreated,
		ProtocolPublicLinkRevoked,
		ProtocolTemplateCloned,
		ExchangeListingSubmitted,
		ExchangeListingDecided,
		ExchangeListingWithdrawn,
		ExchangeListingImported,
		ExchangeCommentHidden,
		ProtocolAnalyticsExported,
		LmsExternalLearnerInvited,
		LmsExternalLearnerRegistered,
		LmsExternalLearnerChanged,
		LmsExternalLearnerErased,
		LmsLearnerPortalChanged,
		LmsPublicClassChanged,
		LmsClassInvoicesRaised,
		// Training T5 AI and content (round 6F): a course drafted by Enhanced AI from a protocol version or an SOP (a draft only), a Resgrid
		// starter course cloned into the department with its attribution, and course flashcards accepted, edited, reviewed or removed
		LmsCourseDraftedWithAi,
		LmsStarterCourseCloned,
		LmsFlashcardsChanged,
		// Training T5 standards (round 6C): SCORM / cmi5 packages uploaded or removed, LTI tool registrations and platform key rotation, and
		// the xAPI (LRS) settings
		LmsContentPackageUploaded,
		LmsContentPackageDeleted,
		LmsLtiToolChanged,
		LmsLtiPlatformKeyRotated,
		LmsStandardsSettingsChanged,
		// Enhanced AI on protocols (round 7A): protocol flashcards accepted, edited, reviewed or removed, and a baseline training created from an
		// Enhanced AI draft of a protocol version
		ProtocolFlashcardsChanged,
		ProtocolTrainingDraftedWithAi,
		// Round 7B: completions recorded for members by an instructor (permission 135) and their voids; an external learner's e-mail
		// preferences (language, class reminders unsubscribed or back on)
		TrainingCompletionRecorded,
		TrainingCompletionRecordVoided,
		LmsLearnerPreferencesChanged,
		// Round 9A: a certification type's requirement set (LMS courses, sets, trainings, supervised practicals, CE hours) saved or removed; a
		// certification issued or renewed by the training engine; and one taken back (or kept) because a completion behind it was voided
		CertificationRequirementSetChanged,
		CertificationIssuedByTraining,
		CertificationRolledBackByVoid,
		// Round 9B: a reviewer asked a member for more information on an hours submission, and the member resubmitted it (submissions,
		// approvals and denials keep T1's ExternalTrainingSubmitted, LearningRecordVerified and LearningRecordRejected)
		TrainingSubmissionInfoRequested,
		TrainingSubmissionResubmitted,
		// Round 10 A3: a protocol or course set saved, archived or its items changed; a subscription started, ended or suspended; an inbox
		// update accepted, deferred, declined or applied, a set copy customized and a proposal made or answered; an LMS sponsorship started,
		// changed or ended
		ContentSetChanged,
		ContentSetSubscriptionChanged,
		ContentSetUpdateDecided,
		LmsSponsorshipChanged,
		// Round 10 (A5): department step-up policy saved (per area: required, and SSO / password allowed besides a second factor), and a
		// member completing or failing a step-up for an area (method and area only; never a code or password)
		StepUpPolicyChanged,
		StepUpCompleted,
		StepUpFailed,
		// Round 10 A3 follow-up: a Records deployment order's partner (a Department Link) set, changed or cleared
		RecordDeploymentPartnerChanged,
		// Round 10 (A8): a member opened a SCORM, cmi5 or LTI lesson in the app (its single-use launch link exchanged by the in-app launch page)
		LmsAppLaunchOpened,
		// Round 11 (Workforce Pro): a member's Workforce Pro seat switched on or off, and the add-on's pack quantity changed
		WorkforceProSeatsChanged,
		WorkforceProPacksChanged,
		// Industrial ERT G12i (RF-4): a manager resolved a stale checklist failure intent in the Work Orders failure review queue
		// (created a work order without a hold, or dismissed it)
		WorkOrderFailureReviewResolved,
		// Industrial ERT G6 WE1: a manager ran Set up asset service for an inventory item (item, services, first due, role and the counts
		// created/already set up/left out/failed; never asset content). One row per run; each schedule also keeps its own change history.
		WorkOrderAssetServiceSetup,
		// Industrial ERT G3 FW1/FW2 (Readiness Pro): an impairment was created, edited, authorized, started, suspended, restored, cancelled,
		// notified, given a measure or linked to a work order; a watch type was saved; a watch was started, assigned, accepted, handed over,
		// closed or cancelled. Data: ids, states and the changed operational fields (never a round's observation text: rounds have none).
		FireImpairmentChanged,
		FireWatchTypeChanged,
		FireWatchChanged,
		// Industrial ERT G5 M3 (core): a scan label was created or retired (code, target type and id, caption).
		ReadinessLabelChanged,
		// Industrial ERT G6 RDY4-WE (Readiness Pro): an asset class or service requirement was saved, or requirements were confirmed for assets;
		// a service event, a route or a contractor import was recorded (ids, dates, results, vendor and tag as on the service tag).
		AssetLifecycleChanged,
		AssetServiceRecorded,
		// Workforce Pro SM10 Tasks (shifts plan §12.3): a task category was created, edited or archived; a manager reassigned, cancelled or
		// reopened another member's task. Data: ids, states and audience (never the task's description, notes or comments). Routine steps
		// (claim, start, complete, verify, comment) are DepartmentTaskEvents rows, not audit rows.
		DepartmentTaskCategoryChanged,
		DepartmentTaskReassigned,
		DepartmentTaskCancelledByManager,
		DepartmentTaskReopened,
		// Workforce Pro add-on (§12.3): the add-on entered its dunning grace, lapsed or was reactivated (system actor; packs and dates only).
		WorkforceProStateChanged,
		// Workforce Pro SM11 Supervisor review (§12.3): a checklist's review policy was set or changed; a reviewer approved or returned a
		// run, or batch-acknowledged clean runs (ids, states and counts; never the comment, which is ADP-sealed in ChecklistReviewActions).
		ChecklistReviewPolicyChanged,
		ChecklistReviewApproved,
		ChecklistReviewReturned,
		ChecklistReviewsBatchAcknowledged,
		// Workforce Pro SM10b (§12.3): a recurring task template was created, edited, paused or ended; a task was promoted to a Readiness Pro
		// work order (task and work-order ids, states; never the description).
		DepartmentTaskRecurrenceChanged,
		DepartmentTaskPromoted,
		// Workforce Pro SM12 (§12.3): a shift-log schedule (anchor) was created, edited or ended; a log was finalized or reopened for an
		// amendment (ids, window and states; never entry text, which stays in the Records record).
		ShiftLogAnchorChanged,
		ShiftLogFinalized,
		ShiftLogReopened,
		// Workforce Pro SM12 + SM11 (§11.5, §11.6): a seated manager marked a finalized shift log reviewed (ids and window; never entry text).
		ShiftLogReviewed,
		// Lifeguard use case G1: the public conditions page was set up or changed (on/off, title, level set, staffing, weather alerts,
		// embedding, locations) or its link was replaced (settings only; never the token itself). Condition changes are PublicConditionChanges rows.
		PublicConditionsBoardChanged,
		// Shifts SM4 time off: a time-off type or policy (with its blackouts) was created, changed or archived (settings only).
		TimeOffTypeChanged,
		TimeOffPolicyChanged,
		// Shifts SM4 (§12.4): a time-off request was decided by an Approve Time Off holder outside the approver chain, by a member approving
		// their own request (department admins only), or recorded by a supervisor for a member (ids, states and dates; never the reason).
		TimeOffDecidedOutsideChain,
		// Workforce Pro SM7 time and pay (§12.3): pay setup changed (pay codes, calendars, rule sets, banks, accrual rules, export profiles;
		// settings only), a member's pay setup or rate changed (ids and versions; never the rate), a supervisor approved, returned, locked,
		// reopened or overrode a finding on a timecard, corrected a punch, adjusted a leave balance, or a payroll export batch was written
		// (ids, states, hours and counts; never notes, rates or amounts).
		WorkforcePaySetupChanged,
		WorkforceMemberPayChanged,
		WorkforceTimecardDecided,
		WorkforceTimePunchCorrected,
		WorkforceAccrualAdjusted,
		WorkforcePayrollExported,
		// Shifts SM4 trade ledger (§12.3): a ledger row was added by someone other than the members of the trade (an adjustment, or a debt
		// forgiven on the creditor's behalf), or the department trade rules changed (ids, kinds, members, hours and reason codes; there is no
		// free text on the ledger, D38).
		ShiftTradeLedgerAdjusted,
		ShiftTradeRulesChanged,
		// Shifts SM1 (§4.2, SF-18): a shift's start or length changed (ids, start minute, length, and whether days already started moved), or
		// the department roster options changed (static crews on duty, qualification mode, conflict display).
		ShiftTimesChanged,
		ShiftRosterPolicyChanged,
		// Shifts SM3 (§12.4): a rotation pattern changed (with its version), a shift's rotation binding was applied, changed or removed (days
		// added and removed), a skip, holiday or move was recorded or removed, a relief rule or its member groups changed or a relief day was
		// cancelled, a position or the role coverage hierarchy changed, or a seat's qualification mode changed (Warn, Block).
		ShiftPatternChanged,
		ShiftPatternRegenerated,
		ShiftDayExceptionChanged,
		ReliefRuleChanged,
		ShiftPositionChanged,
		RoleCoverageChanged,
		SeatQualificationModeChanged,
		// Shifts SM4 (§12.3): a member's labor classes changed, a supervisor set or removed a member's availability, a partial, holdover or
		// early-relief segment was recorded or removed, a labor rule set was activated, changed or retired, a Block or RequireReason finding
		// was overridden (never the reason text), or a working-time opt-out was recorded or withdrawn.
		MemberLaborClassChanged,
		AvailabilitySetBySupervisor,
		ShiftSegmentAdjusted,
		LaborRuleSetActivated,
		LaborRuleSetChanged,
		LaborRuleOverridden,
		WorkingTimeOptOutRecorded,
		WorkingTimeOptOutWithdrawn,
		// Shifts SM5 (§12.3): a vacancy was opened by hand, cancelled or filled by hand, a callback campaign was started or stopped, an
		// emergency recall or deployment poll was started or closed, or the delivery policy (channels, waves, quiet hours, caps) changed.
		// Reason codes only; the offer log itself is the hash-chained VacancyOfferEvents table.
		VacancyCreatedManually,
		VacancyCancelled,
		VacancyFilledManually,
		CampaignStarted,
		CampaignStopped,
		RecallStarted,
		RecallClosed,
		VacancyDeliveryPolicyChanged,
		// Shifts SM1 (§12.3): a member or department calendar feed token was created, rotated or revoked (ids only, never the token), the
		// shift notification policy changed, or the dispatch-by-shift switch (setting 22, the shift dispatch kill switch, §8) was turned on
		// or off.
		ShiftCalendarFeedTokenChanged,
		ShiftNotificationPolicyChanged,
		ShiftDispatchKillSwitchChanged,
		// Shifts SM2 (§12.3): a shift template was saved or deleted, a bulk one-time or permanent roster change (VS9, VS10) was applied, a
		// live roster link was created or revoked (VS7; ids and scope only, never the token), or a station display was created, changed or
		// revoked.
		ShiftTemplateChanged,
		ShiftBulkChangeApplied,
		RosterShareLinkCreated,
		RosterShareLinkRevoked,
		StationDisplayChanged,
		// Shifts SM3 (§12.3): a supervisor seated a member whose qualification for a seat is not current on one shift day (Block mode), or
		// removed that override (After null). Ids only; TargetUserId is the member.
		SeatQualificationOverridden,
		// Workforce Pro SM7 time and pay, the §12.3 list (together with WorkforceTimePunchCorrected, WorkforceAccrualAdjusted and
		// WorkforcePayrollExported above, which already carry their names): a pay code, pay calendar, rule set (work period and pay rules),
		// leave bank or accrual rule, or payroll export profile changed (settings only); a supervisor edited a member's timecard line (ids and
		// hours; never the note); a timecard was approved, returned, locked or reopened (ids, states and hours; never the reason); a leave
		// payout was posted (hours; never the cash amount); opening balances were imported (counts); a payroll export batch was downloaded
		// (ids and checksum). WorkforcePaySetupChanged stays for the quick start, WorkforceTimecardDecided for finding overrides.
		WorkforcePayCodeChanged,
		WorkforcePayPeriodChanged,
		WorkforceWorkPeriodChanged,
		WorkforceTimecardLineEdited,
		WorkforceTimecardApproved,
		WorkforceTimecardReturned,
		WorkforceTimecardLocked,
		WorkforceTimecardReopened,
		WorkforceAccrualProfileChanged,
		WorkforceAccrualPayoutPosted,
		WorkforceOpeningBalancesImported,
		WorkforcePayrollExportProfileChanged,
		WorkforcePayrollExportDownloaded,
		// Workforce Pro SM8 bids and seniority (shifts plan §12.5): one type per state change; the pick ledger itself is append-only.
		WorkforceSeniorityChanged,
		WorkforceBidRoundChanged,
		WorkforceBidRoundOpened,
		WorkforceBidRoundClosed,
		WorkforceBidPickOverridden,
		// Shifts SM9 segment packs (free): the activity points program changed (settings only); a manager posted or reversed a manual credit (ids,
		// category, quantity; never a note); a member's correction request was decided (ids and state; never the reason); a pack's settings
		// changed (response objectives, ECC, EMS demand, EOC, deployment alerts; settings only).
		ActivityPointsProgramChanged,
		ActivityPointsManualCredit,
		ActivityPointsCorrectionDecided,
		ShiftPackSettingsChanged,
		// Workforce Pro SM9 labor analytics (§12.3): a budget was entered, changed or removed (ids, year, name; never the amounts); a labor
		// report view was exported (view, format, range, row count; never the figures); a funding source changed (settings only); time entries
		// were tagged to or untagged from a funding source (ids and hours); a saved report was created, changed or deleted (id, view, shared;
		// never a figure).
		LaborBudgetChanged,
		LaborReportExported,
		LaborFundingSourceChanged,
		LaborFundingTagsChanged,
		LaborSavedReportChanged,
		// Workforce Pro SM6 hiring assistant (§12.3): a ranking list was created, edited, archived or restored, or a member's tier, exemption or
		// place changed (settings, ids and codes; never a note); a list was reset (ids, period, kept order); a ledger row was corrected (ids,
		// hours and the reason code); a forced hire filled a vacancy (ids, list place, override code); a forced hire skipped the list's next
		// member for a chosen one (ids and the override reason code).
		CallbackListChanged,
		CallbackListReset,
		CallbackChargeCorrected,
		ForcedHireAssigned,
		CallbackOrderOverridden,
		// Department announcements (M0511): one was published, edited or withdrawn (ids, times, audience and flags; never the text).
		AnnouncementPublished,
		AnnouncementEdited,
		AnnouncementWithdrawn,
		// Intake channels (M0515): one was created, changed (switched on or off and a new webhook secret included) or deleted, by an
		// administrator or by its number going into or out of service. Settings only; never a webhook's secret or URL token.
		IntakeChannelCreated,
		IntakeChannelUpdated,
		IntakeChannelDeleted,
		// Private inbound dispatch numbers (M0515): one was bought (a refused purchase is unsuccessful), changed (options, on hold, back in
		// service) or released.
		DedicatedNumberProvisioned,
		DedicatedNumberUpdated,
		DedicatedNumberReleased
	}
}
