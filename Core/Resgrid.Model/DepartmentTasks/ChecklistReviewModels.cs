using System;
using System.Collections.Generic;

namespace Resgrid.Model.DepartmentTasks
{
	// Workforce Pro SM11 Supervisor review (shifts-scheduling-modernization-plan.md §11.5, §12). Values are stored as ints; never renumber.
	// Review lives in Workforce Pro side tables so the free Checklists tables, run states and witness flow are untouched: a policy per
	// checklist definition, one review row per submitted completion that needs review, and an append-only action log whose private
	// Content holds the reviewer's comment.

	/// <summary>None (default: nothing changes until a department turns it on), FailedOnly (runs with a failed item), or All runs.</summary>
	public enum ChecklistReviewPolicies { None = 0, FailedOnly = 1, All = 2 }

	/// <summary>Who reviews: a personnel role, a group's admins, one named member, or the on-duty crew lead (CrewLead, after SM3: ReviewerId is an
	/// SM3 crew label, or "*" for whichever crew is on duty; the lead is an on-duty member of that crew who is a group admin, or any on-duty member
	/// of it when none of them is, read at the moment of review).</summary>
	public enum ChecklistReviewerKinds { Role = 1, GroupAdmins = 2, Person = 3, CrewLead = 4 }

	/// <summary>Pending (waiting on a reviewer), Acknowledged (clean run, noted), Returned (sent back for a correction run), Approved.</summary>
	public enum ChecklistReviewStates { Pending = 1, Acknowledged = 2, Returned = 3, Approved = 4 }

	public enum ChecklistReviewActionKinds { Requested = 1, Acknowledged = 2, Returned = 3, Approved = 4, Reminded = 5, Escalated = 6, CorrectionLinked = 7, Overdue = 8 }

