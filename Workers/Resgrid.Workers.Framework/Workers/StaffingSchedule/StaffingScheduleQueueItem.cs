using System;
using System.Collections.Generic;
using Resgrid.Model;

namespace Resgrid.Workers.Framework
{
	public class StaffingScheduleQueueItem: QueueItem
	{
		public ScheduledTask ScheduledTask { get; set; }
		public Department Department { get; set; }
		/// <summary>The occurrence this run applies (UTC), when the scheduler pass computed it.</summary>
		public DateTime? DueUtc { get; set; }
		/// <summary>A later scheduled change this occurrence would undo already ran on the local day (StaffingScheduleLogic.DueItems): logged, not applied.</summary>
		public bool Superseded { get; set; }
		/// <summary>For a department staffing reset: the members whose own later scheduled change already ran that day (left as they are).</summary>
		public HashSet<string> SupersededUserIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
	}
}