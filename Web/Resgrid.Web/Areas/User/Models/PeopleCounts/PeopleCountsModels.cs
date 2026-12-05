using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model;
using Resgrid.Model.PeopleCounts;

namespace Resgrid.Web.Areas.User.Models.PeopleCounts
{
	/// <summary>People Counts: every active area with its newest count, capacity level and today's entries and exits.</summary>
	public sealed class PeopleCountsIndexView
	{
		public Department Department { get; set; }
		public PeopleCountLiveView Live { get; set; } = new PeopleCountLiveView();
		/// <summary>Areas the member may enter a head count for (RecordPeopleCounts).</summary>
		public HashSet<int> RecordableAreaIds { get; set; } = new HashSet<int>();
		/// <summary>Department admins see the Areas link.</summary>
		public bool IsAdmin { get; set; }
		public DateTime LocalNow { get; set; }
		public string Message { get; set; }
		public string Error { get; set; }
	}

	/// <summary>Department admins: the department's areas and the form for one.</summary>
	public sealed class PeopleCountAreasView
	{
		public Department Department { get; set; }
		public List<PeopleCountArea> Areas { get; set; } = new List<PeopleCountArea>();
		/// <summary>Station and venue groups by id, for names and the form's choice.</summary>
		public Dictionary<int, string> Groups { get; set; } = new Dictionary<int, string>();
		/// <summary>The area being edited (id 0 = a new one).</summary>
		public PeopleCountAreaInput Edit { get; set; } = new PeopleCountAreaInput { WarningPercent = PeopleCountFormat.DefaultWarningPercent };
		public string Message { get; set; }
		public string Error { get; set; }
	}

	public sealed class PeopleCountReportView
	{
		public Department Department { get; set; }
		public PeopleCountReport Report { get; set; }
		public List<SelectListItem> Stations { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Areas { get; set; } = new List<SelectListItem>();
		public string Error { get; set; }
	}
}
