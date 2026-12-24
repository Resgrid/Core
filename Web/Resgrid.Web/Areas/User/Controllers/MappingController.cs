using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeoJSON.Net.Feature;
using GeoJSON.Net.Geometry;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using MongoDB.Bson;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Home;
using Resgrid.Web.Areas.User.Models.Mapping;
using Resgrid.Web.Helpers;
using Resgrid.WebCore.Areas.User.Models.Mapping;
using SharpKml.Dom;
using Resgrid.Localization.Areas.User.ScreenText;

namespace Resgrid.Web.Areas.User.Controllers
{
	// Map data, POIs and routing are all built from the caller's department and user claims.
	[Area("User")]
	[Authorize]
	public class MappingController : SecureBaseController
	{
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly ICallsService _callsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IUnitsService _unitsService;
		private readonly IMappingService _mappingService;
		private readonly IPoiImportService _poiImportService;
		private readonly IPermissionsService _permissionsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IRecordsHydrantsService _hydrantsService;
		private readonly IDispatchScopeService _dispatchScopeService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly ITypeIconsService _typeIconsService;
		private readonly Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Icons.IconUpload> _iconLocalizer;
		private readonly IMapIconsService _mapIconsService;
		private readonly ICustomStateService _customStateService;
		private readonly Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Mapping.MapIconLegend> _legendLocalizer;
		private readonly Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Mapping.Mapping> _localizer;

		public MappingController(IDepartmentSettingsService departmentSettingsService,
			IGeoLocationProvider geoLocationProvider, ICallsService callsService,
			IDepartmentsService departmentsService, IDepartmentGroupsService departmentGroupsService,
			IActionLogsService actionLogsService, IUnitsService unitsService, IMappingService mappingService,
			IPoiImportService poiImportService, IPermissionsService permissionsService, IPersonnelRolesService personnelRolesService,
			IProtectedReadService protectedReadService, IRecordsHydrantsService hydrantsService, IDispatchScopeService dispatchScopeService,
			Model.Services.IAuthorizationService authorizationService, ITypeIconsService typeIconsService,
			Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Icons.IconUpload> iconLocalizer,
			IMapIconsService mapIconsService, ICustomStateService customStateService,
			Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Mapping.MapIconLegend> legendLocalizer,
			Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Mapping.Mapping> localizer)
		{
			_localizer = localizer;
			_iconLocalizer = iconLocalizer;
			_mapIconsService = mapIconsService;
			_customStateService = customStateService;
			_legendLocalizer = legendLocalizer;
			_authorizationService = authorizationService;
			_typeIconsService = typeIconsService;
			_dispatchScopeService = dispatchScopeService;
			_departmentSettingsService = departmentSettingsService;
			_geoLocationProvider = geoLocationProvider;
			_callsService = callsService;
			_departmentsService = departmentsService;
			_departmentGroupsService = departmentGroupsService;
			_actionLogsService = actionLogsService;
			_unitsService = unitsService;
			_mappingService = mappingService;
			_poiImportService = poiImportService;
			_permissionsService = permissionsService;
			_personnelRolesService = personnelRolesService;
			_protectedReadService = protectedReadService;
			_hydrantsService = hydrantsService;
		}


		private async Task<List<HydrantMapPoint>> GetHydrantPointsAsync()
		{
			if (!User.HasClaim(Resgrid.Providers.Claims.ResgridClaimTypes.Resources.Record, Resgrid.Providers.Claims.ResgridClaimTypes.Actions.View)) return new List<HydrantMapPoint>();
			try
			{
				if (!await _hydrantsService.IsModuleEnabledAsync(DepartmentId)) return new List<HydrantMapPoint>();
				return await _hydrantsService.GetMapLayerAsync(DepartmentId, UserId, null, null, null, null);
			}
			catch (UnauthorizedAccessException) { return new List<HydrantMapPoint>(); }
			catch (RecordsModuleDisabledException) { return new List<HydrantMapPoint>(); }
			catch (OperationCanceledException) { throw; }
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hydrant duplicate suppression unavailable; retaining existing POI markers");
				return new List<HydrantMapPoint>();
			}
		}

