using System;
using System.Collections.Generic;

namespace Resgrid.Model.DepartmentTasks
{
	/// <summary>Create a task (manual, SM10a). A Person audience equal to the actor is a self task (D35: no seat needed).</summary>
	public sealed class DepartmentTaskInput
	{
		public string Title { get; set; }
		public string Description { get; set; }
		public string CategoryId { get; set; }
		public int? Priority { get; set; }
		public DateTime? DueOn { get; set; }
		public int AudienceKind { get; set; } = (int)DepartmentTaskAudienceKinds.Person;
		public string AudienceId { get; set; }
		public int SourceKind { get; set; } = (int)DepartmentTaskSourceKinds.Manual;
		public string SourceRef { get; set; }
		public string SourceLabel { get; set; }
		public int? CallId { get; set; }
		/// <summary>The client's id for the create, so a resent request is stored once (Omni offline).</summary>
		public string RequestId { get; set; }
	}

	/// <summary>Edit the operational fields and the description of an open task (creator or manager).</summary>
	public sealed class DepartmentTaskEdit
	{
		public string Title { get; set; }
		public string Description { get; set; }
		public string CategoryId { get; set; }
		public int Priority { get; set; }
		public DateTime? DueOn { get; set; }
		public int Revision { get; set; }
	}

	public sealed class DepartmentTaskCategoryInput
	{
		public string Name { get; set; }
		public string Color { get; set; }
		public int SortOrder { get; set; }
		public int DefaultPriority { get; set; } = (int)DepartmentTaskPriorities.Normal;
		public bool RequiresVerification { get; set; }
		public bool VerifierMustDiffer { get; set; } = true;
		public bool CompletionNoteRequired { get; set; }
		public bool CompletionPhotoRequired { get; set; }
		public int? CompletionSignatureLevel { get; set; }
		public int DueSoonMinutes { get; set; } = 60;
		public List<DepartmentTaskEscalationStep> Escalation { get; set; } = new List<DepartmentTaskEscalationStep>();
		public bool IsArchived { get; set; }
		public int Revision { get; set; }
	}

	/// <summary>Which tasks a list shows.</summary>
	public enum DepartmentTaskLanes
	{
		/// <summary>Assigned to me as a person, or claimed by me.</summary>
		Mine = 1,
		/// <summary>Unclaimed tasks for a role, group or unit I belong to.</summary>
		MyAudiences = 2,
		/// <summary>Created by me for others.</summary>
		CreatedByMe = 3,
		/// <summary>The supervisor board (managers only).</summary>
		Board = 4
	}

	public sealed class DepartmentTaskQuery
	{
		public DepartmentTaskLanes Lane { get; set; } = DepartmentTaskLanes.Mine;
		/// <summary>Null: open work (Open, InProgress, Blocked) plus Done awaiting verification.</summary>
		public List<int> States { get; set; }
		public string CategoryId { get; set; }
		public int? AudienceKind { get; set; }
		public string AudienceId { get; set; }
		public bool OverdueOnly { get; set; }
		/// <summary>Only Done tasks whose category requires verification (the board's "awaiting verification" tile), before the count and page.</summary>
		public bool AwaitingVerificationOnly { get; set; }
		/// <summary>Only open work whose owner (claimer, else the Person audience) is no longer an active member (the board's "needs an owner"
		/// tile), before the count and page.</summary>
		public bool OwnerInactiveOnly { get; set; }
		public int Skip { get; set; }
		public int Take { get; set; } = 50;
	}

