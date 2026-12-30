using System;
using System.Collections.Generic;
using Resgrid.Model.Announcements;

namespace Resgrid.Web.Areas.User.Models.Announcements
{
	/// <summary>The department's groups, roles, shifts, unit types and certification types by id, for the audience picker and labels.</summary>
	public class AnnouncementAudienceLists
	{
		public Dictionary<int, string> Groups { get; set; } = new Dictionary<int, string>();

		public Dictionary<int, string> Roles { get; set; } = new Dictionary<int, string>();

		public Dictionary<int, string> Shifts { get; set; } = new Dictionary<int, string>();

		public Dictionary<int, string> UnitTypes { get; set; } = new Dictionary<int, string>();

		public Dictionary<int, string> CertificationTypes { get; set; } = new Dictionary<int, string>();
	}

	public class AnnouncementRow
	{
		public DepartmentAnnouncement Announcement { get; set; }

		public DepartmentAnnouncementStates State { get; set; }

		/// <summary>Who it is for, in words.</summary>
		public string Audience { get; set; }

		public int ClosedCount { get; set; }

		/// <summary>Scheduled or showing: it can still be edited and withdrawn.</summary>
		public bool IsOpen => State is DepartmentAnnouncementStates.Scheduled or DepartmentAnnouncementStates.Active;
	}

	public class AnnouncementsIndexView
	{
		public List<AnnouncementRow> Rows { get; set; } = new List<AnnouncementRow>();

		public string Message { get; set; }

		public string Error { get; set; }
	}

	public class AnnouncementDetailsView
	{
		public AnnouncementRow Row { get; set; }

		public DepartmentAnnouncementReceipts Receipts { get; set; }

		public string PublishedBy { get; set; }

		public string Message { get; set; }

		public string Error { get; set; }
	}

	/// <summary>The announcement form. Times are department time as a datetime-local input writes them.</summary>
	public class AnnouncementEditorInput
	{
		public int Id { get; set; }

		public string Title { get; set; }

		public string Body { get; set; }

		public string StartsLocal { get; set; }

		public string EndsLocal { get; set; }

		public bool AudienceEveryone { get; set; } = true;

		public List<int> AudienceGroups { get; set; } = new List<int>();

		public List<int> AudienceRoles { get; set; } = new List<int>();

		public List<int> AudienceShifts { get; set; } = new List<int>();

		public List<int> AudienceUnitTypes { get; set; } = new List<int>();

		public List<int> AudienceCertificationTypes { get; set; } = new List<int>();

		public bool SendPush { get; set; }

		public bool ShowAgain { get; set; }
	}

	public class AnnouncementEditorView
	{
		public AnnouncementEditorInput Input { get; set; } = new AnnouncementEditorInput();

		public AnnouncementAudienceLists Lists { get; set; } = new AnnouncementAudienceLists();

		/// <summary>UTC time the push already went out; null when it has not.</summary>
		public DateTime? PushedOn { get; set; }

		public string Error { get; set; }
	}
}
