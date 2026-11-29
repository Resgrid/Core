using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Inventories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Services
{
    public sealed partial class WorkOrdersService
    {
        private static string MaintenanceText(string key) => new ResourceManager("Resgrid.Localization.Areas.User.WorkOrders.WorkOrders", typeof(Resgrid.Localization.SupportedLocales).Assembly).GetString(key, CultureInfo.CurrentUICulture) ?? key;
        private void RequireMaintenanceStore() { if (_maintenance == null) throw new WorkOrderException(503, "MaintenanceUnavailable"); }
        private static InventoryActor InventoryActor(ChecklistActor actor) => new() { DepartmentId = actor.DepartmentId, UserId = actor.UserId, GrantToken = actor.GrantToken };
        private static string MaintenanceIdentity(string source) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(source)).Take(16).ToArray()).ToString("D");
        private async Task<WorkOrder> RevealOrderAsync(ChecklistActor actor, WorkOrder row, bool display = false)
        {
            await RevealAsync(actor, row, display);
            return await PopulateOrderContentAsync(actor, row, display);
        }
        private async Task<WorkOrder> PopulateOrderContentAsync(ChecklistActor actor, WorkOrder row, bool display = false)
        {
            if (!string.IsNullOrEmpty(row.Content)) return row;
            WorkOrderContent fields;
            if (row.SourceType == 2 && row.RecurrenceVersionId != null)
            {
                var version = await RevealAsync(actor, await _store.GetAsync<WorkOrderRecurrenceVersion>(actor.DepartmentId, row.RecurrenceVersionId), display);
                var settings = Decode<WorkOrderRecurrenceInput>(version.Content);
                fields = settings?.Template?.Content ?? throw new WorkOrderException(409, "MaintenanceUnavailable");
            }
            else if (row.SourceType == 1 && row.SourceChecklistCompletionId != null) fields = new WorkOrderContent { Title = MaintenanceText("GeneratedFailureTitle"), SafetyCritical = true };
            else throw new WorkOrderException(409, "MaintenanceUnavailable");
            if (row.CurrencyCode != null && fields.Currency != row.CurrencyCode)
            {
                // A changed department denomination must not relabel a template's old quote.
                fields.Currency = row.CurrencyCode;
                fields.EstimatedCost = null; fields.ApprovedCost = null; fields.Approval = null;
            }
            // An attended projection only. First mutation seals a row-specific copy with its numeric AAD.
            row.Content = JsonConvert.SerializeObject(new StoredContent { Fields = fields }); return row;
        }
        public async Task ValidateFailureOptionsAsync(ChecklistActor actor, ChecklistForm form)
        {
            var items = form.Sections.SelectMany(s => s.Items).ToList();
            if (items.Any(i => !Enum.IsDefined(i.WorkOrderPriority) || !i.CreateWorkOrderOnFail && (i.SetUnitStateOnFail || i.HoldAssetOnFail))) throw new WorkOrderException(400, "InvalidInput");
            if (!items.Any(i => i.CreateWorkOrderOnFail)) return;
            await _authorization.RequireMemberAsync(actor);
            if (!await _authorization.CanManageAsync(actor, null)) throw new WorkOrderException(403, "PermissionRequired");
            if (items.Any(i => i.SetUnitStateOnFail) && form.TargetType is not (ChecklistTargetType.Unit or ChecklistTargetType.InventoryAsset)
                || items.Any(i => i.HoldAssetOnFail) && form.TargetType != ChecklistTargetType.InventoryAsset) throw new WorkOrderException(400, "TargetUnavailable");
            // Configuring the failure routing does not call billing from free Checklists.
        }
        public async Task RecordFailureIntentAsync(ChecklistActor actor, ChecklistCompletion completion, ChecklistDefinitionVersion version, ChecklistItem item)
        {
            if (!item.CreateWorkOrderOnFail) return;
            RequireMaintenanceStore();
            if (_uow.Transaction == null || completion.DepartmentId != actor.DepartmentId || version.DepartmentId != actor.DepartmentId || version.Id != completion.VersionId) throw new InvalidOperationException("A checklist failure intent requires its source transaction.");
            if (await _maintenance.FailureAsync(actor.DepartmentId, completion.Id, item.Id) != null) return;
            var intent = New<WorkOrderFailureIntent>(actor);
            intent.CompletionId = completion.Id; intent.ItemId = item.Id; intent.VersionId = version.Id; intent.OccurrenceId = completion.OccurrenceId;
            intent.AuthorizedBy = version.CreatedBy; intent.TargetType = completion.TargetType; intent.TargetId = completion.TargetId; intent.TargetGroupId = completion.TargetGroupId;
            intent.Priority = (int)item.WorkOrderPriority; intent.HoldUnit = item.SetUnitStateOnFail; intent.HoldAsset = item.HoldAssetOnFail;
            await _store.AllocateAsync(intent); // No answers, findings, copied text, billing lookup or paid side effect.
        }
        private async Task<WorkOrderInput> AutomatedTargetAsync(ChecklistActor owner, int? unitId, int? groupId, string assetId)
        {
            await _authorization.RequireMemberAsync(owner);
            var target = new WorkOrderInput { TargetUnitId = unitId, TargetGroupId = groupId, InventoryAssetId = assetId };
            if (assetId != null)
            {
                var asset = _maintenanceAssets == null ? null : await _maintenanceAssets.RoutingAsync(owner.DepartmentId, assetId);
                if (asset?.DepartmentId != owner.DepartmentId || !await _maintenanceAssets.CanReceiveReminderAsync(owner.DepartmentId, owner.UserId, assetId)) throw new WorkOrderException(404, "TargetUnavailable");
                target.TargetUnitId = asset.UnitId; target.TargetGroupId = asset.GroupId;
            }
            else if (unitId.HasValue)
            {
                var unit = _maintenanceUnits == null ? null : await _maintenanceUnits.GetUnitByIdAsync(unitId.Value);
                if (unit?.DepartmentId != owner.DepartmentId) throw new WorkOrderException(404, "TargetUnavailable");
                target.TargetGroupId = unit.StationGroupId;
            }
            if (!await _authorization.CanManageAsync(owner, target.TargetGroupId)) throw new WorkOrderException(403, "PermissionRequired");
            return target;
        }
        private async Task<List<long>> WorkerTransactionAsync(int departmentId, Func<List<long>, Task> work)
        {
            RequireMaintenanceStore();
            if (_uow.Transaction != null) throw new InvalidOperationException("Maintenance workers own their transaction.");
            var events = new List<long>();
            try
            {
                await _uow.CreateOrGetConnectionAsync(CancellationToken.None); await _store.LockDepartmentAsync(departmentId);
                if (await _access.CanUseMaintenanceAsync(departmentId)) await work(events);
                _uow.CommitChanges();
            }
            catch { _uow.DiscardChanges(); throw; }
            await _outbox.DispatchAfterCommitAsync(events); return events;
        }
        private async Task ProcessFailureAsync(int departmentId, string intentId, WorkOrderMaintenanceSweep result)
        {
            await WorkerTransactionAsync(departmentId, async events =>
            {
                var intent = await _store.GetAsync<WorkOrderFailureIntent>(departmentId, intentId);
                if (intent == null || intent.ProcessedOn.HasValue) return;
                // RF-4: an old failure never becomes an unattended work order or hold; it waits for the review queue.
                if (FailureIntentAging.IsStale(intent, Now)) { result.Stale++; return; }
                var completion = _checklists == null ? null : await _checklists.GetAsync<ChecklistCompletion>(departmentId, intent.CompletionId);
                // A submitted failure requires prompt restriction even while its independent checklist witness is pending.
                if (!FailureSourceCurrent(intent, completion)) { result.Deferred++; return; }
                var owner = new ChecklistActor { DepartmentId = departmentId, UserId = intent.AuthorizedBy };
                var order = await FailureOrderAsync(owner, intent, completion, events, result);
                if (intent.HoldUnit && order.TargetUnitId.HasValue) { await CreateHoldAsync(owner, order, true, null, events, true); result.Held++; }
                if (intent.HoldAsset && order.InventoryAssetId != null) { await CreateHoldAsync(owner, order, false, null, events, true); result.Held++; }
                intent.WorkOrderId = order.Id; intent.ProcessedOn = Now; intent.UpdatedOn = Now; intent.Revision++; await _store.WriteAsync(intent);
            });
        }
        private static bool FailureSourceCurrent(WorkOrderFailureIntent intent, ChecklistCompletion completion) =>
            completion != null && (completion.State == (int)ChecklistRunState.Submitted || completion.State == (int)ChecklistRunState.AwaitingWitness) && completion.VersionId == intent.VersionId;
        /// <summary>The failure's work order (idempotent per completion and item), routed by <paramref name="owner"/>'s rights. No holds.</summary>
        private async Task<WorkOrder> FailureOrderAsync(ChecklistActor owner, WorkOrderFailureIntent intent, ChecklistCompletion completion, List<long> events, WorkOrderMaintenanceSweep result)
        {
            var departmentId = owner.DepartmentId;
            var unit = intent.TargetType == (int)ChecklistTargetType.Unit && int.TryParse(intent.TargetId, out var u) ? (int?)u : null;
            var target = await AutomatedTargetAsync(owner, unit, intent.TargetGroupId, intent.TargetType == (int)ChecklistTargetType.InventoryAsset ? intent.TargetId : null);
            var request = MaintenanceIdentity("failure:" + departmentId + ":" + intent.CompletionId + ":" + intent.ItemId);
            var order = await _store.RequestAsync(departmentId, request);
            if (order != null) return order;
            order = New<WorkOrder>(new ChecklistActor { DepartmentId = departmentId, UserId = completion.CreatedBy });
            order.RequestId = request; await NumberAsync(order, departmentId);
            order.SourceType = 1; order.SourceChecklistCompletionId = intent.CompletionId; order.SourceChecklistItemId = intent.ItemId; order.SourceOccurrenceId = intent.OccurrenceId;
            order.Priority = intent.Priority; order.TargetUnitId = target.TargetUnitId; order.TargetGroupId = target.TargetGroupId; order.InventoryAssetId = target.InventoryAssetId;
            order.CurrencyCode = await DepartmentCurrencyAsync(departmentId);
            await PinSlaAsync(order); await _store.AllocateAsync(order); await RecordGeneratedCreationAsync(order); await EventAsync(order, WorkflowTriggerEventType.WorkOrderCreated, events); result.Generated++;
            return order;
        }
        private const int FailureReviewPageSize = 50;
        public async Task<WorkOrderFailureReviewPage> FailureReviewAsync(ChecklistActor actor, int page = 0)
        {
            RequireMaintenanceStore(); await RequireWriteAsync(actor);
            // The skip is page * 50: a page past that range would overflow it (and read as page 0).
            if (page < 0 || page > int.MaxValue / FailureReviewPageSize) throw new WorkOrderException(400, "InvalidInput");
            if (!await _authorization.CanManageAsync(actor, null)) throw new WorkOrderException(403, "PermissionRequired");
            var result = new WorkOrderFailureReviewPage { MaxAgeHours = Config.ReadinessProConfig.FailureIntentMaxAgeHours };
            // Zero hours turns expiry off: nothing is stale, so the queue is empty.
            var staleBefore = FailureIntentAging.StaleBefore(Now);
            if (!staleBefore.HasValue) return result;
            // Stale predicate, newest-first order and the page are applied in the query; one extra row says whether a next page exists.
            result.Total = await _maintenance.CountStaleFailureIntentsAsync(actor.DepartmentId, staleBefore.Value);
            var shown = await _maintenance.StaleFailureIntentsAsync(actor.DepartmentId, staleBefore.Value, page * FailureReviewPageSize, FailureReviewPageSize + 1);
            result.HasMore = shown.Count > FailureReviewPageSize;
            // Failures of one run share a completion (and often a unit): read each once per page.
            var completions = new Dictionary<string, ChecklistCompletion>(StringComparer.Ordinal);
            var units = new Dictionary<int, Unit>();
            foreach (var intent in shown.Take(FailureReviewPageSize))
            {
                if (!completions.TryGetValue(intent.CompletionId, out var completion))
                    completions[intent.CompletionId] = completion = _checklists == null ? null : await _checklists.GetAsync<ChecklistCompletion>(actor.DepartmentId, intent.CompletionId);
                var unitId = intent.TargetType == (int)ChecklistTargetType.Unit && int.TryParse(intent.TargetId, out var u) ? (int?)u : null;
                Unit unit = null;
                if (unitId.HasValue && _maintenanceUnits != null && !units.TryGetValue(unitId.Value, out unit))
                    units[unitId.Value] = unit = await _maintenanceUnits.GetUnitByIdAsync(unitId.Value);
                result.Rows.Add(new WorkOrderFailureReviewRow
                {
                    IntentId = intent.Id, RecordedOn = intent.CreatedOn, CompletionId = intent.CompletionId, ItemId = intent.ItemId, TargetType = intent.TargetType, TargetId = intent.TargetId,
                    TargetGroupId = intent.TargetGroupId, UnitId = unitId, UnitName = unit?.DepartmentId == actor.DepartmentId ? unit.Name : null, Priority = intent.Priority,
                    HoldUnit = intent.HoldUnit, HoldAsset = intent.HoldAsset, CanCreate = FailureSourceCurrent(intent, completion)
                });
            }
            return result;
        }
        public Task<string> ResolveFailureReviewAsync(ChecklistActor actor, string intentId, bool createWorkOrder)
        {
            if (!Guid.TryParseExact(intentId, "D", out _)) throw new WorkOrderException(404, "Unavailable");
            RequireMaintenanceStore();
            return TransactionAsync(actor, async events =>
            {
                var intent = await _store.GetAsync<WorkOrderFailureIntent>(actor.DepartmentId, intentId);
                if (intent == null || intent.ProcessedOn.HasValue) throw new WorkOrderException(409, "FailureReviewResolved");
                // A fresh intent still belongs to the unattended sweep (with its configured holds).
                if (!FailureIntentAging.IsStale(intent, Now)) throw new WorkOrderException(409, "FailureReviewNotStale");
                if (!await _authorization.CanManageAsync(actor, null) || !await _authorization.CanManageAsync(actor, intent.TargetGroupId)) throw new WorkOrderException(403, "PermissionRequired");
                string orderId = null;
                if (createWorkOrder)
                {
                    var completion = _checklists == null ? null : await _checklists.GetAsync<ChecklistCompletion>(actor.DepartmentId, intent.CompletionId);
                    if (!FailureSourceCurrent(intent, completion)) throw new WorkOrderException(409, "FailureReviewSourceUnavailable");
                    // Attended: routed by the reviewing manager's rights, and never a unit or asset hold for an old failure (R-D6).
                    var order = await FailureOrderAsync(actor, intent, completion, events, new WorkOrderMaintenanceSweep());
                    orderId = order.Id;
                }
                intent.WorkOrderId = orderId; intent.ProcessedOn = Now; intent.UpdatedOn = Now; intent.Revision++; await _store.WriteAsync(intent);
                // Seal the audit first: an ADP department that cannot seal it rolls the decision back before any event is queued.
                await ProtectedAuditAsync(actor, AuditLogTypes.WorkOrderFailureReviewResolved, intent.Id, createWorkOrder ? "FailureReviewCreated" : "FailureReviewDismissed",
                    new { IntentId = intent.Id, intent.CompletionId, intent.ItemId, WorkOrderId = orderId, Created = createWorkOrder, RecordedOn = intent.CreatedOn });
                await FailureReviewEventAsync(intent, orderId, events);
                return orderId;
            });
        }
        public async Task<List<WorkOrderHoldView>> HoldsAsync(ChecklistActor actor, string orderId)
        {
            RequireMaintenanceStore(); await ReadOrderAsync(actor, orderId);
            return (await ChildrenAsync<WorkOrderSafetyHold>(actor, orderId)).Select(h => new WorkOrderHoldView { Hold = h, Content = Decode<WorkOrderHoldContent>(h.Content) }).ToList();
        }
        public async Task AddHoldAsync(ChecklistActor actor, string orderId, WorkOrderHoldInput input)
        {
            if (input == null || !input.Unit && !input.Asset) throw new WorkOrderException(400, "InvalidInput");
            Text(input.Reason, 4000, true); RequireMaintenanceStore();
            await TransactionAsync(actor, async events =>
            {
                var order = await ReadOrderAsync(actor, orderId); Revision(order, input.Revision);
                if (Terminal(order) || !await _authorization.CanManageAsync(actor, order.TargetGroupId)) throw new WorkOrderException(403, "PermissionRequired");
                if (input.Unit) await CreateHoldAsync(actor, order, true, input.Reason, events, false);
                if (input.Asset) await CreateHoldAsync(actor, order, false, input.Reason, events, false);
                await ChangedAsync(actor, order, WorkOrderActivityType.SafetyHold, events, input.Reason); return true;
            });
        }
        /// <summary>
        /// WorkOrder.SetUnitOutOfService on create or edit: the target unit goes on a safety hold, exactly as "Add hold" does,
        /// so the unit status, the release (independent verifier) and the events are the hold's. Needs manage rights, like
        /// Add hold. Closing the order never restores the unit (RestoreUnitStateOnClose is retired).
        /// </summary>
        private async Task HoldUnitForOrderAsync(ChecklistActor actor, WorkOrder order, List<long> events)
        {
            if (!order.TargetUnitId.HasValue) throw new WorkOrderException(400, "TargetUnavailable");
            RequireMaintenanceStore();
            if (!await _authorization.CanManageAsync(actor, order.TargetGroupId)) throw new WorkOrderException(403, "PermissionRequired");
            var reason = MaintenanceText("HoldReasonOrderOutOfService");
            await CreateHoldAsync(actor, order, true, reason, events, false);
            await ActivityAsync(actor, order, WorkOrderActivityType.SafetyHold, reason);
        }
        private async Task CreateHoldAsync(ChecklistActor actor, WorkOrder order, bool unit, string reason, List<long> events, bool unattended)
        {
            if (unit && !order.TargetUnitId.HasValue || !unit && order.InventoryAssetId == null) throw new WorkOrderException(400, "TargetUnavailable");
            var holds = await _maintenance.ActiveHoldsAsync(actor.DepartmentId, unit ? order.TargetUnitId : null, unit ? null : order.InventoryAssetId);
            if (holds.Any(h => h.WorkOrderId == order.Id)) return;
            var hold = New<WorkOrderSafetyHold>(actor, order.Id);
            hold.UnitId = unit ? order.TargetUnitId : null; hold.AssetId = unit ? null : order.InventoryAssetId;
            if (unit)
            {
                await AutomatedTargetAsync(actor, order.TargetUnitId, order.TargetGroupId, null);
                var previous = await _maintenance.LatestUnitStateAsync(actor.DepartmentId, order.TargetUnitId.Value);
                var inherited = holds.FirstOrDefault(h => h.AppliedStateId == previous?.UnitStateId);
                hold.PreviousState = inherited?.PreviousState ?? previous?.State;
                if (previous != null && await IsOutOfServiceStateAsync(actor.DepartmentId, previous.State)) hold.AppliedStateId = inherited?.AppliedStateId; // Never take ownership of a manual restriction.
                else hold.AppliedStateId = await _maintenance.AppendUnitStateAsync(actor.DepartmentId, order.TargetUnitId.Value, await HoldStateAsync(actor.DepartmentId, order.TargetUnitId.Value), Now, actor.UserId);
            }
            else
            {
                if (_inventoryMaintenance == null) throw new WorkOrderException(503, "MaintenanceUnavailable");
                var applied = await _inventoryMaintenance.Value.ApplyHoldAsync(InventoryActor(actor), order.Id, order.InventoryAssetId);
                events.AddRange(applied.OutboxIds);
                var inherited = holds.FirstOrDefault(h => h.AppliedAssetRevision == applied.Revision);
                hold.PreviousState = inherited?.PreviousState ?? applied.State;
                hold.AppliedAssetRevision = applied.State == (int)InventoryAssetStatus.OutForRepair ? inherited?.AppliedAssetRevision : applied.Revision;
            }
            if (unattended) await _store.AllocateAsync(hold);
            else { hold.Content = JsonConvert.SerializeObject(new WorkOrderHoldContent { Reason = reason }); await SaveAsync(actor, hold, true); }
            await MaintenanceEventAsync(order, WorkflowTriggerEventType.WorkOrderSafetyHoldApplied, events, holdId: hold.Id);
        }
        /// <summary>
        /// A unit already out of service, unavailable or in maintenance: the built-in statuses, or a custom status whose
        /// base type means that. Only the built-in Out of Service counted before, so a hold overwrote a department's own
        /// "In Shop" status and later restored over it.
        /// </summary>
        /// <summary>
        /// The status a safety hold puts the unit in: its own status set's Maintenance option, else its Unavailable one
        /// (first by order), else the built-in Out of Service. A unit on a custom set no longer gets a built-in value
        /// outside it.
        /// </summary>
        private async Task<int> HoldStateAsync(int departmentId, int unitId)
        {
            var resolved = _maintenanceUnits != null
                ? await _maintenanceUnits.ResolveUnitStatusAsync(departmentId, unitId, new[] { ActionBaseTypes.Maintenance, ActionBaseTypes.Unavailable })
                : null;
            return resolved ?? (int)UnitStateTypes.OutOfService;
        }
        private async Task<bool> IsOutOfServiceStateAsync(int departmentId, int state)
        {
            if (state == (int)UnitStateTypes.OutOfService) return true;
            var baseTypes = _maintenanceUnits != null ? await _maintenanceUnits.GetCustomUnitStateBaseTypesAsync(departmentId) : null;
            return UnitCallInvolvement.Classify(state, baseTypes) == Resgrid.Model.Reporting.AvailabilityClass.Unavailable;
        }
        public async Task ReleaseHoldAsync(ChecklistActor actor, string holdId, WorkOrderReleaseInput input)
        {
            if (input == null) throw new WorkOrderException(400, "InvalidInput");
            Text(input.Evidence, 4000, true); Text(input.Qualification, 2000, true); RequireMaintenanceStore();
            await TransactionAsync(actor, async events =>
            {
                var hold = await _store.GetAsync<WorkOrderSafetyHold>(actor.DepartmentId, holdId);
                if (hold?.WorkOrderId == null) throw new WorkOrderException(404, "Unavailable");
                var order = await ReadOrderAsync(actor, hold.WorkOrderId); await RevealAsync(actor, hold); Revision(hold, input.Revision);
                if (hold.ReleasedOn.HasValue || !await _authorization.CanManageAsync(actor, order.TargetGroupId)) throw new WorkOrderException(409, "PermissionRequired");
                if (actor.UserId == order.CompletedBy || actor.UserId == hold.CreatedBy) throw new WorkOrderException(403, "IndependentReleaseRequired");
                var others = (await _maintenance.ActiveHoldsAsync(actor.DepartmentId, hold.UnitId, hold.AssetId)).Where(h => h.Id != hold.Id).ToList();
                if (input.RestoreState && others.Count == 0 && hold.PreviousState.HasValue)
                {
                    if (hold.UnitId.HasValue && hold.AppliedStateId.HasValue)
                    {
                        var current = await _maintenance.LatestUnitStateAsync(actor.DepartmentId, hold.UnitId.Value);
                        // Still the hold's own row (whichever out-of-service status it wrote) and nothing appended since.
                        if (current?.UnitStateId == hold.AppliedStateId && await _maintenance.LastAppendedUnitStateIdAsync(actor.DepartmentId, hold.UnitId.Value) == hold.AppliedStateId)
                        { await AutomatedTargetAsync(actor, hold.UnitId, order.TargetGroupId, null); await _maintenance.AppendUnitStateAsync(actor.DepartmentId, hold.UnitId.Value, hold.PreviousState.Value, Now, actor.UserId); hold.StateRestored = true; }
                    }
                    else if (hold.AssetId != null && hold.AppliedAssetRevision.HasValue && _inventoryMaintenance != null)
                    {
                        var restored = await _inventoryMaintenance.Value.ApplyHoldAsync(InventoryActor(actor), order.Id, hold.AssetId, hold.PreviousState, hold.AppliedAssetRevision, true);
                        hold.StateRestored = restored != null; if (restored != null) events.AddRange(restored.OutboxIds);
                    }
                }
                var content = Decode<WorkOrderHoldContent>(hold.Content); content.ReleaseEvidence = input.Evidence; content.Qualification = input.Qualification;
                hold.Content = JsonConvert.SerializeObject(content); hold.ReleasedOn = Now; hold.ReleasedBy = actor.UserId; hold.Revision++; await SaveAsync(actor, hold);
                await ChangedAsync(actor, order, WorkOrderActivityType.SafetyReleased, events, input.Evidence);
                await MaintenanceEventAsync(order, WorkflowTriggerEventType.WorkOrderSafetyHoldReleased, events, holdId: hold.Id); return true;
            }, safetyRelease: true);
        }
        /// <summary>
        /// Every WorkOrder* audit type is readiness history (ReadinessHistoryFields.AuditTypes), whose Data ADP seals in an enrolled
        /// department: insert the row first, then write Data through the protected-write path (the ActivityAsync and policy pattern).
        /// </summary>
        private async Task ProtectedAuditAsync(ChecklistActor actor, AuditLogTypes type, string objectId, string message, object data, bool successful = true)
        {
            var audit = await _audit.InsertAsync(new AuditLog { DepartmentId = actor.DepartmentId, ObjectDepartmentId = actor.DepartmentId, UserId = actor.UserId, ObjectId = objectId,
                LogType = (int)type, LoggedOn = Now, Successful = successful, Message = message, ServerName = Environment.MachineName }, CancellationToken.None);
            audit.Data = JsonConvert.SerializeObject(data);
            var protection = await _write.Value.PrepareRecordsEntityWriteAsync(actor.DepartmentId, audit, null, audit.AuditLogId.ToString(CultureInfo.InvariantCulture), ReadinessHistoryFields.Audits, null, actor.GrantToken, actor.UserId, false);
            if (protection?.Success != true || protection.IsProtected && !ProtectedDataEnvelope.HasEnvelopePrefix(audit.Data)) throw new WorkOrderException(403, "ProtectedDataRequired");
            await _audit.UpdateAsync(audit, CancellationToken.None);
        }
        /// <summary>
        /// Workflow trigger 298: routing facts only (ids, target, priority, outcome, when the failure was recorded); never the
        /// checklist answers or the work-order text. AggregateId is the intent id (36 characters).
        /// </summary>
        private async Task FailureReviewEventAsync(WorkOrderFailureIntent intent, string orderId, List<long> events)
        {
            var unitId = intent.TargetType == (int)ChecklistTargetType.Unit && int.TryParse(intent.TargetId, out var u) ? (int?)u : null;
            var entry = await _outbox.EnqueueAsync(intent.DepartmentId, "WorkOrders", new DomainEventEnvelope
            {
                EventName = nameof(WorkflowTriggerEventType.WorkOrderFailureReviewResolved), AggregateType = "WorkOrderFailureIntent", AggregateId = intent.Id,
                AggregateVersion = intent.Revision, Trigger = WorkflowTriggerEventType.WorkOrderFailureReviewResolved, OccurredOn = Now,
                Payload = new
                {
                    WorkOrderId = orderId, FailureIntentId = intent.Id, intent.CompletionId, intent.ItemId,
                    Resolution = (int)(orderId == null ? FailureReviewResolution.Dismissed : FailureReviewResolution.WorkOrderCreated),
                    RecordedOn = intent.CreatedOn, intent.Priority, TargetUnitId = unitId, intent.TargetGroupId,
                    InventoryAssetId = intent.TargetType == (int)ChecklistTargetType.InventoryAsset ? intent.TargetId : null
                }
            });
            events.Add(entry.DomainEventOutboxId);
        }
        private async Task MaintenanceEventAsync(WorkOrder order, WorkflowTriggerEventType trigger, List<long> events, string holdId = null, string recurrenceId = null)
        {
            var entry = await _outbox.EnqueueAsync(order.DepartmentId, "WorkOrders", new DomainEventEnvelope { EventName = trigger.ToString(), AggregateType = "WorkOrder", AggregateId = Key(order), AggregateVersion = order.Revision, Trigger = trigger, OccurredOn = Now,
                Payload = new { WorkOrderId = order.Id, order.Revision, order.Status, order.Priority, order.TargetUnitId, order.TargetGroupId, order.InventoryAssetId, order.AssignedToRoleId, order.DueOn, HoldId = holdId, RecurrenceId = recurrenceId } });
            events.Add(entry.DomainEventOutboxId);
        }
    }
}