	/// <summary>A list row: operational fields only (no description), so lists never need an ADP grant.</summary>
	public sealed class DepartmentTaskSummary
	{
		public string Id { get; set; }
		public string DisplayNumber { get; set; }
		public string Title { get; set; }
		public string CategoryId { get; set; }
		public string CategoryName { get; set; }
		public string CategoryColor { get; set; }
		public int Priority { get; set; }
		public int State { get; set; }
		public DateTime? DueOn { get; set; }
		public bool Overdue { get; set; }
		public int AudienceKind { get; set; }
		public string AudienceId { get; set; }
		public string AudienceLabel { get; set; }
		public string ClaimedByUserId { get; set; }
		public string ClaimedByName { get; set; }
		public string CreatedBy { get; set; }
		public DateTime CreatedOn { get; set; }
		public int SourceKind { get; set; }
		/// <summary>The source's reference (a call id, a violation id, "{completionId}:{itemId}", "{recordId}:{sectionKey}:{rowKey}"); null for manual tasks.</summary>
		public string SourceRef { get; set; }
		public string SourceLabel { get; set; }
		public bool OwnerInactive { get; set; }
		public bool AwaitingVerification { get; set; }
		public int Revision { get; set; }
	}

	/// <summary>The detail page: the summary, the private text (revealed, or redacted when the department is protected and no grant was
	/// given), the timeline, and what the actor may do.</summary>
	public sealed class DepartmentTaskDetail
	{
		public DepartmentTaskSummary Task { get; set; }
		public string Description { get; set; }
		public string CompletionNote { get; set; }
		public string BlockReason { get; set; }
		public string CancelNote { get; set; }
		/// <summary>True when the private text is shown as the redaction placeholder (protected department, no grant).</summary>
		public bool PrivateRedacted { get; set; }
		public bool RequiresVerification { get; set; }
		public bool CompletionNoteRequired { get; set; }
		public string CompletedByUserId { get; set; }
		public DateTime? CompletedOn { get; set; }
		public string VerifiedByUserId { get; set; }
		public DateTime? VerifiedOn { get; set; }
		public int? CancelKind { get; set; }
		public string PromotedWorkOrderId { get; set; }
		public int? CallId { get; set; }
		// SM10b
		public string SourceRef { get; set; }
		public bool CompletionPhotoRequired { get; set; }
		/// <summary>Null: no signature; SignatureLevels Attest (1) or StepUp (2).</summary>
		public int? CompletionSignatureLevel { get; set; }
		public string CompletionSignatureId { get; set; }
		public string RecurrenceId { get; set; }
		public string RecurrenceTitle { get; set; }
		/// <summary>The recurrence's description (every occurrence shows it); REDACTED without a grant in a protected department.</summary>
		public string RecurrenceDescription { get; set; }
		public string OccurrenceKey { get; set; }
		public DepartmentTaskWorkOrderLink WorkOrder { get; set; }
		public List<DepartmentTaskFileView> Files { get; set; } = new List<DepartmentTaskFileView>();
		public List<DepartmentTaskTimelineEntry> Timeline { get; set; } = new List<DepartmentTaskTimelineEntry>();
		/// <summary>The timeline holds the newest entries only: earlier ones exist and are not shown.</summary>
		public bool TimelineTruncated { get; set; }
		public DepartmentTaskPermissions Can { get; set; } = new DepartmentTaskPermissions();
	}

	public sealed class DepartmentTaskTimelineEntry
	{
		public string Id { get; set; }
		public int Kind { get; set; }
		public int Step { get; set; }
		public int? FromState { get; set; }
		public int? ToState { get; set; }
		public string ActorUserId { get; set; }
		public string ActorName { get; set; }
		public string SubjectUserId { get; set; }
		public string Note { get; set; }
		public bool NoteRedacted { get; set; }
		public DateTime On { get; set; }
	}

	/// <summary>Per-task action flags (web buttons and Omni's per-item flags, §12.4 rule 7).</summary>
	public sealed class DepartmentTaskPermissions
	{
		public bool CanClaim { get; set; }
		public bool CanRelease { get; set; }
		public bool CanStart { get; set; }
		public bool CanBlock { get; set; }
		public bool CanUnblock { get; set; }
		public bool CanComplete { get; set; }
		public bool CanVerify { get; set; }
		public bool CanReturn { get; set; }
		public bool CanCancel { get; set; }
		public bool CanReopen { get; set; }
		public bool CanReassign { get; set; }
		public bool CanEdit { get; set; }
		public bool CanComment { get; set; }
		// SM10b
		public bool CanAttach { get; set; }
		/// <summary>A seated manager, open work, and Readiness Pro maintenance usable.</summary>
		public bool CanPromote { get; set; }
		/// <summary>An open recurrence occurrence a seated manager may skip.</summary>
		public bool CanSkip { get; set; }
	}

