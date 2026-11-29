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
		/// <summary>False when a class held more assets than the list reads: the page then never says "nothing due".</summary>
		public bool DueComplete { get; set; } = true;
		/// <summary>The due list page shown (<see cref="AssetLifecycleController.DuePageSize"/> entries each), clamped to the pages that exist.</summary>
		public int DuePage { get; set; }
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
		/// <summary>The preview's digest (its text and what each row resolved to): the commit posts it back and writes only the preview the user reviewed.</summary>
		public string ImportDigest { get; set; }
		public string Error { get; set; }
		public string Notice { get; set; }
	}

	public sealed class AssetPageView
	{
		public AssetLifecycleView View { get; set; }
		public string Error { get; set; }
		/// <summary>The last recording asked for a corrective work order that was not created: the page says so and offers a new work order.</summary>
		public bool WorkOrderNotCreated { get; set; }
	}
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
		private const string NoticeKey = "AssetLifecycleNotice";
		private const string WorkOrderNotCreatedKey = "AssetLifecycleWorkOrderNotCreated";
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

		/// <summary>Due entries per page of the landing page's due list.</summary>
		public const int DuePageSize = 200;

		/// <summary>The due list page to show: never below the first page nor past the last page that has entries.</summary>
		public static int ClampDuePage(int page, int count) => Math.Max(0, Math.Min(page, count == 0 ? 0 : (count - 1) / DuePageSize));

		[HttpGet]
		public async Task<IActionResult> Index(int page = 0)
		{
			var classes = await _lifecycle.ClassesAsync(Actor);
			var (due, complete) = await _lifecycle.DueListAsync(Actor);
			return View("Index", new AssetLifecycleIndexView
			{
				Classes = classes, Due = due, DueComplete = complete, DuePage = ClampDuePage(page, due.Count), Items = await ChoicesAsync<InventoryItem>(),
				// Adding a class needs Readiness Pro as well as the permission: offer it only to a member the service lets add one.
				CanManage = await _lifecycle.CanManageAsync(Actor), Error = TempData[ErrorKey] as string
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
			View = await _lifecycle.ClassAsync(Actor, id), Items = await ChoicesAsync<InventoryItem>(), Locations = await ChoicesAsync<InventoryLocation>(), Error = TempData[ErrorKey] as string,
			Notice = TempData[NoticeKey] as string
		});

		/// <summary>
		/// The class's saved items the item list did not include (an inventory page that failed to load, or past the pages read). The form keeps
		/// them selected so saving the class does not drop them; the user can still deselect one to remove it.
		/// </summary>
		public static List<string> UnlistedSelections(IEnumerable<InventoryItem> listed, IEnumerable<string> selected)
		{
			var shown = new HashSet<string>((listed ?? Enumerable.Empty<InventoryItem>()).Select(i => i.Id), StringComparer.OrdinalIgnoreCase);
			return (selected ?? Enumerable.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i) && !shown.Contains(i)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveClass(AssetClassInput input)
		{
			RequireBoundInput();
			var id = await _lifecycle.SaveClassAsync(Actor, input);
			return RedirectToAction("Class", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveRequirement(AssetRequirementInput input)
		{
			// A cleared number (lead days, interval) fails to bind and would save the input's default instead of what the user sees.
			RequireBoundInput();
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
		public async Task<IActionResult> Asset(string id) => View("Asset", new AssetPageView
		{
			View = await _lifecycle.AssetAsync(Actor, id), Error = TempData[ErrorKey] as string, WorkOrderNotCreated = TempData[WorkOrderNotCreatedKey] is true
		});

		/// <summary>
		/// A failing result recorded with "create a work order" checked but no order on the event: the order was refused (its failure is logged
		/// and the result is still recorded), so the operator is told and offered a new work order instead of finding out later.
		/// </summary>
		public static bool WorkOrderWasNotCreated(AssetServiceInput input, AssetServiceEvent recorded) =>
			input != null && recorded != null && input.CreateWorkOrder && (input.Result is AssetServiceResult.Fail or AssetServiceResult.Missing) && string.IsNullOrWhiteSpace(recorded.WorkOrderId);

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Record(AssetServiceInput input)
		{
			RequireBoundInput();
			input.PerformedOn = Time.ToUtc(input.PerformedOn);
			var row = await _lifecycle.RecordAsync(Actor, input);
			if (!string.IsNullOrWhiteSpace(row.WorkOrderId)) return RedirectToAction("Detail", "WorkOrders", new { id = row.WorkOrderId });
			if (WorkOrderWasNotCreated(input, row)) TempData[WorkOrderNotCreatedKey] = true;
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

		/// <summary>The commit's outcome for the class page: rows written, rows an earlier import already recorded, rows rejected.</summary>
		public static (int Written, int Skipped, int Rejected) ImportOutcome(AssetImportResult result)
		{
			var skipped = result.Rows.Count(r => r.Error == "AlreadyRecorded");
			return (result.Valid, skipped, result.Invalid - skipped);
		}

		private async Task<IActionResult> ImportPageAsync(string classId, AssetImportResult result, string csv, string error) => View("Class", new AssetClassPageView
		{
			View = await _lifecycle.ClassAsync(Actor, classId), Items = await ChoicesAsync<InventoryItem>(), Locations = await ChoicesAsync<InventoryLocation>(), Import = result, ImportCsv = csv,
			ImportDigest = result?.Digest, Error = error
		});

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Import(string classId, string csv, IFormFile file, bool commit = false, string previewDigest = null)
		{
			if (file != null && file.Length > 0)
			{
				if (file.Length > 2_000_000) throw new WorkOrderException(400, "ImportEmpty");
				using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, true);
				csv = await reader.ReadToEndAsync();
			}
			if (!commit) return await ImportPageAsync(classId, await _lifecycle.ImportAsync(Actor, classId, csv, false), csv, null);
			// The commit writes the preview the user reviewed: an edited text, another file, or rows that now resolve to other assets or
			// requirements get the new preview instead (the service compares inside the commit, so nothing is written).
			var result = await _lifecycle.CommitImportAsync(Actor, classId, csv, previewDigest);
			if (result.PreviewChanged) return await ImportPageAsync(classId, result, csv, _strings["ImportPreviewChanged"].Value);
			// Revalidation at commit can refuse every row (a requirement code changed since the preview): show why instead of a silent return.
			if (result.Valid == 0) return await ImportPageAsync(classId, result, csv, _strings["ImportNothingCommitted"].Value);
			var (written, skipped, rejected) = ImportOutcome(result);
			TempData[NoticeKey] = string.Format(_strings["ImportCommitted"].Value, written, skipped, rejected);
			return RedirectToAction("Class", new { id = classId });
		}

		[HttpGet]
		public async Task<IActionResult> Register(string id)
		{
			var csv = await _lifecycle.RegisterCsvAsync(Actor, id);
			return File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv", "equipment-register.csv");
		}
	}
}
