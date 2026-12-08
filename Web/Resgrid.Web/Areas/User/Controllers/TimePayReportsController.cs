using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.TimePay;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Workforce Pro SM7 labor reports (shifts plan SM7 "Reports: EU/UK averaging; overtime and labor reports"), under Time and pay: labor hours
	/// by member and pay period, and the average weekly working time over a reference period (EU WTD / UK WTR) with the members' SM4 opt-outs.
	/// Each report has a parameters page, a post that redirects to the report, the report and a CSV download. The pages 404 while Workforce.Pro
	/// or Workforce.Timecards is off and answer 403 without Manage pay setup or Approve timecards; IWorkforcePayService enforces the gate and the
	/// approver's scope on every read. Hours only, never money. "Resgrid calculates; your department confirms": the averaging page states its
	/// method and carries the not-legal-advice notice.
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class TimePayReportsController : SecureBaseController
	{
		public const string Section = "LaborReports";

		private readonly IWorkforcePayService _pay;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IDepartmentGroupsService _groups;
		private readonly ILaborRulesService _laborRules;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.TimePay.TimePayReports> _strings;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.TimePay.TimePay> _payStrings;

		private WorkforcePayModuleAccess _access;

		public TimePayReportsController(IWorkforcePayService pay, IWorkforceProAccessService workforcePro, IDepartmentGroupsService groups, ILaborRulesService laborRules,
			IStringLocalizer<Resgrid.Localization.Areas.User.TimePay.TimePayReports> strings, IStringLocalizer<Resgrid.Localization.Areas.User.TimePay.TimePay> payStrings)
		{
			_pay = pay; _workforcePro = workforcePro; _groups = groups; _laborRules = laborRules; _strings = strings; _payStrings = payStrings;
		}

		internal WorkforcePayActor Actor => new WorkforcePayActor { DepartmentId = DepartmentId, UserId = UserId };

		private DateTime Today => DepartmentTime.From(ViewData)?.Now.Date ?? DateTime.UtcNow.Date;

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";

			var workforcePro = await WorkforceProRequestGate.GetAccessAsync(HttpContext, _workforcePro, DepartmentId);
			if (workforcePro == null || !workforcePro.Offered)
			{
				context.Result = NotFound();
				return;
			}
			_access = await _pay.GetAccessAsync(Actor);
			if (_access == null || !_access.Offered || !_access.TimecardsEnabled)
			{
				context.Result = NotFound();
				return;
			}
			if (!_access.CanManagePay && !_access.CanApproveTimecards)
			{
				context.Result = StatusCode(403);
				return;
			}

			ViewData[TimePayController.ShellKey] = new TimePayShellView
			{
				Access = _access,
				GraceEndsUtc = _access.IsDepartmentAdmin && _access.InDunningGrace ? workforcePro.GraceEndsUtc : null,
				Message = TempData?[TimePayController.MessageKey] as string,
				Error = TempData?[TimePayController.ErrorKey] as string
			};
			ViewData["TimePaySection"] = Section;

			var executed = await next();
			if (executed?.Exception is not WorkforcePayException ex || executed.ExceptionHandled)
				return;

			// A refused read: 404 and 402/403 answer with their status; anything else (a range or limit out of bounds) goes back to the report's
			// parameters page with the reason.
			executed.ExceptionHandled = true;
			if (ex.StatusCode == 404) { executed.Result = NotFound(); return; }
			if (ex.StatusCode is 402 or 403) { executed.Result = StatusCode(ex.StatusCode); return; }
			if (TempData != null) TempData[TimePayController.ErrorKey] = Message(ex.Code);
			var action = context.RouteData?.Values["action"]?.ToString() ?? string.Empty;
			executed.Result = RedirectToAction(action.StartsWith("WorkingTime", StringComparison.OrdinalIgnoreCase) ? nameof(WorkingTimeParams) : nameof(LaborHoursParams));
		}

		/// <summary>A refusal's localized message (the time and pay "Error{code}" text), or the generic one.</summary>
		internal string Message(string code)
		{
			if (!string.IsNullOrWhiteSpace(code))
			{
				var text = _payStrings["Error" + code];
				if (text != null && !text.ResourceNotFound)
					return text.Value;
			}
			return _payStrings["ErrorGeneric"].Value;
		}

		private string L(string key) => _strings[key].Value;

		private void Flash(string error)
		{
			if (TempData != null && !string.IsNullOrWhiteSpace(error)) TempData[TimePayController.ErrorKey] = error;
		}

		/// <summary>A date, or null when blank, unreadable or outside 1900-2200 (range arithmetic cannot overflow).</summary>
		private static DateTime? ParseDate(string value) => TimePayForm.Date(value)?.Date is { Year: >= 1900 and <= 2200 } date ? date : null;

		private static string Iso(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

		private async Task<List<SelectListItem>> GroupItemsAsync(int? selected)
		{
			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId)) ?? new List<DepartmentGroup>();
			return groups.Where(g => g != null && g.DepartmentId == DepartmentId).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(g => new SelectListItem(g.Name, g.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), selected == g.DepartmentGroupId)).ToList();
		}

		private static int? Group(int? groupId) => groupId > 0 ? groupId : null;

		// ---------------------------------------------------------------- index

		[HttpGet]
		public IActionResult Index()
		{
			ViewData["Title"] = L("LaborReports");
			return View();
		}

		// ---------------------------------------------------------------- labor hours

		[HttpGet]
		public async Task<IActionResult> LaborHoursParams()
		{
			ViewData["Title"] = L("LaborHours");
			var to = Today;
			return View(new LaborHoursParamsView { From = Iso(new DateTime(to.Year, to.Month, 1)), To = Iso(to), Groups = await GroupItemsAsync(null) });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public IActionResult LaborHoursParams(LaborHoursParamsView model)
		{
			var from = ParseDate(model?.From);
			var to = ParseDate(model?.To);
			if (!from.HasValue || !to.HasValue || to < from || (to.Value - from.Value).TotalDays > WorkforceLaborHoursReport.MaxRangeDays)
			{
				Flash(Message("InvalidRange"));
				return RedirectToAction(nameof(LaborHoursParams));
			}
			return RedirectToAction(nameof(LaborHours), new { from = Iso(from.Value), to = Iso(to.Value), groupId = Group(model.GroupId) });
		}

		[HttpGet]
		public async Task<IActionResult> LaborHours(string from = null, string to = null, int? groupId = null)
		{
			ViewData["Title"] = L("LaborHours");
			var (fromDate, toDate) = Range(from, to);
			var report = await _pay.GetLaborHoursReportAsync(Actor, fromDate, toDate, Group(groupId));
			return View(new LaborHoursReportView { Report = report });
		}

		[HttpGet]
		public async Task<IActionResult> LaborHoursCsv(string from = null, string to = null, int? groupId = null)
		{
			var (fromDate, toDate) = Range(from, to);
			var report = await _pay.GetLaborHoursReportAsync(Actor, fromDate, toDate, Group(groupId));
			var csv = WorkforceLaborReportDocuments.LaborHoursCsv(report, CultureInfo.CurrentUICulture);
			return File(new UTF8Encoding(true).GetBytes(csv), "text/csv", $"labor-hours-{report.From:yyyyMMdd}-{report.To:yyyyMMdd}.csv");
		}

		private (DateTime From, DateTime To) Range(string from, string to)
		{
			var toDate = ParseDate(to) ?? Today;
			var fromDate = ParseDate(from) ?? new DateTime(toDate.Year, toDate.Month, 1);
			return (fromDate, toDate);
		}

		// ---------------------------------------------------------------- working time average

		[HttpGet]
		public async Task<IActionResult> WorkingTimeParams()
		{
			ViewData["Title"] = L("WorkingTime");
			return View(new WorkingTimeParamsView { EndDate = Iso(Today), Groups = await GroupItemsAsync(null) });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public IActionResult WorkingTimeParams(WorkingTimeParamsView model)
		{
			var end = ParseDate(model?.EndDate);
			var limit = TimePayForm.Decimal(model?.WeeklyLimit);
			var badLimit = !string.IsNullOrWhiteSpace(model?.WeeklyLimit) && (!limit.HasValue || limit <= 0m || limit > WorkingTimeAverageCalculator.MaxWeeklyLimit);
			var badWeeks = model?.Weeks.HasValue == true && (model.Weeks < WorkingTimeAverageCalculator.MinWeeks || model.Weeks > WorkingTimeAverageCalculator.MaxWeeks);
			if (!end.HasValue || badLimit || badWeeks)
			{
				Flash(Message(end.HasValue ? "InvalidInput" : "InvalidRange"));
				return RedirectToAction(nameof(WorkingTimeParams));
			}
			return RedirectToAction(nameof(WorkingTime), new
			{
				endDate = Iso(end.Value), weeks = model.Weeks, weeklyLimit = limit?.ToString("0.##", CultureInfo.InvariantCulture), groupId = Group(model.GroupId)
			});
		}

		[HttpGet]
		public async Task<IActionResult> WorkingTime(string endDate = null, int? weeks = null, string weeklyLimit = null, int? groupId = null)
		{
			ViewData["Title"] = L("WorkingTime");
			var (report, limit) = await WorkingTimeReportAsync(endDate, weeks, weeklyLimit, groupId);
			return View(new WorkingTimeReportView { Report = report, AskedWeeks = weeks, AskedWeeklyLimit = limit });
		}

		[HttpGet]
		public async Task<IActionResult> WorkingTimeCsv(string endDate = null, int? weeks = null, string weeklyLimit = null, int? groupId = null)
		{
			var (report, _) = await WorkingTimeReportAsync(endDate, weeks, weeklyLimit, groupId);
			var csv = WorkforceLaborReportDocuments.WorkingTimeCsv(report, CultureInfo.CurrentUICulture);
			return File(new UTF8Encoding(true).GetBytes(csv), "text/csv", $"working-time-average-{report.EndDate:yyyyMMdd}.csv");
		}

		/// <summary>The report as the service builds it (gate, scope, rule set defaults), with the members' SM4 working-time opt-outs marked. An
		/// opt-out read that fails leaves the column out rather than showing nobody as opted out.</summary>
		private async Task<(WorkforceWorkingTimeAverageReport Report, decimal? Limit)> WorkingTimeReportAsync(string endDate, int? weeks, string weeklyLimit, int? groupId)
		{
			var limit = TimePayForm.Decimal(weeklyLimit);
			if (!string.IsNullOrWhiteSpace(weeklyLimit) && !limit.HasValue) throw new WorkforcePayException(400, "InvalidInput");
			var report = await _pay.GetWorkingTimeAverageReportAsync(Actor, ParseDate(endDate) ?? Today, weeks, limit, Group(groupId));
			try { WorkingTimeAverageCalculator.ApplyOptOuts(report, await _laborRules.GetOptOutsAsync(DepartmentId)); }
			catch (Exception ex) { Logging.LogException(ex, "Working-time opt-outs could not be read for the working time average."); }
			return (report, limit);
		}
	}
}