	/// <summary>What the actor may do in the module (navigation, buttons, Omni rights).</summary>
	public sealed class DepartmentTaskModuleAccess
	{
		/// <summary>Workforce.Pro and Workforce.Tasks on (the module is visible).</summary>
		public bool Offered { get; set; }
		/// <summary>Licensed (writes allowed); false while read-only after a lapse.</summary>
		public bool Writable { get; set; }
		public bool ReadOnly { get; set; }
		public bool InDunningGrace { get; set; }
		public bool HoldsSeat { get; set; }
		/// <summary>Manage tasks permission held (with a seat this opens the board, assigning to others and verifying).</summary>
		public bool HasManagePermission { get; set; }
		public bool CanManage => Writable && HoldsSeat && HasManagePermission;
		public bool IsDepartmentAdmin { get; set; }
	}

	/// <summary>Board tiles (counts that drill through).</summary>
	public sealed class DepartmentTaskBoardCounts
	{
		public int Open { get; set; }
		public int Overdue { get; set; }
		public int Blocked { get; set; }
		public int NeedsOwner { get; set; }
		public int AwaitingVerification { get; set; }
	}

	public sealed class DepartmentTaskPage
	{
		public List<DepartmentTaskSummary> Items { get; set; } = new List<DepartmentTaskSummary>();
		public int Total { get; set; }
		public int Skip { get; set; }
		public int Take { get; set; }
	}

	/// <summary>One member's open record work assignments shown read-only in My tasks (D36).</summary>
	public sealed class DepartmentTaskRecordWorkItem
	{
		public string AssignmentId { get; set; }
		public string RecordId { get; set; }
		public string Purpose { get; set; }
		public int State { get; set; }
		public DateTime? DueOn { get; set; }
		public string Label { get; set; }
	}

	/// <summary>What one sweep run did for a department (worker logging and tests).</summary>
	public sealed class DepartmentTaskSweepResult
	{
		public int RemindersSent { get; set; }
		public int Escalations { get; set; }
		public int OverdueRaised { get; set; }
		public int OwnersInactive { get; set; }
		/// <summary>SM10b: recurrence occurrences created as tasks this run.</summary>
		public int OccurrencesGenerated { get; set; }
	}

	// ---------------------------------------------------------------- SM10b: recurrence

	/// <summary>Create or edit a recurring task (Manage tasks + seat). Times are local "HH:mm" in <see cref="TimeZoneId"/>, comma separated.</summary>
	public sealed class DepartmentTaskRecurrenceInput
	{
		public string Title { get; set; }
		public string Description { get; set; }
		public string CategoryId { get; set; }
		public int? Priority { get; set; }
		public int AudienceKind { get; set; } = (int)DepartmentTaskAudienceKinds.Person;
		public string AudienceId { get; set; }
		/// <summary>ChecklistScheduleFrequency: PerShift 1, Daily 2, Weekly 3, Monthly 4, Quarterly 5, SemiAnnual 6, Annual 7 (OnDemand refused).</summary>
		public int Frequency { get; set; } = 2;
		public string TimeZoneId { get; set; }
		public DateTime StartDate { get; set; }
		public DateTime? EndDate { get; set; }
		public string TimesOfDay { get; set; } = "08:00";
		public int Weekdays { get; set; } = 127;
		public int DayOfMonth { get; set; } = 1;
		public int MonthOfYear { get; set; } = 1;
		public int DueAfterMinutes { get; set; } = 60;
		public string WorkshiftId { get; set; }
		public int? ShiftId { get; set; }
		/// <summary>PerShift on an SM3 crew's tours (a crew label); exclusive with <see cref="WorkshiftId"/> and <see cref="ShiftId"/>.</summary>
		public string Crew { get; set; }
		public bool IsActive { get; set; } = true;
		public int Revision { get; set; }
	}

