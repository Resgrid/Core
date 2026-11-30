using System;

namespace Resgrid.Web.Services.Models.v4.DepartmentTasks
{
	/// <summary>The Workforce Pro Tasks v4 envelope: the standard response fields plus the payload and the contract version Omni checks.</summary>
	public sealed class TasksApiResult<T> : StandardApiResponseV4Base
	{
		public T Data { get; set; }
		public int ContractVersion { get; set; } = 1;
	}

	/// <summary>
	/// Create a task. A Person audience with no AudienceId is a task for the signed-in member (D35: no seat needed); assigning to anyone
	/// else needs the Manage tasks permission and a seat. Send a GUID RequestId: a resent create (Omni offline) returns the stored task.
	/// </summary>
	public sealed class TaskCreateInput
	{
		public string Title { get; set; }
		public string Description { get; set; }
		public string CategoryId { get; set; }
		/// <summary>DepartmentTaskPriorities (Low 1, Normal 2, High 3, Urgent 4); null takes the category's default.</summary>
		public int? Priority { get; set; }
		public DateTime? DueOn { get; set; }
		/// <summary>DepartmentTaskAudienceKinds (Person 1, Role 2, Group 3, Unit 4); null is Person.</summary>
		public int? AudienceKind { get; set; }
		/// <summary>The member's user id (Person), or the role, group or unit id as text.</summary>
		public string AudienceId { get; set; }
		/// <summary>DepartmentTaskSourceKinds; null is Manual.</summary>
		public int? SourceKind { get; set; }
		public string SourceRef { get; set; }
		public string SourceLabel { get; set; }
		public int? CallId { get; set; }
		public string RequestId { get; set; }
	}

	/// <summary>Edit the operational fields and the description of an open task (its creator or a manager).</summary>
	public sealed class TaskEditInput
	{
		public string TaskId { get; set; }
		public string Title { get; set; }
		public string Description { get; set; }
		public string CategoryId { get; set; }
		public int Priority { get; set; }
		public DateTime? DueOn { get; set; }
		/// <summary>The revision the client last read; a stale revision is refused (409).</summary>
		public int Revision { get; set; }
	}

	/// <summary>
	/// A step on one task: claim, release, start, block (Note is the reason), unblock, complete (Note is the completion note), verify,
	/// return (Note is required by the verifier), cancel and reopen (Note is the reason).
	/// </summary>
	public sealed class TaskCommandInput
	{
		public string TaskId { get; set; }
		/// <summary>The revision the client last read; a stale revision is refused (409), so two members claiming one task get one winner.</summary>
		public int Revision { get; set; }
		public string Note { get; set; }
	}

	/// <summary>Reassign a task to another audience (managers with a seat).</summary>
	public sealed class TaskReassignInput
	{
		public string TaskId { get; set; }
		public int Revision { get; set; }
		public int AudienceKind { get; set; }
		public string AudienceId { get; set; }
	}

	public sealed class TaskCommentInput
	{
		public string TaskId { get; set; }
		public string Note { get; set; }
	}

	// ---------------------------------------------------------------- SM10b

	/// <summary>
	/// Complete with the category's policy as multipart/form-data: Note, an optional photo File (PNG or JPEG, 10 MB) or the FileId of a photo
	/// already attached (Omni uploads first through AttachFile), and the signature statement. The signature's proof is this session's
	/// server-side step-up evidence, never a field.
	/// </summary>
	public sealed class TaskCompleteForm
	{
		public string TaskId { get; set; }
		public int Revision { get; set; }
		public string Note { get; set; }
		public string FileId { get; set; }
		public string Statement { get; set; }
		public Microsoft.AspNetCore.Http.IFormFile File { get; set; }
	}

	/// <summary>Attach a file (PNG, JPEG or PDF, 10 MB) to a task's timeline, with an optional comment, as multipart/form-data.</summary>
	public sealed class TaskAttachForm
	{
		public string TaskId { get; set; }
		public string Note { get; set; }
		public Microsoft.AspNetCore.Http.IFormFile File { get; set; }
	}

	/// <summary>Create (blank RecurrenceId) or edit a recurring task.</summary>
	public sealed class TaskRecurrenceSaveInput
	{
		public string RecurrenceId { get; set; }
		public Resgrid.Model.DepartmentTasks.DepartmentTaskRecurrenceInput Recurrence { get; set; }
	}

	public sealed class TaskRecurrenceActiveInput
	{
		public string RecurrenceId { get; set; }
		public int Revision { get; set; }
		public bool Active { get; set; }
	}

	/// <summary>Board bulk actions: Action 1 reassign (AudienceKind/AudienceId), 2 cancel (Note); each item with the revision the client read.</summary>
	public sealed class TaskBulkApiInput
	{
		public int Action { get; set; }
		public System.Collections.Generic.List<Resgrid.Model.DepartmentTasks.DepartmentTaskBulkItem> Items { get; set; } = new System.Collections.Generic.List<Resgrid.Model.DepartmentTasks.DepartmentTaskBulkItem>();
		public int AudienceKind { get; set; }
		public string AudienceId { get; set; }
		public string Note { get; set; }
	}
}
