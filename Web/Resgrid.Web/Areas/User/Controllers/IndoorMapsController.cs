using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	// Every action is scoped to the caller's department claim, and the redirects land on CustomMaps
	// actions that are department scoped themselves.
	[Area("User")]
	[Authorize]
	[DepartmentLocalTime]
	public class IndoorMapsController : SecureBaseController
	{
		private readonly IIndoorMapService _indoorMapService;
		private readonly Microsoft.Extensions.Logging.ILogger<IndoorMapsController> _logger;

		public IndoorMapsController(IIndoorMapService indoorMapService, Microsoft.Extensions.Logging.ILogger<IndoorMapsController> logger)
		{
			_indoorMapService = indoorMapService;
			_logger = logger;
		}

		[HttpGet]
		public async Task<IActionResult> SearchZones(string term)
		{
			if (string.IsNullOrWhiteSpace(term))
				return Json(new { results = System.Array.Empty<object>() });

			var zones = await _indoorMapService.SearchZonesAsync(DepartmentId, term);

			// Call location pickers use this: only zones marked dispatchable (rooms, muster points, not corridors), with
			// their centre so picking one can move the call's map pin there.
			var results = (zones ?? Enumerable.Empty<Resgrid.Model.IndoorMapZone>()).Where(z => z.IsDispatchable).Select(z => new
			{
				id = z.IndoorMapZoneId,
				text = z.Name,
				floorId = z.IndoorMapFloorId,
				lat = z.CenterLatitude,
				lng = z.CenterLongitude
			});

			return Json(new { results });
		}

		[HttpGet]
		public IActionResult Index()
		{
			return RedirectToAction("Index", "CustomMaps", new { area = "User", type = 0 });
		}

		[HttpGet]
		public IActionResult New()
		{
			return RedirectToAction("New", "CustomMaps", new { area = "User", type = 0 });
		}

		[HttpGet]
		public IActionResult Edit(string id)
		{
			return RedirectToAction("Edit", "CustomMaps", new { area = "User", id = id });
		}

		// CustomMaps/Delete takes an antiforgery POST only, so a GET can no longer delete a map; the old link lands on the list.
		[HttpGet]
		public IActionResult Delete(string id)
		{
			return RedirectToAction("Index", "CustomMaps", new { area = "User", type = 0 });
		}

		[HttpGet]
		public IActionResult Floors(string id)
		{
			return RedirectToAction("Layers", "CustomMaps", new { area = "User", id = id });
		}

		[HttpGet]
		public IActionResult ZoneEditor(string id)
		{
			return RedirectToAction("RegionEditor", "CustomMaps", new { area = "User", id = id });
		}

		[HttpGet]
		public IActionResult GetFloorImage(string id)
		{
			return RedirectToAction("GetLayerImage", "CustomMaps", new { area = "User", id = id });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteFloor(string id, CancellationToken cancellationToken)
		{
			// Same rule as CustomMaps/DeleteLayer, which removes the same row: department admins only.
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Forbid();

			var floor = await _indoorMapService.GetFloorByIdAsync(id);
			if (floor == null)
				return NotFound();

			var map = await _indoorMapService.GetIndoorMapByIdAsync(floor.IndoorMapId);
			if (map == null || map.DepartmentId != DepartmentId)
				return NotFound();

			var success = await _indoorMapService.DeleteFloorAsync(id, cancellationToken);
			if (!success)
			{
				_logger.LogWarning("DeleteFloor failed for floor {FloorId} in department {DepartmentId}.", id, DepartmentId);
				TempData["ErrorMessage"] = "Failed to delete the floor. Please try again.";
			}

			return RedirectToAction("Layers", "CustomMaps", new { area = "User", id = floor.IndoorMapId });
		}
	}
}
