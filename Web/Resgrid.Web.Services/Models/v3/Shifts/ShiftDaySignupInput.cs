using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Resgrid.Web.Services.Controllers.Version3.Models.Shifts
{
	public class ShiftDaySignupInput
	{
		public int ShiftDayId { get; set; }
		public int GroupId { get; set; }
		/// <summary>Labor rules (Shifts SM4, v4 sign-up): the reason to go past a RequireReason finding</summary>
		public string LaborRuleReason { get; set; }
	}
}
