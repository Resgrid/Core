using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Workforce Pro SM10 Tasks (shifts-scheduling-modernization-plan.md §11.3-§11.4, §12). Gate contract:
	/// <list type="bullet">
	/// <item>reads need Workforce.Pro and Workforce.Tasks on and active membership (404 <c>TasksUnavailable</c> otherwise);</item>
	/// <item>every write needs the add-on licensed (402 <c>WorkforceProRequired</c>; read-only after a lapse, D34);</item>
	/// <item>managing others (assign to someone else, reassign, cancel or reopen another's task, verify, the board, categories) needs the
	/// Manage tasks permission AND a seat held by the acting member (403 <c>PermissionRequired</c> / <c>SeatRequired</c>, D33);</item>
	/// <item>any member creates a task for themselves (D35) and claims, starts, blocks, comments on and completes tasks in their audience.</item>
	/// </list>
	/// Errors are <see cref="DepartmentTaskException"/> with an HTTP-like status and a stable code. Private text (description, notes,
	/// comments) is ADP-sealed for protected departments; lists carry operational fields only.
	/// </summary>
	public interface IDepartmentTasksService
	{
		Task<DepartmentTaskModuleAccess> GetAccessAsync(DepartmentTaskActor actor);

		Task<List<DepartmentTaskCategory>> GetCategoriesAsync(DepartmentTaskActor actor, bool includeArchived = false);
		Task<DepartmentTaskCategory> SaveCategoryAsync(DepartmentTaskActor actor, string categoryId, DepartmentTaskCategoryInput input);

		Task<DepartmentTaskPage> ListAsync(DepartmentTaskActor actor, DepartmentTaskQuery query);
		Task<DepartmentTaskBoardCounts> GetBoardCountsAsync(DepartmentTaskActor actor);
		Task<List<DepartmentTaskRecordWorkItem>> GetRecordWorkAsync(DepartmentTaskActor actor);
		/// <summary>The member's open tasks (Mine + unclaimed in their audiences), newest due first: the dashboard widget and Omni list.</summary>
		Task<List<DepartmentTaskSummary>> GetMyOpenTasksAsync(DepartmentTaskActor actor, int take = 10);

		Task<DepartmentTaskDetail> GetAsync(DepartmentTaskActor actor, string taskId);

		Task<DepartmentTaskSummary> CreateAsync(DepartmentTaskActor actor, DepartmentTaskInput input, CancellationToken cancellationToken = default);
		Task<DepartmentTaskSummary> EditAsync(DepartmentTaskActor actor, string taskId, DepartmentTaskEdit edit);

		Task<DepartmentTaskSummary> ClaimAsync(DepartmentTaskActor actor, string taskId, int revision);
		Task<DepartmentTaskSummary> ReleaseAsync(DepartmentTaskActor actor, string taskId, int revision);
		Task<DepartmentTaskSummary> StartAsync(DepartmentTaskActor actor, string taskId, int revision);
		Task<DepartmentTaskSummary> BlockAsync(DepartmentTaskActor actor, string taskId, int revision, string reason);
		Task<DepartmentTaskSummary> UnblockAsync(DepartmentTaskActor actor, string taskId, int revision);
		Task<DepartmentTaskSummary> CompleteAsync(DepartmentTaskActor actor, string taskId, int revision, string note);
		Task<DepartmentTaskSummary> VerifyAsync(DepartmentTaskActor actor, string taskId, int revision);
		/// <summary>Verifier sends a Done task back (InProgress) with a note.</summary>
		Task<DepartmentTaskSummary> ReturnAsync(DepartmentTaskActor actor, string taskId, int revision, string note);
		Task<DepartmentTaskSummary> CancelAsync(DepartmentTaskActor actor, string taskId, int revision, string note);
		Task<DepartmentTaskSummary> ReopenAsync(DepartmentTaskActor actor, string taskId, int revision, string note);
		Task<DepartmentTaskSummary> ReassignAsync(DepartmentTaskActor actor, string taskId, int revision, int audienceKind, string audienceId);
		Task CommentAsync(DepartmentTaskActor actor, string taskId, string note);

		/// <summary>
		/// The Workforce Pro sweep for one department (worker): due-soon/due reminders and escalation rungs (each once), TaskOverdue raised
		/// once, owners that became inactive flagged. Does nothing unless the department is licensed and Workforce.Tasks is on (no backfill).
		/// </summary>
		Task<DepartmentTaskSweepResult> SweepDepartmentAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Departments the sweep visits (an open task due within the horizon, or an active recurrence).</summary>
		Task<List<int>> SweepDepartmentsAsync(int afterDepartmentId, int take = 500);

		// ---------------------------------------------------------------- SM10b

		/// <summary>
		/// Completes a task under its category's policy (CompletionNoteRequired 400 NoteRequired, CompletionPhotoRequired 400 PhotoRequired,
		/// CompletionSignatureLevel 400 SignatureRequired / 403 SignatureStepUpRequired). The photo is scanned and stored like any task file.
		/// </summary>
		Task<DepartmentTaskSummary> CompleteAsync(DepartmentTaskActor actor, string taskId, int revision, DepartmentTaskCompletionInput input, CancellationToken cancellationToken = default);

		/// <summary>Attaches a file (PNG, JPEG or PDF, 10 MB) to the timeline, with an optional comment. Anyone who sees the task while licensed.
		/// ERT-D13: scanning off stores it "Not scanned"; scanning on and the engine unavailable refuses it (409 ScanUnavailable).</summary>
		Task<DepartmentTaskFileView> AttachFileAsync(DepartmentTaskActor actor, string taskId, DepartmentTaskFileUpload upload, string note, CancellationToken cancellationToken = default);

		/// <summary>A file's bytes and name for download (the reveal path: 403 ProtectedDataRequired without a grant in a protected department).</summary>
		Task<DepartmentTaskFileDownload> GetFileAsync(DepartmentTaskActor actor, string fileId);

		/// <summary>The recurring tasks (Manage tasks; read-only after a lapse).</summary>
		Task<List<DepartmentTaskRecurrenceView>> GetRecurrencesAsync(DepartmentTaskActor actor, bool includeInactive = false);
		Task<DepartmentTaskRecurrenceView> GetRecurrenceAsync(DepartmentTaskActor actor, string recurrenceId);

		/// <summary>Creates (blank id) or edits a recurrence (Manage tasks + seat, audited). Future untouched occurrences follow the edit; the
		/// next week is generated at once.</summary>
		Task<DepartmentTaskRecurrenceView> SaveRecurrenceAsync(DepartmentTaskActor actor, string recurrenceId, DepartmentTaskRecurrenceInput input);

		/// <summary>Switches a recurrence off (future untouched occurrences cancelled) or on again (generation resumes from now, no backfill).</summary>
		Task<DepartmentTaskRecurrenceView> SetRecurrenceActiveAsync(DepartmentTaskActor actor, string recurrenceId, int revision, bool active);

		/// <summary>A manager skips one occurrence: Cancelled with CancelKind Skipped, kept (never regenerated).</summary>
		Task<DepartmentTaskSummary> SkipOccurrenceAsync(DepartmentTaskActor actor, string taskId, int revision, string note);

		/// <summary>
		/// Promotes open work to a Readiness Pro work order (seated manager; 402 MaintenanceRequired without Readiness Pro; 403
		/// ProtectedDataRequired when the description cannot be revealed): the task closes as Cancelled, CancelKind Promoted, linked to it.
		/// </summary>
		Task<DepartmentTaskPromoteResult> PromoteAsync(DepartmentTaskActor actor, string taskId, int revision, string note);

		/// <summary>A pre-filled task for a source (InspectionViolation, Call); 404 SourceNotFound when the member cannot see it.</summary>
		Task<DepartmentTaskSourceDraft> GetSourceDraftAsync(DepartmentTaskActor actor, int sourceKind, string sourceRef);

		/// <summary>The tasks linked to a source that the member may see (empty and not offered while the module is off).</summary>
		Task<DepartmentTaskLinkedTasks> GetLinkedTasksAsync(DepartmentTaskActor actor, int sourceKind, string sourceRef);

		/// <summary>Board bulk reassign or cancel (seated manager): each item through the single-task path with its own revision.</summary>
		Task<DepartmentTaskBulkResult> BulkAsync(DepartmentTaskActor actor, DepartmentTaskBulkInput input);

		/// <summary>"Task completion and overdue" by owner or category for a date range (Manage tasks; operational fields only).</summary>
		Task<DepartmentTaskReport> GetReportAsync(DepartmentTaskActor actor, DepartmentTaskReportQuery query);

		/// <summary>Admin Assist evidence (department admins and Manage tasks holders): counts only. <paramref name="cancellationToken"/> stops
		/// the evidence reads when the asking request gives up.</summary>
		Task<DepartmentTaskAssistEvidence> GetAssistEvidenceAsync(DepartmentTaskActor actor, CancellationToken cancellationToken = default);

		// ---------------------------------------------------------------- SM10b part 2

		/// <summary>
		/// A system write after a checklist run's submission committed (§11.4 "Failed checklist item"): one task per failed item that asks for one,
		/// SourceKind ChecklistItem, SourceRef "{completionId}:{itemId}", idempotent per (completion, item). Only while the add-on is licensed and
		/// Workforce.Tasks is on; nothing is stored or queued otherwise (no backfill). Returns how many were created; never throws for the
		/// submitter (a failure is logged and the submission stands).
		/// </summary>
		Task<int> CreateFromChecklistFailureAsync(DepartmentTaskChecklistFailure failure, CancellationToken cancellationToken = default);

		/// <summary>The tasks linked to any of several references of one source kind (a completion's failed items, a record's rows).</summary>
		Task<DepartmentTaskLinkedTasks> GetLinkedTasksAsync(DepartmentTaskActor actor, int sourceKind, IReadOnlyCollection<string> sourceRefs);

		/// <summary>The listed tasks the member may see, with their live state (a Records TaskReference cell); empty while the module is off.</summary>
		Task<DepartmentTaskLinkedTasks> GetTasksByIdAsync(DepartmentTaskActor actor, IReadOnlyCollection<string> taskIds);

		/// <summary>The calendar layer: the member's open tasks due in [from, until) (93 days at most); empty while the module is off. Every such task
		/// is listed; a read past the service's per-read cap (10,000) ends the layer before the due time where it stopped, never with a gap.</summary>
		Task<List<DepartmentTaskCalendarEntry>> GetCalendarAsync(DepartmentTaskActor actor, DateTime fromUtc, DateTime untilUtc);

		// ---------------------------------------------------------------- 2026-12-07: SM3 crews, fire protection sources, GDPR

		/// <summary>The SM3 crews a task can be for (Crew audience) or a per-crew recurrence can follow, as the rotations bind them now; empty
		/// while Shifts.Rotations is off. Read gate only (the form decides who may assign).</summary>
		Task<List<DepartmentTaskCrewChoice>> GetCrewChoicesAsync(DepartmentTaskActor actor);

		/// <summary>
		/// The member's tasks for their GDPR export (§12.6): tasks they created, are (or were) the owner of, completed or verified, and the timeline
		/// rows they wrote or that name them. The title and operational fields as stored; the description and the member's own notes through the
		/// display path, so text Advanced Data Protection withholds stays redacted. Never gated (the archive is a legal duty); never another
		/// member's notes.
		/// </summary>
		Task<List<DepartmentTaskExportRow>> GetMemberExportAsync(int departmentId, string userId);
	}

	/// <summary>
	/// Records' view of a <c>RmsFieldType.TaskReference</c> value (Workforce Pro SM10b): whether an id is a task of the department and its number
	/// (what search and PDFs print). No add-on gate: a reference stored while licensed stays valid after a lapse.
	/// </summary>
	/// <summary>Scheduled delivery of ReportTypes.DepartmentTaskCompletion (18): the subscriber passes the Tasks report gate, then a counts-only PDF.</summary>
	public interface IDepartmentTaskScheduledReportService
	{
		Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask);
	}

	public interface IRecordTaskReferenceSource
	{
		/// <summary>The task's display number when <paramref name="taskId"/> is a task of the department; null otherwise.</summary>
		Task<string> TaskNumberAsync(int departmentId, string taskId, CancellationToken cancellationToken = default);
	}
}