	/// <summary>An SM3 crew a task can be for (the Crew audience) or a per-crew recurrence can follow, as the rotations show it now.</summary>
	public sealed class DepartmentTaskCrewChoice
	{
		public string Crew { get; set; }
		/// <summary>The shifts the crew label is bound to.</summary>
		public List<string> ShiftNames { get; set; } = new List<string>();
		public bool OnDutyNow { get; set; }
		public DateTime? NextWorkDay { get; set; }
	}

	/// <summary>A recurrence as the Recurring tab shows it: the row (Content blanked), its revealed description, labels, the next starts and its
	/// open occurrences (with Skip).</summary>
	public sealed class DepartmentTaskRecurrenceView
	{
		public DepartmentTaskRecurrence Recurrence { get; set; }
		public string Description { get; set; }
		public bool DescriptionRedacted { get; set; }
		public string CategoryName { get; set; }
		public string AudienceLabel { get; set; }
		/// <summary>The schedule's local times as "HH:mm,HH:mm".</summary>
		public string TimesOfDay { get; set; }
		public List<DateTime> NextStarts { get; set; } = new List<DateTime>();
		public List<DepartmentTaskSummary> Upcoming { get; set; } = new List<DepartmentTaskSummary>();
	}

	// ---------------------------------------------------------------- SM10b: files, completion policy, promote

	/// <summary>An uploaded file (PNG, JPEG or PDF up to 10 MB; re-encoded and scanned before it is stored).</summary>
	public sealed class DepartmentTaskFileUpload
	{
		public string FileName { get; set; }
		public string ContentType { get; set; }
		public byte[] Data { get; set; }
	}

	/// <summary>
	/// Completing a task under its category's policy: the note (CompletionNoteRequired), a photo uploaded with it or a file already on the task
	/// (<see cref="FileId"/>, CompletionPhotoRequired), and the signature proof (CompletionSignatureLevel: L1 the session, L2 a fresh step-up).
	/// </summary>
	public sealed class DepartmentTaskCompletionInput
	{
		public string Note { get; set; }
		public DepartmentTaskFileUpload File { get; set; }
		public string FileId { get; set; }
		/// <summary>Built by the web or API layer from server-side evidence only (never the request body).</summary>
		public SignatureProof Proof { get; set; }
		/// <summary>The statement the signer saw (the localized default when blank).</summary>
		public string Statement { get; set; }
	}

	/// <summary>A file's metadata for the task page (the name is private: REDACTED without a grant in a protected department).</summary>
	public sealed class DepartmentTaskFileView
	{
		public string Id { get; set; }
		public string TaskId { get; set; }
		public string EventId { get; set; }
		public int Purpose { get; set; }
		public string ContentType { get; set; }
		public int Size { get; set; }
		public int ScanState { get; set; }
		/// <summary>Scanning is off for the department: stored and marked "Not scanned" (ERT-D13).</summary>
		public bool NotScanned { get; set; }
		public string FileName { get; set; }
		public bool NameRedacted { get; set; }
		public string CreatedBy { get; set; }
		public DateTime CreatedOn { get; set; }
	}

	/// <summary>A revealed file for download.</summary>
	public sealed class DepartmentTaskFileDownload
	{
		public string FileName { get; set; }
		public string ContentType { get; set; }
		public byte[] Data { get; set; }
	}

	/// <summary>The Readiness Pro work order a task was promoted to, with its live status.</summary>
	public sealed class DepartmentTaskWorkOrderLink
	{
		public string Id { get; set; }
		public string Number { get; set; }
		/// <summary>WorkOrderStatus as a number and a name; null when the work order cannot be read by the member.</summary>
		public int? Status { get; set; }
		public string StatusName { get; set; }
		public bool Readable { get; set; }
	}

	public sealed class DepartmentTaskPromoteResult
	{
		public DepartmentTaskSummary Task { get; set; }
		public string WorkOrderId { get; set; }
		public string WorkOrderNumber { get; set; }
	}

	// ---------------------------------------------------------------- SM10b: sources

