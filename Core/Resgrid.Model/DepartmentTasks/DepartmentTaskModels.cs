using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;

namespace Resgrid.Model.DepartmentTasks
{
	// Workforce Pro SM10 Tasks (shifts-scheduling-modernization-plan.md §11.4, §12). Values are stored as ints; never renumber.
	// Type names are prefixed DepartmentTask… so they never collide with TaskTypes (scheduled staffing tasks), ScheduledTask(s),
	// the Resgrid.Workers.Console.Tasks namespace, LmsTaskBook*, WorkOrderTaskStep or System.Threading.Tasks.

	/// <summary>Open → InProgress (claim or start) → Done → Verified (when the category requires it); Blocked and back; Cancelled from any
	/// non-final state. Done (without verification), Verified and Cancelled are final except a manager's Reopen.</summary>
	public enum DepartmentTaskStates { Open = 1, InProgress = 2, Blocked = 3, Done = 4, Verified = 5, Cancelled = 6 }

	public enum DepartmentTaskPriorities { Low = 1, Normal = 2, High = 3, Urgent = 4 }

	/// <summary>Who a task is for. Person is one member; Role, Group and Unit are shared audiences resolved to members when the task opens
	/// (any member of the audience claims it). Crew (AudienceId = an SM3 crew label, "A") and OnDutyCrew (AudienceId =
	/// <see cref="DepartmentTaskAudiences.AnyCrew"/>) are shared audiences resolved through the SM3 rotations at the moment of use
	/// (<c>IShiftRotationService.GetCrewsAsync</c>/<c>ResolveCrewAsync</c>): a crew is its standing members plus whoever is on duty for it now
	/// (trades and sign-ups through the roster resolver); the on-duty crew is whoever is on duty for any crew now. Both need Shifts.Rotations
	/// on; assigning to them is assigning to others (Manage tasks and a seat, D33), any member of them receives and completes.</summary>
	public enum DepartmentTaskAudienceKinds { Person = 1, Role = 2, Group = 3, Unit = 4, Crew = 5, OnDutyCrew = 6 }

	/// <summary>Audience ids that are not a member, role, group or unit id.</summary>
	public static class DepartmentTaskAudiences
	{
		/// <summary>The OnDutyCrew audience's id: whichever crew is on duty at the moment of use.</summary>
		public const string AnyCrew = "*";
		/// <summary>The longest crew label (ShiftRotations.Crew).</summary>
		public const int CrewMaxLength = 16;
	}

	/// <summary>Where a task came from. ChecklistItem, RecordRow, InspectionViolation, Call and Recurrence are SM10b; FireWatch and Impairment
	/// (Readiness Pro fire watch and impairment register, M0424/M0425; SourceRef = the watch or impairment id) were added on 2026-12-07;
	/// WellnessFollowUp is reserved (WL2, not built).</summary>
	public enum DepartmentTaskSourceKinds
	{
		Manual = 0, ChecklistItem = 1, RecordRow = 2, InspectionViolation = 3, Call = 4, Recurrence = 5, FireWatch = 6, Impairment = 7,
		WellnessFollowUp = 8
	}

	/// <summary>Why a task was cancelled: a plain cancel, a skipped recurrence occurrence, or promoted to a Readiness Pro work order.
	/// Unscheduled is a recurrence occurrence nobody had touched that its recurrence withdrew (switched off, or an edit dropped its time): unlike
	/// a skip or a manager's cancel, it is restored when the recurrence schedules that start again while it is still ahead.</summary>
	public enum DepartmentTaskCancelKinds { Cancelled = 1, Skipped = 2, Promoted = 3, Unscheduled = 4 }

	/// <summary>The append-only task timeline (DepartmentTaskEvents). Routine member steps are events, not audit rows (§12.3).</summary>
	public enum DepartmentTaskEventKinds
	{
		Created = 1, Assigned = 2, Claimed = 3, Released = 4, Started = 5, Blocked = 6, Unblocked = 7, Commented = 8, FileAdded = 9,
		Completed = 10, Returned = 11, Verified = 12, Cancelled = 13, Reopened = 14, DueChanged = 15, ReminderSent = 16, Escalated = 17,
		Promoted = 18, OwnerInactive = 19
	}

