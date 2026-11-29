using System;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Inventories;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Services
{
	/// <summary>
	/// Industrial ERT G6 WE1 (Readiness Pro): sets up the technician service of many extinguishers (or any serialized asset) at once.
	/// For every serialized asset of one inventory item and every chosen preset it saves a completion-based yearly preventive-maintenance
	/// schedule on that asset (annual maintenance, 6-year maintenance, 5- or 12-year hydrostatic test). Each schedule has a stable request
	/// identity per department, asset and preset, so running the setup again (for assets added later) never duplicates one.
	/// </summary>
	public sealed partial class WorkOrdersService
	{
		/// <summary>Assets one run sets up schedules on; the result says when an item has more (run it again to continue past this batch).</summary>
		public static int AssetServiceSetupLimit => Math.Max(1, Config.ReadinessProConfig.AssetServiceSetupLimit);

		public static string AssetServiceRequestId(int departmentId, string assetId, AssetServicePreset preset) =>
			MaintenanceIdentity("asset-service:" + departmentId + ":" + assetId + ":" + (int)preset);

		/// <summary>The schedule title: the service, then the asset's tag or serial so the schedules of one item can be told apart.</summary>
		public static string AssetServiceTitle(string service, InventoryAsset asset)
		{
			InventoryAssetContent details = null;
			try { details = string.IsNullOrWhiteSpace(asset?.Content) ? null : Newtonsoft.Json.JsonConvert.DeserializeObject<InventoryAssetContent>(asset.Content); }
			catch (Newtonsoft.Json.JsonException) { details = null; }
			var label = (string.IsNullOrWhiteSpace(details?.AssetTag) ? details?.SerialNumber : details.AssetTag)?.Trim();
			var title = string.IsNullOrEmpty(label) ? service : service + " — " + label;
			return title.Length > 200 ? title.Substring(0, 200) : title;
		}

		public async Task<AssetServiceSetupResult> SetupAssetServiceAsync(ChecklistActor actor, AssetServiceSetupInput input)
		{
			RequireMaintenanceStore();
			if (input == null || !Guid.TryParseExact(input.ItemId, "D", out _) || input.Presets == null || input.Presets.Count == 0
				|| input.Presets.Any(p => !Enum.IsDefined(p)) || input.Presets.Distinct().Count() != input.Presets.Count || !Enum.IsDefined(input.Priority))
				throw new WorkOrderException(400, "InvalidInput");
			if (_inventoryCatalog == null) throw new WorkOrderException(503, "MaintenanceUnavailable");
			await RequireWriteAsync(actor);
			if (!await _authorization.CanManageAsync(actor, null)) throw new WorkOrderException(403, "PermissionRequired");

			var result = new AssetServiceSetupResult();
			System.Runtime.ExceptionServices.ExceptionDispatchInfo failure = null;
			try { await CreateAssetServiceAsync(actor, input, result); }
			catch (Exception ex) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
			// One audit row per run, also when it stopped partway (readiness history: Data is sealed in an ADP-enrolled department). Each
			// schedule keeps its own "Configured" change; this row says who set up which item's service, when, and what came of it.
			try
			{
				await TransactionAsync(actor, async events =>
				{
					await ProtectedAuditAsync(actor, AuditLogTypes.WorkOrderAssetServiceSetup, input.ItemId, nameof(AuditLogTypes.WorkOrderAssetServiceSetup), new
					{
						input.ItemId, Presets = input.Presets.Select(p => (int)p).ToList(), input.AnchorLocal, input.TimeZoneId, input.LeadDays, input.AssignedToRoleId, Priority = (int)input.Priority,
						result.Assets, result.Created, result.Existing, result.Skipped, result.Failed, result.Truncated, Completed = failure == null
						// Completed says the run got to the end; the row is successful only when no schedule it tried to create failed either.
					}, failure == null && result.Failed == 0);
					return true;
				});
			}
			catch (Exception) when (failure != null) { /* Never hide the setup's own error behind an audit failure. */ }
			failure?.Throw();
			return result;
		}

		private async Task CreateAssetServiceAsync(ChecklistActor actor, AssetServiceSetupInput input, AssetServiceSetupResult result)
		{
			// The run's budget is the assets it sets something up on. Assets already set up for every preset (an earlier run's batch)
			// and assets left out never use it, so the next run moves past the first batch instead of stopping on it again.
			var configured = 0;
			for (var page = 0; ; page++)
			{
				InventoryPage<InventoryAsset> assets;
				try { assets = await _inventoryCatalog.Value.QueryAsync<InventoryAsset>(InventoryActor(actor), new InventoryQuery { ItemId = input.ItemId }, page); }
				catch (InventoryException ex) { throw new WorkOrderException(ex.StatusCode, ex.StatusCode == 403 ? "InventoryPermissionRequired" : "InventoryOperationFailed"); }

				foreach (var asset in assets.Items.Where(a => !a.IsDeleted && a.ItemId == input.ItemId))
				{
					if (asset.Status is (int)InventoryAssetStatus.Retired or (int)InventoryAssetStatus.Lost or (int)InventoryAssetStatus.Consumed) { result.Assets++; result.Skipped++; continue; }
					var missing = new System.Collections.Generic.List<(AssetServicePreset Preset, string RequestId)>();
					foreach (var preset in input.Presets)
					{
						var requestId = AssetServiceRequestId(actor.DepartmentId, asset.Id, preset);
						if ((await _maintenance.QueryMaintenanceAsync<WorkOrderRecurrence>(actor.DepartmentId, "RequestId", requestId)).Count == 0) missing.Add((preset, requestId));
					}
					if (missing.Count > 0 && configured >= AssetServiceSetupLimit) { result.Truncated = true; return; }
					result.Assets++; result.Existing += input.Presets.Count - missing.Count;
					if (missing.Count == 0) continue;
					configured++;
					foreach (var (preset, requestId) in missing)
					{
						try
						{
							await SaveRecurrenceAsync(actor, new WorkOrderRecurrenceInput
							{
								Template = new WorkOrderInput
								{
									RequestId = requestId, InventoryAssetId = asset.Id, Priority = input.Priority, Type = WorkOrderType.Preventive,
									Content = new WorkOrderContent { Title = AssetServiceTitle(MaintenanceText(AssetServicePresets.TitleKey(preset)), asset) }
								},
								Calendar = MaintenanceCalendar.Yearly, Interval = AssetServicePresets.Years(preset), CompletionBased = true,
								AnchorLocal = input.AnchorLocal, TimeZoneId = input.TimeZoneId, LeadDays = input.LeadDays,
								AssignedToRoleId = input.AssignedToRoleId
							});
							result.Created++;
						}
						catch (WorkOrderException ex) when (ex.StatusCode == 400 && ex.Code == "RecurrenceInvalid") { throw; }
						catch (WorkOrderException) { result.Failed++; }
					}
				}
				if (!assets.HasMore) break;
			}
		}
	}
}
