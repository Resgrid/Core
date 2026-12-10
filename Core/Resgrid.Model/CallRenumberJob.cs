using System;

namespace Resgrid.Model
{
	public enum CallRenumberJobState
	{
		Queued,
		Refreshing,
		Completed,
		Stale,
		Denied,
		Canceled,
		Failed,
		RefreshFailed
	}

	public sealed class CallRenumberJob
	{
		public Guid JobId { get; set; }
		public int DepartmentId { get; set; }
		public string UserId { get; set; }
		public string Reason { get; set; }
		public string Fingerprint { get; set; }
		public DateTime ReferenceUtc { get; set; }
		public bool ReferenceIsCurrent { get; set; }
		public bool IsReassignment { get; set; }
		public DateTime CreatedOn { get; set; }
		public DateTime? ApprovedOn { get; set; }
		public DateTime ExpiresOn { get; set; }
		public DateTime NextAttemptOn { get; set; }
		public DateTime? FinishedOn { get; set; }
		public Guid? ReverseJobId { get; set; }
		public DateTime? FromDate { get; set; }
		public int Calls { get; set; }
		public int Changed { get; set; }
		public int LastProjectedCallId { get; set; }
		// A null cursor belongs to a job created before notification progress was tracked.
		public int? LastNotifiedCallId { get; set; }
		public int Failures { get; set; }
		public CallRenumberJobState State { get; set; }
	}

	public sealed class CallRenumberReview
	{
		public Guid JobId { get; set; }
		public int DepartmentId { get; set; }
		public string UserId { get; set; }
		public string Fingerprint { get; set; }
		public DateTime? ReferenceUtc { get; set; }
		public Guid? ReverseJobId { get; set; }
		public bool IsReassignment { get; set; }
		public DateTime ExpiresOn { get; set; }
	}

	public sealed class CallRenumberAuditEntry
	{
		public DateTime OccurredOn { get; set; }
		public string UserId { get; set; }
		public string Action { get; set; }
		public string Reason { get; set; }
	}
}
