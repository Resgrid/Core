using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Services
{
	public sealed partial class WorkOrdersService : IWorkOrdersService, IWorkOrderMaintenanceService, IWorkOrderReportingService, IWorkOrderOperationsService
	{
		private readonly IWorkOrderRepository _store;
		private readonly IWorkOrderAuthorizationService _authorization;
		private readonly IReadinessAccessService _access;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IDomainEventOutboxService _outbox;
		private readonly Lazy<IProtectedReadService> _read;
		private readonly Lazy<IProtectedWriteService> _write;
		private readonly IRecordAttachmentScanner _scanner;
		private readonly TimeProvider _clock;
		private readonly IWorkOrderMaintenanceRepository _maintenance;
		private readonly Lazy<IInventoryWorkOrderAdapter> _inventoryMaintenance;
		private readonly IChecklistRepository _checklists;
		private readonly IChecklistAssetSource _maintenanceAssets;
		private readonly IUnitsService _maintenanceUnits;
		private readonly Lazy<IInventoryCatalogService> _inventoryCatalog;
		private readonly IDocumentNumberingService _documentNumbering;
		public WorkOrdersService(IWorkOrderRepository store, IWorkOrderAuthorizationService authorization, IReadinessAccessService access, IUnitOfWork uow,
			IAuditLogsRepository audit, IDomainEventOutboxService outbox, Lazy<IProtectedReadService> read, Lazy<IProtectedWriteService> write, IRecordAttachmentScanner scanner, TimeProvider clock = null,
			IWorkOrderMaintenanceRepository maintenance = null, Lazy<IInventoryWorkOrderAdapter> inventoryMaintenance = null, IChecklistRepository checklists = null,
			IChecklistAssetSource maintenanceAssets = null, IUnitsService maintenanceUnits = null, Lazy<IInventoryCatalogService> inventoryCatalog = null,
			IDocumentNumberingService documentNumbering = null)
		{ _store = store; _authorization = authorization; _access = access; _uow = uow; _audit = audit; _outbox = outbox; _read = read; _write = write; _scanner = scanner; _clock = clock ?? TimeProvider.System;
			_maintenance = maintenance; _inventoryMaintenance = inventoryMaintenance; _checklists = checklists; _maintenanceAssets = maintenanceAssets; _maintenanceUnits = maintenanceUnits; _inventoryCatalog = inventoryCatalog; _documentNumbering = documentNumbering; }
		private DateTime Now => _clock.GetUtcNow().UtcDateTime;
		/// <summary>
		/// Numbers a new work order: NumberYear/NumberSequence (unique, ordered) in the department's numbering year (setting 117,
		/// department-local, a fiscal year when one is set), and DisplayNumber in the department's own pattern or the built-in
		/// WO-{year}-{sequence:D6}. Runs under the department lock NextNumberAsync requires.
		/// </summary>
		private async Task NumberAsync(WorkOrder order, int departmentId)
		{
			var now = Now;
			order.NumberYear = _documentNumbering == null ? now.Year : await _documentNumbering.GetNumberingYearAsync(departmentId, DocumentNumberKinds.WorkOrder, now);
			order.NumberSequence = await _store.NextNumberAsync(departmentId, order.NumberYear);
			order.DisplayNumber = _documentNumbering == null ? null
				: await _documentNumbering.TakeCustomNumberAsync(departmentId, DocumentNumberKinds.WorkOrder, now);
			if (order.DisplayNumber != null)
				return;
			if (_documentNumbering != null)
				order.NumberSequence = Math.Max(order.NumberSequence, await _documentNumbering.GetBuiltInFloorAsync(departmentId, DocumentNumberKinds.WorkOrder, now));


			for (var attempt = 0; attempt < DepartmentNumberAllocation.MaximumAttempts; attempt++)
			{
				var number = DocumentNumbering.LegacyWorkOrderNumber(order.NumberYear, order.NumberSequence);
				if (_documentNumbering == null || await _documentNumbering.TryReserveAsync(departmentId, DocumentNumberKinds.WorkOrder, number))
				{
					order.DisplayNumber = number;
					return;
				}
				order.NumberSequence = checked(order.NumberSequence + 1);
			}
			throw new InvalidOperationException("The work order numbering scope has too many occupied values.");
		}
		private sealed class StoredContent { public WorkOrderContent Fields { get; set; } public string RequestHash { get; set; } }
		private static T Decode<T>(string value) => JsonConvert.DeserializeObject<T>(value ?? "{}");
		private static string Key(WorkOrderRow row) => row.Id;
		private static void Revision(WorkOrderRow row, int revision) { if (row.Revision != revision) throw new WorkOrderException(409, "Conflict"); }
		private static void Text(string value, int limit, bool required = false) { if (value?.Length > limit || required && string.IsNullOrWhiteSpace(value)) throw new WorkOrderException(400, "InvalidInput"); }
		private static void Money(decimal? value) { if (value < 0 || value > 100000000m || value.HasValue && decimal.Round(value.Value, 2) != value.Value) throw new WorkOrderException(400, "InvalidInput"); }
		private static bool Terminal(WorkOrder row) => row.Status is 6 or 7 or 8 or 9;
		private async Task RequireWriteAsync(ChecklistActor actor)
		{
			await _authorization.RequireMemberAsync(actor);
			if (!await _access.CanUseMaintenanceAsync(actor.DepartmentId)) throw new WorkOrderException(402, "ReadinessProRequired");
		}
		private async Task<WorkOrder> ReadOrderAsync(ChecklistActor actor, string id)
		{
			await _authorization.RequireMemberAsync(actor);
			var row = Guid.TryParseExact(id, "D", out _) ? await _store.GetAsync<WorkOrder>(actor.DepartmentId, id) : null;
			if (row == null || row.IsDeleted || !(await _authorization.ScopeAsync(actor)).Allows(row)) throw new WorkOrderException(404, "Unavailable");
			return await RevealOrderAsync(actor, row);
		}
		private async Task<T> RevealAsync<T>(ChecklistActor actor, T row, bool display = false) where T : WorkOrderRow
		{
			await RevealAllAsync(actor, new[] { row }, display);
			return row;
		}
		// One broker round trip per batch; the outcome is all-or-nothing exactly like the single-row path.
		/// <summary>
		/// <paramref name="display"/> is for list and readiness pages: a mixed row then shows its metadata without a grant and
		/// its private members as redacted (a read-only copy) instead of failing. Never pass it for a row that is edited,
		/// written or totalled (labour cost uses the private rate).
		/// </summary>
		private async Task<IReadOnlyList<T>> RevealAllAsync<T>(ChecklistActor actor, IReadOnlyList<T> rows, bool display = false) where T : WorkOrderRow
		{
			if (rows.Any(row => row == null || row.DepartmentId != actor.DepartmentId)) throw new WorkOrderException(404, "Unavailable");
			if (rows.Count == 0 || !WorkOrderTables.IsProtected(typeof(T))) return rows; // Configuration content is never sealed.
			var unsealed = rows.Where(Unsealed).ToHashSet();
			var result = await _read.Value.ResolveRecordsEntitiesForReadAsync(actor.DepartmentId, rows.Select(row => (row, Key(row))).ToList(), WorkOrderTables.Fields<T>(), actor.GrantToken, actor.UserId);
			if (display && rows.All(row => row is ISplitContentRow) && DisplayCopies(rows, result, unsealed)) return rows;
			if (result == null || result.RedactedFields.Count > 0 || result.IsProtected && unsealed.Count > 0) throw new WorkOrderException(403, "ProtectedDataRequired");
			// A mixed table's private members come back from ProtectedContent into the one Content document.
			foreach (var row in rows) SplitContent.MergeStored(row as ISplitContentRow);
			return rows;
		}
		private async Task SaveAsync<T>(ChecklistActor actor, T row, bool insert = false) where T : WorkOrderRow
		{
			row.UpdatedOn = Now;
			if (insert) { var content = row.Content; row.Content = null; await _store.AllocateAsync(row); row.Content = content; }
			// A mixed table stores its private members apart (ProtectedContent, the ADP slot) and its metadata in Content.
			var split = row is ISplitContentRow parts ? SplitContent.PrepareWrite(parts) : (SplitContentWrite?)null;
			if (split?.Allowed == false) throw new WorkOrderException(403, "ProtectedDataRequired");
			try
			{
				if (WorkOrderTables.IsProtected(typeof(T)))
				{
					var result = await _write.Value.PrepareRecordsEntityWriteAsync(actor.DepartmentId, row, (T)null, Key(row), WorkOrderTables.Fields<T>(), () => row.IsProtected = true, actor.GrantToken, actor.UserId, false);
					if (result?.Success != true || result.IsProtected && (split == null ? !ProtectedDataEnvelope.HasEnvelopePrefix(row.Content) : Unsealed(row))) throw new WorkOrderException(403, "ProtectedDataRequired");
				}
				await _store.WriteAsync(row);
			}
			catch
			{
				split?.Undo(row as ISplitContentRow);
				throw;
			}
			split?.Done(row as ISplitContentRow);
		}
		/// <summary>Display reveal of mixed rows: each row is merged when it was opened, and redacted to a read-only copy otherwise.</summary>
		private static bool DisplayCopies<T>(IReadOnlyList<T> rows, ProtectedReadResult result, HashSet<T> unsealed) where T : WorkOrderRow
		{
			foreach (var row in rows)
			{
				var split = (ISplitContentRow)row;
				if (result == null || result.IsProtected && unsealed.Contains(row) || SplitContent.IsSealed(split.ProtectedContent)) SplitContent.RedactForDisplay(split);
				else SplitContent.MergeStored(split);
			}
			return true;
		}
		/// <summary>True when the row holds protected text outside an envelope (a mixed table: any private member in plaintext).</summary>
		private static bool Unsealed<T>(T row) where T : WorkOrderRow => row is ISplitContentRow split ? SplitContent.CarriesUnsealedPrivate(split)
			: WorkOrderTables.Fields<T>().Values.Select(field => field.Get(row)).Any(value => !string.IsNullOrEmpty(value) && !ProtectedDataEnvelope.HasEnvelopePrefix(value));
		private T New<T>(ChecklistActor actor, string orderId = null) where T : WorkOrderRow, new() => new T { DepartmentId = actor.DepartmentId, WorkOrderId = orderId, CreatedBy = actor.UserId, CreatedOn = Now, UpdatedOn = Now };
		private async Task<T> TransactionAsync<T>(ChecklistActor actor, Func<List<long>, Task<T>> command, bool safetyRelease = false)
		{
			if (safetyRelease) await _authorization.RequireMemberAsync(actor); else await RequireWriteAsync(actor);
			if (_uow.Transaction != null) throw new InvalidOperationException("Work-order commands own their transaction.");
			var events = new List<long>(); T result;
			try
			{
				await _uow.CreateOrGetConnectionAsync(CancellationToken.None); await _store.LockDepartmentAsync(actor.DepartmentId);
				if (safetyRelease) await _authorization.RequireMemberAsync(actor); else await RequireWriteAsync(actor); result = await command(events); _uow.CommitChanges();
			}
			catch (Resgrid.Model.Inventories.InventoryException ex) { _uow.DiscardChanges(); throw new WorkOrderException(ex.StatusCode, ex.StatusCode == 403 ? "InventoryPermissionRequired" : ex.StatusCode == 402 ? "ReadinessProRequired" : "InventoryOperationFailed"); }
			catch { _uow.DiscardChanges(); throw; }
			await _outbox.DispatchAfterCommitAsync(events); return result;
		}
		private async Task<string> ActivityAsync(ChecklistActor actor, WorkOrder row, WorkOrderActivityType type, string note = null, int? oldStatus = null, int? newStatus = null, WorkOrderContent snapshot = null, DateTime? previousDue = null)
		{
			var activity = New<WorkOrderActivity>(actor, row.Id); activity.Revision = row.Revision; activity.ActivityType = (int)type; activity.OldStatus = oldStatus; activity.NewStatus = newStatus;
			activity.Content = JsonConvert.SerializeObject(new { Note = note, Snapshot = snapshot, row.ResponseDueOn, row.RepairDueOn, row.ResponseOn, row.SlaPolicyRevision, OriginalDueOn = previousDue, RevisedDueOn = type == WorkOrderActivityType.Deferred ? row.DueOn : null, AssignedToUserId = type == WorkOrderActivityType.Assigned ? row.AssignedToUserId : null, AssignedToRoleId = type == WorkOrderActivityType.Assigned ? row.AssignedToRoleId : null }); await SaveAsync(actor, activity, true);
			var audit = await _audit.InsertAsync(new AuditLog { DepartmentId = actor.DepartmentId, ObjectDepartmentId = actor.DepartmentId, UserId = actor.UserId, ObjectId = Key(row),
				LogType = (int)AuditLogTypes.WorkOrderChanged, LoggedOn = Now, Successful = true, Message = "WorkOrderChanged", ServerName = Environment.MachineName }, CancellationToken.None);
			audit.Data = JsonConvert.SerializeObject(new { row.Id, row.Revision, ActivityId = activity.Id, ActivityType = (int)type, OldStatus = oldStatus, NewStatus = newStatus });
			var protection = await _write.Value.PrepareRecordsEntityWriteAsync(actor.DepartmentId, audit, null, audit.AuditLogId.ToString(CultureInfo.InvariantCulture), ReadinessHistoryFields.Audits, null, actor.GrantToken, actor.UserId, false);
			if (protection?.Success != true || protection.IsProtected && !ProtectedDataEnvelope.HasEnvelopePrefix(audit.Data)) throw new WorkOrderException(403, "ProtectedDataRequired");
			await _audit.UpdateAsync(audit, CancellationToken.None);
			return activity.Id;
		}
		private async Task EventAsync(WorkOrder row, WorkflowTriggerEventType? trigger, List<long> events, int? oldStatus = null, string activityId = null, int? approvalState = null)
		{
			await _store.CaptureReportSnapshotAsync(row, Now, activityId);
			var entry = await _outbox.EnqueueAsync(row.DepartmentId, "WorkOrders", new DomainEventEnvelope { EventName = trigger?.ToString() ?? "WorkOrderUpdated", AggregateType = "WorkOrder", AggregateId = Key(row), AggregateVersion = row.Revision,
				Trigger = trigger, OccurredOn = Now, CorrelationId = row.RequestId,
				Payload = new { WorkOrderId = row.Id, row.Revision, row.Status, row.Priority, row.TargetUnitId, row.TargetGroupId, row.InventoryAssetId, row.AssignedToRoleId, row.DueOn, row.ResponseDueOn, row.RepairDueOn, row.ResponseBreachedOn, row.RepairBreachedOn, ApprovalState = approvalState, OldStatus = oldStatus } });
			events.Add(entry.DomainEventOutboxId);
		}
		private async Task ChangedAsync(ChecklistActor actor, WorkOrder row, WorkOrderActivityType type, List<long> events, string note = null, int? previous = null, WorkflowTriggerEventType? trigger = null, DateTime? previousDue = null)
		{
			var snapshot = Decode<StoredContent>(row.Content).Fields;
			row.Revision++; await SaveAsync(actor, row);
			var activityId = await ActivityAsync(actor, row, type, note, previous, previous.HasValue ? row.Status : null, snapshot, previousDue);
			await EventAsync(row, trigger, events, previous, activityId, (int?)snapshot?.Approval?.State);
		}
		private static void Validate(WorkOrderInput input)
		{
			if (input?.Content == null || !Guid.TryParseExact(input.RequestId, "D", out _) || !Enum.IsDefined(input.Type) || !Enum.IsDefined(input.Priority)) throw new WorkOrderException(400, "InvalidInput");
			var c = input.Content; Text(c.Title, 200, true); Text(c.Description, 20000); Text(c.LocationText, 1000); Text(c.CostCenter, 200);
			foreach (var v in new[] { c.VendorDetails, c.WarrantyReference, c.ProcedureReference, c.ProcedureVersion, c.PermitReference, c.IsolationReference, c.QualifiedPersonnel, c.Resolution, c.Cause, c.VerificationEvidence }) Text(v, 4000);
			Money(c.EstimatedCost); Money(c.ApprovedCost);
			if (c.Steps == null || c.Steps.Count > 100 || c.Steps.Any(s => s == null || string.IsNullOrWhiteSpace(s.Text) || s.Text.Length > 1000)) throw new WorkOrderException(400, "InvalidInput");
			if (input.DueOn.HasValue && (input.DueOn.Value.Year < 2000 || input.DueOn.Value.Year > 2200)) throw new WorkOrderException(400, "InvalidInput");
			if (input.DueOn.HasValue) input.DueOn = DateTime.SpecifyKind(input.DueOn.Value, DateTimeKind.Utc);
		}
		private static void Apply(WorkOrder row, WorkOrderInput input) { row.Type = (int)input.Type; row.Priority = (int)input.Priority; row.TargetUnitId = input.TargetUnitId; row.TargetGroupId = input.TargetGroupId; row.InventoryAssetId = input.InventoryAssetId; row.DueOn = input.DueOn; row.SetUnitOutOfService = input.SetUnitOutOfService; }
		// The out-of-service request is part of a retry's identity only when set, so requests stored before it existed hash as they did.
		private static string Fingerprint(WorkOrderInput input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { input.Type, input.Priority, input.TargetUnitId, input.TargetGroupId, input.InventoryAssetId, input.DueOn, input.Content })
			+ (input.SetUnitOutOfService ? "|unit-out-of-service" : ""))));
		public Task<WorkOrderDetail> CreateAsync(ChecklistActor actor, WorkOrderInput input) => CreateAsync(actor, input, null);
		public async Task<string> OrderIdForRequestAsync(ChecklistActor actor, string requestId)
		{
			await _authorization.RequireMemberAsync(actor);
			if (!Guid.TryParseExact(requestId, "D", out _)) return null;
			var row = await _store.RequestAsync(actor.DepartmentId, requestId);
			return row == null || row.IsDeleted || !(await _authorization.ScopeAsync(actor)).Allows(row) ? null : row.Id;
		}
		private async Task<WorkOrderDetail> CreateAsync(ChecklistActor actor, WorkOrderInput input, string previewCurrency)
		{
			if (input?.Content?.Approval != null) throw new WorkOrderException(400, "InvalidInput");
			Validate(input); await RequireWriteAsync(actor); await _authorization.ValidateTargetAsync(actor, input);
			var id = await TransactionAsync(actor, async events =>
			{
				await _authorization.ValidateTargetAsync(actor, input);
				if ((input.Content.ApprovedCost.HasValue || !string.IsNullOrEmpty(input.Content.VerificationEvidence) || !string.IsNullOrEmpty(input.Content.Resolution)) && !await _authorization.CanManageAsync(actor, input.TargetGroupId)) throw new WorkOrderException(403, "PermissionRequired");
				var existing = await _store.RequestAsync(actor.DepartmentId, input.RequestId);
				if (existing != null)
				{
					if (existing.CreatedBy != actor.UserId) throw new WorkOrderException(409, "Conflict");
					existing = await RevealAsync(actor, existing);
					var saved = Decode<StoredContent>(existing.Content);
					input.Content.Currency = saved.Fields.Currency;
					if (saved.RequestHash != Fingerprint(input)) throw new WorkOrderException(409, "Conflict");
					return existing.Id;
				}
				input.Content.Currency = await DepartmentCurrencyAsync(actor.DepartmentId);
				if (previewCurrency != null && previewCurrency != input.Content.Currency) throw new WorkOrderException(409, "BulkPreviewChanged");
				var hash = Fingerprint(input);
				var row = New<WorkOrder>(actor); row.CurrencyCode = input.Content.Currency; row.RequestId = input.RequestId; await NumberAsync(row, actor.DepartmentId); Apply(row, input);
				row.OriginalDueOn = row.DueOn; row.Content = JsonConvert.SerializeObject(new StoredContent { Fields = input.Content, RequestHash = hash });
				if (input.Content.ApprovedCost.HasValue && (await ReadPolicyAsync(actor)).ApprovalsEnabled) throw new WorkOrderException(409, "SpendingApprovalRequired");
				await PinSlaAsync(row);
				await SaveAsync(actor, row, true);
				var activityId = await ActivityAsync(actor, row, WorkOrderActivityType.Created, snapshot: input.Content);
				await EventAsync(row, WorkflowTriggerEventType.WorkOrderCreated, events, activityId: activityId);
				if (row.SetUnitOutOfService) await HoldUnitForOrderAsync(actor, row, events);
				return row.Id;
			});
			return await GetAsync(actor, id);
		}
		public async Task UpdateAsync(ChecklistActor actor, string id, WorkOrderInput input)
		{
			Validate(input);
			await TransactionAsync(actor, async events =>
			{
				var row = await ReadOrderAsync(actor, id); Revision(row, input.Revision); var manage = await _authorization.CanManageAsync(actor, row.TargetGroupId);
				if (Terminal(row) || row.Status == (int)WorkOrderStatus.Completed || !manage && (row.Status != 0 || row.CreatedBy != actor.UserId)) throw new WorkOrderException(403, "PermissionRequired");
				await _authorization.ValidateTargetAsync(actor, input);
				if (manage && !await _authorization.CanManageAsync(actor, input.TargetGroupId)) throw new WorkOrderException(403, "PermissionRequired");
				var document = Decode<StoredContent>(row.Content);
                input.Content.Currency = document.Fields.Currency;
                if (input.DueOn != row.DueOn) throw new WorkOrderException(409, "UseDueDeferral");
                if ((row.TargetUnitId != input.TargetUnitId || row.InventoryAssetId != input.InventoryAssetId)
                    && (row.RecurrenceVersionId != null || _maintenance != null && (await ChildrenAsync<WorkOrderSafetyHold>(actor, id)).Any(h => !h.ReleasedOn.HasValue)))
                    throw new WorkOrderException(409, "TargetUnavailable");
				if (row.StartedOn.HasValue && (document.Fields.SafetyCritical && !input.Content.SafetyCritical || document.Fields.HazardousWork && !input.Content.HazardousWork)) throw new WorkOrderException(409, "SafetyRequirements");
				if (!manage && (input.Content.ApprovedCost.HasValue && input.Content.ApprovedCost != document.Fields.ApprovedCost || input.Content.Resolution != document.Fields.Resolution || input.Content.VerificationEvidence != document.Fields.VerificationEvidence)) throw new WorkOrderException(403, "PermissionRequired");
				if (!manage) { input.Content.ApprovedCost = document.Fields.ApprovedCost; input.SetUnitOutOfService = row.SetUnitOutOfService; }
				input.Content.Approval = document.Fields.Approval;
				if ((await ReadPolicyAsync(actor)).ApprovalsEnabled && input.Content.ApprovedCost != document.Fields.ApprovedCost) throw new WorkOrderException(409, "SpendingApprovalRequired");
				var oldPriority = row.Priority; var wasOutOfService = row.SetUnitOutOfService;
				document.Fields = input.Content; row.Content = JsonConvert.SerializeObject(document); Apply(row, input);
				if (oldPriority != row.Priority)
				{
					// Re-pinning recomputes the due dates for the new priority. A breach that already happened stays
					// recorded, so history keeps it and SlaDueAsync does not pick the order up and emit it a second time.
					var responseBreachedOn = row.ResponseBreachedOn; var repairBreachedOn = row.RepairBreachedOn;
					await PinSlaAsync(row);
					row.ResponseBreachedOn = responseBreachedOn; row.RepairBreachedOn = repairBreachedOn;
				}
				await ChangedAsync(actor, row, WorkOrderActivityType.Updated, events);
				// Newly asked for: hold the unit. Clearing the request leaves an existing hold for its independent release.
				if (row.SetUnitOutOfService && !wasOutOfService) await HoldUnitForOrderAsync(actor, row, events);
				return true;
			});
		}
		public static WorkOrderStatus[] NextStatuses(WorkOrderStatus current) => current switch
		{
			WorkOrderStatus.Requested => new[] { WorkOrderStatus.Accepted, WorkOrderStatus.Rejected, WorkOrderStatus.Duplicate, WorkOrderStatus.Cancelled },
			WorkOrderStatus.Accepted => new[] { WorkOrderStatus.Cancelled },
			WorkOrderStatus.Assigned => new[] { WorkOrderStatus.InProgress, WorkOrderStatus.OnHold, WorkOrderStatus.Completed, WorkOrderStatus.Cancelled },
			WorkOrderStatus.InProgress => new[] { WorkOrderStatus.OnHold, WorkOrderStatus.Completed, WorkOrderStatus.Cancelled },
			WorkOrderStatus.OnHold => new[] { WorkOrderStatus.InProgress, WorkOrderStatus.Completed, WorkOrderStatus.Cancelled },
			WorkOrderStatus.Completed => new[] { WorkOrderStatus.Closed, WorkOrderStatus.InProgress },
			WorkOrderStatus.Closed or WorkOrderStatus.Rejected or WorkOrderStatus.Duplicate or WorkOrderStatus.Cancelled => new[] { WorkOrderStatus.Accepted },
			_ => Array.Empty<WorkOrderStatus>()
		};
		public async Task TransitionAsync(ChecklistActor actor, string id, WorkOrderTransition input)
		{
			if (input == null || !Enum.IsDefined(input.Status)) throw new WorkOrderException(400, "InvalidInput");
			Text(input.Reason, 4000); Text(input.Resolution, 4000); Text(input.Cause, 4000); Text(input.VerificationEvidence, 4000);
			await TransactionAsync(actor, async events =>
			{
				var row = await ReadOrderAsync(actor, id); Revision(row, input.Revision); var old = row.Status;
				if (!NextStatuses((WorkOrderStatus)old).Contains(input.Status)) throw new WorkOrderException(409, "InvalidTransition");
				var manage = await _authorization.CanManageAsync(actor, row.TargetGroupId); var contribute = await _authorization.CanContributeAsync(actor, row);
				var technicianStep = input.Status is WorkOrderStatus.InProgress or WorkOrderStatus.OnHold or WorkOrderStatus.Completed;
				if (!manage && (!contribute || !technicianStep || old == (int)WorkOrderStatus.Completed)) throw new WorkOrderException(403, "PermissionRequired");
                var document = Decode<StoredContent>(row.Content); var c = document.Fields;
				if (input.Status is WorkOrderStatus.InProgress or WorkOrderStatus.Completed or WorkOrderStatus.Closed) await RequireSpendingAsync(actor, row);
				if (input.Status == WorkOrderStatus.Accepted && !row.ResponseOn.HasValue) row.ResponseOn = Now;
                if (Terminal(row) && input.Status == WorkOrderStatus.Accepted) await RecurrenceReopenedAsync(actor, row, input.Reason, events);
				if (input.Status is WorkOrderStatus.OnHold or WorkOrderStatus.Cancelled or WorkOrderStatus.Rejected or WorkOrderStatus.Duplicate || Terminal(row) || old == (int)WorkOrderStatus.Completed && input.Status == WorkOrderStatus.InProgress) Text(input.Reason, 4000, true);
				if (input.Status == WorkOrderStatus.Duplicate)
				{
					if (input.DuplicateOfId == null || input.DuplicateOfId == id) throw new WorkOrderException(400, "InvalidInput");
					var canonical = await ReadOrderAsync(actor, input.DuplicateOfId);
					if (canonical.Status == (int)WorkOrderStatus.Duplicate) throw new WorkOrderException(409, "InvalidTransition");
					row.DuplicateOfId = canonical.Id;
				}
				if (input.Status == WorkOrderStatus.Accepted) { row.TriagedOn = Now; row.ClosedOn = null; row.CompletedOn = null; row.CompletedBy = null; row.VerifiedBy = null; row.DuplicateOfId = null; foreach (var step in c.Steps) step.Completed = false; row.AssignmentAcceptedOn = null; row.AssignmentAcceptedBy = null; c.Resolution = null; c.Cause = null; c.VerificationEvidence = null; }
				if (input.Status is WorkOrderStatus.InProgress or WorkOrderStatus.Completed)
				{
					if (!row.AssignmentAcceptedOn.HasValue) throw new WorkOrderException(409, "AcceptAssignmentFirst");
					if (c.HazardousWork && new[] { c.ProcedureReference, c.ProcedureVersion, c.PermitReference, c.IsolationReference, c.QualifiedPersonnel }.Any(string.IsNullOrWhiteSpace)) throw new WorkOrderException(409, "SafetyRequirements");
				}
				if (input.Status == WorkOrderStatus.InProgress)
				{
					if (old == (int)WorkOrderStatus.Completed) { foreach (var step in c.Steps) step.Completed = false; c.Resolution = null; c.Cause = null; }
					row.StartedOn ??= Now; row.CompletedOn = null; row.CompletedBy = null; row.ClosedOn = null; row.VerifiedBy = null; c.VerificationEvidence = null;
				}
				if (input.Status == WorkOrderStatus.Completed)
				{
					Text(input.Resolution, 4000, true); Text(input.Cause, 4000, true);
					if (c.Steps.Any(s => !s.Completed) && !input.ConfirmTasksComplete) throw new WorkOrderException(409, "TasksIncomplete");
					foreach (var step in c.Steps) step.Completed = true;
					c.Resolution = input.Resolution; c.Cause = input.Cause; row.CompletedOn = Now; row.CompletedBy = actor.UserId;
				}
				if (input.Status == WorkOrderStatus.Closed)
				{
					Text(input.VerificationEvidence, 4000, true);
					if ((c.SafetyCritical || c.HazardousWork) && row.CompletedBy == actor.UserId) throw new WorkOrderException(403, "IndependentVerificationRequired");
					c.VerificationEvidence = input.VerificationEvidence; row.VerifiedBy = actor.UserId; row.ClosedOn = Now;
				}
				row.Status = (int)input.Status; row.Content = JsonConvert.SerializeObject(document);
				if ((int)input.Status >= 5) await RequireNoPendingPartsAsync(actor, row.Id);
                var responseBreach = !row.ResponseBreachedOn.HasValue && row.ResponseDueOn < row.ResponseOn;
                var repairBreach = !row.RepairBreachedOn.HasValue && row.RepairDueOn < row.CompletedOn;
                if (responseBreach) row.ResponseBreachedOn = Now; if (repairBreach) row.RepairBreachedOn = Now;
                await ChangedAsync(actor, row, WorkOrderActivityType.StatusChanged, events, input.Reason, old, WorkflowTriggerEventType.WorkOrderStatusChanged);
                if (responseBreach || repairBreach) await EventAsync(row, WorkflowTriggerEventType.WorkOrderSlaBreached, events); await RecurrenceCompletedAsync(row); return true;
			});
		}
		public async Task AssignAsync(ChecklistActor actor, string id, WorkOrderAssignment input)
		{
			if (input == null) throw new WorkOrderException(400, "InvalidInput");
			await TransactionAsync(actor, events => AssignWithinAsync(actor, id, input, events));
		}
		private async Task<bool> AssignWithinAsync(ChecklistActor actor, string id, WorkOrderAssignment input, List<long> events)
		{
				var row = await ReadOrderAsync(actor, id); Revision(row, input.Revision);
				if (!await _authorization.CanManageAsync(actor, row.TargetGroupId)) throw new WorkOrderException(403, "PermissionRequired");
				if (row.Status is not (1 or 2 or 3 or 4)) throw new WorkOrderException(409, "InvalidTransition");
				await _authorization.ValidateAssignmentAsync(actor, row, input.UserId, input.RoleId);
				if (row.AssignedToUserIds.SequenceEqual(string.IsNullOrEmpty(input.UserId) ? Array.Empty<string>() : new[] { input.UserId }) && row.AssignedToRoleIds.SequenceEqual(input.RoleId.HasValue ? new[] { input.RoleId.Value } : Array.Empty<int>()) && row.AssignedOn.HasValue) return true;
				row.AssignedToUserIdsJson = row.AssignedToRoleIdsJson = null;
				var old = row.Status; row.AssignedToUserId = string.IsNullOrEmpty(input.UserId) ? null : input.UserId; row.AssignedToRoleId = input.RoleId; row.AssignedOn = Now; row.AssignmentAcceptedOn = null; row.AssignmentAcceptedBy = null; row.Status = (int)WorkOrderStatus.Assigned;
				await ChangedAsync(actor, row, WorkOrderActivityType.Assigned, events, previous: old, trigger: WorkflowTriggerEventType.WorkOrderAssigned);
				if (old != row.Status) await EventAsync(row, WorkflowTriggerEventType.WorkOrderStatusChanged, events); return true;
		}
		public async Task AcceptAssignmentAsync(ChecklistActor actor, string id, int revision)
		{
			await TransactionAsync(actor, async events =>
			{
				var row = await ReadOrderAsync(actor, id); Revision(row, revision);
				if (row.Status != (int)WorkOrderStatus.Assigned || !(await _authorization.RecipientsAsync(actor.DepartmentId, row)).Contains(actor.UserId)) throw new WorkOrderException(403, "PermissionRequired");
				if (row.AssignmentAcceptedOn.HasValue) return true;
				row.AssignmentAcceptedOn = Now; row.AssignmentAcceptedBy = actor.UserId; await ChangedAsync(actor, row, WorkOrderActivityType.AssignmentAccepted, events); return true;
			});
		}
		private async Task<WorkOrder> ContributionAsync(ChecklistActor actor, string id, int revision)
		{
			var row = await ReadOrderAsync(actor, id); Revision(row, revision);
			if (Terminal(row) || row.Status == (int)WorkOrderStatus.Completed || !await _authorization.CanContributeAsync(actor, row)) throw new WorkOrderException(403, "PermissionRequired");
			return row;
		}
		public async Task CommentAsync(ChecklistActor actor, string id, int revision, string note)
		{
			Text(note, 10000, true);
			await TransactionAsync(actor, async events => { var row = await ReadOrderAsync(actor, id); Revision(row, revision); if (Terminal(row) || row.CreatedBy != actor.UserId && !await _authorization.CanContributeAsync(actor, row)) throw new WorkOrderException(403, "PermissionRequired"); await ChangedAsync(actor, row, WorkOrderActivityType.Comment, events, note); return true; });
		}
		public async Task AddLaborAsync(ChecklistActor actor, string id, WorkOrderLaborInput input)
		{
			if (input?.Content == null || input.Content.Hours <= 0 || input.Content.Hours > 24 || decimal.Round(input.Content.Hours, 2) != input.Content.Hours || input.WorkDate.Year < 2000 || input.WorkDate > Now.AddDays(1)) throw new WorkOrderException(400, "InvalidInput");
			Money(input.Content.RatePerHour); Text(input.Content.Note, 4000);
			await TransactionAsync(actor, async events =>
			{
				var row = await ContributionAsync(actor, id, input.Revision); var user = string.IsNullOrEmpty(input.UserId) ? actor.UserId : input.UserId;
				await _authorization.RequireMemberAsync(new ChecklistActor { DepartmentId = actor.DepartmentId, UserId = user });
				if (user != actor.UserId && !await _authorization.CanManageAsync(actor, row.TargetGroupId)) throw new WorkOrderException(403, "PermissionRequired");
				input.Content.Currency = Decode<StoredContent>(row.Content).Fields.Currency;
				await RequireSpendingAsync(actor, row, input.Content.RatePerHour.HasValue ? decimal.Round(input.Content.Hours * input.Content.RatePerHour.Value, 2, MidpointRounding.AwayFromZero) : null, input.Content.Currency);
				var labor = New<WorkOrderLabor>(actor, id); labor.UserId = user; labor.WorkDate = DateTime.SpecifyKind(input.WorkDate, DateTimeKind.Utc); labor.Content = JsonConvert.SerializeObject(input.Content); await SaveAsync(actor, labor, true);
				await ChangedAsync(actor, row, WorkOrderActivityType.LaborAdded, events); return true;
			});
		}
		public async Task<WorkOrderChoices> ChoicesAsync(ChecklistActor actor)
		{
			var choices = await _authorization.ChoicesAsync(actor);
			choices.Currency = await DepartmentCurrencyAsync(actor.DepartmentId);
			return choices;
		}
		private static WorkOrderSummary Summary(WorkOrder row, WorkOrderContent c) => new WorkOrderSummary { Id = row.Id, Number = row.NumberText(), Title = c.Title, Status = (WorkOrderStatus)row.Status, Priority = (WorkOrderPriority)row.Priority,
			Revision = row.Revision, UpdatedOn = row.UpdatedOn, CreatedOn = row.CreatedOn, DueOn = row.DueOn, AssignedToUserId = row.AssignedToUserId, AssignedToRoleId = row.AssignedToRoleId, AssignedToUserIds = row.AssignedToUserIds, AssignedToRoleIds = row.AssignedToRoleIds, UnitId = row.TargetUnitId, GroupId = row.TargetGroupId, AssetId = row.InventoryAssetId };
		public async Task<WorkOrderPage> ListAsync(ChecklistActor actor, WorkOrderFilter filter)
		{
			if (filter == null || filter.Page < 0 || filter.Page > 10000 || filter.Status.HasValue && !Enum.IsDefined(filter.Status.Value) || filter.Priority.HasValue && !Enum.IsDefined(filter.Priority.Value) || filter.AssetId != null && !Guid.TryParseExact(filter.AssetId, "D", out _) || filter.ChecklistCompletionId != null && !Guid.TryParseExact(filter.ChecklistCompletionId, "D", out _)) throw new WorkOrderException(400, "InvalidInput");
			filter.Number = IdentifierSearchKeys.FilterSearch(filter.Number);
			var scope = await _authorization.ScopeAsync(actor); var rows = await _store.ListAsync(actor.DepartmentId, scope, filter);
			var page = new WorkOrderPage { HasMore = rows.Count > 50, CanWrite = await _access.CanUseMaintenanceAsync(actor.DepartmentId) };
			foreach (var row in rows.Take(50))
            {
                await RevealOrderAsync(actor, row, display: true); var item = Summary(row, Decode<StoredContent>(row.Content).Fields);
                if (page.CanWrite && row.Status == 0 && await _authorization.CanManageAsync(actor, row.TargetGroupId)) item.QuickStatus = WorkOrderStatus.Accepted;
                if (page.CanWrite && row.Status == 2 && row.AssignmentAcceptedOn.HasValue && await _authorization.CanContributeAsync(actor, row)) item.QuickStatus = WorkOrderStatus.InProgress;
                page.Items.Add(item);
            }
			return page;
		}
		private async Task<List<T>> ChildrenAsync<T>(ChecklistActor actor, string id) where T : WorkOrderRow
		{
			var result = new List<T>();
			for (var skip = 0; ; skip += 500) { var page = await _store.ChildrenAsync<T>(actor.DepartmentId, id, skip); result.AddRange(await RevealAllAsync(actor, page)); if (page.Count < 500) return result; if (skip >= 9500) throw new WorkOrderException(400, "HistoryLimit"); }
		}
		public async Task<WorkOrderDetail> GetAsync(ChecklistActor actor, string id)
		{
			var row = await ReadOrderAsync(actor, id); var c = Decode<StoredContent>(row.Content).Fields; var manage = await _authorization.CanManageAsync(actor, row.TargetGroupId); var contribute = await _authorization.CanContributeAsync(actor, row);
			var write = await _access.CanUseMaintenanceAsync(actor.DepartmentId);
			var detail = new WorkOrderDetail { Order = Summary(row, c), Input = new WorkOrderInput { RequestId = row.RequestId, Revision = row.Revision, Type = (WorkOrderType)row.Type, Priority = (WorkOrderPriority)row.Priority, TargetUnitId = row.TargetUnitId, TargetGroupId = row.TargetGroupId, InventoryAssetId = row.InventoryAssetId, DueOn = row.DueOn, SetUnitOutOfService = row.SetUnitOutOfService, Content = c },
				CanWrite = write, CanManage = manage && write, CanEdit = write && !Terminal(row) && row.Status != 5 && (manage || row.Status == 0 && row.CreatedBy == actor.UserId), CanContribute = write && contribute && !Terminal(row) && row.Status != 5,
				CanAccept = write && row.Status == 2 && !row.AssignmentAcceptedOn.HasValue && (await _authorization.RecipientsAsync(actor.DepartmentId, row)).Contains(actor.UserId), ReportedBy = row.CreatedBy, VerifiedBy = row.VerifiedBy, CompletedOn = row.CompletedOn, ClosedOn = row.ClosedOn, SourceChecklistCompletionId = row.SourceChecklistCompletionId, SourceChecklistItemId = row.SourceChecklistItemId, RecurrenceId = row.WorkOrderRecurrenceId, OriginalDueOn = row.OriginalDueOn, EscalatedOn = row.EscalatedOn };
			if (write) detail.Transitions = NextStatuses((WorkOrderStatus)row.Status).Where(s => manage || contribute && row.Status != 5 && s is WorkOrderStatus.InProgress or WorkOrderStatus.OnHold or WorkOrderStatus.Completed).ToArray();
			detail.Activities = (await ChildrenAsync<WorkOrderActivity>(actor, id)).Select(a => { var activity = Decode<WorkOrderActivityView>(a.Content); activity.Id = a.Id; activity.Type = (WorkOrderActivityType)a.ActivityType; activity.UserId = a.CreatedBy; activity.CreatedOn = a.CreatedOn; activity.OldStatus = a.OldStatus; activity.NewStatus = a.NewStatus; return activity; }).ToList();
			detail.Labor = (await ChildrenAsync<WorkOrderLabor>(actor, id)).Select(l => new WorkOrderLaborView { Id = l.Id, UserId = l.UserId, WorkDate = l.WorkDate, Content = Decode<WorkOrderLaborContent>(l.Content) }).ToList();
			detail.Parts = (await ChildrenAsync<WorkOrderPart>(actor, id)).Select(p => new WorkOrderPartView { InventoryWitnessRequestId = p.InventoryTransactionId == null ? p.InventoryRequestId : MaintenanceIdentity("part-reversal:" + actor.DepartmentId + ":" + p.Id + ":" + p.Revision), Id = p.Id, Staged = p.Staged, ReservedQuantity = p.ReservedQuantity, IssuedQuantity = p.IssuedQuantity, ConsumedQuantity = p.ConsumedQuantity, ReturnedQuantity = p.ReturnedQuantity, InventoryItemId = p.InventoryItemId, InventoryTransactionId = p.InventoryTransactionId, InventoryOperationId = p.InventoryOperationId, AwaitingWitness = !p.VoidedOn.HasValue && p.InventoryOperationId != null && (p.InventoryTransactionId == null || p.InventoryReversalId == null && Decode<WorkOrderPartContent>(p.Content).VoidReason != null), VoidedOn = p.VoidedOn, Content = Decode<WorkOrderPartContent>(p.Content) }).ToList();
			detail.Files = (await ChildrenAsync<WorkOrderFile>(actor, id)).Select(f => new WorkOrderFileView { Id = f.Id, Name = f.Content, ContentType = f.ContentType, Size = f.Size, WithdrawnOn = f.WithdrawnOn }).ToList();
			detail.ResponseDueOn = row.ResponseDueOn; detail.RepairDueOn = row.RepairDueOn; detail.ResponseOn = row.ResponseOn;
			return detail;
		}
	}
}
