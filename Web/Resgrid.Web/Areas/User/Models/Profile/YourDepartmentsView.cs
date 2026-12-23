using Resgrid.Model;
using System.Collections.Generic;

namespace Resgrid.Web.Areas.User.Models.Profile
{
	public class YourDepartmentsView
	{
		public string UserId { get; set; }
		public List<DepartmentMember> Members { get; set; }

		/// <summary>Departments whose single sign-on can link to this shared account only after its owner allows it.</summary>
		public HashSet<int> SsoLinkableDepartmentIds { get; } = new HashSet<int>();
	}
}