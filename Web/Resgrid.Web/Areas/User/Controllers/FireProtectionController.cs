using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Helpers;
using Resgrid.Model.Inventories;
using Resgrid.Model.Readiness;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Web.Areas.User.Models.FireProtection;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Industrial ERT G3 (Readiness Pro + flag Readiness.FireWatch): the fire protection board, the impairment register, fire watches,
	/// watch types and checkpoint labels. Plain forms with post-redirect-get; a refused command comes back as a message on the page it
	/// was sent from. The service enforces every rule; this controller only shapes pages.
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None), RequestSizeLimit(256 * 1024)]
	[DepartmentLocalTime]
	public sealed class FireProtectionController : SecureBaseController
	{
		private const string ErrorKey = "FireProtectionError";
		private readonly IFireProtectionService _fire;
		private readonly IReadinessLabelService _labels;
		private readonly IDepartmentsService _departments;
		private readonly IUserProfileService _profiles;
		private readonly IPersonnelRolesService _roles;
		private readonly IDepartmentGroupsService _groups;
		private readonly IRecordsPermitsService _permits;
		private readonly IProtectedGrantContext _grant;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection> _strings;
		private readonly IWorkOrdersService _orders;
		private readonly Resgrid.Model.Providers.IPdfProvider _pdf;
		private readonly IInventoryCatalogService _catalog;
		private readonly IShiftRotationService _rotations;

		/// <summary>How many serialized assets the impairment form's picker lists.</summary>
		public const int AssetChoiceLimit = 500;

		public FireProtectionController(IFireProtectionService fire, IReadinessLabelService labels, IDepartmentsService departments, IUserProfileService profiles,
			IPersonnelRolesService roles, IDepartmentGroupsService groups, IRecordsPermitsService permits, IProtectedGrantContext grant,
			IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection> strings, Resgrid.Model.Providers.IPdfProvider pdf, IInventoryCatalogService catalog,
			IShiftRotationService rotations, IWorkOrdersService orders = null)
		{
			_fire = fire; _labels = labels; _departments = departments; _profiles = profiles; _roles = roles; _groups = groups; _permits = permits; _grant = grant;
			_strings = strings; _pdf = pdf; _catalog = catalog; _rotations = rotations; _orders = orders;
		}

		// ---------------------------------------------------------------- evidence and exports (FW4)

		private FileContentResult Csv(string csv, string name) =>
			File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv", name);

		/// <summary>The watch evidence document for the AHJ or insurer (REQ-G3-09). Sealing waits for e-Sign sealing on the install (G2 AO5).</summary>
		[HttpGet]
		public async Task<IActionResult> WatchEvidence(string id)
		{
			var view = await _fire.WatchAsync(Actor, id);
			return File(_pdf.ConvertHtmlToPdf(FireProtectionDocuments.Watch(view, _strings, Time)), "application/pdf", "fire-watch-" + view.Watch.Id + ".pdf");
		}

		[HttpGet]
		public async Task<IActionResult> ImpairmentEvidence(string id)
		{
			var view = await _fire.ImpairmentAsync(Actor, id);
			return File(_pdf.ConvertHtmlToPdf(FireProtectionDocuments.Impairment(view, _strings, Time)), "application/pdf", "impairment-" + view.Impairment.Id + ".pdf");
		}

		[HttpGet]
		public async Task<IActionResult> ExportRounds(string id) => Csv(FireProtectionDocuments.RoundsCsv(await _fire.WatchAsync(Actor, id), _strings, Time), "fire-watch-rounds-" + id + ".csv");

		/// <summary>
		/// The whole impairment register, never a silently cut prefix. It comes from the service's register read rather than the screen's
		/// newest-first pages: an impairment recorded while those pages were read would shift the offsets and repeat a row in the file.
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> ExportImpairments(bool closed = true) =>
			Csv(FireProtectionDocuments.ImpairmentsCsv(await _fire.ImpairmentRegisterAsync(Actor, closed), _strings, Time), "impairments.csv");

		private FireProtectionActor Actor => new FireProtectionActor { DepartmentId = DepartmentId, UserId = UserId };

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";
			var executed = await next();
			var code = executed.Exception switch { FireProtectionException fire => (fire.StatusCode, fire.Code), ReadinessLabelException label => (label.StatusCode, label.Code), WorkOrderException order => (order.StatusCode, order.Code), _ => (0, null) };
			if (code.Item2 == null) return;
			executed.ExceptionHandled = true;
			if (HttpMethods.IsGet(Request.Method))
			{
				// The response carries the same status the page shows, so clients and monitoring see a refusal, not a 200.
				if (code.Item1 == 404) executed.Result = NotFound();
				else
				{
					var unavailable = View("Unavailable", new FireUnavailableView { Message = Message(code.Item2), StatusCode = code.Item1 });
					unavailable.StatusCode = code.Item1;
					executed.Result = unavailable;
				}
			}
			else
			{
				TempData[ErrorKey] = Message(code.Item2);
				var back = Request.Headers.Referer.ToString();
				// The extracted path is checked too: "https://host//evil.example/" passes the host check but its PathAndQuery is protocol-relative.
				var path = !string.IsNullOrEmpty(back) && Uri.TryCreate(back, UriKind.Absolute, out var uri) && string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase)
					? uri.PathAndQuery : null;
				executed.Result = path != null && Url.IsLocalUrl(path) ? LocalRedirect(path) : RedirectToAction("Index");
			}
		}

		private string Message(string code)
		{
			var text = _strings["Error" + code];
			return text.ResourceNotFound ? _strings["ErrorGeneric"].Value : text.Value;
		}

		private static class HttpMethods { public static bool IsGet(string method) => string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase); }

		/// <summary>
		/// True when a posted value for one of <paramref name="fields"/> failed binding (an unparsable date or number). Binding leaves such a
		/// nullable field null, which the service reads as "not set" (cleared, or defaulted to now), so the command is refused instead. A blank
		/// field binds without an error and stays valid. Only the named scalar fields are checked: blank impairment system rows post type 0,
		/// which fails enum binding on purpose and is dropped by <see cref="FireImpairmentSystemRows.Filled"/>.
		/// </summary>
		public static bool HasUnboundField(Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary modelState, params string[] fields) =>
			modelState != null && modelState.Any(entry => entry.Value.Errors.Count > 0
				&& fields.Any(f => string.Equals(entry.Key, f, StringComparison.OrdinalIgnoreCase) || entry.Key.EndsWith("." + f, StringComparison.OrdinalIgnoreCase)));

		private static readonly System.Text.RegularExpressions.Regex LabelUrlQuery = new System.Text.RegularExpressions.Regex(
			@"([^\s,;]*/r/[^\s?#,;/]*)[?#].*?(?=[,;]\s*(?:[a-z][a-z0-9+.-]*://|[^\s,;]*/r/)|\s|$)",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

		/// <summary>
		/// The label codes typed or scanned into a round. Commas, semicolons and line breaks always separate codes. Spaces separate codes as
		/// well (the help text says so), except inside one code: pieces are joined until they reach a code's length, so "ABCDE 12345" (a code
		/// typed in groups, which <see cref="Resgrid.Services.ReadinessLabelService.NormalizeCode"/> accepts) stays one code while
		/// "ABCDE12345 FGHJK67890" is two. A full label URL is always one code.
		/// </summary>
		public static List<string> SplitLabelCodes(string text)
		{
			var codes = new List<string>();
			// A pasted label URL's query or fragment can hold commas; drop it before splitting (NormalizeCode would discard it anyway), up to the
			// next whitespace or the next label URL, so a URL stays one code and a list of URLs still splits.
			text = LabelUrlQuery.Replace(text ?? string.Empty, "$1");
			foreach (var segment in text.Split(new[] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
			{
				var pending = new List<string>(); var length = 0;
				foreach (var token in segment.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
				{
					var size = Resgrid.Services.ReadinessLabelService.NormalizeCode(token).Length;
					// A piece that would overrun a code starts the next one (the pieces so far are sent as typed and fail as an unknown code).
					if (pending.Count > 0 && length + size > Resgrid.Services.ReadinessLabelService.CodeLength) { codes.Add(string.Join(" ", pending)); pending.Clear(); length = 0; }
					pending.Add(token); length += size;
					if (length >= Resgrid.Services.ReadinessLabelService.CodeLength) { codes.Add(string.Join(" ", pending)); pending.Clear(); length = 0; }
				}
				if (pending.Count > 0) codes.Add(string.Join(" ", pending));
			}
			return codes;
		}

		/// <summary>
		/// The checkpoint management list: every active label first (read on its own, so retired history never pushes an active label out of
		/// the 2,000-row read), then the retired ones from the full read.
		/// </summary>
		public static List<ReadinessLabel> CheckpointList(IEnumerable<ReadinessLabel> active, IEnumerable<ReadinessLabel> withRetired)
		{
			var list = (active ?? Enumerable.Empty<ReadinessLabel>()).Where(l => l != null && !l.RetiredOn.HasValue).ToList();
			var shown = new HashSet<string>(list.Select(l => l.Id), StringComparer.OrdinalIgnoreCase);
			list.AddRange((withRetired ?? Enumerable.Empty<ReadinessLabel>()).Where(l => l != null && l.RetiredOn.HasValue && shown.Add(l.Id)));
			return list;
		}

		private async Task<List<SelectListItem>> MembersAsync()
		{
			var profiles = await _profiles.GetAllProfilesForDepartmentAsync(DepartmentId) ?? new Dictionary<string, UserProfile>();
			return ((await _departments.GetAllMembersForDepartmentAsync(DepartmentId)) ?? new List<DepartmentMember>())
				.Where(m => DepartmentMemberStateHelper.IsActiveMember(m, DepartmentId))
				.Select(m => new SelectListItem(profiles.TryGetValue(m.UserId, out var p) && p != null ? p.FullName.AsFirstNameLastName : m.UserId, m.UserId))
				.OrderBy(i => i.Text, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		/// <summary>
		/// The crew labels the start form offers for "watchers from a crew" (Shifts SM3); none while Shifts.Rotations is off. The picker is
		/// optional, so a failed rotation read offers no crews rather than failing the form.
		/// </summary>
		private async Task<List<string>> CrewsAsync()
		{
			try { return Resgrid.Model.Rotations.CrewAudience.Labels(await _rotations.GetCrewsAsync(DepartmentId, DateTime.UtcNow)); }
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Resgrid.Framework.Logging.LogException(ex, "Fire watch start: the crews could not be read; no crew picker is offered.");
				return new List<string>();
			}
		}

		private DepartmentTime Time => DepartmentTime.From(ViewData);

		/// <summary>
		/// The serialized Inventory assets a system row can link to, as "item — tag / serial". Empty when the member cannot view Inventory
		/// (the column is then hidden and an existing link is kept as it is). A linked asset that is no longer listed stays selectable.
		/// </summary>
		private async Task<List<SelectListItem>> AssetChoicesAsync(IEnumerable<string> linked)
		{
			var choices = new List<SelectListItem>();
			var actor = new InventoryActor { DepartmentId = DepartmentId, UserId = UserId, GrantToken = _grant.GrantToken };
			try
			{
				var assets = new List<InventoryAsset>();
				for (var page = 0; page < 20 && assets.Count < AssetChoiceLimit; page++)
				{
					var result = await _catalog.ListAsync<InventoryAsset>(actor, page);
					assets.AddRange(result.Items.Where(a => !a.IsDeleted));
					if (!result.HasMore) break;
				}
				assets = assets.Take(AssetChoiceLimit).ToList();
				var itemIds = assets.Select(a => a.ItemId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
				var items = itemIds.Count == 0 ? new Dictionary<string, InventoryItem>() : await _catalog.GetManyAsync<InventoryItem>(actor, itemIds) ?? new Dictionary<string, InventoryItem>();
				foreach (var asset in assets)
				{
					var content = ReadContent<InventoryAssetContent>(asset.Content);
					var item = asset.ItemId != null && items.TryGetValue(asset.ItemId, out var row) ? ReadContent<InventoryItemContent>(row?.Content)?.Name : null;
					var marks = string.Join(" / ", new[] { content?.AssetTag, content?.SerialNumber }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
					var text = string.Join(" — ", new[] { item, marks }.Where(s => !string.IsNullOrWhiteSpace(s)));
					choices.Add(new SelectListItem(string.IsNullOrWhiteSpace(text) ? asset.Id : text, asset.Id));
				}
			}
			catch (InventoryException) { return new List<SelectListItem>(); }
			if (choices.Count == 0) return choices;
			foreach (var id in (linked ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Where(s => choices.All(c => c.Value != s)))
				choices.Add(new SelectListItem(id, id));
			return choices.OrderBy(c => c.Text, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		private static T ReadContent<T>(string content) where T : class
		{
			if (string.IsNullOrWhiteSpace(content) || ProtectedDataEnvelope.HasEnvelopePrefix(content)) return null;
			try { return Newtonsoft.Json.JsonConvert.DeserializeObject<T>(content); } catch (Newtonsoft.Json.JsonException) { return null; }
		}

		// ---------------------------------------------------------------- board

		[HttpGet]
		public async Task<IActionResult> Index() => View("Index", new FireBoardView { Board = await _fire.BoardAsync(Actor), Mine = await _fire.MyWatchesAsync(Actor), Error = TempData[ErrorKey] as string });

		// ---------------------------------------------------------------- impairments

		[HttpGet]
		public async Task<IActionResult> Impairments(bool closed = false, int page = 0)
		{
			var rows = await _fire.ImpairmentsAsync(Actor, closed, page);
			return View("Impairments", new FireImpairmentListView { Rows = rows.Take(Resgrid.Services.FireProtectionService.PageSize).ToList(), HasMore = Resgrid.Services.FireProtectionService.HasNextPage(rows.Count, page), Closed = closed, Page = page, CanManage = await _fire.CanManageAsync(Actor) });
		}

		[HttpGet]
		public async Task<IActionResult> NewImpairment(bool emergency = false)
		{
			await _fire.RequireAccessAsync(Actor);
			if (!await _fire.CanManageAsync(Actor)) throw new FireProtectionException(403, "PermissionRequired");
			return View("EditImpairment", new FireImpairmentEditView
			{
				Input = new FireImpairmentInput { Kind = emergency ? FireImpairmentKind.Emergency : FireImpairmentKind.Planned, CoordinatorUserId = UserId, ThresholdHours = 10, StartNow = emergency,
					Systems = new List<FireImpairmentSystemInput> { new FireImpairmentSystemInput() } },
				Members = await MembersAsync(), Assets = await AssetChoicesAsync(null), IsNew = true, Error = TempData[ErrorKey] as string
			});
		}

		[HttpGet]
		public async Task<IActionResult> EditImpairment(string id)
		{
			var view = await _fire.ImpairmentAsync(Actor, id);
			if (!view.CanManage) throw new FireProtectionException(403, "PermissionRequired");
			var row = view.Impairment;
			return View("EditImpairment", new FireImpairmentEditView
			{
				Input = new FireImpairmentInput
				{
					Id = row.Id, Revision = row.Revision, Title = row.Title, Kind = (FireImpairmentKind)row.Kind, Area = row.Area, CoordinatorUserId = row.CoordinatorUserId, TagNumber = row.TagNumber,
					PlannedStartOn = Time.Local(row.PlannedStartOn), ExpectedRestoreOn = Time.Local(row.ExpectedRestoreOn), ThresholdHours = Math.Round(row.ThresholdMinutes / 60m, 2),
					Precautions = Enum.GetValues<FireImpairmentPrecautions>().Where(p => p != FireImpairmentPrecautions.None && (row.Precautions & (int)p) != 0).ToList(),
					Systems = view.Systems.Select(s => new FireImpairmentSystemInput { SystemType = (FireProtectionSystemType)s.SystemType, Label = s.Label, InventoryAssetId = s.InventoryAssetId, PoiId = s.PoiId }).ToList()
				},
				Members = await MembersAsync(), Assets = await AssetChoicesAsync(view.Systems.Select(s => s.InventoryAssetId)), IsNew = false, State = (FireImpairmentState)row.State,
				Error = TempData[ErrorKey] as string
			});
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveImpairment(FireImpairmentInput input)
		{
			if (input == null) throw new FireProtectionException(400, "InvalidInput");
			// An unparsable date or threshold binds as null, and null clears the saved value (or keeps the old threshold): refuse it instead.
			if (HasUnboundField(ModelState, nameof(FireImpairmentInput.PlannedStartOn), nameof(FireImpairmentInput.ExpectedRestoreOn), nameof(FireImpairmentInput.ThresholdHours)))
				throw new FireProtectionException(400, "InvalidInput");
			input.Systems = FireImpairmentSystemRows.Filled(input.Systems, i => Request.HasFormContentType ? Request.Form["Input.Systems[" + i + "].SystemType"].ToString() : null);
			input.PlannedStartOn = Time.ToUtc(input.PlannedStartOn); input.ExpectedRestoreOn = Time.ToUtc(input.ExpectedRestoreOn);
			var id = await _fire.SaveImpairmentAsync(Actor, input);
			return RedirectToAction("Impairment", new { id });
		}

		[HttpGet]
		public async Task<IActionResult> Impairment(string id) =>
			View("Impairment", new FireImpairmentDetailView { View = await _fire.ImpairmentAsync(Actor, id), WorkOrdersAvailable = _orders != null && await _fire.IsAvailableAsync(DepartmentId), Error = TempData[ErrorKey] as string });

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> ImpairmentCommand(string id, int revision, string command, bool tested = false, FireImpairmentMeasure measure = FireImpairmentMeasure.None)
		{
			switch (command)
			{
				case "authorize": await _fire.AuthorizeImpairmentAsync(Actor, id, revision); break;
				case "start": await _fire.StartImpairmentAsync(Actor, id, revision); break;
				case "suspend": await _fire.SuspendImpairmentAsync(Actor, id, revision); break;
				case "restore": await _fire.RestoreImpairmentAsync(Actor, id, revision, tested); break;
				case "cancel": await _fire.CancelImpairmentAsync(Actor, id, revision); break;
				case "measure":
					// A posted value that failed binding leaves the default (None): refuse it rather than clear the recorded measure.
					if (!ModelState.IsValid) throw new FireProtectionException(400, "InvalidInput");
					await _fire.SetMeasureAsync(Actor, id, revision, measure);
					break;
				default: throw new FireProtectionException(400, "InvalidInput");
			}
			return RedirectToAction("Impairment", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Notify(FireNotificationInput input)
		{
			if (input == null) throw new FireProtectionException(400, "InvalidInput");
			// An unparsable time binds as null, which the service records as "now": refuse it rather than log a time nobody entered.
			if (HasUnboundField(ModelState, nameof(FireNotificationInput.NotifiedOn))) throw new FireProtectionException(400, "InvalidInput");
			input.NotifiedOn = Time.ToUtc(input.NotifiedOn);
			await _fire.RecordNotificationAsync(Actor, input);
			return RedirectToAction("Impairment", new { id = input.ImpairmentId });
		}

		/// <summary>The repair behind an impairment as a Readiness Pro work order on the first impaired asset; linked both ways, closes nothing.</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> RepairWorkOrder(string id)
		{
			if (_orders == null) throw new FireProtectionException(503, "WorkOrdersUnavailable");
			var view = await _fire.ImpairmentAsync(Actor, id);
			if (!view.CanManage) throw new FireProtectionException(403, "PermissionRequired");
			if (!string.IsNullOrWhiteSpace(view.Impairment.WorkOrderId)) return RedirectToAction("Detail", "WorkOrders", new { id = view.Impairment.WorkOrderId });
			var actor = new ChecklistActor { DepartmentId = DepartmentId, UserId = UserId, GrantToken = _grant.GrantToken };
			// One request identity per impairment. If the link below failed after the order was created, the retry finds that order by the
			// identity and finishes the link; rebuilding the request would be refused once the impairment's title or systems changed.
			var requestId = RepairRequestId(DepartmentId, view.Impairment.Id);
			var orderId = await _orders.OrderIdForRequestAsync(actor, requestId);
			if (orderId == null)
			{
				var asset = view.Systems.Select(s => s.InventoryAssetId).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));
				var title = string.Format(_strings["RepairWorkOrderTitle"].Value, view.Impairment.Title);
				orderId = (await _orders.CreateAsync(actor, new WorkOrderInput
				{
					RequestId = requestId, Type = WorkOrderType.Corrective, Priority = WorkOrderPriority.High, InventoryAssetId = asset,
					Content = new WorkOrderContent { Title = title.Length > 200 ? title.Substring(0, 200) : title }
				})).Order.Id;
			}
			await _fire.LinkWorkOrderAsync(Actor, id, orderId);
			return RedirectToAction("Detail", "WorkOrders", new { id = orderId });
		}

		/// <summary>The repair work order's request id for an impairment: a GUID derived from the department and the impairment.</summary>
		public static string RepairRequestId(int departmentId, string impairmentId) =>
			new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("fire-impairment-repair:" + departmentId + ":" + impairmentId)).Take(16).ToArray()).ToString("D");

		// ---------------------------------------------------------------- watches

		[HttpGet]
		public async Task<IActionResult> Watches(bool closed = false, int page = 0)
		{
			var rows = await _fire.WatchesAsync(Actor, closed, page);
			return View("Watches", new FireWatchListView { Rows = rows.Take(Resgrid.Services.FireProtectionService.PageSize).ToList(), HasMore = Resgrid.Services.FireProtectionService.HasNextPage(rows.Count, page), Closed = closed, Page = page, CanManage = await _fire.CanManageAsync(Actor) });
		}

		[HttpGet]
		public async Task<IActionResult> NewWatch(FireWatchSource source = FireWatchSource.Standalone, string permitId = null, string impairmentId = null, int? callId = null)
		{
			await _fire.RequireAccessAsync(Actor);
			if (!await _fire.CanManageAsync(Actor)) throw new FireProtectionException(403, "PermissionRequired");
			var types = await _fire.WatchTypesAsync(Actor, false);
			var input = new FireWatchStartInput { RequestId = Guid.NewGuid().ToString("D"), Source = source, RmsPermitId = permitId, FireImpairmentId = impairmentId, CallId = callId };
			string context = null;
			if (source == FireWatchSource.Impairment && !string.IsNullOrWhiteSpace(impairmentId))
			{
				var impairment = (await _fire.ImpairmentAsync(Actor, impairmentId)).Impairment;
				input.Title = string.Format(_strings["ImpairmentWatchTitle"].Value, impairment.Title); input.Area = impairment.Area; context = impairment.Title;
				input.FireWatchTypeId = types.FirstOrDefault(t => t.Kind == (int)FireWatchKind.Impairment)?.Id;
			}
			if (source == FireWatchSource.Permit && !string.IsNullOrWhiteSpace(permitId))
			{
				var aggregate = await _permits.GetAsync(DepartmentId, UserId, permitId);
				var permit = aggregate?.Permit;
				if (permit != null)
				{
					input.Title = string.Format(_strings["PermitWatchTitle"].Value, permit.PermitNumber); input.Area = permit.WorkArea; input.OperatorUserId = permit.OperatorUserId; context = permit.PermitNumber;
					input.StartedOn = Time.Local(permit.WorkCompletedOn);
					// The permit type's default only when it is still an active choice (it can be deactivated after it was saved).
					var preferred = aggregate.Type?.FireWatchTypeId;
					input.FireWatchTypeId = types.Any(t => string.Equals(t.Id, preferred, StringComparison.OrdinalIgnoreCase)) ? preferred
						: types.FirstOrDefault(t => t.Kind == (int)FireWatchKind.PostHotWork)?.Id;
				}
			}
			if (source == FireWatchSource.Call && callId.HasValue) { input.Title = string.Format(_strings["CallWatchTitle"].Value, callId.Value); context = callId.Value.ToString(); }
			return View("StartWatch", new FireWatchStartView
			{
				Input = input, Types = types, Members = await MembersAsync(), Crews = await CrewsAsync(), Context = context,
				CheckpointLabels = await _labels.ListAsync(DepartmentId, ReadinessLabelTarget.FireWatchCheckpoint), Error = TempData[ErrorKey] as string
			});
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> StartWatch(FireWatchStartInput input, string checkpointNamesText)
		{
			if (input == null) throw new FireProtectionException(400, "InvalidInput");
			// An unparsable start binds as null, which starts the watch clock now: refuse it rather than start from a time nobody entered.
			if (HasUnboundField(ModelState, nameof(FireWatchStartInput.StartedOn))) throw new FireProtectionException(400, "InvalidInput");
			input.StartedOn = Time.ToUtc(input.StartedOn);
			input.CheckpointNames = (checkpointNamesText ?? string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
			var id = await _fire.StartWatchAsync(Actor, input);
			return RedirectToAction("Watch", new { id });
		}

		[HttpGet]
		public async Task<IActionResult> Watch(string id) =>
			View("Watch", new FireWatchDetailView { View = await _fire.WatchAsync(Actor, id), Members = await MembersAsync(), Error = TempData[ErrorKey] as string });

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> WatchCommand(string id, int revision, string command, string userId)
		{
			switch (command)
			{
				case "accept": await _fire.AcceptWatchAsync(Actor, id); break;
				case "assign": await _fire.AssignWatcherAsync(Actor, id, userId); break;
				case "handover": await _fire.HandOverAsync(Actor, id, userId); break;
				case "close": await _fire.CloseWatchAsync(Actor, id, revision); break;
				case "cancel": await _fire.CancelWatchAsync(Actor, id, revision); break;
				default: throw new FireProtectionException(400, "InvalidInput");
			}
			return RedirectToAction("Watch", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Round(FireWatchRoundInput input, string labelCodesText)
		{
			if (input == null) throw new FireProtectionException(400, "InvalidInput");
			input.LabelCodes = SplitLabelCodes(labelCodesText);
			if (input.LabelCodes.Count > 0) input.Method = FireWatchRoundMethod.Scan;
			input.RecordedOffline = false; input.DeviceRecordedOn = null;
			await _fire.RecordRoundAsync(Actor, input);
			return RedirectToAction("Watch", new { id = input.WatchId });
		}

		// ---------------------------------------------------------------- watch types and checkpoint labels

		[HttpGet]
		public async Task<IActionResult> WatchTypes() =>
			View("WatchTypes", new FireWatchTypesView { Types = await _fire.WatchTypesAsync(Actor, true), CanManage = await _fire.CanManageAsync(Actor), Error = TempData[ErrorKey] as string });

		[HttpGet]
		public async Task<IActionResult> EditWatchType(string id = null)
		{
			var types = await _fire.WatchTypesAsync(Actor, true);
			if (!await _fire.CanManageAsync(Actor)) throw new FireProtectionException(403, "PermissionRequired");
			var row = id == null ? null : types.FirstOrDefault(t => t.Id == id) ?? throw new FireProtectionException(404, "WatchTypeNotFound");
			var input = row == null ? new FireWatchTypeInput() : new FireWatchTypeInput
			{
				Id = row.Id, Name = row.Name, Kind = (FireWatchKind)row.Kind, MinimumMinutes = row.MinimumMinutes, MonitoringMinutes = row.MonitoringMinutes, RoundIntervalMinutes = row.RoundIntervalMinutes,
				GraceMinutes = row.GraceMinutes, StepMinutes = row.StepMinutes, SupervisorUserId = row.SupervisorUserId, SupervisorRoleId = row.SupervisorRoleId, LeadUserId = row.LeadUserId,
				LeadGroupId = row.LeadGroupId, PageGroupId = row.PageGroupId, RequireScan = row.RequireScan, IsActive = row.IsActive
			};
			return View("EditWatchType", new FireWatchTypeEditView
			{
				Input = input, Members = await MembersAsync(),
				Roles = ((await _roles.GetRolesForDepartmentAsync(DepartmentId)) ?? new List<PersonnelRole>()).Select(r => new SelectListItem(r.Name, r.PersonnelRoleId.ToString())).ToList(),
				Groups = ((await _groups.GetAllGroupsForDepartmentAsync(DepartmentId)) ?? new List<DepartmentGroup>()).Select(g => new SelectListItem(g.Name, g.DepartmentGroupId.ToString())).ToList(),
				Error = TempData[ErrorKey] as string
			});
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveWatchType(FireWatchTypeInput input)
		{
			// Every field on this form binds when it is well formed (a blank optional role or group binds as null, without an error). A value
			// that failed binding leaves null or the default instead: a mangled role id would clear the saved role and a blank number would
			// save the input's default, so the save is refused rather than applied.
			if (input == null || !ModelState.IsValid) throw new FireProtectionException(400, "InvalidInput");
			await _fire.SaveWatchTypeAsync(Actor, input);
			return RedirectToAction("WatchTypes");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> AddPresets()
		{
			await _fire.AddPresetWatchTypesAsync(Actor);
			return RedirectToAction("WatchTypes");
		}

		[HttpGet]
		public async Task<IActionResult> Checkpoints()
		{
			await _fire.RequireAccessAsync(Actor);
			return View("Checkpoints", new FireCheckpointLabelsView
			{
				Labels = CheckpointList(await _labels.ListAsync(DepartmentId, ReadinessLabelTarget.FireWatchCheckpoint, null, false),
					await _labels.ListAsync(DepartmentId, ReadinessLabelTarget.FireWatchCheckpoint, null, true)),
				CanManage = await _labels.CanManageAsync(DepartmentId, UserId, ReadinessLabelTarget.FireWatchCheckpoint), Error = TempData[ErrorKey] as string
			});
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> CreateCheckpoint(string caption)
		{
			await _fire.RequireAccessAsync(Actor);
			await _labels.CreateAsync(DepartmentId, UserId, ReadinessLabelTarget.FireWatchCheckpoint, null, caption);
			return RedirectToAction("Checkpoints");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> RetireCheckpoint(string id)
		{
			await _labels.RetireAsync(DepartmentId, UserId, id);
			return RedirectToAction("Checkpoints");
		}
	}
}