	/// <summary>Reminder steps the sweep sends once each (DepartmentTaskEvents Kind ReminderSent, Step = the value).</summary>
	public enum DepartmentTaskReminderSteps { DueSoon = 1, Due = 2, Overdue = 3 }

	/// <summary>
	/// A row of the Workforce Pro tables (SM10 on): a GUID text id, the department, created on/by. The generic <c>IWorkforceRowRepository</c>
	/// reads and writes them by <see cref="WorkforceTables"/>. Operational data is in columns (ids, states, audiences, dates, titles, names);
	/// the only private slot is <c>Content</c> on the tables listed in <see cref="WorkforceTables.ProtectedContent"/> (wholly private JSON:
	/// free text about people), sealed through ADP like a work order's files (§12.5).
	/// </summary>
	public abstract class WorkforceRow : IEntity
	{
		[NotMapped, Newtonsoft.Json.JsonIgnore] public object IdValue { get => Id; set => Id = (string)value; }
		[NotMapped, Newtonsoft.Json.JsonIgnore] public string TableName => WorkforceTables.All[GetType()];
		[NotMapped, Newtonsoft.Json.JsonIgnore] public string IdName => "Id";
		[NotMapped, Newtonsoft.Json.JsonIgnore] public int IdType => 1;
		[NotMapped, Newtonsoft.Json.JsonIgnore] public IEnumerable<string> IgnoredProperties => new[] { "IdValue", "TableName", "IdName", "IdType", "IgnoredProperties" };
		public string Id { get; set; }
		public int DepartmentId { get; set; }
		public DateTime CreatedOn { get; set; }
		public string CreatedBy { get; set; }
	}

	/// <summary>A department-defined task category with its completion policy and escalation ladder (configuration: never protected).</summary>
	public sealed class DepartmentTaskCategory : WorkforceRow
	{
		public string Name { get; set; }
		public string Color { get; set; }
		public int SortOrder { get; set; }
		public bool IsArchived { get; set; }
		public int DefaultPriority { get; set; } = (int)DepartmentTaskPriorities.Normal;
		public bool RequiresVerification { get; set; }
		/// <summary>The verifier may not be the member who completed it (separation of duties; default on).</summary>
		public bool VerifierMustDiffer { get; set; } = true;
		public bool CompletionNoteRequired { get; set; }
		public bool CompletionPhotoRequired { get; set; }
		/// <summary>Null: no signature; otherwise a <see cref="SignatureLevels"/> value (Attest or StepUp). SM10b.</summary>
		public int? CompletionSignatureLevel { get; set; }
		/// <summary>JSON array of <see cref="DepartmentTaskEscalationStep"/> (minutes after due → who is told).</summary>
		public string EscalationJson { get; set; }
		/// <summary>Minutes before due the DueSoon reminder goes (0: none).</summary>
		public int DueSoonMinutes { get; set; } = 60;
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>
	/// One task. Title, number, category, priority, state, audience, source, dates are operational columns (the title is plaintext metadata
	/// like a work order's). <c>Content</c> holds the private <see cref="DepartmentTaskContent"/> (description, notes) and is ADP-sealed for
	/// protected departments.
	/// </summary>
	public sealed class DepartmentTask : WorkforceRow
	{
		public string DisplayNumber { get; set; }
		public int NumberYear { get; set; }
		public int NumberSequence { get; set; }
		public string Title { get; set; }
		public string CategoryId { get; set; }
		public int Priority { get; set; } = (int)DepartmentTaskPriorities.Normal;
		public int State { get; set; } = (int)DepartmentTaskStates.Open;
		public DateTime? DueOn { get; set; }
		public int AudienceKind { get; set; }
		/// <summary>The member's user id (Person), or the role, group or unit id as text.</summary>
		public string AudienceId { get; set; }
		/// <summary>The member who took a shared task (or the Person audience once started).</summary>
		public string ClaimedByUserId { get; set; }
		public DateTime? StartedOn { get; set; }
		public string CompletedByUserId { get; set; }
		public DateTime? CompletedOn { get; set; }
		public string VerifiedByUserId { get; set; }
		public DateTime? VerifiedOn { get; set; }
		public DateTime? CancelledOn { get; set; }
		public string CancelledByUserId { get; set; }
		public int? CancelKind { get; set; }
		public int SourceKind { get; set; }
		public string SourceRef { get; set; }
		/// <summary>The source's label at creation ("Engine 1 daily check, item 4"); operational.</summary>
		public string SourceLabel { get; set; }
		public int? CallId { get; set; }
		public string RecurrenceId { get; set; }
		public string OccurrenceKey { get; set; }
		public string PromotedWorkOrderId { get; set; }
		public string CompletionSignatureId { get; set; }
		/// <summary>Set once by the sweep when the task became overdue (so TaskOverdue is raised once).</summary>
		public DateTime? OverdueRaisedOn { get; set; }
		/// <summary>Wholly private JSON (<see cref="DepartmentTaskContent"/>); an ADP envelope for protected departments.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;
		/// <summary>The client's id for the create (<c>DepartmentTaskInput.RequestId</c>, Omni's offline outbox), unique per creator in the
		/// department (M0433): a resent create returns this task whatever its source. Kept apart from SourceRef, which names the source.</summary>
		public string RequestId { get; set; }
		/// <summary>With <see cref="RequestId"/>: the create's own spelling of its source when the stored SourceRef normalizes it (a Records row
		/// named by its GroupId is stored by its RowKey), so a resent create is recognized without reading the source again (M0434).</summary>
		public string RequestSourceRef { get; set; }
	}