		// The hydrant overlay is optional: a failed module check must not take the map or POI import page down with it.
		private async Task<bool> HydrantsAvailableAsync()
		{
			if (!User.HasClaim(Resgrid.Providers.Claims.ResgridClaimTypes.Resources.Record, Resgrid.Providers.Claims.ResgridClaimTypes.Actions.View)) return false;
			try { return await _hydrantsService.IsModuleEnabledAsync(DepartmentId); }
			catch (OperationCanceledException) { throw; }
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hydrant module state unavailable; hiding the hydrant layer");
				return false;
			}
		}

		public async Task<IActionResult> Index()
		{
			var model = new MapIndexView { HydrantsEnabled = await HydrantsAvailableAsync() };

			var address = await _departmentSettingsService.GetBigBoardCenterAddressDepartmentAsync(DepartmentId);
			var center = await _departmentSettingsService.GetBigBoardCenterGpsCoordinatesDepartmentAsync(DepartmentId);

			if (center != null)
			{
				var points = center.Split(char.Parse(","));

				if (points != null && points.Length == 2)
				{
					model.Latitude = points[0];
					model.Longitude = points[1];
				}
			}
			else if (address != null)
			{
				string coordinates =
					await _geoLocationProvider.GetLatLonFromAddress(string.Format("{0} {1} {2} {3} {4}", address.Address1,
						address.City, address.State, address.PostalCode, address.Country));

				if (!String.IsNullOrEmpty(coordinates))
				{
					double newLat;
					double newLon;
					var coordinatesArr = coordinates.Split(char.Parse(","));
					if (double.TryParse(coordinatesArr[0], out newLat) && double.TryParse(coordinatesArr[1], out newLon))
					{
						model.Latitude = newLat.ToString();
						model.Longitude = newLon.ToString();
					}
				}
			}

			return View(model);
		}

		// Layers and POIs are department configuration: the Mapping page offers their management to department admins only,
		// and every action here enforces that rather than relying on the hidden buttons.
		private static bool CanManageMapData() => ClaimsAuthorizationHelper.IsUserDepartmentAdmin();

		// Hydrant managers (RecordsPreventionAdmin) also import POIs, the path the Hydrants page links to.
		private static bool CanImportPois() => CanManageMapData() || ClaimsAuthorizationHelper.CanAdministerRecordsPrevention();

		public async Task<IActionResult> ViewType(int poiTypeId)
		{
			if (!CanManageMapData())
				return Unauthorized();

			var model = new ViewTypeView();

			var type = await _mappingService.GetTypeByIdAsync(poiTypeId);

			if (type == null)
				return NotFound();

			if (type.DepartmentId != DepartmentId)
				return Unauthorized();

			model.Type = type;
			var address = await _departmentSettingsService.GetBigBoardCenterAddressDepartmentAsync(DepartmentId);
			var center = await _departmentSettingsService.GetBigBoardCenterGpsCoordinatesDepartmentAsync(DepartmentId);

			if (center != null)
			{
				var points = center.Split(char.Parse(","));

				if (points != null && points.Length == 2)
				{
					model.Latitude = points[0];
					model.Longitude = points[1];
				}
			}
			else if (address != null)
			{
				string coordinates =
					await _geoLocationProvider.GetLatLonFromAddress(string.Format("{0} {1} {2} {3} {4}", address.Address1,
						address.City, address.State, address.PostalCode, address.Country));

				if (!String.IsNullOrEmpty(coordinates))
				{
					double newLat;
					double newLon;
					var coordinatesArr = coordinates.Split(char.Parse(","));
					if (double.TryParse(coordinatesArr[0], out newLat) && double.TryParse(coordinatesArr[1], out newLon))
					{
						model.Latitude = newLat.ToString();
						model.Longitude = newLon.ToString();
					}
				}
			}

			return View(model);
		}

		[HttpGet]
		public async Task<IActionResult> Layers()
		{
			if (!CanManageMapData())
				return Unauthorized();

			var model = new LayersView();
			model.Layers = await _mappingService.GetMapLayersForTypeDepartmentAsync(DepartmentId, MapLayerTypes.TopLevel);
			// Event layers show their dates in the department's time zone.
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.CallMapLayers = await _departmentSettingsService.GetCallMapLayersAsync(DepartmentId, true);
			model.OffersHydrants = await _hydrantsService.IsModuleEnabledAsync(DepartmentId);

			return View(model);
		}

		/// <summary>Department setting 160: which layers the maps for entering and viewing calls start with.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveCallMapLayers(CallMapLayersInput input, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			// Only the department's own layers are kept, which also clears the choices of deleted ones.
			var layers = await _mappingService.GetMapLayersForTypeDepartmentAsync(DepartmentId, MapLayerTypes.TopLevel);
			var layerIds = (layers ?? new List<MapLayer>()).Select(l => l.GetId()).ToHashSet(StringComparer.OrdinalIgnoreCase);
			var choices = (input?.Layers ?? new List<CallMapLayerInput>())
				.Where(l => l?.LayerId != null && layerIds.Contains(l.LayerId))
				.Select(l => new KeyValuePair<string, CallMapLayerChoices>(l.LayerId, l.Choice));

			// The hydrants row is left out while the module is off; the stored choice stays for when it is on again.
			var hydrants = input?.Hydrants ?? (await _departmentSettingsService.GetCallMapLayersAsync(DepartmentId, true)).HydrantsChoice;

			await _departmentSettingsService.SaveCallMapLayersAsync(DepartmentId, CallMapLayersConfig.Create(hydrants, choices), cancellationToken);

			TempData["LayersMessage"] = _localizer["CallMapLayersSaved"].Value;
			return RedirectToAction("Layers");
		}

		[HttpGet]
		public async Task<IActionResult> NewLayer()
		{
			if (!CanManageMapData())
				return Unauthorized();

			var model = new NewLayerView();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			if (model.Department == null)
				return Unauthorized();

			model.CenterCoordinates = await _departmentSettingsService.GetMapCenterCoordinatesAsync(model.Department);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> NewLayer(NewLayerView model)
		{
			if (!CanManageMapData())
				return Unauthorized();

			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			if (model.Department == null)
				return Unauthorized();

			model.CenterCoordinates = await _departmentSettingsService.GetMapCenterCoordinatesAsync(model.Department);
			var features = ParseLayerFeatures(model.GeoJson);

			if (ModelState.IsValid)
			{
				var newLayer = new MapLayer();
				newLayer.DepartmentId = DepartmentId;
				newLayer.Name = model.Name;
				newLayer.Color = model.Color;
				newLayer.IsOnByDefault = model.IsOnByDefault;
				newLayer.IsSearchable = model.IsSearchable;

				newLayer.Data = new MapLayerData();
				newLayer.Data.Hydrate(features);

				newLayer.AddedById = UserId;
				newLayer.AddedOn = DateTime.UtcNow;

				var mapLayer = await _mappingService.SaveMapLayerAsync(newLayer);

				if (mapLayer == null || (String.IsNullOrWhiteSpace(mapLayer.PgId) && mapLayer.Id.Timestamp == 0))
				{
					ModelState.AddModelError("", ScreenTexts.Get("Msg.Mapping.LayerSaveFailed"));
					return View(model);
				}
				else
				{
					return RedirectToAction("Layers");
				}
			}

			return View(model);
		}

		[HttpGet]
		public async Task<IActionResult> EditLayer(string layerId)
		{
			if (!CanManageMapData())
				return Unauthorized();

			if (String.IsNullOrWhiteSpace(layerId))
				return RedirectToAction("Layers");

			var model = new EditLayerView();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.CenterCoordinates = await _departmentSettingsService.GetMapCenterCoordinatesAsync(model.Department);
			var layer = await _mappingService.GetMapLayersByIdAsync(layerId);

			if (layer == null || layer.IsDeleted)
				return NotFound();

			if (layer.DepartmentId != DepartmentId)
				return Unauthorized();

			// An imported layer's shapes carry their own names, descriptions and colors, which the drawing editor would
			// overwrite with the layer's; it is changed on its Details page (event details, replace the file) instead.
			if (layer.IsImported)
				return RedirectToAction("Details", "EventLayers", new { area = "User", layerId });

			var feature = layer.Data.Convert();
			model.GeoJson = JsonConvert.SerializeObject(feature, HtmlHelpers.ScriptJsonSettings);

			model.Id = layer.GetId();
			model.Name = layer.Name;
			model.Color = layer.Color;
			// Without these the edit form showed both unticked, and saving it switched them off.
			model.IsOnByDefault = layer.IsOnByDefault;
			model.IsSearchable = layer.IsSearchable;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EditLayer(EditLayerView model)
		{
			if (!CanManageMapData())
				return Unauthorized();

			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.CenterCoordinates = await _departmentSettingsService.GetMapCenterCoordinatesAsync(model.Department);
			var features = ParseLayerFeatures(model.GeoJson);

			if (ModelState.IsValid)
			{
				var newLayer = await _mappingService.GetMapLayersByIdAsync(model.Id);

				if (newLayer == null || newLayer.IsDeleted)
					return NotFound();

				if (newLayer.DepartmentId != DepartmentId)
					return Unauthorized();

				// The GET sends an imported layer to its Details page; a stale or crafted editor post must not replace its shapes
				// (their own names, descriptions and colors) with the drawing editor's either.
				if (newLayer.IsImported)
					return RedirectToAction("Details", "EventLayers", new { area = "User", layerId = model.Id });

				newLayer.Name = model.Name;
				newLayer.Color = model.Color;
				newLayer.IsOnByDefault = model.IsOnByDefault;
				newLayer.IsSearchable = model.IsSearchable;

				newLayer.Data = new MapLayerData();
				newLayer.Data.Hydrate(features);

				newLayer.UpdatedById = UserId;
				newLayer.UpdatedOn = DateTime.UtcNow;

				var mapLayer = await _mappingService.SaveMapLayerAsync(newLayer);

				return RedirectToAction("Layers");
			}

			return View(model);
		}

		/// <summary>The layer editor's FeatureCollection; a model error (not an exception) when the post is not one.</summary>
		private FeatureCollection ParseLayerFeatures(string geoJson)
		{
			// Missing altogether is the [Required] message's job.
			if (string.IsNullOrWhiteSpace(geoJson))
				return null;

			try
			{
				var features = JsonConvert.DeserializeObject<FeatureCollection>(geoJson);
				if (features?.Features != null)
					return features;
			}
			catch (Newtonsoft.Json.JsonException)
			{
			}

			ModelState.AddModelError(nameof(NewLayerView.GeoJson), _localizer["LayerElementsInvalid"]);
			return null;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteLayer(string layerId)
		{
			if (!CanManageMapData())
				return Unauthorized();

			if (String.IsNullOrWhiteSpace(layerId))
				return RedirectToAction("Layers");

			var layer = await _mappingService.GetMapLayersByIdAsync(layerId);

			if (layer == null || layer.IsDeleted)
				return NotFound();

			if (layer.DepartmentId != DepartmentId)
				return Unauthorized();

			layer.IsDeleted = true;
			layer.UpdatedById = UserId;
			layer.UpdatedOn = DateTime.UtcNow;
			// Everything the layer held goes with it (an event layer's vendor list, contacts and route), not just its listing.
			layer.Data = new MapLayerData { Features = new List<MapLayerDataFeature>() };
			layer.Description = null;
			layer.Organizer = null;
			layer.ContactName = null;
			layer.ContactPhone = null;
			layer.ContactEmail = null;

			var mapLayer = await _mappingService.SaveMapLayerAsync(layer);

			return RedirectToAction("Layers");
		}

		public async Task<IActionResult> POIs()
		{
			if (!CanManageMapData())
				return Unauthorized();

			var modal = new POIsView();
			modal.Types = await _mappingService.GetPOITypesForDepartmentAsync(DepartmentId);
			modal.Message = TempData["ImportPOIsMessage"] as string;
			modal.ErrorMessage = TempData["ImportPOIsError"] as string;
			modal.Imports = await GetPoiImportListAsync();

			return View(modal);
		}

		/// <summary>
		/// The imports panel of the POIs page (and of the Import POIs page, for importers who cannot open POIs); the page polls it
		/// while an import is running.
		/// </summary>
		[HttpGet]
		[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
		public async Task<IActionResult> PoiImportsPanel()
		{
			if (!CanImportPois())
				return Unauthorized();

			return PartialView("_PoiImports", await GetPoiImportListAsync());
		}

		[HttpGet]
		public async Task<IActionResult> AddPOIType()
		{
			if (!CanManageMapData())
				return Unauthorized();

			var modal = new AddPOITypeView();
			modal.Type = new PoiType();
			modal.Type.Marker = "";
			modal.Type.Image = "";

			return View(modal);
		}

		[HttpGet]
		public async Task<IActionResult> ImportPOIs(int poiTypeId)
		{
			if (!CanImportPois())
				return Unauthorized();

			var model = new ImportPOIsView { TypeId = poiTypeId };
			// An importer who cannot open the POIs page comes back here after an upload, to follow the import and read its report.
			model.Message = TempData["ImportPOIsMessage"] as string;
			await PopulateImportPOIsViewAsync(model);

			return View(model);
		}

		/// <summary>
		/// What the Import POIs page shows besides the posted values: the department's POI types (a hydrant manager reaches the page
		/// from the Hydrants page, without a type row to start from), where Cancel goes, the hydrant note and the imports panel.
		/// </summary>
		private async Task PopulateImportPOIsViewAsync(ImportPOIsView model)
		{
			model.HydrantsEnabled = await HydrantsAvailableAsync();
			model.CanManageMapData = CanManageMapData();
			model.PoiTypes = (await _mappingService.GetPOITypesForDepartmentAsync(DepartmentId) ?? new List<PoiType>()).OrderBy(t => t.Name).ToList();
			if (model.PoiTypes.All(t => t.PoiTypeId != model.TypeId))
				model.TypeId = 0;
			model.Imports = await GetPoiImportListAsync();
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ImportPOIs(ImportPOIsView modal, IFormFile fileToUpload, CancellationToken cancellationToken)
		{
			if (!CanImportPois())
				return Unauthorized();

			if (fileToUpload == null || fileToUpload.Length == 0)
			{
				ModelState.AddModelError("fileToUpload", _localizer["ImportFileRequired"]);
			}
			else
			{
				var extension = Path.GetExtension(fileToUpload.FileName).ToLower();

				if (extension != ".kml" && extension != ".kmz" && extension != ".csv")
					ModelState.AddModelError("fileToUpload", string.Format(_localizer["ImportFileTypeInvalid"].Value, extension));

				if (fileToUpload.Length > 10000000)
					ModelState.AddModelError("fileToUpload", _localizer["ImportFileTooLarge"]);
			}

			if (modal.TypeId <= 0)
				ModelState.AddModelError("TypeId", _localizer["ImportTypeRequired"]);

			if (ModelState.IsValid)
			{
				// The posted type must be one of this department's, as on AddPOI.
				var type = await _mappingService.GetTypeByIdAsync(modal.TypeId);

				if (type == null || type.DepartmentId != DepartmentId)
					return Unauthorized();

				// The request only reads the file, so a bad file is reported here; geocoding and saving run in worker 79, as they
				// can take minutes for a large spreadsheet of addresses.
				PoiImportFile file;
				using (var upload = fileToUpload.OpenReadStream())
					file = _poiImportService.ReadFile(upload, fileToUpload.FileName);

				if (!string.IsNullOrEmpty(file.Error))
				{
					ModelState.AddModelError("fileToUpload", file.Error);
					await PopulateImportPOIsViewAsync(modal);
					return View(modal);
				}

				if (file.Rows.Count == 0)
				{
					ModelState.AddModelError("fileToUpload", file.SkippedCount > 0
						? string.Format(_localizer["ImportNoValidRows"].Value, file.SkippedCount)
						: _localizer["ImportNothingFound"].Value);
					await PopulateImportPOIsViewAsync(modal);
					return View(modal);
				}

				// Not the request's token: an upload the browser abandons after this point is still queued whole.
				await _poiImportService.QueueImportAsync(DepartmentId, modal.TypeId, type.Name, UserId, fileToUpload.FileName, file, CancellationToken.None);

				TempData["ImportPOIsMessage"] = string.Format(_localizer["PoiImportQueued"].Value, FileHelper.GetSafeFileName(fileToUpload.FileName), file.Rows.Count);

				// A hydrant manager may import POIs without managing map data, so the POIs page is closed to them.
				return CanManageMapData() ? RedirectToAction("POIs") : RedirectToAction("ImportPOIs", new { poiTypeId = modal.TypeId });
			}

			await PopulateImportPOIsViewAsync(modal);
			return View(modal);
		}

		/// <summary>
		/// The recent POI imports the caller may follow: the department's for map administrators, otherwise only the caller's
		/// own uploads (an importer gets the reports of what they uploaded, not the department's map data).
		/// </summary>
		private async Task<List<PoiImportListItem>> GetPoiImportListAsync()
		{
			var imports = await _poiImportService.GetRecentImportsAsync(DepartmentId, 10, CanManageMapData() ? null : UserId);
			if (imports == null || imports.Count == 0)
				return new List<PoiImportListItem>();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			DateTime Local(DateTime utc) => department != null ? utc.TimeConverter(department) : utc;
			// A count of one takes the key's singular wording (its "One" key), so the panel never reads "1 were skipped".
			string Counted(string key, int count, params object[] more) =>
				string.Format(_localizer[count == 1 ? key + "One" : key].Value, new object[] { count }.Concat(more).ToArray());
			var items = new List<PoiImportListItem>();

			foreach (var import in imports)
			{
				var status = (PoiImportStatus)import.Status;
				var item = new PoiImportListItem
				{
					FileName = import.FileName,
					TypeName = import.PoiTypeName,
					Uploaded = Local(import.AddedOn),
					Status = _localizer["PoiImportStatus" + status].Value,
					IsActive = !import.IsFinished,
					IsFailed = status == PoiImportStatus.Failed,
					Error = import.Error
				};

				if (!import.IsFinished)
				{
					item.Lines.Add(Counted("PoiImportPending", import.TotalRows));
					if (import.PendingRetryCount > 0 && import.RetryAfter.HasValue)
					{
						// While locating, NotTriedCount is the waiting rows held back by the department's daily lookup budget.
						var dailyLimited = Math.Clamp(import.NotTriedCount, 0, import.PendingRetryCount);
						var retryAt = Local(import.RetryAfter.Value).ToString("t");
						if (dailyLimited > 0)
							item.Lines.Add(Counted("PoiImportDailyLimit", dailyLimited, retryAt));
						if (import.PendingRetryCount > dailyLimited)
							item.Lines.Add(Counted("PoiImportRetrying", import.PendingRetryCount - dailyLimited, retryAt));
					}
				}
				else
				{
					item.Lines.Add(string.Format(_localizer["PoiImportSummary"].Value, import.ImportedCount, import.TotalRows + import.SkippedCount));
					if (import.GeocodedCount > 0)
						item.Lines.Add(Counted("PoiImportGeocoded", import.GeocodedCount));
					if (import.SkippedCount > 0)
						item.Lines.Add(Counted("PoiImportSkipped", import.SkippedCount));

					var unlocated = _poiImportService.GetUnlocatedRows(import);

					// Each reason gets its own line and advice: a wrong address needs fixing, an outage needs a later upload.
					void Report(int count, PoiImportRowLookup[] lookups, string lineKey, string hint)
					{
						if (count <= 0)
							return;

						const int listed = 10;
						var names = unlocated.Where(r => lookups.Contains((PoiImportRowLookup)r.Lookup)).Take(listed).Select(r => r.Name ?? r.Address).ToList();
						var line = Counted(lineKey, count);
						if (names.Count > 0)
							line += " " + string.Join("; ", names);
						if (count > names.Count)
							line += " " + string.Format(_localizer["PoiImportUnlocatedMore"].Value, count - names.Count);

						item.Lines.Add(line);
						item.Lines.Add(hint);
					}

					Report(import.UnlocatedCount, new[] { PoiImportRowLookup.NotFound }, "PoiImportUnlocated", _localizer["PoiImportUnlocatedHint"].Value);
					Report(import.LookupFailedCount, new[] { PoiImportRowLookup.Unavailable, PoiImportRowLookup.NotConfigured },
						import.LookupNotConfigured ? "PoiImportLookupNotConfigured" : "PoiImportLookupFailed",
						_localizer[import.LookupNotConfigured ? "PoiImportLookupNotConfiguredHint" : "PoiImportLookupFailedHint"].Value);
					Report(import.NotTriedCount, new[] { PoiImportRowLookup.OverLimit }, "PoiImportNotTried",
						string.Format(_localizer["PoiImportLimitReached"].Value, Resgrid.Services.PoiImportService.MaximumGeocodedAddresses));
				}

				items.Add(item);
			}

			return items;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> AddPOIType(AddPOITypeView modal, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			// Always a new type: a posted id would make the save update that row, whichever department owns it.
			modal.Type.PoiTypeId = 0;
			// The form has no POI rows either; posted ones would be saved by their own key.
			modal.Type.Pois = null;
			modal.Type.DepartmentId = DepartmentId;
			modal.Type.Marker = modal.MarkerType;

			if (!string.IsNullOrWhiteSpace(modal.Type.Color) &&
			    !Regex.IsMatch(modal.Type.Color, @"^#[0-9a-fA-F]{3,8}$"))
				ModelState.AddModelError("Type.Color", ScreenTexts.Get("Msg.Mapping.PoiColorInvalid"));

			if (!string.IsNullOrWhiteSpace(modal.Type.Image) &&
			    !Regex.IsMatch(modal.Type.Image, @"^[a-zA-Z0-9_-]+$"))
				ModelState.AddModelError("Type.Image", ScreenTexts.Get("Msg.Mapping.PoiImageInvalid"));

			// A posted IconKey is ignored: only an upload sets one.
			modal.Type.IconKey = null;
			var iconData = await ReadIconUploadAsync(modal.IconFile, cancellationToken);

			if (ModelState.IsValid)
			{
				var saved = await _mappingService.SavePOITypeAsync(modal.Type, cancellationToken);

				if (saved != null && iconData != null)
					await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.PoiType, saved.PoiTypeId, UserId, iconData, cancellationToken);

				return RedirectToAction("POIs");
			}

			return View(modal);
		}

		/// <summary>Uploads or removes the custom icon of one of this department's POI types (from its View Type page).</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SetPOITypeIcon(int poiTypeId, IFormFile iconFile, bool removeCustomIcon, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			var type = await _mappingService.GetTypeByIdAsync(poiTypeId);

			if (type == null)
				return NotFound();

			if (type.DepartmentId != DepartmentId)
				return Unauthorized();

			var iconData = await ReadIconUploadAsync(iconFile, cancellationToken);

			if (!ModelState.IsValid)
				TempData["PoiTypeIconError"] = ModelState[IconFileField]?.Errors.FirstOrDefault()?.ErrorMessage;
			else if (iconData != null)
				await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.PoiType, poiTypeId, UserId, iconData, cancellationToken);
			else if (removeCustomIcon)
				await _typeIconsService.RemoveIconAsync(DepartmentId, TypeIconKinds.PoiType, poiTypeId, cancellationToken);

			return RedirectToAction("ViewType", new { poiTypeId });
		}

		/// <summary>
		/// The posted custom icon's bytes, or null when none was posted. A file that cannot be an icon adds a model error
		/// on IconFile and returns null, so nothing is saved.
		/// </summary>
		private Task<byte[]> ReadIconUploadAsync(IFormFile iconFile, CancellationToken cancellationToken) =>
			TypeIconUploads.ReadAsync(iconFile, _typeIconsService, ModelState, _iconLocalizer, cancellationToken);

		/// <summary>The form field the POI type pages post the custom icon in.</summary>
		private const string IconFileField = TypeIconUploads.FileField;

		/// <summary>
		/// Every icon the map can show: calls by type and priority, units by type and status, members by role and status, and
		/// the status and priority colours. Open to every member who can open the map.
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> Legend()
		{
			var model = new MapIconLegendView
			{
				Legend = await _mapIconsService.GetLegendAsync(DepartmentId, _legendLocalizer["NoCallType"], _legendLocalizer["NoUnitType"], _legendLocalizer["NoRoleIcon"]),
				CanEditTypes = CanEditStatusIcons(TypeIconKinds.UnitType),
				CanEditRoles = CanEditStatusIcons(TypeIconKinds.PersonnelRole),
				CanEditStations = CanEditStatusIcons(TypeIconKinds.Station)
			};

			foreach (var poiType in (await _mappingService.GetPOITypesForDepartmentAsync(DepartmentId) ?? new List<PoiType>()).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				model.PoiTypes.Add(new MapLegendPoiType
				{
					Name = poiType.Name,
					Color = MapIconLegendBuilder.HexOrNull(poiType.Color),
					IconClass = poiType.Image,
					IconUrl = TypeIcons.WebIconUrl(poiType.IconKey)
				});
			}

			return View(model);
		}

		/// <summary>
		/// The status icons of a unit type or role, or the priority icons of a call type: an upload per status or priority,
		/// shown on the map instead of the type's own icon while it holds.
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> StatusIcons(int kind, int typeId)
		{
			var typeKind = (TypeIconKinds)kind;
			if (!CanEditStatusIcons(typeKind))
				return Unauthorized();

			var model = await BuildStatusIconsViewAsync(typeKind, typeId);
			if (model == null)
				return NotFound();

			model.Message = TempData["StatusIconMessage"] as string;
			model.ErrorMessage = TempData["StatusIconError"] as string;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> UploadStatusIcon(int kind, int typeId, string variant, IFormFile iconFile, CancellationToken cancellationToken)
		{
			var typeKind = (TypeIconKinds)kind;
			if (!CanEditStatusIcons(typeKind))
				return Unauthorized();

			if (!TypeIcons.IsValidVariant(typeKind, variant))
				return BadRequest();

			var iconData = await ReadIconUploadAsync(iconFile, cancellationToken);

			if (!ModelState.IsValid)
				TempData["StatusIconError"] = ModelState[IconFileField]?.Errors.FirstOrDefault()?.ErrorMessage;
			else if (iconData == null)
				TempData["StatusIconError"] = TypeIconUploads.RejectionMessage(_iconLocalizer, TypeIconRejections.Required);
			else if (await _typeIconsService.UploadVariantIconAsync(DepartmentId, typeKind, typeId, variant, UserId, iconData, cancellationToken) == null)
				return NotFound();
			else
				TempData["StatusIconMessage"] = _legendLocalizer["IconSaved"].Value;

			return RedirectToAction("StatusIcons", new { kind, typeId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RemoveStatusIcon(int kind, int typeId, string variant, CancellationToken cancellationToken)
		{
			var typeKind = (TypeIconKinds)kind;
			if (!CanEditStatusIcons(typeKind))
				return Unauthorized();

			if (!await _typeIconsService.RemoveVariantIconAsync(DepartmentId, typeKind, typeId, variant, cancellationToken))
				return NotFound();

			TempData["StatusIconMessage"] = _legendLocalizer["IconRemoved"].Value;
			return RedirectToAction("StatusIcons", new { kind, typeId });
		}

		/// <summary>
		/// The department's station icon (every station without one of its own) and each station's own icon, with an upload
		/// and a remove per row. Department configuration, like the unit and call type icons.
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> StationIcons()
		{
			if (!CanEditStatusIcons(TypeIconKinds.Station))
				return Unauthorized();

			var resolver = await _mapIconsService.GetResolverAsync(DepartmentId);
			var departmentKey = resolver.DepartmentStationIconKey;
			var model = new StationIconsView
			{
				DepartmentIcon = MapLegendIcon.From(resolver.ForStation(null)),
				DepartmentUploadedUrl = TypeIcons.WebIconUrl(departmentKey),
				Message = TempData["StationIconMessage"] as string,
				ErrorMessage = TempData["StationIconError"] as string
			};

			foreach (var station in (await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				model.Stations.Add(new StationIconRow
				{
					GroupId = station.DepartmentGroupId,
					Name = station.Name,
					Icon = MapLegendIcon.From(resolver.ForStation(station.DepartmentGroupId)),
					UploadedUrl = TypeIcons.WebIconUrl(resolver.StationIconKey(station.DepartmentGroupId))
				});
			}

			return View(model);
		}

		/// <summary>Uploads a station's own icon, or with groupId 0 the department's icon for every station.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> UploadStationIcon(int groupId, IFormFile iconFile, CancellationToken cancellationToken)
		{
			if (!CanEditStatusIcons(TypeIconKinds.Station))
				return Unauthorized();

			var iconData = await ReadIconUploadAsync(iconFile, cancellationToken);

			if (!ModelState.IsValid)
				TempData["StationIconError"] = ModelState[IconFileField]?.Errors.FirstOrDefault()?.ErrorMessage;
			else if (iconData == null)
				TempData["StationIconError"] = TypeIconUploads.RejectionMessage(_iconLocalizer, TypeIconRejections.Required);
			// Null when groupId is not a station group of this department.
			else if (await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.Station, groupId, UserId, iconData, cancellationToken) == null)
				return NotFound();
			else
				TempData["StationIconMessage"] = _legendLocalizer["IconSaved"].Value;

			return RedirectToAction("StationIcons");
		}

		/// <summary>Removes a station's own icon, or with groupId 0 the department's station icon.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RemoveStationIcon(int groupId, CancellationToken cancellationToken)
		{
			if (!CanEditStatusIcons(TypeIconKinds.Station))
				return Unauthorized();

			if (groupId != TypeIcons.DepartmentStationTypeId &&
				!(await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Any(x => x.DepartmentGroupId == groupId))
				return NotFound();

			await _typeIconsService.RemoveIconAsync(DepartmentId, TypeIconKinds.Station, groupId, cancellationToken);

			TempData["StationIconMessage"] = _legendLocalizer["IconRemoved"].Value;
			return RedirectToAction("StationIcons");
		}

		// Unit and call types and stations are department configuration (the Types pages need Department_Update); roles need
		// Role_Update, as on the role pages. POI types have no status or priority.
		private bool CanEditStatusIcons(TypeIconKinds kind)
		{
			switch (kind)
			{
				case TypeIconKinds.UnitType:
				case TypeIconKinds.CallType:
				case TypeIconKinds.Station:
					return User.HasClaim(Resgrid.Providers.Claims.ResgridClaimTypes.Resources.Department, Resgrid.Providers.Claims.ResgridClaimTypes.Actions.Update);
				case TypeIconKinds.PersonnelRole:
					return User.HasClaim(Resgrid.Providers.Claims.ResgridClaimTypes.Resources.Role, Resgrid.Providers.Claims.ResgridClaimTypes.Actions.Update);
				default:
					return false;
			}
		}

		private async Task<StatusIconsView> BuildStatusIconsViewAsync(TypeIconKinds kind, int typeId)
		{
			var resolver = await _mapIconsService.GetResolverAsync(DepartmentId);
			MapIconLegendRow row;

			switch (kind)
			{
				case TypeIconKinds.UnitType:
				{
					var type = resolver.UnitTypes.FirstOrDefault(x => x.UnitTypeId == typeId);
					if (type == null)
						return null;

					row = MapIconLegendBuilder.UnitRow(resolver, type, null, await _customStateService.GetAllCustomStatesForDepartmentAsync(DepartmentId),
						_customStateService.GetDefaultUnitStatuses());
					break;
				}
				case TypeIconKinds.CallType:
				{
					var type = resolver.CallTypes.FirstOrDefault(x => x.CallTypeId == typeId);
					if (type == null)
						return null;

					row = MapIconLegendBuilder.CallRow(resolver, type, null, await _callsService.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId));
					break;
				}
				case TypeIconKinds.PersonnelRole:
				{
					var role = await _personnelRolesService.GetRoleByIdAsync(typeId);
					if (role == null || role.DepartmentId != DepartmentId)
						return null;

					row = MapIconLegendBuilder.RoleRow(resolver, role, null, await _customStateService.GetCustomPersonnelStatusesOrDefaultsAsync(DepartmentId));
					break;
				}
				default:
					return null;
			}

			return new StatusIconsView
			{
				Kind = (int)kind,
				TypeId = typeId,
				TypeName = row.Name,
				OwnIcon = MapLegendIcon.From(row.OwnIcon),
				Rows = StatusIconRow.ForRow(resolver, kind, typeId, row)
			};
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeletePOIType(int poiTypeId, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			var type = await _mappingService.GetTypeByIdAsync(poiTypeId);

			if (type != null)
			{
				if (type.DepartmentId != DepartmentId)
					return Unauthorized();

				await _mappingService.DeletePOITypeAsync(poiTypeId, cancellationToken);
			}

			return RedirectToAction("POIs");
		}

		[HttpGet]
		public async Task<IActionResult> AddPOI(int poiTypeId)
		{
			if (!CanManageMapData())
				return Unauthorized();

			var type = await _mappingService.GetTypeByIdAsync(poiTypeId);

			if (type == null)
				return NotFound();

			if (type.DepartmentId != DepartmentId)
				return Unauthorized();

			var modal = new AddPOIView();
			modal.TypeId = poiTypeId;
			modal.Poi = new Poi();
			modal.Capabilities = await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId);

			return View(modal);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> AddPOI(AddPOIView modal, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			var type = await _mappingService.GetTypeByIdAsync(modal.TypeId);

			if (type == null)
			{
				modal.Message = ScreenTexts.Get("Msg.Mapping.CannotAddPoi");
				ModelState.AddModelError("", ScreenTexts.Get("Msg.Mapping.CannotAddPoi"));
			}
			else
			{
				if (type.DepartmentId != DepartmentId)
					return Unauthorized();
			}

			if (ModelState.IsValid)
			{
				// Always a new POI: a posted id would make the save update that row, whichever department owns it.
				modal.Poi.PoiId = 0;
				modal.Poi.PoiTypeId = modal.TypeId;
				var saved = await _mappingService.SavePOIAsync(modal.Poi, cancellationToken);

				// The service keeps only this department's capabilities, whatever ids are posted.
				if (saved != null && saved.PoiId > 0 && modal.SelectedCapabilityIds != null && modal.SelectedCapabilityIds.Count > 0)
					await _mappingService.SetPoiCapabilitiesAsync(DepartmentId, saved.PoiId, modal.SelectedCapabilityIds, cancellationToken);

				return RedirectToAction("ViewType", new { poiTypeId = modal.TypeId });
			}

			modal.Capabilities = await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId);
			return View(modal);
		}

		[HttpGet]
		public async Task<IActionResult> EditPOI(int poiId)
		{
			if (!CanManageMapData())
				return Unauthorized();

			var poi = await _mappingService.GetPOIByIdAsync(poiId);

			if (poi == null)
				return NotFound();

			var type = await _mappingService.GetTypeByIdAsync(poi.PoiTypeId);

			if (type == null)
				return NotFound();

			if (type.DepartmentId != DepartmentId)
				return Unauthorized();

			var model = new AddPOIView();
			model.TypeId = type.PoiTypeId;
			model.Poi = poi;
			model.Capabilities = await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId);
			model.SelectedCapabilityIds = await _mappingService.GetPoiCapabilityIdsForPoiAsync(DepartmentId, poi.PoiId) ?? new List<string>();

			return View("AddPOI", model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EditPOI(AddPOIView modal, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			if (modal?.Poi == null || modal.Poi.PoiId <= 0)
			{
				ModelState.AddModelError("", ScreenTexts.Get("Msg.Mapping.CannotEditPoi"));
				if (modal != null)
					modal.Capabilities = await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId);
				return View("AddPOI", modal);
			}

			var existingPoi = await _mappingService.GetPOIByIdAsync(modal.Poi.PoiId);

			if (existingPoi == null)
				return NotFound();

			var type = await _mappingService.GetTypeByIdAsync(existingPoi.PoiTypeId);

			if (type == null)
				return NotFound();

			if (type.DepartmentId != DepartmentId)
				return Unauthorized();

			modal.TypeId = type.PoiTypeId;

			if (ModelState.IsValid)
			{
				existingPoi.Name = modal.Poi.Name;
				existingPoi.Address = modal.Poi.Address;
				existingPoi.Note = modal.Poi.Note;
				existingPoi.Latitude = modal.Poi.Latitude;
				existingPoi.Longitude = modal.Poi.Longitude;

				await _mappingService.SavePOIAsync(existingPoi, cancellationToken);

				// The ticked boxes replace the POI's capabilities (none ticked clears them); other departments' ids are dropped.
				await _mappingService.SetPoiCapabilitiesAsync(DepartmentId, existingPoi.PoiId, modal.SelectedCapabilityIds ?? new List<string>(), cancellationToken);

				return RedirectToAction("ViewType", new { poiTypeId = type.PoiTypeId });
			}

			modal.Poi.PoiTypeId = type.PoiTypeId;
			modal.Capabilities = await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId);
			return View("AddPOI", modal);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeletePOI(int poiId, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			var poi = await _mappingService.GetPOIByIdAsync(poiId);

			if (poi == null)
				return NotFound();

			var type = await _mappingService.GetTypeByIdAsync(poi.PoiTypeId);

			if (type == null)
				return NotFound();

			if (type.DepartmentId != DepartmentId)
				return Unauthorized();

			await _mappingService.DeletePOIAsync(poi.PoiId, cancellationToken);

			return RedirectToAction("ViewType", new { poiTypeId = type.PoiTypeId });
		}

		/// <summary>
		/// Removes many POIs of one type: the ticked rows (<paramref name="poiIds"/>, comma separated) or every POI the type's list
		/// shows (scope "All"). Hydrant-linked POIs are hidden from that list and stay. <paramref name="expectedCount"/> is the number
		/// the administrator typed to confirm; the service refuses when it does not match.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeletePOIs(int poiTypeId, string scope, string poiIds, int? expectedCount, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			// Refused before the type (and every POI of it) is read; ViewType checks the type's department itself.
			if (expectedCount == null)
			{
				TempData["PoiBulkError"] = _localizer["PoiBulkConfirmRequired"].Value;
				return RedirectToAction("ViewType", new { poiTypeId });
			}

			var type = await _mappingService.GetTypeByIdAsync(poiTypeId);
			if (type == null)
				return NotFound();
			if (type.DepartmentId != DepartmentId)
				return Unauthorized();

			var all = string.Equals(scope, "All", StringComparison.Ordinal);
			List<int> ids;
			if (all)
			{
				// The same rows GetPoisForType lists: a POI a hydrant points at is managed from the hydrant, not here.
				var hydrantPoiIds = (await GetHydrantPointsAsync()).Where(h => h.PoiId.HasValue).Select(h => h.PoiId.Value).ToHashSet();
				ids = (type.Pois ?? Enumerable.Empty<Poi>()).Select(p => p.PoiId).Where(id => !hydrantPoiIds.Contains(id)).ToList();
			}
			else
			{
				ids = (poiIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.Select(s => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : 0)
					.Where(id => id > 0).ToList();
			}

			try
			{
				int removed;
				if (all && ids.Count > Resgrid.Services.MappingService.MaxBulkPoiDelete)
				{
					// "All" names its rows here, not in the post, so a type larger than one removal's limit goes in batches once the
					// typed count matches the whole list. Each batch is its own transaction; a failure part-way leaves the rest listed.
					if (expectedCount.Value != ids.Count)
						throw new ArgumentException(ScreenTexts.Get("Msg.Mapping.PoiBulkMismatch", ids.Count, expectedCount.Value));
					removed = 0;
					foreach (var batch in ids.Chunk(Resgrid.Services.MappingService.MaxBulkPoiDelete))
						removed += await _mappingService.DeletePOIsAsync(DepartmentId, poiTypeId, batch, null, cancellationToken);
				}
				else
				{
					removed = await _mappingService.DeletePOIsAsync(DepartmentId, poiTypeId, ids, expectedCount, cancellationToken);
				}
				TempData["PoiBulkMessage"] = string.Format(_localizer["PoiBulkDeleted"].Value, removed);
			}
			catch (ArgumentException ex)
			{
				TempData["PoiBulkError"] = ex.Message;
			}

			return RedirectToAction("ViewType", new { poiTypeId });
		}

		#region POI capabilities and destination availability

		// A destination's availability is operational, like a call: whoever can create calls (dispatchers) may set it, as may the
		// map administrators who manage the destinations. The v4 SetPoiAvailability takes the same Call_Create claim.
		private static bool CanSetPoiAvailability() => CanManageMapData() || ClaimsAuthorizationHelper.CanCreateCall();

		/// <summary>The department's POI capabilities ("Cath Lab", "Stroke Center"), with how many POIs offer each.</summary>
		[HttpGet]
		public async Task<IActionResult> PoiCapabilities()
		{
			if (!CanManageMapData())
				return Unauthorized();

			var model = new PoiCapabilitiesView();
			model.Capabilities = await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId) ?? new List<PoiCapability>();
			model.Message = TempData?["PoiCapabilitiesMessage"] as string;
			model.ErrorMessage = TempData?["PoiCapabilitiesError"] as string;

			if (model.Capabilities.Count > 0)
			{
				var pois = await _mappingService.GetPOIsForDepartmentAsync(DepartmentId) ?? new List<Poi>();
				await _mappingService.PopulatePoiDetailsAsync(DepartmentId, pois);

				foreach (var id in pois.Where(p => p.CapabilityIds != null).SelectMany(p => p.CapabilityIds))
					model.PoiCounts[id] = model.PoiCounts.TryGetValue(id, out var count) ? count + 1 : 1;
			}

			return View(model);
		}

		/// <summary>
		/// Adds a capability (no <paramref name="poiCapabilityId"/>) or renames / re-sorts one of the department's. A blank sort on a
		/// new capability puts it last.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SavePoiCapability(string poiCapabilityId, string name, int? sort, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			name = name?.Trim();
			if (string.IsNullOrEmpty(name) || name.Length > PoiCapability.MaxNameLength)
			{
				TempData["PoiCapabilitiesError"] = string.Format(_localizer["PoiCapabilityNameRequired"].Value, PoiCapability.MaxNameLength);
				return RedirectToAction("PoiCapabilities");
			}

			var capabilities = await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId) ?? new List<PoiCapability>();
			PoiCapability capability;

			if (string.IsNullOrWhiteSpace(poiCapabilityId))
			{
				// Always a new capability of this department.
				capability = new PoiCapability { DepartmentId = DepartmentId, Sort = sort ?? 0 };
			}
			else
			{
				// Only one of this department's capabilities can be changed: another department's id is not found.
				capability = capabilities.FirstOrDefault(x => string.Equals(x.PoiCapabilityId, poiCapabilityId.Trim(), StringComparison.OrdinalIgnoreCase));
				if (capability == null)
					return NotFound();

				capability.DepartmentId = DepartmentId;
				capability.Sort = sort ?? capability.Sort;
			}

			if (capabilities.Any(x => string.Equals(x.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase) &&
				!string.Equals(x.PoiCapabilityId, capability.PoiCapabilityId, StringComparison.OrdinalIgnoreCase)))
			{
				TempData["PoiCapabilitiesError"] = string.Format(_localizer["PoiCapabilityNameExists"].Value, name);
				return RedirectToAction("PoiCapabilities");
			}

			capability.Name = name;

			try
			{
				await _mappingService.SavePoiCapabilityAsync(capability, cancellationToken);
				TempData["PoiCapabilitiesMessage"] = string.Format(_localizer["PoiCapabilitySaved"].Value, name);
			}
			catch (ArgumentException)
			{
				// Another administrator added the same name meanwhile, or deleted the capability being renamed.
				TempData["PoiCapabilitiesError"] = _localizer["PoiCapabilitySaveFailed"].Value;
			}

			return RedirectToAction("PoiCapabilities");
		}

		/// <summary>Deletes one of the department's capabilities: it comes off every POI and out of every availability report.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeletePoiCapability(string poiCapabilityId, CancellationToken cancellationToken)
		{
			if (!CanManageMapData())
				return Unauthorized();

			// Scoped to the department: another department's id deletes nothing.
			var capability = await _mappingService.GetPoiCapabilityByIdAsync(DepartmentId, poiCapabilityId);
			if (capability == null)
				return NotFound();

			await _mappingService.DeletePoiCapabilityAsync(DepartmentId, capability.PoiCapabilityId, cancellationToken);
			TempData["PoiCapabilitiesMessage"] = string.Format(_localizer["PoiCapabilityDeleted"].Value, capability.Name);

			return RedirectToAction("PoiCapabilities");
		}

		/// <summary>Every destination POI with what it offers and its current availability; dispatchers set availability from here.</summary>
		[HttpGet]
		public async Task<IActionResult> Destinations()
		{
			if (!CanSetPoiAvailability())
				return Unauthorized();

			var pois = await _mappingService.GetDestinationPOIsForDepartmentAsync(DepartmentId) ?? new List<Poi>();
			await _mappingService.PopulatePoiDetailsAsync(DepartmentId, pois);

			var capabilityNames = await GetPoiCapabilityNamesAsync();
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			var model = new DestinationAvailabilityView
			{
				CanManagePois = CanManageMapData(),
				Message = TempData?["PoiAvailabilityMessage"] as string,
				Destinations = pois
					.OrderBy(p => p.Type?.Name, StringComparer.CurrentCultureIgnoreCase)
					.ThenBy(p => PoiDisplayHelper.GetDisplayName(p, p.Type?.Name), StringComparer.CurrentCultureIgnoreCase)
					.Select(p => ToAvailabilityRow(p, p.Type, capabilityNames, department))
					.ToList()
			};

			return View(model);
		}

		[HttpGet]
		public async Task<IActionResult> SetPoiAvailability(int poiId, string returnTo)
		{
			if (!CanSetPoiAvailability())
				return Unauthorized();

			// Department-scoped, destinations only: another department's POI, or one that is not a destination, is not found.
			var poi = await _mappingService.GetDestinationPOIByIdAsync(DepartmentId, poiId);
			if (poi == null)
				return NotFound();

			await _mappingService.PopulatePoiDetailsAsync(DepartmentId, new[] { poi });

			var model = new SetPoiAvailabilityView
			{
				PoiId = poi.PoiId,
				ReturnTo = returnTo,
				Status = poi.Availability?.Status ?? (int)PoiAvailabilityStatuses.Open,
				UnavailableCapabilityIds = poi.Availability?.GetUnavailableCapabilityIds() ?? new List<string>(),
				Note = poi.Availability?.Note,
				// A current report's expiry stays unless another is picked; a new report lasts until changed.
				ExpiresInHours = poi.Availability?.ExpiresOn != null ? SetPoiAvailabilityView.KeepExpiry : 0
			};

			await FillSetPoiAvailabilityViewAsync(model, poi);
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SetPoiAvailability(SetPoiAvailabilityView model, CancellationToken cancellationToken)
		{
			if (!CanSetPoiAvailability())
				return Unauthorized();

			if (model == null || model.PoiId <= 0)
				return NotFound();

			var poi = await _mappingService.GetDestinationPOIByIdAsync(DepartmentId, model.PoiId);
			if (poi == null)
				return NotFound();

			await _mappingService.PopulatePoiDetailsAsync(DepartmentId, new[] { poi });

			if (!Enum.IsDefined(typeof(PoiAvailabilityStatuses), model.Status))
				ModelState.AddModelError(nameof(model.Status), _localizer["PoiAvailabilityStatusInvalid"].Value);

			var note = model.Note?.Trim();
			if (note != null && note.Length > PoiAvailability.MaxNoteLength)
				ModelState.AddModelError(nameof(model.Note), string.Format(_localizer["PoiAvailabilityNoteTooLong"].Value, PoiAvailability.MaxNoteLength));

			var keepsExpiry = model.ExpiresInHours == SetPoiAvailabilityView.KeepExpiry && poi.Availability?.ExpiresOn != null;
			if (!keepsExpiry && !SetPoiAvailabilityView.ExpiryHours.Contains(model.ExpiresInHours))
				ModelState.AddModelError(nameof(model.ExpiresInHours), _localizer["PoiAvailabilityExpiryInvalid"].Value);

			if (ModelState.IsValid)
			{
				var expiresOn = keepsExpiry
					? poi.Availability.ExpiresOn
					: model.ExpiresInHours > 0 ? DateTime.UtcNow.AddHours(model.ExpiresInHours) : (DateTime?)null;

				try
				{
					await _mappingService.SetPoiAvailabilityAsync(DepartmentId, poi.PoiId, (PoiAvailabilityStatuses)model.Status, model.UnavailableCapabilityIds,
						note, expiresOn, UserId, cancellationToken);

					var status = (PoiAvailabilityStatuses)model.Status;
					TempData["PoiAvailabilityMessage"] = string.Format(_localizer["PoiAvailabilitySaved"].Value,
						PoiDisplayHelper.GetDisplayName(poi, poi.Type?.Name), PoiAvailabilityLabel(status));

					// Only map administrators can open a type's POI list; everyone else goes back to the destinations page.
					if (string.Equals(model.ReturnTo, "Type", StringComparison.OrdinalIgnoreCase) && CanManageMapData())
						return RedirectToAction("ViewType", new { poiTypeId = poi.PoiTypeId });

					return RedirectToAction("Destinations");
				}
				catch (ArgumentException)
				{
					// The POI's type stopped being a destination (or the POI was deleted) after the form was opened.
					ModelState.AddModelError(string.Empty, _localizer["PoiAvailabilitySaveFailed"].Value);
				}
			}

			await FillSetPoiAvailabilityViewAsync(model, poi);
			return View(model);
		}

		private async Task FillSetPoiAvailabilityViewAsync(SetPoiAvailabilityView model, Poi poi)
		{
			var capabilities = (await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId) ?? new List<PoiCapability>())
				.Where(x => x?.PoiCapabilityId != null).ToList();
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var offered = new HashSet<string>(poi.CapabilityIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
			var reported = new HashSet<string>(poi.Availability?.GetUnavailableCapabilityIds() ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

			model.Destination = ToAvailabilityRow(poi, poi.Type, CapabilityNames(capabilities), department);
			// What the destination offers, plus anything reported unavailable that it no longer lists (so saving never drops it unseen).
			model.Capabilities = capabilities.Where(x => offered.Contains(x.PoiCapabilityId) || reported.Contains(x.PoiCapabilityId)).ToList();
			model.UnavailableCapabilityIds = model.UnavailableCapabilityIds ?? new List<string>();
		}

		private async Task<Dictionary<string, string>> GetPoiCapabilityNamesAsync()
		{
			return CapabilityNames(await _mappingService.GetPoiCapabilitiesForDepartmentAsync(DepartmentId));
		}

		private static Dictionary<string, string> CapabilityNames(IEnumerable<PoiCapability> capabilities)
		{
			return (capabilities ?? Enumerable.Empty<PoiCapability>()).Where(x => x?.PoiCapabilityId != null).GroupBy(x => x.PoiCapabilityId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
		}

		private string PoiAvailabilityLabel(PoiAvailabilityStatuses status) => _localizer["PoiAvailability" + status].Value;

		/// <summary>A POI (details already populated) as the destination lists show it; times in the department's time zone.</summary>
		private PoiAvailabilityRow ToAvailabilityRow(Poi poi, PoiType type, Dictionary<string, string> capabilityNames, Department department)
		{
			DateTime Local(DateTime utc) => department != null ? utc.TimeConverter(department) : utc;

			var availability = PoiAvailabilityRules.Current(poi.Availability, DateTime.UtcNow);
			var status = availability == null ? PoiAvailabilityStatuses.Open : (PoiAvailabilityStatuses)availability.Status;

			return new PoiAvailabilityRow
			{
				PoiId = poi.PoiId,
				PoiTypeId = poi.PoiTypeId,
				TypeName = type?.Name,
				Name = PoiDisplayHelper.GetDisplayName(poi, type?.Name),
				Address = poi.Address,
				Capabilities = poi.Capabilities?.ToList() ?? new List<string>(),
				Status = (int)status,
				StatusLabel = PoiAvailabilityLabel(status),
				UnavailableCapabilities = availability == null
					? new List<string>()
					: availability.GetUnavailableCapabilityIds().Select(id => capabilityNames.TryGetValue(id, out var name) ? name : null).Where(n => n != null).ToList(),
				Note = availability?.Note,
				SetOn = availability != null ? Local(availability.SetOn) : (DateTime?)null,
				ExpiresOn = availability?.ExpiresOn != null ? Local(availability.ExpiresOn.Value) : (DateTime?)null
			};
		}

		#endregion POI capabilities and destination availability

		[HttpGet]
		public async Task<IActionResult> GetMapData(MapSettingsInput input)
		{
			MapDataJson dataJson = new MapDataJson();

			var calls = await _dispatchScopeService.FilterCallsForUserAsync(DepartmentId, UserId, await _callsService.GetActiveCallsByDepartmentAsync(DepartmentId));
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var stations = await _departmentGroupsService.GetAllStationGroupsForDepartmentAsync(DepartmentId);
			var lastUserActionlogs = await _actionLogsService.GetLastActionLogsForDepartmentAsync(DepartmentId);
			var personnelNames = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);
			var unitStates = await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId);

			var userLocationPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.CanSeePersonnelLocations);
			if (userLocationPermission != null)
			{
				var userGroup = await _departmentGroupsService.GetGroupForUserAsync(UserId, DepartmentId);
				int? groupId = null;

				if (userGroup != null)
					groupId = userGroup.DepartmentGroupId;

				var roles = await _personnelRolesService.GetRolesForUserAsync(UserId, DepartmentId);
				var isGroupAdmin = userGroup != null && userGroup.IsUserGroupAdmin(UserId);
				var allowedUsers = await _permissionsService.GetAllowedUsersAsync(userLocationPermission, DepartmentId, groupId, ClaimsAuthorizationHelper.IsUserDepartmentAdmin(), isGroupAdmin, roles);

				lastUserActionlogs.RemoveAll(x => !allowedUsers.Contains(x.UserId));
			}

			if (input.ShowDistricts)
			{
				foreach (var station in stations)
				{
					if (!String.IsNullOrWhiteSpace(station.Geofence))
					{
						GeofenceJson geofence = new GeofenceJson();
						geofence.Name = station.Name;
						geofence.Color = station.GeofenceColor;
						geofence.Fence = station.Geofence;

						dataJson.Geofences.Add(geofence);
					}
				}
			}

			if (input.ShowStations)
			{

				foreach (var station in stations)
				{
					try
					{
						MapMakerInfo info = new MapMakerInfo();
						info.ImagePath = "Station";
						info.Title = station.Name;
						// Popups render this as HTML.
						info.InfoWindowContent = System.Net.WebUtility.HtmlEncode(station.Name);

						if (station.Address != null)
						{
							string coordinates =
								await _geoLocationProvider.GetLatLonFromAddress(string.Format("{0} {1} {2} {3}", station.Address.Address1,
									station.Address.City,
									station.Address.State,
									station.Address.PostalCode));

							if (!String.IsNullOrEmpty(coordinates))
							{
								info.Latitude = double.Parse(coordinates.Split(char.Parse(","))[0]);
								info.Longitude = double.Parse(coordinates.Split(char.Parse(","))[1]);

								dataJson.Markers.Add(info);
							}
						}
						else if (!String.IsNullOrWhiteSpace(station.Latitude) && !String.IsNullOrWhiteSpace(station.Longitude))
						{
							info.Latitude = double.Parse(station.Latitude);
							info.Longitude = double.Parse(station.Longitude);

							dataJson.Markers.Add(info);
						}
					}
					catch (Exception ex)
					{
						//Logging.LogException(ex);
					}
				}
			}

			if (input.ShowCalls)
			{
				foreach (var call in calls)
				{
					// ADP (plan sections 7.1, 7.3): the call's name and position are operational and always mapped
					// (2026-10-17). This payload is built with no grant, so an enveloped nature is simply left out —
					// ciphertext must never reach a map client. A stale enveloped position cannot be placed.
					if (ProtectedDataEnvelope.HasEnvelopePrefix(call.GeoLocationData) || ProtectedDataEnvelope.HasEnvelopePrefix(call.Address))
						continue;

					MapMakerInfo info = new MapMakerInfo();
					info.ImagePath = "Call";
					info.Title = ProtectedDataEnvelope.SafeDisplay(call.Name);
					// Popups render this as HTML, and anyone who can email or text the dispatch address writes it.
					info.InfoWindowContent = ProtectedDataEnvelope.HasEnvelopePrefix(call.NatureOfCall) ? null : StringHelpers.SanitizeHtmlForDisplay(call.NatureOfCall);

					if (!String.IsNullOrEmpty(call.GeoLocationData) && call.GeoLocationData.Length > 1)
					{
						try
						{
							info.Latitude = double.Parse(call.GeoLocationData.Split(char.Parse(","))[0]);
							info.Longitude = double.Parse(call.GeoLocationData.Split(char.Parse(","))[1]);

							dataJson.Markers.Add(info);
						}
						catch
						{
						}
					}
					else if (!String.IsNullOrEmpty(call.Address))
					{
						string coordinates = await _geoLocationProvider.GetLatLonFromAddress(call.Address);
						if (!String.IsNullOrEmpty(coordinates))
						{
							info.Latitude = double.Parse(coordinates.Split(char.Parse(","))[0]);
							info.Longitude = double.Parse(coordinates.Split(char.Parse(","))[1]);
						}

						dataJson.Markers.Add(info);
					}
				}
			}

			if (input.ShowUnits)
			{
				foreach (var unit in unitStates)
				{
					// Security > View Units and See Unit Locations, the same matrices the units list and the v4 map apply.
					if (!await _authorizationService.CanUserViewUnitViaMatrixAsync(unit.UnitId, UserId, DepartmentId) ||
						!await _authorizationService.CanUserViewUnitLocationViaMatrixAsync(unit.UnitId, UserId, DepartmentId))
						continue;

					if (unit.Latitude.HasValue && unit.Latitude.Value != 0 && unit.Longitude.HasValue &&
							unit.Longitude.Value != 0)
					{
						MapMakerInfo info = new MapMakerInfo();
						info.ImagePath = "Engine_Responding";
						info.Title = unit.Unit.Name;
						info.InfoWindowContent = "";
						info.Latitude = double.Parse(unit.Latitude.Value.ToString());
						info.Longitude = double.Parse(unit.Longitude.Value.ToString());

						dataJson.Markers.Add(info);
					}
				}
			}

			if (input.ShowPersonnel)
			{
				// A person holding an active role on a unit is labelled "Name (Unit)", naming only units this member may view.
				var unitNamesByUser = await PersonnelMapLabel.BuildUnitNamesByUserAsync(
					await _unitsService.GetAllActiveRolesForUnitsByDepartmentIdAsync(DepartmentId),
					await _unitsService.GetUnitsForDepartmentAsync(DepartmentId),
					unitId => _authorizationService.CanUserViewUnitViaMatrixAsync(unitId, UserId, DepartmentId));

				foreach (var person in lastUserActionlogs)
				{
					if (!String.IsNullOrWhiteSpace(person.GeoLocationData))
					{
						MapMakerInfo info = new MapMakerInfo();
						info.ImagePath = "Person";

						var name = personnelNames.FirstOrDefault(x => x.UserId == person.UserId);
						if (name != null)
						{
							info.Title = PersonnelMapLabel.Format(name.Name, person.UserId, unitNamesByUser);
							info.InfoWindowContent = "";
						}
						else
						{
							info.Title = "";
							info.InfoWindowContent = "";
						}

						var infos = person.GeoLocationData.Split(char.Parse(","));
						if (infos != null && infos.Length == 2)
						{
							info.Latitude = double.Parse(infos[0]);
							info.Longitude = double.Parse(infos[1]);

							dataJson.Markers.Add(info);
						}
					}
				}
			}

			var hydrantPoiIds = (await GetHydrantPointsAsync()).Where(h => h.PoiId.HasValue).Select(h => h.PoiId.Value).ToHashSet();

			if (input.ShowPOIs)
			{
				var poiTypes = await _mappingService.GetPOITypesForDepartmentAsync(DepartmentId);

				foreach (var poiType in poiTypes)
				{
					foreach (var poi in poiType.Pois.Where(p => !hydrantPoiIds.Contains(p.PoiId)))
					{
						MapMakerInfo info = new MapMakerInfo();
						info.ImagePath = poiType.Image;
						info.Marker = poiType.Marker;
						info.Title = PoiDisplayHelper.GetDisplayName(poi, poiType.Name);
						info.InfoWindowContent = BuildPoiInfoWindow(poi, poiType);
						info.Latitude = poi.Latitude;
						info.Longitude = poi.Longitude;
						info.Color = poiType.Color;

						dataJson.Pois.Add(info);
					}
				}
			}

			return Json(dataJson);
		}

		[HttpGet]
		public async Task<IActionResult> GetTypesMapData(int poiTypeId)
		{
			MapDataJson dataJson = new MapDataJson();

			var poiType = await _mappingService.GetTypeByIdAsync(poiTypeId);

			if (poiType == null)
				return NotFound();

			if (poiType.DepartmentId != DepartmentId)
				return Unauthorized();

			var hydrantPoiIds = (await GetHydrantPointsAsync()).Where(h => h.PoiId.HasValue).Select(h => h.PoiId.Value).ToHashSet();

			foreach (var poi in poiType.Pois.Where(p => !hydrantPoiIds.Contains(p.PoiId)))
			{
				MapMakerInfo info = new MapMakerInfo();
				info.ImagePath = poiType.Image;
				info.Marker = poiType.Marker;
				info.Title = PoiDisplayHelper.GetDisplayName(poi, poiType.Name);
				info.InfoWindowContent = BuildPoiInfoWindow(poi, poiType);
				info.Latitude = poi.Latitude;
				info.Longitude = poi.Longitude;
				info.Color = poiType.Color;

				dataJson.Pois.Add(info);
			}

			return Json(dataJson);
		}

		[HttpGet]
		public async Task<IActionResult> GetPoisForType(int poiTypeId)
		{
			var poisJson = new List<PoiJson>();

			var poiType = await _mappingService.GetTypeByIdAsync(poiTypeId);

			if (poiType == null)
				return NotFound();

			if (poiType.DepartmentId != DepartmentId)
				return Unauthorized();

			var hydrantPoiIds = (await GetHydrantPointsAsync()).Where(h => h.PoiId.HasValue).Select(h => h.PoiId.Value).ToHashSet();
			var listed = (poiType.Pois ?? Enumerable.Empty<Poi>()).Where(p => !hydrantPoiIds.Contains(p.PoiId)).ToList();

			// Capabilities for every POI; availability only means something for a destination type.
			await _mappingService.PopulatePoiDetailsAsync(DepartmentId, listed);
			var capabilityNames = poiType.IsDestination ? await GetPoiCapabilityNamesAsync() : null;
			var department = poiType.IsDestination ? await _departmentsService.GetDepartmentByIdAsync(DepartmentId) : null;

			foreach (var poi in listed)
			{
				var poiJson = new PoiJson();
				poiJson.PoiId = poi.PoiId;
				poiJson.PoiTypeId = poi.PoiTypeId;
				poiJson.Name = poi.Name;
				poiJson.Latitude = poi.Latitude;
				poiJson.Longitude = poi.Longitude;
				poiJson.Address = poi.Address;
				poiJson.Note = poi.Note;
				poiJson.Capabilities = poi.Capabilities?.ToList() ?? new List<string>();
				poiJson.IsDestination = poiType.IsDestination;

				if (poiType.IsDestination)
				{
					var row = ToAvailabilityRow(poi, poiType, capabilityNames, department);
					poiJson.AvailabilityStatus = row.Status;
					poiJson.AvailabilityLabel = row.StatusLabel;
					poiJson.UnavailableCapabilities = row.UnavailableCapabilities;
					poiJson.AvailabilityNote = row.Note;
					poiJson.AvailabilityExpires = row.ExpiresOn?.ToString("g");
				}

				poisJson.Add(poiJson);
			}

			return Json(poisJson);
		}

		private static string BuildPoiInfoWindow(Poi poi, PoiType poiType)
		{
			var rows = PoiDisplayHelper.GetDisplayRows(poi, poiType?.Name);
			if (!rows.Any())
				return string.Empty;

			var encodedRows = rows.Select(System.Net.WebUtility.HtmlEncode).ToList();
			encodedRows[0] = $"<strong>{encodedRows[0]}</strong>";

			return string.Join("<br/>", encodedRows);
		}

		[HttpGet]
		public async Task<IActionResult> LiveRouting(int callId)
		{
			StationRoutingView model = new StationRoutingView();

			var call = await _callsService.GetCallByIdAsync(callId);

			if (call == null)
				return NotFound();

			if (call.DepartmentId != DepartmentId || !await _dispatchScopeService.CanUserAccessCallAsync(DepartmentId, UserId, call))
				return Unauthorized();

			var liveCoordinates = await TryResolveCallCoordinatesAsync(call);
			if (!liveCoordinates.Resolved)
				return NotFound();

			model.EndLat = liveCoordinates.Latitude;
			model.EndLon = liveCoordinates.Longitude;

			return View(model);
		}

		/// <summary>
		/// Resolves a call's coordinates for routing. Calls.GeoLocationData is cataloged, so for a
		/// protected department it arrives as an rgdp envelope, which contains no comma — the old
		/// unguarded Split(",")[1] threw IndexOutOfRange and took the whole page down. A caller
		/// without a grant simply cannot route to a concealed location, which is the point, so this
		/// reports "no coordinates" rather than failing.
		/// </summary>
		private async Task<(bool Resolved, string Latitude, string Longitude)> TryResolveCallCoordinatesAsync(Call call)
		{
			await _protectedReadService.ResolveForReadAsync(call.DepartmentId, new List<Call> { call },
				Request.Headers["X-Resgrid-Protected-Grant"].ToString(), UserId);

			var coordinates = call.GeoLocationData;
			if (String.IsNullOrWhiteSpace(coordinates) || coordinates == ProtectedDataEnvelope.RedactionValue ||
				ProtectedDataEnvelope.HasEnvelopePrefix(coordinates))
				return (false, null, null);

			var parts = coordinates.Split(char.Parse(","));
			if (parts.Length < 2)
				return (false, null, null);

			return (true, parts[0], parts[1]);
		}

		[HttpGet]
		public async Task<IActionResult> StationRouting(int stationId, int callId)
		{
			StationRoutingView model = new StationRoutingView();

			var station = await _departmentGroupsService.GetGroupByIdAsync(stationId);
			var call = await _callsService.GetCallByIdAsync(callId);

			if (station == null)
				return NotFound();

			if (station.DepartmentId != DepartmentId)
				return Unauthorized();

			if (call == null)
				return NotFound();

			if (call.DepartmentId != DepartmentId || !await _dispatchScopeService.CanUserAccessCallAsync(DepartmentId, UserId, call))
				return Unauthorized();

			string startLat = "";
			string startLon = "";

			if (!String.IsNullOrWhiteSpace(station.Latitude) && !String.IsNullOrWhiteSpace(station.Longitude))
			{
				startLat = station.Latitude;
				startLon = station.Longitude;
			} else if (station.Address != null)
			{
				var location = await _geoLocationProvider.GetLatLonFromAddress(station.Address.FormatAddress());

				if (!String.IsNullOrWhiteSpace(location))
				{
					var locationParts = location.Split(char.Parse(","));
					startLat = locationParts[0];
					startLon = locationParts[1];
				}
			}

			var callCoordinates = await TryResolveCallCoordinatesAsync(call);
			if (!callCoordinates.Resolved)
				return NotFound();

			model.StartLat = startLat;
			model.StartLon = startLon;
			model.EndLat = callCoordinates.Latitude;
			model.EndLon = callCoordinates.Longitude;

			return View(model);
		}
	}
}
