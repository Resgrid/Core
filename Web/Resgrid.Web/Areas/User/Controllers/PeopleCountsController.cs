using System;
using System.Collections.Generic;
using System.Globalization;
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
using Resgrid.Model.PeopleCounts;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.PeopleCounts;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// People Counts. Index: every member sees each active area's newest count, capacity level and today's entries and exits; members
	/// holding RecordPeopleCounts enter head counts there. Areas: department admins add areas (name, code for counting systems, station or
	/// venue, capacity, nearly-full percent). Report: counts of a period by area, day, hour and weekday, with CSV. Counting systems send
	/// counts through the v4 API with a department API key (Security → API Keys, scope peoplecounts.write).
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Department_View)]
	public class PeopleCountsController : SecureBaseController
	{
		private const string MessageKey = "PeopleCountsMessage";
		private const string ErrorKey = "PeopleCountsError";

		private readonly IPeopleCountsService _peopleCounts;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.PeopleCounts.PeopleCounts> _text;

		public PeopleCountsController(IPeopleCountsService peopleCounts, IDepartmentsService departments, IDepartmentGroupsService groups,
			IStringLocalizer<Resgrid.Localization.Areas.User.PeopleCounts.PeopleCounts> text)
		{
			_peopleCounts = peopleCounts;
			_departments = departments;
			_groups = groups;
			_text = text;
		}

		private async Task<Dictionary<int, string>> GroupsAsync() =>
			((await _groups.GetAllGroupsForDepartmentAsync(DepartmentId)) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == DepartmentId).GroupBy(g => g.DepartmentGroupId)
				.OrderBy(g => g.First().Name, StringComparer.CurrentCultureIgnoreCase).ToDictionary(g => g.Key, g => g.First().Name);

		[HttpGet]
		public async Task<IActionResult> Index(CancellationToken cancellationToken = default)
		{
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			return View(new PeopleCountsIndexView
			{
				Department = department,
				Live = await _peopleCounts.GetLiveAsync(DepartmentId, cancellationToken),
				RecordableAreaIds = await _peopleCounts.GetRecordableAreaIdsAsync(DepartmentId, UserId),
				IsAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
				LocalNow = DateTime.UtcNow.TimeConverter(department),
				Message = TempData[MessageKey] as string,
				Error = TempData[ErrorKey] as string
			});
		}

		/// <summary>A head count for now: the people in the area at this moment.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Record(int areaId, int? occupancy, CancellationToken cancellationToken = default)
		{
			if (!(await _peopleCounts.GetRecordableAreaIdsAsync(DepartmentId, UserId)).Contains(areaId))
				return Forbid();
			if (!occupancy.HasValue || occupancy.Value < 0 || occupancy.Value > PeopleCountFormat.MaxCount)
			{
				TempData[ErrorKey] = _text["ErrorHeadCount"].Value;
				return RedirectToAction("Index");
			}

			PeopleCountSubmitResult result;
			try
			{
				result = await _peopleCounts.RecordHeadCountAsync(DepartmentId, UserId, areaId, occupancy.Value, cancellationToken);
			}
			catch (UnauthorizedAccessException)
			{
				// The permission was taken away between the check above and the service's own check.
				return Forbid();
			}
			if (result.Accepted > 0) TempData[MessageKey] = _text["HeadCountSaved"].Value;
			else TempData[ErrorKey] = _text["ErrorHeadCount"].Value;
			return RedirectToAction("Index");
		}

		[HttpGet]
		public async Task<IActionResult> Areas(int? id)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Forbid();

			var areas = await _peopleCounts.GetAreasAsync(DepartmentId);
			var model = await AreasViewAsync(areas);
			model.Message = TempData[MessageKey] as string;
			model.Error = TempData[ErrorKey] as string;
			var edit = id.HasValue ? areas.FirstOrDefault(a => a.PeopleCountAreaId == id.Value) : null;
			if (edit != null)
				model.Edit = new PeopleCountAreaInput
				{
					PeopleCountAreaId = edit.PeopleCountAreaId, Name = edit.Name, Code = edit.Code, DepartmentGroupId = edit.DepartmentGroupId, Capacity = edit.Capacity,
					WarningPercent = edit.WarningPercent, SortOrder = edit.SortOrder, IsActive = edit.IsActive
				};
			return View(model);
		}

		private async Task<PeopleCountAreasView> AreasViewAsync(List<PeopleCountArea> areas = null) => new PeopleCountAreasView
		{
			Department = await _departments.GetDepartmentByIdAsync(DepartmentId, false),
			Areas = areas ?? await _peopleCounts.GetAreasAsync(DepartmentId),
			Groups = await GroupsAsync()
		};

		/// <summary>
		/// A value the binder could not read leaves the field empty, and an empty capacity, threshold or station means something (no limit,
		/// the default, none), so such a post is refused rather than saved with the field cleared.
		/// </summary>
		private string UnreadableField()
		{
			bool Invalid(string field) => ModelState.TryGetValue(field, out var entry) && entry.Errors.Count > 0;
			if (Invalid(nameof(PeopleCountAreaInput.Capacity))) return "ErrorCapacity";
			if (Invalid(nameof(PeopleCountAreaInput.WarningPercent))) return "ErrorWarningPercent";
			if (Invalid(nameof(PeopleCountAreaInput.DepartmentGroupId))) return "ErrorGroup";
			return null;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveArea(PeopleCountAreaInput input, CancellationToken cancellationToken = default)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Forbid();

			var error = UnreadableField();
			if (error == null)
			{
				var result = await _peopleCounts.SaveAreaAsync(DepartmentId, input, UserId, cancellationToken);
				if (result.Success)
				{
					TempData[MessageKey] = _text["AreaSaved"].Value;
					return RedirectToAction("Areas");
				}
				error = result.Error;
			}
			if (error == "ErrorNotFound")
			{
				// Nothing left to edit (the area was deleted meanwhile).
				TempData[ErrorKey] = _text[error].Value;
				return RedirectToAction("Areas");
			}

			// The form comes back with what was entered, so a refused save (a code already taken, say) is corrected, not typed again.
			var model = await AreasViewAsync();
			model.Edit = input ?? model.Edit;
			model.Error = _text[error].Value;
			return View("Areas", model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteArea(int areaId, CancellationToken cancellationToken = default)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Forbid();

			var result = await _peopleCounts.DeleteAreaAsync(DepartmentId, areaId, cancellationToken);
			if (result.Success) TempData[MessageKey] = _text["AreaDeleted"].Value;
			else TempData[ErrorKey] = _text[result.Error].Value;
			return RedirectToAction("Areas");
		}

		/// <summary>
		/// The report for the period asked for. A period out of range falls back to the default one with a message when
		/// <paramref name="fallBack"/> (the page shows both); otherwise the <see cref="ArgumentOutOfRangeException"/> goes to the caller.
		/// </summary>
		private async Task<(PeopleCountReportView View, PeopleCountReport Report)> BuildAsync(DateTime? from, DateTime? to, int? stationGroupId, int? areaId,
			CancellationToken cancellationToken, bool fallBack = true)
		{
			var view = new PeopleCountReportView { Department = await _departments.GetDepartmentByIdAsync(DepartmentId, false) };
			var areas = await _peopleCounts.GetAreasAsync(DepartmentId);
			var groups = await GroupsAsync();
			view.Stations = groups.Where(g => areas.Any(a => a.DepartmentGroupId == g.Key))
				.Select(g => new SelectListItem(g.Value, g.Key.ToString(CultureInfo.InvariantCulture), g.Key == stationGroupId)).ToList();
			view.Areas = areas.OrderBy(a => a.SortOrder).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(a => new SelectListItem(a.Name, a.PeopleCountAreaId.ToString(CultureInfo.InvariantCulture), a.PeopleCountAreaId == areaId)).ToList();

			var period = await _peopleCounts.DefaultPeriodAsync(DepartmentId);
			try
			{
				view.Report = await _peopleCounts.BuildReportAsync(DepartmentId, from ?? period.From, to ?? period.To, stationGroupId, areaId, cancellationToken);
			}
			catch (ArgumentOutOfRangeException) when (fallBack)
			{
				view.Error = PeriodError();
				view.Report = await _peopleCounts.BuildReportAsync(DepartmentId, period.From, period.To, stationGroupId, areaId, cancellationToken);
			}
			return (view, view.Report);
		}

		private string PeriodError() => string.Format(CultureInfo.CurrentUICulture, _text["ErrorPeriod"].Value, PeopleCountReport.MaxPeriodDays);

		[HttpGet]
		public async Task<IActionResult> Report(DateTime? from, DateTime? to, int? stationGroupId, int? areaId, CancellationToken cancellationToken = default)
		{
			var (view, _) = await BuildAsync(from, to, stationGroupId, areaId, cancellationToken);
			return View(view);
		}

		[HttpGet]
		public async Task<IActionResult> ReportCsv(DateTime? from, DateTime? to, int? stationGroupId, int? areaId, CancellationToken cancellationToken = default)
		{
			PeopleCountReport report;
			try
			{
				// A download is the period asked for or nothing: a file of another period would pass for the one requested.
				(_, report) = await BuildAsync(from, to, stationGroupId, areaId, cancellationToken, fallBack: false);
			}
			catch (ArgumentOutOfRangeException)
			{
				return BadRequest(PeriodError());
			}
			var csv = _peopleCounts.ToCsv(report, CultureInfo.CurrentUICulture);
			var name = string.Format(CultureInfo.InvariantCulture, "people-counts-{0:yyyy-MM-dd}-{1:yyyy-MM-dd}.csv", report.From, report.To);
			return File(Encoding.UTF8.GetBytes(csv), "text/csv", name);
		}
	}
}
