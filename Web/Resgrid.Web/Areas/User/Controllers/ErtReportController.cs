using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Checklists;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>Industrial ERT G11 MR2 (Readiness Pro): the ERT management report on demand (HTML and PDF); scheduled as report type 17.</summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public sealed class ErtReportController : SecureBaseController
	{
		private readonly IErtManagementReportService _reports;
		private readonly IDepartmentsService _departments;
		private readonly IPdfProvider _pdf;
		private readonly IWorkOrderAuthorizationService _authorization;

		public ErtReportController(IErtManagementReportService reports, IDepartmentsService departments, IPdfProvider pdf, IWorkOrderAuthorizationService authorization)
		{
			_reports = reports; _departments = departments; _pdf = pdf; _authorization = authorization;
		}

		/// <summary>The checklist compliance source covers at most 93 days; a longer window would show its figures as unavailable.</summary>
		public const int MaxDays = 93;

		private async Task<string> HtmlAsync(int days)
		{
			var actor = new ChecklistActor { DepartmentId = DepartmentId, UserId = UserId };
			await _authorization.RequireMemberAsync(actor);
			var until = DateTime.UtcNow;
			var report = await _reports.BuildAsync(actor, until.AddDays(-Math.Clamp(days, 1, MaxDays)), until);
			return _reports.Html(report, await _departments.GetDepartmentByIdAsync(DepartmentId, false), CultureInfo.CurrentUICulture);
		}

		[HttpGet]
		public async Task<IActionResult> Index(int days = 30)
		{
			try { return Content(await HtmlAsync(days), "text/html; charset=utf-8"); }
			catch (WorkOrderException ex) { return StatusCode(ex.StatusCode); }
		}

		[HttpGet]
		public async Task<IActionResult> Pdf(int days = 30)
		{
			try { return File(_pdf.ConvertHtmlToPdf(await HtmlAsync(days)), "application/pdf", "ert-management-" + DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".pdf"); }
			catch (WorkOrderException ex) { return StatusCode(ex.StatusCode); }
		}
	}
}
