using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Model.Repositories
{
    public interface IWorkOrderMaintenanceRepository
    {
        Task<List<WorkOrderPart>> AllocatedPartsAsync(int departmentId, string itemId, string locationId, string lotId, string assetId);
        Task<List<WorkOrder>> SlaDueAsync(int departmentId, DateTime now);
        Task<List<T>> QueryMaintenanceAsync<T>(int departmentId, string field = null, object value = null, int skip = 0, bool pendingOnly = false) where T : WorkOrderRow;
        Task<List<int>> MaintenanceDepartmentsAsync(int afterDepartmentId);
        Task<List<WorkOrder>> OverdueAsync(int departmentId, DateTime now);
        Task<WorkOrderFailureIntent> FailureAsync(int departmentId, string completionId, string itemId);
        /// <summary>RF-4 review queue: unprocessed intents recorded before <paramref name="staleBefore"/>, newest first (then by id), paged in the query.</summary>
        Task<List<WorkOrderFailureIntent>> StaleFailureIntentsAsync(int departmentId, DateTime staleBefore, int skip, int take);
        Task<int> CountStaleFailureIntentsAsync(int departmentId, DateTime staleBefore);
        Task<List<WorkOrderSafetyHold>> ActiveHoldsAsync(int departmentId, int? unitId, string assetId);
        Task LockUnitAsync(int departmentId, int unitId);
        Task<UnitState> LatestUnitStateAsync(int departmentId, int unitId);
        Task<int> LastAppendedUnitStateIdAsync(int departmentId, int unitId);
        /// <summary>Appends a hold's unit state, recorded as set by <paramref name="setByUserId"/> from a maintenance hold (M0260).</summary>
        Task<int> AppendUnitStateAsync(int departmentId, int unitId, int state, DateTime now, string setByUserId = null);
    }
}
