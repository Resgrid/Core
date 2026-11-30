using System.Collections.Generic;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Calendar
{
	public class IndexView
	{
		public Department Department { get; set; }

		public string TimeZone { get; set; }
		/// <summary>Workforce Pro SM10b: the "my tasks" layer is offered (Workforce Pro and Workforce.Tasks on).</summary>
		public bool TasksOffered { get; set; }
		public List<CalendarItemType> Types { get; set; }
		public List<CalendarItem> UpcomingItems { get; set; }
		/// <summary>The user's CalendarSyncToken (null/empty means sync not yet activated).</summary>
		public string CalendarSyncToken { get; set; }
		/// <summary>The full HTTPS subscription URL to display to the user once sync is activated.</summary>
		public string CalendarSubscriptionUrl { get; set; }
		/// <summary>Whether the current user has permission to use calendar sync.</summary>
		public bool CanUseCalendarSync { get; set; }
	}
}
