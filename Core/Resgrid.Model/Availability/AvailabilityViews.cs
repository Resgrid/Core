using System;
using System.Collections.Generic;

namespace Resgrid.Model.Availability
{
	/// <summary>A shift day's segment adjustments with what the reader may change (SF-35).</summary>
	public sealed class SegmentDay
	{
		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		public string ShiftName { get; set; }

		/// <summary>Department-local date.</summary>
		public DateTime Day { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary>The day's rostered members (one row per member and group slot).</summary>
		public List<SegmentDayMember> Members { get; set; } = new List<SegmentDayMember>();

		public List<ShiftSegmentAdjustment> Adjustments { get; set; } = new List<ShiftSegmentAdjustment>();

		/// <summary>
		/// The adjustments the reader may remove: the check the removal makes, against the adjustment's group (its slot's group when it
		/// names none).
		/// </summary>
		public HashSet<int> DeletableAdjustmentIds { get; set; } = new HashSet<int>();

		/// <summary>The reader may adjust at least one member's segment.</summary>
		public bool CanAdjust { get; set; }
	}

	public sealed class SegmentDayMember
	{
		public string UserId { get; set; }

		public int? GroupId { get; set; }

		/// <summary>The reader supervises this slot (the check the day's add and remove use).</summary>
		public bool CanAdjust { get; set; }
	}

	/// <summary>How a department uses availability (Admin Assist evidence).</summary>
	public sealed class AvailabilityUsage
	{
		/// <summary>Current members with at least one live window.</summary>
		public int MembersWithWindows { get; set; }

		/// <summary>Current members with at least one live stand-by window.</summary>
		public int MembersWithStandby { get; set; }

		/// <summary>Live windows that carry a staffing level.</summary>
		public int WindowsWithStaffingLevel { get; set; }

		/// <summary>Live windows converted from Staffing Schedules.</summary>
		public int ConvertedWindows { get; set; }

		/// <summary>Current members who still have active Staffing Schedules (not yet converted).</summary>
		public int MembersWithStaffingSchedules { get; set; }

		/// <summary>Current members with at least one labor class.</summary>
		public int MembersWithLaborClass { get; set; }
	}
}
