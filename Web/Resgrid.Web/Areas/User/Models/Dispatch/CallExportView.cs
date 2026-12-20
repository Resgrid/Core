using System.Collections.Generic;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Web.Areas.User.Models.Calls;

namespace Resgrid.Web.Areas.User.Models.Dispatch
{
	public class CallExportView : BaseUserModel
	{
		public string Message { get; set; }
		public Department Department { get; set; }
		public IdentityUser User { get; set; }
		public Call Call { get; set; }
		public List<CallLog> CallLogs { get; set; }
		public List<UnitState> UnitStates { get; set; } 
		public List<ActionLog> ActionLogs { get; set; } 
		public List<DepartmentGroup> Groups { get; set; }
		public List<Unit> Units { get; set; }
		public DepartmentGroup Station { get; set; }
		public string StartLat { get; set; }
		public string StartLon { get; set; }
		public string EndLat { get; set; }
		public string EndLon { get; set; }
		public List<PersonName> Names { get; set; }
		public List<CallReference> ChildCalls { get; set; }
		public List<Contact> Contacts { get; set; }
		public List<CheckInRecord> CheckInRecords { get; set; }
		public List<ResolvedCheckInTimer> TimerConfigs { get; set; }
		public string DestinationName { get; set; }
		public string DestinationAddress { get; set; }
		public string DestinationTypeName { get; set; }

		/// <summary>The location POI, free destination, route and route runs of the call (M0322).</summary>
		public CallLocationDetails Locations { get; set; } = new CallLocationDetails();

		/// <summary>
		/// Rendered in-process for a station printout (DispatchController.CallExportPdf). The PDF renderer runs no scripts and fetches
		/// nothing, so the page carries its styles, logo and images inline and leaves out the scripted map and directions.
		/// </summary>
		public bool ForPrint { get; set; }

		/// <summary>The stylesheet text the printout carries inline; null renders it unstyled.</summary>
		public string PrintStyles { get; set; }

		/// <summary>The Resgrid logo as a data URI for the printout; null leaves it out.</summary>
		public string PrintLogoDataUri { get; set; }

		/// <summary>The printout's attached images as data URIs, by attachment id; an image not here is left out.</summary>
		public Dictionary<int, string> PrintImages { get; set; } = new Dictionary<int, string>();

		/// <summary>Driving directions from the station, worked out on the server for a printout; null prints none.</summary>
		public PrintedDirections PrintDirections { get; set; }
	}
}
