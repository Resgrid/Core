using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Resgrid.Web.Areas.User.Models.Shifts
{
	/// <summary>Shifts → Roster settings (SM1, department admins): the <see cref="Resgrid.Model.Roster.ShiftRosterPolicy"/> fields.</summary>
	public class RosterSettingsView
	{
		public bool StaticCrewsOnDuty { get; set; }

		public int QualificationMode { get; set; }

		public bool HideConflicts { get; set; }

		public List<SelectListItem> QualificationModes { get; set; } = new List<SelectListItem>();

		public string Message { get; set; }
	}
}