	/// <summary>A pre-filled task for a source (inspection violation, call): the description only when the member may read the source's text.</summary>
	public sealed class DepartmentTaskSourceDraft
	{
		public int SourceKind { get; set; }
		public string SourceRef { get; set; }
		public string Title { get; set; }
		public string Description { get; set; }
		/// <summary>The source's text is protected and the member has no grant: the description is left blank.</summary>
		public bool DescriptionRedacted { get; set; }
		public DateTime? DueOn { get; set; }
		public string SourceLabel { get; set; }
		public int? CallId { get; set; }
		/// <summary>The owner the source names (a Records row's Person column, when it is an active member); null otherwise.</summary>
		public string OwnerUserId { get; set; }
	}

	/// <summary>The tasks linked to one source (the source page's panel): those the member may see, and whether a task can be created.</summary>
	public sealed class DepartmentTaskLinkedTasks
	{
		public bool Offered { get; set; }
		public bool CanCreate { get; set; }
		public List<DepartmentTaskSummary> Items { get; set; } = new List<DepartmentTaskSummary>();
	}

	// ---------------------------------------------------------------- SM10b: board bulk actions

	public enum DepartmentTaskBulkActions { Reassign = 1, Cancel = 2 }

	public sealed class DepartmentTaskBulkItem
	{
		public string TaskId { get; set; }
		/// <summary>The revision the board showed; each item is a conditional write of its own.</summary>
		public int Revision { get; set; }
	}

	public sealed class DepartmentTaskBulkInput
	{
		public int Action { get; set; }
		public List<DepartmentTaskBulkItem> Items { get; set; } = new List<DepartmentTaskBulkItem>();
		public int AudienceKind { get; set; }
		public string AudienceId { get; set; }
		public string Note { get; set; }
	}

	public sealed class DepartmentTaskBulkFailure
	{
		public string TaskId { get; set; }
		public int StatusCode { get; set; }
		public string Code { get; set; }
	}

	/// <summary>Per-item outcome: a stale revision or a task outside the manager's scope fails alone.</summary>
	public sealed class DepartmentTaskBulkResult
	{
		public List<string> Succeeded { get; set; } = new List<string>();
		public List<DepartmentTaskBulkFailure> Failed { get; set; } = new List<DepartmentTaskBulkFailure>();
	}

	// ---------------------------------------------------------------- SM10b: report

	public enum DepartmentTaskReportGroupings { Owner = 1, Category = 2 }

	public sealed class DepartmentTaskReportQuery
	{
		public DateTime FromUtc { get; set; }
		public DateTime UntilUtc { get; set; }
		public int GroupBy { get; set; } = (int)DepartmentTaskReportGroupings.Owner;
	}

	/// <summary>One owner's or category's counts in the range (operational only: no description, notes or comments).</summary>
	public sealed class DepartmentTaskReportRow
	{
		public string Key { get; set; }
		public string Label { get; set; }
		public int Created { get; set; }
		public int Due { get; set; }
		public int Completed { get; set; }
		public int CompletedOnTime { get; set; }
		public int CompletedLate { get; set; }
		/// <summary>Due in the range, past due and still open now.</summary>
		public int Overdue { get; set; }
		public int Cancelled { get; set; }
		public double? AverageHoursToComplete { get; set; }
	}

	/// <summary>"Task completion and overdue" (ReportTypes.DepartmentTaskCompletion).</summary>
	public sealed class DepartmentTaskReport
	{
		public DateTime FromUtc { get; set; }
		public DateTime UntilUtc { get; set; }
		public int GroupBy { get; set; }
		public List<DepartmentTaskReportRow> Rows { get; set; } = new List<DepartmentTaskReportRow>();
		public DepartmentTaskReportRow Total { get; set; } = new DepartmentTaskReportRow();
		/// <summary>More tasks matched than the report reads; the counts cover the first ones.</summary>
		public bool Truncated { get; set; }
	}

	/// <summary>Admin Assist evidence: counts only.</summary>
	public sealed class DepartmentTaskAssistEvidence
	{
		/// <summary>Overdue open tasks that nobody owns: an unclaimed shared task, or one whose owner is no longer an active member.</summary>
		public int OverdueWithoutOwner { get; set; }
		/// <summary>Categories used for corrective-action sources (inspection violations, failed checklist items) that do not require verification.</summary>
		public int CorrectiveCategoriesWithoutVerification { get; set; }
	}

