using System;
using System.Collections.Generic;
using Resgrid.Model;
using Resgrid.Model.ShiftSharing;

namespace Resgrid.Web.Areas.User.Models.ShiftSharing
{
	/// <summary>Heading, tabs and flash messages of the Shifts → Sharing pages.</summary>
	public sealed class SharingShellView
	{
		public bool CanShare { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	/// <summary>Shifts → Sharing: the member's own calendar feed and, for permission 152 holders, department feeds, live links and displays.</summary>
	public sealed class ShiftSharingIndexView
	{
		public Department Department { get; set; }
		public RosterShareAccess Access { get; set; } = new RosterShareAccess();
		public RosterShareToken MyFeed { get; set; }
		public bool FeedsEnabled { get; set; }
		public List<RosterShareToken> DepartmentFeeds { get; set; } = new List<RosterShareToken>();
		public List<RosterShareToken> Links { get; set; } = new List<RosterShareToken>();
		public List<RosterShareToken> Displays { get; set; } = new List<RosterShareToken>();
		public Dictionary<int, int> Views { get; set; } = new Dictionary<int, int>();
		/// <summary>The groups the member may share (all for department-wide sharers).</summary>
		public List<DepartmentGroup> Groups { get; set; } = new List<DepartmentGroup>();
		public Dictionary<int, string> GroupNames { get; set; } = new Dictionary<int, string>();
		public List<Shift> Shifts { get; set; } = new List<Shift>();
		public Dictionary<int, string> ShiftNames { get; set; } = new Dictionary<int, string>();
		public Dictionary<string, string> CreatorNames { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public DateTime NowUtc { get; set; }
		public int DefaultLinkExpiryDays { get; set; } = RosterShareTokens.DefaultLinkExpiryDays;
	}

	/// <summary>The one time a new or replaced token's URL is shown (the answer to the POST, never stored, never redirected through).</summary>
	public sealed class ShiftSharingIssuedView
	{
		public RosterShareKinds Kind { get; set; }
		public string Name { get; set; }
		public string Url { get; set; }
		/// <summary>The webcal: form (calendar feeds only).</summary>
		public string WebcalUrl { get; set; }
		public DateTime? ExpiresOnUtc { get; set; }
	}

	/// <summary>The printable day roster (VS5): the shifts that start on a department-local day, optionally one group.</summary>
	public sealed class DayRosterView
	{
		public Department Department { get; set; }
		public SharedRosterView Roster { get; set; } = new SharedRosterView();
		public DateTime Date { get; set; }
		public int? GroupId { get; set; }
		public string GroupName { get; set; }
		public List<DepartmentGroup> Groups { get; set; } = new List<DepartmentGroup>();
		public bool ForPdf { get; set; }
	}

	/// <summary>A linked department's roster, read over a Department Link that shares Roster toward this department.</summary>
	public sealed class LinkedRosterView
	{
		public int LinkId { get; set; }
		public string DepartmentName { get; set; }
		public SharedRosterView Roster { get; set; } = new SharedRosterView();
	}
}