	/// <summary>The private members of a task (free text that can describe or name a person).</summary>
	public sealed class DepartmentTaskContent
	{
		public string Description { get; set; }
		public string CompletionNote { get; set; }
		public string BlockReason { get; set; }
		public string CancelNote { get; set; }
	}

	/// <summary>Append-only timeline row. <c>Content</c> holds the private note (a comment, a return reason) as JSON {"Note": "..."}.</summary>
	public sealed class DepartmentTaskEvent : WorkforceRow
	{
		public string TaskId { get; set; }
		public int Kind { get; set; }
		public int Step { get; set; }
		public int? FromState { get; set; }
		public int? ToState { get; set; }
		/// <summary>The member the step concerns (new owner, reminder recipient); operational.</summary>
		public string SubjectUserId { get; set; }
		public int Recipients { get; set; }
		public string Content { get; set; }
		public bool IsProtected { get; set; }
	}

	public sealed class DepartmentTaskEventContent
	{
		public string Note { get; set; }
	}

	/// <summary>
	/// A recurring task template (SM10b, §11.4 "Recurrence"). The title, category, priority, audience and the schedule are operational
	/// columns; the description is the only private member, in the wholly private <c>Content</c> (<see cref="DepartmentTaskRecurrenceContent"/>).
	/// The schedule maps onto a <c>ChecklistSchedule</c> and expands through <c>ChecklistRecurrence.Expand</c>: Frequency is a
	/// <c>ChecklistScheduleFrequency</c> other than OnDemand; PerShift anchors on a static workshift (<see cref="WorkshiftId"/>, as checklists
	/// do) or on a Shift's days (<see cref="ShiftId"/>, D37). Each occurrence is one task keyed by (RecurrenceId, OccurrenceKey).
	/// </summary>
	public sealed class DepartmentTaskRecurrence : WorkforceRow
	{
		public string Title { get; set; }
		public string CategoryId { get; set; }
		public int Priority { get; set; } = (int)DepartmentTaskPriorities.Normal;
		public int AudienceKind { get; set; }
		public string AudienceId { get; set; }
		public int Frequency { get; set; }
		public string TimeZoneId { get; set; }
		/// <summary>The first local date an occurrence may fall on.</summary>
		public DateTime StartDate { get; set; }
		public DateTime? EndDate { get; set; }
		/// <summary>Local minutes after midnight, comma separated ("480,1020"), as ChecklistSchedule.ClockMinutes.</summary>
		public string ClockMinutes { get; set; }
		/// <summary>Bit per DayOfWeek (Sunday = 1) for Weekly.</summary>
		public int Weekdays { get; set; } = 127;
		public int DayOfMonth { get; set; } = 1;
		public int MonthOfYear { get; set; } = 1;
		/// <summary>Minutes from the occurrence's start to its due time (0: due at the start).</summary>
		public int DueAfterMinutes { get; set; }
		/// <summary>PerShift on a static workshift (Workshifts.WorkshiftId).</summary>
		public string WorkshiftId { get; set; }
		/// <summary>PerShift on a Shift's days (Shifts.ShiftId, D37).</summary>
		public int? ShiftId { get; set; }
		/// <summary>PerShift on an SM3 crew's tours: the days of every shift the crew label is bound to (ShiftRotations.Crew), read at generation.</summary>
		public string Crew { get; set; }
		public bool IsActive { get; set; } = true;
		/// <summary>No occurrence is generated before this instant: the create time, or when the recurrence was switched on again.</summary>
		public DateTime ActiveFromUtc { get; set; }
		/// <summary>The end of the window already generated; the sweep resumes from max(this, now), so a lapse never backfills.</summary>
		public DateTime GeneratedThroughUtc { get; set; }
		/// <summary>Wholly private JSON (<see cref="DepartmentTaskRecurrenceContent"/>); an ADP envelope for protected departments.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>The private member of a recurrence: the description every occurrence shows.</summary>
	public sealed class DepartmentTaskRecurrenceContent
	{
		public string Description { get; set; }
	}

