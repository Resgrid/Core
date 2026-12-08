using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Web.Areas.User.Models.TimePay
{
	/// <summary>The labor hours parameters (Workforce Pro SM7 labor reports): a date range of up to 400 days and an optional group. Dates are
	/// posted as invariant yyyy-MM-dd strings.</summary>
	public sealed class LaborHoursParamsView
	{
		public string From { get; set; }
		public string To { get; set; }
		public int? GroupId { get; set; }
		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();
	}

	/// <summary>The working time average parameters: the reference period's end date, its length in weeks (1-52) and the weekly limit. A blank
	/// length or limit takes the rolling-average check of the department's default rule set, else 17 weeks and 48 hours.</summary>
	public sealed class WorkingTimeParamsView
	{
		public string EndDate { get; set; }
		public int? Weeks { get; set; }
		/// <summary>Posted as an invariant string (browsers send "48.5" from number inputs in every UI culture).</summary>
		public string WeeklyLimit { get; set; }
		public int? GroupId { get; set; }
		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();
	}

	public sealed class LaborHoursReportView
	{
		public WorkforceLaborHoursReport Report { get; set; } = new WorkforceLaborHoursReport();
	}

	public sealed class WorkingTimeReportView
	{
		public WorkforceWorkingTimeAverageReport Report { get; set; } = new WorkforceWorkingTimeAverageReport();
		/// <summary>The weeks and limit as asked (null: the rule set's or the defaults), carried on to the CSV link.</summary>
		public int? AskedWeeks { get; set; }
		public decimal? AskedWeeklyLimit { get; set; }
	}
}
