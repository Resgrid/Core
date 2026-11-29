using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model.Checklists;
using Resgrid.Model.Inventories;
using Resgrid.Model.Readiness;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Models.AssetLifecycle
{
	public sealed class AssetLifecycleIndexView
	{
		public List<AssetClass> Classes { get; set; } = new List<AssetClass>();
		public List<AssetDueRow> Due { get; set; } = new List<AssetDueRow>();
		public List<InventoryItem> Items { get; set; } = new List<InventoryItem>();
		public bool CanManage { get; set; }
		public string Error { get; set; }
	}

	public sealed class AssetClassPageView
	{
		public AssetClassView View { get; set; }
		public List<InventoryItem> Items { get; set; } = new List<InventoryItem>();
		public List<InventoryLocation> Locations { get; set; } = new List<InventoryLocation>();
		public AssetImportResult Import { get; set; }
		public string ImportCsv { get; set; }
		public string Error { get; set; }
	}

	public sealed class AssetPageView { public AssetLifecycleView View { get; set; } public string Error { get; set; } }
	public sealed class AssetRoutePageView { public AssetRouteView View { get; set; } public string Error { get; set; } }
}

namespace Resgrid.Web.Areas.User.Controllers
{
	using Resgrid.Web.Areas.User.Models.AssetLifecycle;

