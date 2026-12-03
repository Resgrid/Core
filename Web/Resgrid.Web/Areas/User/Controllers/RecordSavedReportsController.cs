using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Records;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Department saved reports (RMS plan section 4.1, RMS-1B): allowlisted typed columns, bounded filters, one
	/// group-by, count/sum/avg/min/max. Managing needs ManageRecordReports; running honors the runner's group scope.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Record_View)]
	[Resgrid.Web.Helpers.DepartmentLocalTime]
	public class RecordSavedReportsController : SecureBaseController
	{
		private readonly IRecordSavedReportsService _reports;
		private readonly IRecordDefinitionsService _definitions;
		private readonly IRecordsCutoverService _cutover;
		private readonly IRecordsAuthorizationService _authorization;
		private readonly IDepartmentsService _departments;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Records.Records> _localizer;
		private readonly IUslaStatisticsService _usla;
		private readonly Resgrid.Model.Providers.IPdfProvider _pdf;
		private readonly IBeachActivityService _beach;
		private readonly IDepartmentGroupsService _departmentGroups;

		public RecordSavedReportsController(IRecordSavedReportsService reports, IRecordDefinitionsService definitions, IRecordsCutoverService cutover, IRecordsAuthorizationService authorization,
			IDepartmentsService departments, IStringLocalizer<Resgrid.Localization.Areas.User.Records.Records> localizer, IUslaStatisticsService usla, Resgrid.Model.Providers.IPdfProvider pdf,
			IBeachActivityService beach, IDepartmentGroupsService departmentGroups)
		{
			_beach = beach;
			_departmentGroups = departmentGroups;
			_usla = usla;
			_pdf = pdf;
			_reports = reports;
			_definitions = definitions;
			_cutover = cutover;
			_authorization = authorization;
			_departments = departments;
			_localizer = localizer;
		}

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			if (!(await _cutover.GetModuleStateAsync(DepartmentId)).FlagEnabled) return NotFound();
			var model = new RecordSavedReportsIndexView { Department = await _departments.GetDepartmentByIdAsync(DepartmentId, false), Reports = await _reports.GetForDepartmentAsync(DepartmentId), CanManage = await CanManageAsync(), UslaAvailable = await _usla.IsAvailableAsync(DepartmentId) };
			model.BeachActivityAvailable = model.UslaAvailable && await _beach.IsAvailableAsync(DepartmentId);
			ViewBag.CanExportRecords = await CanExportAsync();
			if (TempData["RecordsMessage"] is string message) model.Message = message;
			if (TempData["RecordsError"] is string error) model.ErrorMessage = error;
			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.RecordReport_Update)]
		public async Task<IActionResult> Edit(string id, string definitionKey)
		{
			if (!await CanManageAsync()) return Forbid();
			RecordSavedReportEditView model;
			if (string.IsNullOrWhiteSpace(id))
				model = new RecordSavedReportEditView { DefinitionKey = definitionKey };
			else
			{
				var report = await _reports.GetAsync(DepartmentId, id);
				if (report == null) return NotFound();
				model = RecordSavedReportEditView.From(report);
			}
			await PopulateAsync(model);
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.RecordReport_Update)]
		public async Task<IActionResult> Edit(RecordSavedReportEditView model, string action, CancellationToken cancellationToken)
		{
			if (!await CanManageAsync()) return Forbid();
			try
			{
				var report = model.ToReport();
				if (string.Equals(action, "validate", StringComparison.OrdinalIgnoreCase))
				{
					var validation = await _reports.ValidateAsync(DepartmentId, report);
					model.Issues = validation.Issues;
					model.Message = validation.IsValid ? _localizer["ReportValid"].Value : _localizer["ReportInvalid"].Value;
					await PopulateAsync(model);
					return View(model);
				}
				var saved = await _reports.SaveAsync(DepartmentId, UserId, report, cancellationToken);
				TempData["RecordsMessage"] = _localizer["ReportSaved"].Value;
				return RedirectToAction("Edit", new { id = saved.RmsSavedReportDefinitionId });
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			catch (RecordConcurrencyException) { model.ErrorMessage = _localizer["ConcurrencyError"].Value; }
			catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is Newtonsoft.Json.JsonException) { model.ErrorMessage = ex.Message; }
			await PopulateAsync(model);
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.RecordReport_Update)]
		public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
		{
			if (!await CanManageAsync()) return Forbid();
			try
			{
				await _reports.DeleteAsync(DepartmentId, UserId, id, null, cancellationToken);
				TempData["RecordsMessage"] = _localizer["ReportDeleted"].Value;
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			return RedirectToAction("Index");
		}

		[HttpGet]
		public async Task<IActionResult> Run(string id, CancellationToken cancellationToken)
		{
			var report = await _reports.GetAsync(DepartmentId, id);
			if (report == null) return NotFound();
			var model = new RecordSavedReportRunView { Report = report, Department = await _departments.GetDepartmentByIdAsync(DepartmentId, false) };
			try { model.Result = await _reports.RunAsync(DepartmentId, UserId, id, cancellationToken); }
			catch (UnauthorizedAccessException) { return Forbid(); }
			catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { model.ErrorMessage = ex.Message; }
			ViewBag.CanExportRecords = await CanExportAsync();
			return View(model);
		}

		/// <summary>The CSV is a file that leaves Resgrid, so it needs ExportRecords on top of running the report.</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_Export)]
		public async Task<IActionResult> RunCsv(string id, CancellationToken cancellationToken)
		{
			if (!await CanExportAsync()) return Forbid();
			try
			{
				var result = await _reports.RunAsync(DepartmentId, UserId, id, cancellationToken);
				return File(Encoding.UTF8.GetBytes(_reports.ToCsv(result)), "text/csv", (result.Name ?? "report").Replace(' ', '-') + ".csv");
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { TempData["RecordsError"] = ex.Message; return RedirectToAction("Index"); }
		}

		/// <summary>Lifeguard use case G4: the annual statistics in the USLA categories, from the lifeguard daily logs (counts only).</summary>
		[HttpGet]
		public async Task<IActionResult> Usla(int? year, CancellationToken cancellationToken)
		{
			if (!await _usla.IsAvailableAsync(DepartmentId)) return NotFound();
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			var thisYear = DateTime.UtcNow.TimeConverter(department ?? new Department()).Year;
			var model = new RecordUslaStatisticsView { Department = department, Year = Math.Clamp(year ?? thisYear, 2000, thisYear), CanExport = await CanExportAsync() };
			for (var y = thisYear; y >= Math.Max(2000, thisYear - 9); y--) model.Years.Add(y);
			// An older year asked for by link keeps its place in the picker, so the picker shows the year the figures are for.
			if (!model.Years.Contains(model.Year)) model.Years.Add(model.Year);
			try
			{
				model.Statistics = await _usla.BuildAsync(DepartmentId, UserId, model.Year, cancellationToken);
				model.Warnings = Resgrid.Services.Records.UslaStatisticsService.Warnings(model.Statistics, System.Globalization.CultureInfo.CurrentUICulture).ToList();
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			return View(model);
		}

		/// <summary>The CSV and the PDF are files that leave Resgrid, so they need ExportRecords on top of running the report.</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_Export)]
		public async Task<IActionResult> UslaCsv(int year, CancellationToken cancellationToken)
		{
			if (!await CanExportAsync()) return Forbid();
			if (!await _usla.IsAvailableAsync(DepartmentId)) return NotFound();
			try
			{
				var statistics = await _usla.BuildAsync(DepartmentId, UserId, year, cancellationToken);
				return File(Encoding.UTF8.GetBytes(_usla.ToCsv(statistics, System.Globalization.CultureInfo.CurrentUICulture)), "text/csv", "usla-statistics-" + statistics.Year + ".csv");
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			catch (ArgumentOutOfRangeException) { return BadRequest(); }
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_Export)]
		public async Task<IActionResult> UslaPdf(int year, CancellationToken cancellationToken)
		{
			if (!await CanExportAsync()) return Forbid();
			if (!await _usla.IsAvailableAsync(DepartmentId)) return NotFound();
			try
			{
				var statistics = await _usla.BuildAsync(DepartmentId, UserId, year, cancellationToken);
				var html = _usla.Html(statistics, await _departments.GetDepartmentByIdAsync(DepartmentId, false), System.Globalization.CultureInfo.CurrentUICulture);
				return File(_pdf.ConvertHtmlToPdf(html), "application/pdf", "usla-statistics-" + statistics.Year + ".pdf");
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			catch (ArgumentOutOfRangeException) { return BadRequest(); }
		}

		/// <summary>
		/// Lifeguard use case G2a: beach attendance and activity for a period (default: the season, else the year to date), all beaches or
		/// one, from the lifeguard daily logs and the water rescue reports (counts only).
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> BeachActivity(DateTime? from, DateTime? to, int? stationGroupId, CancellationToken cancellationToken)
		{
			if (!await _beach.IsAvailableAsync(DepartmentId)) return NotFound();
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			var (defaultFrom, defaultTo) = await _beach.DefaultPeriodAsync(DepartmentId);
			var model = new RecordBeachActivityView
			{
				Department = department, From = (from ?? defaultFrom).Date, To = (to ?? defaultTo).Date, StationGroupId = stationGroupId, CanExport = await CanExportAsync(),
				Today = DateTime.UtcNow.TimeConverter(department ?? new Department()).Date
			};
			model.Beaches = ((await _departmentGroups.GetAllStationGroupsForDepartmentAsync(DepartmentId)) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == DepartmentId).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(g => new SelectListItem { Value = g.DepartmentGroupId.ToString(System.Globalization.CultureInfo.InvariantCulture), Text = g.Name, Selected = g.DepartmentGroupId == stationGroupId }).ToList();
			// A value that does not bind (a station id or a date that is not one) arrives as null, which would quietly report all beaches
			// or the default period instead of what was asked for: say so and build nothing. A missing value is still valid.
			if (!ModelState.IsValid)
			{
				model.ErrorMessage = ModelState.TryGetValue(nameof(stationGroupId), out var station) && station.Errors.Count > 0
					? _localizer["BeachStationInvalid"].Value
					: string.Format(System.Globalization.CultureInfo.CurrentUICulture, _localizer["BeachPeriodInvalid"].Value, BeachActivityReport.MaxPeriodDays);
				return View(model);
			}
			try
			{
				model.Report = await _beach.BuildAsync(DepartmentId, UserId, model.From, model.To, stationGroupId, cancellationToken);
				model.Warnings = Resgrid.Services.Records.BeachActivityService.Warnings(model.Report, System.Globalization.CultureInfo.CurrentUICulture).ToList();
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			catch (ArgumentOutOfRangeException)
			{
				model.ErrorMessage = string.Format(System.Globalization.CultureInfo.CurrentUICulture, _localizer["BeachPeriodInvalid"].Value, BeachActivityReport.MaxPeriodDays);
			}
			return View(model);
		}

		/// <summary>The CSV and the PDF are files that leave Resgrid, so they need ExportRecords on top of running the report.</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_Export)]
		public async Task<IActionResult> BeachActivityCsv(DateTime from, DateTime to, int? stationGroupId, CancellationToken cancellationToken)
		{
			if (!await CanExportAsync()) return Forbid();
			// An unbound station id would export every beach instead of the one asked for.
			if (!ModelState.IsValid) return BadRequest();
			if (!await _beach.IsAvailableAsync(DepartmentId)) return NotFound();
			try
			{
				var report = await _beach.BuildAsync(DepartmentId, UserId, from, to, stationGroupId, cancellationToken);
				return File(Encoding.UTF8.GetBytes(_beach.ToCsv(report, System.Globalization.CultureInfo.CurrentUICulture)), "text/csv", BeachActivityFileName(report, "csv"));
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			catch (ArgumentOutOfRangeException) { return BadRequest(); }
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_Export)]
		public async Task<IActionResult> BeachActivityPdf(DateTime from, DateTime to, int? stationGroupId, CancellationToken cancellationToken)
		{
			if (!await CanExportAsync()) return Forbid();
			if (!ModelState.IsValid) return BadRequest();
			if (!await _beach.IsAvailableAsync(DepartmentId)) return NotFound();
			try
			{
				var report = await _beach.BuildAsync(DepartmentId, UserId, from, to, stationGroupId, cancellationToken);
				var html = _beach.Html(report, await _departments.GetDepartmentByIdAsync(DepartmentId, false), System.Globalization.CultureInfo.CurrentUICulture);
				return File(_pdf.ConvertHtmlToPdf(html), "application/pdf", BeachActivityFileName(report, "pdf"));
			}
			catch (UnauthorizedAccessException) { return Forbid(); }
			catch (ArgumentOutOfRangeException) { return BadRequest(); }
		}

		private static string BeachActivityFileName(BeachActivityReport report, string extension) =>
			"beach-activity-" + report.From.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "-" + report.To.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "." + extension;

		private async Task PopulateAsync(RecordSavedReportEditView model)
		{
			model.Definitions = (await _definitions.ListAsync(DepartmentId)).Where(d => !d.Locked && d.PublishedVersion.HasValue).Select(d => new SelectListItem { Value = d.Key, Text = d.Name }).ToList();
			model.CanIncludeRestricted = await _authorization.HasPermissionAsync(UserId, DepartmentId, PermissionTypes.ViewRestrictedRecords);
			if (!string.IsNullOrWhiteSpace(model.DefinitionKey))
			{
				var aggregate = await _definitions.GetAsync(DepartmentId, model.DefinitionKey);
				var version = model.DefinitionVersion.HasValue ? aggregate?.Versions.FirstOrDefault(v => v.Version == model.DefinitionVersion) : aggregate?.Published;
				model.Schema = version?.Schema;
			}
		}

		private Task<bool> CanManageAsync() => _authorization.HasPermissionAsync(UserId, DepartmentId, PermissionTypes.ManageRecordReports);

		private Task<bool> CanExportAsync() => _authorization.HasPermissionAsync(UserId, DepartmentId, PermissionTypes.ExportRecords);
	}
}
