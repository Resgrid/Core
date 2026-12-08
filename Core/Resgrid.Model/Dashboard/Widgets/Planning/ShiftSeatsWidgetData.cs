using System;
using System.Collections.Generic;

namespace Resgrid.Model.Dashboard.Widgets.Planning
{
	/// <summary>
	/// shifts.seats (shifts plan SM3 "shortfall alert plus a dashboard tile", §4.5): the open SM4 coverage alerts on SM3 seats (required
	/// positions and minimum complements) over the coming days, soonest first. Only members who may see the coverage look-ahead
	/// (IShiftCoverageService.GetAccessAsync: department admins and Create Shift holders every seat, group admins their groups') get rows.
	/// </summary>
	public sealed class ShiftSeatsWidgetData
	{
		/// <summary>The coverage look-ahead (Shifts module + Shifts.Coverage) and rotations and positions (Shifts.Rotations) are on.</summary>
		public bool Enabled { get; set; }

		/// <summary>False when the viewer may not see the coverage look-ahead (the Coverage pages refuse them).</summary>
		public bool CanView { get; set; }

		public int Days { get; set; }

		/// <summary>Open seat alerts in the range the viewer may see (before the row limit).</summary>
		public int AlertCount { get; set; }

		/// <summary>Seats still empty across those alerts (the sum of their shortfalls).</summary>
		public int SeatsShort { get; set; }

		/// <summary>Distinct shift days those alerts are on.</summary>
		public int ShiftDayCount { get; set; }

		/// <summary>Soonest first, capped at the instance's maxItems.</summary>
		public List<ShiftSeatShortfallItem> Items { get; set; } = new List<ShiftSeatShortfallItem>();

		/// <summary>The Coverage alerts page ("View all").</summary>
		public string AlertsUrl { get; set; }
	}

	public sealed class ShiftSeatShortfallItem
	{
		/// <summary>ShiftCoverageAlertId.</summary>
		public int AlertId { get; set; }

		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		/// <summary>Null when the shift's name could not be read.</summary>
		public string ShiftName { get; set; }

		/// <summary>The shift day's department-local date, "yyyy-MM-dd".</summary>
		public string Day { get; set; }

		public DateTime StartUtc { get; set; }

		public DateTime EndUtc { get; set; }

		/// <summary>"position" (a required SM3 position) or "complement" (a minimum complement seat: a position with no role).</summary>
		public string Kind { get; set; }

		public int? ShiftPositionId { get; set; }

		/// <summary>The position's name; null when it could not be read (the client shows the kind instead).</summary>
		public string SeatName { get; set; }

		/// <summary>The seat's group, when the position belongs to one.</summary>
		public string GroupName { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		public int Shortfall { get; set; }

		/// <summary>The shift day's seat view (/User/ShiftRotations/Day/{ShiftDayId}).</summary>
		public string Url { get; set; }
	}
}
