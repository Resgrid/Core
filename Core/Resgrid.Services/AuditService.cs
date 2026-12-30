using System;
using System.Collections.Generic;
using System.Data.SqlTypes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class AuditService : IAuditService
	{
		private readonly IAuditLogsRepository _auditLogsRepository;
		private readonly IUserProfileService _userProfileService;
		private readonly Lazy<IReadinessHistoryProtectionService> _history;

		public AuditService(IAuditLogsRepository auditLogsRepository, IUserProfileService userProfileService, Lazy<IReadinessHistoryProtectionService> history = null)
		{
			_auditLogsRepository = auditLogsRepository;
			_userProfileService = userProfileService;
			_history = history;
		}

		public async Task<AuditLog> SaveAuditLogAsync(AuditLog auditLog, CancellationToken cancellationToken = default(CancellationToken))
		{
			auditLog.LoggedOn = DateTime.UtcNow;
			return await _auditLogsRepository.SaveOrUpdateAsync(auditLog, cancellationToken);
		}

		public async Task<AuditLog> GetAuditLogByIdAsync(int auditLogId)
		{
			return await DisplayAsync(await _auditLogsRepository.GetByIdAsync(auditLogId));
		}

		public async Task<List<AuditLog>> GetAllAuditLogsForDepartmentAsync(int departmentId)
		{
			var logs = await _auditLogsRepository.GetAllByDepartmentIdAsync(departmentId);
			var display = new List<AuditLog>();
			foreach (var log in logs)
				display.Add(await DisplayAsync(log));
			return display;
		}

		public async Task<List<AuditLog>> GetAuditLogsForDepartmentPagedAsync(int departmentId, DateTime startDate, DateTime endDate, AuditLogTypes? logType, int page, int pageSize)
		{
			// Clamp paging so the repository never builds a negative OFFSET or an invalid LIMIT/FETCH.
			var safePage = page < 1 ? 1 : page;
			var safePageSize = pageSize < 1 ? 1 : (pageSize > 1000 ? 1000 : pageSize);

			var (safeStart, safeEnd) = Window(startDate, endDate);

			var logs = await _auditLogsRepository.GetAuditLogsForDepartmentPagedAsync(departmentId, safeStart, safeEnd, (int?)logType, safePage, safePageSize);
			var display = new List<AuditLog>();
			foreach (var log in logs ?? Enumerable.Empty<AuditLog>())
				display.Add(await DisplayAsync(log));
			return display;
		}

		public async Task<int> GetAuditLogsCountForDepartmentAsync(int departmentId, DateTime startDate, DateTime endDate, AuditLogTypes? logType)
		{
			var (safeStart, safeEnd) = Window(startDate, endDate);
			return await _auditLogsRepository.GetAuditLogsCountForDepartmentAsync(departmentId, safeStart, safeEnd, (int?)logType);
		}

		public Task<int> GetMaxAuditLogIdAsync() => _auditLogsRepository.GetMaxAuditLogIdAsync();

		public async Task<List<AuditLog>> GetAuditLogsForDepartmentPagedAsOfAsync(int departmentId, DateTime startDate, DateTime endDate, AuditLogTypes? logType, int maxAuditLogId, int page, int pageSize)
		{
			// The same clamps and window as the live pages.
			var safePage = page < 1 ? 1 : page;
			var safePageSize = pageSize < 1 ? 1 : (pageSize > 1000 ? 1000 : pageSize);
			var (safeStart, safeEnd) = Window(startDate, endDate);

			var logs = await _auditLogsRepository.GetAuditLogsForDepartmentPagedAsOfAsync(departmentId, safeStart, safeEnd, (int?)logType, maxAuditLogId, safePage, safePageSize);
			var display = new List<AuditLog>();
			foreach (var log in logs ?? Enumerable.Empty<AuditLog>())
				display.Add(await DisplayAsync(log));
			return display;
		}

		/// <summary>
		/// Normalizes the time window so callers that leave a bound unset (DateTime.MinValue) don't crash or silently return nothing:
		/// the inclusive start is floored at the SQL datetime minimum, and the exclusive end defaults to "now" when it is unset or
		/// precedes the start. The count and the pages share it, so the total always matches the pages.
		/// </summary>
		private static (DateTime Start, DateTime End) Window(DateTime startDate, DateTime endDate)
		{
			var safeStart = startDate < (DateTime)SqlDateTime.MinValue ? (DateTime)SqlDateTime.MinValue : startDate;
			var safeEnd = (endDate == default(DateTime) || endDate < safeStart) ? DateTime.UtcNow : endDate;
			return (safeStart, safeEnd);
		}

		private Task<AuditLog> DisplayAsync(AuditLog log)
		{
			if (log == null || !ReadinessHistoryFields.IsChecklistAudit(log.LogType)) return Task.FromResult(log);
			var history = _history?.Value ?? throw new InvalidOperationException("Readiness history protection is unavailable.");
			return history.ForDisplayAsync(log.DepartmentId, log, ReadinessHistoryFields.Audits);
		}

		public string GetAuditLogTypeString(AuditLogTypes logType)
		{
			switch (logType)
			{
				case AuditLogTypes.DepartmentConfigurationChanged:
					return "Department Configuration Changed";
				case AuditLogTypes.DepartmentSecurityPolicyChanged:
					return "Security Policy Changed";
				case AuditLogTypes.DepartmentApiKeyCreated:
					return "Department API Key Created";
				case AuditLogTypes.DepartmentApiKeyRevoked:
					return "Department API Key Revoked";
				case AuditLogTypes.DepartmentImportApproved:
					return "Department Import Approved";
				case AuditLogTypes.DepartmentImportCommitted:
					return "Department Import Committed";
				case AuditLogTypes.DepartmentImportRolledBack:
					return "Department Import Rolled Back";
				case AuditLogTypes.DepartmentImportActivated:
					return "Department Import Activated";
				case AuditLogTypes.DepartmentImportInvitationsSent:
					return "Department Import Invitations Sent";
				case AuditLogTypes.DepartmentImportSupportAccessGranted:
					return "Department Import Support Access Granted";
				case AuditLogTypes.DepartmentImportSupportAccessRevoked:
					return "Department Import Support Access Revoked";
				case AuditLogTypes.DepartmentImportStaffValuesViewed:
					return "Department Import Staff Values Viewed";
				case AuditLogTypes.DepartmentImportArtifactDownloaded:
					return "Department Import Artifact Downloaded";
				case AuditLogTypes.DepartmentImportArtifactsPurged:
					return "Department Import Artifacts Purged";
				case AuditLogTypes.IncidentActivationOpened:
					return "Incident Activation Opened";
				case AuditLogTypes.IncidentActivationUpdated:
					return "Incident Activation Updated";
				case AuditLogTypes.IncidentActivationStatusChanged:
					return "Incident Activation Status Changed";
				case AuditLogTypes.IncidentRecordCreated:
					return "Incident Back Office Record Created";
				case AuditLogTypes.IncidentRecordUpdated:
					return "Incident Back Office Record Updated";
				case AuditLogTypes.IncidentRecordDeleted:
					return "Incident Back Office Record Deleted";
				case AuditLogTypes.IncidentStatusTransition:
					return "Incident Back Office Status Transition";
				case AuditLogTypes.IncidentTeamActivated:
					return "Incident Team Activated";
				case AuditLogTypes.IncidentFinancialCommitment:
					return "Incident Financial Commitment";
				case AuditLogTypes.IncidentSelfServiceLinkIssued:
					return "Incident Self-Service Link Issued";
				case AuditLogTypes.IncidentSelfServiceLinkRevoked:
					return "Incident Self-Service Link Revoked";
				case AuditLogTypes.IncidentSelfServiceAccessed:
					return "Incident Self-Service Accessed";
				case AuditLogTypes.CoordinationBoardShared:
					return "Coordination Board Shared";
				case AuditLogTypes.CoordinationBoardShareRevoked:
					return "Coordination Board Share Revoked";
				case AuditLogTypes.CoordinationBoardShareAccessed:
					return "Coordination Board Share Accessed";
				case AuditLogTypes.IncidentProtectedAccessDenied:
					return "Incident Protected Access Denied";
				case AuditLogTypes.IncidentBackOfficeSettingsChanged:
					return "Incident Back Office Settings Changed";
				case AuditLogTypes.RecurringCallCreated:
					return "Recurring Call Created";
				case AuditLogTypes.RecurringCallUpdated:
					return "Recurring Call Updated";
				case AuditLogTypes.RecurringCallPaused:
					return "Recurring Call Paused";
				case AuditLogTypes.RecurringCallResumed:
					return "Recurring Call Resumed";
				case AuditLogTypes.RecurringCallDeleted:
					return "Recurring Call Deleted";
				case AuditLogTypes.RecurringCallOccurrenceSkipped:
					return "Recurring Call Occurrence Skipped";
				case AuditLogTypes.RecurringCallOccurrenceRestored:
					return "Recurring Call Occurrence Restored";
				case AuditLogTypes.RecurringCallOccurrenceCreated:
					return "Recurring Call Occurrence Created";
				case AuditLogTypes.RecurringCallAlertAcknowledged:
					return "Recurring Call Alert Acknowledged";
				case AuditLogTypes.RecurringCallAlertDismissed:
					return "Recurring Call Alert Dismissed";
				case AuditLogTypes.ProtocolCreated:
					return "Protocol Created";
				case AuditLogTypes.ProtocolUpdated:
					return "Protocol Updated";
				case AuditLogTypes.ProtocolDisabled:
					return "Protocol Disabled";
				case AuditLogTypes.ProtocolEnabled:
					return "Protocol Enabled";
				case AuditLogTypes.ProtocolDeleted:
					return "Protocol Deleted";
				case AuditLogTypes.CallProtocolRemoved:
					return "Protocol Removed from Call";
				case AuditLogTypes.TrainingArchived:
					return "Training Archived";
				case AuditLogTypes.TrainingRestored:
					return "Training Restored";
				case AuditLogTypes.TrainingDeleted:
					return "Training Deleted";
				case AuditLogTypes.TrainingCopied:
					return "Training Copied";
				case AuditLogTypes.TrainingAssigneeRemoved:
					return "Training Assignee Removed";
				case AuditLogTypes.TrainingAssignmentExtended:
					return "Training Assignment Extended";
				case AuditLogTypes.TrainingAssignmentExempted:
					return "Training Assignment Exemption Changed";
				case AuditLogTypes.MemberLeavePeriodChanged:
					return "Member Leave Period Changed";
				case AuditLogTypes.SignatureRecorded:
					return "Signature Recorded";
				case AuditLogTypes.SignatureVoided:
					return "Signature Voided";
				case AuditLogTypes.ProtocolVersionSubmitted:
					return "Protocol Version Submitted";
				case AuditLogTypes.ProtocolVersionWithdrawn:
					return "Protocol Version Withdrawn";
				case AuditLogTypes.ProtocolVersionApproved:
					return "Protocol Version Approved";
				case AuditLogTypes.ProtocolVersionRejected:
					return "Protocol Version Rejected";
				case AuditLogTypes.ProtocolVersionPublished:
					return "Protocol Version Published";
				case AuditLogTypes.ProtocolVersionScheduled:
					return "Protocol Version Scheduled";
				case AuditLogTypes.ProtocolRetired:
					return "Protocol Retired";
				case AuditLogTypes.ProtocolReviewRecorded:
					return "Protocol Review Recorded";
				case AuditLogTypes.ProtocolsImported:
					return "Protocols Imported";
				case AuditLogTypes.ProtocolCategoryChanged:
					return "Protocol Category Changed";
				case AuditLogTypes.ProtocolLibrarySettingsChanged:
					return "Protocol Library Settings Changed";
				case AuditLogTypes.LearningRecordVerified:
					return "Training Record Verified";
				case AuditLogTypes.LearningRecordRejected:
					return "Training Record Rejected";
				case AuditLogTypes.LearningRecordVoided:
					return "Training Record Voided";
				case AuditLogTypes.LearningRecordsCategorized:
					return "Training Records Categorized";
				case AuditLogTypes.LearningRecordDuplicateResolved:
					return "Training Record Duplicate Resolved";
				case AuditLogTypes.ExternalTrainingSubmitted:
					return "Outside Training Submitted";
				case AuditLogTypes.TrainingCategoryChanged:
					return "Training Category Changed";
				case AuditLogTypes.CategoryCreditMappingChanged:
					return "Training Credit Mapping Changed";
				case AuditLogTypes.TrainingHistoryApplied:
					return "Training History Applied to Credits";
				case AuditLogTypes.TrainingHistoryBackfillRequested:
					return "Training History Backfill Requested";
				case AuditLogTypes.TrainingHistoryImported:
					return "Training History Imported";
				case AuditLogTypes.TrainingRecordSettingsChanged:
					return "Training Record Settings Changed";
				case AuditLogTypes.LmsSeatsChanged:
					return "LMS Seats Changed";
				case AuditLogTypes.LmsPacksChanged:
					return "LMS Packs Changed";
				case AuditLogTypes.ResponderExposureRecorded:
					return "Exposure Entry Recorded";
				case AuditLogTypes.ResponderExposureUpdated:
					return "Exposure Entry Updated";
				case AuditLogTypes.ResponderExposureConfirmed:
					return "Exposure Entry Confirmed";
				case AuditLogTypes.ResponderExposureDismissed:
					return "Exposure Suggestion Dismissed";
				case AuditLogTypes.ResponderExposureVoided:
					return "Exposure Entry Voided";
				case AuditLogTypes.ResponderExposuresExported:
					return "Exposure Entries Exported";
				case AuditLogTypes.CallExposureFlagChanged:
					return "Call Exposure Flag Changed";
				case AuditLogTypes.ResponderScreeningFlagChanged:
					return "Screening Flag Changed";
				case AuditLogTypes.ResponderFollowUpChanged:
					return "Screening Follow-up Changed";
				case AuditLogTypes.WellnessSettingsChanged:
					return "Wellness Settings Changed";
				case AuditLogTypes.ExposureIncidentReported:
					return "Exposure Case Reported";
				case AuditLogTypes.ExposureIncidentStageChanged:
					return "Exposure Case Stage Changed";
				case AuditLogTypes.ExposureIncidentUpdated:
					return "Exposure Case Updated";
				case AuditLogTypes.ExposureIncidentFollowUpChanged:
					return "Exposure Case Follow-up Changed";
				case AuditLogTypes.MemberInjuryReported:
					return "Injury Reported";
				case AuditLogTypes.MemberInjuryUpdated:
					return "Injury Updated";
				case AuditLogTypes.MemberDutyStatusChanged:
					return "Duty Status Changed";
				case AuditLogTypes.MemberReturnedToDuty:
					return "Returned to Duty";
				case AuditLogTypes.MemberInjuryVoided:
					return "Injury Voided";
				case AuditLogTypes.MedicalClearanceRecorded:
					return "Medical Clearance Recorded";
				case AuditLogTypes.MedicalClearanceVoided:
					return "Medical Clearance Voided";
				case AuditLogTypes.OshaLogExported:
					return "OSHA Log Exported";
				case AuditLogTypes.KnowledgeSettingsChanged:
					return "Knowledge Settings Changed";
				case AuditLogTypes.KnowledgeIndexRebuildRequested:
					return "Knowledge Index Rebuild Requested";
				case AuditLogTypes.KnowledgeGapStatusChanged:
					return "Knowledge Gap Status Changed";
				case AuditLogTypes.SignatureRequestCreated:
					return "Signature Request Created";
				case AuditLogTypes.SignatureRequestResent:
					return "Signature Request Resent";
				case AuditLogTypes.SignatureRequestVoided:
					return "Signature Request Voided";
				case AuditLogTypes.SignatureRequestCompleted:
					return "Signature Request Completed";
				case AuditLogTypes.SignatureRequestDeclined:
					return "Signature Request Declined";
				case AuditLogTypes.SignatureRequestExpired:
					return "Signature Request Expired";
				case AuditLogTypes.ExternalSignatureCaptured:
					return "External Signature Captured";
				case AuditLogTypes.DocumentSealed:
					return "Document Sealed";
				case AuditLogTypes.DocumentSealingFailed:
					return "Document Sealing Failed";
				case AuditLogTypes.ESignAccountChanged:
					return "E-Sign Account Changed";
				case AuditLogTypes.ProtocolDocumentUploaded:
					return "Protocol Document Uploaded";
				case AuditLogTypes.ProtocolDocumentMoved:
					return "Document Moved to Protocols";
				case AuditLogTypes.ProtocolAcknowledged:
					return "Protocol Acknowledged";
				case AuditLogTypes.ProtocolAcknowledgmentSettingsChanged:
					return "Protocol Acknowledgment Settings Changed";
				case AuditLogTypes.ProtocolBulletinIssued:
					return "Priority Bulletin Issued";
				case AuditLogTypes.ProtocolBulletinCountersigned:
					return "Priority Bulletin Countersigned";
				case AuditLogTypes.ProtocolBulletinWithdrawn:
					return "Priority Bulletin Withdrawn";
				case AuditLogTypes.LmsCourseCreated:
					return "Course Created";
				case AuditLogTypes.LmsCourseChanged:
					return "Course Changed";
				case AuditLogTypes.LmsCourseVersionSubmitted:
					return "Course Version Submitted";
				case AuditLogTypes.LmsCourseVersionWithdrawn:
					return "Course Version Withdrawn";
				case AuditLogTypes.LmsCourseVersionApproved:
					return "Course Version Approved";
				case AuditLogTypes.LmsCourseVersionRejected:
					return "Course Version Rejected";
				case AuditLogTypes.LmsCourseVersionPublished:
					return "Course Version Published";
				case AuditLogTypes.LmsCourseRetired:
					return "Course Retired";
				case AuditLogTypes.LmsCourseAssigned:
					return "Course Assigned";
				case AuditLogTypes.LmsEnrollmentWithdrawn:
					return "Course Enrollment Withdrawn";
				case AuditLogTypes.LmsQuestionBankChanged:
					return "Question Bank Changed";
				case AuditLogTypes.LmsAttemptGraded:
					return "Assessment Attempt Graded";
				case AuditLogTypes.LmsMediaUploaded:
					return "Course Video Uploaded";
				case AuditLogTypes.LmsCrewViewingStarted:
					return "Crew Viewing Started";
				case AuditLogTypes.AcademyPathAssigned:
					return "Academy Role Path Assigned";
				case AuditLogTypes.ProtocolContentConverted:
					return "Protocol Content Converted to Blocks";
				case AuditLogTypes.ProtocolTranslationSaved:
					return "Protocol Translation Saved";
				case AuditLogTypes.ProtocolTranslationApproved:
					return "Protocol Translation Approved";
				case AuditLogTypes.ProtocolTranslationWithdrawn:
					return "Protocol Translation Withdrawn";
				case AuditLogTypes.ProtocolBookExported:
					return "Protocol Book Exported";
				case AuditLogTypes.SignatureStepSigned:
					return "Signature Step Signed";
				case AuditLogTypes.SignatureStepDeclined:
					return "Signature Step Declined";
				case AuditLogTypes.ChecklistWitnessSigned:
					return "Checklist Witness Signed";
				case AuditLogTypes.LmsTrainingPlanChanged:
					return "Annual Training Plan Changed";
				case AuditLogTypes.LmsCompetencyFrameworkChanged:
					return "Competency Framework Changed";
				case AuditLogTypes.LmsCompetencyFrameworkImported:
					return "Competency Framework Imported";
				case AuditLogTypes.LmsTrainingRequestSubmitted:
					return "Training Request Submitted";
				case AuditLogTypes.LmsTrainingRequestDecided:
					return "Training Request Decided";
				case AuditLogTypes.LmsTrainingRequestCompleted:
					return "Training Request Completed";
				case AuditLogTypes.LmsReportDefinitionChanged:
					return "Saved Training Report Changed";
				case AuditLogTypes.LmsCertificationCycleRuleChanged:
					return "Certification Cycle Rule Changed";
				case AuditLogTypes.LmsCertificationCycleAutoRenewed:
					return "Certification Cycle Renewed Automatically";
				case AuditLogTypes.LmsProgramSettingsChanged:
					return "Training Program Settings Changed";
				case AuditLogTypes.LearningRequirementCreated:
					return "Learning Requirement Created";
				case AuditLogTypes.LearningRequirementChanged:
					return "Learning Requirement Changed";
				case AuditLogTypes.LearningRequirementDeleted:
					return "Learning Requirement Deleted";
				case AuditLogTypes.LearningRequirementMemberChanged:
					return "Learning Requirement Exemption or Extension";
				case AuditLogTypes.LearningRequirementSettingsChanged:
					return "Learning Requirement Settings Changed";
				case AuditLogTypes.LearningRequirementEnforced:
					return "Training Requirement Enforced";
				case AuditLogTypes.LearningRequirementEnforcementUndone:
					return "Training Requirement Enforcement Undone";
				case AuditLogTypes.LearningRequirementEnforcementRefused:
					return "Training Requirement Enforcement Refused";
				case AuditLogTypes.LmsPathChanged:
					return "Learning Path Changed";
				case AuditLogTypes.LmsPathAssigned:
					return "Learning Path Assigned";
				case AuditLogTypes.LmsPathCompleted:
					return "Learning Path Completed";
				case AuditLogTypes.ApprovalChainChanged:
					return "Approval Chain Changed";
				case AuditLogTypes.ApprovalDelegateChanged:
					return "Approval Delegate Changed";
				case AuditLogTypes.ApprovalSubmitted:
					return "Approval Submitted";
				case AuditLogTypes.ApprovalGranted:
					return "Approval Granted";
				case AuditLogTypes.ApprovalRejected:
					return "Approval Rejected";
				case AuditLogTypes.ApprovalWithdrawn:
					return "Approval Withdrawn";
				case AuditLogTypes.ApprovalEscalated:
					return "Approval Escalated";
				case AuditLogTypes.ApprovalSuperseded:
					return "Approval Superseded";
				case AuditLogTypes.MutualAidAgreementChanged:
					return "Mutual Aid Agreement Changed";
				case AuditLogTypes.ContentSetChanged:
					return "Content Set Changed";
				case AuditLogTypes.ContentSetSubscriptionChanged:
					return "Content Set Subscription Changed";
				case AuditLogTypes.ContentSetUpdateDecided:
					return "Content Set Update Decided";
				case AuditLogTypes.LmsSponsorshipChanged:
					return "LMS Sponsorship Changed";
				case AuditLogTypes.RecordDeploymentPartnerChanged:
					return "Deployment Partner Acceptance Changed";
				case AuditLogTypes.ProtocolLearningSettingsChanged:
					return "Protocol Learning Settings Changed";
				case AuditLogTypes.LmsClassSessionChanged:
					return "Class Session Changed";
				case AuditLogTypes.LmsClassSessionCancelled:
					return "Class Session Cancelled";
				case AuditLogTypes.LmsClassSessionDeleted:
					return "Class Session Deleted";
				case AuditLogTypes.LmsClassRosterChanged:
					return "Class Roster Changed";
				case AuditLogTypes.LmsClassAttendanceChanged:
					return "Class Attendance Changed";
				case AuditLogTypes.LmsClassSignedOff:
					return "Class Signed Off";
				case AuditLogTypes.LmsClassRosterPurged:
					return "Class Roster Purged";
				case AuditLogTypes.LmsLessonPlanChanged:
					return "Lesson Plan Changed";
				case AuditLogTypes.LmsLessonPlanSubmitted:
					return "Lesson Plan Submitted";
				case AuditLogTypes.LmsLessonPlanDecided:
					return "Lesson Plan Approved or Rejected";
				case AuditLogTypes.LmsLessonPlanPublished:
					return "Lesson Plan Published";
				case AuditLogTypes.LmsTrainingResourceChanged:
					return "Training Resource Changed";
				case AuditLogTypes.ProtocolDeterminantOverridden:
					return "Protocol Determinant Overridden";
				case AuditLogTypes.ProtocolCallerInstructionSent:
					return "Protocol Instruction Texted To Caller";
				case AuditLogTypes.ProtocolAiSuggestionConfirmed:
					return "Protocol AI Suggestion Confirmed";
				case AuditLogTypes.LmsSkillSheetChanged:
					return "Skill Sheet Changed";
				case AuditLogTypes.LmsSkillSheetPublished:
					return "Skill Sheet Published";
				case AuditLogTypes.LmsSkillEvaluationStarted:
					return "Skill Evaluation Started";
				case AuditLogTypes.LmsSkillEvaluationSubmitted:
					return "Skill Evaluation Submitted";
				case AuditLogTypes.LmsSkillEvaluationCompleted:
					return "Skill Evaluation Completed";
				case AuditLogTypes.LmsSkillEvaluationSplit:
					return "Skill Evaluation Member Split Out";
				case AuditLogTypes.LmsSkillEvaluationVoided:
					return "Skill Evaluation Voided";
				case AuditLogTypes.LmsTaskBookDefinitionChanged:
					return "Task Book Definition Changed";
				case AuditLogTypes.LmsTaskBookInitiated:
					return "Task Book Initiated";
				case AuditLogTypes.LmsTaskBookCertificationRequested:
					return "Task Book Certification Requested";
				case AuditLogTypes.LmsTaskBookCertified:
					return "Task Book Certified";
				case AuditLogTypes.LmsTaskBookClosed:
					return "Task Book Closed";
				case AuditLogTypes.LmsSkillSettingsChanged:
					return "Skill Notice Settings Changed";
				case AuditLogTypes.DispatchCasesSampled:
					return "Dispatch Cases Sampled";
				case AuditLogTypes.DispatchCaseReviewRemoved:
					return "Dispatch Case Review Removed";
				case AuditLogTypes.DispatchCaseReviewSent:
					return "Dispatch Case Review Sent";
				case AuditLogTypes.DispatchCaseReviewAcknowledged:
					return "Dispatch Case Review Acknowledged";
				case AuditLogTypes.DispatchCaseReviewReplied:
					return "Dispatch Case Review Replied";
				case AuditLogTypes.DispatchCaseRubricSaved:
					return "Dispatch Case Rubric Saved";
				case AuditLogTypes.LmsDataExportRequested:
					return "Training Data Export Requested";
				case AuditLogTypes.LmsDataExportDownloaded:
					return "Training Data Export Downloaded";
				case AuditLogTypes.LmsCeReportingSettingsChanged:
					return "CE Reporting Settings Changed";
				case AuditLogTypes.LmsCeExportDownloaded:
					return "CE File Downloaded";
				case AuditLogTypes.ProtocolPublicLinkCreated:
					return "Protocol Public Page Created";
				case AuditLogTypes.ProtocolPublicLinkRevoked:
					return "Protocol Public Page Revoked";
				case AuditLogTypes.ProtocolTemplateCloned:
					return "Protocol Template Set Cloned";
				case AuditLogTypes.ExchangeListingSubmitted:
					return "Community Exchange Item Submitted";
				case AuditLogTypes.ExchangeListingDecided:
					return "Community Exchange Item Reviewed";
				case AuditLogTypes.ExchangeListingWithdrawn:
					return "Community Exchange Item Withdrawn";
				case AuditLogTypes.ExchangeListingImported:
					return "Community Exchange Item Imported";
				case AuditLogTypes.ExchangeCommentHidden:
					return "Community Exchange Comment Hidden";
				case AuditLogTypes.ProtocolAnalyticsExported:
					return "Protocol Analytics Exported";
				case AuditLogTypes.LmsExternalLearnerInvited:
					return "External Learner Invited";
				case AuditLogTypes.LmsExternalLearnerRegistered:
					return "External Learner Registered";
				case AuditLogTypes.LmsExternalLearnerChanged:
					return "External Learner Changed";
				case AuditLogTypes.LmsExternalLearnerErased:
					return "External Learner Erased";
				case AuditLogTypes.LmsLearnerPortalChanged:
					return "Learner Portal Changed";
				case AuditLogTypes.LmsPublicClassChanged:
					return "Public Class Changed";
				case AuditLogTypes.LmsClassInvoicesRaised:
					return "Class Invoices Raised";
				case AuditLogTypes.LmsCourseDraftedWithAi:
					return "Course Drafted With AI";
				case AuditLogTypes.LmsStarterCourseCloned:
					return "Starter Course Cloned";
				case AuditLogTypes.LmsFlashcardsChanged:
					return "Course Flashcards Changed";
				case AuditLogTypes.LmsContentPackageUploaded:
					return "Content Package Uploaded";
				case AuditLogTypes.LmsContentPackageDeleted:
					return "Content Package Removed";
				case AuditLogTypes.LmsLtiToolChanged:
					return "LTI Tool Changed";
				case AuditLogTypes.LmsLtiPlatformKeyRotated:
					return "LTI Platform Key Rotated";
				case AuditLogTypes.LmsStandardsSettingsChanged:
					return "xAPI Settings Changed";
				case AuditLogTypes.ProtocolFlashcardsChanged:
					return "Protocol Flashcards Changed";
				case AuditLogTypes.ProtocolTrainingDraftedWithAi:
					return "Training Drafted From Protocol With AI";
				case AuditLogTypes.TrainingCompletionRecorded:
					return "Training Completion Recorded";
				case AuditLogTypes.TrainingCompletionRecordVoided:
					return "Recorded Completion Voided";
				case AuditLogTypes.LmsLearnerPreferencesChanged:
					return "Learner E-mail Preferences Changed";
				case AuditLogTypes.CertificationRequirementSetChanged:
					return "Certification Requirement Set Changed";
				case AuditLogTypes.CertificationIssuedByTraining:
					return "Certification Issued By Training";
				case AuditLogTypes.CertificationRolledBackByVoid:
					return "Certification Rolled Back By Void";
				case AuditLogTypes.TrainingSubmissionInfoRequested:
					return "Training Submission More Information Requested";
				case AuditLogTypes.TrainingSubmissionResubmitted:
					return "Training Submission Resubmitted";
				case AuditLogTypes.StepUpPolicyChanged:
					return "Step-Up Policy Changed";
				case AuditLogTypes.StepUpCompleted:
					return "Step-Up Completed";
				case AuditLogTypes.StepUpFailed:
					return "Step-Up Failed";
				case AuditLogTypes.LmsAppLaunchOpened:
					return "LMS Lesson Opened In App";
				case AuditLogTypes.WorkforceProSeatsChanged:
					return "Workforce Pro Seats Changed";
				case AuditLogTypes.WorkforceProPacksChanged:
					return "Workforce Pro Packs Changed";
				case AuditLogTypes.WorkOrderFailureReviewResolved:
					return "Work Order Failure Review Resolved";
				case AuditLogTypes.WorkOrderAssetServiceSetup:
					return "Work Order Asset Service Set Up";
				case AuditLogTypes.FireImpairmentChanged:
					return "Fire Protection Impairment Changed";
				case AuditLogTypes.FireWatchTypeChanged:
					return "Fire Watch Type Changed";
				case AuditLogTypes.FireWatchChanged:
					return "Fire Watch Changed";
				case AuditLogTypes.ReadinessLabelChanged:
					return "Scan Label Changed";
				case AuditLogTypes.AssetLifecycleChanged:
					return "Asset Lifecycle Changed";
				case AuditLogTypes.AssetServiceRecorded:
					return "Asset Service Recorded";
				case AuditLogTypes.DepartmentTaskCategoryChanged:
					return "Task Category Changed";
				case AuditLogTypes.DepartmentTaskReassigned:
					return "Task Reassigned";
				case AuditLogTypes.DepartmentTaskCancelledByManager:
					return "Task Cancelled By Manager";
				case AuditLogTypes.DepartmentTaskReopened:
					return "Task Reopened";
				case AuditLogTypes.WorkforceProStateChanged:
					return "Workforce Pro State Changed";
				case AuditLogTypes.ChecklistReviewPolicyChanged:
					return "Checklist Review Policy Changed";
				case AuditLogTypes.ChecklistReviewApproved:
					return "Checklist Run Approved";
				case AuditLogTypes.ChecklistReviewReturned:
					return "Checklist Run Returned For Correction";
				case AuditLogTypes.ChecklistReviewsBatchAcknowledged:
					return "Checklist Runs Acknowledged";
				case AuditLogTypes.DepartmentTaskRecurrenceChanged:
					return "Recurring Task Changed";
				case AuditLogTypes.DepartmentTaskPromoted:
					return "Task Promoted To Work Order";
				case AuditLogTypes.ShiftLogAnchorChanged:
					return "Shift Log Schedule Changed";
				case AuditLogTypes.ShiftLogFinalized:
					return "Shift Log Finalized";
				case AuditLogTypes.ShiftLogReopened:
					return "Shift Log Reopened";
				case AuditLogTypes.ShiftLogReviewed:
					return "Shift Log Reviewed";
				case AuditLogTypes.PublicConditionsBoardChanged:
					return "Public Conditions Page Changed";
				case AuditLogTypes.TimeOffTypeChanged:
					return "Time Off Type Changed";
				case AuditLogTypes.TimeOffPolicyChanged:
					return "Time Off Policy Changed";
				case AuditLogTypes.TimeOffDecidedOutsideChain:
					return "Time Off Decided Outside Chain";
				case AuditLogTypes.WorkforcePaySetupChanged:
					return "Workforce Pay Setup Changed";
				case AuditLogTypes.WorkforceMemberPayChanged:
					return "Workforce Member Pay Changed";
				case AuditLogTypes.WorkforceTimecardDecided:
					return "Workforce Timecard Decided";
				case AuditLogTypes.WorkforceTimePunchCorrected:
					return "Workforce Time Punch Corrected";
				case AuditLogTypes.WorkforceAccrualAdjusted:
					return "Workforce Accrual Adjusted";
				case AuditLogTypes.WorkforcePayrollExported:
					return "Workforce Payroll Exported";
				case AuditLogTypes.WorkforcePayCodeChanged:
					return "Workforce Pay Code Changed";
				case AuditLogTypes.WorkforcePayPeriodChanged:
					return "Workforce Pay Period Changed";
				case AuditLogTypes.WorkforceWorkPeriodChanged:
					return "Workforce Work Period Changed";
				case AuditLogTypes.WorkforceTimecardLineEdited:
					return "Workforce Timecard Line Edited";
				case AuditLogTypes.WorkforceTimecardApproved:
					return "Workforce Timecard Approved";
				case AuditLogTypes.WorkforceTimecardReturned:
					return "Workforce Timecard Returned";
				case AuditLogTypes.WorkforceTimecardLocked:
					return "Workforce Timecard Locked";
				case AuditLogTypes.WorkforceTimecardReopened:
					return "Workforce Timecard Reopened";
				case AuditLogTypes.WorkforceAccrualProfileChanged:
					return "Workforce Accrual Profile Changed";
				case AuditLogTypes.WorkforceAccrualPayoutPosted:
					return "Workforce Accrual Payout Posted";
				case AuditLogTypes.WorkforceOpeningBalancesImported:
					return "Workforce Opening Balances Imported";
				case AuditLogTypes.WorkforcePayrollExportProfileChanged:
					return "Workforce Payroll Export Profile Changed";
				case AuditLogTypes.WorkforcePayrollExportDownloaded:
					return "Workforce Payroll Export Downloaded";
				case AuditLogTypes.WorkforceSeniorityChanged:
					return "Workforce Seniority Changed";
				case AuditLogTypes.WorkforceBidRoundChanged:
					return "Workforce Bid Round Changed";
				case AuditLogTypes.WorkforceBidRoundOpened:
					return "Workforce Bid Round Opened";
				case AuditLogTypes.WorkforceBidRoundClosed:
					return "Workforce Bid Round Closed";
				case AuditLogTypes.WorkforceBidPickOverridden:
					return "Workforce Bid Pick Overridden";
				case AuditLogTypes.ActivityPointsProgramChanged:
					return "Activity Points Program Changed";
				case AuditLogTypes.ActivityPointsManualCredit:
					return "Activity Points Manual Credit";
				case AuditLogTypes.ActivityPointsCorrectionDecided:
					return "Activity Points Correction Decided";
				case AuditLogTypes.ShiftPackSettingsChanged:
					return "Shift Pack Settings Changed";
				case AuditLogTypes.LaborBudgetChanged:
					return "Labor Budget Changed";
				case AuditLogTypes.LaborReportExported:
					return "Labor Report Exported";
				case AuditLogTypes.LaborFundingSourceChanged:
					return "Labor Funding Source Changed";
				case AuditLogTypes.LaborFundingTagsChanged:
					return "Labor Funding Tags Changed";
				case AuditLogTypes.LaborSavedReportChanged:
					return "Labor Saved Report Changed";
				case AuditLogTypes.CallbackListChanged:
					return "Callback List Changed";
				case AuditLogTypes.CallbackListReset:
					return "Callback List Reset";
				case AuditLogTypes.CallbackChargeCorrected:
					return "Callback Charge Corrected";
				case AuditLogTypes.ForcedHireAssigned:
					return "Forced Hire Assigned";
				case AuditLogTypes.CallbackOrderOverridden:
					return "Callback Order Overridden";
				case AuditLogTypes.AnnouncementPublished:
					return "Announcement Published";
				case AuditLogTypes.AnnouncementEdited:
					return "Announcement Edited";
				case AuditLogTypes.AnnouncementWithdrawn:
					return "Announcement Withdrawn";
				case AuditLogTypes.IntakeChannelCreated:
					return "Intake Channel Created";
				case AuditLogTypes.IntakeChannelUpdated:
					return "Intake Channel Updated";
				case AuditLogTypes.IntakeChannelDeleted:
					return "Intake Channel Deleted";
				case AuditLogTypes.DedicatedNumberProvisioned:
					return "Private Inbound Dispatch Number Provisioned";
				case AuditLogTypes.DedicatedNumberUpdated:
					return "Private Inbound Dispatch Number Updated";
				case AuditLogTypes.DedicatedNumberReleased:
					return "Private Inbound Dispatch Number Released";
				case AuditLogTypes.ShiftTradeLedgerAdjusted:
					return "Shift Trade Ledger Adjusted";
				case AuditLogTypes.ShiftTradeRulesChanged:
					return "Shift Trade Rules Changed";
				case AuditLogTypes.ShiftTimesChanged:
					return "Shift Times Changed";
				case AuditLogTypes.ShiftRosterPolicyChanged:
					return "Shift Roster Settings Changed";
				case AuditLogTypes.ShiftPatternChanged:
					return "Rotation Pattern Changed";
				case AuditLogTypes.ShiftPatternRegenerated:
					return "Shift Rotation Applied";
				case AuditLogTypes.ShiftDayExceptionChanged:
					return "Rotation Day Exception Changed";
				case AuditLogTypes.ReliefRuleChanged:
					return "Relief Rule Changed";
				case AuditLogTypes.ShiftPositionChanged:
					return "Shift Position Changed";
				case AuditLogTypes.RoleCoverageChanged:
					return "Role Coverage Changed";
				case AuditLogTypes.SeatQualificationModeChanged:
					return "Seat Qualification Mode Changed";
				case AuditLogTypes.SeatQualificationOverridden:
					return "Seat Qualification Overridden";
				case AuditLogTypes.MemberLaborClassChanged:
					return "Member Labor Class Changed";
				case AuditLogTypes.AvailabilitySetBySupervisor:
					return "Availability Set By Supervisor";
				case AuditLogTypes.ShiftSegmentAdjusted:
					return "Shift Segment Adjusted";
				case AuditLogTypes.LaborRuleSetActivated:
					return "Labor Rule Set Activated";
				case AuditLogTypes.LaborRuleSetChanged:
					return "Labor Rule Set Changed";
				case AuditLogTypes.LaborRuleOverridden:
					return "Labor Rule Overridden";
				case AuditLogTypes.WorkingTimeOptOutRecorded:
					return "Working Time Opt-Out Recorded";
				case AuditLogTypes.WorkingTimeOptOutWithdrawn:
					return "Working Time Opt-Out Withdrawn";
				case AuditLogTypes.VacancyCreatedManually:
					return "Vacancy Created Manually";
				case AuditLogTypes.VacancyCancelled:
					return "Vacancy Cancelled";
				case AuditLogTypes.VacancyFilledManually:
					return "Vacancy Filled Manually";
				case AuditLogTypes.CampaignStarted:
					return "Callback Campaign Started";
				case AuditLogTypes.CampaignStopped:
					return "Callback Campaign Stopped";
				case AuditLogTypes.RecallStarted:
					return "Recall Started";
				case AuditLogTypes.RecallClosed:
					return "Recall Closed";
				case AuditLogTypes.VacancyDeliveryPolicyChanged:
					return "Vacancy Delivery Policy Changed";
				case AuditLogTypes.ShiftCalendarFeedTokenChanged:
					return "Shift Calendar Feed Token Changed";
				case AuditLogTypes.ShiftNotificationPolicyChanged:
					return "Shift Notification Policy Changed";
				case AuditLogTypes.ShiftDispatchKillSwitchChanged:
					return "Shift Dispatch Setting Changed";
				case AuditLogTypes.ShiftTemplateChanged:
					return "Shift Template Changed";
				case AuditLogTypes.ShiftBulkChangeApplied:
					return "Shift Bulk Change Applied";
				case AuditLogTypes.RosterShareLinkCreated:
					return "Roster Share Link Created";
				case AuditLogTypes.RosterShareLinkRevoked:
					return "Roster Share Link Revoked";
				case AuditLogTypes.StationDisplayChanged:
					return "Station Display Changed";
				case AuditLogTypes.AdminAssistReviewChanged:
					return "Admin Assist Review Changed";
				case AuditLogTypes.DepartmentSettingsChanged:
					return "Department Settings Changed";
				case AuditLogTypes.UserAdded:
					return "User Added";
				case AuditLogTypes.UserRemoved:
					return "User Removed";
				case AuditLogTypes.GroupAdded:
					return "Group Added";
				case AuditLogTypes.GroupRemoved:
					return "Group Removed";
				case AuditLogTypes.GroupChanged:
					return "Group Changed";
				case AuditLogTypes.UnitAdded:
					return "Unit Added";
				case AuditLogTypes.UnitRemoved:
					return "Unit Removed";
				case AuditLogTypes.UnitChanged:
					return "Unit Changed";
				case AuditLogTypes.ProfileUpdated:
					return "Profile Updated";
				case AuditLogTypes.PermissionsChanged:
					return "Permissions Changed";
				case AuditLogTypes.WorkflowAdded:
					return "Workflow Created";
				case AuditLogTypes.WorkflowEdited:
					return "Workflow Updated";
				case AuditLogTypes.WorkflowDeleted:
					return "Workflow Deleted";
				case AuditLogTypes.WorkflowStepAdded:
					return "Workflow Step Added";
				case AuditLogTypes.WorkflowStepEdited:
					return "Workflow Step Updated";
				case AuditLogTypes.WorkflowStepDeleted:
					return "Workflow Step Deleted";
				case AuditLogTypes.WorkflowCredentialAdded:
					return "Workflow Credential Added";
				case AuditLogTypes.WorkflowCredentialEdited:
					return "Workflow Credential Updated";
				case AuditLogTypes.WorkflowCredentialDeleted:
					return "Workflow Credential Deleted";
				case AuditLogTypes.ContactVerificationCodeSent:
					return "Contact Verification Code Sent";
				case AuditLogTypes.ContactVerificationConfirmed:
					return "Contact Verification Confirmed";
				case AuditLogTypes.ContactVerificationFailed:
					return "Contact Verification Failed";
				// Two-factor authentication
				case AuditLogTypes.TwoFactorEnabled:
					return "Two-Factor Enabled";
				case AuditLogTypes.TwoFactorDisabled:
					return "Two-Factor Disabled";
				case AuditLogTypes.TwoFactorLoginVerified:
					return "Two-Factor Login Verified";
				case AuditLogTypes.TwoFactorRecoveryCodeUsed:
					return "Two-Factor Recovery Code Used";
				case AuditLogTypes.TwoFactorStepUpVerified:
					return "Two-Factor Step-Up Verified";
				case AuditLogTypes.PasswordResetByAdministrator:
					return "Password Reset by Administrator";
				// SSO / SAML / OIDC
				case AuditLogTypes.SsoConfigCreated:
					return "SSO Config Created";
				case AuditLogTypes.SsoConfigUpdated:
					return "SSO Config Updated";
				case AuditLogTypes.SsoConfigDeleted:
					return "SSO Config Deleted";
				case AuditLogTypes.SsoLoginSucceeded:
					return "SSO Login Succeeded";
				case AuditLogTypes.SsoLoginFailed:
					return "SSO Login Failed";
				case AuditLogTypes.SsoUserProvisioned:
					return "SSO User Provisioned";
				// SCIM 2.0
				case AuditLogTypes.ScimUserCreated:
					return "SCIM User Created";
				case AuditLogTypes.ScimUserUpdated:
					return "SCIM User Updated";
				case AuditLogTypes.ScimUserDeactivated:
					return "SCIM User Deactivated";
				case AuditLogTypes.ScimUserDeleted:
					return "SCIM User Deleted";
				case AuditLogTypes.ScimAuthFailed:
					return "SCIM Auth Failed";
				case AuditLogTypes.ScimUserReactivated:
					return "SCIM User Reactivated";
				case AuditLogTypes.ScimGroupListed:
					return "SCIM Group Listed";
				case AuditLogTypes.ScimUserListed:
					return "SCIM User Listed";
				case AuditLogTypes.ScimUserRetrieved:
					return "SCIM User Retrieved";
				// SCIM bearer token lifecycle
				case AuditLogTypes.ScimBearerTokenProvisioned:
					return "SCIM Bearer Token Provisioned";
				case AuditLogTypes.ScimBearerTokenRotated:
					return "SCIM Bearer Token Rotated";
				// User Defined Fields
				case AuditLogTypes.UdfDefinitionCreated:
					return "UDF Definition Created";
				case AuditLogTypes.UdfDefinitionUpdated:
					return "UDF Definition Updated";
				case AuditLogTypes.UdfDefinitionDeleted:
					return "UDF Definition Deleted";
				case AuditLogTypes.UdfFieldAdded:
					return "UDF Field Added";
				case AuditLogTypes.UdfFieldUpdated:
					return "UDF Field Updated";
				case AuditLogTypes.UdfFieldRemoved:
					return "UDF Field Removed";
				case AuditLogTypes.UdfFieldValueSaved:
					return "UDF Field Values Saved";
				// Calendar Check-In Attendance
				case AuditLogTypes.CalendarCheckInPerformed:
					return "Calendar Event Check-In";
				case AuditLogTypes.CalendarCheckOutPerformed:
					return "Calendar Event Check-Out";
				case AuditLogTypes.CalendarCheckInUpdated:
					return "Calendar Check-In Times Updated";
				case AuditLogTypes.CalendarCheckInDeleted:
					return "Calendar Check-In Deleted";
				case AuditLogTypes.CalendarAdminCheckInPerformed:
					return "Admin Calendar Check-In";
				case AuditLogTypes.UnitTrackingDeviceCreated:
					return "Unit Tracking Device Created";
				case AuditLogTypes.UnitTrackingDeviceUpdated:
					return "Unit Tracking Device Updated";
				case AuditLogTypes.UnitTrackingDeviceDisabled:
					return "Unit Tracking Device Disabled";
				case AuditLogTypes.UnitTrackingDeviceDeleted:
					return "Unit Tracking Device Deleted";
				case AuditLogTypes.UnitTrackingCredentialCreated:
					return "Unit Tracking Credential Created";
				case AuditLogTypes.UnitTrackingCredentialRotated:
					return "Unit Tracking Credential Rotated";
			case AuditLogTypes.UnitTrackingCredentialRevoked:
				return "Unit Tracking Credential Revoked";
			case AuditLogTypes.DeleteDepartmentRequested:
				return "Department Deletion Requested";
			case AuditLogTypes.DeleteDepartmentRequestedCancelled:
				return "Department Deletion Request Cancelled";
			case AuditLogTypes.DeleteDepartmentRequestExecuted:
				return "Department Deletion Executed";
			case AuditLogTypes.ChatMessageDeletedByModerator:
				return "Chat Message Deleted by Moderator";
			case AuditLogTypes.ChatUserMuted:
				return "Chat User Muted";
			case AuditLogTypes.ChatUserUnmuted:
				return "Chat User Unmuted";
			case AuditLogTypes.ChatUserBanned:
				return "Chat User Banned";
			case AuditLogTypes.ChatUserUnbanned:
				return "Chat User Unbanned";
			case AuditLogTypes.ChatChannelLocked:
				return "Chat Channel Locked";
			case AuditLogTypes.ChatChannelUnlocked:
				return "Chat Channel Unlocked";
			case AuditLogTypes.ChatChannelArchived:
				return "Chat Channel Archived";
			case AuditLogTypes.ChatFlagResolved:
				return "Chat Flag Resolved";
			case AuditLogTypes.ChatSettingsChanged:
				return "Chat Settings Changed";
			case AuditLogTypes.ChatExportRequested:
				return "Chat Export Requested";
			case AuditLogTypes.ChatExportDownloaded:
				return "Chat Export Downloaded";
			case AuditLogTypes.ModerationReportSubmitted:
				return "Moderation Report Submitted";
			case AuditLogTypes.ModerationRequestReopened:
				return "Moderation Request Reopened";
			case AuditLogTypes.ModerationRequestCompleted:
				return "Moderation Request Completed";
			case AuditLogTypes.ModerationEvidenceDownloaded:
				return "Moderation Evidence Downloaded";
			case AuditLogTypes.UserReactivated:
				return "User Reactivated";
			// These types used to fall through to "Unknown (...)". The same English names are the
			// AuditLogType* entries in Security.en.resx; AuditServiceTypeNameTests keeps the two in step.
			case AuditLogTypes.SubscriptionUpdated:
				return "Subscription Updated";
			case AuditLogTypes.SubscriptionCreated:
				return "Subscription Created";
			case AuditLogTypes.SubscriptionCancelled:
				return "Subscription Cancelled";
			case AuditLogTypes.SubscriptionBillingInfoUpdated:
				return "Subscription Billing Info Updated";
			case AuditLogTypes.CallReactivated:
				return "Call Reactivated";
			case AuditLogTypes.UserAccountDeleted:
				return "User Account Deleted";
			case AuditLogTypes.AddonSubscriptionModified:
				return "Add-on Subscription Modified";
			case AuditLogTypes.DeleteStaticShift:
				return "Static Shift Deleted";
			case AuditLogTypes.UpdateStaticShift:
				return "Static Shift Updated";
			case AuditLogTypes.CustomStatusAdded:
				return "Custom Status Added";
			case AuditLogTypes.CustomStatusRemoved:
				return "Custom Status Removed";
			case AuditLogTypes.CustomStatusUpdated:
				return "Custom Status Updated";
			case AuditLogTypes.CustomStatusDetailUpdated:
				return "Custom Status Detail Updated";
			case AuditLogTypes.CallTypeAdded:
				return "Call Type Added";
			case AuditLogTypes.CallTypeEdited:
				return "Call Type Edited";
			case AuditLogTypes.CallTypeRemoved:
				return "Call Type Removed";
			case AuditLogTypes.CallPriorityAdded:
				return "Call Priority Added";
			case AuditLogTypes.CallPriorityEdited:
				return "Call Priority Edited";
			case AuditLogTypes.CallPriorityRemoved:
				return "Call Priority Removed";
			case AuditLogTypes.UnitTypeAdded:
				return "Unit Type Added";
			case AuditLogTypes.UnitTypeEdited:
				return "Unit Type Edited";
			case AuditLogTypes.UnitTypeRemoved:
				return "Unit Type Removed";
			case AuditLogTypes.CertificationTypeAdded:
				return "Certification Type Added";
			case AuditLogTypes.CertificationTypeEdited:
				return "Certification Type Edited";
			case AuditLogTypes.CertificationTypeRemoved:
				return "Certification Type Removed";
			case AuditLogTypes.DocumentCategoryAdded:
				return "Document Category Added";
			case AuditLogTypes.DocumentCategoryEdited:
				return "Document Category Edited";
			case AuditLogTypes.DocumentCategoryRemoved:
				return "Document Category Removed";
			case AuditLogTypes.DocumentAdded:
				return "Document Added";
			case AuditLogTypes.DocumentEdited:
				return "Document Edited";
			case AuditLogTypes.DocumentRemoved:
				return "Document Removed";
			case AuditLogTypes.NoteCategoryAdded:
				return "Note Category Added";
			case AuditLogTypes.NoteCategoryEdited:
				return "Note Category Edited";
			case AuditLogTypes.NoteCategoryRemoved:
				return "Note Category Removed";
			case AuditLogTypes.NoteAdded:
				return "Note Added";
			case AuditLogTypes.NoteEdited:
				return "Note Edited";
			case AuditLogTypes.NoteRemoved:
				return "Note Removed";
			case AuditLogTypes.ContactAdded:
				return "Contact Added";
			case AuditLogTypes.ContactEdited:
				return "Contact Edited";
			case AuditLogTypes.ContactRemoved:
				return "Contact Removed";
			case AuditLogTypes.ContactCategoryAdded:
				return "Contact Category Added";
			case AuditLogTypes.ContactCategoryEdited:
				return "Contact Category Edited";
			case AuditLogTypes.ContactCategoryRemoved:
				return "Contact Category Removed";
			case AuditLogTypes.ContactNoteTypeAdded:
				return "Contact Note Type Added";
			case AuditLogTypes.ContactNoteTypeEdited:
				return "Contact Note Type Edited";
			case AuditLogTypes.ContactNoteTypeRemoved:
				return "Contact Note Type Removed";
			case AuditLogTypes.RouteCreated:
				return "Route Created";
			case AuditLogTypes.RouteUpdated:
				return "Route Updated";
			case AuditLogTypes.RouteDeleted:
				return "Route Deleted";
			case AuditLogTypes.RouteStarted:
				return "Route Started";
			case AuditLogTypes.RouteCompleted:
				return "Route Completed";
			case AuditLogTypes.RouteCancelled:
				return "Route Cancelled";
			case AuditLogTypes.RoutePaused:
				return "Route Paused";
			case AuditLogTypes.RouteResumed:
				return "Route Resumed";
			case AuditLogTypes.RouteStopCheckedIn:
				return "Route Stop Checked In";
			case AuditLogTypes.RouteStopCheckedOut:
				return "Route Stop Checked Out";
			case AuditLogTypes.RouteStopSkipped:
				return "Route Stop Skipped";
			case AuditLogTypes.RouteDeviationDetected:
				return "Route Deviation Detected";
			case AuditLogTypes.RouteDeviationAcknowledged:
				return "Route Deviation Acknowledged";
			case AuditLogTypes.CheckInTimerConfigCreated:
				return "Check-In Timer Configuration Created";
			case AuditLogTypes.CheckInTimerConfigUpdated:
				return "Check-In Timer Configuration Updated";
			case AuditLogTypes.CheckInTimerConfigDeleted:
				return "Check-In Timer Configuration Deleted";
			case AuditLogTypes.CheckInTimerOverrideCreated:
				return "Check-In Timer Override Created";
			case AuditLogTypes.CheckInTimerOverrideUpdated:
				return "Check-In Timer Override Updated";
			case AuditLogTypes.CheckInTimerOverrideDeleted:
				return "Check-In Timer Override Deleted";
			case AuditLogTypes.CheckInPerformed:
				return "Check-In Performed";
			case AuditLogTypes.CheckInTimerEnabledOnCall:
				return "Check-In Timer Enabled on Call";
			case AuditLogTypes.CheckInTimerDisabledOnCall:
				return "Check-In Timer Disabled on Call";
			case AuditLogTypes.LogCreated:
				return "Log Created";
			case AuditLogTypes.LogDeleted:
				return "Log Deleted";
			case AuditLogTypes.CommunicationTestCreated:
				return "Communication Test Created";
			case AuditLogTypes.CommunicationTestUpdated:
				return "Communication Test Updated";
			case AuditLogTypes.CommunicationTestDeleted:
				return "Communication Test Deleted";
			case AuditLogTypes.CommunicationTestRunStarted:
				return "Communication Test Run Started";
			case AuditLogTypes.WeatherAlertSourceCreated:
				return "Weather Alert Source Created";
			case AuditLogTypes.WeatherAlertSourceUpdated:
				return "Weather Alert Source Updated";
			case AuditLogTypes.WeatherAlertSourceDeleted:
				return "Weather Alert Source Deleted";
			case AuditLogTypes.WeatherAlertSourceEnabled:
				return "Weather Alert Source Enabled";
			case AuditLogTypes.WeatherAlertSourceDisabled:
				return "Weather Alert Source Disabled";
			case AuditLogTypes.WeatherAlertZoneCreated:
				return "Weather Alert Zone Created";
			case AuditLogTypes.WeatherAlertZoneUpdated:
				return "Weather Alert Zone Updated";
			case AuditLogTypes.WeatherAlertZoneDeleted:
				return "Weather Alert Zone Deleted";
			case AuditLogTypes.WeatherAlertZoneEnabled:
				return "Weather Alert Zone Enabled";
			case AuditLogTypes.WeatherAlertZoneDisabled:
				return "Weather Alert Zone Disabled";
			case AuditLogTypes.WeatherAlertSettingsChanged:
				return "Weather Alert Settings Changed";
			case AuditLogTypes.FeatureFlagChanged:
				return "Feature Flag Changed";
			case AuditLogTypes.FeatureFlagOverrideChanged:
				return "Feature Flag Override Changed";
			case AuditLogTypes.UserAuthenticationSessionsRevoked:
				return "User Sign-In Sessions Revoked";
			case AuditLogTypes.DataProtectionStepUpExemptionsChanged:
				return "Data Protection Step-Up Exemptions Changed";
			case AuditLogTypes.ContactPreplanAdded:
				return "Contact Pre-Plan Added";
			case AuditLogTypes.ContactPreplanUpdated:
				return "Contact Pre-Plan Updated";
			case AuditLogTypes.ContactPreplanRemoved:
				return "Contact Pre-Plan Removed";
			case AuditLogTypes.ContactAttachmentAdded:
				return "Contact Attachment Added";
			case AuditLogTypes.ContactAttachmentRemoved:
				return "Contact Attachment Removed";
			case AuditLogTypes.ChecklistDefinitionAdded:
				return "Checklist Definition Added";
			case AuditLogTypes.ChecklistDefinitionUpdated:
				return "Checklist Definition Updated";
			case AuditLogTypes.ChecklistDefinitionPublished:
				return "Checklist Definition Published";
			case AuditLogTypes.ChecklistDefinitionRetired:
				return "Checklist Definition Retired";
			case AuditLogTypes.ChecklistDefinitionRemoved:
				return "Checklist Definition Removed";
			case AuditLogTypes.ChecklistCompletionStarted:
				return "Checklist Completion Started";
			case AuditLogTypes.ChecklistProgressSaved:
				return "Checklist Progress Saved";
			case AuditLogTypes.ChecklistCompletionSubmitted:
				return "Checklist Completion Submitted";
			case AuditLogTypes.ChecklistWitnessAttested:
				return "Checklist Witness Attested";
			case AuditLogTypes.ChecklistFileAdded:
				return "Checklist File Added";
			case AuditLogTypes.ChecklistFileRemoved:
				return "Checklist File Removed";
			case AuditLogTypes.ChecklistScheduleAdded:
				return "Checklist Schedule Added";
			case AuditLogTypes.ChecklistScheduleUpdated:
				return "Checklist Schedule Updated";
			case AuditLogTypes.ChecklistOccurrenceMissed:
				return "Checklist Occurrence Missed";
			case AuditLogTypes.ChecklistOccurrenceSkipped:
				return "Checklist Occurrence Skipped";
			case AuditLogTypes.ChecklistReminderSettingsUpdated:
				return "Checklist Reminder Settings Updated";
			case AuditLogTypes.WorkOrderChanged:
				return "Work Order Changed";
			case AuditLogTypes.InventoryChanged:
				return "Inventory Changed";
			case AuditLogTypes.BillingProfileChanged:
				return "Billing Profile Changed";
			case AuditLogTypes.RateCardChanged:
				return "Rate Card Changed";
			case AuditLogTypes.InvoiceCreated:
				return "Invoice Created";
			case AuditLogTypes.InvoiceUpdated:
				return "Invoice Updated";
			case AuditLogTypes.InvoiceSent:
				return "Invoice Sent";
			case AuditLogTypes.InvoiceVoided:
				return "Invoice Voided";
			case AuditLogTypes.InvoicePaymentRecorded:
				return "Invoice Payment Recorded";
			case AuditLogTypes.DepartmentBillingIdentityChanged:
				return "Department Billing Identity Changed";
			case AuditLogTypes.PaymentConnectionConnected:
				return "Payment Connection Connected";
			case AuditLogTypes.PaymentConnectionDisconnected:
				return "Payment Connection Disconnected";
			case AuditLogTypes.PaymentConnectionRevoked:
				return "Payment Connection Revoked";
			case AuditLogTypes.PaymentConnectionActionRequired:
				return "Payment Connection Action Required";
			case AuditLogTypes.InvoicePaymentRequestCreated:
				return "Invoice Payment Request Created";
			case AuditLogTypes.InvoicePaymentRefunded:
				return "Invoice Payment Refunded";
			case AuditLogTypes.InvoicePaymentDisputed:
				return "Invoice Payment Disputed";
			case AuditLogTypes.PaymentWebhookRejected:
				return "Payment Webhook Rejected";
			case AuditLogTypes.InvoicePaymentRequestFailed:
				return "Invoice Payment Request Failed";
			case AuditLogTypes.InvoicePaymentRequestExpired:
				return "Invoice Payment Request Expired";
			case AuditLogTypes.CertificationAdded:
				return "Certification Added";
			case AuditLogTypes.CertificationUpdated:
				return "Certification Updated";
			case AuditLogTypes.CertificationRemoved:
				return "Certification Removed";
			case AuditLogTypes.CertificationStatusChanged:
				return "Certification Status Changed";
			case AuditLogTypes.CertificationVerified:
				return "Certification Verified";
			case AuditLogTypes.CertificationCreditAdded:
				return "Certification Credit Added";
			case AuditLogTypes.CertificationCreditRemoved:
				return "Certification Credit Removed";
			case AuditLogTypes.RoleCertificationRequirementChanged:
				return "Role Certification Requirement Changed";
			case AuditLogTypes.DepartmentCertificationSettingsChanged:
				return "Department Certification Settings Changed";
			case AuditLogTypes.RoleMemberAdded:
				return "Role Member Added";
			case AuditLogTypes.RoleMemberRemoved:
				return "Role Member Removed";
			case AuditLogTypes.RoleMemberRemovedByCertification:
				return "Role Member Removed by Certification";
			case AuditLogTypes.UnitCertificationAdded:
				return "Unit Certification Added";
			case AuditLogTypes.UnitCertificationUpdated:
				return "Unit Certification Updated";
			case AuditLogTypes.UnitCertificationRemoved:
				return "Unit Certification Removed";
			case AuditLogTypes.UnitCertificationStatusChanged:
				return "Unit Certification Status Changed";
			case AuditLogTypes.DeploymentCreated:
				return "Deployment Created";
			case AuditLogTypes.DeploymentUpdated:
				return "Deployment Updated";
			case AuditLogTypes.DeploymentStatusChanged:
				return "Deployment Status Changed";
			case AuditLogTypes.DeploymentRosterChanged:
				return "Deployment Roster Changed";
			case AuditLogTypes.DeploymentEquipmentChanged:
				return "Deployment Equipment Changed";
			case AuditLogTypes.DeploymentAttachmentAdded:
				return "Deployment Attachment Added";
			case AuditLogTypes.DeploymentAttachmentRemoved:
				return "Deployment Attachment Removed";
			case AuditLogTypes.TimeReportCreated:
				return "Time Report Created";
			case AuditLogTypes.TimeReportUpdated:
				return "Time Report Updated";
			case AuditLogTypes.TimeReportSubmitted:
				return "Time Report Submitted";
			case AuditLogTypes.TimeReportApproved:
				return "Time Report Approved";
			case AuditLogTypes.TimeReportVoided:
				return "Time Report Voided";
			case AuditLogTypes.DeploymentExpenseAdded:
				return "Deployment Expense Added";
			case AuditLogTypes.DeploymentExpenseUpdated:
				return "Deployment Expense Updated";
			case AuditLogTypes.DeploymentExpenseRemoved:
				return "Deployment Expense Removed";
			case AuditLogTypes.RateScheduleCreated:
				return "Rate Schedule Created";
			case AuditLogTypes.RateScheduleUpdated:
				return "Rate Schedule Updated";
			case AuditLogTypes.RateScheduleDeleted:
				return "Rate Schedule Deleted";
			case AuditLogTypes.RateScheduleEntryChanged:
				return "Rate Schedule Entry Changed";
			case AuditLogTypes.RatePremiumChanged:
				return "Rate Premium Changed";
			case AuditLogTypes.ServiceContractCreated:
				return "Service Contract Created";
			case AuditLogTypes.ServiceContractUpdated:
				return "Service Contract Updated";
			case AuditLogTypes.ServiceContractStatusChanged:
				return "Service Contract Status Changed";
			case AuditLogTypes.ServiceContractDeleted:
				return "Service Contract Deleted";
			case AuditLogTypes.ComplianceDocumentAdded:
				return "Compliance Document Added";
			case AuditLogTypes.ComplianceDocumentUpdated:
				return "Compliance Document Updated";
			case AuditLogTypes.ComplianceDocumentRemoved:
				return "Compliance Document Removed";
			case AuditLogTypes.BidCreated:
				return "Bid Created";
			case AuditLogTypes.BidUpdated:
				return "Bid Updated";
			case AuditLogTypes.BidSent:
				return "Bid Sent";
			case AuditLogTypes.BidAccepted:
				return "Bid Accepted";
			case AuditLogTypes.BidDeclined:
				return "Bid Declined";
			case AuditLogTypes.BidWithdrawn:
				return "Bid Withdrawn";
			case AuditLogTypes.BidExpired:
				return "Bid Expired";
			case AuditLogTypes.BidConverted:
				return "Bid Converted";
			case AuditLogTypes.BidDeleted:
				return "Bid Deleted";
			case AuditLogTypes.TimeReportBilled:
				return "Time Report Billed";
			case AuditLogTypes.DeploymentInvoiceGenerated:
				return "Deployment Invoice Generated";
			case AuditLogTypes.CalOesMarsAgencyProfileChanged:
				return "Cal OES MARS Agency Profile Changed";
			case AuditLogTypes.CalOesMarsResourceProfileChanged:
				return "Cal OES MARS Resource Profile Changed";
			case AuditLogTypes.CalOesMarsRateProfileChanged:
				return "Cal OES MARS Rate Profile Changed";
			case AuditLogTypes.CalOesMarsRateDraftBuilt:
				return "Cal OES MARS Rate Draft Built";
			case AuditLogTypes.CalOesMarsRateReviewed:
				return "Cal OES MARS Rate Reviewed";
			case AuditLogTypes.CalOesMarsAgreementChanged:
				return "Cal OES MARS Agreement Changed";
			case AuditLogTypes.CalOesMarsAgreementObserved:
				return "Cal OES MARS Agreement Observed";
			case AuditLogTypes.CalOesMarsWorkItemPrepared:
				return "Cal OES MARS Work Item Prepared";
			case AuditLogTypes.CalOesMarsWorkItemValidated:
				return "Cal OES MARS Work Item Validated";
			case AuditLogTypes.CalOesMarsReimbursementCalculated:
				return "Cal OES MARS Reimbursement Calculated";
			case AuditLogTypes.CalOesMarsWorkItemOpenedForHandoff:
				return "Cal OES MARS Work Item Opened for Handoff";
			case AuditLogTypes.CalOesMarsExternalStatusObserved:
				return "Cal OES MARS External Status Observed";
			case AuditLogTypes.CalOesMarsInvoiceApproved:
				return "Cal OES MARS Invoice Approved";
			case AuditLogTypes.CalOesMarsInvoiceRejected:
				return "Cal OES MARS Invoice Rejected";
			case AuditLogTypes.CalOesMarsPaymentReconciled:
				return "Cal OES MARS Payment Reconciled";
			case AuditLogTypes.CalOesMarsWorkItemDeleted:
				return "Cal OES MARS Work Item Deleted";
			case AuditLogTypes.WorkforceEmployerProfileChanged:
				return "Employer Profile Changed";
			case AuditLogTypes.WorkforceEstablishmentChanged:
				return "Establishment Changed";
			case AuditLogTypes.WorkforceEmploymentChanged:
				return "Employment Changed";
			case AuditLogTypes.WorkforceCompensationChanged:
				return "Compensation Changed";
			case AuditLogTypes.WorkforceAnnualPayFactImported:
				return "Annual Pay Data Imported";
			case AuditLogTypes.PayDataDemographicChanged:
				return "Pay Data Demographics Changed";
			case AuditLogTypes.PayDataReportCreated:
				return "Pay Data Report Created";
			case AuditLogTypes.PayDataReportValidated:
				return "Pay Data Report Validated";
			case AuditLogTypes.PayDataReportFrozen:
				return "Pay Data Report Frozen";
			case AuditLogTypes.PayDataReportExported:
				return "Pay Data Report Exported";
			case AuditLogTypes.PayDataReportMarkedCertified:
				return "Pay Data Report Marked Certified";
			case AuditLogTypes.PayDataReportCorrected:
				return "Pay Data Report Corrected";
			case AuditLogTypes.ResourceCostProfileChanged:
				return "Resource Cost Profile Changed";
			case AuditLogTypes.ResourceUsageChanged:
				return "Resource Usage Changed";
			case AuditLogTypes.FieldCostRunCreated:
				return "Field Cost Run Created";
			case AuditLogTypes.FieldCostRunFrozen:
				return "Field Cost Run Frozen";
			case AuditLogTypes.AdminAssistDiagnosticAccess:
				return "Admin Assist Diagnostic Access";
			case AuditLogTypes.AiDispatchSettingsUpdated:
				return "AI Dispatch Settings Updated";
			case AuditLogTypes.AdminAssistPlanAccess:
				return "Admin Assist Plan Access";
		}

			return $"Unknown ({logType})";
		}
	}
}