	/// <summary>Why a file is on a task: attached on the timeline, or the completion photo.</summary>
	public enum DepartmentTaskFilePurposes { Attachment = 1, Completion = 2 }

	/// <summary>
	/// A file on a task (SM10b), as <c>ChecklistCompletionFile</c> and work-order files: wholly private (§12.5). <c>Data</c> is the re-encoded
	/// bytes (ADP binary field departmenttaskfiles.data) and <c>Content</c> the file name as JSON (departmenttaskfiles.content). Type, size, hash
	/// and scan state are operational. ERT-D13: a file counts when the scanner passed it (Clean) or scanning is off (Skipped, "Not scanned").
	/// </summary>
	public sealed class DepartmentTaskFile : WorkforceRow
	{
		public string TaskId { get; set; }
		/// <summary>The timeline row the file arrived with (FileAdded or Completed).</summary>
		public string EventId { get; set; }
		public int Purpose { get; set; } = (int)DepartmentTaskFilePurposes.Attachment;
		public string ContentType { get; set; }
		public int Size { get; set; }
		public string Sha256 { get; set; }
		public byte[] Data { get; set; }
		/// <summary><c>RmsAttachmentScanState</c>.</summary>
		public int ScanState { get; set; }
		/// <summary>Wholly private JSON (<see cref="DepartmentTaskFileContent"/>).</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
	}

	public sealed class DepartmentTaskFileContent
	{
		public string FileName { get; set; }
	}

	/// <summary>One rung of a category's escalation ladder.</summary>
	public sealed class DepartmentTaskEscalationStep
	{
		public int AfterMinutes { get; set; }
		/// <summary>Person (user id), Role or Group (id as text); department admins when <see cref="TargetKind"/> is 0.</summary>
		public int TargetKind { get; set; }
		public string TargetId { get; set; }
	}

	public static class WorkforceTables
	{
		/// <summary>The catalog version the task tables' private Content joined ADP in (next after 39 on 2026-11-28; §12.5).</summary>
		public const int TasksCatalogVersion = 40;

