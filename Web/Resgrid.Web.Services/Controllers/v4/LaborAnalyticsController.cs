using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.LaborAnalytics;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Workforce Pro SM9 labor analytics for integrations and mobile clients (shifts-scheduling-modernization-plan.md SM9, §7.3): the module access,
	/// overtime spend by dimension, the overtime forecast against a budget, leave liability, the leave and vacancy forecasts, overtime equalization by
	/// rank, the funding summary and the CSV export of each view; budgets, funding sources, funding tags and saved reports. The service enforces the
	/// same gate as the web: 404 LaborAnalyticsUnavailable while Workforce.Pro, Workforce.Timecards or Workforce.LaborAnalytics is off, 403
	/// PermissionRequired without View labor analytics, Manage pay setup, Export payroll or Approve timecards (approvers locked to their group see
	/// that group only), 402 WorkforceProRequired for writes after a lapse, 403 SeatRequired. Amounts, rates and budget figures are money: revealed
	/// only with the protected-data grant header, and only for View labor analytics and Manage pay setup holders; for anyone else they are null
	/// (left out, never zero). Errors are ProblemDetails with the service's code in <c>code</c>.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Department_View)]
	public class LaborAnalyticsController : V4AuthenticatedApiControllerbase, IAsyncActionFilter
	{
		private readonly ILaborAnalyticsService _analytics;

		public LaborAnalyticsController(ILaborAnalyticsService analytics)
		{
			_analytics = analytics;
		}

		private WorkforcePayActor Actor => new WorkforcePayActor
		{
			DepartmentId = DepartmentId,
			UserId = UserId,
			GrantToken = NullIfEmpty(Request.Headers[DataProtectionController.GrantHeader].ToString()),
			IpAddress = RequestIp(),
			UserAgent = NullIfEmpty(Request.Headers["User-Agent"].ToString())
		};

		private static string NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

		private string RequestIp()
		{
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; } // audit metadata only
		}

		private OkObjectResult Reply<T>(T data, int count = 1)
		{
			var result = new LaborAnalyticsApiResult<T> { Data = data, Status = ResponseHelper.Success, PageSize = count };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private static string RequiredId(string id) => string.IsNullOrWhiteSpace(id) ? throw new LaborAnalyticsException(400, "InvalidInput") : id;

		private static T Required<T>(T input) where T : class => input ?? throw new LaborAnalyticsException(400, "InvalidInput");

		[NonAction]
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";
			if (!context.ModelState.IsValid) { context.Result = Failure(400, "InvalidInput"); return; }
			var executed = await next();
			if (executed.Exception is LaborAnalyticsException ex)
			{
				executed.ExceptionHandled = true;
				executed.Result = Failure(ex.StatusCode, ex.Code, ex.Errors);
			}
		}

		/// <summary>The service's status and code (and validation codes) as ProblemDetails.</summary>
		[NonAction]
		public static ObjectResult Failure(int status, string code, IReadOnlyList<string> errors = null)
		{
			var problem = new ProblemDetails { Status = status, Type = "labor_analytics_" + code, Title = code };
			problem.Extensions["code"] = code;
			if (errors != null && errors.Count > 0) problem.Extensions["errors"] = errors;
			return new ObjectResult(problem) { StatusCode = status };
		}

		// ---------------------------------------------------------------- access and views

		/// <summary>What the member may see and do: offered, read (and whether department-wide or one group), money, manage, read-only after a lapse.</summary>
		[HttpGet("GetAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborAnalyticsAccess>>> GetAccess() => Reply(await _analytics.GetAccessAsync(DepartmentId, UserId));

		/// <summary>Overtime, double time and comp time earned by member, rank, position, station, cause, pay-code, month or funding-source
		/// (<c>groupBy</c>); a range (from/to, department-local dates) or the last <c>relativeDays</c>.</summary>
		[HttpGet("GetOvertimeSpend")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborOvertimeSpendReport>>> GetOvertimeSpend([FromQuery] LaborReportFilter filter)
		{
			var report = await _analytics.GetOvertimeSpendAsync(Actor, filter);
			return Reply(report, report.Rows.Count);
		}

		/// <summary>The overtime of a budget's period (<c>budgetId</c>, else the budget covering today, else the range or the calendar year) and a
		/// straight-line run-rate projection against the budget.</summary>
		[HttpGet("GetOvertimeForecast")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborOvertimeForecastReport>>> GetOvertimeForecast([FromQuery] LaborReportFilter filter) =>
			Reply(await _analytics.GetOvertimeForecastAsync(Actor, filter));

		/// <summary>Accrued leave balances as of <c>to</c> (today when empty) times each member's hourly rate.</summary>
		[HttpGet("GetLeaveLiability")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborLeaveLiabilityReport>>> GetLeaveLiability([FromQuery] LaborReportFilter filter)
		{
			var report = await _analytics.GetLeaveLiabilityAsync(Actor, filter);
			return Reply(report, report.Result?.Rows.Count ?? 0);
		}

		/// <summary>Approved time off ahead (hours) by week, beside the same weeks of the past three years.</summary>
		[HttpGet("GetLeaveForecast")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborWeeklyForecastReport>>> GetLeaveForecast([FromQuery] LaborReportFilter filter)
		{
			var report = await _analytics.GetLeaveForecastAsync(Actor, filter);
			return Reply(report, report.Rows.Count);
		}

		/// <summary>Rostered seats ahead whose member is on approved leave, by week, beside the vacancies opened in the same weeks of past years.</summary>
		[HttpGet("GetVacancyForecast")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborWeeklyForecastReport>>> GetVacancyForecast([FromQuery] LaborReportFilter filter)
		{
			var report = await _analytics.GetVacancyForecastAsync(Actor, filter);
			return Reply(report, report.Rows.Count);
		}

		/// <summary>Overtime hours worked compared within each rank (hours only); SM6 charged hours are not part of this view.</summary>
		[HttpGet("GetEqualization")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborEqualizationReport>>> GetEqualization([FromQuery] LaborReportFilter filter)
		{
			var report = await _analytics.GetEqualizationAsync(Actor, filter);
			return Reply(report, report.Ranks.Count);
		}

		/// <summary>Hours (and, for money readers, pay) tagged to each funding source, and the overtime not tagged yet.</summary>
		[HttpGet("GetFundingSummary")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborFundingReport>>> GetFundingSummary([FromQuery] LaborReportFilter filter)
		{
			var report = await _analytics.GetFundingSummaryAsync(Actor, filter);
			return Reply(report, report.Rows.Count);
		}

		/// <summary>One view as CSV (<c>view</c>: overtime-spend, overtime-forecast, leave-liability, leave-forecast, vacancy-forecast, equalization,
		/// funding). Amount columns only when the caller may see pay and the grant header revealed them. Audited with the view and row count.</summary>
		[HttpGet("Export")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<IActionResult> Export(string view, [FromQuery] LaborReportFilter filter)
		{
			var file = await _analytics.ExportAsync(Actor, RequiredId(view), filter, CultureInfo.CurrentUICulture);
			return File(file.Content, file.ContentType, file.FileName);
		}

		// ---------------------------------------------------------------- budgets

		[HttpGet("GetBudgets")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<List<LaborBudgetView>>>> GetBudgets(bool includeArchived = false)
		{
			var budgets = await _analytics.GetBudgetsAsync(Actor, includeArchived);
			return Reply(budgets, budgets.Count);
		}

		[HttpGet("GetBudget/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborBudgetView>>> GetBudget(string id) => Reply(await _analytics.GetBudgetAsync(Actor, RequiredId(id)));

		/// <summary>Adds (Id empty) or changes a budget. The figures are sealed (ADP) under the grant header; on a change a null OvertimeAmount keeps
		/// the sealed amount, hours and note, and the change sends the Revision it read (400 InvalidInput without it, 409 Conflict when stale).</summary>
		[HttpPost("SaveBudget")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborBudgetView>>> SaveBudget([FromBody] LaborBudgetInput input) =>
			Reply(await _analytics.SaveBudgetAsync(Actor, Required(input)));

		[HttpDelete("DeleteBudget/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<bool>>> DeleteBudget(string id)
		{
			await _analytics.DeleteBudgetAsync(Actor, RequiredId(id));
			return Reply(true);
		}

		// ---------------------------------------------------------------- funding sources and tags

		[HttpGet("GetFundingSources")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<List<WorkforceFundingSource>>>> GetFundingSources(bool includeArchived = false)
		{
			var sources = await _analytics.GetFundingSourcesAsync(Actor, includeArchived);
			return Reply(sources, sources.Count);
		}

		/// <summary>Adds (Id empty, Revision 0) or changes a funding source; a change sends the Revision it read (400 InvalidInput without it, 409
		/// Conflict when stale). A new source is always active.</summary>
		[HttpPost("SaveFundingSource")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<WorkforceFundingSource>>> SaveFundingSource([FromBody] LaborFundingSourceApiInput input)
		{
			Required(input);
			return Reply(await _analytics.SaveFundingSourceAsync(Actor, new WorkforceFundingSource
			{
				Id = NullIfEmpty(input.Id), Name = input.Name, Kind = input.Kind, Reference = input.Reference, DeploymentId = input.DeploymentId,
				StartDate = input.StartDate, EndDate = input.EndDate, IsArchived = input.IsArchived, Revision = input.Revision
			}));
		}

		/// <summary>Deletes a source no existing time entry is tagged to (409 FundingSourceInUse otherwise: archive it instead); tags left behind by
		/// deleted time entries go with it.</summary>
		[HttpDelete("DeleteFundingSource/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<bool>>> DeleteFundingSource(string id)
		{
			await _analytics.DeleteFundingSourceAsync(Actor, RequiredId(id));
			return Reply(true);
		}

		/// <summary>The overtime time entries of a range (hours only) with their current funding source.</summary>
		[HttpGet("GetTagging")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborTaggingPage>>> GetTagging(DateTime from, DateTime to, string fundingSourceId = null, bool untaggedOnly = false)
		{
			var page = await _analytics.GetTaggingPageAsync(Actor, from, to, NullIfEmpty(fundingSourceId), untaggedOnly);
			return Reply(page, page.Entries.Count);
		}

		/// <summary>Tags time entries to one source (an entry has one source; tagging to another moves it), or removes their tags (FundingSourceId
		/// empty; an entry that no longer exists can still have its tag removed by id). At most 500 entries per request.</summary>
		[HttpPost("TagEntries")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborTagResult>>> TagEntries([FromBody] LaborTagInput input) =>
			Reply(await _analytics.TagEntriesAsync(Actor, Required(input)));

		// ---------------------------------------------------------------- saved reports

		[HttpGet("GetSavedReports")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<List<LaborSavedReportView>>>> GetSavedReports()
		{
			var reports = await _analytics.GetSavedReportsAsync(Actor);
			return Reply(reports, reports.Count);
		}

		[HttpGet("GetSavedReport/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborSavedReportView>>> GetSavedReport(string id) => Reply(await _analytics.GetSavedReportAsync(Actor, RequiredId(id)));

		/// <summary>Adds (Id empty) or changes a saved report: a view and its filters. A shared one needs the seat and View labor analytics or
		/// Manage pay setup; a private one is the member's own. A change sends the Revision it read (400 InvalidInput without it).</summary>
		[HttpPost("SaveReport")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<LaborSavedReportView>>> SaveReport([FromBody] LaborSavedReportInput input) =>
			Reply(await _analytics.SaveReportAsync(Actor, Required(input)));

		[HttpDelete("DeleteSavedReport/{id}")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<LaborAnalyticsApiResult<bool>>> DeleteSavedReport(string id)
		{
			await _analytics.DeleteSavedReportAsync(Actor, RequiredId(id));
			return Reply(true);
		}
	}
}
