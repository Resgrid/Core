using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Inventories;

namespace Resgrid.Model.Services
{
	public interface IInventoryMigrationService { Task<InventoryMigrationResult> MigrateLegacyAsync(InventoryActor actor); Task<bool> IsMigratedAsync(int departmentId); }
	public interface IInventoryCatalogService
	{
		Task<InventoryItem> SaveItemAsync(InventoryActor actor, InventoryItemInput input);
		Task<InventoryCategory> SaveCategoryAsync(InventoryActor actor, string id, int revision, string name, string parentId);
		Task<InventoryLocation> SaveLocationAsync(InventoryActor actor, InventoryLocationInput input);
		Task<InventoryLot> SaveLotAsync(InventoryActor actor, InventoryLot lot, InventoryLotContent details);
		Task ArchiveAsync<T>(InventoryActor actor, string id, int revision) where T : InventoryMutableRow;
		Task<T> GetAsync<T>(InventoryActor actor, string id) where T : InventoryRow;
		Task<Dictionary<string, T>> GetManyAsync<T>(InventoryActor actor, IReadOnlyCollection<string> ids) where T : InventoryRow;
		Task<InventoryTransaction> GetLegacyTransactionAsync(InventoryActor actor, int inventoryId);
		Task<InventoryPage<T>> ListAsync<T>(InventoryActor actor, int page = 0) where T : InventoryRow;
		Task<InventoryPage<T>> QueryAsync<T>(InventoryActor actor, InventoryQuery filter, int page = 0) where T : InventoryRow;
		/// <summary>The live per-location minimums (par levels) of a page of items, at locations this caller can view.</summary>
		Task<List<InventoryParLevel>> GetParLevelsAsync(InventoryActor actor, IReadOnlyCollection<string> itemIds);
	}
	public interface IInventoryStockService
	{
		Task<Dictionary<string, decimal>> GetVisibleQuantitiesAsync(InventoryActor actor, IReadOnlyCollection<string> itemIds);
		/// <summary>
		/// Low-stock checks (<see cref="InventoryLowStock"/>) for a page of bulk items over the stock locations this caller can view:
		/// the department total against the item's level, and each visible location with a par level against its minimum.
		/// </summary>
		Task<Dictionary<string, List<InventoryLowStockLevel>>> GetVisibleLowStockAsync(InventoryActor actor, IReadOnlyCollection<string> itemIds);
		Task<InventoryResult> PostTransactionAsync(InventoryActor actor, InventoryCommand command, CancellationToken ct = default);
		/// <summary>The caller owns the active transaction and dispatches returned OutboxIds only after its commit.</summary>
		Task<InventoryResult> PostWithinTransactionAsync(InventoryActor actor, InventoryCommand command, CancellationToken ct = default);
		/// <summary>The authorized source adapter owns the active transaction and source lifecycle checks. Does not post stock again.</summary>
		Task RecordUsageWithinTransactionAsync(InventoryActor actor, RecordInventoryUsage usage);
		Task<InventoryResult> WitnessAsync(InventoryActor actor, string requestId, string attestation);
		Task RebuildStocksAsync(InventoryActor actor);
		Task<List<InventoryTransaction>> GetByReferenceAsync(InventoryActor actor, InventoryReferenceType type, string id);
	}
	public interface IInventoryTransferService { Task<InventoryResult> CreateAndCompleteTransferAsync(InventoryActor actor, InventoryCommand command); }
	public interface IInventoryIssuanceService
	{
		Task<InventoryAsset> CreateAssetAsync(InventoryActor actor, InventoryAssetInput input);
		Task<InventoryResult> IssueAsync(InventoryActor actor, InventoryIssueInput input);
		Task<InventoryResult> ReturnAsync(InventoryActor actor, InventoryReturnInput input);
		Task<InventoryResult> ChangeAssetStatusAsync(InventoryActor actor, InventoryCommand command);
		Task<InventoryKit> SaveKitAsync(InventoryActor actor, InventoryKitInput input);
		Task<InventoryResult> IssueKitAsync(InventoryActor actor, InventoryKitIssueInput input);
		Task<List<InventoryEquipment>> GetUnitEquipmentAsync(InventoryActor actor, int unitId);
		Task<List<InventoryEquipment>> GetIssuableAsync(InventoryActor actor, string itemId = null, string locationId = null);
	}
	public interface IInventoryAuthorizationService
	{
		Task RequireAsync(InventoryActor actor, bool write = false, PermissionTypes? permission = null, int? groupId = null);
		Task<bool> CanLocationAsync(InventoryActor actor, InventoryLocation location);
		Task ValidateHolderAsync(InventoryActor actor, InventoryLocation location);
		Task<bool> IsEnabledAsync(int departmentId);
		/// <summary>The department's active members (removed, disabled and hidden excluded): a personnel holder outside it has departed.</summary>
		Task<HashSet<string>> ActiveMemberIdsAsync(int departmentId);
		/// <summary>A UTC moment on the department's own clock; null when the department cannot be read.</summary>
		Task<DateTime?> DepartmentTimeAsync(int departmentId, DateTime utc);
	}
}