	/// <summary>A definition's review policy (configuration; operational). One row per checklist definition that has a policy.</summary>
	public sealed class ChecklistReviewPolicy : WorkforceRow
	{
		public string DefinitionId { get; set; }
		public int Policy { get; set; }
		public int ReviewerKind { get; set; }
		/// <summary>Role id, group id (as text) or member user id.</summary>
		public string ReviewerId { get; set; }
		/// <summary>Minutes after submission the review is due (0: no due time).</summary>
		public int DueMinutes { get; set; }
		/// <summary>Separation of duties (D30): false by default, so the submitter never reviews their own run.</summary>
		public bool AllowSubmitterReview { get; set; }
		/// <summary>Approve needs a signature at this level (null: none; SignatureLevels.Attest or StepUp).</summary>
		public int? ApprovalSignatureLevel { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>
	/// The review of one submitted completion (operational: ids, states, people, times, counts). Created when a run is submitted while the
	/// policy applies and the department is licensed; never for runs submitted while unlicensed (no backfill, REQ-G2-07).
	/// </summary>
	public sealed class ChecklistReview : WorkforceRow
	{
		public string CompletionId { get; set; }
		public string DefinitionId { get; set; }
		public string VersionId { get; set; }
		public string OccurrenceId { get; set; }
		public string SubmitterUserId { get; set; }
		public DateTime SubmittedOn { get; set; }
		public int FailedItemCount { get; set; }
		public int Policy { get; set; }
		public int ReviewerKind { get; set; }
		public string ReviewerId { get; set; }
		public bool AllowSubmitterReview { get; set; }
		public int? ApprovalSignatureLevel { get; set; }
		public int State { get; set; } = (int)ChecklistReviewStates.Pending;
		public DateTime? DueOn { get; set; }
		public string ReviewedByUserId { get; set; }
		public DateTime? ReviewedOn { get; set; }
		public string SignatureId { get; set; }
		/// <summary>This review's run corrects an earlier returned run (the returned completion's id).</summary>
		public string CorrectsCompletionId { get; set; }
		/// <summary>Set on a Returned review when the correction run is submitted.</summary>
		public string CorrectedByCompletionId { get; set; }
		public DateTime? OverdueRaisedOn { get; set; }
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>Append-only review log. <c>Content</c> is wholly private JSON {"Note": "..."} (a reviewer's comment), ADP-sealed.</summary>
	public sealed class ChecklistReviewAction : WorkforceRow
	{
		public string ReviewId { get; set; }
		public string CompletionId { get; set; }
		public int Kind { get; set; }
		public int Step { get; set; }
		public string SubjectUserId { get; set; }
		public string Content { get; set; }
		public bool IsProtected { get; set; }
	}

	public static class ChecklistReviewRules
	{
		/// <summary>Whether a submitted run needs review under the policy.</summary>
		public static bool Applies(ChecklistReviewPolicies policy, int failedItemCount) =>
			policy == ChecklistReviewPolicies.All || policy == ChecklistReviewPolicies.FailedOnly && failedItemCount > 0;

		/// <summary>Batch acknowledge never covers a run with a failed item (§11.5).</summary>
		public static bool CanBatchAcknowledge(ChecklistReview review) =>
			review != null && review.State == (int)ChecklistReviewStates.Pending && review.FailedItemCount == 0;

		public static bool IsOpen(ChecklistReview review) => review != null && review.State == (int)ChecklistReviewStates.Pending;
	}

	/// <summary>One lane of the "My reviews" inbox (§11.5): each item links to its own module page and keeps that module's gate.</summary>
	public enum ReviewInboxLanes
	{
		ChecklistRuns = 1,
		TaskVerification = 2,
		RecordsReviews = 3,
		WorkOrdersAwaitingClose = 4,
		TrainingSubmissions = 5,
		ShiftLogs = 6,
		TradeApprovals = 7,
		ApprovalRequests = 8,
		/// <summary>Readiness Pro fire watches past their monitoring period, waiting for the actor to close them out (a module lane: built from the
		/// registered <c>IReviewInboxLaneSource</c>, which keeps the fire-protection gate).</summary>
		FireWatchCloseOuts = 9,
		/// <summary>Workforce Pro submitted timecards the actor can approve directly (a module lane: built from the registered
		/// <c>IReviewInboxLaneSource</c>, which keeps the pay module's gate; empty while an approval chain decides timecards).</summary>
		TimecardApprovals = 10
	}

	public sealed class ReviewInboxItem
	{
		public ReviewInboxLanes Lane { get; set; }
		public string Id { get; set; }
		/// <summary>An operational label (checklist name and target, task number and title, record number).</summary>
		public string Label { get; set; }
		public string SubmittedByUserId { get; set; }
		public string SubmittedByName { get; set; }
		public DateTime? SubmittedOn { get; set; }
		public DateTime? DueOn { get; set; }
		public bool Overdue { get; set; }
		public int FailedItemCount { get; set; }
		/// <summary>The page that handles the item (relative to the site root).</summary>
		public string Path { get; set; }
	}

	public sealed class ReviewInbox
	{
		public List<ReviewInboxLaneView> Lanes { get; set; } = new List<ReviewInboxLaneView>();
	}

	public sealed class ReviewInboxLaneView
	{
		public ReviewInboxLanes Lane { get; set; }
		public int Count { get; set; }
		public List<ReviewInboxItem> Items { get; set; } = new List<ReviewInboxItem>();
		/// <summary>Link to the module's own full list when the lane shows only the first items.</summary>
		public string MorePath { get; set; }
		/// <summary>One link per queue when a lane merges several queues and more than one has items past those shown (the training lane: training
		/// hours to review and assessment attempts to grade); <see cref="MorePath"/> is then empty.</summary>
		public List<ReviewInboxMoreLink> MoreLinks { get; set; } = new List<ReviewInboxMoreLink>();
	}

	/// <summary>A lane continuation to one of its queues' own list; <see cref="Queue"/> names it for the link text.</summary>
	public sealed class ReviewInboxMoreLink
	{
		public string Queue { get; set; }
		public string Path { get; set; }
	}

	public sealed class ChecklistReviewPolicyInput
	{
		public int Policy { get; set; }
		public int ReviewerKind { get; set; } = (int)ChecklistReviewerKinds.Role;
		public string ReviewerId { get; set; }
		public int DueMinutes { get; set; }
		public bool AllowSubmitterReview { get; set; }
		public int? ApprovalSignatureLevel { get; set; }
		public int Revision { get; set; }
	}

	/// <summary>The review panel on a completion page and its evidence PDF.</summary>
	public sealed class ChecklistReviewView
	{
		public ChecklistReview Review { get; set; }
		public string ReviewedByName { get; set; }
		public List<DepartmentTaskTimelineEntry> Actions { get; set; } = new List<DepartmentTaskTimelineEntry>();
		public bool CanAcknowledge { get; set; }
		public bool CanApprove { get; set; }
		public bool CanReturn { get; set; }
		public bool PrivateRedacted { get; set; }
	}
}
