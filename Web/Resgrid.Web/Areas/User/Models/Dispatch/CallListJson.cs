using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Resgrid.Web.Areas.User.Models.Dispatch
{
	public class CallListJson
	{
		public int CallId { get; set; }
		public string Number { get; set; }

		/// <summary>Orders <see cref="Number"/> as the numbers were issued (<see cref="Resgrid.Model.CallNumberFormat.SortKeys"/>); the grids sort on it.</summary>
		public string NumberSort { get; set; }
		public string Priority { get; set; }
		public string Color { get; set; }
		public string Name { get; set; }
		public string State { get; set; }
		public string StateColor { get; set; }
		public string Address { get; set; }
		public string Timestamp { get; set; }
		public long LoggedOn { get; set; }
		public long DispatchOn { get; set; }
		public bool CanDeleteCall { get; set; }
		public bool CanCloseCall { get; set; }
		public bool CanUpdateCall { get; set; }

		/// <summary>Root-relative URL of the call type's icon (uploaded, else built-in); null when the type has none.</summary>
		public string TypeIconUrl { get; set; }

		/// <summary>The signed-in member is on this call (ICallsService.GetActiveCallIdsDispatchedToUserAsync). Set on the active list only.</summary>
		public bool IsCurrentUserOnCall { get; set; }
	}
}