		public static readonly IReadOnlyDictionary<Type, string> All = new Dictionary<Type, string>
		{
			[typeof(DepartmentTaskCategory)] = "DepartmentTaskCategories",
			[typeof(DepartmentTask)] = "DepartmentTasks",
			[typeof(DepartmentTaskEvent)] = "DepartmentTaskEvents",
			// SM11 Supervisor review (ChecklistReviewModels.cs).
			[typeof(ChecklistReviewPolicy)] = "ChecklistReviewPolicies",
			[typeof(ChecklistReview)] = "ChecklistReviews",
			[typeof(ChecklistReviewAction)] = "ChecklistReviewActions",
			// SM10b (M0431): recurring task templates and the files on a task.
			[typeof(DepartmentTaskRecurrence)] = "DepartmentTaskRecurrences",
			[typeof(DepartmentTaskFile)] = "DepartmentTaskFiles",
			// SM12 (M0430): shift-log anchors (the log schedules) and the link of each log record to its window. Operational, not protected
			// (the entry text lives in the Records record, under the Records catalog).
			[typeof(ShiftLogAnchor)] = "ShiftLogAnchors",
			[typeof(ShiftLogLink)] = "ShiftLogLinks",
			// SM7 time and pay (M0443): pay setup, timecards, punches, leave banks and payroll exports (WorkforcePay/WorkforcePayModels.cs).
			[typeof(Resgrid.Model.WorkforcePay.WorkforcePayCode)] = "WorkforcePayCodes",
			[typeof(Resgrid.Model.WorkforcePay.WorkforcePayCalendar)] = "WorkforcePayCalendars",
			[typeof(Resgrid.Model.WorkforcePay.WorkforcePayRuleSet)] = "WorkforcePayRuleSets",
			[typeof(Resgrid.Model.WorkforcePay.WorkforcePayMember)] = "WorkforcePayMembers",
			[typeof(Resgrid.Model.WorkforcePay.WorkforceTimecard)] = "WorkforceTimecards",
			[typeof(Resgrid.Model.WorkforcePay.WorkforceTimeEntry)] = "WorkforceTimeEntries",
			[typeof(Resgrid.Model.WorkforcePay.WorkforceTimecardEvent)] = "WorkforceTimecardEvents",
			[typeof(Resgrid.Model.WorkforcePay.WorkforceTimePunch)] = "WorkforceTimePunches",
			[typeof(Resgrid.Model.WorkforcePay.WorkforceAccrualBank)] = "WorkforceAccrualBanks",
			[typeof(Resgrid.Model.WorkforcePay.WorkforceAccrualRule)] = "WorkforceAccrualRules",
			[typeof(Resgrid.Model.WorkforcePay.WorkforceAccrualEntry)] = "WorkforceAccrualEntries",
			[typeof(Resgrid.Model.WorkforcePay.WorkforcePayrollExportProfile)] = "WorkforcePayrollExportProfiles",
			[typeof(Resgrid.Model.WorkforcePay.WorkforcePayrollExportBatch)] = "WorkforcePayrollExportBatches",
			// SM7 gap pass (M0458): time clock kiosks.
			[typeof(Resgrid.Model.WorkforcePay.WorkforceTimeClockKiosk)] = "WorkforceTimeClockKiosks",
			// SM8 bids and seniority: seniority list and policy, bid rounds, options, bidders, the append-only pick ledger and seat holders
			// (ShiftBids/ShiftBidModels.cs).
			[typeof(Resgrid.Model.ShiftBids.WorkforceMemberSeniority)] = "WorkforceMemberSeniorities",
			[typeof(Resgrid.Model.ShiftBids.WorkforceSeniorityPolicy)] = "WorkforceSeniorityPolicies",
			[typeof(Resgrid.Model.ShiftBids.WorkforceBidRound)] = "WorkforceBidRounds",
			[typeof(Resgrid.Model.ShiftBids.WorkforceBidOption)] = "WorkforceBidOptions",
			[typeof(Resgrid.Model.ShiftBids.WorkforceBidder)] = "WorkforceBidders",
			[typeof(Resgrid.Model.ShiftBids.WorkforceBidPick)] = "WorkforceBidPicks",
			[typeof(Resgrid.Model.ShiftBids.WorkforcePositionHolder)] = "WorkforcePositionHolders",
			// SM9 segment packs (M0461, free; ShiftPacks/*.cs): pack settings, activity point credits and corrections, deployment rotation alerts.
			[typeof(Resgrid.Model.ShiftPacks.ShiftPackSetting)] = "ShiftPackSettings",
			[typeof(Resgrid.Model.ShiftPacks.ActivityCreditEntry)] = "ActivityCreditEntries",
			[typeof(Resgrid.Model.ShiftPacks.ActivityCreditCorrection)] = "ActivityCreditCorrections",
			[typeof(Resgrid.Model.ShiftPacks.DeploymentRotationAlert)] = "DeploymentRotationAlerts",
			// SM9 labor analytics (M0462, Workforce Pro; LaborAnalytics/LaborAnalyticsModels.cs): budgets (private amounts), funding sources and
			// tags, saved report definitions.
			[typeof(Resgrid.Model.LaborAnalytics.WorkforceLaborBudget)] = "WorkforceLaborBudgets",
			[typeof(Resgrid.Model.LaborAnalytics.WorkforceFundingSource)] = "WorkforceFundingSources",
			[typeof(Resgrid.Model.LaborAnalytics.WorkforceFundingTag)] = "WorkforceFundingTags",
			[typeof(Resgrid.Model.LaborAnalytics.WorkforceLaborSavedReport)] = "WorkforceLaborSavedReports"
		};

