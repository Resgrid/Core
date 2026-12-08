using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Coverage
{
	// Shifts SM4 coverage look-ahead (v4). Department-local dates are "yyyy-MM-dd" strings; moments are UTC. Every route is 404 while the
	// Shifts module or the department's Shifts.Coverage flag is off. For a member who supervises no shifts, GetCoverageAccess answers 200 with
	// CanView false (the probe); the data routes, GetLookAhead and GetOpenAlerts, answer 403.

	public class GetCoverageAccessResult : StandardApiResponseV4Base
	{
		public CoverageAccessResultData Data { get; set; }
	}

	public class CoverageAccessResultData
	{
		public bool Enabled { get; set; }

		/// <summary>The member supervises shifts (department admin, Create Shift holder or group admin) and may read coverage.</summary>
		public bool CanView { get; set; }

		/// <summary>Every group (department admins, Create Shift holders); otherwise only <see cref="GroupIds"/>.</summary>
		public bool AllGroups { get; set; }

		public List<int> GroupIds { get; set; } = new List<int>();
	}

	public class GetCoverageLookAheadResult : StandardApiResponseV4Base
	{
		public CoverageLookAheadResultData Data { get; set; }
	}

	public class CoverageLookAheadResultData
	{
		public string FromDate { get; set; }

		public string ToDate { get; set; }

		public List<CoverageNeedResultData> Needs { get; set; } = new List<CoverageNeedResultData>();

		public List<CoverageAlertResultData> OpenAlerts { get; set; } = new List<CoverageAlertResultData>();
	}

	/// <summary>One need short on one shift day.</summary>
	public class CoverageNeedResultData
	{
		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public int ShiftDayId { get; set; }

		/// <summary>Department-local date, "yyyy-MM-dd".</summary>
		public string Day { get; set; }

		public DateTime StartsOn { get; set; }

		public DateTime EndsOn { get; set; }

		/// <summary>0 group role, 1 position, 2 minimum complement.</summary>
		public int Kind { get; set; }

		public int? GroupId { get; set; }

		public string GroupName { get; set; }

		public int? RoleId { get; set; }

		public string RoleName { get; set; }

		public int? PositionId { get; set; }

		public string PositionName { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		public int Shortfall { get; set; }

		/// <summary>Members who said they can work the whole shift and are not on it (0 while availability is off).</summary>
		public int AvailableCount { get; set; }

		public string Fingerprint { get; set; }

		/// <summary>The open alert for the need, when the analyzer recorded one.</summary>
		public int? AlertId { get; set; }
	}

	public class GetCoverageAlertsResult : StandardApiResponseV4Base
	{
		public List<CoverageAlertResultData> Data { get; set; } = new List<CoverageAlertResultData>();
	}

	/// <summary>One open shortfall alert.</summary>
	public class CoverageAlertResultData
	{
		public int AlertId { get; set; }

		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public int ShiftDayId { get; set; }

		public string Day { get; set; }

		public DateTime StartsOn { get; set; }

		public DateTime EndsOn { get; set; }

		public int Kind { get; set; }

		public int? GroupId { get; set; }

		public string GroupName { get; set; }

		public int? RoleId { get; set; }

		public string RoleName { get; set; }

		public int? PositionId { get; set; }

		public string PositionName { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		public int Shortfall { get; set; }

		public DateTime FirstSeenOn { get; set; }

		public DateTime LastSeenOn { get; set; }

		public DateTime? NotifiedOn { get; set; }
	}
}
