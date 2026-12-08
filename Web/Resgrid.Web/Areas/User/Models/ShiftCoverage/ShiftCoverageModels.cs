using System.Collections.Generic;

namespace Resgrid.Web.Areas.User.Models.ShiftCoverage
{
	// Shifts SM4 coverage look-ahead pages (shifts plan SM4, SF-11, VS17, VS18).

	public sealed class CoverageIndexView
	{
		public int Days { get; set; }

		public int? GroupId { get; set; }

		/// <summary>The groups the viewer may filter by (id, name).</summary>
		public List<KeyValuePair<int, string>> Groups { get; set; } = new List<KeyValuePair<int, string>>();

		/// <summary>The day options of the filter.</summary>
		public List<int> DayOptions { get; set; } = new List<int>();

		/// <summary>Shifts.Rotations is on: seat needs link to the day's seats page (off: to the shift day).</summary>
		public bool RotationsOn { get; set; }

		public List<CoverageDayView> DaysAhead { get; set; } = new List<CoverageDayView>();

		public int TotalShort { get; set; }

		public int ShiftDays { get; set; }
	}

	/// <summary>One department-local date of the look-ahead.</summary>
	public sealed class CoverageDayView
	{
		public string DayText { get; set; }

		public List<CoverageRowView> Rows { get; set; } = new List<CoverageRowView>();
	}

	/// <summary>One need short on one shift day.</summary>
	public sealed class CoverageRowView
	{
		public int ShiftDayId { get; set; }

		public string ShiftName { get; set; }

		public string Starts { get; set; }

		public string GroupName { get; set; }

		public int Kind { get; set; }

		public string KindText { get; set; }

		public string NeedName { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		public int Shortfall { get; set; }

		public int Available { get; set; }

		/// <summary>The open alert's first seen and notified moments (department local), when there is one.</summary>
		public string AlertFirstSeen { get; set; }

		public string AlertNotified { get; set; }

		/// <summary>Positions and complements link to the SM3 seats page; group roles to the shift day.</summary>
		public bool IsSeat { get; set; }

		/// <summary>Seats: the UTC moment the seat was found shortest ("yyyy-MM-ddTHH:mm:ssZ"), so the seats page opens there; null opens the day's start.</summary>
		public string SeatAt { get; set; }
	}

	public sealed class CoverageAlertsView
	{
		public List<CoverageAlertRowView> Alerts { get; set; } = new List<CoverageAlertRowView>();

		/// <summary>Shifts.Rotations is on: seat alerts link to the day's seats page (off: to the shift day).</summary>
		public bool RotationsOn { get; set; }
	}

	public sealed class CoverageAlertRowView
	{
		public int ShiftDayId { get; set; }

		public string DayText { get; set; }

		public string ShiftName { get; set; }

		public string Starts { get; set; }

		public string GroupName { get; set; }

		public int Kind { get; set; }

		public string KindText { get; set; }

		public string NeedName { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		public int Shortfall { get; set; }

		public string FirstSeen { get; set; }

		public string LastSeen { get; set; }

		public string Notified { get; set; }

		public bool IsSeat { get; set; }
	}
}