		/// <summary>The binary ADP field of a task file's bytes (departmenttaskfiles.data, catalog 40).</summary>
		public const string FileDataFieldId = "departmenttaskfiles.data";

		/// <summary>Rows written once and never changed. The repository refuses an update or delete of these.</summary>
		public static readonly IReadOnlyCollection<Type> AppendOnly = new HashSet<Type>(new[]
			{
				typeof(DepartmentTaskEvent), typeof(ChecklistReviewAction),
				// SM9: a credit is corrected by a reversing entry, never edited; an alert is sent once.
				typeof(Resgrid.Model.ShiftPacks.ActivityCreditEntry), typeof(Resgrid.Model.ShiftPacks.DeploymentRotationAlert)
			}
			.Concat(Resgrid.Model.WorkforcePay.WorkforcePayTables.AppendOnly).Concat(Resgrid.Model.ShiftBids.ShiftBidTables.AppendOnly));

		/// <summary>Tables whose Content is wholly private (ADP; sealed column "Content", marker "IsProtected").</summary>
		public static readonly IReadOnlyCollection<string> ProtectedContent = new HashSet<string>(StringComparer.Ordinal)
		{
			"DepartmentTasks", "DepartmentTaskEvents", "ChecklistReviewActions", "DepartmentTaskRecurrences", "DepartmentTaskFiles"
		};

		public static bool IsProtected(Type type) => All.TryGetValue(type, out var table) && ProtectedContent.Contains(table);

		/// <summary>The catalog field accessors of a protected row (FieldId "table.content"), for IProtectedReadService/IProtectedWriteService.</summary>
		public static IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)> Fields<T>() where T : WorkforceRow
		{
			var fields = new Dictionary<string, (Func<T, string>, Action<T, string>)>();
			if (!IsProtected(typeof(T)))
				return fields;
			var table = All[typeof(T)];
			if (typeof(T) == typeof(DepartmentTask))
				fields[table.ToLowerInvariant() + ".content"] = (x => (x as DepartmentTask)?.Content, (x, v) => { if (x is DepartmentTask t) t.Content = v; });
			else if (typeof(T) == typeof(DepartmentTaskEvent))
				fields[table.ToLowerInvariant() + ".content"] = (x => (x as DepartmentTaskEvent)?.Content, (x, v) => { if (x is DepartmentTaskEvent e) e.Content = v; });
			else if (typeof(T) == typeof(ChecklistReviewAction))
				fields[table.ToLowerInvariant() + ".content"] = (x => (x as ChecklistReviewAction)?.Content, (x, v) => { if (x is ChecklistReviewAction a) a.Content = v; });
			else if (typeof(T) == typeof(DepartmentTaskRecurrence))
				fields[table.ToLowerInvariant() + ".content"] = (x => (x as DepartmentTaskRecurrence)?.Content, (x, v) => { if (x is DepartmentTaskRecurrence r) r.Content = v; });
			else if (typeof(T) == typeof(DepartmentTaskFile))
				fields[table.ToLowerInvariant() + ".content"] = (x => (x as DepartmentTaskFile)?.Content, (x, v) => { if (x is DepartmentTaskFile f) f.Content = v; });
			return fields;
		}
	}

	public sealed class DepartmentTaskException : Exception
	{
		public int StatusCode { get; }
		public string Code { get; }
		public DepartmentTaskException(int statusCode, string code) : base(code) { StatusCode = statusCode; Code = code; }
	}

	/// <summary>The member acting on tasks: department, user and the ADP grant token from the request (null without one).</summary>
	public sealed class DepartmentTaskActor
	{
		public int DepartmentId { get; set; }
		public string UserId { get; set; }
		public string GrantToken { get; set; }
		/// <summary>Request metadata for audit rows (may be null in workers).</summary>
		public string IpAddress { get; set; }
		public string UserAgent { get; set; }
	}

	/// <summary>Pure task rules: transitions, due math and the reminder/escalation schedule (unit-tested, no I/O).</summary>
	public static class DepartmentTaskRules
	{
		public const int TitleMaxLength = 200;
		public const int TextMaxLength = 8000;
		public const int CategoryNameMaxLength = 100;
		/// <summary>A task file's largest size (after re-encoding), as checklist evidence and work-order files.</summary>
		public const int MaxFileBytes = 10 * 1024 * 1024;
		public const int MaxFilesPerTask = 50;
		public const int FileNameMaxLength = 200;
		/// <summary>How far ahead the sweep generates recurrence occurrences (ChecklistRecurrence.Expand takes at most 8 days).</summary>
		public const int RecurrenceHorizonDays = 7;
		public const int MaxDueAfterMinutes = 30 * 24 * 60;
		public const int MaxBulkItems = 100;

