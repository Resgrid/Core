using System;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>A member's "coming" answer to an SM5 emergency recall (shifts plan §4.10, SM7 callbacks). The recall gives no arrival or end time,
	/// so the timecard line carries no hours of its own: the callback minimum pays it, and the approver confirms the hours.</summary>
	public sealed class WorkforceRecallCallback
	{
		public int RecallId { get; set; }
		public string UserId { get; set; }
		public DateTime RespondedOnUtc { get; set; }
		public int? EtaMinutes { get; set; }
		public int? CallId { get; set; }
	}

	/// <summary>A member's response to a call, from data Resgrid already has (shifts plan §4.15): a status set toward the call (action log with
	/// the call as destination) and / or a check-in recorded on it.</summary>
	public sealed class WorkforceCallActivity
	{
		public int CallId { get; set; }
		public string UserId { get; set; }
		/// <summary>The first status or check-in on the call (UTC).</summary>
		public DateTime FirstOnUtc { get; set; }
		public bool Responded { get; set; }
		public bool CheckedIn { get; set; }
	}
}
