using System;
using System.Collections.Generic;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>
	/// Submitted timecards waiting for one approver to approve them directly (the "My reviews" timecard lane, Workforce Pro SM11 lane 10).
	/// Ids, the member and the period only: never hours or money.
	/// </summary>
	public sealed class WorkforceTimecardApprovalQueue
	{
		/// <summary>Every card waiting on the approver (a floor when the scan stopped at its cap).</summary>
		public int Total { get; set; }

		/// <summary>The oldest submissions first, up to the asked number.</summary>
		public List<WorkforceTimecardApprovalQueueItem> Items { get; set; } = new List<WorkforceTimecardApprovalQueueItem>();
	}

	public sealed class WorkforceTimecardApprovalQueueItem
	{
		public string TimecardId { get; set; }
		public string UserId { get; set; }
		/// <summary>The pay period, department local dates, both inclusive.</summary>
		public DateTime PeriodStart { get; set; }
		public DateTime PeriodEnd { get; set; }
		public DateTime? SubmittedOn { get; set; }
	}
}