		/// <summary>ERT-D13: a file counts when the scanner passed it (Clean) or the operator runs without scanning (Skipped, "Not scanned").</summary>
		public static bool IsUsableFile(int scanState) => scanState == (int)RmsAttachmentScanState.Clean || scanState == (int)RmsAttachmentScanState.Skipped;

		/// <summary>Image types a completion photo may be.</summary>
		public static bool IsImage(string contentType) => contentType is "image/png" or "image/jpeg";

		/// <summary>Types a task file may be: PNG, JPEG or PDF (as work-order files).</summary>
		public static bool IsAllowedFileType(string contentType) => IsImage(contentType) || contentType == "application/pdf";

		/// <summary>An occurrence's identity under its recurrence: the occurrence's UTC start in round-trip ("O") format.</summary>
		public static string OccurrenceKey(DateTime startUtc) =>
			DateTime.SpecifyKind(startUtc, DateTimeKind.Utc).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

		/// <summary>Where generation resumes: never before the recurrence was (re)activated, never before now (no backfill after a lapse), and
		/// otherwise after what was already generated. Workshift, shift-day and crew anchors reconcile from now every sweep (days can be added inside
		/// the generated window; the occurrence key keeps that idempotent).</summary>
		public static DateTime GenerationStart(DepartmentTaskRecurrence recurrence, DateTime now)
		{
			var floor = new[] { now, DateTime.SpecifyKind(recurrence.ActiveFromUtc, DateTimeKind.Utc), DateTime.SpecifyKind(recurrence.CreatedOn, DateTimeKind.Utc) }.Max();
			var anchored = !string.IsNullOrWhiteSpace(recurrence.WorkshiftId) || recurrence.ShiftId.HasValue || !string.IsNullOrWhiteSpace(recurrence.Crew);
			var generated = DateTime.SpecifyKind(recurrence.GeneratedThroughUtc, DateTimeKind.Utc);
			return anchored || generated <= floor ? floor : generated;
		}

		public static bool IsFinal(DepartmentTaskStates state) => state is DepartmentTaskStates.Verified or DepartmentTaskStates.Cancelled;

		/// <summary>Done is final only when the category does not require verification.</summary>
		public static bool IsClosed(DepartmentTask task, bool requiresVerification)
		{
			var state = (DepartmentTaskStates)task.State;
			return IsFinal(state) || state == DepartmentTaskStates.Done && !requiresVerification;
		}

		public static bool IsOpenWork(DepartmentTaskStates state) => state is DepartmentTaskStates.Open or DepartmentTaskStates.InProgress or DepartmentTaskStates.Blocked;

		public static bool CanTransition(DepartmentTaskStates from, DepartmentTaskStates to, bool requiresVerification)
		{
			switch (to)
			{
				case DepartmentTaskStates.InProgress:
					return from is DepartmentTaskStates.Open or DepartmentTaskStates.Blocked || from == DepartmentTaskStates.Done && requiresVerification;
				case DepartmentTaskStates.Blocked:
					return from is DepartmentTaskStates.Open or DepartmentTaskStates.InProgress;
				case DepartmentTaskStates.Done:
					return from is DepartmentTaskStates.Open or DepartmentTaskStates.InProgress;
				case DepartmentTaskStates.Verified:
					return from == DepartmentTaskStates.Done && requiresVerification;
				case DepartmentTaskStates.Cancelled:
					return IsOpenWork(from);
				case DepartmentTaskStates.Open:
					return from is DepartmentTaskStates.Done or DepartmentTaskStates.Verified or DepartmentTaskStates.Cancelled; // Reopen
				default:
					return false;
			}
		}

		public static bool IsOverdue(DepartmentTask task, DateTime now) =>
			task?.DueOn != null && IsOpenWork((DepartmentTaskStates)task.State) && task.DueOn.Value <= now;

