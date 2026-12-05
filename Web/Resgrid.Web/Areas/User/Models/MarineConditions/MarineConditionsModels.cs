using System;
using System.Collections.Generic;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.MarineConditions
{
	/// <summary>Marine conditions (lifeguard use case G5): every station with sources, for every member.</summary>
	public sealed class MarineConditionsIndexView
	{
		public Department Department { get; set; }
		public List<MarineConditionsLocation> Locations { get; set; } = new List<MarineConditionsLocation>();
		/// <summary>Department admins see the link to the sources screen.</summary>
		public bool CanEditSources { get; set; }
		/// <summary>Department-local now, for "today" times without a date.</summary>
		public DateTime LocalNow { get; set; }
	}

	/// <summary>Department admins: the NOAA sources of each station.</summary>
	public sealed class MarineSourcesView
	{
		public Department Department { get; set; }
		public List<MarineSourceSetup> Rows { get; set; } = new List<MarineSourceSetup>();
		public string Message { get; set; }
		public string Error { get; set; }
	}
}
