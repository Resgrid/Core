using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Web.Areas.User.Models.LaborAnalytics;
using Resgrid.Web.Areas.User.Models.TimePay;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Workforce Pro SM9 labor analytics (shifts-scheduling-modernization-plan.md SM9 "Labor analytics (WP)", §7.3): the dashboard, overtime spend
	/// by member, rank, position, station, cause, pay code, month or funding source, the overtime forecast against a budget, leave liability, the
	/// leave and vacancy forecasts, overtime equalization by rank, the funding summary, budgets, funding sources and tagging, saved reports and
	/// the CSV export of every view. The pages 404 while Workforce.Pro, Workforce.Timecards or Workforce.LaborAnalytics is off; a lapsed add-on
	/// leaves them read-only. ILaborAnalyticsService enforces every rule (gate, seat, permissions, group scope, money); this controller shapes pages
	/// and maps refusals. Amounts are money: withheld on a page load and shown after the ADP step-up (the *Revealed actions); a reader who may not
	/// see pay gets hours only, the amount columns left out (never shown as zero).
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None), RequestSizeLimit(1024 * 1024)]
	[DepartmentLocalTime]
	public sealed class LaborAnalyticsController : SecureBaseController
	{
		public const string ErrorKey = "LaborAnalyticsError";
		public const string MessageKey = "LaborAnalyticsMessage";
		public const string ShellKey = "LaborAnalyticsShell";
		public const string SectionKey = "LaborAnalyticsSection";

		private static readonly Dictionary<string, string> ActionByView = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			[LaborAnalyticsViews.OvertimeSpend] = nameof(OvertimeSpend),
			[LaborAnalyticsViews.OvertimeForecast] = nameof(OvertimeForecast),
			[LaborAnalyticsViews.LeaveLiability] = nameof(LeaveLiability),
			[LaborAnalyticsViews.LeaveForecast] = nameof(LeaveForecast),
			[LaborAnalyticsViews.VacancyForecast] = nameof(VacancyForecast),
			[LaborAnalyticsViews.Equalization] = nameof(Equalization),
			[LaborAnalyticsViews.Funding] = nameof(Funding)
		};

		private readonly ILaborAnalyticsService _analytics;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IProtectedGrantContext _grant;
		private readonly IDepartmentGroupsService _groups;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.LaborAnalytics.LaborAnalytics> _strings;
		private readonly IDepartmentDataProtectionService _protection;

		private LaborAnalyticsAccess _access;

		public LaborAnalyticsController(ILaborAnalyticsService analytics, IWorkforceProAccessService workforcePro, IProtectedGrantContext grant,
			IDepartmentGroupsService groups, IStringLocalizer<Resgrid.Localization.Areas.User.LaborAnalytics.LaborAnalytics> strings,
			IDepartmentDataProtectionService protection)
		{
			_analytics = analytics; _workforcePro = workforcePro; _grant = grant; _groups = groups; _strings = strings; _protection = protection;
		}

		// ---------------------------------------------------------------- request plumbing

		internal WorkforcePayActor Actor => new WorkforcePayActor
		{
			DepartmentId = DepartmentId, UserId = UserId, GrantToken = _grant?.GrantToken, IpAddress = RequestIp(),
			UserAgent = Request?.Headers["User-Agent"].ToString() is { Length: > 0 } agent ? (agent.Length > 500 ? agent.Substring(0, 500) : agent) : null
		};

		private string RequestIp()
		{
			if (Request == null) return null;
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; }
		}

		private LaborAnalyticsAccess Access => _access ?? new LaborAnalyticsAccess();

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";

			// Workforce Pro (§11.3): invisible while the Workforce.Pro flag is off; the service adds Workforce.Timecards and Workforce.LaborAnalytics.
			var workforcePro = await WorkforceProRequestGate.GetAccessAsync(HttpContext, _workforcePro, DepartmentId);
			if (workforcePro == null || !workforcePro.Offered)
			{
				context.Result = NotFound();
				return;
			}
			_access = await _analytics.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.Offered || !_access.IsMember)
			{
				context.Result = NotFound();
				return;
			}
			if (!_access.CanRead)
			{
				context.Result = StatusCode(403);
				return;
			}

			ViewData[ShellKey] = new LaborShellView { Access = _access, Message = TempData?[MessageKey] as string, Error = TempData?[ErrorKey] as string };

			var executed = await next();
			if (executed?.Exception is not LaborAnalyticsException ex || executed.ExceptionHandled)
				return;

			executed.ExceptionHandled = true;
			var action = context.RouteData?.Values["action"]?.ToString();
			if (IsGet && (ex.StatusCode == 404 || string.Equals(action, "Index", StringComparison.OrdinalIgnoreCase)))
			{
				executed.Result = ex.StatusCode == 404 ? NotFound() : StatusCode(ex.StatusCode);
				return;
			}
			Flash(error: Message(ex));
			executed.Result = IsGet ? RedirectToAction("Index") : BackOrIndex();
		}

		private bool IsGet => string.Equals(Request?.Method, "GET", StringComparison.OrdinalIgnoreCase);

		/// <summary>A refusal's localized message ("Error{code}", with the field codes when the service named them), or the generic one.</summary>
		internal string Message(LaborAnalyticsException ex)
		{
			var text = Message(ex?.Code);
			if (ex?.Errors != null && ex.Errors.Count > 0)
				text += " (" + string.Join(", ", ex.Errors.Take(10)) + ")";
			return text;
		}

		internal string Message(string code)
		{
			if (!string.IsNullOrWhiteSpace(code))
			{
				var text = _strings["Error" + code];
				if (text != null && !text.ResourceNotFound)
					return text.Value;
			}
			return _strings["ErrorGeneric"].Value;
		}

		private string L(string key) => _strings[key].Value;

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null) return;
			if (!string.IsNullOrWhiteSpace(message)) TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error)) TempData[ErrorKey] = error;
		}

		/// <summary>Back to the labor analytics page the form was posted from (same host), else the dashboard.</summary>
		private IActionResult BackOrIndex()
		{
			var back = Request?.Headers.Referer.ToString();
			if (!string.IsNullOrEmpty(back) && Uri.TryCreate(back, UriKind.Absolute, out var uri) && string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase)
				&& uri.AbsolutePath.StartsWith("/User/LaborAnalytics", StringComparison.OrdinalIgnoreCase)
				&& !uri.AbsolutePath.EndsWith("Revealed", StringComparison.OrdinalIgnoreCase))
				return Redirect(uri.PathAndQuery);
			return RedirectToAction("Index");
		}

		private void Section(string section, string title)
		{
			ViewData[SectionKey] = section;
			ViewData["Title"] = title;
		}

		private (string Grant, DateTime? ExpiresOn) PostedGrant()
		{
			var grant = Request.HasFormContentType ? Request.Form[HttpProtectedGrantContext.FormFieldName].ToString() : null;
			grant = string.IsNullOrWhiteSpace(grant) ? null : grant.Trim();
			return (grant, grant == null ? null : HttpProtectedGrantContext.ReadExpiry(Request));
		}

		private static DateTime? ParseDate(string value) => TimePayForm.Date(value)?.Date is { Year: >= 1900 and <= 2200 } date ? date : null;

		// ---------------------------------------------------------------- dashboard

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			Section("Dashboard", L("LaborAnalytics"));
			var view = new LaborDashboardView { Access = Access };
			try { view.Recent = await _analytics.GetOvertimeSpendAsync(Actor, new LaborReportFilter { RelativeDays = 30, GroupBy = LaborDimensions.Month }); }
			catch (LaborAnalyticsException) { } // the summary is optional: the links stay
			view.SavedReports = (await _analytics.GetSavedReportsAsync(Actor)).Take(10).ToList();
			return View(view);
		}

		// ---------------------------------------------------------------- the views

		[HttpGet] public Task<IActionResult> OvertimeSpend(LaborFilterForm f) => Report(LaborAnalyticsViews.OvertimeSpend, f, null, null);
		[HttpGet] public Task<IActionResult> OvertimeForecast(LaborFilterForm f) => Report(LaborAnalyticsViews.OvertimeForecast, f, null, null);
		[HttpGet] public Task<IActionResult> LeaveLiability(LaborFilterForm f) => Report(LaborAnalyticsViews.LeaveLiability, f, null, null);
		[HttpGet] public Task<IActionResult> LeaveForecast(LaborFilterForm f) => Report(LaborAnalyticsViews.LeaveForecast, f, null, null);
		[HttpGet] public Task<IActionResult> VacancyForecast(LaborFilterForm f) => Report(LaborAnalyticsViews.VacancyForecast, f, null, null);
		[HttpGet] public Task<IActionResult> Equalization(LaborFilterForm f) => Report(LaborAnalyticsViews.Equalization, f, null, null);
		[HttpGet] public Task<IActionResult> Funding(LaborFilterForm f) => Report(LaborAnalyticsViews.Funding, f, null, null);

		/// <summary>ADP reveal for a money view: the amounts resolve under the reader's grant and render in plain text (the conceal hook replaces the
		/// page with the withheld GET when the grant ends).</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Revealed(string view, LaborFilterForm f)
		{
			if (!LaborAnalyticsViews.CarriesMoney(view)) return RedirectToAction("Index");
			var (grant, expires) = PostedGrant();
			return await Report(view, f, grant, expires);
		}

		private async Task<IActionResult> Report(string view, LaborFilterForm form, string grant, DateTime? expires)
		{
			form ??= new LaborFilterForm();
			var filter = form.ToFilter();
			LaborReportBase report;
			string page;
			switch (view)
			{
				case LaborAnalyticsViews.OvertimeSpend: report = await _analytics.GetOvertimeSpendAsync(Actor, filter); page = "OvertimeSpend"; break;
				case LaborAnalyticsViews.OvertimeForecast: report = await _analytics.GetOvertimeForecastAsync(Actor, filter); page = "OvertimeForecast"; break;
				case LaborAnalyticsViews.LeaveLiability: report = await _analytics.GetLeaveLiabilityAsync(Actor, filter); page = "LeaveLiability"; break;
				case LaborAnalyticsViews.LeaveForecast: report = await _analytics.GetLeaveForecastAsync(Actor, filter); page = "WeeklyForecast"; break;
				case LaborAnalyticsViews.VacancyForecast: report = await _analytics.GetVacancyForecastAsync(Actor, filter); page = "WeeklyForecast"; break;
				case LaborAnalyticsViews.Equalization: report = await _analytics.GetEqualizationAsync(Actor, filter); page = "Equalization"; break;
				case LaborAnalyticsViews.Funding: report = await _analytics.GetFundingSummaryAsync(Actor, filter); page = "Funding"; break;
				default: return NotFound();
			}
			Section(ActionByView[view], L("View_" + view));
			// Any protected figure on the page (pay amounts, or the forecast's revealed budget) keeps the grant's expiry and conceal hook.
			var revealed = grant != null && LaborReportPage.ShowsProtectedFigures(report, Access);
			return View(page, new LaborReportPage
			{
				View = view, Action = ActionByView[view], Report = report, Form = LaborFilterForm.Of(filter), Access = Access,
				ProtectedGrant = revealed ? grant : null, ProtectedGrantExpiresOnUtc = revealed ? expires : null
			});
		}

		// ---------------------------------------------------------------- export

		/// <summary>The view as CSV (audited with the view and row count). On a withheld page the amounts are left out; the revealed page posts its
		/// grant to <see cref="ExportRevealed"/>.</summary>
		[HttpGet]
		public async Task<IActionResult> Export(string view, LaborFilterForm f)
		{
			if (!LaborAnalyticsViews.IsKnown(view)) return NotFound();
			return Csv(await _analytics.ExportAsync(Actor, view, (f ?? new LaborFilterForm()).ToFilter(), CultureInfo.CurrentUICulture));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> ExportRevealed(string view, LaborFilterForm f)
		{
			if (!LaborAnalyticsViews.IsKnown(view)) return NotFound();
			return Csv(await _analytics.ExportAsync(Actor, view, (f ?? new LaborFilterForm()).ToFilter(), CultureInfo.CurrentUICulture));
		}

		private IActionResult Csv(LaborExportFile file) => File(file.Content, file.ContentType, file.FileName);

		// ---------------------------------------------------------------- budgets

		[HttpGet]
		public async Task<IActionResult> Budgets(bool archived = false) => await BudgetsView(archived, null, null);

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> BudgetsRevealed(bool archived = false)
		{
			var (grant, expires) = PostedGrant();
			return await BudgetsView(archived, grant, expires);
		}

		private async Task<IActionResult> BudgetsView(bool archived, string grant, DateTime? expires)
		{
			Section("Budgets", L("Budgets"));
			var budgets = await _analytics.GetBudgetsAsync(Actor, archived);
			// A partial reveal (one envelope unreadable) still shows the others' figures, so they keep the grant's expiry and conceal hook.
			var revealed = grant != null && Access.CanSeeMoney && budgets.Any(LaborBudgetsView.ShowsFigures);
			return View("Budgets", new LaborBudgetsView
			{
				Access = Access, Budgets = budgets, IncludeArchived = archived, ProtectedGrant = revealed ? grant : null, ProtectedGrantExpiresOnUtc = revealed ? expires : null
			});
		}

		[HttpGet]
		public async Task<IActionResult> Budget(string id = null) => await BudgetView(id, null, null);

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> BudgetRevealed(string id)
		{
			var (grant, expires) = PostedGrant();
			return await BudgetView(id, grant, expires);
		}

		private async Task<IActionResult> BudgetView(string id, string grant, DateTime? expires)
		{
			// A new budget defaults to the department's own calendar year (on 1 January UTC it can still be 31 December there).
			var year = (DepartmentTime.From(ViewData)?.Now ?? DateTime.UtcNow).Year;
			var budget = string.IsNullOrWhiteSpace(id) ? new LaborBudgetView { StartDate = new DateTime(year, 1, 1), EndDate = new DateTime(year, 12, 31) }
				: await _analytics.GetBudgetAsync(Actor, id);
			Section("Budgets", string.IsNullOrWhiteSpace(id) ? L("NewBudget") : budget.Name);
			// A budget covers the department or one group (station); the picker is the department's groups (managers are department-wide).
			var groups = ((await _groups.GetAllGroupsForDepartmentAsync(DepartmentId)) ?? new List<Resgrid.Model.DepartmentGroup>()).Where(g => g != null && g.DepartmentId == DepartmentId)
				.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).Select(g => new LaborOption(g.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), g.Name)).ToList();
			var revealed = grant != null && !budget.Withheld && !budget.FiguresHidden && !string.IsNullOrWhiteSpace(id);
			return View("Budget", new LaborBudgetEditView
			{
				Access = Access, Budget = budget, Groups = groups, ProtectedGrant = revealed ? grant : null, ProtectedGrantExpiresOnUtc = revealed ? expires : null,
				// Figures typed here are sealed on save, which needs a write grant where the department encrypts new writes (a new budget, or a new
				// amount on a page that never revealed): the form then acquires one in place and posts it with what was typed.
				FiguresNeedGrant = Access.CanManage && Access.CanSeeMoney && await SealsNewWritesAsync()
			});
		}

		/// <summary>Whether the department envelope-encrypts new writes (a failed lookup reads as no: the save then refuses with ProtectedDataRequired).</summary>
		private async Task<bool> SealsNewWritesAsync()
		{
			try { return await _protection.ShouldEncryptNewWritesAsync(DepartmentId); }
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Labor analytics: the protection state could not be read for the budget form.");
				return false;
			}
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveBudget(LaborBudgetForm form)
		{
			form ??= new LaborBudgetForm();
			// Typed figures: a decimal comma is read as the point, and text that is not a number is refused (never read as blank, which keeps the
			// sealed figures on an edit).
			var amount = LaborForm.Decimal(form.OvertimeAmount);
			var hours = LaborForm.Decimal(form.OvertimeHours);
			if (amount == null && !string.IsNullOrWhiteSpace(form.OvertimeAmount) || hours == null && !string.IsNullOrWhiteSpace(form.OvertimeHours))
				throw new LaborAnalyticsException(400, "InvalidAmount");
			var saved = await _analytics.SaveBudgetAsync(Actor, new LaborBudgetInput
			{
				Id = string.IsNullOrWhiteSpace(form.Id) ? null : form.Id, Name = form.Name, StartDate = ParseDate(form.StartDate) ?? default, EndDate = ParseDate(form.EndDate) ?? default,
				GroupId = form.GroupId is > 0 ? form.GroupId : null, OvertimeAmount = amount, OvertimeHours = amount.HasValue ? hours : null,
				Note = amount.HasValue ? form.Note : null, IsArchived = form.IsArchived, Revision = form.Revision
			});
			Flash(L("BudgetSaved"));
			return RedirectToAction("Budgets");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteBudget(string id)
		{
			await _analytics.DeleteBudgetAsync(Actor, id);
			Flash(L("BudgetDeleted"));
			return RedirectToAction("Budgets");
		}

		// ---------------------------------------------------------------- funding sources

		[HttpGet]
		public async Task<IActionResult> FundingSources(bool archived = false)
		{
			Section("FundingSources", L("FundingSources"));
			return View(new LaborFundingSourcesView { Access = Access, Sources = await _analytics.GetFundingSourcesAsync(Actor, archived), IncludeArchived = archived });
		}

		[HttpGet]
		public async Task<IActionResult> FundingSource(string id = null)
		{
			WorkforceFundingSource source = null;
			if (!string.IsNullOrWhiteSpace(id))
			{
				source = (await _analytics.GetFundingSourcesAsync(Actor, true)).FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
				if (source == null) return NotFound();
			}
			Section("FundingSources", source == null ? L("NewFundingSource") : source.Name);
			return View(new LaborFundingSourceEditView { Access = Access, Source = source });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveFundingSource(LaborFundingSourceForm form)
		{
			form ??= new LaborFundingSourceForm();
			await _analytics.SaveFundingSourceAsync(Actor, new WorkforceFundingSource
			{
				Id = string.IsNullOrWhiteSpace(form.Id) ? null : form.Id, Name = form.Name, Kind = form.Kind, Reference = form.Reference, DeploymentId = form.DeploymentId,
				StartDate = ParseDate(form.StartDate), EndDate = ParseDate(form.EndDate), IsArchived = form.IsArchived, Revision = form.Revision
			});
			Flash(L("FundingSourceSaved"));
			return RedirectToAction("FundingSources");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteFundingSource(string id)
		{
			await _analytics.DeleteFundingSourceAsync(Actor, id);
			Flash(L("FundingSourceDeleted"));
			return RedirectToAction("FundingSources");
		}

		// ---------------------------------------------------------------- tagging

		[HttpGet]
		public async Task<IActionResult> Tagging(string from = null, string to = null, string source = null, bool untagged = false)
		{
			Section("FundingSources", L("Tagging"));
			var today = DepartmentTime.From(ViewData)?.Now.Date ?? DateTime.UtcNow.Date;
			var toDate = ParseDate(to) ?? today;
			var fromDate = ParseDate(from) ?? toDate.AddDays(-29);
			return View(new LaborTaggingView { Access = Access, Page = await _analytics.GetTaggingPageAsync(Actor, fromDate, toDate, source, untagged) });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Tag(string fundingSourceId, List<string> entryIds, string from = null, string to = null, string source = null, bool untagged = false)
		{
			var result = await _analytics.TagEntriesAsync(Actor, new LaborTagInput { FundingSourceId = fundingSourceId, EntryIds = entryIds ?? new List<string>() });
			Flash(string.Format(CultureInfo.CurrentCulture, L("TagResult"), result.Tagged, result.Moved, result.Untagged, result.Unchanged));
			return RedirectToAction("Tagging", new { from, to, source, untagged });
		}

		// ---------------------------------------------------------------- saved reports

		[HttpGet]
		public async Task<IActionResult> Saved()
		{
			Section("Saved", L("SavedReports"));
			return View(new LaborSavedReportsView { Access = Access, Reports = await _analytics.GetSavedReportsAsync(Actor) });
		}

		/// <summary>Opens a saved report: its view with its filters (every run computes the figures afresh).</summary>
		[HttpGet]
		public async Task<IActionResult> Open(string id)
		{
			var report = await _analytics.GetSavedReportAsync(Actor, id);
			if (!ActionByView.TryGetValue(report.ViewKey ?? string.Empty, out var action)) return NotFound();
			return RedirectToAction(action, LaborFilterForm.Of(report.Filter).Values().ToDictionary(p => p.Key, p => (object)p.Value));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveReport(string id, string name, string view, bool shared, int revision, LaborFilterForm f)
		{
			var saved = await _analytics.SaveReportAsync(Actor, new LaborSavedReportInput
			{
				Id = string.IsNullOrWhiteSpace(id) ? null : id, Name = name, ViewKey = view, Filter = (f ?? new LaborFilterForm()).ToFilter(), IsShared = shared, Revision = revision
			});
			Flash(L("SavedReportSaved"));
			return RedirectToAction("Saved");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteSavedReport(string id)
		{
			await _analytics.DeleteSavedReportAsync(Actor, id);
			Flash(L("SavedReportDeleted"));
			return RedirectToAction("Saved");
		}
	}
}