		/// <summary>The reminder steps due now that have not been sent (the sweep sends each once).</summary>
		public static IEnumerable<DepartmentTaskReminderSteps> DueReminders(DepartmentTask task, int dueSoonMinutes, ISet<int> sent, DateTime now)
		{
			if (task?.DueOn == null || !IsOpenWork((DepartmentTaskStates)task.State))
				yield break;
			var due = task.DueOn.Value;
			if (dueSoonMinutes > 0 && now >= due.AddMinutes(-dueSoonMinutes) && now < due && !sent.Contains((int)DepartmentTaskReminderSteps.DueSoon))
				yield return DepartmentTaskReminderSteps.DueSoon;
			if (now >= due && !sent.Contains((int)DepartmentTaskReminderSteps.Due))
				yield return DepartmentTaskReminderSteps.Due;
		}

		/// <summary>Escalation steps (1-based index) due now and not yet sent.</summary>
		public static IEnumerable<int> DueEscalations(DepartmentTask task, IReadOnlyList<DepartmentTaskEscalationStep> ladder, ISet<int> sent, DateTime now)
		{
			if (task?.DueOn == null || ladder == null || !IsOpenWork((DepartmentTaskStates)task.State))
				yield break;
			for (var i = 0; i < ladder.Count; i++)
			{
				var step = ladder[i];
				if (step == null || step.AfterMinutes < 0) continue;
				if (now >= task.DueOn.Value.AddMinutes(step.AfterMinutes) && !sent.Contains(i + 1))
					yield return i + 1;
			}
		}

		public static IReadOnlyList<DepartmentTaskEscalationStep> Ladder(string json)
		{
			if (string.IsNullOrWhiteSpace(json)) return Array.Empty<DepartmentTaskEscalationStep>();
			try
			{
				return (Newtonsoft.Json.JsonConvert.DeserializeObject<List<DepartmentTaskEscalationStep>>(json) ?? new List<DepartmentTaskEscalationStep>())
					.Where(s => s != null).OrderBy(s => s.AfterMinutes).Take(5).ToList();
			}
			catch (Newtonsoft.Json.JsonException)
			{
				return Array.Empty<DepartmentTaskEscalationStep>();
			}
		}

		/// <summary>A failed checklist item's source reference: "{completionId}:{itemId}", both as lower-case GUIDs (null when either is not one).</summary>
		public static string ChecklistItemSourceRef(string completionId, string itemId) =>
			Guid.TryParse(completionId, out var completion) && Guid.TryParse(itemId, out var item) ? completion.ToString("D") + ":" + item.ToString("D") : null;

		/// <summary>A Records row's source reference: "{recordId}:{sectionKey}:{rowKey}" (null when a part is missing, too long or holds a colon).</summary>
		public static string RecordRowSourceRef(string recordId, string sectionKey, string rowKey)
		{
			var parts = new[] { recordId?.Trim(), sectionKey?.Trim(), rowKey?.Trim() };
			if (parts.Any(p => string.IsNullOrEmpty(p) || p.Length > 64 || p.Contains(':'))) return null;
			return string.Join(":", parts);
		}

		/// <summary>The parts of a Records row source reference (false when it is not one).</summary>
		public static bool TryParseRecordRowSourceRef(string sourceRef, out string recordId, out string sectionKey, out string rowKey)
		{
			recordId = sectionKey = rowKey = null;
			var parts = (sourceRef ?? string.Empty).Trim().Split(':');
			if (parts.Length != 3 || RecordRowSourceRef(parts[0], parts[1], parts[2]) != sourceRef.Trim()) return false;
			recordId = parts[0]; sectionKey = parts[1]; rowKey = parts[2];
			return true;
		}

		/// <summary>The built-in categories copied on first use (editable; never customer-specific).</summary>
		public static IReadOnlyList<DepartmentTaskCategory> Presets() => new[]
		{
			new DepartmentTaskCategory { Name = "Corrective action", Color = "#ed5565", SortOrder = 1, RequiresVerification = true, CompletionNoteRequired = true, DefaultPriority = (int)DepartmentTaskPriorities.High },
			new DepartmentTaskCategory { Name = "Maintenance", Color = "#f8ac59", SortOrder = 2 },
			new DepartmentTaskCategory { Name = "Administrative", Color = "#1c84c6", SortOrder = 3 },
			new DepartmentTaskCategory { Name = "Follow-up", Color = "#1ab394", SortOrder = 4 }
		};
	}
}
