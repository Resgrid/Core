using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using CommandDefinition = Dapper.CommandDefinition;
using Resgrid.Config;
using Resgrid.Model;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Department tables without a foreign key to Departments, in the caller's transaction, after the legal hold checks: the
	/// chat, Incident Command, Incident Back Office, workforce, workflow and Department Import subtrees, then the remaining tables below. Nothing forces their delete,
	/// so they live here rather than in the SQL Server script, and department deletion and the sweep of departments deleted
	/// before their tables were purged (DeletedDepartmentCleanup) run the same code. Not here: the readiness subtree (checklist
	/// cleanup, under its fence), RMS (its own cleanup and orphan sweep) and ADP (deleted last). Retained by design (decided
	/// 2026-10-11): SystemAudits, AdpAuditEvents and ProtectedWorkflowDisclosures, and the session, MFA and transient login
	/// rows the CleanOIDC worker purges on retention. Also retained (2026-11-10): OfflineMapPacks, the only handle to the pack
	/// store files, which the pack retention cleanup deletes together with the row.
	/// </summary>
	public static class UnlinkedDepartmentCleanup
	{
		/// <summary>Every table this cleanup deletes by DepartmentId, module subtrees included.</summary>
		internal static IEnumerable<string> AllTables => ChatDepartmentCleanup.Tables.Concat(IncidentCommandDepartmentCleanup.AllTables).Concat(IncidentBackOfficeDepartmentCleanup.Tables)
			.Concat(WorkforceDepartmentCleanup.Tables).Concat(WorkflowDepartmentCleanup.Tables).Concat(DepartmentImportDepartmentCleanup.Tables).Concat(LmsDepartmentCleanup.Tables).Concat(LmsProgramsDepartmentCleanup.Tables).Concat(LmsClassesDepartmentCleanup.Tables).Concat(LmsSkillsDepartmentCleanup.Tables).Concat(LmsDataExitDepartmentCleanup.Tables).Concat(LmsExternalLearnersDepartmentCleanup.Tables).Concat(LmsStandardsDepartmentCleanup.Tables).Concat(ContentSetsDepartmentCleanup.Tables).Concat(Tables);

		/// <summary>The tables outside the module subtrees, in delete order.</summary>
		internal static readonly string[] Tables =
		{
			"CallNumberTransfers", "CallRenumberAudit", "CallNumberReviews", "CallNumberHistory", "CallRenumberJobs",
			"DepartmentNumberOwners", "DepartmentNumberClaims", "DepartmentNumberingActivations",
			"CallLocationIndexStates", "CallNumberSequences", "DocumentNumberSequences", "DepartmentApiKeys", "ScheduledTasks", "UserStates",
			"UdfDefinitions", "ChatbotSessions", "ChatbotMessageLog", "ChatbotDepartmentConfigs", "AiDispatchAudits", "DepartmentAiDispatchConfigs",
			"AiBillingAccounts", "AdpBillingAccounts", "ContactPreplanHazards", "ContactPreplans", "ContactAttachments", "DepartmentProfileMedia", "TypeIcons", "MapVisualizations", "RoadClosures", "PoiImports", "PoiCapabilityAssignments", "PoiCapabilities", "PoiAvailabilities", "DestinationRules", "CallEmailUpdates", "DroppedDispatchEmails", "RecurringCallAlerts", "RecurringCallOccurrences", "RecurringCalls", "CallPersonnelReleases", "CallBroadcastOutbox", "IntakeConversationMessages", "IntakeConversations", "IntakeBlockedSenders", "IntakeMessages", "IntakeChannels", "VoiceIntakeSessions", "VoiceIntakeStarts", "DepartmentPhoneNumbers", "AiDestinationReviews", "AiDestinationAdvices", "DedicatedNumberBillingAccounts", "DedicatedNumberRetiredSubscriptions", "PackAddonBillingAccounts", "DispatcherConversationMessages", "DispatcherQueueEvents", "DispatcherQueueItems", "DispatcherPresences", "DispatcherLanguageProfiles", "DispatcherBreaks", "ShiftDispatchers", "ShiftDispatchSettings", "UserDashboards", "DepartmentDashboardTemplates",
			"DispatcherShiftLanguageOverrides", "HostedDispatchMediaRuns", "HostedDispatchLanguageEvidence", "HostedDispatchEvidenceInteractions", "HostedDispatchEvidenceControls", "HostedDispatchLanguageApprovals", "HostedDispatchLanguageDelegations", "PrivateDispatchUsageEvents", "PrivateDispatchSmsReports", "HostedDispatchParticipantWithdrawals", "ExternalVoiceLegs",
			"CallOutstandingRequirements", "RunCardDecisions", "RunCardTargets", "ResponsePackages", "RunCardActivations",
			"RunCards", "StationCoverageRequirements", "ModerationActions", "ModerationReports", "ModerationRequests", "MessageRecipients", "Messages",
			"DepartmentMemberSensitiveData", "DepartmentMemberEmergencyContacts", "UserExternalIdentityLinks", "DepartmentSecurityPolicies",
			"DepartmentSsoConfigs", "GdprDataExportRequests", "Autofills", "DomainEventOutbox", "ReportingDailyRollup", "SearchProjections",
			"VoiceTransmissionLogs", "TrainingQuestionFlags", "TrainingCompletionHistories", "TrainingQuizAttempts", "TrainingAudiences",
			"ContentAudienceChanges", "MemberLeavePeriods", "MemberPinnedItems", "SignatureRecords", "ProtocolCategories", "TrainingCompletionRecordings", "LearningRecordReviewEvents", "TrainingReviewDigests", "LearningRecords",
			"LearningRecordFiles", "LearningRecordBackfills", "CategoryCreditMappings", "LmsCertificateTemplates", "TrainingCategories",
			"LmsMemberSeats", "LmsAddonLapses", "LmsAddonStates", "WorkforceProSeats", "WorkforceProAddonStates",
			"DepartmentTaskFiles", "DepartmentTaskRecurrences", "DepartmentTaskEvents", "DepartmentTasks", "DepartmentTaskCategories", "ChecklistReviewActions", "ChecklistReviews", "ChecklistReviewPolicies",
			"ShiftLogLinks", "ShiftLogAnchors",
			"WorkforceTimeClockKiosks", "WorkforcePayrollExportBatches", "WorkforcePayrollExportProfiles", "WorkforceAccrualEntries", "WorkforceAccrualRules", "WorkforceAccrualBanks", "WorkforceTimePunches", "WorkforceTimecardEvents", "WorkforceTimeEntries", "WorkforceTimecards", "WorkforcePayMembers", "WorkforcePayRuleSets", "WorkforcePayCalendars", "WorkforcePayCodes",
			"WorkforcePositionHolders", "WorkforceBidPicks", "WorkforceBidders", "WorkforceBidOptions", "WorkforceBidRounds", "WorkforceSeniorityPolicies", "WorkforceMemberSeniorities",
			"FireImpairmentNotifications", "FireImpairmentIntervals", "FireImpairmentSystems", "FireImpairments", "FireWatchEvents", "FireWatchRounds",
			"FireWatchCheckpoints", "FireWatchWatchers", "FireWatches", "FireWatchTypes", "ReadinessLabels",
			"AssetServiceEvents", "AssetRequirementStates", "AssetRouteRuns", "AssetServiceRequirements", "AssetClasses",
			"KnowledgeChunks", "KnowledgeIndexRequests", "KnowledgeIndexStates", "KnowledgeGaps", "AcademyGuidanceStates",
			"SignatureCaptures", "SignatureRequestSigners", "SignatureRequests", "SealedDocumentInputs", "SealedDocuments", "ESignProviderAccounts",
			"ApprovalRequestSteps", "ApprovalRequests", "ApprovalChainSteps", "ApprovalChains", "ApprovalDelegates", "MutualAidAgreements",
			"ProtocolAiSuggestions", "DispatchCaseReviews", "ProtocolPublicLinks", "ContentAttributions", "ProtocolSearchMisses", "ProtocolUsageDaily", "SavedListViews",
			"ExchangeRatings", "ExchangeComments", "ExchangeImports", "ExchangeListings", "ProtocolFlashcards", "CallProtocolStepNotes",
			"PublicConditionChanges", "PublicConditionNotices", "PublicConditionLocations", "PublicConditionBoards", "MarineConditionSources",
			"PeopleCountReadings", "PeopleCountHours", "PeopleCountAreas", "ShiftDutyStaffingChanges",
			"DepartmentAnnouncementAcks", "DepartmentAnnouncementAudiences", "DepartmentAnnouncements",
			"TimeOffSlotClaims", "TimeOffRequestFiles", "TimeOffDecisions", "TimeOffRequests", "TimeOffBlackouts", "TimeOffPolicies", "TimeOffTypes",
			"ShiftTradeLedgerEntries", "ShiftTradePolicies",
			"ShiftReliefDays", "ReliefRuleMembers", "ReliefRules", "ShiftDayExceptions", "ShiftRotations", "RotationPatterns", "ShiftPositions", "PersonnelRoleCoverages",
			"ShiftSeatOverrides",
			"MemberAvailabilities", "MemberLaborClasses", "ShiftSegmentAdjustments", "LaborRuleOptOuts", "LaborRuleOverrides", "LaborRules", "LaborRuleSets",
			"ShiftCoverageAlerts",
			"VacancyOfferChainCheckpoints", "VacancyOfferEvents", "VacancyOffers", "VacancyCampaigns", "StaffingVacancies",
			"RecallResponses", "Recalls", "ShiftDeploymentHolds",
			"CallbackChargeChainCheckpoints", "CallbackListCharges", "CallbackListSnapshots", "CallbackListMembers", "CallbackLists",
			"ShiftNotificationQueue", "ShiftNotificationPreferences", "RosterShareViews", "RosterShareTokens", "ShiftTemplates",
			"ActivityCreditCorrections", "ActivityCreditEntries", "DeploymentRotationAlerts", "ShiftPackSettings",
			"WorkforceFundingTags", "WorkforceFundingSources", "WorkforceLaborBudgets", "WorkforceLaborSavedReports"
		};

		public static async Task DeleteWithinTransactionAsync(DbConnection connection, DbTransaction transaction, int departmentId, DatabaseTypes type, CancellationToken ct = default)
		{
			DepartmentCleanupCommands.RequireTransaction(connection, transaction, departmentId, "Unlinked");
			if (await HostedDispatchLanguageEvidenceRepository.HasDepartmentHoldAsync(connection, transaction, departmentId, type, ct))
				throw new DepartmentDeletionDeferredException("Department deletion is waiting for an active hosted dispatch evidence hold to be released.");
			await HostedEvidenceDepartmentClosure.RecordAsync(connection, transaction, departmentId, type, ct);
			string Q(string value) => DepartmentCleanupCommands.Q(type, value);
			Task Delete(params string[] tables) => DepartmentCleanupCommands.DeleteByDepartmentAsync(connection, transaction, type, departmentId, tables, ct);
			Task DeleteChild(string child, bool hasDepartment, params (string Parent, string Key, string ChildColumn)[] parents) =>
				DepartmentCleanupCommands.DeleteChildAsync(connection, transaction, type, departmentId, child, hasDepartment, ct, parents);

			// Module subtrees. The workflow cleanup follows the checklist, inventory and RMS cleanups, which remove their own runs first
			await ChatDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			await IncidentCommandDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			await IncidentBackOfficeDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			await WorkforceDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			await WorkflowDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			await DepartmentImportDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);

			// Call and document numbering (M0468-M0473): renumber transfers, audit, reviews and assignment history before their jobs, then
			// number ownership, claims and family activations; no foreign keys. Every row is keyed by DepartmentId, so nothing is left to
			// guard once the department is gone. With the activations gone, the RG_NumberGuard triggers skip any later write to the department's rows.
			await Delete("CallNumberTransfers", "CallRenumberAudit", "CallNumberReviews", "CallNumberHistory", "CallRenumberJobs");
			await Delete("DepartmentNumberOwners", "DepartmentNumberClaims", "DepartmentNumberingActivations");

			// Counters, index state and API keys
			await Delete("CallLocationIndexStates", "CallNumberSequences", "DocumentNumberSequences", "DepartmentApiKeys");

			// Per-member rows swept department-wide, including members who left before the deletion. Task logs reference the task
			await DeleteChild("ScheduledTaskLogs", false, ("ScheduledTasks", "ScheduledTaskId", "ScheduledTaskId"));
			await Delete("ScheduledTasks", "UserStates");

			// User-defined fields (fields and values hang off the definition)
			await DeleteChild("UdfFieldValues", false, ("UdfDefinitions", "UdfDefinitionId", "UdfDefinitionId"));
			await DeleteChild("UdfFields", false, ("UdfDefinitions", "UdfDefinitionId", "UdfDefinitionId"));
			await Delete("UdfDefinitions");

			// Chatbot, AI dispatch triage and the AI and ADP add-on billing accounts
			await Delete("ChatbotSessions", "ChatbotMessageLog", "ChatbotDepartmentConfigs", "AiDispatchAudits", "DepartmentAiDispatchConfigs", "AiBillingAccounts", "AdpBillingAccounts");

			// Contact preplans, their hazards and contact attachments; profile media and type icons are keyed by department
			await Delete("ContactPreplanHazards", "ContactPreplans", "ContactAttachments", "DepartmentProfileMedia", "TypeIcons");

			// Saved map visualizations (definitions only; the data they show is never stored)
			await Delete("MapVisualizations");

			// Road closures (M0314): drawn closures with their details and time windows
			await Delete("RoadClosures");

			// Background POI imports (M0313): the upload's pending rows and its report; the POIs themselves go with their types
			await Delete("PoiImports");

			// POI capabilities, their assignments to POIs and destination availability reports (M0315); no foreign keys
			await Delete("PoiCapabilityAssignments", "PoiCapabilities", "PoiAvailabilities");

			// Destination rules (M0317); no foreign keys
			await Delete("DestinationRules");

			// CAD email update ledger (M0330); no foreign keys, hashes only
			await Delete("CallEmailUpdates");

			// Dispatch emails the department's format found no call in (M0503); no foreign keys
			await Delete("DroppedDispatchEmails");

			// Recurring call schedules, their created / skipped occurrences (M0319) and dispatcher alerts (M0320); no foreign keys
			await Delete("RecurringCallAlerts", "RecurringCallOccurrences", "RecurringCalls");

			// Members released from open calls (M0316); no foreign keys
			await Delete("CallPersonnelReleases");

			// Pages owed to resources added to live calls (M0321); no foreign keys
			await Delete("CallBroadcastOutbox");

			// Protocols P4 (M0377): Enhanced AI protocol suggestions for calls; no foreign keys (the protocol cleanup clears them too)
			await Delete("ProtocolAiSuggestions");

			// Protocols P5 QA (M0391): dispatch case reviews; no foreign keys (the protocol cleanup clears them too)
			await Delete("DispatchCaseReviews");
			// Round 7A (M0399): protocol flashcards; no foreign keys (the protocol cleanup clears them too)
			await Delete("ProtocolFlashcards");
			// Round 8 (M0403): step-through notes; no foreign keys (the protocol cleanup clears them too)
			await Delete("CallProtocolStepNotes");
			// Protocols P5 (M0388-M0390): public links, attribution rows and search misses; no foreign keys. The community exchange (M0389):
			// the department's own ratings, comments, imports and listings. Other departments' ratings, comments and imports stay theirs (an
			// import is their own copy); once the listing is gone nothing shows them
			await Delete("ProtocolPublicLinks", "ContentAttributions", "ProtocolSearchMisses", "ExchangeRatings", "ExchangeComments", "ExchangeImports", "ExchangeListings");
			// Protocols P5: protocol reads per day (ProtocolUsageDaily); no foreign keys
			await Delete("ProtocolUsageDaily");
			// §18.2: saved views of list pages (SavedListViews); no foreign keys
			await Delete("SavedListViews");
			// Public conditions page (lifeguard use case G1, M0435): board, locations, notices and the condition log; no foreign keys
			await Delete("PublicConditionChanges", "PublicConditionNotices", "PublicConditionLocations", "PublicConditionBoards");
			// Marine data sources per station group (lifeguard use case G5, M0436); no foreign keys
			await Delete("MarineConditionSources");
			// People Counts areas, readings and hourly rows (M0437); no foreign keys
			await Delete("PeopleCountReadings", "PeopleCountHours", "PeopleCountAreas");
			await Delete("DepartmentAnnouncementAcks", "DepartmentAnnouncementAudiences", "DepartmentAnnouncements");
			// Shift-driven staffing's duty windows (shifts plan §13, M0440); no foreign keys
			await Delete("ShiftDutyStaffingChanges");
			// Shifts SM4 time off (M0442): claims, files and decisions before their requests, blackouts before their policies; no keys.
			await Delete("TimeOffSlotClaims", "TimeOffRequestFiles", "TimeOffDecisions", "TimeOffRequests", "TimeOffBlackouts", "TimeOffPolicies", "TimeOffTypes");
			// Shifts SM4 trade ledger (M0444): the append-only ledger and the trade rules; no foreign keys.
			await Delete("ShiftTradeLedgerEntries", "ShiftTradePolicies");
			// Shifts SM3 rotations (M0447): relief ledger and member groups before their rules, exceptions and bindings before the patterns;
			// positions and the role coverage hierarchy (M0448). No foreign keys. The off-duty relief periods go with MemberLeavePeriods.
			await Delete("ShiftReliefDays", "ReliefRuleMembers", "ReliefRules", "ShiftDayExceptions", "ShiftRotations", "RotationPatterns", "ShiftPositions",
				"PersonnelRoleCoverages");
			// Shifts SM3 seat qualification overrides (M0459). No foreign keys.
			await Delete("ShiftSeatOverrides");
			// Shifts SM4 availability, labor classes and segment adjustments (M0449), labor rules with overrides and opt-outs (M0450) and
			// coverage alerts (M0451). No foreign keys.
			await Delete("MemberAvailabilities", "MemberLaborClasses", "ShiftSegmentAdjustments", "LaborRuleOptOuts", "LaborRuleOverrides", "LaborRules",
				"LaborRuleSets", "ShiftCoverageAlerts");
			// Shifts SM5 vacancies, campaigns, offers and the chained offer log (M0452; cleared only with the department, §12.3 rule 6), and
			// recalls, their responses and deployment holds (M0453; the holds' off-duty periods go with MemberLeavePeriods). No foreign keys.
			await Delete("VacancyOfferChainCheckpoints", "VacancyOfferEvents", "VacancyOffers", "VacancyCampaigns", "StaffingVacancies",
				"RecallResponses", "Recalls", "ShiftDeploymentHolds");
			// Workforce Pro SM6 ranking lists, the chained charge ledger and its checkpoint, and the snapshots (M0463; the ledger is cleared only
			// with the department, like the offer log). No foreign keys.
			await Delete("CallbackChargeChainCheckpoints", "CallbackListCharges", "CallbackListSnapshots", "CallbackListMembers", "CallbackLists");
			// Shifts SM1 notification preferences and held notices, roster share tokens (M0454) and SM2 share views and templates (M0455).
			// Views before their tokens; no foreign keys.
			await Delete("ShiftNotificationQueue", "ShiftNotificationPreferences", "RosterShareViews", "RosterShareTokens", "ShiftTemplates");
			// Shifts SM9 segment packs (M0461): activity point corrections and the append-only credit ledger, deployment rotation alerts and the
			// per-pack settings rows. No foreign keys.
			await Delete("ActivityCreditCorrections", "ActivityCreditEntries", "DeploymentRotationAlerts", "ShiftPackSettings");
			// Workforce Pro SM9 labor analytics (M0462): funding tags, funding sources, budgets (sealed amounts go with the row) and saved report
			// definitions. No foreign keys.
			await Delete("WorkforceFundingTags", "WorkforceFundingSources", "WorkforceLaborBudgets", "WorkforceLaborSavedReports");

			// Intake channels and their message audit, voice intake sessions, AI destination advice and review requests, dedicated
			// numbers and their billing accounts (M0323); no foreign keys. The department deletion flow reads the numbers still held at the
			// carrier before this purge and returns them (IDepartmentPhoneNumbersService.ReleaseAtCarrierAsync) right after it commits.
			await Delete("IntakeConversationMessages", "IntakeConversations", "IntakeBlockedSenders", "IntakeMessages", "IntakeChannels", "VoiceIntakeSessions", "VoiceIntakeStarts", "AiDestinationReviews", "AiDestinationAdvices",
				"DepartmentPhoneNumbers", "DedicatedNumberRetiredSubscriptions", "DedicatedNumberBillingAccounts");

			// Pack add-on billing accounts (M0413; LMS add-on, later Workforce Pro), written by the Billing API; no foreign keys.
			await Delete("PackAddonBillingAccounts");

			// Dispatcher desk (M0324): routed work with its history and conversations, desk sessions, breaks and the dispatch roster; no foreign keys
			await Delete("DispatcherConversationMessages", "DispatcherQueueEvents", "DispatcherQueueItems", "DispatcherPresences", "DispatcherShiftLanguageOverrides", "DispatcherLanguageProfiles", "DispatcherBreaks", "ShiftDispatchers", "ShiftDispatchSettings");
			await Delete("HostedDispatchMediaRuns", "HostedDispatchLanguageEvidence", "HostedDispatchEvidenceInteractions", "HostedDispatchEvidenceControls", "HostedDispatchLanguageApprovals", "HostedDispatchLanguageDelegations", "PrivateDispatchUsageEvents", "PrivateDispatchSmsReports", "HostedDispatchParticipantWithdrawals", "ExternalVoiceLegs");

			// Home dashboard boards and department templates (layouts only)
			await Delete("UserDashboards", "DepartmentDashboardTemplates");

			// Training T2 LMS (M0349, M0350): courses, versions, lessons, banks, enrollments, progress, attempts and media rows, children first;
			// system-published Academy content (DepartmentId 0) is never touched
			await LmsDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);

			// Training T3 part 2 (M0367-M0370): annual plans, frameworks, training requests, saved reports, cycle rules; no foreign keys
			await LmsProgramsDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);

			// Training T4 part 1 (M0378-M0380): class sessions, rosters, instructors, cost lines, bookings, resources and lesson plans; no foreign keys
			await LmsClassesDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			// Training T4 part 2 (M0381-M0384): skill sheets and versions, evaluations with members and evidence, task books and definitions,
			// the skill notification queue; no foreign keys
			await LmsSkillsDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			// Training T5 data exit (M0395): export jobs and the zips kept in the database; no foreign keys
			await LmsDataExitDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			// Training T5 external learners (M0396-M0397): class fees, public classes, course access, learner tokens, learners and the
			// portal; no foreign keys
			await LmsExternalLearnersDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			// Training T5 standards (M0392-M0394): content packages, runtime registrations and launch sessions, the cmi5 statements and state,
			// LTI tools with their platform keys and AGS tokens, and the xAPI outbox; no foreign keys
			await LmsStandardsDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);
			// Round 10 A3 (M0415-M0416): protocol and course sets, subscriptions, copies, the update inbox, upstream proposals and LMS
			// sponsorships, for the department as either party (publisher or subscriber, sponsor or sponsored); no foreign keys. Subscribers'
			// local protocols, courses and trainings stay with them.
			await ContentSetsDepartmentCleanup.DeleteWithinTransactionAsync(connection, transaction, departmentId, type, ct);

			// Training T0 (M0339, M0340): attempts, audience rules, completion history and question flags reference Trainings, which the
			// SQL Server script deletes later, so they go first; the audience-change queue, leave periods and My Training pins have no keys
			await Delete("TrainingQuestionFlags", "TrainingCompletionHistories", "TrainingQuizAttempts", "TrainingAudiences", "ContentAudienceChanges",
				"MemberLeavePeriods", "MemberPinnedItems");

			// S0 signatures (M0341) and P1 protocol categories (M0342) have no keys; the rest of the protocol tree goes with
			// ProtocolDepartmentCleanup
			await Delete("SignatureRecords", "ProtocolCategories");
			// e-Signature S1/S2 (M0356-M0359): captures and signers before their requests, inputs before their sealed documents; no keys.
			// Webhook hints carry no DepartmentId (purged by worker 90). Sealed objects in the store are not removed here (owed).
			await Delete("SignatureCaptures", "SignatureRequestSigners", "SignatureRequests", "SealedDocumentInputs", "SealedDocuments", "ESignProviderAccounts");
			// e-Signature S4 (M0385, M0386): approval request steps before their requests, chain steps before their chains, delegates and
			// mutual-aid agreements; no keys
			await Delete("ApprovalRequestSteps", "ApprovalRequests", "ApprovalChainSteps", "ApprovalChains", "ApprovalDelegates", "MutualAidAgreements");
			// Training T1 (M0344, M0346): the learning-record ledger has no keys (purged by DepartmentId); credit mappings go before
			// their categories, and removing a category sets Trainings.CategoryId and CalendarItemTypes.DefaultCategoryId to null
			// (M0345) before the script deletes those rows.
			// Round 7B (M0400): recorded completions (permission 135) have no keys either; they go with the ledger they annotate.
			await Delete("TrainingCompletionRecordings");
			// Round 9B (M0409, M0410): submission review history and the reviewer digest claims; no keys, they go with the ledger.
			await Delete("LearningRecordReviewEvents", "TrainingReviewDigests");
			await Delete("LearningRecords", "LearningRecordFiles", "LearningRecordBackfills", "CategoryCreditMappings", "LmsCertificateTemplates", "TrainingCategories");

			// LMS seats and add-on lapse tracking (M0351, M0352); no foreign keys
			await Delete("LmsMemberSeats", "LmsAddonLapses", "LmsAddonStates");

			// Workforce Pro seats and add-on state (M0422, M0423; the member wellness records themselves are RMS rows, purged by the RMS cleanup)
			await Delete("WorkforceProSeats", "WorkforceProAddonStates");
			// Workforce Pro SM10 tasks (M0428): the timeline, the tasks and their categories; no foreign keys
			// SM10b (M0431): the files on tasks and the recurring templates go first
			await Delete("DepartmentTaskFiles", "DepartmentTaskRecurrences", "DepartmentTaskEvents", "DepartmentTasks", "DepartmentTaskCategories");
			// Workforce Pro SM11 supervisor review (M0429): the append-only review log, the reviews and the per-checklist policies; no foreign keys
			await Delete("ChecklistReviewActions", "ChecklistReviews", "ChecklistReviewPolicies");
			// Workforce Pro SM12 shift logs (M0430): the record links, then the anchors; the log records are RMS rows, purged by the RMS cleanup
			await Delete("ShiftLogLinks", "ShiftLogAnchors");
			// Workforce Pro SM7 time and pay (M0443): export batches and profiles, the accrual ledger, rules and banks, punches, the timecard
			// timeline, entries and cards, then member pay setup, rule sets, calendars and pay codes; no foreign keys. Member pay rates are
			// EmployeeCompensationProfiles rows (member scope), purged with the Business Ops compensation tables
			await Delete("WorkforceTimeClockKiosks", "WorkforcePayrollExportBatches", "WorkforcePayrollExportProfiles", "WorkforceAccrualEntries", "WorkforceAccrualRules", "WorkforceAccrualBanks", "WorkforceTimePunches", "WorkforceTimecardEvents", "WorkforceTimeEntries", "WorkforceTimecards", "WorkforcePayMembers", "WorkforcePayRuleSets", "WorkforcePayCalendars", "WorkforcePayCodes");
			// Workforce Pro SM8 bids and seniority (M0460): seat holders, the pick ledger, bidders, options and rounds, then the seniority
			// policy and list; no foreign keys. Rank order lives on the Ranks rows the department delete already removes
			await Delete("WorkforcePositionHolders", "WorkforceBidPicks", "WorkforceBidders", "WorkforceBidOptions", "WorkforceBidRounds", "WorkforceSeniorityPolicies", "WorkforceMemberSeniorities");

			// Industrial ERT fire protection (M0424, M0425) and scan labels (M0426); no foreign keys
			await Delete("FireImpairmentNotifications", "FireImpairmentIntervals", "FireImpairmentSystems", "FireImpairments");
			await Delete("FireWatchEvents", "FireWatchRounds", "FireWatchCheckpoints", "FireWatchWatchers", "FireWatches", "FireWatchTypes", "ReadinessLabels");
			// Asset lifecycle (M0427); no foreign keys
			await Delete("AssetServiceEvents", "AssetRequirementStates", "AssetRouteRuns", "AssetServiceRequirements", "AssetClasses");

			// K1 knowledge index (M0353) and gaps (M0354): derived chunks with their embeddings, the reindex queue, the index state and the
			// gaps report; no keys. The Academy system corpus (DepartmentId 0) belongs to no department and is never deleted here
			await Delete("KnowledgeChunks", "KnowledgeIndexRequests", "KnowledgeIndexStates", "KnowledgeGaps");
			// Academy A3 (M0375): members' guided-tour and "What's new" states; no keys. AcademyLessonUpdates is system-level (no department).
			await Delete("AcademyGuidanceStates");

			// The orphan decision-node sweep below reads every department's nodes, so two cleanups in it at once (a deletion and
			// the deleted-department sweep) could each wait on nodes the other just deleted. One transaction-scoped lock, taken
			// before any run-card row is deleted and released when the transaction ends, serializes the run-card section.
			await LockRunCardCleanupAsync(connection, transaction, type, ct);

			// Conditional run cards (M0287): a call's awaited resources and pinned decisions, the "any of" targets of package
			// rows and condition operands, and the response packages with their rows (rows carry no DepartmentId)
			await Delete("CallOutstandingRequirements", "RunCardDecisions", "RunCardTargets");
			await DeleteChild("ResponsePackageRows", false, ("ResponsePackages", "ResponsePackageId", "ResponsePackageId"));
			await Delete("ResponsePackages");

			// Run cards: requirements and decision graph nodes hang off alarm levels, the other children off the run card
			foreach (var levelChild in new[] { "RunCardRoleRequirements", "RunCardUnitRequirements", "RunCardDecisionNodes" })
				if (await DepartmentCleanupCommands.ExistsAsync(connection, transaction, type, levelChild, ct) && await DepartmentCleanupCommands.ExistsAsync(connection, transaction, type, "RunCardAlarmLevels", ct))
					await connection.ExecuteAsync(new CommandDefinition($"DELETE FROM {Q(levelChild)} WHERE {Q("RunCardAlarmLevelId")} IN (SELECT {Q("RunCardAlarmLevelId")} FROM {Q("RunCardAlarmLevels")} WHERE {Q("RunCardId")} IN (SELECT {Q("RunCardId")} FROM {Q("RunCards")} WHERE {Q("DepartmentId")}=@DepartmentId))",
						new { DepartmentId = departmentId }, transaction, cancellationToken: ct));
			foreach (var child in new[] { "RunCardAlarmLevels", "RunCardAvailabilitySelections", "RunCardTriggers" })
				await DeleteChild(child, false, ("RunCards", "RunCardId", "RunCardId"));
			// Decision nodes have no foreign key to their alarm level, and cleanups before 2026-11-11 removed a department's levels without
			// them. Such a node carries no DepartmentId for the deleted-department sweep to find, so nodes whose level is gone go here.
			if (await DepartmentCleanupCommands.ExistsAsync(connection, transaction, type, "RunCardDecisionNodes", ct) && await DepartmentCleanupCommands.ExistsAsync(connection, transaction, type, "RunCardAlarmLevels", ct))
				await connection.ExecuteAsync(new CommandDefinition($"DELETE FROM {Q("RunCardDecisionNodes")} WHERE {Q("RunCardAlarmLevelId")} NOT IN (SELECT {Q("RunCardAlarmLevelId")} FROM {Q("RunCardAlarmLevels")})",
					null, transaction, cancellationToken: ct));
			await Delete("RunCardActivations", "RunCards", "StationCoverageRequirements");

			// Moderation (department admins moderate): reports and actions reference the request
			await DeleteChild("ModerationActions", true, ("ModerationRequests", "ModerationRequestId", "ModerationRequestId"));
			await DeleteChild("ModerationReports", true, ("ModerationRequests", "ModerationRequestId", "ModerationRequestId"));
			await Delete("ModerationRequests");

			// Department messages, including those of members who left (the script's member cursors cover current members).
			// Recipients and attached files reference the message
			await DeleteChild("MessageRecipients", true, ("Messages", "MessageId", "MessageId"), ("Messages", "MessageId", "Message_MessageId"));
			await DeleteChild("Files", false, ("Messages", "MessageId", "MessageId"));
			await Delete("Messages");

			// Department-scoped personal data of members, including members who left (ADP plan 5.1), SSO links and security config
			await Delete("DepartmentMemberSensitiveData", "DepartmentMemberEmergencyContacts", "UserExternalIdentityLinks", "DepartmentSecurityPolicies",
				"DepartmentSsoConfigs", "GdprDataExportRequests");

			// Sessions are the sign-in access record: revoke the department's live ones and leave them to the CleanOIDC retention purge
			if (await DepartmentCleanupCommands.ExistsAsync(connection, transaction, type, "UserSessions", ct))
				await connection.ExecuteAsync(new CommandDefinition(
					$"UPDATE {Q("UserSessions")} SET {Q("State")}=@RevokedState, {Q("StateVersion")}={Q("StateVersion")}+1, {Q("RevokedOn")}=@RevokedOn, {Q("RevokedByUserId")}=NULL, {Q("RevocationReason")}=@Reason WHERE {Q("DepartmentId")}=@DepartmentId AND {Q("State")}=@ActiveState",
					new
					{
						DepartmentId = departmentId,
						ActiveState = (int)UserSessionState.Active,
						RevokedState = (int)UserSessionState.Revoked,
						Reason = (int)UserSessionRevocationReason.DepartmentDeleted,
						RevokedOn = type == DatabaseTypes.Postgres ? DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified) : DateTime.UtcNow
					}, transaction, cancellationToken: ct));

			// Every producer's outbox rows (the module cleanups removed their own already), rollups, and unified search
			// projections. SearchIndexStates stays as the marker the global index sweep uses to erase the department's documents
			await Delete("Autofills", "DomainEventOutbox", "ReportingDailyRollup", "SearchProjections", "VoiceTransmissionLogs");
		}

		/// <summary>SQL Server application lock resource and PostgreSQL advisory lock key for the run-card section.</summary>
		internal const string RunCardCleanupLockResource = "Resgrid.DepartmentCleanup.RunCards";
		internal const long RunCardCleanupLockKey = 0x5247_5243_4C45_414E; // "RGRCLEAN"
		/// <summary>How long a cleanup waits for another one's run-card section; under the 30-second command timeout.</summary>
		internal const int RunCardCleanupLockTimeoutMs = 20000;
		internal const string RunCardCleanupBusyMessage = "Department deletion is waiting for another department cleanup to finish with run cards.";

		/// <summary>
		/// Takes the run-card section's transaction-scoped lock (released at commit or rollback). A wait past
		/// <see cref="RunCardCleanupLockTimeoutMs"/> defers the deletion like the other deferrals: nothing is spent, a later pass retries.
		/// </summary>
		private static async Task LockRunCardCleanupAsync(DbConnection connection, DbTransaction transaction, DatabaseTypes type, CancellationToken ct)
		{
			if (type == DatabaseTypes.Postgres)
			{
				for (var waitedMs = 0; ; waitedMs += 250)
				{
					if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT pg_try_advisory_xact_lock(@Key)", new { Key = RunCardCleanupLockKey }, transaction, cancellationToken: ct)))
						return;
					if (waitedMs >= RunCardCleanupLockTimeoutMs)
						throw new DepartmentDeletionDeferredException(RunCardCleanupBusyMessage);
					await Task.Delay(250, ct);
				}
			}

			// sp_getapplock answers 0 or 1 when granted and a negative code on timeout, cancellation or deadlock.
			var result = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
				"DECLARE @Result int; EXEC @Result = sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @TimeoutMs; SELECT @Result;",
				new { Resource = RunCardCleanupLockResource, TimeoutMs = RunCardCleanupLockTimeoutMs }, transaction, cancellationToken: ct));
			if (result < 0)
				throw new DepartmentDeletionDeferredException(RunCardCleanupBusyMessage);
		}
	}
}