	// ---------------------------------------------------------------- SM10b part 2: failed checklist items, calendar

	/// <summary>
	/// A submitted run's failed items that ask for a task (ChecklistItem.CreateTaskOnFail), handed over by the Checklists service after its commit.
	/// Names are the definition's (configuration, operational); each item's note is the submitter's private text, held in memory from the submission.
	/// </summary>
	public sealed class DepartmentTaskChecklistFailure
	{
		public int DepartmentId { get; set; }
		public string CompletionId { get; set; }
		public string SubmitterUserId { get; set; }
		/// <summary>The submitter's ADP grant, passed to the seal as the other task writes pass theirs.</summary>
		public string GrantToken { get; set; }
		public string ChecklistName { get; set; }
		/// <summary>The checklist's assignee: the schedule's ChecklistAssignmentType (User, Role, Group, Unit) and id; null for an on-demand or unassigned run.</summary>
		public int? AssigneeType { get; set; }
		public string AssigneeId { get; set; }
		public List<DepartmentTaskChecklistFailedItem> Items { get; set; } = new List<DepartmentTaskChecklistFailedItem>();
	}

	public sealed class DepartmentTaskChecklistFailedItem
	{
		public string ItemId { get; set; }
		public string ItemName { get; set; }
		public string CategoryId { get; set; }
		/// <summary>A <c>ChecklistTaskAudience</c> value.</summary>
		public int Audience { get; set; }
		public string RoleId { get; set; }
		/// <summary>The failed answer's note (private): the task's description, sealed like any task text.</summary>
		public string Note { get; set; }
	}

	/// <summary>One task on the member's calendar layer: open work with a due date for them (operational fields only).</summary>
	public sealed class DepartmentTaskCalendarEntry
	{
		/// <summary>"task:{id}", so it never collides with calendar items or checklist occurrences.</summary>
		public string Id { get; set; }
		public string TaskId { get; set; }
		public string DisplayNumber { get; set; }
		public string Title { get; set; }
		public DateTime DueUtc { get; set; }
		public int State { get; set; }
		public int Priority { get; set; }
		public bool Overdue { get; set; }
	}

	/// <summary>One task in a member's GDPR export ("workforce_tasks.json").</summary>
	public sealed class DepartmentTaskExportRow
	{
		public string TaskId { get; set; }
		public string DisplayNumber { get; set; }
		public string Title { get; set; }
		public string CategoryName { get; set; }
		public string Priority { get; set; }
		public string State { get; set; }
		public string AudienceKind { get; set; }
		public string AudienceId { get; set; }
		/// <summary>How the member is on the task: Creator, Owner, Completer, Verifier, Participant (a timeline row names them).</summary>
		public List<string> Relations { get; set; } = new List<string>();
		public DateTime CreatedOn { get; set; }
		public DateTime? DueOn { get; set; }
		public DateTime? CompletedOn { get; set; }
		public DateTime? VerifiedOn { get; set; }
		public DateTime? CancelledOn { get; set; }
		public string SourceKind { get; set; }
		public string SourceLabel { get; set; }
		/// <summary>The description (display path; the redaction placeholder when withheld).</summary>
		public string Description { get; set; }
		/// <summary>The completion note when the member completed the task (display path).</summary>
		public string CompletionNote { get; set; }
		public bool Redacted { get; set; }
		public List<DepartmentTaskExportEvent> Timeline { get; set; } = new List<DepartmentTaskExportEvent>();
	}

	/// <summary>A timeline row in a member's export: the member wrote it or it names them; the note only when they wrote it.</summary>
	public sealed class DepartmentTaskExportEvent
	{
		public string Kind { get; set; }
		public DateTime OccurredOn { get; set; }
		public string ActorUserId { get; set; }
		public string SubjectUserId { get; set; }
		public string Note { get; set; }
		public bool NoteRedacted { get; set; }
	}
}
