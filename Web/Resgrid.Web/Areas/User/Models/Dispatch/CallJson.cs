using System;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Dispatch
{
	public class CallJson
	{
		public int CallId { get; set; }
		public string Priority { get; set; }
		public CallPriority PriorityEnum { get; set; }
		public string Name { get; set; }
		public string State { get; set; }
		public string Nature { get; set; }
		public string Address { get; set; }
		public DateTime DispatchTime { get; set; }

		/// <summary>The signed-in member is on this call. Set on the active-calls grid only.</summary>
		public bool IsCurrentUserOnCall { get; set; }
	}
}