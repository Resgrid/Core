using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Web.Areas.User.Models.Tasks
{
	/// <summary>What every Tasks page's shell needs (Tasks/_Shell): the module access, the section, the flashed messages.</summary>
	public sealed class TaskShellView
	{
		public DepartmentTaskModuleAccess Access { get; set; } = new DepartmentTaskModuleAccess();
		/// <summary>When the Workforce Pro dunning grace ends (UTC); set for department admins only.</summary>
		public DateTime? GraceEndsUtc { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
		/// <summary>The manager holds Manage tasks but no seat (the no-seat hint).</summary>
		public bool SeatMissing => Access != null && Access.Writable && Access.HasManagePermission && !Access.HoldsSeat;
	}

	public sealed class TaskUnavailableView
	{
		public string Message { get; set; }
		public int StatusCode { get; set; }
		/// <summary>Set when the page needs the protected-data grant: the Reopen destination ("View" or "Edit") and the task id.</summary>
		public string UnlockDestination { get; set; }
		public string UnlockId { get; set; }
	}

	/// <summary>My tasks: the three task lanes and the member's open record work (D36).</summary>
	public sealed class TaskIndexView
	{
		public DepartmentTaskPage Mine { get; set; } = new DepartmentTaskPage();
		public DepartmentTaskPage Audiences { get; set; } = new DepartmentTaskPage();
		public DepartmentTaskPage Created { get; set; } = new DepartmentTaskPage();
		public List<DepartmentTaskRecordWorkItem> RecordWork { get; set; } = new List<DepartmentTaskRecordWorkItem>();
		public bool CanWrite { get; set; }
	}

	/// <summary>The board's filter (a GET form, so a filtered board can be bookmarked; lists carry no private text).</summary>
	public sealed class TaskBoardFilter
	{
		public int? State { get; set; }
		public string Category { get; set; }
		public int? Audience { get; set; }
		public bool Overdue { get; set; }
		public bool NeedsOwner { get; set; }
		/// <summary>Only Done tasks whose category requires verification (what the "awaiting verification" tile counts).</summary>
		public bool AwaitingVerification { get; set; }
		public int Page { get; set; }

		public bool IsEmpty => !State.HasValue && string.IsNullOrWhiteSpace(Category) && !Audience.HasValue && !Overdue && !NeedsOwner && !AwaitingVerification;
	}

	public sealed class TaskBoardView
	{
		public DepartmentTaskBoardCounts Counts { get; set; } = new DepartmentTaskBoardCounts();
		public DepartmentTaskPage Page { get; set; } = new DepartmentTaskPage();
		public TaskBoardFilter Filter { get; set; } = new TaskBoardFilter();
		public List<DepartmentTaskCategory> Categories { get; set; } = new List<DepartmentTaskCategory>();
		/// <summary>Set when the "needs an owner" drill scanned only the first open tasks.</summary>
		public int? NeedsOwnerScanned { get; set; }
		/// <summary>Bulk reassign and cancel are offered (a seated manager while licensed; SM10b).</summary>
		public bool CanBulk { get; set; }
		/// <summary>Bulk reassign targets.</summary>
		public List<SelectListItem> Audiences { get; set; } = new List<SelectListItem>();
		public bool HasPrevious => Page.Skip > 0;
		public bool HasNext => Page.Skip + Page.Items.Count < Page.Total;
	}

	public sealed class TaskDetailView
	{
		public DepartmentTaskDetail Detail { get; set; }
		/// <summary>User id → display name (case-insensitive).</summary>
		public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		/// <summary>Reassign choices (only when the actor may reassign).</summary>
		public List<SelectListItem> Audiences { get; set; } = new List<SelectListItem>();
		public bool ProtectionEnforced { get; set; }
		public bool CanWrite { get; set; }

		public string Name(string userId) =>
			string.IsNullOrWhiteSpace(userId) ? null : Names != null && Names.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : userId;
	}

	/// <summary>The task form. Audience is one "kind:id" choice (TaskAudienceValue) so the picker is a single keyboard-friendly select.</summary>
	public sealed class TaskFormInput
	{
		public string Id { get; set; }
		public string Title { get; set; }
		public string Description { get; set; }
		public string CategoryId { get; set; }
		public int? Priority { get; set; }
		/// <summary>Department local time on the form; converted to UTC by the controller.</summary>
		public DateTime? DueOn { get; set; }
		public string Audience { get; set; }
		public string RequestId { get; set; }
		public int Revision { get; set; }
		// SM10b sources: the service checks the source and takes its reference, label and call from it.
		public int SourceKind { get; set; }
		public string SourceRef { get; set; }
		public int? CallId { get; set; }
		/// <summary>The source's label shown read-only on the form.</summary>
		public string SourceLabel { get; set; }
	}

	public sealed class TaskEditView
	{
		public TaskFormInput Input { get; set; } = new TaskFormInput();
		public bool IsNew => string.IsNullOrWhiteSpace(Input?.Id);
		public List<DepartmentTaskCategory> Categories { get; set; } = new List<DepartmentTaskCategory>();
		public List<SelectListItem> Audiences { get; set; } = new List<SelectListItem>();
		/// <summary>The actor may assign to others (Manage tasks + seat); otherwise the only audience is "Myself" (D35).</summary>
		public bool CanAssignOthers { get; set; }
		/// <summary>The task's current audience, shown read-only when editing (reassigning is its own action).</summary>
		public string AudienceLabel { get; set; }
		/// <summary>Editing a protected task whose description is redacted: the form waits for the unlock.</summary>
		public bool Locked { get; set; }
		public bool ProtectionEnforced { get; set; }
		/// <summary>A sourced task whose source text (a violation's corrective action) is protected and was not revealed: left out.</summary>
		public bool SourceDescriptionRedacted { get; set; }
	}

	public sealed class TaskCategoriesView
	{
		public List<DepartmentTaskCategory> Categories { get; set; } = new List<DepartmentTaskCategory>();
		public bool ShowArchived { get; set; }
		public bool CanWrite { get; set; }
	}

	public sealed class TaskEscalationRowInput
	{
		public int? AfterMinutes { get; set; }
		/// <summary>"0:" department admins, or "kind:id" for a person (1), role (2) or group (3); empty: no step.</summary>
		public string Target { get; set; }
	}

	public sealed class TaskCategoryFormInput
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public string Color { get; set; } = "#1c84c6";
		public int SortOrder { get; set; }
		public int DefaultPriority { get; set; } = (int)DepartmentTaskPriorities.Normal;
		public bool RequiresVerification { get; set; }
		public bool VerifierMustDiffer { get; set; } = true;
		public bool CompletionNoteRequired { get; set; }
		public bool CompletionPhotoRequired { get; set; }
		/// <summary>Null: no signature; 1 L1 attest; 2 L2 step-up.</summary>
		public int? CompletionSignatureLevel { get; set; }
		public int DueSoonMinutes { get; set; } = 60;
		public bool IsArchived { get; set; }
		public int Revision { get; set; }
		public List<TaskEscalationRowInput> Escalation { get; set; } = new List<TaskEscalationRowInput>();
	}

	public sealed class TaskCategoryEditView
	{
		public TaskCategoryFormInput Input { get; set; } = new TaskCategoryFormInput();
		public bool IsNew => string.IsNullOrWhiteSpace(Input?.Id);
		/// <summary>Escalation targets: department admins, people, roles and groups (grouped options).</summary>
		public List<SelectListItem> Targets { get; set; } = new List<SelectListItem>();
		public bool CanWrite { get; set; }
	}

	/// <summary>One task table (a My tasks lane or the board page): which columns and row actions show.</summary>
	public sealed class TaskTableView
	{
		public IReadOnlyList<DepartmentTaskSummary> Items { get; set; } = Array.Empty<DepartmentTaskSummary>();
		/// <summary>Accessible caption of the table.</summary>
		public string Caption { get; set; }
		/// <summary>Rows offer the Claim button (My audiences lane, writable).</summary>
		public bool ClaimButtons { get; set; }
		public bool ShowAudience { get; set; } = true;
		public bool ShowOwner { get; set; } = true;
		/// <summary>The board's bulk form id: rows get a checkbox posting "id:revision" with that form (SM10b).</summary>
		public string SelectFormId { get; set; }
	}

	// ---------------------------------------------------------------- SM10b

	/// <summary>Board bulk actions: the checked rows as "taskId:revision", the action and its audience or note.</summary>
	public sealed class TaskBulkForm
	{
		public string BulkAction { get; set; }
		public List<string> Selected { get; set; } = new List<string>();
		public string Audience { get; set; }
		public string Note { get; set; }
	}

	public sealed class TaskRecurringView
	{
		public List<DepartmentTaskRecurrenceView> Items { get; set; } = new List<DepartmentTaskRecurrenceView>();
		public bool ShowInactive { get; set; }
		public bool CanWrite { get; set; }
	}

	/// <summary>The recurrence form. Anchor is "w:{workshiftId}" (a static workshift) or "s:{shiftId}" (a shift's days) for Per shift.</summary>
	public sealed class TaskRecurrenceFormInput
	{
		public string Id { get; set; }
		public string Title { get; set; }
		public string Description { get; set; }
		public string CategoryId { get; set; }
		public int? Priority { get; set; }
		public string Audience { get; set; }
		public int Frequency { get; set; } = 2;
		public string TimeZoneId { get; set; }
		public DateTime StartDate { get; set; } = DateTime.UtcNow.Date;
		public DateTime? EndDate { get; set; }
		public string TimesOfDay { get; set; } = "08:00";
		/// <summary>Checked weekdays (0 Sunday … 6 Saturday) for Weekly.</summary>
		public List<int> Weekdays { get; set; } = new List<int>();
		public int DayOfMonth { get; set; } = 1;
		public int MonthOfYear { get; set; } = 1;
		public int DueAfterMinutes { get; set; } = 60;
		public string Anchor { get; set; }
		public bool IsActive { get; set; } = true;
		public int Revision { get; set; }

		public int WeekdayMask => Weekdays == null || Weekdays.Count == 0 ? 127 : Weekdays.Where(d => d >= 0 && d <= 6).Distinct().Sum(d => 1 << d);
	}

	public sealed class TaskRecurrenceEditView
	{
		public TaskRecurrenceFormInput Input { get; set; } = new TaskRecurrenceFormInput();
		public bool IsNew => string.IsNullOrWhiteSpace(Input?.Id);
		/// <summary>The saved recurrence (next starts, open occurrences with Skip); null for a new one.</summary>
		public DepartmentTaskRecurrenceView View { get; set; }
		public List<DepartmentTaskCategory> Categories { get; set; } = new List<DepartmentTaskCategory>();
		public List<SelectListItem> Audiences { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Anchors { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> TimeZones { get; set; } = new List<SelectListItem>();
		/// <summary>The description is redacted (protected department, no grant): the form waits for the unlock.</summary>
		public bool Locked { get; set; }
		public bool CanWrite { get; set; }
		public bool ProtectionEnforced { get; set; }
	}

	/// <summary>The report's filter (department-local dates, inclusive) and grouping.</summary>
	public sealed class TaskReportFilter
	{
		public DateTime? From { get; set; }
		public DateTime? Until { get; set; }
		public int GroupBy { get; set; } = (int)DepartmentTaskReportGroupings.Owner;
	}

	public sealed class TaskReportView
	{
		public TaskReportFilter Filter { get; set; } = new TaskReportFilter();
		public DepartmentTaskReport Report { get; set; } = new DepartmentTaskReport();
	}

	/// <summary>The linked-tasks panel on a source page (an inspection violation, a call).</summary>
	public sealed class TaskLinksView
	{
		public DepartmentTaskLinkedTasks Linked { get; set; } = new DepartmentTaskLinkedTasks();
		public int SourceKind { get; set; }
		public string SourceRef { get; set; }
		/// <summary>A compact panel (inside a table cell) instead of an ibox.</summary>
		public bool Compact { get; set; }
	}

	public static class TaskDisplay
	{
		private static readonly System.Text.RegularExpressions.Regex HexColor = new System.Text.RegularExpressions.Regex("^#[0-9a-fA-F]{6}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

		/// <summary>A category colour safe to put in a style attribute (#rrggbb only), else null.</summary>
		public static string SafeColor(string color) => !string.IsNullOrWhiteSpace(color) && HexColor.IsMatch(color.Trim()) ? color.Trim() : null;

		public static string StateLabelClass(int state) => (DepartmentTaskStates)state switch
		{
			DepartmentTaskStates.Open => "label-info",
			DepartmentTaskStates.InProgress => "label-primary",
			DepartmentTaskStates.Blocked => "label-warning",
			DepartmentTaskStates.Done => "label-success",
			DepartmentTaskStates.Verified => "label-success",
			_ => "label-default"
		};

		public static string PriorityLabelClass(int priority) => (DepartmentTaskPriorities)priority switch
		{
			DepartmentTaskPriorities.Urgent => "label-danger",
			DepartmentTaskPriorities.High => "label-warning",
			DepartmentTaskPriorities.Low => "label-default",
			_ => "label-plain"
		};

		/// <summary>The row highlight: overdue first, then blocked or ownerless.</summary>
		public static string RowClass(DepartmentTaskSummary task) =>
			task == null ? null : task.Overdue ? "danger" : task.State == (int)DepartmentTaskStates.Blocked || task.OwnerInactive ? "warning" : null;
	}

	/// <summary>The "kind:id" value of an audience or escalation choice.</summary>
	public static class TaskAudienceValue
	{
		public static string Format(int kind, string id) => kind.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (id ?? string.Empty);

		public static string Format(DepartmentTaskAudienceKinds kind, string id) => Format((int)kind, id);

		public static bool TryParse(string value, out int kind, out string id)
		{
			kind = 0;
			id = null;
			if (string.IsNullOrWhiteSpace(value))
				return false;
			var colon = value.IndexOf(':');
			if (colon <= 0 || !int.TryParse(value.Substring(0, colon), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out kind) || kind < 0)
				return false;
			id = value.Substring(colon + 1).Trim();
			if (id.Length == 0)
				id = null;
			return kind == 0 || id != null;
		}
	}
}
