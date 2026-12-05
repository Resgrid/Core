using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.MarineConditions;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Marine conditions (lifeguard use case G5). Index: every member sees each station's water temperature, waves and wind (NOAA NDBC buoy),
	/// tides (NOAA CO-OPS) and the NWS surf zone forecast with its rip current risk. Sources: department admins choose each station's buoy,
	/// tide station and surf zone, with the nearest stations suggested from the station's coordinates. Prefill: the values a record form's
	/// water temperature, air temperature and wind fields can start from (the daily log's "Fill from marine data" button).
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Department_View)]
	public class MarineConditionsController : SecureBaseController
	{
		private const string MessageKey = "MarineConditionsMessage";
		private const string ErrorKey = "MarineConditionsError";

		private readonly IMarineConditionsService _marine;
		private readonly IDepartmentsService _departments;
		private readonly IRecordDefinitionsService _definitions;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.MarineConditions.MarineConditions> _text;

		public MarineConditionsController(IMarineConditionsService marine, IDepartmentsService departments, IRecordDefinitionsService definitions,
			IStringLocalizer<Resgrid.Localization.Areas.User.MarineConditions.MarineConditions> text)
		{
			_marine = marine;
			_departments = departments;
			_definitions = definitions;
			_text = text;
		}

		[HttpGet]
		public async Task<IActionResult> Index(CancellationToken cancellationToken = default)
		{
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			return View(new MarineConditionsIndexView
			{
				Department = department,
				Locations = await _marine.GetConditionsAsync(DepartmentId, null, cancellationToken),
				CanEditSources = ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
				LocalNow = DateTime.UtcNow.TimeConverter(department)
			});
		}

		[HttpGet]
		public async Task<IActionResult> Sources()
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Forbid();

			return View(new MarineSourcesView
			{
				Department = await _departments.GetDepartmentByIdAsync(DepartmentId, false),
				Rows = await _marine.GetSourceSetupAsync(DepartmentId),
				Message = TempData[MessageKey] as string,
				Error = TempData[ErrorKey] as string
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Sources(List<MarineSourceInput> rows, CancellationToken cancellationToken = default)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Forbid();

			try
			{
				await _marine.SaveSourcesAsync(DepartmentId, UserId, rows ?? new List<MarineSourceInput>(), cancellationToken);
				TempData[MessageKey] = _text["SourcesSaved"].Value;
			}
			catch (MarineConditionsException ex)
			{
				TempData[ErrorKey] = Localized(ex);
			}
			return RedirectToAction("Sources");
		}

		/// <summary>Nearest NOAA stations and the forecast office's surf zones for one station (department admins).</summary>
		[HttpGet]
		public async Task<IActionResult> Suggest(int groupId, CancellationToken cancellationToken = default)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Forbid();

			try
			{
				var suggestions = await _marine.SuggestAsync(DepartmentId, groupId, cancellationToken);
				return Json(new
				{
					hasLocation = suggestions.HasLocation,
					incomplete = suggestions.Incomplete,
					buoys = suggestions.Buoys.Select(s => new { id = s.Id, name = s.Name, km = s.DistanceKm }),
					tideStations = suggestions.TideStations.Select(s => new { id = s.Id, name = s.Name, km = s.DistanceKm }),
					office = suggestions.Office,
					surfForecastFound = suggestions.SurfForecastFound,
					surfZones = suggestions.SurfZones.Select(z => new { zone = z.ZoneId, area = z.AreaName })
				});
			}
			catch (MarineConditionsException)
			{
				return NotFound();
			}
		}

		/// <summary>
		/// The values a record form can fill from the station's marine data: the definition's water temperature, air temperature and wind
		/// fields, in each field's unit. Empty when the station has no sources or nothing current is known.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Record_Create)]
		public async Task<IActionResult> Prefill(int groupId, string definitionKey, CancellationToken cancellationToken = default)
		{
			var published = string.IsNullOrWhiteSpace(definitionKey) ? null : await _definitions.GetCurrentPublishedAsync(DepartmentId, definitionKey);
			if (published?.Schema == null || !MarineFieldKeys.Applies(published.Schema))
				return NotFound();

			var prefill = await _marine.GetPrefillAsync(DepartmentId, groupId, cancellationToken);
			var values = prefill == null ? new List<MarineFieldValue>() : MarineFieldKeys.Values(published.Schema, prefill);
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			var observed = prefill?.ObservedOnUtc.HasValue == true ? DateTime.SpecifyKind(prefill.ObservedOnUtc.Value, DateTimeKind.Utc).TimeConverter(department) : (DateTime?)null;
			return Json(new
			{
				values = values.Select(v => new { section = v.SectionKey, field = v.FieldKey, value = v.Value, unit = v.UnitCode }),
				observed = observed.HasValue ? observed.Value.ToString("g") : null,
				stations = prefill == null ? null : string.Join(", ", new[] { prefill.BuoyStationId, prefill.TideStationId }.Where(s => s != null))
			});
		}

		private string Localized(MarineConditionsException ex)
		{
			var text = _text["Error." + ex.Code];
			return text.ResourceNotFound ? ex.Message : text.Value;
		}
	}
}
