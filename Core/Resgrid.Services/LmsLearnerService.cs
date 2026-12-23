using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Lms;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// The learner side of the LMS (T2 items 2, 2a, 5, 6; A1): the catalog, enrollments pinned to the version taken (R-L12), the
	/// player's progress (resume, seat time capped by wall-clock, video position and watched percent, R-C8), lesson completion
	/// rules, anonymous surveys, crew-viewing presence (R-C4) and course completion, which writes one learning record through the
	/// T1 writer and may issue or renew a certification. Department content runs on the LMS gate and its lapse rules; system
	/// (Academy) content runs for every department (R-S2).
	/// </summary>
	public class LmsLearnerService : ILmsLearnerService
	{
		private const int ReminderBatch = 200;
		private const int MaxResponseLength = 8000;

		private static readonly HashSet<string> AllowedFileTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"application/pdf", "image/jpeg", "image/png", "image/gif", "image/webp", "text/plain",
			"application/msword", "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
			"application/vnd.ms-excel", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
		};

		private readonly ILmsCoursesRepository _courses;
		private readonly ILmsCourseVersionsRepository _versions;
		private readonly ILmsCourseModulesRepository _modules;
		private readonly ILmsLessonsRepository _lessons;
		private readonly ILmsCourseAudiencesRepository _audiences;
		private readonly ILmsCourseOwnersRepository _owners;
		private readonly ILmsEnrollmentsRepository _enrollments;
		private readonly ILmsLessonProgressRepository _progress;
		private readonly ILmsLessonFilesRepository _files;
		private readonly ILmsAssessmentAttemptsRepository _attempts;
		private readonly ILmsSurveyResponsesRepository _surveys;
		private readonly ILmsMediaAssetsRepository _media;
		private readonly IProtocolVersionsRepository _protocolVersions;
		private readonly ILmsGateService _gate;
		private readonly ILmsEntitlementService _entitlements;
		private readonly IContentAudienceService _audienceService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentSettingsService _settingsService;
		private readonly IUserProfileService _profiles;
		private readonly ILearningRecordWriter _learningRecords;
		private readonly ILearningRecordService _learningRecordService;
		private readonly ICertificationService _certificationService;
		private readonly IEventAggregator _eventAggregator;
		private readonly Lazy<ICommunicationService> _communicationService;
		private readonly ILmsXapiStatementQueue _xapi;
		private readonly ILmsExternalLearnersRepository _externalLearners;
		private readonly IDispatchProtocolRepository _dispatchProtocols;
		private readonly IProtocolAudiencesRepository _protocolAudiences;
		private readonly ILmsCertificationIssuanceService _certificationIssuance;
		private readonly ITrainingCompletionRecordingsRepository _recordings;
		private readonly ILearningRecordsRepository _recordRepository;

		public LmsLearnerService(ILmsCoursesRepository courses, ILmsCourseVersionsRepository versions, ILmsCourseModulesRepository modules, ILmsLessonsRepository lessons,
			ILmsCourseAudiencesRepository audiences, ILmsCourseOwnersRepository owners, ILmsEnrollmentsRepository enrollments, ILmsLessonProgressRepository progress,
			ILmsLessonFilesRepository files, ILmsAssessmentAttemptsRepository attempts, ILmsSurveyResponsesRepository surveys, ILmsMediaAssetsRepository media,
			IProtocolVersionsRepository protocolVersions, ILmsGateService gate, ILmsEntitlementService entitlements, IContentAudienceService audienceService,
			IDepartmentsService departmentsService, IDepartmentSettingsService settingsService, IUserProfileService profiles, ILearningRecordWriter learningRecords,
			ILearningRecordService learningRecordService, ICertificationService certificationService, IEventAggregator eventAggregator,
			Lazy<ICommunicationService> communicationService, ILmsXapiStatementQueue xapi, ILmsExternalLearnersRepository externalLearners,
			IDispatchProtocolRepository dispatchProtocols, IProtocolAudiencesRepository protocolAudiences, ILmsCertificationIssuanceService certificationIssuance, ITrainingCompletionRecordingsRepository recordings = null,
			ILearningRecordsRepository recordRepository = null)
		{
			_certificationIssuance = certificationIssuance;
			_recordings = recordings;
			_recordRepository = recordRepository;
			_courses = courses;
			_versions = versions;
			_modules = modules;
			_lessons = lessons;
			_audiences = audiences;
			_owners = owners;
			_enrollments = enrollments;
			_progress = progress;
			_files = files;
			_attempts = attempts;
			_surveys = surveys;
			_media = media;
			_protocolVersions = protocolVersions;
			_gate = gate;
			_entitlements = entitlements;
			_audienceService = audienceService;
			_departmentsService = departmentsService;
			_settingsService = settingsService;
			_profiles = profiles;
			_learningRecords = learningRecords;
			_learningRecordService = learningRecordService;
			_certificationService = certificationService;
			_eventAggregator = eventAggregator;
			_communicationService = communicationService;
			_xapi = xapi;
			_externalLearners = externalLearners;
			_dispatchProtocols = dispatchProtocols;
			_protocolAudiences = protocolAudiences;
		}

		/// <summary>T5: the lesson kinds whose runtime (SCORM, cmi5, an LTI tool) decides completion; the learner's button never does.</summary>
		internal static bool IsRuntimeKind(int kind) => kind == (int)LmsLessonKinds.Scorm || kind == (int)LmsLessonKinds.Cmi5 || kind == (int)LmsLessonKinds.LtiLink;

		/// <summary>T5 xAPI out: queues a learning event (non-fatal; the queue itself drops it when the department has no LRS).</summary>
		private async Task QueueXapiAsync(LmsXapiEvent learningEvent, CancellationToken cancellationToken)
		{
			try
			{
				if (_xapi != null && learningEvent != null)
					await _xapi.EnqueueAsync(learningEvent, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "An xAPI statement could not be queued.");
			}
		}

		#region Results (P2 hook)

		public Task<bool> IsCourseVersionPassedAsync(string userId, int courseVersionId) => _enrollments.HasCompletedVersionAsync(userId, courseVersionId);

		#endregion Results

		#region Catalog and enrollments

		public async Task<List<LmsMyCourse>> GetMyCoursesAsync(int departmentId, string userId)
		{
			var result = new List<LmsMyCourse>();
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return result;

			var enrollments = (await _enrollments.GetForUserAsync(departmentId, userId) ?? new List<LmsEnrollment>())
				.Where(e => e.Status != (int)LmsEnrollmentStatuses.Withdrawn).ToList();
			if (enrollments.Count == 0)
				return result;

			var gate = await _gate.GetGateAsync(departmentId);
			var courses = (await _courses.GetVisibleByIdsAsync(departmentId, enrollments.Select(e => e.LmsCourseId)) ?? new List<LmsCourse>()).ToDictionary(c => c.LmsCourseId);
			var versions = (await _versions.GetVisibleByIdsAsync(departmentId, enrollments.Select(e => e.LmsCourseVersionId)) ?? new List<LmsCourseVersion>()).ToDictionary(v => v.LmsCourseVersionId);
			var now = DateTime.UtcNow;
			bool? seated = null;

			foreach (var enrollment in enrollments)
			{
				if (!courses.TryGetValue(enrollment.LmsCourseId, out var course) || !versions.TryGetValue(enrollment.LmsCourseVersionId, out var version))
					continue;
				// Department-made LMS content is dark while the flag is off; the Academy is not.
				if (!course.IsSystem && !gate.FlagOn)
					continue;
				// Completed history stays visible (lapse rule 2); only open work needs the runtime.
				var canRun = LmsLapseRules.CanRun(gate.For(course.LmsCourseId), course.IsSystem, enrollment, now);
				var blockedBy = canRun ? LmsErrors.None : (course.IsSystem ? LmsErrors.NotAuthorized : gate.IsLapsed ? LmsErrors.LapseWindowEnded : LmsErrors.AddonRequired);
				// Round 10 A7: a department course runs only for a member holding an LMS seat (one seat read per request). Without one the
				// enrollment stays listed, read-only: nothing is withdrawn or deleted when a seat is removed.
				if (canRun && LmsLearnerSeats.Needed(course, userId))
				{
					seated ??= await _gate.HoldsLearnerSeatAsync(departmentId, userId);
					if (seated != true)
					{
						canRun = false;
						blockedBy = LmsErrors.NotLicensed;
					}
				}
				result.Add(new LmsMyCourse
				{
					Enrollment = enrollment,
					Course = course,
					Version = version,
					CanRun = canRun,
					IsOverdue = enrollment.IsOpen && enrollment.DueOn.HasValue && enrollment.DueOn.Value < now,
					BlockedBy = blockedBy
				});
			}

			return result
				.OrderByDescending(r => r.Enrollment.IsOpen)
				.ThenBy(r => r.Enrollment.DueOn ?? DateTime.MaxValue)
				.ThenByDescending(r => r.Enrollment.LastActivityOn ?? r.Enrollment.AssignedOn)
				.ToList();
		}

		public async Task<List<LmsCatalogEntry>> GetCatalogAsync(LmsActor actor)
		{
			var entries = new List<LmsCatalogEntry>();
			if (actor == null || !actor.IsCurrentMember || actor.Gate == null || !actor.Gate.FlagOn)
				return entries;

			var audiences = (await _audiences.GetForDepartmentAsync(actor.DepartmentId) ?? new List<LmsCourseAudience>()).ToLookup(a => a.LmsCourseId);
			var mine = (await _enrollments.GetForUserAsync(actor.DepartmentId, actor.UserId) ?? new List<LmsEnrollment>()).Where(e => e.IsOpen).ToList();
			bool? seated = null;
			foreach (var course in await _courses.GetForDepartmentAsync(actor.DepartmentId) ?? new List<LmsCourse>())
			{
				if (course.Status != (int)ProtocolStatuses.Published || !course.CurrentVersionId.HasValue || !course.IsSelfEnrollable)
					continue;
				var rules = audiences[course.LmsCourseId].ToList();
				if (rules.Count > 0 && !actor.MayManage && !ContentAudienceMatcher.Matches(actor.Facts, rules))
					continue;
				var version = await _versions.GetVisibleByIdAsync(actor.DepartmentId, course.CurrentVersionId.Value);
				var open = mine.FirstOrDefault(e => e.LmsCourseId == course.LmsCourseId);
				// T5 item 2a: a sponsored set copy enrols on the sponsor's add-on.
				var canEnroll = LmsLapseRules.CanAssignNew(actor.Gate.For(course.LmsCourseId), false);
				var blockedBy = LmsErrors.None;
				// Round 10 A7: self-enrolment is a learner action: the member's LMS seat (one seat read per request).
				if (canEnroll && LmsLearnerSeats.Needed(course, actor.UserId))
				{
					seated ??= await _gate.HoldsLearnerSeatAsync(actor.DepartmentId, actor.UserId);
					if (seated != true)
					{
						canEnroll = false;
						blockedBy = LmsErrors.NotLicensed;
					}
				}
				entries.Add(new LmsCatalogEntry { Course = course, Version = version, OpenEnrollment = open, CanEnroll = canEnroll && open == null, BlockedBy = blockedBy });
			}

			return entries;
		}

		public async Task<LmsResult> EnrollSelfAsync(LmsActor actor, int lmsCourseId, CancellationToken cancellationToken = default)
		{
			if (actor == null || !actor.IsCurrentMember)
				return LmsResult.Fail(LmsErrors.NotAuthorized);
			var course = await _courses.GetVisibleByIdAsync(actor.DepartmentId, lmsCourseId);
			if (course == null || course.IsDeleted || course.Status != (int)ProtocolStatuses.Published || !course.CurrentVersionId.HasValue)
				return LmsResult.Fail(LmsErrors.NotFound);

			if (course.IsSystem)
			{
				if (!actor.Gate.ModuleOn)
					return LmsResult.Fail(LmsErrors.NotAuthorized);
				if (!await _entitlements.IsVisibleAsync(actor.DepartmentId, course))
					return LmsResult.Fail(LmsErrors.NotEntitled);
			}
			else
			{
				if (!LmsLapseRules.CanAssignNew(actor.Gate.For(course.LmsCourseId), false))
					return LmsResult.Fail(LmsErrors.AddonRequired);
				var rules = await _audiences.GetForCourseAsync(actor.DepartmentId, course.LmsCourseId) ?? new List<LmsCourseAudience>();
				if (!course.IsSelfEnrollable || (rules.Count > 0 && !actor.MayManage && !ContentAudienceMatcher.Matches(actor.Facts, rules)))
					return LmsResult.Fail(LmsErrors.NotAuthorized);
				// Round 10 A7 (owner decision 2026-11-26): enrolling oneself is being trained, which needs the member's LMS seat (a manager or
				// admin too; assigning others does not).
				if (LmsLearnerSeats.Needed(course, actor.UserId) && !await _gate.HoldsLearnerSeatAsync(actor.DepartmentId, actor.UserId))
					return LmsResult.Fail(LmsErrors.NotLicensed);
			}

			var (enrollment, _) = await _enrollments.InsertOpenAsync(NewEnrollment(actor.DepartmentId, course, course.CurrentVersionId.Value, actor.UserId, actor.UserId,
				LmsEnrollmentSources.SelfEnrolled, null, null), cancellationToken);
			return new LmsResult { Course = course, Enrollment = enrollment };
		}

		public async Task<LmsResult> EnrollExternalAsync(int departmentId, int lmsCourseId, string learnerUserId, string actingUserId, bool selfEnrolled,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || !LmsExternalLearnerIds.IsExternal(learnerUserId))
				return LmsResult.Fail(LmsErrors.NotAuthorized);
			var course = await _courses.GetVisibleByIdAsync(departmentId, lmsCourseId);
			if (course == null || course.IsDeleted || course.IsSystem || course.DepartmentId != departmentId || course.Status != (int)ProtocolStatuses.Published ||
				!course.CurrentVersionId.HasValue)
				return LmsResult.Fail(LmsErrors.NotFound);
			if (!LmsLapseRules.CanAssignNew(await _gate.GetGateAsync(departmentId), false))
				return LmsResult.Fail(LmsErrors.AddonRequired);

			var (enrollment, _) = await _enrollments.InsertOpenAsync(NewEnrollment(departmentId, course, course.CurrentVersionId.Value, learnerUserId,
				string.IsNullOrWhiteSpace(actingUserId) ? learnerUserId : actingUserId, selfEnrolled ? LmsEnrollmentSources.SelfEnrolled : LmsEnrollmentSources.Assigned,
				null, null), cancellationToken);
			return new LmsResult { Course = course, Enrollment = enrollment };
		}

		public async Task<ProtocolPublicEligibility> GetExternalProtocolEligibilityAsync(int departmentId, int lmsCourseVersionId)
		{
			if (departmentId <= 0 || lmsCourseVersionId <= 0)
				return ProtocolPublicEligibility.NotPublished;
			var lessons = (await _lessons.GetForVersionAsync(departmentId, lmsCourseVersionId) ?? new List<LmsLesson>())
				.Where(l => l.DepartmentId == departmentId && l.Kind == (int)LmsLessonKinds.ProtocolVersion && l.ProtocolVersionId.HasValue);
			foreach (var protocolVersionId in lessons.Select(l => l.ProtocolVersionId.Value).Distinct())
			{
				var eligibility = await ExternalEligibilityAsync(departmentId, await _protocolVersions.GetByIdForDepartmentAsync(departmentId, protocolVersionId));
				if (eligibility != ProtocolPublicEligibility.Eligible)
					return eligibility;
			}
			return ProtocolPublicEligibility.Eligible;
		}

		/// <summary>
		/// Security review M3 (2026-11-25): the public-page rules (<see cref="ProtocolPublicPages.Eligibility"/>) for a protocol version an external
		/// learner would see: published and in force, not licensed content, no audience, not disabled, not document-backed. Fails closed.
		/// </summary>
		private async Task<ProtocolPublicEligibility> ExternalEligibilityAsync(int departmentId, ProtocolVersion version)
		{
			if (version == null || version.DepartmentId != departmentId)
				return ProtocolPublicEligibility.NotPublished;
			var protocol = await _dispatchProtocols.GetByIdAsync(version.DispatchProtocolId);
			if (protocol == null || protocol.DepartmentId != departmentId)
				return ProtocolPublicEligibility.NotPublished;
			var audience = await _protocolAudiences.GetForProtocolAsync(departmentId, protocol.DispatchProtocolId) ?? new List<ProtocolAudience>();
			return ProtocolPublicPages.Eligibility(protocol, version, audience);
		}

		public async Task<LmsAssignOutcome> AssignAsync(LmsActor actor, int lmsCourseId, IEnumerable<IContentAudienceRule> who, DateTime? dueOnUtc,
			LmsEnrollmentSources source = LmsEnrollmentSources.Assigned, string rolePathKey = null, CancellationToken cancellationToken = default)
		{
			var outcome = new LmsAssignOutcome();
			if (actor == null || !actor.IsCurrentMember)
				return Fail(outcome, LmsErrors.NotAuthorized);

			var course = await _courses.GetVisibleByIdAsync(actor.DepartmentId, lmsCourseId);
			if (course == null || course.IsDeleted || course.Status != (int)ProtocolStatuses.Published || !course.CurrentVersionId.HasValue)
				return Fail(outcome, LmsErrors.NotFound);

			if (course.IsSystem)
			{
				// The Academy is free: Assign Training (126) assigns it, with the module on and the lesson visible to the department.
				if (!actor.MayAssignAcademy)
					return Fail(outcome, LmsErrors.NotAuthorized);
				if (!LmsLapseRules.CanAssignNew(actor.Gate, true))
					return Fail(outcome, LmsErrors.NotAuthorized);
				if (!await _entitlements.IsVisibleAsync(actor.DepartmentId, course))
					return Fail(outcome, LmsErrors.NotEntitled);
			}
			else
			{
				var rights = actor.RightsOn(course, await _owners.GetForCourseAsync(actor.DepartmentId, course.LmsCourseId));
				if (!rights.Assign)
					return Fail(outcome, LmsErrors.NotAuthorized);
				if (!LmsLapseRules.CanAssignNew(actor.Gate.For(course.LmsCourseId), false))
					return Fail(outcome, LmsErrors.AddonRequired);
			}

			if (dueOnUtc.HasValue && dueOnUtc.Value < DateTime.UtcNow.AddMinutes(-5))
				return Fail(outcome, LmsErrors.InvalidInput);

			var rules = ContentAudienceMatcher.Normalize(who);
			if (rules.Count == 0)
				return Fail(outcome, LmsErrors.InvalidInput);

			var resolution = await _audienceService.ResolveAsync(actor.DepartmentId, rules);
			outcome.Skipped = resolution?.Skipped ?? new List<ContentAudienceSkip>();
			IEnumerable<string> members = resolution?.MemberUserIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			// Round 10 A7 (§17.4): a member without an LMS seat cannot be enrolled in a department course (its own, a sponsor's copy, a path step,
			// a requirement's or a class's): skipped as NotLicensed, never enrolled or notified. The Academy is assignable to everyone.
			if (!course.IsSystem && members.Any())
				members = LmsLearnerSeats.SkipUnseated(members, await _gate.SeatHoldersAsync(actor), outcome.Skipped);
			var created = new List<string>();
			foreach (var userId in members)
			{
				var (_, isNew) = await _enrollments.InsertOpenAsync(NewEnrollment(actor.DepartmentId, course, course.CurrentVersionId.Value, userId, actor.UserId, source,
					rolePathKey, dueOnUtc), cancellationToken);
				if (isNew)
				{
					outcome.Created++;
					created.Add(userId);
				}
				else
				{
					outcome.AlreadyEnrolled++;
				}
			}

			if (created.Count > 0)
			{
				Audit(actor.DepartmentId, actor.UserId, AuditLogTypes.LmsCourseAssigned, JsonConvert.SerializeObject(new { course.LmsCourseId, course.Title, assigned = created.Count, dueOnUtc, rolePathKey }));
				await NotifyAssignedAsync(actor.DepartmentId, course, created);
			}

			outcome.CreatedUserIds = created;
			return outcome;
		}

		public async Task<LmsAssignOutcome> AssignDirectAsync(LmsActor actor, int lmsCourseId, IEnumerable<IContentAudienceRule> who, DateTime? dueOnUtc,
			CancellationToken cancellationToken = default)
		{
			var outcome = await AssignAsync(actor, lmsCourseId, who, dueOnUtc, LmsEnrollmentSources.Assigned, null, cancellationToken);
			if (outcome.Error != LmsErrors.None || outcome.CreatedUserIds.Count == 0)
				return outcome;

			// Workflow trigger 271, once per new enrollment (InsertOpenAsync created it here; an existing open one is not reassigned).
			var course = await _courses.GetVisibleByIdAsync(actor.DepartmentId, lmsCourseId);
			if (course != null)
			{
				var now = DateTime.UtcNow;
				foreach (var userId in outcome.CreatedUserIds.Where(u => !LmsExternalLearnerIds.IsExternal(u)))
					ContentWorkflowContext.Publish(_eventAggregator, LmsWorkflowEvents.Assigned(actor.DepartmentId, course, userId, actor.UserId, dueOnUtc, now));
			}

			return outcome;
		}

		private static LmsAssignOutcome Fail(LmsAssignOutcome outcome, LmsErrors error)
		{
			outcome.Error = error;
			return outcome;
		}

		internal static LmsEnrollment NewEnrollment(int departmentId, LmsCourse course, int versionId, string userId, string assignedBy, LmsEnrollmentSources source,
			string rolePathKey, DateTime? dueOnUtc) => new LmsEnrollment
			{
				DepartmentId = departmentId,
				LmsCourseId = course.LmsCourseId,
				LmsCourseVersionId = versionId,
				UserId = userId,
				Source = (int)source,
				RolePathKey = rolePathKey,
				AssignedByUserId = assignedBy,
				AssignedOn = DateTime.UtcNow,
				DueOn = dueOnUtc,
				Status = (int)LmsEnrollmentStatuses.NotStarted,
				IsOpen = true
			};

		public async Task<LmsResult> WithdrawEnrollmentAsync(LmsActor actor, int lmsEnrollmentId, CancellationToken cancellationToken = default)
		{
			var enrollment = await _enrollments.GetByIdForDepartmentAsync(actor?.DepartmentId ?? 0, lmsEnrollmentId);
			if (enrollment == null || !enrollment.IsOpen)
				return LmsResult.Fail(LmsErrors.NotFound);
			var course = await _courses.GetVisibleByIdAsync(actor.DepartmentId, enrollment.LmsCourseId);
			if (course == null)
				return LmsResult.Fail(LmsErrors.NotFound);
			var allowed = course.IsSystem ? actor.MayAssignAcademy : actor.RightsOn(course, await _owners.GetForCourseAsync(actor.DepartmentId, course.LmsCourseId)).Assign;
			if (!allowed)
				return LmsResult.Fail(LmsErrors.NotAuthorized);

			var expected = enrollment.RowVersion;
			enrollment.Status = (int)LmsEnrollmentStatuses.Withdrawn;
			enrollment.IsOpen = false;
			enrollment.WithdrawnOn = DateTime.UtcNow;
			enrollment.WithdrawnByUserId = actor.UserId;
			if (!await _enrollments.TryUpdateAsync(enrollment, expected, cancellationToken))
				return LmsResult.Fail(LmsErrors.StaleCopy);
			Audit(actor.DepartmentId, actor.UserId, AuditLogTypes.LmsEnrollmentWithdrawn, JsonConvert.SerializeObject(new { enrollment.LmsEnrollmentId, enrollment.UserId, course.Title }));
			return new LmsResult { Course = course, Enrollment = enrollment };
		}

		public async Task<List<LmsEnrollmentRow>> GetCourseEnrollmentsAsync(LmsActor actor, int lmsCourseId)
		{
			var rows = new List<LmsEnrollmentRow>();
			var course = await _courses.GetVisibleByIdAsync(actor?.DepartmentId ?? 0, lmsCourseId);
			if (course == null || actor == null)
				return rows;
			var rights = course.IsSystem ? null : actor.RightsOn(course, await _owners.GetForCourseAsync(actor.DepartmentId, course.LmsCourseId));
			if (course.IsSystem ? !actor.MayAssignAcademy : !(rights.Report || rights.Assign))
				return rows;

			var enrollments = await _enrollments.GetForCourseAsync(actor.DepartmentId, lmsCourseId) ?? new List<LmsEnrollment>();
			var versions = (await _versions.GetVisibleByIdsAsync(actor.DepartmentId, enrollments.Select(e => e.LmsCourseVersionId)) ?? new List<LmsCourseVersion>()).ToDictionary(v => v.LmsCourseVersionId);
			var now = DateTime.UtcNow;
			foreach (var enrollment in enrollments.Where(e => e.Status != (int)LmsEnrollmentStatuses.Withdrawn))
				rows.Add(new LmsEnrollmentRow
				{
					Enrollment = enrollment,
					VersionLabel = versions.TryGetValue(enrollment.LmsCourseVersionId, out var v) ? v.Label : null,
					IsOverdue = enrollment.IsOpen && enrollment.DueOn.HasValue && enrollment.DueOn.Value < now
				});
			return rows;
		}

		#endregion Catalog and enrollments

		#region Player

		/// <summary>The enrollment, its course and version outline, and the gate: or why it may not run.</summary>
		private async Task<(LmsEnrollment Enrollment, LmsCourseOutline Outline, LmsDepartmentGate Gate, LmsErrors Error)> LoadAsync(int departmentId, string userId, int lmsEnrollmentId,
			bool requireRun = true, bool progressOnly = false, CancellationToken cancellationToken = default)
		{
			var enrollment = await _enrollments.GetByIdForDepartmentAsync(departmentId, lmsEnrollmentId, cancellationToken);
			if (enrollment == null || !string.Equals(enrollment.UserId, userId, StringComparison.OrdinalIgnoreCase) || enrollment.Status == (int)LmsEnrollmentStatuses.Withdrawn)
				return (null, null, null, LmsErrors.NotFound);

			var version = await _versions.GetVisibleByIdAsync(departmentId, enrollment.LmsCourseVersionId, cancellationToken);
			var course = version == null ? null : await _courses.GetVisibleByIdAsync(departmentId, enrollment.LmsCourseId, cancellationToken);
			if (version == null || course == null)
				return (enrollment, null, null, LmsErrors.NotFound);

			var outline = progressOnly ? null : LmsCourseService.BuildOutline(course, version,
				await _modules.GetForVersionAsync(departmentId, version.LmsCourseVersionId, cancellationToken),
				await _lessons.GetForVersionAsync(departmentId, version.LmsCourseVersionId, cancellationToken));
			if (!requireRun)
				return (enrollment, outline, null, LmsErrors.None);
			var gate = await _gate.GetGateAsync(departmentId);
			if (!LmsLapseRules.CanRun(gate.For(course.LmsCourseId), course.IsSystem, enrollment, DateTime.UtcNow))
				return (enrollment, outline, gate, course.IsSystem ? LmsErrors.NotAuthorized : gate.IsLapsed ? LmsErrors.LapseWindowEnded : LmsErrors.AddonRequired);
			if (course.IsSystem && !await _entitlements.IsVisibleAsync(departmentId, course))
				return (enrollment, outline, gate, LmsErrors.NotEntitled);
			// Round 10 A7 (owner decision 2026-11-26): every player action on a department course (open, progress, complete, survey, the
			// SCORM / cmi5 / LTI runtimes, attempts, hosted media and captions) is a learner action that needs the member's LMS seat. The
			// enrollment itself is untouched (read-only without one); the Academy and external learners never ask.
			if (LmsLearnerSeats.Needed(course, userId) && !await _gate.HoldsLearnerSeatAsync(departmentId, userId))
				return (enrollment, outline, gate, LmsErrors.NotLicensed);
			return (enrollment, outline, gate, LmsErrors.None);
		}

		/// <summary>Lessons that cannot be opened yet: those after a required lesson that is not complete (pre-tests never lock).</summary>
		internal static HashSet<int> LockedLessons(LmsCourseOutline outline, IDictionary<int, LmsLessonProgress> progress) =>
			LockedLessons(outline.Lessons, progress);

		internal static HashSet<int> LockedLessons(IEnumerable<LmsLesson> lessons, IDictionary<int, LmsLessonProgress> progress)
		{
			var locked = new HashSet<int>();
			var blocked = false;
			foreach (var lesson in lessons)
			{
				if (blocked && !lesson.IsPreTest)
					locked.Add(lesson.LmsLessonId);
				var done = progress.TryGetValue(lesson.LmsLessonId, out var p) && p.Status == (int)LmsLessonProgressStatuses.Completed;
				if (lesson.IsRequired && !lesson.IsPreTest && !done)
					blocked = true;
			}
			return locked;
		}

		public async Task<LmsPlayerView> GetPlayerAsync(int departmentId, string userId, int lmsEnrollmentId, int? lmsLessonId)
		{
			var (enrollment, outline, gate, error) = await LoadAsync(departmentId, userId, lmsEnrollmentId);
			var view = new LmsPlayerView { Error = error, Enrollment = enrollment, Outline = outline };
			if (error != LmsErrors.None && enrollment != null && outline != null)
			{
				// Round 10 A7: a course that may not run now (no LMS seat, the lapse window ended, the add-on off) is read-only: the outline and
				// the member's own progress, no lesson opened.
				view.Progress = (await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? new List<LmsLessonProgress>())
					.GroupBy(p => p.LmsLessonId).ToDictionary(g => g.Key, g => g.First());
				view.LockedLessonIds = LockedLessons(outline, view.Progress);
			}
			if (error != LmsErrors.None)
				return view;

			view.Progress = (await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? new List<LmsLessonProgress>())
				.GroupBy(p => p.LmsLessonId).ToDictionary(g => g.Key, g => g.First());
			view.LockedLessonIds = LockedLessons(outline, view.Progress);
			var lessons = outline.Lessons.ToList();
			if (lessons.Count == 0)
				return view;

			LmsLesson Pick(int? id) => id.HasValue ? lessons.FirstOrDefault(l => l.LmsLessonId == id.Value && !view.LockedLessonIds.Contains(l.LmsLessonId)) : null;
			view.Lesson = Pick(lmsLessonId)
				?? Pick(enrollment.CurrentLessonId)
				?? lessons.FirstOrDefault(l => !view.LockedLessonIds.Contains(l.LmsLessonId) && !(view.Progress.TryGetValue(l.LmsLessonId, out var p) && p.Status == (int)LmsLessonProgressStatuses.Completed))
				?? lessons.First();

			var index = lessons.IndexOf(view.Lesson);
			view.PreviousLessonId = index > 0 ? lessons[index - 1].LmsLessonId : (int?)null;
			view.NextLessonId = index < lessons.Count - 1 ? lessons[index + 1].LmsLessonId : (int?)null;
			view.LessonProgress = view.Progress.TryGetValue(view.Lesson.LmsLessonId, out var current) ? current : null;
			var now = DateTime.UtcNow;

			switch ((LmsLessonKinds)view.Lesson.Kind)
			{
				case LmsLessonKinds.Assessment:
					view.Attempts = await _attempts.GetForEnrollmentLessonAsync(departmentId, enrollment.LmsEnrollmentId, view.Lesson.LmsLessonId) ?? new List<LmsAssessmentAttempt>();
					var (blocked, nextOn) = LmsAttemptRules.CanStart(view.Lesson, view.Attempts, now);
					view.AttemptBlockedBy = LmsAttemptRules.OpenAttempt(view.Attempts, now) != null ? LmsErrors.None : blocked;
					view.NextAttemptOn = nextOn;
					break;
				case LmsLessonKinds.ProtocolVersion:
					if (view.Lesson.ProtocolVersionId.HasValue && !outline.Course.IsSystem)
					{
						var protocol = await _protocolVersions.GetByIdForDepartmentAsync(departmentId, view.Lesson.ProtocolVersionId.Value);
						// Security review M3: an external learner sees a protocol only when a public page could show it.
						if (protocol != null && LmsExternalLearnerIds.IsExternal(userId) && await ExternalEligibilityAsync(departmentId, protocol) != ProtocolPublicEligibility.Eligible)
						{
							protocol = null;
							view.ProtocolWithheld = true;
						}
						view.Protocol = protocol;
					}
					break;
				case LmsLessonKinds.Video:
					view.Captions = LmsCaptionTrack.Parse(view.Lesson.CaptionTracksJson);
					if (view.Lesson.VideoSource == (int)LmsVideoSources.Hosted && view.Lesson.LmsMediaAssetId.HasValue)
					{
						view.Media = await _media.GetByIdForDepartmentAsync(departmentId, view.Lesson.LmsMediaAssetId.Value);
						view.HostedVideoPlayable = view.Media != null && view.Media.Status == (int)LmsMediaStatuses.Ready && LmsLapseRules.CanStreamHostedVideo(gate.For(enrollment.LmsCourseId), now);
					}
					break;
				case LmsLessonKinds.Survey:
					view.SurveyAnswered = view.LessonProgress?.Status == (int)LmsLessonProgressStatuses.Completed;
					break;
			}

			return view;
		}

		public async Task<LmsResult> SaveProgressAsync(int departmentId, string userId, int lmsEnrollmentId, int lmsLessonId, LmsProgressInput input,
			CancellationToken cancellationToken = default)
		{
			var (enrollment, _, _, error) = await LoadAsync(departmentId, userId, lmsEnrollmentId, progressOnly: true);
			if (error != LmsErrors.None)
				return LmsResult.Fail(error);
			var lessons = await _lessons.GetProgressOutlineAsync(departmentId, [enrollment.LmsCourseVersionId]);
			var lesson = lessons.FirstOrDefault(l => l.LmsLessonId == lmsLessonId);
			if (lesson == null)
				return LmsResult.Fail(LmsErrors.NotFound);

			var progressMap = (await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? [])
				.ToDictionary(p => p.LmsLessonId);
			if (LockedLessons(lessons, progressMap).Contains(lmsLessonId))
				return LmsResult.Fail(LmsErrors.LessonLocked);

			progressMap.TryGetValue(lmsLessonId, out var progress);
			var duration = 0;
			if (input?.WatchedPercent.HasValue == true && lesson.VideoSource == (int)LmsVideoSources.Hosted && lesson.LmsMediaAssetId.HasValue)
				duration = (await _media.GetByIdForDepartmentAsync(departmentId, lesson.LmsMediaAssetId.Value))?.DurationSeconds ?? 0;

			for (var attempt = 0; attempt < 3; attempt++)
			{
				var now = DateTime.UtcNow;
				progress ??= new LmsLessonProgress
				{
					DepartmentId = departmentId,
					LmsEnrollmentId = enrollment.LmsEnrollmentId,
					LmsLessonId = lmsLessonId,
					UserId = enrollment.UserId,
					Status = (int)LmsLessonProgressStatuses.InProgress,
					StartedOn = now
				};

				var previous = progress.LastSeenOn;
				var seconds = LmsSeatTime.Accrue(previous, now, input?.Seconds ?? 0);
				progress.SeatSeconds += seconds;
				progress.LastSeenOn = now;
				if (input?.VideoPositionSeconds.HasValue == true)
					progress.VideoPositionSeconds = Math.Max(0, input.VideoPositionSeconds.Value);
				if (input?.WatchedPercent.HasValue == true)
				{
					var claimed = Math.Clamp(input.WatchedPercent.Value, 0, 100);
					if (duration > 0)
						claimed = (int)Math.Min(claimed, Math.Floor((progress.SeatSeconds * 2.0 + 10) * 100.0 / duration));
					progress.WatchedPercent = Math.Max(progress.WatchedPercent, claimed);
				}

				if (await _progress.TrySaveHeartbeatAsync(progress, previous, cancellationToken))
				{
					await TouchEnrollmentAsync(departmentId, enrollment, lmsLessonId, seconds, now, cancellationToken);
					return new LmsResult { Enrollment = enrollment, Value = progress, CreditedSeconds = seconds };
				}
				progress = await _progress.GetAsync(departmentId, enrollment.LmsEnrollmentId, lmsLessonId);
			}
			return LmsResult.Fail(LmsErrors.StaleCopy);
		}

		private async Task TouchEnrollmentAsync(int departmentId, LmsEnrollment enrollment, int lessonId, int seconds, DateTime now, CancellationToken cancellationToken)
		{
			for (var attempt = 0; attempt < 3 && enrollment != null; attempt++)
			{
				var expected = enrollment.RowVersion;
				var starting = !enrollment.StartedOn.HasValue;
				enrollment.StartedOn ??= now;
				if (enrollment.Status == (int)LmsEnrollmentStatuses.NotStarted)
					enrollment.Status = (int)LmsEnrollmentStatuses.InProgress;
				enrollment.CurrentLessonId = lessonId;
				enrollment.SeatSeconds += seconds;
				enrollment.LastActivityOn = now;
				if (enrollment.Status == (int)LmsEnrollmentStatuses.Withdrawn)
					return;
				if (await _enrollments.TryUpdateAsync(enrollment, expected, cancellationToken))
				{
					// T5 xAPI out: the learner started the course.
					if (starting)
						await QueueXapiAsync(new LmsXapiEvent
						{
							DepartmentId = departmentId, UserId = enrollment.UserId, VerbId = LmsXapiVerbs.Attempted, LmsCourseId = enrollment.LmsCourseId, OccurredOn = now
						}, cancellationToken);
					return;
				}
				enrollment = await _enrollments.GetByIdForDepartmentAsync(departmentId, enrollment.LmsEnrollmentId);
			}
		}

		public async Task<LmsResult> CompleteLessonAsync(int departmentId, string userId, int lmsEnrollmentId, int lmsLessonId, LmsLessonCompletionInput input,
			CancellationToken cancellationToken = default)
		{
			var (enrollment, outline, _, error) = await LoadAsync(departmentId, userId, lmsEnrollmentId);
			if (error != LmsErrors.None)
				return LmsResult.Fail(error);
			var lesson = outline.Lessons.FirstOrDefault(l => l.LmsLessonId == lmsLessonId);
			if (lesson == null)
				return LmsResult.Fail(LmsErrors.NotFound);

			var progressMap = (await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? new List<LmsLessonProgress>())
				.GroupBy(p => p.LmsLessonId).ToDictionary(g => g.Key, g => g.First());
			if (LockedLessons(outline, progressMap).Contains(lmsLessonId))
				return LmsResult.Fail(LmsErrors.LessonLocked);

			progressMap.TryGetValue(lmsLessonId, out var progress);
			if (progress?.Status == (int)LmsLessonProgressStatuses.Completed)
			{
				var recovered = await EvaluateCompletionAsync(enrollment, outline, progressMap, false, cancellationToken);
				return new LmsResult { Enrollment = enrollment, Value = progress, Count = recovered ? 1 : 0 };
			}

			var now = DateTime.UtcNow;
			progress ??= new LmsLessonProgress
			{
				DepartmentId = departmentId, LmsEnrollmentId = enrollment.LmsEnrollmentId, LmsLessonId = lmsLessonId, UserId = enrollment.UserId, StartedOn = now, LastSeenOn = now
			};

			var kind = (LmsLessonKinds)lesson.Kind;
			// A survey completes by its answers; a SCORM, cmi5 or LTI lesson by what its runtime reports (T5), never by the button.
			if (kind == LmsLessonKinds.Survey || IsRuntimeKind(lesson.Kind))
				return LmsResult.Fail(LmsErrors.RequirementNotMet);
			// Security review M3: a protocol lesson withheld from an external learner cannot be completed unseen either.
			if (kind == LmsLessonKinds.ProtocolVersion && lesson.ProtocolVersionId.HasValue && !outline.Course.IsSystem && LmsExternalLearnerIds.IsExternal(userId) &&
				await ExternalEligibilityAsync(departmentId, await _protocolVersions.GetByIdForDepartmentAsync(departmentId, lesson.ProtocolVersionId.Value)) != ProtocolPublicEligibility.Eligible)
				return LmsResult.Fail(LmsErrors.NotAuthorized);
			if (kind == LmsLessonKinds.Assessment)
			{
				var attempts = await _attempts.GetForEnrollmentLessonAsync(departmentId, enrollment.LmsEnrollmentId, lmsLessonId) ?? new List<LmsAssessmentAttempt>();
				if (!attempts.Any(a => a.Passed == true))
					return LmsResult.Fail(LmsErrors.RequirementNotMet);
			}
			else
			{
				if (progress.SeatSeconds < lesson.MinimumSeatSeconds)
					return new LmsResult { Error = LmsErrors.SeatTimeNotMet, Value = progress };
				if (kind == LmsLessonKinds.Video && progress.WatchedPercent < lesson.RequiredWatchPercent)
					return new LmsResult { Error = LmsErrors.SeatTimeNotMet, Value = progress };
			}

			if (kind == LmsLessonKinds.Blocks && !string.IsNullOrWhiteSpace(lesson.FreeResponsePrompt))
			{
				var response = input?.ResponseText?.Trim();
				if (string.IsNullOrWhiteSpace(response))
					return LmsResult.Fail(LmsErrors.ResponseRequired);
				progress.ResponseText = response.Length > MaxResponseLength ? response.Substring(0, MaxResponseLength) : response;
			}

			if (kind == LmsLessonKinds.Blocks && !string.IsNullOrWhiteSpace(lesson.FileRequestPrompt))
			{
				if (input?.FileData == null || input.FileData.Length == 0)
					return LmsResult.Fail(LmsErrors.ResponseRequired);
				if (input.FileData.LongLength > LmsLessonFile.MaxBytes)
					return LmsResult.Fail(LmsErrors.FileTooLarge);
				if (string.IsNullOrWhiteSpace(input.ContentType) || !AllowedFileTypes.Contains(input.ContentType.Trim()))
					return LmsResult.Fail(LmsErrors.UnsupportedFile);

				var file = new LmsLessonFile
				{
					DepartmentId = departmentId,
					LmsLessonId = lmsLessonId,
					UserId = enrollment.UserId,
					FileName = LmsCourseService.Truncate(System.IO.Path.GetFileName(input.FileName ?? "upload"), 260),
					ContentType = input.ContentType.Trim(),
					SizeBytes = input.FileData.LongLength,
					Data = input.FileData,
					UploadedOn = now
				};
				await _files.InsertAsync(file, cancellationToken, true);
				progress.LmsLessonFileId = file.LmsLessonFileId;
			}

			progress.Status = (int)LmsLessonProgressStatuses.Completed;
			progress.CompletedOn = now;
			await _progress.SaveOrUpdateAsync(progress, cancellationToken, true);
			progressMap[lmsLessonId] = progress;

			var completed = await EvaluateCompletionAsync(enrollment, outline, progressMap, false, cancellationToken);
			return new LmsResult { Enrollment = enrollment, Value = progress, Count = completed ? 1 : 0 };
		}

		public async Task<LmsResult> SubmitSurveyAsync(int departmentId, string userId, int lmsEnrollmentId, int lmsLessonId, IDictionary<string, string> answers,
			CancellationToken cancellationToken = default)
		{
			var (enrollment, outline, _, error) = await LoadAsync(departmentId, userId, lmsEnrollmentId);
			if (error != LmsErrors.None)
				return LmsResult.Fail(error);
			var lesson = outline.Lessons.FirstOrDefault(l => l.LmsLessonId == lmsLessonId && l.Kind == (int)LmsLessonKinds.Survey);
			if (lesson == null)
				return LmsResult.Fail(LmsErrors.NotFound);

			var progressMap = (await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? new List<LmsLessonProgress>())
				.GroupBy(p => p.LmsLessonId).ToDictionary(g => g.Key, g => g.First());
			if (LockedLessons(outline, progressMap).Contains(lmsLessonId))
				return LmsResult.Fail(LmsErrors.LessonLocked);
			if (progressMap.TryGetValue(lmsLessonId, out var existing) && existing.Status == (int)LmsLessonProgressStatuses.Completed)
			{
				await EvaluateCompletionAsync(enrollment, outline, progressMap, false, cancellationToken);
				return LmsResult.Fail(LmsErrors.AlreadySubmitted);
			}

			var clean = CleanSurveyAnswers(LmsSurveyQuestion.Parse(lesson.SurveyJson), answers);
			if (clean == null)
				return LmsResult.Fail(LmsErrors.InvalidInput);

			var now = DateTime.UtcNow;
			// Anonymous: no user id, and only the day (a completion time could otherwise identify the respondent).
			await _surveys.InsertAsync(new LmsSurveyResponse
			{
				DepartmentId = departmentId,
				LmsCourseVersionId = enrollment.LmsCourseVersionId,
				LmsLessonId = lmsLessonId,
				AnswersJson = JsonConvert.SerializeObject(clean),
				SubmittedOn = now.Date
			}, cancellationToken, true);

			var progress = existing ?? new LmsLessonProgress
			{
				DepartmentId = departmentId, LmsEnrollmentId = enrollment.LmsEnrollmentId, LmsLessonId = lmsLessonId, UserId = enrollment.UserId, StartedOn = now
			};
			progress.Status = (int)LmsLessonProgressStatuses.Completed;
			progress.CompletedOn = now;
			progress.LastSeenOn = now;
			await _progress.SaveOrUpdateAsync(progress, cancellationToken, true);
			progressMap[lmsLessonId] = progress;

			var completed = await EvaluateCompletionAsync(enrollment, outline, progressMap, false, cancellationToken);
			return new LmsResult { Enrollment = enrollment, Count = completed ? 1 : 0 };
		}

		/// <summary>Answers by question key, validated per kind (rating 1–5, a listed option, text up to 2000); null when a question is missing.</summary>
		internal static Dictionary<string, string> CleanSurveyAnswers(IEnumerable<LmsSurveyQuestion> questions, IDictionary<string, string> answers)
		{
			var clean = new Dictionary<string, string>(StringComparer.Ordinal);
			answers ??= new Dictionary<string, string>();
			foreach (var question in questions ?? Enumerable.Empty<LmsSurveyQuestion>())
			{
				answers.TryGetValue(question.Key ?? string.Empty, out var value);
				value = value?.Trim();
				switch ((LmsSurveyQuestionKinds)question.Kind)
				{
					case LmsSurveyQuestionKinds.Rating:
						if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var rating) || rating < 1 || rating > 5)
							return null;
						clean[question.Key] = rating.ToString(CultureInfo.InvariantCulture);
						break;
					case LmsSurveyQuestionKinds.Choice:
						if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var option) || option < 0 || option >= (question.Options?.Count ?? 0))
							return null;
						clean[question.Key] = option.ToString(CultureInfo.InvariantCulture);
						break;
					default:
						// Free text is optional.
						if (!string.IsNullOrWhiteSpace(value))
							clean[question.Key] = value.Length > 2000 ? value.Substring(0, 2000) : value;
						break;
				}
			}
			return clean;
		}

		public async Task<LmsSurveyReport> GetSurveyReportAsync(LmsActor actor, int lmsLessonId)
		{
			var lesson = await _lessons.GetVisibleByIdAsync(actor?.DepartmentId ?? 0, lmsLessonId);
			if (lesson == null || lesson.Kind != (int)LmsLessonKinds.Survey || lesson.DepartmentId != actor.DepartmentId)
				return null;
			var version = await _versions.GetVisibleByIdAsync(actor.DepartmentId, lesson.LmsCourseVersionId);
			var course = version == null ? null : await _courses.GetVisibleByIdAsync(actor.DepartmentId, version.LmsCourseId);
			if (course == null || !actor.RightsOn(course, await _owners.GetForCourseAsync(actor.DepartmentId, course.LmsCourseId)).Report)
				return null;

			// Responses of every version's copy of this survey would mix different questions: the report is per lesson (one version).
			var responses = await _surveys.GetForLessonAsync(actor.DepartmentId, lmsLessonId) ?? new List<LmsSurveyResponse>();
			return BuildSurveyReport(course, lesson, responses);
		}

		internal static LmsSurveyReport BuildSurveyReport(LmsCourse course, LmsLesson lesson, IReadOnlyCollection<LmsSurveyResponse> responses)
		{
			var report = new LmsSurveyReport { Course = course, Lesson = lesson, Responses = responses.Count };
			var parsed = responses.Select(r =>
			{
				try { return JsonConvert.DeserializeObject<Dictionary<string, string>>(r.AnswersJson ?? "{}") ?? new Dictionary<string, string>(); }
				catch (JsonException) { return new Dictionary<string, string>(); }
			}).ToList();

			foreach (var question in LmsSurveyQuestion.Parse(lesson.SurveyJson))
			{
				var item = new LmsSurveyQuestionReport { Question = question };
				var values = parsed.Select(p => p.TryGetValue(question.Key ?? string.Empty, out var v) ? v : null).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
				if (!report.Hidden)
				{
					switch ((LmsSurveyQuestionKinds)question.Kind)
					{
						case LmsSurveyQuestionKinds.Rating:
							var ratings = values.Select(v => int.TryParse(v, out var n) ? n : 0).Where(n => n >= 1 && n <= 5).ToList();
							item.Average = ratings.Count == 0 ? (decimal?)null : Math.Round((decimal)ratings.Average(), 2);
							foreach (var r in ratings)
								item.Counts[r.ToString(CultureInfo.InvariantCulture)] = item.Counts.TryGetValue(r.ToString(CultureInfo.InvariantCulture), out var c) ? c + 1 : 1;
							break;
						case LmsSurveyQuestionKinds.Choice:
							foreach (var v in values)
								if (int.TryParse(v, out var index) && index >= 0 && index < question.Options.Count)
									item.Counts[question.Options[index]] = item.Counts.TryGetValue(question.Options[index], out var c) ? c + 1 : 1;
							break;
						default:
							// Shuffled, so the order of comments does not follow the order learners finished in.
							item.Comments = values.OrderBy(v => v, StringComparer.Ordinal).ToList();
							break;
					}
				}
				report.Questions.Add(item);
			}

			return report;
		}

		public async Task<LmsLessonFile> GetLessonFileAsync(LmsActor actor, int lmsLessonFileId)
		{
			var file = await _files.GetByIdForDepartmentAsync(actor?.DepartmentId ?? 0, lmsLessonFileId);
			if (file == null)
				return null;
			// Graders and the course's reporters read any member's upload by their permission, never a seat of their own.
			if (actor.MayGrade)
				return file;
			var own = string.Equals(file.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase);
			var lesson = await _lessons.GetVisibleByIdAsync(actor.DepartmentId, file.LmsLessonId);
			var version = lesson == null ? null : await _versions.GetVisibleByIdAsync(actor.DepartmentId, lesson.LmsCourseVersionId);
			var course = version == null ? null : await _courses.GetVisibleByIdAsync(actor.DepartmentId, version.LmsCourseId);
			if (course != null && actor.RightsOn(course, await _owners.GetForCourseAsync(actor.DepartmentId, course.LmsCourseId)).Report)
				return file;
			if (!own)
				return null;
			// Round 10 A7: the member's own upload on a department lesson is a learner item: it needs their LMS seat (unknown course: a seat).
			if (LmsLearnerSeats.Needed(course?.IsSystem ?? false, actor.UserId) && !await _gate.HoldsLearnerSeatAsync(actor.DepartmentId, actor.UserId))
				return null;
			return file;
		}

		private static bool IsOwnEnrollment(LmsEnrollment enrollment, string userId) =>
			enrollment != null && !string.IsNullOrWhiteSpace(userId) && string.Equals(enrollment.UserId, userId, StringComparison.OrdinalIgnoreCase) &&
			enrollment.Status != (int)LmsEnrollmentStatuses.Withdrawn;

		public async Task<List<LmsLessonFile>> GetMyLessonFilesAsync(int departmentId, string userId, int lmsEnrollmentId)
		{
			var result = new List<LmsLessonFile>();
			if (departmentId <= 0 || lmsEnrollmentId <= 0)
				return result;
			var enrollment = await _enrollments.GetByIdForDepartmentAsync(departmentId, lmsEnrollmentId);
			if (!IsOwnEnrollment(enrollment, userId))
				return result;

			var ids = (await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? new List<LmsLessonProgress>())
				.Where(p => p.LmsLessonFileId.HasValue && string.Equals(p.UserId, userId, StringComparison.OrdinalIgnoreCase)).Select(p => p.LmsLessonFileId.Value).Distinct().ToList();
			if (ids.Count == 0)
				return result;

			// Metadata only: the bytes leave through GetMyLessonFileAsync alone.
			return (await _files.GetMetadataByIdsAsync(departmentId, ids) ?? new List<LmsLessonFile>())
				.Where(f => f != null && f.DepartmentId == departmentId && string.Equals(f.UserId, userId, StringComparison.OrdinalIgnoreCase))
				.Select(f => { f.Data = null; return f; })
				.OrderBy(f => f.UploadedOn).ToList();
		}

		public async Task<LmsMyLessonFile> GetMyLessonFileAsync(int departmentId, string userId, int lmsLessonFileId)
		{
			if (departmentId <= 0 || lmsLessonFileId <= 0 || string.IsNullOrWhiteSpace(userId))
				return null;
			var file = await _files.GetByIdForDepartmentAsync(departmentId, lmsLessonFileId);
			if (file == null || file.DepartmentId != departmentId || !string.Equals(file.UserId, userId, StringComparison.OrdinalIgnoreCase))
				return null;

			// The file must be the answer of a lesson on one of the member's own enrollments (not just any upload of theirs).
			foreach (var enrollment in (await _enrollments.GetForUserAsync(departmentId, userId) ?? new List<LmsEnrollment>()).Where(e => IsOwnEnrollment(e, userId)))
			{
				var progress = await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? new List<LmsLessonProgress>();
				if (!progress.Any(p => p.LmsLessonFileId == lmsLessonFileId && p.LmsLessonId == file.LmsLessonId))
					continue;
				var course = await _courses.GetVisibleByIdAsync(departmentId, enrollment.LmsCourseId);
				if (course == null)
					return null;
				// Round 10 A7: a department lesson's file is a learner item that needs the member's LMS seat.
				if (LmsLearnerSeats.Needed(course, userId) && !await _gate.HoldsLearnerSeatAsync(departmentId, userId))
					return null;
				return new LmsMyLessonFile { File = file, Enrollment = enrollment, Course = course };
			}
			return null;
		}

		public async Task<LmsEnrollment> GetEnrollmentAsync(int departmentId, int lmsEnrollmentId) =>
			departmentId <= 0 || lmsEnrollmentId <= 0 ? null : await _enrollments.GetByIdForDepartmentAsync(departmentId, lmsEnrollmentId);

		#endregion Player

		#region Completion

		public Task<bool> OnAttemptFinishedAsync(LmsAssessmentAttempt attempt, CancellationToken cancellationToken = default) =>
			CompleteAttemptAsync(attempt, recovering: false, cancellationToken);

		private async Task<bool> CompleteAttemptAsync(LmsAssessmentAttempt attempt, bool recovering, CancellationToken cancellationToken)
		{
			if (attempt == null || attempt.Passed != true)
				return false;

			var (enrollment, outline, _, _) = await LoadAsync(attempt.DepartmentId, attempt.UserId, attempt.LmsEnrollmentId, requireRun: false,
				cancellationToken: cancellationToken);
			if (enrollment == null || outline == null || !enrollment.IsOpen)
				return false;
			var lesson = outline.Lessons.FirstOrDefault(l => l.LmsLessonId == attempt.LmsLessonId);
			if (lesson == null)
				return false;

			var passedOn = attempt.GradedOn ?? attempt.SubmittedOn ?? attempt.StartedOn;
			var activityOn = recovering ? passedOn : DateTime.UtcNow;
			var progressMap = (await _progress.GetForEnrollmentAsync(attempt.DepartmentId, enrollment.LmsEnrollmentId, cancellationToken) ?? new List<LmsLessonProgress>())
				.GroupBy(p => p.LmsLessonId).ToDictionary(g => g.Key, g => g.First());
			progressMap.TryGetValue(lesson.LmsLessonId, out var progress);
			progress ??= new LmsLessonProgress
			{
				DepartmentId = attempt.DepartmentId, LmsEnrollmentId = enrollment.LmsEnrollmentId, LmsLessonId = lesson.LmsLessonId, UserId = enrollment.UserId, StartedOn = attempt.StartedOn
			};
			if (progress.Status != (int)LmsLessonProgressStatuses.Completed)
			{
				progress.Status = (int)LmsLessonProgressStatuses.Completed;
				progress.CompletedOn = passedOn;
				if (progress.LastSeenOn == null || progress.LastSeenOn < activityOn)
					progress.LastSeenOn = activityOn;
				await _progress.SaveOrUpdateAsync(progress, cancellationToken, true);
			}
			progressMap[lesson.LmsLessonId] = progress;

			return await EvaluateCompletionAsync(enrollment, outline, progressMap, lesson.IsPreTest, cancellationToken,
				activityOn: activityOn, completedOn: recovering ? passedOn : null);
		}

		public async Task<LmsResult> RecordCrewPresenceAsync(LmsCrewViewing viewing, string userId, CancellationToken cancellationToken = default)
		{
			if (viewing == null || string.IsNullOrWhiteSpace(userId))
				return LmsResult.Fail(LmsErrors.InvalidInput);

			var course = await _courses.GetVisibleByIdAsync(viewing.DepartmentId, viewing.LmsCourseId);
			var version = await _versions.GetVisibleByIdAsync(viewing.DepartmentId, viewing.LmsCourseVersionId);
			if (course == null || version == null)
				return LmsResult.Fail(LmsErrors.NotFound);

			var gate = await _gate.GetGateAsync(viewing.DepartmentId);
			var enrollment = await _enrollments.GetOpenAsync(viewing.DepartmentId, userId, course.LmsCourseId);
			var now = DateTime.UtcNow;
			// Round 10 A7: a member scanning in to a department course's crew viewing is being trained: their LMS seat (read at most once).
			bool? seated = null;
			async Task<bool> SeatedAsync() => !LmsLearnerSeats.Needed(course, userId) || (seated ??= await _gate.HoldsLearnerSeatAsync(viewing.DepartmentId, userId));
			if (enrollment == null)
			{
				if (!LmsLapseRules.CanAssignNew(gate.For(course.LmsCourseId), course.IsSystem))
					return LmsResult.Fail(course.IsSystem ? LmsErrors.NotAuthorized : LmsErrors.AddonRequired);
				if (!await SeatedAsync())
					return LmsResult.Fail(LmsErrors.NotLicensed);
				(enrollment, _) = await _enrollments.InsertOpenAsync(NewEnrollment(viewing.DepartmentId, course, version.LmsCourseVersionId, userId, viewing.StartedByUserId,
					LmsEnrollmentSources.CrewViewing, null, null), cancellationToken);
			}
			else if (enrollment.LmsCourseVersionId != version.LmsCourseVersionId)
			{
				if (enrollment.StartedOn.HasValue)
					// The member is mid-way through another version (R-L12): present, but the lesson of this version is not theirs to complete.
					return new LmsResult { Error = LmsErrors.RequirementNotMet, Enrollment = enrollment };
				var expected = enrollment.RowVersion;
				enrollment.LmsCourseVersionId = version.LmsCourseVersionId;
				await _enrollments.TryUpdateAsync(enrollment, expected, cancellationToken);
			}

			if (!LmsLapseRules.CanRun(gate.For(course.LmsCourseId), course.IsSystem, enrollment, now))
				return LmsResult.Fail(gate.IsLapsed ? LmsErrors.LapseWindowEnded : LmsErrors.AddonRequired);
			if (!await SeatedAsync())
				return new LmsResult { Error = LmsErrors.NotLicensed, Enrollment = enrollment };

			var outline = LmsCourseService.BuildOutline(course, version,
				await _modules.GetForVersionAsync(viewing.DepartmentId, version.LmsCourseVersionId), await _lessons.GetForVersionAsync(viewing.DepartmentId, version.LmsCourseVersionId));
			var lesson = outline.Lessons.FirstOrDefault(l => l.LmsLessonId == viewing.LmsLessonId);
			if (lesson == null)
				return LmsResult.Fail(LmsErrors.NotFound);

			var progressMap = (await _progress.GetForEnrollmentAsync(viewing.DepartmentId, enrollment.LmsEnrollmentId) ?? new List<LmsLessonProgress>())
				.GroupBy(p => p.LmsLessonId).ToDictionary(g => g.Key, g => g.First());
			progressMap.TryGetValue(lesson.LmsLessonId, out var progress);
			progress ??= new LmsLessonProgress
			{
				DepartmentId = viewing.DepartmentId, LmsEnrollmentId = enrollment.LmsEnrollmentId, LmsLessonId = lesson.LmsLessonId, UserId = enrollment.UserId, StartedOn = viewing.StartedOn
			};

			if (LmsCrewViewingRules.CanCreditLesson(lesson) && !LockedLessons(outline, progressMap).Contains(lesson.LmsLessonId) &&
				progress.Status != (int)LmsLessonProgressStatuses.Completed)
			{
				progress.Status = (int)LmsLessonProgressStatuses.Completed;
				progress.CompletedOn = now;
				progress.LmsCrewViewingId = viewing.LmsCrewViewingId;
				progress.WatchedPercent = 100;
				progress.SeatSeconds = Math.Max(progress.SeatSeconds, Math.Max(lesson.MinimumSeatSeconds, (int)Math.Min(int.MaxValue, (now - viewing.StartedOn).TotalSeconds)));
				progress.LastSeenOn = now;
				await _progress.SaveOrUpdateAsync(progress, cancellationToken, true);
				progressMap[lesson.LmsLessonId] = progress;
			}

			await TouchEnrollmentAsync(viewing.DepartmentId, enrollment, outline.Lessons.SkipWhile(l => l.LmsLessonId != lesson.LmsLessonId).Skip(1).FirstOrDefault()?.LmsLessonId ?? lesson.LmsLessonId, 0, now, cancellationToken);
			await EvaluateCompletionAsync(enrollment, outline, progressMap, false, cancellationToken);
			return new LmsResult { Course = course, Version = version, Enrollment = enrollment, Value = progress };
		}

		public async Task<LmsResult> RecordRuntimeOutcomeAsync(int departmentId, string userId, int lmsEnrollmentId, int lmsLessonId, bool satisfied, int totalSeconds,
			CancellationToken cancellationToken = default)
		{
			var (enrollment, outline, _, error) = await LoadAsync(departmentId, userId, lmsEnrollmentId);
			if (error != LmsErrors.None)
				return LmsResult.Fail(error);
			var lesson = outline.Lessons.FirstOrDefault(l => l.LmsLessonId == lmsLessonId);
			if (lesson == null || !IsRuntimeKind(lesson.Kind))
				return LmsResult.Fail(LmsErrors.NotFound);

			var progressMap = (await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? new List<LmsLessonProgress>())
				.GroupBy(p => p.LmsLessonId).ToDictionary(g => g.Key, g => g.First());
			if (LockedLessons(outline, progressMap).Contains(lmsLessonId))
				return LmsResult.Fail(LmsErrors.LessonLocked);

			var now = DateTime.UtcNow;
			progressMap.TryGetValue(lmsLessonId, out var progress);
			var before = progress?.SeatSeconds ?? 0;
			progress ??= new LmsLessonProgress
			{
				DepartmentId = departmentId, LmsEnrollmentId = enrollment.LmsEnrollmentId, LmsLessonId = lmsLessonId, UserId = enrollment.UserId,
				Status = (int)LmsLessonProgressStatuses.InProgress, StartedOn = now
			};
			// The runtime's own time (SCORM session times, cmi5 wall clock) only ever raises the seat time.
			progress.SeatSeconds = Math.Max(progress.SeatSeconds, Math.Max(0, totalSeconds));
			progress.LastSeenOn = now;
			var newlyCompleted = satisfied && progress.Status != (int)LmsLessonProgressStatuses.Completed;
			if (newlyCompleted)
			{
				progress.Status = (int)LmsLessonProgressStatuses.Completed;
				progress.CompletedOn = now;
			}
			await _progress.SaveOrUpdateAsync(progress, cancellationToken, true);
			progressMap[lmsLessonId] = progress;

			await TouchEnrollmentAsync(departmentId, enrollment, lmsLessonId, Math.Max(0, progress.SeatSeconds - before), now, cancellationToken);
			var completed = satisfied && await EvaluateCompletionAsync(enrollment, outline, progressMap, false, cancellationToken);
			return new LmsResult { Enrollment = enrollment, Value = progress, Count = completed ? 1 : 0 };
		}

		/// <summary>
		/// Completes the course when every required lesson is complete (or a pre-test was passed): the enrollment closes, one learning
		/// record is written (AcademyLesson for system content, LmsCourseCompletion otherwise; idempotent by the enrollment) and the
		/// version's certification is issued or renewed. True when the course completed now.
		/// </summary>
		internal async Task<bool> EvaluateCompletionAsync(LmsEnrollment enrollment, LmsCourseOutline outline, IDictionary<int, LmsLessonProgress> progress, bool passedPreTest,
			CancellationToken cancellationToken, TrainingCompletionRecording recording = null, DateTime? activityOn = null, DateTime? completedOn = null)
		{
			if (enrollment == null || !enrollment.IsOpen)
				return false;

			var now = DateTime.UtcNow;
			var recordingId = recording?.TrainingCompletionRecordingId;
			var ids = RecordingIds(outline, progress).Distinct().ToList();
			if (!recordingId.HasValue && ids.Count > 0)
			{
				if (ids.Count != 1 || outline.Lessons.Any(l => !progress.TryGetValue(l.LmsLessonId, out var row) ||
					row.Status != (int)LmsLessonProgressStatuses.Completed))
					return false;
				recordingId = ids[0];
			}

			LmsEnrollment fresh = null;
			if (recordingId.HasValue)
			{
				if (_recordings == null || !await _recordings.WithLockAsync(enrollment.DepartmentId, recordingId.Value, async current =>
				{
					if (!MatchesRecording(current, enrollment))
						return false;
					fresh = await SaveCompletionStateAsync(enrollment, outline, progress, passedPreTest, completedOn ?? now, activityOn ?? now, current, cancellationToken);
					if (fresh == null)
						return false;
					await RecordCompletionAsync(fresh, outline, cancellationToken, current);
					return await LinkRecordingAsync(current, fresh, cancellationToken);
				}, cancellationToken))
					return false;
			}
			else
			{
				fresh = await SaveCompletionStateAsync(enrollment, outline, progress, passedPreTest, completedOn ?? now, activityOn ?? now, null, cancellationToken);
				if (fresh == null)
					return false;
				await RecordCompletionAsync(fresh, outline, cancellationToken);
			}

			// The enrollment's compare-and-set closed it and its recording link has committed.
			if (!LmsExternalLearnerIds.IsExternal(fresh.UserId))
				ContentWorkflowContext.Publish(_eventAggregator, LmsWorkflowEvents.Completed(fresh, outline.Course, outline.Version, now));
			if (!outline.Course.IsSystem && LmsExternalLearnerIds.IsExternal(fresh.UserId))
				await AnnounceExternalCompletionAsync(fresh, outline);
			if (!outline.Course.IsSystem)
				await QueueXapiAsync(new LmsXapiEvent
				{
					DepartmentId = fresh.DepartmentId, UserId = fresh.UserId, VerbId = LmsXapiVerbs.Completed, LmsCourseId = outline.Course.LmsCourseId,
					CourseTitle = outline.Version?.Title ?? outline.Course.Title, Completion = true, DurationSeconds = fresh.SeatSeconds, OccurredOn = fresh.CompletedOn ?? now
				}, cancellationToken);
			return true;
		}

		private static bool MatchesRecording(TrainingCompletionRecording recording, LmsEnrollment enrollment) =>
			recording is { IsVoided: false } && recording.TargetKind == (int)TrainingCompletionRecordingTargets.Course &&
			recording.TargetId == enrollment.LmsCourseId && recording.TargetVersionId == enrollment.LmsCourseVersionId &&
			(!recording.EnrollmentId.HasValue || recording.EnrollmentId == enrollment.LmsEnrollmentId) &&
			string.Equals(recording.UserId, enrollment.UserId, StringComparison.OrdinalIgnoreCase);

		private static IEnumerable<int> RecordingIds(LmsCourseOutline outline, IDictionary<int, LmsLessonProgress> progress)
		{
			foreach (var lesson in outline.Lessons)
				if (progress.TryGetValue(lesson.LmsLessonId, out var row) && row.RecordedCompletionId is int recordingId)
					yield return recordingId;
		}

		private async Task<LmsEnrollment> SaveCompletionStateAsync(LmsEnrollment enrollment, LmsCourseOutline outline, IDictionary<int, LmsLessonProgress> progress,
			bool passedPreTest, DateTime completedOn, DateTime activityOn, TrainingCompletionRecording recording, CancellationToken cancellationToken)
		{
			var required = outline.Lessons.Where(l => l.IsRequired && !l.IsPreTest).ToList();
			if (required.Count == 0)
				required = outline.Lessons.Where(l => !l.IsPreTest).ToList();

			var fresh = enrollment;
			for (var attempt = 0; attempt < 3 && fresh != null; attempt++)
			{
				if (!fresh.IsOpen || fresh.LmsCourseVersionId != outline.Version.LmsCourseVersionId)
					return null;
				if (RecordingIds(outline, progress).Any(id => id != recording?.TrainingCompletionRecordingId))
					return null;

				var done = required.Count(l => progress.TryGetValue(l.LmsLessonId, out var p) && p.Status == (int)LmsLessonProgressStatuses.Completed);
				var complete = recording != null || passedPreTest || (required.Count > 0 && done == required.Count);
				var expected = fresh.RowVersion;
				fresh.ProgressPercent = complete ? 100 : required.Count == 0 ? 0 : (int)Math.Floor(done * 100.0 / required.Count);
				fresh.StartedOn ??= activityOn;
				if (fresh.LastActivityOn == null || fresh.LastActivityOn < activityOn)
					fresh.LastActivityOn = activityOn;
				if (complete)
				{
					fresh.Status = (int)LmsEnrollmentStatuses.Completed;
					fresh.IsOpen = false;
					fresh.CompletedOn = recording != null && recording.CompletedOn != default && recording.CompletedOn < completedOn
						? recording.CompletedOn : completedOn;
					fresh.TestedOut = passedPreTest && done < required.Count;
					if (recording != null)
					{
						fresh.CompletionMethod = (int)LearningCompletionMethods.RecordedByOther;
						fresh.RecordedCompletionId = recording.TrainingCompletionRecordingId;
					}
				}
				else if (fresh.Status == (int)LmsEnrollmentStatuses.NotStarted)
				{
					fresh.Status = (int)LmsEnrollmentStatuses.InProgress;
				}

				if (await _enrollments.TryUpdateAsync(fresh, expected, cancellationToken))
					return complete ? fresh : null;
				fresh = await _enrollments.GetByIdForDepartmentAsync(enrollment.DepartmentId, enrollment.LmsEnrollmentId, cancellationToken);
				progress = (await _progress.GetForEnrollmentAsync(enrollment.DepartmentId, enrollment.LmsEnrollmentId, cancellationToken) ?? []).ToDictionary(p => p.LmsLessonId);
			}
			return null;
		}

		/// <summary>The transcript entry and the certification of a completed enrollment. Non-fatal: a failure is logged and the completion stands.</summary>
		internal async Task<bool> RecordCompletionAsync(LmsEnrollment enrollment, LmsCourseOutline outline, CancellationToken cancellationToken,
			TrainingCompletionRecording recording = null, int? existingRecordId = null)
		{
			var course = outline.Course;
			var version = outline.Version;
			var oldRecord = enrollment.LearningRecordId;
			var oldCertification = enrollment.PersonnelCertificationId;
			var changed = !oldRecord.HasValue && existingRecordId.HasValue;
			enrollment.LearningRecordId ??= existingRecordId;
			try
			{
				if (!enrollment.LearningRecordId.HasValue)
				{
					var categoryId = course.IsSystem ? await EnsureAcademyCategoryAsync(enrollment.DepartmentId, cancellationToken) : version.CategoryId;
					var lessonId = AcademyCourseManifest.LessonIdFromSystemKey(course.SystemKey);
					var draft = new LearningRecordDraft
					{
						UserId = enrollment.UserId,
						Title = LmsCourseService.Truncate(version.Title ?? course.Title, LearningRecord.MaxTitleLength),
						CourseCode = course.IsSystem ? (lessonId == null ? null : "RG-ACADEMY-" + lessonId) : course.Code,
						CompletedOn = enrollment.CompletedOn ?? DateTime.UtcNow,
						StartedOn = enrollment.StartedOn,
						EndedOn = enrollment.CompletedOn,
						Hours = version.Hours,
						CategoryId = categoryId,
						MethodOfTraining = (int)MethodsOfTraining.Online,
						CeProvider = course.IsSystem ? null : version.CeProvider,
						CeCourseNumber = course.IsSystem ? null : version.CeCourseNumber,
						Tags = course.Tags,
						Notes = version.Label == null ? null : "v" + version.Label + (enrollment.TestedOut ? " (test-out)" : string.Empty),
						Status = LearningRecordStatuses.Verified
					};
					// Round 7B: a completion an instructor recorded says so on the transcript (never the member's own).
					if (enrollment.CompletionMethod == (int)LearningCompletionMethods.RecordedByOther)
					{
						draft.CompletionMethod = enrollment.CompletionMethod;
						draft.RecordedCompletionId = enrollment.RecordedCompletionId;
						draft.RecordedByUserId = recording?.RecordedByUserId;
						draft.RecordedOn = recording?.RecordedOn;
					}
					var kind = course.IsSystem ? LearningRecordSourceKinds.AcademyLesson : LearningRecordSourceKinds.LmsCourseCompletion;
					var written = await _learningRecords.WriteSourceAsync(enrollment.DepartmentId, kind, SourceRefFor(enrollment), new[] { draft },
						recording?.RecordedByUserId ?? enrollment.UserId, cancellationToken);
					var record = written?.Records?.FirstOrDefault(r => !r.IsVoided);
					if (record == null && _recordRepository != null)
						record = (await _recordRepository.GetBySourceAsync(enrollment.DepartmentId, (int)kind, SourceRefFor(enrollment), cancellationToken))?.LastOrDefault(r => !r.IsVoided);
					if (record != null && enrollment.LearningRecordId != record.LearningRecordId)
					{
						enrollment.LearningRecordId = record.LearningRecordId;
						changed = true;
					}
				}
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Logging.LogException(ex, $"The learning record of LMS enrollment {enrollment.LmsEnrollmentId} could not be written.");
			}

			// An external learner (T5) holds no personnel certification: their certificate is the learning record.
			if (enrollment.LearningRecordId.HasValue && !enrollment.PersonnelCertificationId.HasValue &&
				!course.IsSystem && version.IssuesCertificationTypeId.HasValue && !LmsExternalLearnerIds.IsExternal(enrollment.UserId))
			{
				try
				{
					// Round 9A: ledgered with the enrolment and its learning record, so a void of the completion takes the certification back.
					var certificationId = await IssueOrRenewCertificationAsync(enrollment.DepartmentId, enrollment.UserId, version.IssuesCertificationTypeId.Value,
						enrollment.CompletedOn ?? DateTime.UtcNow, LmsCertificationIssueSources.CourseCompletion, SourceRefFor(enrollment),
						[enrollment.LearningRecordId.Value], recording?.RecordedByUserId ?? enrollment.UserId,
						cancellationToken);
					if (certificationId.HasValue && enrollment.PersonnelCertificationId != certificationId)
					{
						enrollment.PersonnelCertificationId = certificationId;
						changed = true;
					}
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Logging.LogException(ex, $"The certification of LMS enrollment {enrollment.LmsEnrollmentId} could not be issued.");
				}
			}

			if (!changed)
				return false;
			var expected = enrollment.RowVersion;
			if (await _enrollments.TryUpdateAsync(enrollment, expected, cancellationToken))
				return true;
			enrollment.LearningRecordId = oldRecord;
			enrollment.PersonnelCertificationId = oldCertification;
			return false;
		}

		public async Task<int> RepairCompletionsAsync(CancellationToken cancellationToken = default)
		{
			var repaired = 0;
			var afterId = 0;
			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var candidates = await _enrollments.GetCompletionRepairCandidatesAsync(afterId, ReminderBatch, cancellationToken);
				if (candidates == null || candidates.Count == 0)
					return repaired;

				foreach (var candidate in candidates)
				{
					cancellationToken.ThrowIfCancellationRequested();
					afterId = candidate.LmsEnrollmentId;
					try
					{
						var (enrollment, outline, _, _) = await LoadAsync(candidate.DepartmentId, candidate.UserId, candidate.LmsEnrollmentId, requireRun: false,
							cancellationToken: cancellationToken);
						if (enrollment == null || outline == null)
							continue;
						if (enrollment.Status == (int)LmsEnrollmentStatuses.Completed)
						{
							var saved = enrollment.RecordedCompletionId.HasValue
								? _recordings != null && await _recordings.WithLockAsync(enrollment.DepartmentId, enrollment.RecordedCompletionId.Value,
									recording => MatchesRecording(recording, enrollment)
										? RepairCompletionLinksAsync(enrollment, outline, recording, cancellationToken) : Task.FromResult(false), cancellationToken)
								: await RepairCompletionLinksAsync(enrollment, outline, null, cancellationToken);
							if (saved)
								repaired++;
							continue;
						}

						var progress = (await _progress.GetForEnrollmentAsync(enrollment.DepartmentId, enrollment.LmsEnrollmentId, cancellationToken) ?? [])
							.ToDictionary(p => p.LmsLessonId);
						// A request interrupted while marking a roster completion may have already written lesson evidence.
						// Keep its provenance and wait for every lesson before recovering the instructor's completion.
						if (RecordingIds(outline, progress).Any())
						{
							if (await EvaluateCompletionAsync(enrollment, outline, progress, false, cancellationToken))
								repaired++;
							continue;
						}

						var assessments = outline.Lessons.Where(l => l.Kind == (int)LmsLessonKinds.Assessment).Select(l => l.LmsLessonId).ToArray();
						var passed = assessments.Length == 0 ? [] :
							(await _attempts.GetForUserLessonsAsync(enrollment.DepartmentId, enrollment.UserId, assessments, cancellationToken) ?? [])
							.Where(a => a.LmsEnrollmentId == enrollment.LmsEnrollmentId && a.Passed == true).ToList();
						foreach (var attempt in passed)
						{
							if ((attempt.IsPreTest || !progress.TryGetValue(attempt.LmsLessonId, out var row) || row.Status != (int)LmsLessonProgressStatuses.Completed) &&
								await CompleteAttemptAsync(attempt, recovering: true, cancellationToken))
							{
								repaired++;
								break;
							}
						}
						if (passed.Count != 0)
							progress = (await _progress.GetForEnrollmentAsync(enrollment.DepartmentId, enrollment.LmsEnrollmentId, cancellationToken) ?? []).ToDictionary(p => p.LmsLessonId);
						var activityOn = outline.Lessons.Select(l => progress.TryGetValue(l.LmsLessonId, out var row) &&
							row.Status == (int)LmsLessonProgressStatuses.Completed ? row.CompletedOn ?? row.LastSeenOn : null).Max();
						if (await EvaluateCompletionAsync(enrollment, outline, progress, false, cancellationToken,
							activityOn: activityOn ?? enrollment.LastActivityOn ?? enrollment.StartedOn ?? enrollment.AssignedOn, completedOn: activityOn))
							repaired++;
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						Logging.LogException(ex, $"LMS enrollment {candidate.LmsEnrollmentId} could not be reconciled.");
					}
				}
			}
		}

		private async Task<bool> RepairCompletionLinksAsync(LmsEnrollment enrollment, LmsCourseOutline outline, TrainingCompletionRecording recording,
			CancellationToken cancellationToken)
		{
			var kind = outline.Course.IsSystem ? LearningRecordSourceKinds.AcademyLesson : LearningRecordSourceKinds.LmsCourseCompletion;
			var records = _recordRepository == null ? null : await _recordRepository.GetBySourceAsync(enrollment.DepartmentId, (int)kind, SourceRefFor(enrollment), cancellationToken);
			var active = records?.LastOrDefault(r => !r.IsVoided);
			if (active == null && records?.Any(r => r.LearningRecordId == enrollment.LearningRecordId ||
				(enrollment.RecordedCompletionId.HasValue
					? r.RecordedCompletionId == enrollment.RecordedCompletionId
					: !r.RecordedCompletionId.HasValue && (enrollment.CompletedOn == null || r.CompletedOn >= enrollment.CompletedOn))) == true)
				return false;

			var saved = await RecordCompletionAsync(enrollment, outline, cancellationToken, recording, active?.LearningRecordId);
			if (recording == null || (recording.EnrollmentId == enrollment.LmsEnrollmentId &&
				recording.LearningRecordId == enrollment.LearningRecordId && recording.PersonnelCertificationId == enrollment.PersonnelCertificationId))
				return saved;
			return await LinkRecordingAsync(recording, enrollment, cancellationToken);
		}

		private Task<bool> LinkRecordingAsync(TrainingCompletionRecording recording, LmsEnrollment enrollment, CancellationToken cancellationToken) =>
			_recordings.TryLinkEnrollmentAsync(enrollment.DepartmentId, recording.TrainingCompletionRecordingId, enrollment.LmsEnrollmentId,
				enrollment.LearningRecordId, enrollment.PersonnelCertificationId, cancellationToken);

		/// <summary>The learning-record source key of an enrollment (one record per enrollment, R-T1).</summary>
		public static string SourceRefFor(LmsEnrollment enrollment) => "lms-enrollment:" + enrollment.LmsEnrollmentId.ToString(CultureInfo.InvariantCulture);

		/// <summary>
		/// Issues the certification a completion grants, or renews the member's record of that type (T2 item 6): the new expiry runs
		/// from the completion by the type's validity; a type that requires verification leaves the record PendingVerification.
		/// </summary>
		public Task<int?> IssueOrRenewCertificationAsync(int departmentId, string userId, int certificationTypeId, DateTime completedOnUtc, CancellationToken cancellationToken = default) =>
			IssueOrRenewCertificationAsync(departmentId, userId, certificationTypeId, completedOnUtc, LmsCertificationIssueSources.CourseCompletion, null, Array.Empty<int>(), userId,
				cancellationToken);

		/// <summary>
		/// Round 9A: the issuance engine (<see cref="ILmsCertificationIssuanceService"/>) issues or renews: the expiry from the type's validity
		/// rule on the department's local date, the ledger row that lets a void take it back, the member's notice and the workflow event.
		/// Returns the member's record of the type (also when nothing needed renewing), or null when the type cannot be issued.
		/// </summary>
		public async Task<int?> IssueOrRenewCertificationAsync(int departmentId, string userId, int certificationTypeId, DateTime completedOnUtc, LmsCertificationIssueSources source,
			string sourceRefId, IReadOnlyCollection<int> basisRecordIds, string actorUserId, CancellationToken cancellationToken = default)
		{
			if (LmsExternalLearnerIds.IsExternal(userId) || _certificationIssuance == null)
				return null;
			var result = await _certificationIssuance.IssueOrRenewAsync(new LmsCertificationIssueRequest
			{
				DepartmentId = departmentId,
				UserId = userId,
				CertificationTypeId = certificationTypeId,
				CompletedOnUtc = completedOnUtc,
				Source = source,
				SourceRefId = sourceRefId,
				BasisRecordIds = basisRecordIds ?? Array.Empty<int>(),
				ActorUserId = actorUserId ?? userId
			}, cancellationToken);
			return result?.Skipped == "type_invalid" ? null : result?.CertificationId;
		}

		public async Task<LmsResult> RecordCompletionForMemberAsync(int departmentId, int lmsCourseId, string userId, TrainingCompletionRecording recording,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || recording == null || recording.TrainingCompletionRecordingId <= 0)
				return LmsResult.Fail(LmsErrors.InvalidInput);
			var course = await _courses.GetVisibleByIdAsync(departmentId, lmsCourseId);
			if (course == null || course.IsDeleted || course.IsSystem || course.DepartmentId != departmentId || course.Status != (int)ProtocolStatuses.Published ||
				!course.CurrentVersionId.HasValue)
				return LmsResult.Fail(LmsErrors.NotFound);
			var version = await _versions.GetVisibleByIdAsync(departmentId, course.CurrentVersionId.Value);
			if (version == null)
				return LmsResult.Fail(LmsErrors.NotFound);
			var gate = await _gate.GetGateAsync(departmentId);
			if (!LmsLapseRules.CanAssignNew(gate.For(course.LmsCourseId), false))
				return LmsResult.Fail(LmsErrors.AddonRequired);
			// The first completion stands: a member who completed the current version keeps their own.
			if (await _enrollments.HasCompletedVersionAsync(userId, version.LmsCourseVersionId))
				return LmsResult.Fail(LmsErrors.AlreadySubmitted);

			var enrollment = await _enrollments.GetOpenAsync(departmentId, userId, course.LmsCourseId);
			if (enrollment == null)
			{
				(enrollment, _) = await _enrollments.InsertOpenAsync(NewEnrollment(departmentId, course, version.LmsCourseVersionId, userId, recording.RecordedByUserId,
					LmsEnrollmentSources.RecordedCompletion, null, null), cancellationToken);
			}
			else if (enrollment.LmsCourseVersionId != version.LmsCourseVersionId)
			{
				// Completed together on the current version: the open enrolment moves to it (its earlier version's progress does not count).
				var expected = enrollment.RowVersion;
				enrollment.LmsCourseVersionId = version.LmsCourseVersionId;
				enrollment.CurrentLessonId = null;
				if (!await _enrollments.TryUpdateAsync(enrollment, expected, cancellationToken))
					return LmsResult.Fail(LmsErrors.StaleCopy);
			}
			if (enrollment == null || !enrollment.IsOpen)
				return LmsResult.Fail(LmsErrors.StaleCopy);

			var outline = LmsCourseService.BuildOutline(course, version,
				await _modules.GetForVersionAsync(departmentId, version.LmsCourseVersionId), await _lessons.GetForVersionAsync(departmentId, version.LmsCourseVersionId));
			if (!outline.Lessons.Any())
				return LmsResult.Fail(LmsErrors.NotFound);

			// Attach the enrollment before staging its evidence, so a void can remove the right rows even before completion.
			Dictionary<int, LmsLessonProgress> progressMap = null;
			if (_recordings == null || !await _recordings.WithLockAsync(departmentId, recording.TrainingCompletionRecordingId, async current =>
			{
				enrollment = await _enrollments.GetByIdForDepartmentAsync(departmentId, enrollment.LmsEnrollmentId, cancellationToken);
				if (enrollment == null || !enrollment.IsOpen || !MatchesRecording(current, enrollment))
					return false;

				var now = DateTime.UtcNow;
				var expected = enrollment.RowVersion;
				enrollment.StartedOn ??= now;
				if (!await _enrollments.TryUpdateAsync(enrollment, expected, cancellationToken))
					return false;
				progressMap = (await _progress.GetForEnrollmentAsync(departmentId, enrollment.LmsEnrollmentId, cancellationToken) ?? [])
					.ToDictionary(p => p.LmsLessonId);
				// The versioned enrollment update serializes this check against other instructors staging the same enrollment.
				if (RecordingIds(outline, progressMap).Any(id => id != current.TrainingCompletionRecordingId) ||
					!await LinkRecordingAsync(current, enrollment, cancellationToken))
					return false;
				foreach (var lesson in outline.Lessons)
				{
					progressMap.TryGetValue(lesson.LmsLessonId, out var progress);
					if (progress?.Status == (int)LmsLessonProgressStatuses.Completed)
						continue;
					progress ??= new LmsLessonProgress
					{
						DepartmentId = departmentId, LmsEnrollmentId = enrollment.LmsEnrollmentId, LmsLessonId = lesson.LmsLessonId, UserId = enrollment.UserId, StartedOn = now
					};
					progress.Status = (int)LmsLessonProgressStatuses.Completed;
					progress.CompletedOn = now;
					progress.LastSeenOn = now;
					progress.RecordedCompletionId = recording.TrainingCompletionRecordingId;
					await _progress.SaveOrUpdateAsync(progress, cancellationToken, true);
					progressMap[lesson.LmsLessonId] = progress;
				}
				return true;
			}, cancellationToken))
				return LmsResult.Fail(LmsErrors.StaleCopy);

			var completed = await EvaluateCompletionAsync(enrollment, outline, progressMap, false, cancellationToken, recording);
			var stored = await _enrollments.GetByIdForDepartmentAsync(departmentId, enrollment.LmsEnrollmentId) ?? enrollment;
			if (!completed && stored.RecordedCompletionId != recording.TrainingCompletionRecordingId)
				return new LmsResult { Error = stored.Status == (int)LmsEnrollmentStatuses.Completed ? LmsErrors.AlreadySubmitted : LmsErrors.RequirementNotMet,
					Course = course, Version = version, Enrollment = stored };
			// Audited by the recording itself (TrainingCompletionRecorded) with this enrolment and the record it wrote.
			return new LmsResult { Course = course, Version = version, Enrollment = stored, Count = completed ? 1 : 0 };
		}

		/// <summary>Round 7B (trigger 247): an external learner completed a department course; ids only, never the learner's name or address.</summary>
		private async Task AnnounceExternalCompletionAsync(LmsEnrollment enrollment, LmsCourseOutline outline)
		{
			try
			{
				var learner = _externalLearners == null ? null : await _externalLearners.GetByLearnerUserIdAsync(enrollment.DepartmentId, enrollment.UserId);
				_eventAggregator?.SendMessage(new ExternalLearnerWorkflowEvent
				{
					DepartmentId = enrollment.DepartmentId,
					Change = ExternalLearnerWorkflowChanges.CompletedCourse,
					LearnerId = learner?.LmsExternalLearnerId ?? 0,
					LearnerUserId = enrollment.UserId,
					Source = learner == null ? null : ((LmsExternalLearnerSources)learner.Source).ToString(),
					Subject = "Course",
					CourseId = outline.Course.LmsCourseId,
					Title = outline.Version?.Title ?? outline.Course.Title,
					Status = "Completed",
					CompletedOn = enrollment.CompletedOn,
					LearningRecordId = enrollment.LearningRecordId,
					OccurredOn = DateTime.UtcNow
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "The external learner completion event could not be raised.");
			}
		}

		/// <summary>The department's "Systems training" category (no CE) for Academy completions, created on first use (§15 A1).</summary>
		private async Task<int?> EnsureAcademyCategoryAsync(int departmentId, CancellationToken cancellationToken)
		{
			var categories = await _learningRecordService.GetCategoriesAsync(departmentId) ?? new List<TrainingCategory>();
			var category = categories.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.ExternalCode, AcademyCourseManifest.CategoryCode, StringComparison.OrdinalIgnoreCase));
			if (category != null)
				return category.TrainingCategoryId;

			// The category name is department data: written in the managing member's language.
			var managing = (await _departmentsService.GetDepartmentByIdAsync(departmentId, false))?.ManagingUserId;
			var language = string.IsNullOrWhiteSpace(managing) ? null : (await _profiles.GetProfileByUserIdAsync(managing))?.Language;
			var saved = await _learningRecordService.SaveCategoryAsync(new TrainingCategory
			{
				DepartmentId = departmentId,
				Name = LmsText.Get("Academy.CategoryName", language),
				Code = AcademyCourseManifest.CategoryCode,
				ExternalCode = AcademyCourseManifest.CategoryCode,
				Kind = (int)TrainingCategoryKinds.Custom,
				Description = LmsText.Get("Academy.CategoryDescription", language),
				CreatedOn = DateTime.UtcNow
			}, null, cancellationToken);
			return saved?.TrainingCategoryId;
		}

		#endregion Completion

		#region Worker 88

		public async Task<int> SendInProgressRemindersAsync(DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var sent = 0;
			var idle = utcNow.AddDays(-Math.Max(1, Config.LmsConfig.InProgressReminderIdleDays));
			// Every due row, a page at a time: rows skipped below (no seat, a lapsed department, a member who left) stay due, and a page full of
			// them must not hide the ones that can be reminded.
			var due = new List<LmsEnrollment>();
			while (true)
			{
				var page = await _enrollments.GetReminderDueAsync(idle, due.Count == 0 ? 0 : due[^1].LmsEnrollmentId, ReminderBatch) ?? new List<LmsEnrollment>();
				due.AddRange(page);
				if (page.Count < ReminderBatch)
					break;
			}

			var claimed = 0;
			foreach (var department in due.GroupBy(e => e.DepartmentId))
			{
				try
				{
					// R-L9: due work first, then one gate answer per department per run.
					var gate = await _gate.GetGateAsync(department.Key);
					var dept = await _departmentsService.GetDepartmentByIdAsync(department.Key, false);
					if (dept == null)
						continue;
					var active = await _departmentsService.GetActiveMemberUserIdsAsync(department.Key) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					var courses = (await _courses.GetVisibleByIdsAsync(department.Key, department.Select(e => e.LmsCourseId)) ?? new List<LmsCourse>()).ToDictionary(c => c.LmsCourseId);
					var canTransmit = ConfigHelper.CanTransmit(department.Key);
					string number = null;
					HashSet<string> seatHolders = null;

					foreach (var enrollment in department)
					{
						// One run sends at most one batch, as before; the rest goes with the next run.
						if (claimed >= ReminderBatch)
							return sent;
						if (!courses.TryGetValue(enrollment.LmsCourseId, out var course) || !active.Contains(enrollment.UserId) ||
							!LmsLapseRules.CanRun(gate.For(course.LmsCourseId), course.IsSystem, enrollment, utcNow))
							continue;
						// Round 10 A7: no reminder to take a department course the member cannot run without an LMS seat (one read per department).
						if (LmsLearnerSeats.Needed(course, enrollment.UserId))
						{
							seatHolders ??= await _gate.GetLearnerSeatHoldersAsync(department.Key) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
							if (!seatHolders.Contains(enrollment.UserId))
								continue;
						}
						// Claim first: a second worker run never sends the same reminder twice.
						if (!await _enrollments.ClaimReminderAsync(department.Key, enrollment.LmsEnrollmentId, enrollment.ReminderSentOn, utcNow, cancellationToken))
							continue;
						claimed++;
						if (!canTransmit)
							continue;

						number ??= await _settingsService.GetTextToCallNumberForDepartmentAsync(department.Key);
						var language = (await _profiles.GetProfileByUserIdAsync(enrollment.UserId))?.Language;
						var link = (Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/') + "/User/Courses/Play/" + enrollment.LmsEnrollmentId.ToString(CultureInfo.InvariantCulture);
						var message = string.Format(LmsText.Culture(language), LmsText.Get("Notify.InProgressReminder", language), course.Title, link);
						await _communicationService.Value.SendNotificationAsync(enrollment.UserId, department.Key, message, number, dept, LmsText.Get("Notify.InProgressReminder.Title", language));
						sent++;
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"LMS in-progress reminders failed for department {department.Key}.");
				}
			}

			return sent;
		}

		#endregion Worker 88

		#region Helpers

		private async Task NotifyAssignedAsync(int departmentId, LmsCourse course, IEnumerable<string> userIds)
		{
			if (!ConfigHelper.CanTransmit(departmentId))
				return;
			try
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
				if (department == null)
					return;
				var number = await _settingsService.GetTextToCallNumberForDepartmentAsync(departmentId);
				var link = (Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/') + "/User/Courses/My";
				foreach (var userId in userIds)
				{
					var language = (await _profiles.GetProfileByUserIdAsync(userId))?.Language;
					var message = string.Format(LmsText.Culture(language), LmsText.Get("Notify.CourseAssigned", language), course.Title, link);
					await _communicationService.Value.SendNotificationAsync(userId, departmentId, message, number, department, LmsText.Get("Notify.CourseAssigned.Title", language));
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "LMS assignment notifications failed.");
			}
		}

		private void Audit(int departmentId, string userId, AuditLogTypes type, string after)
		{
			_eventAggregator?.SendMessage<AuditEvent>(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = userId,
				Type = type,
				After = after,
				Successful = true,
				ServerName = Environment.MachineName
			});
		}

		#endregion Helpers
	}
}
