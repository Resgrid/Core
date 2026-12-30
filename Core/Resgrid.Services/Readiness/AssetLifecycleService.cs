using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Inventories;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Services
{
	/// <summary>
	/// Industrial ERT G6 RDY4-WE (Readiness Pro): asset classes over inventory items, service requirements, per-asset confirmation (never
	/// inferred), append-only service events with the computed next due, the due list, route mode and the contractor CSV import. Assets are
	/// read through the inventory catalog under the actor's own inventory rights.
	/// </summary>
	public sealed class AssetLifecycleService : IAssetLifecycleService
	{
		public const int AssetLimit = 2000;
		/// <summary>Assets per class that an export or report reads (the equipment register, the ERT report's equipment figures).</summary>
		public const int ExportAssetLimit = 20000;
		public const int ImportLimit = 5000;
		/// <summary>Inventory pages read per item (500 raw rows each).</summary>
		private const int AssetPages = 100;
		private readonly IReadinessRowRepository _rows;
		private readonly IReadinessAccessService _access;
		private readonly IWorkOrderAuthorizationService _authorization;
		private readonly IInventoryCatalogService _catalog;
		private readonly IInventoryAuthorizationService _inventory;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IDomainEventOutboxService _outbox;
		private readonly IUserProfileService _profiles;
		private readonly Lazy<IWorkOrdersService> _orders;
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentsService _departments;
		/// <summary>The inventory rows themselves: the due sweep runs with no member, so it checks an asset still exists here, not through the catalog.</summary>
		private readonly IInventoryStore _inventoryStore;
		private readonly TimeProvider _clock;

		public AssetLifecycleService(IReadinessRowRepository rows, IReadinessAccessService access, IWorkOrderAuthorizationService authorization, IInventoryCatalogService catalog,
			IInventoryAuthorizationService inventory, IUnitOfWork uow, IAuditLogsRepository audit, IDomainEventOutboxService outbox, IUserProfileService profiles,
			Lazy<IWorkOrdersService> orders, IFeatureToggleService flags, IDepartmentsService departments, IInventoryStore inventoryStore, TimeProvider clock = null)
		{
			_rows = rows; _access = access; _authorization = authorization; _catalog = catalog; _inventory = inventory; _uow = uow; _audit = audit; _outbox = outbox;
			_profiles = profiles; _orders = orders; _flags = flags; _departments = departments; _inventoryStore = inventoryStore; _clock = clock ?? TimeProvider.System;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		// Requirement dates (anchor, last service, next due) are calendar dates in the department's time zone, stored at midnight with no
		// zone; service events keep the UTC instant. "Today" for due and overdue is the department's date.
		private async Task<string> ZoneAsync(int departmentId) => (await _departments.GetDepartmentByIdAsync(departmentId, false))?.TimeZone;

		private static DateTime LocalDate(DateTime utc, string zone)
		{
			if (string.IsNullOrWhiteSpace(zone)) return utc.Date;
			try { return DateTimeHelpers.GetLocalDateTime(utc, zone).Date; } catch (Exception) { return utc.Date; }
		}

		private static DateTime LocalToUtc(DateTime local, string zone)
		{
			if (string.IsNullOrWhiteSpace(zone)) return DateTime.SpecifyKind(local, DateTimeKind.Utc);
			try { return DateTime.SpecifyKind(DateTimeHelpers.ConvertToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone, true), DateTimeKind.Utc); }
			catch (Exception) { return DateTime.SpecifyKind(local, DateTimeKind.Utc); }
		}

		private async Task<DateTime> TodayAsync(int departmentId) => LocalDate(Now, await ZoneAsync(departmentId));
		private static InventoryActor Inventory(ChecklistActor actor) => new InventoryActor { DepartmentId = actor.DepartmentId, UserId = actor.UserId, GrantToken = actor.GrantToken };

		// ---------------------------------------------------------------- access

		private async Task RequireReadAsync(ChecklistActor actor)
		{
			await _authorization.RequireMemberAsync(actor);
			if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.MaintenanceWorkOrders, actor.DepartmentId))?.IsEnabled != true) throw new WorkOrderException(404, "MaintenanceUnavailable");
		}

		private async Task RequireManageAsync(ChecklistActor actor)
		{
			await RequireReadAsync(actor);
			if (!await _access.CanUseMaintenanceAsync(actor.DepartmentId)) throw new WorkOrderException(402, "ReadinessProRequired");
			if (!await _authorization.CanManageAsync(actor, null)) throw new WorkOrderException(403, "PermissionRequired");
		}

		/// <summary>Recording service: Readiness Pro, and either Manage work orders or Adjust inventory (a member who keeps the equipment).</summary>
		private async Task RequireRecordAsync(ChecklistActor actor)
		{
			await RequireReadAsync(actor);
			if (!await _access.CanUseMaintenanceAsync(actor.DepartmentId)) throw new WorkOrderException(402, "ReadinessProRequired");
			if (await _authorization.CanManageAsync(actor, null)) return;
			try { await _inventory.RequireAsync(Inventory(actor), true, PermissionTypes.AdjustInventory); }
			catch (InventoryException) { throw new WorkOrderException(403, "PermissionRequired"); }
		}

		private async Task<T> WriteAsync<T>(int departmentId, Func<List<long>, Task<T>> command)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Asset lifecycle commands own their transaction.");
			var events = new List<long>(); T result;
			try { await _uow.CreateOrGetConnectionAsync(CancellationToken.None); await _rows.LockDepartmentAsync(departmentId); result = await command(events); _uow.CommitChanges(); }
			catch { _uow.DiscardChanges(); throw; }
			if (events.Count > 0) { try { await _outbox.DispatchAfterCommitAsync(events); } catch (Exception ex) { Framework.Logging.LogException(ex); } }
			return result;
		}

		private Task AuditAsync(ChecklistActor actor, AuditLogTypes type, string objectId, object data) => _audit.InsertAsync(new AuditLog
		{
			DepartmentId = actor.DepartmentId, ObjectDepartmentId = actor.DepartmentId, UserId = actor.UserId, ObjectId = objectId, LogType = (int)type, LoggedOn = Now,
			Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName
		}, CancellationToken.None);

		private async Task EventAsync(List<long> events, int departmentId, WorkflowTriggerEventType trigger, string aggregateId, object payload)
		{
			var entry = await _outbox.EnqueueAsync(departmentId, AssetLifecycleWorkflowPayload.Producer, new DomainEventEnvelope
			{
				EventName = trigger.ToString(), AggregateType = "AssetRequirementState", AggregateId = aggregateId, AggregateVersion = 1, Trigger = trigger, OccurredOn = Now, Payload = payload
			});
			if (entry != null) events.Add(entry.DomainEventOutboxId);
		}

		/// <summary>The repository caps one page at 5000 rows; requirement states and service events can exceed that, so read every page.</summary>
		private const int RowPage = 5000;

		private async Task<List<T>> AllAsync<T>(int departmentId, object filter) where T : ReadinessRow
		{
			var all = new List<T>();
			for (var skip = 0; ; skip += RowPage)
			{
				var page = await _rows.ListAsync<T>(departmentId, filter, skip, RowPage);
				all.AddRange(page);
				if (page.Count < RowPage) return all;
			}
		}

		/// <summary>A service date RecordAsync accepts: no more than a day ahead, no more than 30 years back (the import validates the same).</summary>
		private bool PerformedOnInRange(DateTime performed) => performed <= Now.AddDays(1) && performed >= Now.AddYears(-30);

		private static bool IsSuccessful(AssetServiceResult result) => result is AssetServiceResult.Pass or AssetServiceResult.Serviced or AssetServiceResult.Replaced or AssetServiceResult.Relocated;

		/// <summary>A stable id derived from a source string (as WorkOrdersService derives its maintenance request ids).</summary>
		private static string Identity(string source) => new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source)).Take(16).ToArray()).ToString("D");

		/// <summary>One contractor row: the same asset, requirement, time and result recorded by an earlier import.</summary>
		private static (string, string, DateTime, int) ImportKey(string assetId, string requirementId, DateTime performedOn, int result) => (assetId, requirementId, performedOn, result);

		private static string Text(string value, int max, bool required = false)
		{
			var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
			if (trimmed == null && required) throw new WorkOrderException(400, "InvalidInput");
			if (trimmed != null && trimmed.Length > max) throw new WorkOrderException(400, "TextTooLong");
			return trimmed;
		}

		// ---------------------------------------------------------------- assets through inventory

		private async Task<(List<AssetRow> Rows, bool Truncated)> AssetsAsync(ChecklistActor actor, AssetClass @class, string locationId = null, int limit = AssetLimit)
		{
			var rows = new List<AssetRow>(); var truncated = false;
			var items = new Dictionary<string, string>(); var locations = new Dictionary<string, string>();
			foreach (var itemId in @class.ItemIds())
			{
				try
				{
					var item = await _catalog.GetAsync<InventoryItem>(Inventory(actor), itemId);
					items[itemId] = Read<InventoryItemContent>(item?.Content)?.Name ?? itemId;
				}
				catch (InventoryException) { items[itemId] = itemId; }
				// Inventory pages hold 500 raw rows before the actor's rights filter them, so the page budget can run out on rows this actor
				// cannot see. Running out with pages left is an incomplete read, never a complete one.
				var exhausted = true;
				for (var page = 0; page < AssetPages; page++)
				{
					InventoryPage<InventoryAsset> assets;
					// The inventory store filters assets by item only; "at one location" is the asset's current location.
					try { assets = await _catalog.QueryAsync<InventoryAsset>(Inventory(actor), new InventoryQuery { ItemId = itemId }, page); }
					catch (InventoryException ex) { throw new WorkOrderException(ex.StatusCode, ex.StatusCode == 403 ? "InventoryPermissionRequired" : "InventoryOperationFailed"); }
					foreach (var asset in assets.Items.Where(a => !a.IsDeleted && a.ItemId == itemId && (string.IsNullOrWhiteSpace(locationId) || a.CurrentLocationId == locationId)))
					{
						if (rows.Count >= limit) { truncated = true; break; }
						var content = Read<InventoryAssetContent>(asset.Content);
						string locationName = null;
						if (!string.IsNullOrWhiteSpace(asset.CurrentLocationId) && !locations.TryGetValue(asset.CurrentLocationId, out locationName))
						{
							try { locationName = Read<InventoryLabel>((await _catalog.GetAsync<InventoryLocation>(Inventory(actor), asset.CurrentLocationId))?.Content)?.Name; }
							catch (InventoryException) { locationName = null; }
							locations[asset.CurrentLocationId] = locationName;
						}
						rows.Add(new AssetRow { AssetId = asset.Id, ItemId = itemId, ItemName = items[itemId], Tag = content?.AssetTag, Serial = content?.SerialNumber, LocationId = asset.CurrentLocationId, LocationName = locationName, Status = asset.Status });
					}
					if (truncated || !assets.HasMore) { exhausted = false; break; }
				}
				if (exhausted) truncated = true;
				if (truncated) break;
			}
			return (rows.OrderBy(r => r.LocationName ?? "~", StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.Tag ?? r.Serial ?? r.AssetId, StringComparer.CurrentCultureIgnoreCase).ToList(), truncated);
		}

		private static T Read<T>(string content) where T : class
		{
			if (string.IsNullOrWhiteSpace(content) || ProtectedDataEnvelope.HasEnvelopePrefix(content)) return null;
			try { return JsonConvert.DeserializeObject<T>(content); } catch (JsonException) { return null; }
		}

		// ---------------------------------------------------------------- classes and requirements

		public async Task<List<AssetClass>> ClassesAsync(ChecklistActor actor)
		{
			await RequireReadAsync(actor);
			// Every page of classes: a class past a first page would drop out of the due list, the report and the widget, which would then
			// present the rest as complete.
			return (await AllAsync<AssetClass>(actor.DepartmentId, new { IsDeleted = false })).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		private async Task<AssetClass> ClassRowAsync(int departmentId, string id)
		{
			var row = await _rows.GetAsync<AssetClass>(departmentId, id);
			return row == null || row.IsDeleted ? throw new WorkOrderException(404, "AssetClassNotFound") : row;
		}

		public Task<AssetClassView> ClassAsync(ChecklistActor actor, string id) => ClassViewAsync(actor, id, AssetLimit);

		/// <summary>The class page reads up to <see cref="AssetLimit"/> assets; the register and reports read up to <see cref="ExportAssetLimit"/>.</summary>
		private async Task<AssetClassView> ClassViewAsync(ChecklistActor actor, string id, int assetLimit)
		{
			await RequireReadAsync(actor);
			var row = await ClassRowAsync(actor.DepartmentId, id);
			// Every page of requirements: one past a first page would raise no due rows and the class would read as complete.
			var requirements = await AllAsync<AssetServiceRequirement>(actor.DepartmentId, new { AssetClassId = id, IsDeleted = false });
			var (assets, truncated) = await AssetsAsync(actor, row, null, assetLimit);
			var states = (await AllAsync<AssetRequirementState>(actor.DepartmentId, new { AssetClassId = id })).ToDictionary(s => (s.AssetId, s.RequirementId));
			var now = await TodayAsync(actor.DepartmentId); var due = new List<AssetDueRow>();
			foreach (var asset in assets)
				foreach (var requirement in requirements.Where(r => r.IsActive))
				{
					states.TryGetValue((asset.AssetId, requirement.Id), out var state);
					due.Add(new AssetDueRow { Asset = asset, Requirement = requirement, State = state, Status = AssetDue.Status(requirement, state, now) });
				}
			// The page offers only the commands the service accepts: management needs Readiness Pro as well as the permission, and recording
			// (contractor import, routes) needs its own rights, which Adjust inventory grants without management.
			return new AssetClassView
			{
				Class = row, Requirements = requirements, Assets = assets, Due = due, Truncated = truncated, CanManage = await CanManageAsync(actor), CanRecord = await CanRecordAsync(actor)
			};
		}

		private static (string Name, List<string> Items) ClassFields(AssetClassInput input)
		{
			if (input == null || !Enum.IsDefined(input.Kind)) throw new WorkOrderException(400, "InvalidInput");
			var name = Text(input.Name, 200, true);
			var items = (input.ItemIds ?? new List<string>()).Where(i => Guid.TryParseExact(i, "D", out _)).Distinct().ToList();
			if (items.Count > 50) throw new WorkOrderException(400, "InvalidInput");
			return (name, items);
		}

		private static (string Name, string Code) RequirementFields(AssetRequirementInput input)
		{
			if (input == null || !Enum.IsDefined(input.IntervalUnit) || !Enum.IsDefined(input.Basis) || !Enum.IsDefined(input.Performer) || input.Interval is < 1 or > 400 || input.LeadDays is < 0 or > 365)
				throw new WorkOrderException(400, "InvalidInput");
			return (Text(input.Name, 200, true), Text(input.Code, 32)?.ToLowerInvariant());
		}

		public async Task<string> SaveClassAsync(ChecklistActor actor, AssetClassInput input)
		{
			var (name, items) = ClassFields(input);
			await RequireManageAsync(actor);
			return await WriteAsync(actor.DepartmentId, events => WriteClassAsync(actor, input, name, items));
		}

		/// <summary>The class row and its audit; runs inside the caller's write (SaveClassAsync or a preset).</summary>
		private async Task<string> WriteClassAsync(ChecklistActor actor, AssetClassInput input, string name, List<string> items)
		{
			var created = string.IsNullOrWhiteSpace(input.Id);
			var row = created ? new AssetClass { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = Now, CreatedBy = actor.UserId } : await ClassRowAsync(actor.DepartmentId, input.Id);
			row.Name = name; row.Kind = (int)input.Kind; row.ItemIdsJson = JsonConvert.SerializeObject(items); row.IsActive = input.IsActive; row.UpdatedOn = Now;
			if (created) await _rows.InsertAsync(row); else await _rows.UpdateAsync(row);
			await AuditAsync(actor, AuditLogTypes.AssetLifecycleChanged, row.Id, new { Action = created ? "ClassCreated" : "ClassUpdated", row.Id, row.Name, row.Kind, Items = items, row.IsActive });
			return row.Id;
		}

		public async Task<string> SaveRequirementAsync(ChecklistActor actor, AssetRequirementInput input)
		{
			var (name, code) = RequirementFields(input);
			await RequireManageAsync(actor);
			return await WriteAsync(actor.DepartmentId, events => WriteRequirementAsync(actor, input, name, code));
		}

		/// <summary>The requirement row, the next due of every confirmed asset and the audit; runs inside the caller's write.</summary>
		private async Task<string> WriteRequirementAsync(ChecklistActor actor, AssetRequirementInput input, string name, string code)
		{
			await ClassRowAsync(actor.DepartmentId, input.AssetClassId);
			var created = string.IsNullOrWhiteSpace(input.Id);
			var row = created ? new AssetServiceRequirement { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = Now, CreatedBy = actor.UserId, AssetClassId = input.AssetClassId }
				: await _rows.GetAsync<AssetServiceRequirement>(actor.DepartmentId, input.Id) ?? throw new WorkOrderException(404, "RequirementNotFound");
			if (row.AssetClassId != input.AssetClassId) throw new WorkOrderException(400, "InvalidInput");
			if (code != null && (await AllAsync<AssetServiceRequirement>(actor.DepartmentId, new { AssetClassId = input.AssetClassId, IsDeleted = false })).Any(r => r.Id != row.Id && r.Code == code))
				throw new WorkOrderException(409, "RequirementCodeTaken");
			row.Name = name; row.Code = code; row.IntervalUnit = (int)input.IntervalUnit; row.Interval = input.Interval; row.Basis = (int)input.Basis; row.Performer = (int)input.Performer;
			row.LeadDays = input.LeadDays; row.IsActive = input.IsActive; row.UpdatedOn = Now;
			if (created) await _rows.InsertAsync(row); else await _rows.UpdateAsync(row);
			// An interval change moves every confirmed asset's next due.
			foreach (var state in await AllAsync<AssetRequirementState>(actor.DepartmentId, new { RequirementId = row.Id }))
			{
				var next = AssetDue.Next(row, state);
				if (next != state.NextDueOn) { state.NextDueOn = next; state.UpdatedOn = Now; await _rows.UpdateAsync(state); }
			}
			await AuditAsync(actor, AuditLogTypes.AssetLifecycleChanged, row.Id, new { Action = created ? "RequirementCreated" : "RequirementUpdated", row.Id, row.AssetClassId, row.Name, row.Code, row.IntervalUnit, row.Interval, row.Basis, row.Performer, row.LeadDays, row.IsActive });
			return row.Id;
		}

		public async Task<string> AddPresetAsync(ChecklistActor actor, AssetClassKind kind, List<string> itemIds)
		{
			var preset = AssetClassPresets.All().FirstOrDefault(p => p.Kind == kind) ?? throw new WorkOrderException(400, "InvalidInput");
			var classInput = new AssetClassInput { Name = StarterLists.Text(preset.Name), Kind = kind, ItemIds = itemIds ?? new List<string>() };
			var (name, items) = ClassFields(classInput);
			var requirements = preset.Requirements.Select(r => new AssetRequirementInput
			{
				Name = StarterLists.Text(r.Name), Code = r.Code, IntervalUnit = (AssetIntervalUnit)r.IntervalUnit, Interval = r.Interval, Basis = (AssetDueBasis)r.Basis, Performer = (AssetServicePerformer)r.Performer, LeadDays = r.LeadDays
			}).Select(r => (Input: r, Fields: RequirementFields(r))).ToList();
			await RequireManageAsync(actor);
			// The class, every preset requirement and their audits commit together: a failed requirement write leaves no half-made class for a
			// retry to duplicate.
			return await WriteAsync(actor.DepartmentId, async events =>
			{
				var id = await WriteClassAsync(actor, classInput, name, items);
				foreach (var (input, fields) in requirements)
				{
					input.AssetClassId = id;
					await WriteRequirementAsync(actor, input, fields.Name, fields.Code);
				}
				return id;
			});
		}

		// ---------------------------------------------------------------- confirm (never inferred)

		public async Task<int> ConfirmAsync(ChecklistActor actor, AssetConfirmInput input)
		{
			if (input?.AssetIds == null || input.AssetIds.Count is 0 or > AssetLimit) throw new WorkOrderException(400, "InvalidInput");
			if (input.AnchorOn > Now.AddDays(1) || input.LastServiceOn > Now.AddDays(1)) throw new WorkOrderException(400, "FutureTime");
			await RequireManageAsync(actor);
			var requirement = await _rows.GetAsync<AssetServiceRequirement>(actor.DepartmentId, input.RequirementId);
			if (requirement == null || requirement.IsDeleted) throw new WorkOrderException(404, "RequirementNotFound");
			var @class = await ClassRowAsync(actor.DepartmentId, requirement.AssetClassId);
			var (assets, _) = await AssetsAsync(actor, @class);
			var known = assets.ToDictionary(a => a.AssetId);
			var ids = input.AssetIds.Distinct().ToList();
			if (ids.Any(a => !known.ContainsKey(a))) throw new WorkOrderException(400, "AssetNotInClass");
			return await WriteAsync(actor.DepartmentId, async events =>
			{
				// The requirement read under the department lock: a concurrent interval change must not be overwritten with the old interval.
				var current = await _rows.GetAsync<AssetServiceRequirement>(actor.DepartmentId, requirement.Id);
				if (current == null || current.IsDeleted) throw new WorkOrderException(404, "RequirementNotFound");
				requirement = current;
				// The class read under the lock too: an item removed from it since the asset list was read takes its assets out of the class.
				var items = (await ClassRowAsync(actor.DepartmentId, requirement.AssetClassId)).ItemIds();
				if (ids.Any(a => !items.Contains(known[a].ItemId))) throw new WorkOrderException(400, "AssetNotInClass");
				var states = (await AllAsync<AssetRequirementState>(actor.DepartmentId, new { RequirementId = requirement.Id })).ToDictionary(s => s.AssetId);
				foreach (var assetId in ids)
				{
					var created = !states.TryGetValue(assetId, out var state);
					state ??= new AssetRequirementState { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = Now, CreatedBy = actor.UserId, AssetId = assetId, ItemId = known[assetId].ItemId, AssetClassId = @class.Id, RequirementId = requirement.Id };
					state.Applies = input.Applies; state.ConfirmedBy = actor.UserId; state.ConfirmedOn = Now;
					if (input.AnchorOn.HasValue) state.AnchorOn = input.AnchorOn.Value.Date;
					if (input.LastServiceOn.HasValue && (!state.LastServiceOn.HasValue || input.LastServiceOn > state.LastServiceOn)) state.LastServiceOn = input.LastServiceOn.Value.Date;
					state.NextDueOn = AssetDue.Next(requirement, state); state.UpdatedOn = Now;
					if (created) await _rows.InsertAsync(state); else await _rows.UpdateAsync(state);
				}
				await AuditAsync(actor, AuditLogTypes.AssetLifecycleChanged, requirement.Id, new { Action = input.Applies ? "Confirmed" : "MarkedNotApplicable", RequirementId = requirement.Id, Assets = ids.Count, input.AnchorOn, input.LastServiceOn });
				return ids.Count;
			});
		}

		// ---------------------------------------------------------------- service events

		public async Task<AssetLifecycleView> AssetAsync(ChecklistActor actor, string assetId)
		{
			await RequireReadAsync(actor);
			var classes = await AllAsync<AssetClass>(actor.DepartmentId, new { IsDeleted = false });
			InventoryAsset asset;
			try { asset = await _catalog.GetAsync<InventoryAsset>(Inventory(actor), assetId); }
			catch (InventoryException ex) { throw new WorkOrderException(ex.StatusCode == 403 ? 403 : 404, ex.StatusCode == 403 ? "InventoryPermissionRequired" : "AssetNotFound"); }
			if (asset == null) throw new WorkOrderException(404, "AssetNotFound");
			// Two classes can hold the same item (DueAsync lists both), so the asset carries the requirements of every class that holds it.
			var matching = classes.Where(c => c.ItemIds().Contains(asset.ItemId)).ToList();
			var content = Read<InventoryAssetContent>(asset.Content);
			var view = new AssetLifecycleView
			{
				Asset = new AssetRow { AssetId = asset.Id, ItemId = asset.ItemId, Tag = content?.AssetTag, Serial = content?.SerialNumber, LocationId = asset.CurrentLocationId, Status = asset.Status },
				// Newest first across the whole history, then the display limit: the repository pages by creation, so a first page alone
				// would leave out the latest recordings once an asset has more than 2000.
				History = (await AllAsync<AssetServiceEvent>(actor.DepartmentId, new { AssetId = assetId })).OrderByDescending(e => e.PerformedOn).ThenByDescending(e => e.CreatedOn).Take(2000).ToList(),
				CanManage = await CanManageAsync(actor),
				// A reader without the recording rights (or without Readiness Pro) sees the history, not a form every submission of which fails.
				CanRecord = await CanRecordAsync(actor)
			};
			if (matching.Count > 0)
			{
				var states = (await AllAsync<AssetRequirementState>(actor.DepartmentId, new { AssetId = assetId })).ToDictionary(s => s.RequirementId);
				var today = await TodayAsync(actor.DepartmentId);
				foreach (var @class in matching)
					foreach (var requirement in await AllAsync<AssetServiceRequirement>(actor.DepartmentId, new { AssetClassId = @class.Id, IsDeleted = false }))
					{
						states.TryGetValue(requirement.Id, out var state);
						view.Requirements.Add(new AssetDueRow { Asset = view.Asset, Requirement = requirement, State = state, Status = AssetDue.Status(requirement, state, today) });
					}
			}
			// History keeps the name of the requirement each event recorded, also once the asset has left that class or the requirement was
			// removed (its row stays); an id that no longer resolves is shown as the id rather than an empty cell.
			foreach (var row in view.Requirements) view.RequirementNames[row.Requirement.Id] = row.Requirement.Name;
			foreach (var requirementId in view.History.Select(e => e.RequirementId).Where(r => !string.IsNullOrWhiteSpace(r) && !view.RequirementNames.ContainsKey(r)).Distinct().ToList())
				view.RequirementNames[requirementId] = (await _rows.GetAsync<AssetServiceRequirement>(actor.DepartmentId, requirementId))?.Name ?? requirementId;
			var profiles = await _profiles.GetAllProfilesForDepartmentAsync(actor.DepartmentId) ?? new Dictionary<string, UserProfile>();
			foreach (var user in view.History.Select(h => h.PerformedByUserId).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct())
				view.Names[user] = profiles.TryGetValue(user, out var profile) && profile != null ? profile.FullName.AsFirstNameLastName : user;
			return view;
		}

		/// <summary>A validated service recording: everything RecordAsync checks and reads before its write.</summary>
		private sealed class ServiceRecording
		{
			public InventoryAsset Asset { get; set; }
			public AssetServiceRequirement Requirement { get; set; }
			public AssetServiceResult Result { get; set; }
			public DateTime Performed { get; set; }
			public DateTime ServiceDate { get; set; }
			public string Vendor { get; set; }
			public string Technician { get; set; }
			public string Tag { get; set; }
			public AssetServiceSource Source { get; set; }
			public string RouteRunId { get; set; }
			public string ImportBatchId { get; set; }
			public string WorkOrderId { get; set; }
			/// <summary>The event id: derived from the form's request id (a retry finds the stored event) or new.</summary>
			public string EventId { get; set; }
			public bool Replayable { get; set; }
			/// <summary>The form named the time (a blank time is "now", which a retry cannot repeat, so it is not compared).</summary>
			public bool PerformedGiven { get; set; }
		}

		/// <summary>
		/// A stored event is the same recording as a resubmission of its form: asset, requirement, result, time (when given) and the vendor,
		/// technician and tag as stored. The request id names one recording, so other content under it is a different recording.
		/// </summary>
		private static bool SameRecording(AssetServiceEvent stored, string assetId, string requirementId, AssetServiceResult result, DateTime? performedOn, string vendor, string technician, string tag) =>
			string.Equals(stored.AssetId, assetId, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(stored.RequirementId ?? string.Empty, requirementId ?? string.Empty, StringComparison.OrdinalIgnoreCase)
			&& stored.Result == (int)result
			&& (!performedOn.HasValue || Math.Abs((stored.PerformedOn - performedOn.Value).TotalSeconds) < 1)
			&& string.Equals(stored.Vendor ?? string.Empty, vendor ?? string.Empty, StringComparison.Ordinal)
			&& string.Equals(stored.Technician ?? string.Empty, technician ?? string.Empty, StringComparison.Ordinal)
			&& string.Equals(stored.TagNumber ?? string.Empty, tag ?? string.Empty, StringComparison.Ordinal);

		private static bool SameRecording(AssetServiceEvent stored, ServiceRecording recording) =>
			SameRecording(stored, recording.Asset.Id, recording.Requirement?.Id, recording.Result, recording.PerformedGiven ? recording.Performed : (DateTime?)null, recording.Vendor, recording.Technician, recording.Tag);

		public async Task<AssetServiceEvent> RecordAsync(ChecklistActor actor, AssetServiceInput input, AssetServiceSource source = AssetServiceSource.Manual, string routeRunId = null, string importBatchId = null)
		{
			var recording = await PrepareRecordingAsync(actor, input, source, routeRunId, importBatchId);
			return await WriteAsync(actor.DepartmentId, events => AppendRecordingAsync(actor, recording, events));
		}

		private async Task<ServiceRecording> PrepareRecordingAsync(ChecklistActor actor, AssetServiceInput input, AssetServiceSource source, string routeRunId, string importBatchId)
		{
			if (input == null || !Enum.IsDefined(input.Result) || !Guid.TryParseExact(input.AssetId, "D", out _)) throw new WorkOrderException(400, "InvalidInput");
			var vendor = Text(input.Vendor, 200); var technician = Text(input.Technician, 200); var tag = Text(input.TagNumber, 64);
			var performed = input.PerformedOn ?? Now;
			if (!PerformedOnInRange(performed)) throw new WorkOrderException(400, "PerformedOnInvalid");
			await RequireRecordAsync(actor);
			var serviceDate = LocalDate(performed, await ZoneAsync(actor.DepartmentId));
			InventoryAsset asset;
			try { asset = await _catalog.GetAsync<InventoryAsset>(Inventory(actor), input.AssetId); }
			catch (InventoryException ex) { throw new WorkOrderException(ex.StatusCode == 403 ? 403 : 404, ex.StatusCode == 403 ? "InventoryPermissionRequired" : "AssetNotFound"); }
			if (asset == null || asset.IsDeleted) throw new WorkOrderException(404, "AssetNotFound");
			AssetServiceRequirement requirement = null;
			if (!string.IsNullOrWhiteSpace(input.RequirementId))
			{
				requirement = await _rows.GetAsync<AssetServiceRequirement>(actor.DepartmentId, input.RequirementId);
				if (requirement == null || requirement.IsDeleted) throw new WorkOrderException(404, "RequirementNotFound");
				var @class = await ClassRowAsync(actor.DepartmentId, requirement.AssetClassId);
				if (!@class.ItemIds().Contains(asset.ItemId)) throw new WorkOrderException(400, "AssetNotInClass");
			}
			var failing = input.Result is AssetServiceResult.Fail or AssetServiceResult.Missing;
			// A resubmitted or retried form (the same request id) is one recording: one service event and one corrective order. The order commits
			// in its own transaction before the event, so a retry after a failed event write reuses it (same request id and content) instead of
			// opening a second order.
			var requestId = Guid.TryParse(input.RequestId, out var request) ? request.ToString("D") : null;
			var eventId = requestId == null ? Guid.NewGuid().ToString("D") : Identity("asset-service-event:" + actor.DepartmentId + ":" + requestId);
			var stored = requestId == null ? null : await _rows.GetAsync<AssetServiceEvent>(actor.DepartmentId, eventId);
			// The same form posted again with other content (a Pass saved, then Fail chosen on the page still showing that form) is a different
			// recording: refuse it before a corrective order is opened, instead of answering with the stored Pass.
			if (stored != null && !SameRecording(stored, asset.Id, requirement?.Id, input.Result, input.PerformedOn, vendor, technician, tag))
				throw new WorkOrderException(409, "RecordingChanged");
			string workOrderId = stored?.WorkOrderId;
			if (stored == null && failing && input.CreateWorkOrder && source != AssetServiceSource.CsvImport)
			{
				// The corrective work order first, so the append-only service event can carry its id.
				try
				{
					var title = (requirement?.Name ?? "Service") + ": " + input.Result + (string.IsNullOrWhiteSpace(tag) ? "" : " (" + tag + ")");
					var order = await _orders.Value.CreateAsync(actor, new WorkOrderInput
					{
						RequestId = requestId == null ? Guid.NewGuid().ToString("D") : Identity("asset-service-order:" + actor.DepartmentId + ":" + requestId),
						Type = WorkOrderType.Corrective, Priority = WorkOrderPriority.High, InventoryAssetId = asset.Id,
						Content = new WorkOrderContent { Title = title.Length > 200 ? title.Substring(0, 200) : title }
					});
					workOrderId = order?.Order?.Id;
				}
				catch (WorkOrderException ex) { Framework.Logging.LogError($"Asset service work order not created for department {actor.DepartmentId}: {ex.Code}."); }
			}
			return new ServiceRecording
			{
				Asset = asset, Requirement = requirement, Result = input.Result, Performed = performed, ServiceDate = serviceDate, Vendor = vendor, Technician = technician, Tag = tag,
				Source = source, RouteRunId = routeRunId, ImportBatchId = importBatchId, WorkOrderId = workOrderId, EventId = eventId, Replayable = requestId != null,
				PerformedGiven = input.PerformedOn.HasValue
			};
		}

		/// <summary>The service event, the requirement state and the failure event; runs inside the caller's write (RecordAsync or a route).</summary>
		private async Task<AssetServiceEvent> AppendRecordingAsync(ChecklistActor actor, ServiceRecording recording, List<long> events)
		{
			var asset = recording.Asset; var requirement = recording.Requirement; var result = recording.Result;
			// A retry of a recording that already committed (same request id) returns it unchanged; other content under that id is refused.
			if (recording.Replayable && await _rows.GetAsync<AssetServiceEvent>(actor.DepartmentId, recording.EventId) is { } replayed)
				return SameRecording(replayed, recording) ? replayed : throw new WorkOrderException(409, "RecordingChanged");
			if (requirement != null)
			{
				// The requirement read under the department lock: a concurrent interval change must not be overwritten with the old interval.
				requirement = await _rows.GetAsync<AssetServiceRequirement>(actor.DepartmentId, requirement.Id);
				if (requirement == null || requirement.IsDeleted) throw new WorkOrderException(404, "RequirementNotFound");
				// And the class: the asset's item may have been removed from it after the prepare step checked membership.
				if (!(await ClassRowAsync(actor.DepartmentId, requirement.AssetClassId)).ItemIds().Contains(asset.ItemId)) throw new WorkOrderException(400, "AssetNotInClass");
			}
			var record = new AssetServiceEvent
			{
				Id = recording.EventId ?? Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = Now, CreatedBy = actor.UserId, AssetId = asset.Id, ItemId = asset.ItemId,
				AssetClassId = requirement?.AssetClassId, RequirementId = requirement?.Id, PerformedOn = recording.Performed, Result = (int)result, PerformedByUserId = actor.UserId,
				Vendor = recording.Vendor, Technician = recording.Technician, TagNumber = recording.Tag, Source = (int)recording.Source, RouteRunId = recording.RouteRunId,
				ImportBatchId = recording.ImportBatchId, WorkOrderId = recording.WorkOrderId
			};
			if (requirement != null)
			{
				var state = (await _rows.ListAsync<AssetRequirementState>(actor.DepartmentId, new { AssetId = asset.Id, RequirementId = requirement.Id })).FirstOrDefault();
				// The state is created with the first event, so without a state there is no history to compare with.
				var history = state == null ? new List<AssetServiceEvent>() : await AllAsync<AssetServiceEvent>(actor.DepartmentId, new { AssetId = asset.Id, RequirementId = requirement.Id });
				// A contractor row an earlier import already recorded (a retried or repeated file) is not recorded twice.
				if (recording.Source == AssetServiceSource.CsvImport)
				{
					var key = ImportKey(asset.Id, requirement.Id, recording.Performed, (int)result);
					var imported = history.FirstOrDefault(e => e.Source == (int)AssetServiceSource.CsvImport && ImportKey(e.AssetId, e.RequirementId, e.PerformedOn, e.Result) == key);
					if (imported != null) return imported;
				}
				// An older event (a late contractor import) joins the history without replacing the current result or applicability.
				var latest = !history.Any(e => e.PerformedOn > recording.Performed);
				await _rows.InsertAsync(record);
				// A service event records what happened; it confirms the requirement for this asset unless it was not applicable (a tag shows it applies).
				if (state == null)
				{
					state = new AssetRequirementState { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = Now, CreatedBy = actor.UserId, AssetId = asset.Id, ItemId = asset.ItemId, AssetClassId = requirement.AssetClassId, RequirementId = requirement.Id,
						Applies = result != AssetServiceResult.NotApplicable, ConfirmedBy = actor.UserId, ConfirmedOn = Now };
					await _rows.InsertAsync(state);
				}
				else if (latest)
				{
					// Not applicable turns the requirement off for the asset; a later successful service shows it applies again.
					if (result == AssetServiceResult.NotApplicable) state.Applies = false;
					else if (IsSuccessful(result)) state.Applies = true;
				}
				if (IsSuccessful(result) && (!state.LastServiceOn.HasValue || recording.ServiceDate >= state.LastServiceOn))
					state.LastServiceOn = recording.ServiceDate;
				if (latest) state.LastResult = (int)result;
				state.NextDueOn = AssetDue.Next(requirement, state); state.UpdatedOn = Now;
				await _rows.UpdateAsync(state);
				if (latest && result is AssetServiceResult.Fail or AssetServiceResult.Missing)
					await EventAsync(events, actor.DepartmentId, WorkflowTriggerEventType.AssetServiceFailed, state.Id, Payload(state, requirement, result));
			}
			else await _rows.InsertAsync(record);
			await AuditAsync(actor, AuditLogTypes.AssetServiceRecorded, asset.Id, new { record.Id, record.AssetId, record.RequirementId, record.Result, record.PerformedOn, record.Vendor, record.Technician, record.TagNumber, record.Source, record.RouteRunId, record.ImportBatchId, record.WorkOrderId });
			return record;
		}

		private static object Payload(AssetRequirementState state, AssetServiceRequirement requirement, AssetServiceResult? result) => new
		{
			StateId = state.Id, state.AssetId, state.ItemId, ClassId = state.AssetClassId, RequirementId = requirement.Id, RequirementCode = requirement.Code,
			Result = (int?)result, DueOn = state.NextDueOn, LastServiceOn = state.LastServiceOn, Performer = requirement.Performer
		};

		public async Task<List<AssetDueRow>> DueAsync(ChecklistActor actor, string classId = null, bool includeOk = false) =>
			(await DueRowsAsync(actor, classId, includeOk, AssetLimit)).Rows;

		public async Task<(List<AssetDueRow> Rows, bool Complete)> DueReportAsync(ChecklistActor actor)
		{
			var (rows, truncated) = await DueRowsAsync(actor, null, false, ExportAssetLimit);
			return (rows, !truncated);
		}

		public async Task<(List<AssetDueRow> Rows, bool Complete)> DueListAsync(ChecklistActor actor)
		{
			// The landing page keeps the class page's asset limit; it reports a partial read so "nothing due" is only said after a complete one.
			var (rows, truncated) = await DueRowsAsync(actor, null, false, AssetLimit);
			return (rows, !truncated);
		}

		private async Task<(List<AssetDueRow> Rows, bool Truncated)> DueRowsAsync(ChecklistActor actor, string classId, bool includeOk, int assetLimit)
		{
			await RequireReadAsync(actor);
			var classes = string.IsNullOrWhiteSpace(classId) ? await ClassesAsync(actor) : new List<AssetClass> { await ClassRowAsync(actor.DepartmentId, classId) };
			var rows = new List<AssetDueRow>(); var truncated = false;
			foreach (var @class in classes.Where(c => c.IsActive))
			{
				var view = await ClassViewAsync(actor, @class.Id, assetLimit);
				truncated |= view.Truncated;
				// Unconfirmed requirements (Unknown) are never due: nothing is inferred (REQ-G6-01).
				rows.AddRange(view.Due.Where(d => includeOk ? d.Status != AssetDueStatus.Unknown : d.Status is AssetDueStatus.DueSoon or AssetDueStatus.Overdue or AssetDueStatus.Failed));
			}
			return (rows.OrderByDescending(r => r.Status == AssetDueStatus.Failed).ThenByDescending(r => r.Status == AssetDueStatus.Overdue).ThenBy(r => r.State?.NextDueOn ?? DateTime.MaxValue).ToList(), truncated);
		}

		// ---------------------------------------------------------------- route mode

		public async Task<string> StartRouteAsync(ChecklistActor actor, string classId, string requirementId, string locationId)
		{
			await RequireRecordAsync(actor);
			var @class = await ClassRowAsync(actor.DepartmentId, classId);
			var requirement = await _rows.GetAsync<AssetServiceRequirement>(actor.DepartmentId, requirementId);
			if (requirement == null || requirement.IsDeleted || requirement.AssetClassId != classId) throw new WorkOrderException(404, "RequirementNotFound");
			// Blank is the "All locations" choice; any other value must be a location id, never silently widened to every location.
			string location = null;
			if (!string.IsNullOrWhiteSpace(locationId))
				location = Guid.TryParseExact(locationId.Trim(), "D", out var parsed) ? parsed.ToString("D") : throw new WorkOrderException(400, "InvalidInput");
			var (assets, truncated) = await AssetsAsync(actor, @class, location);
			// A route the page cannot show whole could never be completed from a complete read: refuse it and let a smaller location be chosen.
			// (A partial read cannot say the location has no assets either.)
			if (truncated) throw new WorkOrderException(409, "RouteTooLarge");
			if (assets.Count == 0) throw new WorkOrderException(409, "RouteHasNoAssets");
			return await WriteAsync(actor.DepartmentId, async events =>
			{
				var run = new AssetRouteRun { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = Now, CreatedBy = actor.UserId, AssetClassId = classId, RequirementId = requirementId, LocationId = location, Assets = assets.Count, UpdatedOn = Now };
				await _rows.InsertAsync(run);
				await AuditAsync(actor, AuditLogTypes.AssetServiceRecorded, run.Id, new { Action = "RouteStarted", run.Id, run.AssetClassId, run.RequirementId, run.LocationId, run.Assets });
				return run.Id;
			});
		}

		public async Task<AssetRouteView> RouteAsync(ChecklistActor actor, string runId)
		{
			await RequireReadAsync(actor);
			var run = await _rows.GetAsync<AssetRouteRun>(actor.DepartmentId, runId) ?? throw new WorkOrderException(404, "RouteNotFound");
			var @class = await ClassRowAsync(actor.DepartmentId, run.AssetClassId);
			var requirement = await _rows.GetAsync<AssetServiceRequirement>(actor.DepartmentId, run.RequirementId);
			var (assets, truncated) = await AssetsAsync(actor, @class, run.LocationId);
			var states = (await AllAsync<AssetRequirementState>(actor.DepartmentId, new { RequirementId = run.RequirementId })).ToDictionary(s => s.AssetId);
			var events = await AllAsync<AssetServiceEvent>(actor.DepartmentId, new { RouteRunId = runId });
			var recorded = events.Select(e => e.AssetId).ToHashSet();
			var today = await TodayAsync(actor.DepartmentId);
			var view = new AssetRouteView
			{
				Run = run, Class = @class, Requirement = requirement, RecordedAssetIds = recorded,
				// A route is live: its assets are the ones at the location now plus the ones it already recorded, and its progress counts the same set.
				Total = run.CompletedOn.HasValue ? run.Assets : RouteTotal(assets, recorded),
				CanRecord = await CanRecordAsync(actor),
				// An open route whose location grew past what one page reads is shown as partial and cannot be completed from it.
				Truncated = !run.CompletedOn.HasValue && truncated
			};
			foreach (var recording in events.OrderBy(e => e.CreatedOn)) view.Results[recording.AssetId] = (AssetServiceResult)recording.Result;
			// A completed route shows what it recorded: its own assets, in recording order, wherever they are now (one that moved away still shows,
			// one that moved in since does not). An open route shows the location's assets to walk.
			var rows = run.CompletedOn.HasValue ? await RecordedAssetsAsync(actor, assets, events) : assets;
			view.Assets = rows.Select(a => { states.TryGetValue(a.AssetId, out var s); return new AssetDueRow { Asset = a, Requirement = requirement, State = s, Status = AssetDue.Status(requirement, s, today) }; }).ToList();
			return view;
		}

		/// <summary>The assets a route recorded, in recording order; one no longer at the route's location is read from inventory on its own.</summary>
		private async Task<List<AssetRow>> RecordedAssetsAsync(ChecklistActor actor, List<AssetRow> atLocation, List<AssetServiceEvent> events)
		{
			var known = atLocation.ToDictionary(a => a.AssetId, StringComparer.OrdinalIgnoreCase);
			var rows = new List<AssetRow>();
			foreach (var assetId in events.OrderBy(e => e.CreatedOn).Select(e => e.AssetId).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				if (!known.TryGetValue(assetId, out var row))
				{
					InventoryAsset asset = null;
					try { asset = await _catalog.GetAsync<InventoryAsset>(Inventory(actor), assetId); }
					catch (InventoryException) { asset = null; }
					var content = Read<InventoryAssetContent>(asset?.Content);
					row = new AssetRow { AssetId = assetId, ItemId = asset?.ItemId, Tag = content?.AssetTag, Serial = content?.SerialNumber, LocationId = asset?.CurrentLocationId, Status = asset?.Status ?? 0 };
				}
				rows.Add(row);
			}
			return rows;
		}

		private static int RouteTotal(IEnumerable<AssetRow> assets, IEnumerable<string> recorded) => assets.Select(a => a.AssetId).Concat(recorded).Distinct(StringComparer.OrdinalIgnoreCase).Count();

		/// <summary>Whether the member may record service (route results, completing a route): the page hides commands the service would refuse.</summary>
		private async Task<bool> CanRecordAsync(ChecklistActor actor)
		{
			try { await RequireRecordAsync(actor); return true; }
			catch (WorkOrderException ex) when (ex.StatusCode is 402 or 403) { return false; }
		}

		/// <summary>Whether the member may manage classes and requirements: Readiness Pro and Manage work orders, the gate every change applies.</summary>
		public async Task<bool> CanManageAsync(ChecklistActor actor)
		{
			try { await RequireManageAsync(actor); return true; }
			catch (WorkOrderException ex) when (ex.StatusCode is 402 or 403) { return false; }
		}

		public async Task RecordRouteAsync(ChecklistActor actor, string runId, string assetId, AssetServiceResult result)
		{
			var run = await _rows.GetAsync<AssetRouteRun>(actor.DepartmentId, runId) ?? throw new WorkOrderException(404, "RouteNotFound");
			if (run.CompletedOn.HasValue) throw new WorkOrderException(409, "RouteCompleted");
			var recording = await PrepareRecordingAsync(actor, new AssetServiceInput { AssetId = assetId, RequirementId = run.RequirementId, Result = result }, AssetServiceSource.Route, runId, null);
			if (recording.Requirement == null || recording.Requirement.AssetClassId != run.AssetClassId) throw new WorkOrderException(400, "AssetNotInClass");
			// A route at one location walks only the assets there (an empty location is every location).
			if (!string.IsNullOrWhiteSpace(run.LocationId) && !string.Equals(recording.Asset.CurrentLocationId, run.LocationId, StringComparison.OrdinalIgnoreCase))
				throw new WorkOrderException(400, "AssetNotOnRoute");
			// The duplicate check, the service event and the progress count commit together under the department lock.
			await WriteAsync(actor.DepartmentId, async events =>
			{
				var current = await _rows.GetAsync<AssetRouteRun>(actor.DepartmentId, runId) ?? throw new WorkOrderException(404, "RouteNotFound");
				if (current.CompletedOn.HasValue) throw new WorkOrderException(409, "RouteCompleted");
				if ((await _rows.ListAsync<AssetServiceEvent>(actor.DepartmentId, new { RouteRunId = runId, AssetId = recording.Asset.Id })).Count > 0) return false;
				await AppendRecordingAsync(actor, recording, events);
				current.Recorded++; if (result == AssetServiceResult.Fail) current.Failed++; if (result == AssetServiceResult.Missing) current.Missing++; current.UpdatedOn = Now;
				// An asset that moved onto the route's location after it started is part of the (live) route, so the count grows with it.
				if (current.Assets < current.Recorded) current.Assets = current.Recorded;
				await _rows.UpdateAsync(current);
				return true;
			});
		}

		public async Task CompleteRouteAsync(ChecklistActor actor, string runId)
		{
			await RequireRecordAsync(actor);
			var started = await _rows.GetAsync<AssetRouteRun>(actor.DepartmentId, runId) ?? throw new WorkOrderException(404, "RouteNotFound");
			var (assets, truncated) = started.CompletedOn.HasValue ? (new List<AssetRow>(), false) : await AssetsAsync(actor, await ClassRowAsync(actor.DepartmentId, started.AssetClassId), started.LocationId);
			// The final total is frozen from this read, so a partial one would close the route with assets it never saw.
			if (truncated) throw new WorkOrderException(409, "RouteTooLarge");
			await WriteAsync(actor.DepartmentId, async events =>
			{
				var run = await _rows.GetAsync<AssetRouteRun>(actor.DepartmentId, runId) ?? throw new WorkOrderException(404, "RouteNotFound");
				if (run.CompletedOn.HasValue) return true;
				// The class as it is under the lock: an item removed from it since the inventory read takes its unrecorded assets out of the route.
				var @class = await _rows.GetAsync<AssetClass>(actor.DepartmentId, run.AssetClassId);
				var items = @class == null || @class.IsDeleted ? new HashSet<string>() : @class.ItemIds().ToHashSet(StringComparer.OrdinalIgnoreCase);
				// The completed route keeps the live set it ended with: the assets at the location now and every asset it recorded.
				run.Assets = RouteTotal(assets.Where(a => items.Contains(a.ItemId ?? string.Empty)), (await AllAsync<AssetServiceEvent>(actor.DepartmentId, new { RouteRunId = runId })).Select(e => e.AssetId));
				run.CompletedOn = Now; run.UpdatedOn = Now;
				await _rows.UpdateAsync(run);
				await AuditAsync(actor, AuditLogTypes.AssetServiceRecorded, run.Id, new { Action = "RouteCompleted", run.Id, run.Assets, run.Recorded, run.Failed, run.Missing });
				return true;
			});
		}

		// ---------------------------------------------------------------- contractor CSV and register

		public static List<string> SplitCsvLine(string line)
		{
			var values = new List<string>(); var current = new System.Text.StringBuilder(); var quoted = false;
			for (var i = 0; i < line.Length; i++)
			{
				var c = line[i];
				if (quoted) { if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; } else if (c == '"') quoted = false; else current.Append(c); }
				else if (c == '"') quoted = true;
				else if (c == ',') { values.Add(current.ToString().Trim()); current.Clear(); }
				else current.Append(c);
			}
			values.Add(current.ToString().Trim());
			return values;
		}

		/// <summary>One logical CSV record: the physical line it starts on, its cells, and whether a quoted field was still open at the end of the text.</summary>
		public sealed class CsvRecord
		{
			public int Line { get; set; }
			public List<string> Cells { get; set; } = new List<string>();
			public bool Unterminated { get; set; }
			/// <summary>A quote where a field cannot have one (inside an unquoted value, or text after a closing quote): the cells cannot be trusted.</summary>
			public bool Malformed { get; set; }
		}

		/// <summary>
		/// The records of a CSV text: a line break inside a quoted field belongs to that field (a vendor name over two lines is one row), and a
		/// quote left open at the end marks the last record unterminated instead of silently ending it. A quote may only open a field (after
		/// optional spaces) and a closing quote may only be followed by spaces and the delimiter: <c>P"01"</c> or <c>"P0"1</c> marks the
		/// record malformed instead of reading as <c>P01</c>. Doubled quotes inside a quoted field are a quote. Blank lines are skipped.
		/// </summary>
		public static List<CsvRecord> ParseCsvRecords(string csv)
		{
			var records = new List<CsvRecord>();
			var text = (csv ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
			var cells = new List<string>(); var current = new System.Text.StringBuilder(); var quoted = false; var line = 1; var start = 1; var raw = new System.Text.StringBuilder();
			// closed: this field's quoted part has ended (only spaces and the delimiter may follow); malformed: the record broke the quoting rules.
			var closed = false; var malformed = false;
			void EndField() { cells.Add(current.ToString().Trim()); current.Clear(); closed = false; }
			void EndRecord(bool unterminated)
			{
				EndField();
				if (!string.IsNullOrWhiteSpace(raw.ToString())) records.Add(new CsvRecord { Line = start, Cells = cells, Unterminated = unterminated, Malformed = malformed && !unterminated });
				cells = new List<string>(); raw.Clear(); malformed = false;
			}
			for (var i = 0; i < text.Length; i++)
			{
				var c = text[i];
				if (c == '\n') line++;
				if (quoted)
				{
					raw.Append(c);
					if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { current.Append('"'); raw.Append('"'); i++; }
					else if (c == '"') { quoted = false; closed = true; }
					else current.Append(c);
					continue;
				}
				if (c == '\n') { EndRecord(false); start = line; continue; }
				raw.Append(c);
				if (c == ',') EndField();
				else if (c == '"')
				{
					// A quote opens a field only before any of its text; anywhere else it is misplaced.
					if (!closed && string.IsNullOrWhiteSpace(current.ToString())) { current.Clear(); quoted = true; }
					else malformed = true;
				}
				else if (closed) { if (!char.IsWhiteSpace(c)) malformed = true; }
				else current.Append(c);
			}
			if (quoted || raw.Length > 0 || cells.Count > 0) EndRecord(quoted);
			return records;
		}

		/// <summary>
		/// The contractor's annual service list (REQ-G6-02): a header row naming asset (tag or serial), service (a requirement code), date,
		/// result, vendor, technician and tag; dates in ISO (yyyy-mm-dd). A dry run validates every row; commit writes the valid rows as service
		/// events from one import batch. Results accepted: pass, fail, serviced, replaced, missing (or blank = serviced).
		/// </summary>
		public Task<AssetImportResult> ImportAsync(ChecklistActor actor, string classId, string csv, bool commit) => ImportCoreAsync(actor, classId, csv, commit, null);

		public Task<AssetImportResult> CommitImportAsync(ChecklistActor actor, string classId, string csv, string previewDigest) =>
			ImportCoreAsync(actor, classId, csv, true, previewDigest ?? string.Empty);

		/// <summary>
		/// A preview's identity: the text (line endings and surrounding whitespace normalised, as a textarea posts it back) and the asset and
		/// requirement each row resolved to. The same text resolving to another asset (a tag moved) or requirement (a code reassigned) differs.
		/// </summary>
		public static string ImportPreviewDigest(string csv, IEnumerable<AssetImportRow> rows)
		{
			if (string.IsNullOrWhiteSpace(csv)) return null;
			var text = new System.Text.StringBuilder(csv.Replace("\r\n", "\n").Replace('\r', '\n').Trim());
			// Rows by position, not physical line: a textarea that drops a leading blank line moves every line number but not the rows.
			var position = 0;
			foreach (var row in rows ?? Enumerable.Empty<AssetImportRow>()) text.Append('\n').Append(position++).Append('|').Append(row.AssetId).Append('|').Append(row.RequirementId);
			return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
		}

		/// <summary>Whether a contractor's asset key (tag or serial) names an asset with this content.</summary>
		private static bool IdentifiesAsset(string key, InventoryAssetContent content)
		{
			var trimmed = key?.Trim();
			return !string.IsNullOrEmpty(trimmed) && content != null
				&& (string.Equals(content.AssetTag?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase) || string.Equals(content.SerialNumber?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
		}

		/// <param name="expectedDigest">Null for an unbound call (a preview, or a commit without one); otherwise the preview the commit must match.</param>
		private async Task<AssetImportResult> ImportCoreAsync(ChecklistActor actor, string classId, string csv, bool commit, string expectedDigest)
		{
			if (string.IsNullOrWhiteSpace(csv) || csv.Length > 2_000_000) throw new WorkOrderException(400, "ImportEmpty");
			await RequireRecordAsync(actor);
			var @class = await ClassRowAsync(actor.DepartmentId, classId);
			var requirements = (await AllAsync<AssetServiceRequirement>(actor.DepartmentId, new { AssetClassId = classId, IsDeleted = false })).Where(r => !string.IsNullOrWhiteSpace(r.Code)).ToDictionary(r => r.Code, StringComparer.OrdinalIgnoreCase);
			var zone = await ZoneAsync(actor.DepartmentId);
			// Tags and serials are matched against the class's whole inventory: a lookup over part of it could miss a second asset with the same
			// tag and record the contractor's row against the wrong one, so an inventory past the export limit is refused instead.
			var (assets, assetsTruncated) = await AssetsAsync(actor, @class, null, ExportAssetLimit);
			if (assetsTruncated) throw new WorkOrderException(409, "ImportInventoryTooLarge");
			var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var asset in assets)
				foreach (var key in new[] { asset.Tag, asset.Serial }.Where(k => !string.IsNullOrWhiteSpace(k)))
					byKey[key.Trim()] = byKey.ContainsKey(key.Trim()) && byKey[key.Trim()] != asset.AssetId ? "" : asset.AssetId;
			// Logical records, not physical lines: a quoted field can hold a line break, and an open quote is an error, not a shortened row.
			var records = ParseCsvRecords(csv);
			if (records.Count == 0) throw new WorkOrderException(400, "ImportEmpty");
			// Every data row is validated and reported; a longer list is refused rather than silently cut to its first rows.
			if (records.Count - 1 > ImportLimit) throw new WorkOrderException(400, "ImportTooManyRows");
			if (records[0].Unterminated || records[0].Malformed) throw new WorkOrderException(400, "ImportHeaderInvalid");
			var header = records[0].Cells.Select(h => h.Trim().ToLowerInvariant()).ToList();
			int Col(params string[] names) => header.FindIndex(h => names.Contains(h));
			int cAsset = Col("asset", "asset tag", "serial", "serial number"), cService = Col("service", "requirement", "code"), cDate = Col("date", "performed", "performed on", "service date"),
				cResult = Col("result", "status"), cVendor = Col("vendor", "company"), cTech = Col("technician", "tech", "licence", "license"), cTag = Col("tag number", "service tag", "tag no");
			// A bare "tag" column names the asset when no other column does; beside an asset column it is the contractor's service tag (the
			// documented header), so its value is kept on the event instead of being ignored.
			var cBareTag = Col("tag");
			if (cAsset < 0) cAsset = cBareTag;
			else if (cTag < 0) cTag = cBareTag;
			if (cAsset < 0 || cService < 0 || cDate < 0) throw new WorkOrderException(400, "ImportHeaderInvalid");
			var result = new AssetImportResult { BatchId = Guid.NewGuid().ToString("D") };
			// Rows an earlier import recorded (a retry after a failed commit, or the same file twice) and repeats inside this file are shown and
			// left out, so a retry records only what is missing.
			var recorded = (await AllAsync<AssetServiceEvent>(actor.DepartmentId, new { AssetClassId = classId, Source = (int)AssetServiceSource.CsvImport }))
				.Select(e => ImportKey(e.AssetId, e.RequirementId, e.PerformedOn, e.Result)).ToHashSet();
			foreach (var record in records.Skip(1))
			{
				var cells = record.Cells;
				string Cell(int c) => c >= 0 && c < cells.Count ? cells[c] : null;
				var row = new AssetImportRow { Line = record.Line, AssetKey = Cell(cAsset), RequirementCode = Cell(cService), Vendor = Cell(cVendor), Technician = Cell(cTech), TagNumber = Cell(cTag) };
				// A quote still open at the end of the file: the row's fields cannot be trusted, so it is reported and never committed.
				if (record.Unterminated) { row.Error = "CsvUnterminated"; result.Rows.Add(row); continue; }
				// A misplaced quote (P"01", "P0"1): the cell would read as another value (P01) and could name a real asset, so the row is refused.
				if (record.Malformed) { row.Error = "CsvMalformed"; result.Rows.Add(row); continue; }
				// The contractor's dates are the department's dates (a date alone is that day's midnight), stored as the UTC instant.
				if (DateTime.TryParseExact(Cell(cDate), new[] { "yyyy-MM-dd", "yyyy/MM/dd", "yyyy-MM-ddTHH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) row.PerformedOn = LocalToUtc(date, zone);
				var text = (Cell(cResult) ?? "").Trim().ToLowerInvariant();
				row.Result = text switch { "" or "serviced" or "ok" => AssetServiceResult.Serviced, "pass" or "passed" => AssetServiceResult.Pass, "fail" or "failed" => AssetServiceResult.Fail, "replaced" => AssetServiceResult.Replaced, "missing" => AssetServiceResult.Missing, _ => null };
				if (string.IsNullOrWhiteSpace(row.AssetKey) || !byKey.TryGetValue(row.AssetKey.Trim(), out var assetId)) row.Error = "AssetNotFound";
				else if (assetId == "") row.Error = "AssetAmbiguous";
				else row.AssetId = assetId;
				if (row.Error == null && (string.IsNullOrWhiteSpace(row.RequirementCode) || !requirements.TryGetValue(row.RequirementCode.Trim(), out var requirement))) row.Error = "RequirementNotFound";
				else if (row.Error == null) row.RequirementId = requirements[row.RequirementCode.Trim()].Id;
				// The same date bounds as RecordAsync, so the preview never reports a row the commit would refuse.
				if (row.Error == null && (!row.PerformedOn.HasValue || !PerformedOnInRange(row.PerformedOn.Value))) row.Error = "PerformedOnInvalid";
				if (row.Error == null && !row.Result.HasValue) row.Error = "ResultInvalid";
				if (row.Error == null && ((row.Vendor?.Length ?? 0) > 200 || (row.Technician?.Length ?? 0) > 200 || (row.TagNumber?.Length ?? 0) > 64)) row.Error = "TextTooLong";
				if (row.Error == null && !recorded.Add(ImportKey(row.AssetId, row.RequirementId, row.PerformedOn.Value, (int)row.Result.Value))) row.Error = "AlreadyRecorded";
				result.Rows.Add(row);
			}
			result.Digest = ImportPreviewDigest(csv, result.Rows);
			if (!commit) return result;
			// A commit bound to a preview writes nothing when the rows no longer resolve as previewed; the caller shows this new preview.
			if (expectedDigest != null && !string.Equals(expectedDigest, result.Digest, StringComparison.Ordinal)) { result.PreviewChanged = true; return result; }
			foreach (var row in result.Rows.Where(r => r.Error == null).ToList())
			{
				var recording = await PrepareRecordingAsync(actor, new AssetServiceInput { AssetId = row.AssetId, RequirementId = row.RequirementId, PerformedOn = row.PerformedOn, Result = row.Result.Value, Vendor = row.Vendor, Technician = row.Technician, TagNumber = row.TagNumber },
					AssetServiceSource.CsvImport, null, result.BatchId);
				// The asset as read now must still carry the tag or serial the row named: one moved to another asset since the digest check is
				// not written against the asset it used to name.
				if (!IdentifiesAsset(row.AssetKey, Read<InventoryAssetContent>(recording.Asset.Content))) { row.Error = "AssetChanged"; continue; }
				var stored = await WriteAsync(actor.DepartmentId, events => AppendRecordingAsync(actor, recording, events));
				// A concurrent import of the same row recorded it first and the append returned that event: this batch wrote nothing for the row.
				if (!string.Equals(stored?.ImportBatchId, result.BatchId, StringComparison.Ordinal)) row.Error = "AlreadyRecorded";
			}
			result.Committed = true;
			await WriteAsync(actor.DepartmentId, async events => { await AuditAsync(actor, AuditLogTypes.AssetServiceRecorded, classId, new { Action = "Imported", result.BatchId, ClassId = classId, result.Valid, result.Invalid }); return true; });
			return result;
		}

		/// <summary>
		/// One register cell. A value a spreadsheet would read as a formula gets a leading apostrophe, with the same triggers as the shared report
		/// writers (WorkOrderReportDocuments, ChecklistReportDocuments): =, +, - or @ after leading spaces, or a leading tab, carriage return or line
		/// feed (<c>\t=HYPERLINK(...)</c>). Delimiters, quotes and line breaks are quoted as before.
		/// </summary>
		public static string RegisterCell(string value)
		{
			if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
			var formula = value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' || value[0] is '\t' or '\r' or '\n';
			return formula || value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + (formula ? "'" : "") + value.Replace("\"", "\"\"") + "\"" : value;
		}

		/// <summary>The equipment register for the insurer or AHJ (REQ-G6-06): one row per asset and requirement with its last service and next due.</summary>
		public async Task<string> RegisterCsvAsync(ChecklistActor actor, string classId)
		{
			// The register is the complete list for the insurer or AHJ: read with the export limit and refuse rather than omit assets past it.
			var view = await ClassViewAsync(actor, classId, ExportAssetLimit);
			if (view.Truncated) throw new WorkOrderException(409, "RegisterTooLarge");
			static string Q(string v) => v == null ? "" : RegisterCell(v);
			var writer = new StringWriter(CultureInfo.InvariantCulture);
			writer.WriteLine("Item,Asset tag,Serial,Location,Requirement,Applies,Anchor,Last service,Last result,Next due,Status");
			foreach (var row in view.Due)
				writer.WriteLine(string.Join(",", new[]
				{
					Q(row.Asset.ItemName), Q(row.Asset.Tag), Q(row.Asset.Serial), Q(row.Asset.LocationName), Q(row.Requirement.Name), row.State?.Applies == true ? "yes" : row.State == null ? "unconfirmed" : "no",
					row.State?.AnchorOn?.ToString("yyyy-MM-dd") ?? "", row.State?.LastServiceOn?.ToString("yyyy-MM-dd") ?? "", row.State?.LastResult.HasValue == true ? ((AssetServiceResult)row.State.LastResult.Value).ToString() : "",
					row.State?.NextDueOn?.ToString("yyyy-MM-dd") ?? "", row.Status.ToString()
				}));
			return writer.ToString();
		}

		// ---------------------------------------------------------------- worker 102

		public async Task<AssetLifecycleSweepResult> SweepAsync(DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var result = new AssetLifecycleSweepResult(); var after = 0;
			while (!cancellationToken.IsCancellationRequested)
			{
				// A failed page read ends the pass with the work already done counted (the departments swept and the events raised stay in the
				// result); the next pass starts again from the first page.
				List<int> departments;
				try { departments = await _rows.AssetDueDepartmentsAsync(utcNow.AddDays(366), after, 200); }
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
				catch (Exception ex) { result.Failures++; Framework.Logging.LogException(ex, "Asset lifecycle sweep could not read the next page of departments."); break; }
				if (departments.Count == 0) break;
				foreach (var departmentId in departments)
				{
					// Cancellation stops the sweep between writes; a write already started commits or rolls back, and its due marker lets the next sweep skip it.
					if (cancellationToken.IsCancellationRequested) break;
					after = departmentId;
					try
					{
						if (!await _access.CanUseMaintenanceAsync(departmentId)) continue;
						result.Departments++;
						// Every requirement and class (all pages): one left off a first page would never raise its due events.
						var requirements = (await AllAsync<AssetServiceRequirement>(departmentId, new { IsDeleted = false })).ToDictionary(r => r.Id);
						// The due list shows active classes only, and only the assets of items the class still holds, so neither raises a due event.
						var activeClasses = (await AllAsync<AssetClass>(departmentId, new { IsDeleted = false })).Where(c => c.IsActive)
							.ToDictionary(c => c.Id, c => c.ItemIds().ToHashSet(StringComparer.OrdinalIgnoreCase));
						// Due dates are the department's calendar dates (as DueAsync compares them), not UTC instants.
						var today = LocalDate(utcNow, await ZoneAsync(departmentId));
						// Raising an event changes DueEmittedFor only, so the (CreatedOn, Id) pages stay stable while the sweep writes.
						for (var skip = 0; !cancellationToken.IsCancellationRequested; skip += RowPage)
						{
							var states = await _rows.ListAsync<AssetRequirementState>(departmentId, new { Applies = true }, skip, RowPage);
							foreach (var state in states)
							{
								if (cancellationToken.IsCancellationRequested) break;
								if (!state.NextDueOn.HasValue || state.DueEmittedFor == state.NextDueOn || !requirements.TryGetValue(state.RequirementId, out var requirement) || !requirement.IsActive) continue;
								if (!activeClasses.TryGetValue(requirement.AssetClassId, out var classItems) || !classItems.Contains(state.ItemId ?? string.Empty)
									|| state.NextDueOn.Value.Date > today.AddDays(Math.Max(0, requirement.LeadDays))) continue;
								var raised = await WriteAsync(departmentId, async events =>
								{
									// Re-read under the department lock: the state, requirement or class can change after the page was read.
									var current = await _rows.GetAsync<AssetRequirementState>(departmentId, state.Id);
									if (current == null || !current.Applies || !current.NextDueOn.HasValue || current.DueEmittedFor == current.NextDueOn) return false;
									var currentRequirement = await _rows.GetAsync<AssetServiceRequirement>(departmentId, current.RequirementId);
									if (currentRequirement == null || currentRequirement.IsDeleted || !currentRequirement.IsActive) return false;
									var currentClass = await _rows.GetAsync<AssetClass>(departmentId, currentRequirement.AssetClassId);
									if (currentClass == null || currentClass.IsDeleted || !currentClass.IsActive) return false;
									// An item removed from the class keeps its history but its assets are no longer due (DueAsync no longer lists them).
									if (!currentClass.ItemIds().Contains(current.ItemId, StringComparer.OrdinalIgnoreCase)) return false;
									if (current.NextDueOn.Value.Date > today.AddDays(Math.Max(0, currentRequirement.LeadDays))) return false;
									// A deleted asset (inventory deletion keeps the requirement state) is never due, as DueAsync no longer lists it; nor is
									// one whose item changed. The inventory row itself is read: the sweep has no member to read it through the catalog.
									var asset = await _inventoryStore.GetAsync<InventoryAsset>(departmentId, current.AssetId);
									if (asset == null || asset.IsDeleted || !string.Equals(asset.ItemId, current.ItemId, StringComparison.OrdinalIgnoreCase)) return false;
									current.DueEmittedFor = current.NextDueOn; current.UpdatedOn = utcNow;
									await _rows.UpdateAsync(current);
									await EventAsync(events, departmentId, WorkflowTriggerEventType.AssetServiceDue, current.Id, Payload(current, currentRequirement, null));
									return true;
								});
								if (raised) result.DueRaised++;
							}
							if (states.Count < RowPage) break;
						}
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
					catch (Exception ex) { result.Failures++; Framework.Logging.LogException(ex, $"Asset lifecycle sweep failed for department {departmentId}."); }
				}
				if (departments.Count < 200) break;
			}
			return result;
		}
	}
}