	/// <summary>
	/// Industrial ERT G6 RDY4-WE (Readiness Pro): equipment service. Asset classes over inventory items, their service requirements,
	/// confirmation per asset, the due list, an asset's service history, route mode and the contractor CSV import. Plain forms with
	/// post-redirect-get; a refused command returns to its page with the message.
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None), RequestSizeLimit(4 * 1024 * 1024)]
	[DepartmentLocalTime]
	public sealed class AssetLifecycleController : SecureBaseController
	{
		private const string ErrorKey = "AssetLifecycleError";
		private readonly IAssetLifecycleService _lifecycle;
		private readonly IInventoryCatalogService _catalog;
		private readonly IProtectedGrantContext _grant;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.AssetLifecycle.AssetLifecycle> _strings;
		private readonly IWorkOrderAuthorizationService _authorization;

		public AssetLifecycleController(IAssetLifecycleService lifecycle, IInventoryCatalogService catalog, IProtectedGrantContext grant,
			IStringLocalizer<Resgrid.Localization.Areas.User.AssetLifecycle.AssetLifecycle> strings, IWorkOrderAuthorizationService authorization)
		{
			_lifecycle = lifecycle; _catalog = catalog; _grant = grant; _strings = strings; _authorization = authorization;
		}

		private ChecklistActor Actor => new ChecklistActor { DepartmentId = DepartmentId, UserId = UserId, GrantToken = _grant.GrantToken };
		private InventoryActor InventoryActor => new InventoryActor { DepartmentId = DepartmentId, UserId = UserId, GrantToken = _grant.GrantToken };
		private DepartmentTime Time => DepartmentTime.From(ViewData);

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";
			var executed = await next();
			if (executed.Exception is not WorkOrderException ex) return;
			executed.ExceptionHandled = true;
			var text = _strings["Error" + ex.Code];
			var message = text.ResourceNotFound ? _strings["ErrorGeneric"].Value : text.Value;
			if (string.Equals(Request.Method, "GET", StringComparison.OrdinalIgnoreCase))
				executed.Result = ex.StatusCode == 404 ? NotFound() : StatusCode(ex.StatusCode, message);
			else
			{
				TempData[ErrorKey] = message;
				var back = Request.Headers.Referer.ToString();
				// The host check covers the Referer; the path itself must also be local ("//other.host/..." is a network path).
				var path = !string.IsNullOrEmpty(back) && Uri.TryCreate(back, UriKind.Absolute, out var uri) && string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase) ? uri.PathAndQuery : null;
				executed.Result = path != null && Url.IsLocalUrl(path) ? LocalRedirect(path) : RedirectToAction("Index");
			}
		}

		/// <summary>Inventory pages hold 500 rows; read every page (up to 10,000 rows) so a class form offers, and posts back, every selected item.</summary>
		private const int ChoicePages = 20;

		private async Task<List<T>> ChoicesAsync<T>() where T : InventoryMutableRow
		{
			var choices = new List<T>();
			try
			{
				for (var page = 0; page < ChoicePages; page++)
				{
					var rows = await _catalog.ListAsync<T>(InventoryActor, page);
					choices.AddRange(rows.Items.Where(i => !i.IsDeleted));
					if (!rows.HasMore) break;
				}
				return choices;
			}
			catch (InventoryException) { return choices; }
		}

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			var classes = await _lifecycle.ClassesAsync(Actor);
			return View("Index", new AssetLifecycleIndexView
			{
				Classes = classes, Due = await _lifecycle.DueAsync(Actor), Items = await ChoicesAsync<InventoryItem>(),
				CanManage = await _authorization.CanManageAsync(Actor, null), Error = TempData[ErrorKey] as string
			});
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> AddPreset(AssetClassKind kind, List<string> itemIds)
		{
			var id = await _lifecycle.AddPresetAsync(Actor, kind, itemIds ?? new List<string>());
			return RedirectToAction("Class", new { id });
		}

		[HttpGet]
		public async Task<IActionResult> Class(string id) => View("Class", new AssetClassPageView
		{
			View = await _lifecycle.ClassAsync(Actor, id), Items = await ChoicesAsync<InventoryItem>(), Locations = await ChoicesAsync<InventoryLocation>(), Error = TempData[ErrorKey] as string
		});

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveClass(AssetClassInput input)
		{
			var id = await _lifecycle.SaveClassAsync(Actor, input);
			return RedirectToAction("Class", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveRequirement(AssetRequirementInput input)
		{
			await _lifecycle.SaveRequirementAsync(Actor, input);
			return RedirectToAction("Class", new { id = input.AssetClassId });
		}

		/// <summary>
		/// A posted value that failed to bind (an unparseable date) leaves its property empty, which the service reads as "now" or "not given".
		/// Refuse it instead, so a service or confirmation never carries a date the user did not enter. A blank field is still valid.
		/// </summary>
		private void RequireBoundInput()
		{
			if (ModelState.IsValid) return;
			var dateFailed = ModelState.Where(e => e.Value.Errors.Count > 0).Any(e => e.Key.EndsWith("On", StringComparison.Ordinal));
			throw new WorkOrderException(400, dateFailed ? "PerformedOnInvalid" : "InvalidInput");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Confirm(string classId, AssetConfirmInput input)
		{
			RequireBoundInput();
			input.AnchorOn = input.AnchorOn?.Date; input.LastServiceOn = input.LastServiceOn?.Date;
			await _lifecycle.ConfirmAsync(Actor, input);
			return RedirectToAction("Class", new { id = classId });
		}

		[HttpGet]
		public async Task<IActionResult> Asset(string id) => View("Asset", new AssetPageView { View = await _lifecycle.AssetAsync(Actor, id), Error = TempData[ErrorKey] as string });

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Record(AssetServiceInput input)
		{
			RequireBoundInput();
			input.PerformedOn = Time.ToUtc(input.PerformedOn);
			var row = await _lifecycle.RecordAsync(Actor, input);
			if (!string.IsNullOrWhiteSpace(row.WorkOrderId)) return RedirectToAction("Detail", "WorkOrders", new { id = row.WorkOrderId });
			return RedirectToAction("Asset", new { id = input.AssetId });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> StartRoute(string classId, string requirementId, string locationId)
		{
			var id = await _lifecycle.StartRouteAsync(Actor, classId, requirementId, locationId);
			return RedirectToAction("Route", new { id });
		}

		[HttpGet]
		public async Task<IActionResult> Route(string id) => View("Route", new AssetRoutePageView { View = await _lifecycle.RouteAsync(Actor, id), Error = TempData[ErrorKey] as string });

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> RouteResult(string id, string assetId, AssetServiceResult result)
		{
			await _lifecycle.RecordRouteAsync(Actor, id, assetId, result);
			// Asset ids are GUIDs (RecordAsync refuses anything else); only a parsed one reaches the fragment.
			var anchor = Guid.TryParseExact(assetId, "D", out var asset) ? "#asset-" + asset.ToString("D") : string.Empty;
			return LocalRedirect(Url.Action("Route", new { id }) + anchor);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> CompleteRoute(string id)
		{
			await _lifecycle.CompleteRouteAsync(Actor, id);
			return RedirectToAction("Route", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Import(string classId, string csv, IFormFile file, bool commit = false)
		{
			if (file != null && file.Length > 0)
			{
				if (file.Length > 2_000_000) throw new WorkOrderException(400, "ImportEmpty");
				using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, true);
				csv = await reader.ReadToEndAsync();
			}
			var result = await _lifecycle.ImportAsync(Actor, classId, csv, commit);
			if (commit) return RedirectToAction("Class", new { id = classId });
			return View("Class", new AssetClassPageView { View = await _lifecycle.ClassAsync(Actor, classId), Items = await ChoicesAsync<InventoryItem>(), Locations = await ChoicesAsync<InventoryLocation>(), Import = result, ImportCsv = csv });
		}

		[HttpGet]
		public async Task<IActionResult> Register(string id)
		{
			var csv = await _lifecycle.RegisterCsvAsync(Actor, id);
			return File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv", "equipment-register.csv");
		}
	}
}
