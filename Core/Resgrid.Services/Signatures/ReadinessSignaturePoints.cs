using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Inventories;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// The canonical value forms the Readiness and Business Ops signature points (§20) use in their artifacts: kind-independent times,
	/// scale-independent numbers and lower-case ids, so the same stored subject always gives the same text however it was read.
	/// </summary>
	internal static class SignaturePointParts
	{
		public static string Time(DateTime? value) => value?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty;

		public static string Day(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;

		public static string Number(decimal? value) => value?.ToString("0.######", CultureInfo.InvariantCulture) ?? string.Empty;

		public static string Key(string value) => (value ?? string.Empty).Trim().ToLowerInvariant();

		/// <summary>The revision a point binds to: the artifact's own checksum (the decision never changes it, a content change does).</summary>
		public static string Revision(string artifact) => SignaturePolicy.HashArtifact(artifact ?? string.Empty).Substring(0, 16);

		/// <summary>A stored JSON document, or null when it is absent, not JSON or sealed.</summary>
		public static T Json<T>(string content) where T : class
		{
			if (string.IsNullOrWhiteSpace(content) || content.TrimStart()[0] != '{')
				return null;
			try
			{
				return JsonConvert.DeserializeObject<T>(content);
			}
			catch (JsonException)
			{
				return null;
			}
		}

		/// <summary>A module's own text for an error code (its resx, the member's language), or null when it has none.</summary>
		public static string ModuleText(Type resourceMarker, string code)
		{
			if (resourceMarker == null || string.IsNullOrWhiteSpace(code))
				return null;
			try
			{
				var resources = new ResourceManager(resourceMarker.FullName!, resourceMarker.Assembly);
				var culture = CultureInfo.CurrentUICulture;
				return resources.GetString(code, culture) ?? resources.GetString(code, CultureInfo.GetCultureInfo("en"));
			}
			catch (MissingManifestResourceException)
			{
				return null;
			}
		}

		/// <summary>The module refused the decision: the signature is voided with the module's own reason.</summary>
		public static InvalidOperationException Refused(Type resourceMarker, string code, Exception inner) =>
			new InvalidOperationException(ModuleText(resourceMarker, code) ?? code, inner);

		/// <summary>The subject still has the artifact that was signed (nothing changed between the panel and the decision).</summary>
		public static bool Unchanged(SignaturePointSubject subject, SignatureRecord record) =>
			subject != null && record != null && string.Equals(subject.ArtifactSha256, record.ArtifactSha256, StringComparison.OrdinalIgnoreCase);

		/// <summary>The statement as the module records it next to the decision (reason, evidence, attestation).</summary>
		public static string Statement(SignatureRecord record) => string.IsNullOrWhiteSpace(record?.StatementText) ? null : record.StatementText.Trim();
	}

	/// <summary>Work-order reads shared by the work-order points: the stored row and its plaintext metadata, without a grant.</summary>
	internal static class WorkOrderPointReads
	{
		private sealed class StoredOrder
		{
			public WorkOrderContent Fields { get; set; }
		}

		public static async Task<WorkOrder> OrderAsync(IWorkOrderRepository orders, int departmentId, string subjectId)
		{
			if (departmentId <= 0 || !Guid.TryParseExact(subjectId, "D", out _))
				return null;
			var order = await orders.GetAsync<WorkOrder>(departmentId, subjectId, false);
			return order == null || order.DepartmentId != departmentId || order.IsDeleted ? null : order;
		}

		/// <summary>The order's plaintext content (metadata; the private members are sealed apart and never read here).</summary>
		public static WorkOrderContent Fields(WorkOrder order) => SignaturePointParts.Json<StoredOrder>(order?.Content)?.Fields;

		public static async Task<List<T>> ChildrenAsync<T>(IWorkOrderRepository orders, int departmentId, string orderId) where T : WorkOrderRow
		{
			var rows = new List<T>();
			for (var skip = 0; skip < 10000; skip += 500)
			{
				var page = await orders.ChildrenAsync<T>(departmentId, orderId, skip) ?? new List<T>();
				rows.AddRange(page);
				if (page.Count < 500)
					break;
			}
			return rows;
		}

		public static bool Terminal(WorkOrder order) => order.Status is (int)WorkOrderStatus.Closed or (int)WorkOrderStatus.Rejected or (int)WorkOrderStatus.Duplicate or (int)WorkOrderStatus.Cancelled;

		/// <summary>The member's read scope (the work-order list rule); false for someone who is not an active member.</summary>
		public static async Task<bool> InScopeAsync(IWorkOrderAuthorizationService authorization, ChecklistActor actor, WorkOrder order)
		{
			try
			{
				return (await authorization.ScopeAsync(actor)).Allows(order);
			}
			catch (WorkOrderException)
			{
				return false;
			}
		}

		public static async Task<bool> CanManageAsync(IWorkOrderAuthorizationService authorization, ChecklistActor actor, int? groupId)
		{
			try
			{
				return await authorization.CanManageAsync(actor, groupId);
			}
			catch (WorkOrderException)
			{
				return false;
			}
		}

		public static SignaturePointSubject Deny(SignaturePointSubject subject, string reason, bool hidden)
		{
			subject.CanSign = false;
			subject.CannotSignReason = reason;
			subject.Hidden = hidden;
			return subject;
		}

		public static SignaturePointSubject Allow(SignaturePointSubject subject)
		{
			subject.CanSign = true;
			subject.CannotSignReason = null;
			subject.Hidden = false;
			return subject;
		}
	}

	/// <summary>
	/// §20: approving a work order's requested spending is an L2 signature; the signature is the approval (WorkOrderOperationsService
	/// records it after the signature is stored). The artifact binds the request itself — order, amount, currency, who asked and when —
	/// none of which the decision changes, so the approval still verifies after it is recorded; a new request is a new revision. A member
	/// who manages the order's group signs while the request is open; the requester never approves their own request. Rejection stays on the
	/// operations form (no signature).
	/// </summary>
	public sealed class WorkOrderSpendApprovalSignatureSource : SignaturePointSourceBase
	{
		private readonly IWorkOrderRepository _orders;
		private readonly Lazy<IWorkOrderAuthorizationService> _authorization;
		private readonly Lazy<IReadinessAccessService> _access;
		private readonly Lazy<IWorkOrderOperationsService> _operations;
		private readonly IProtectedGrantContext _grant;

		public WorkOrderSpendApprovalSignatureSource(IWorkOrderRepository orders, Lazy<IWorkOrderAuthorizationService> authorization, Lazy<IReadinessAccessService> access,
			Lazy<IWorkOrderOperationsService> operations, IProtectedGrantContext grant)
		{
			_orders = orders;
			_authorization = authorization;
			_access = access;
			_operations = operations;
			_grant = grant;
		}

		public override SignatureUse Use => SignatureUse.WorkOrderSpendApproval;

		private SignaturePointSubject Describe(WorkOrder order, WorkOrderApproval approval)
		{
			var number = order.NumberText();
			var artifact = Artifact(("kind", "work-order-spend-approval/1"), ("order", SignaturePointParts.Key(order.Id)), ("number", number),
				("currency", approval.Currency), ("amount", SignaturePointParts.Number(approval.Amount)), ("requestedBy", SignaturePointParts.Key(approval.RequestedBy)),
				("requestedOn", SignaturePointParts.Time(approval.RequestedOn)));
			return Subject(SignaturePointParts.Revision(artifact), artifact, number, false, hidden: true);
		}

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var order = await WorkOrderPointReads.OrderAsync(_orders, departmentId, subjectId);
			var fields = WorkOrderPointReads.Fields(order);
			var approval = fields?.Approval;
			if (order == null || approval == null || approval.State == WorkOrderApprovalState.None)
				return null;

			var subject = Describe(order, approval);
			if (string.IsNullOrWhiteSpace(userId))
				return subject;

			var actor = new ChecklistActor { DepartmentId = departmentId, UserId = userId, GrantToken = _grant?.GrantToken };
			if (!await WorkOrderPointReads.InScopeAsync(_authorization.Value, actor, order))
				return null;
			if (approval.State != WorkOrderApprovalState.Requested)
				return WorkOrderPointReads.Deny(subject, Reason("Decided"), true);
			if (WorkOrderPointReads.Terminal(order) || order.Status == (int)WorkOrderStatus.Completed || approval.Currency != fields.Currency)
				return WorkOrderPointReads.Deny(subject, Reason("NotReady"), true);
			if (string.Equals(approval.RequestedBy, userId, StringComparison.OrdinalIgnoreCase))
				return WorkOrderPointReads.Deny(subject, Reason("Separation"), false);
			if (!await _access.Value.CanUseMaintenanceAsync(departmentId) || !await WorkOrderPointReads.CanManageAsync(_authorization.Value, actor, order.TargetGroupId))
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			return WorkOrderPointReads.Allow(subject);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var order = await WorkOrderPointReads.OrderAsync(_orders, departmentId, subjectId);
			var approval = WorkOrderPointReads.Fields(order)?.Approval;
			if (order == null || approval == null || !SignaturePointParts.Unchanged(Describe(order, approval), record))
				throw new InvalidOperationException(Reason("NotReady"));

			var actor = new ChecklistActor { DepartmentId = departmentId, UserId = userId, GrantToken = _grant?.GrantToken };
			try
			{
				// The approval is the requested amount at the order's current revision; the signed statement is the decision's reason.
				await _operations.Value.DecideApprovalAsync(actor, subjectId, new WorkOrderApprovalInput
				{
					Revision = order.Revision,
					Amount = approval.Amount,
					Approve = true,
					Reason = SignaturePointParts.Statement(record)
				});
			}
			catch (WorkOrderException ex)
			{
				throw SignaturePointParts.Refused(typeof(Resgrid.Localization.Areas.User.WorkOrders.WorkOrders), ex.Code, ex);
			}
		}
	}

	/// <summary>
	/// §20: verifying a completed work order is an L2 signature; the signature closes the order as verified (WorkOrdersService records the
	/// transition, with the signed statement as the verification evidence). The artifact is the completed work as recorded — the order, its
	/// title, target and steps, who completed it and when, the labour hours and the parts used — which closing never changes; reopening the
	/// work does. A member who manages the order's group signs while it is Completed; safety-critical or hazardous work needs a verifier
	/// other than the member who completed it.
	/// </summary>
	public sealed class WorkOrderVerificationSignatureSource : SignaturePointSourceBase
	{
		private readonly IWorkOrderRepository _orders;
		private readonly Lazy<IWorkOrderAuthorizationService> _authorization;
		private readonly Lazy<IReadinessAccessService> _access;
		private readonly Lazy<IWorkOrdersService> _workOrders;
		private readonly IProtectedGrantContext _grant;

		public WorkOrderVerificationSignatureSource(IWorkOrderRepository orders, Lazy<IWorkOrderAuthorizationService> authorization, Lazy<IReadinessAccessService> access,
			Lazy<IWorkOrdersService> workOrders, IProtectedGrantContext grant)
		{
			_orders = orders;
			_authorization = authorization;
			_access = access;
			_workOrders = workOrders;
			_grant = grant;
		}

		public override SignatureUse Use => SignatureUse.WorkOrderVerification;

		private async Task<SignaturePointSubject> BuildAsync(WorkOrder order, WorkOrderContent fields)
		{
			var number = order.NumberText();
			var labor = (await WorkOrderPointReads.ChildrenAsync<WorkOrderLabor>(_orders, order.DepartmentId, order.Id))
				.Sum(l => SignaturePointParts.Json<WorkOrderLaborContent>(l.Content)?.Hours ?? 0m);
			var parts = (await WorkOrderPointReads.ChildrenAsync<WorkOrderPart>(_orders, order.DepartmentId, order.Id))
				.Where(p => !p.VoidedOn.HasValue).OrderBy(p => p.Id, StringComparer.Ordinal).ToList();

			var lines = new List<(string, object)>
			{
				("kind", "work-order-verification/1"),
				("order", SignaturePointParts.Key(order.Id)),
				("number", number),
				("type", order.Type),
				("priority", order.Priority),
				("unit", order.TargetUnitId),
				("group", order.TargetGroupId),
				("asset", SignaturePointParts.Key(order.InventoryAssetId)),
				("title", fields?.Title),
				("safetyCritical", fields?.SafetyCritical == true),
				("hazardous", fields?.HazardousWork == true),
				("completedBy", SignaturePointParts.Key(order.CompletedBy)),
				("completedOn", SignaturePointParts.Time(order.CompletedOn)),
				("laborHours", SignaturePointParts.Number(labor))
			};
			foreach (var step in fields?.Steps ?? new List<WorkOrderTaskStep>())
				lines.Add(("step", (step?.Completed == true ? "1|" : "0|") + (step?.Text ?? string.Empty).Trim()));
			foreach (var part in parts)
				lines.Add(("part", SignaturePointParts.Key(part.Id) + "|" + SignaturePointParts.Key(part.InventoryItemId) + "|" + SignaturePointParts.Number(part.IssuedQuantity) + "|" +
					SignaturePointParts.Number(part.ConsumedQuantity) + "|" + SignaturePointParts.Number(part.ReturnedQuantity)));

			var artifact = Artifact(lines.ToArray());
			return Subject(SignaturePointParts.Revision(artifact), artifact, number, false, hidden: true);
		}

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var order = await WorkOrderPointReads.OrderAsync(_orders, departmentId, subjectId);
			if (order == null || !order.CompletedOn.HasValue)
				return null;
			var fields = WorkOrderPointReads.Fields(order);

			var subject = await BuildAsync(order, fields);
			if (string.IsNullOrWhiteSpace(userId))
				return subject;

			var actor = new ChecklistActor { DepartmentId = departmentId, UserId = userId, GrantToken = _grant?.GrantToken };
			if (!await WorkOrderPointReads.InScopeAsync(_authorization.Value, actor, order))
				return null;
			if (order.Status == (int)WorkOrderStatus.Closed)
				return WorkOrderPointReads.Deny(subject, Reason("Decided"), true);
			if (order.Status != (int)WorkOrderStatus.Completed)
				return WorkOrderPointReads.Deny(subject, Reason("NotReady"), true);
			if ((fields?.SafetyCritical == true || fields?.HazardousWork == true) && string.Equals(order.CompletedBy, userId, StringComparison.OrdinalIgnoreCase))
				return WorkOrderPointReads.Deny(subject, Reason("Separation"), false);
			if (!await _access.Value.CanUseMaintenanceAsync(departmentId) || !await WorkOrderPointReads.CanManageAsync(_authorization.Value, actor, order.TargetGroupId))
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			return WorkOrderPointReads.Allow(subject);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var order = await WorkOrderPointReads.OrderAsync(_orders, departmentId, subjectId);
			if (order == null || !order.CompletedOn.HasValue || !SignaturePointParts.Unchanged(await BuildAsync(order, WorkOrderPointReads.Fields(order)), record))
				throw new InvalidOperationException(Reason("NotReady"));

			var actor = new ChecklistActor { DepartmentId = departmentId, UserId = userId, GrantToken = _grant?.GrantToken };
			try
			{
				await _workOrders.Value.TransitionAsync(actor, subjectId, new WorkOrderTransition
				{
					Revision = order.Revision,
					Status = WorkOrderStatus.Closed,
					VerificationEvidence = SignaturePointParts.Statement(record)
				});
			}
			catch (WorkOrderException ex)
			{
				throw SignaturePointParts.Refused(typeof(Resgrid.Localization.Areas.User.WorkOrders.WorkOrders), ex.Code, ex);
			}
		}
	}

	/// <summary>
	/// §20: witnessing an inventory count of controlled items is an L2 signature; the signature is the witness step (the inventory service
	/// completes the count with the signed statement as the attestation). SubjectId is the count operation's request id. The artifact is the
	/// count as the performer submitted it — the operation, the count, the performer and every counted line's expected and counted quantity —
	/// which witnessing never changes. A member holding ManageControlledSubstances who did not perform the count signs while it waits.
	/// </summary>
	public sealed class InventoryCountWitnessSignatureSource : SignaturePointSourceBase
	{
		private const int AwaitingWitness = 1;
		private const int Completed = 2;

		private readonly IInventoryStore _store;
		private readonly Lazy<IInventoryAuthorizationService> _authorization;
		private readonly Lazy<IInventoryStockService> _stock;
		private readonly IProtectedGrantContext _grant;

		public InventoryCountWitnessSignatureSource(IInventoryStore store, Lazy<IInventoryAuthorizationService> authorization, Lazy<IInventoryStockService> stock,
			IProtectedGrantContext grant)
		{
			_store = store;
			_authorization = authorization;
			_stock = stock;
			_grant = grant;
		}

		public override SignatureUse Use => SignatureUse.InventoryCountWitness;

		private sealed class Pending
		{
			public InventoryOperation Operation { get; set; }
			public InventoryOperationContent Content { get; set; }
			public SignaturePointSubject Subject { get; set; }
		}

		private async Task<Pending> ReadAsync(int departmentId, string subjectId)
		{
			if (departmentId <= 0 || !Guid.TryParseExact(subjectId, "D", out var request) || request == Guid.Empty)
				return null;
			var operation = await _store.RequestAsync(departmentId, subjectId);
			if (operation == null || operation.DepartmentId != departmentId)
				return null;
			// Who performed the count and which count it is are plaintext metadata (the attestation and notes are sealed apart).
			var content = SignaturePointParts.Json<InventoryOperationContent>(operation.Content);
			if (string.IsNullOrWhiteSpace(content?.PendingCount?.CountId))
				return null;
			var count = await _store.GetAsync<InventoryCount>(departmentId, content.PendingCount.CountId);
			if (count == null || count.DepartmentId != departmentId || count.IsDeleted)
				return null;
			var lines = (await _store.RelatedAsync<InventoryCountItem>(departmentId, "CountId", count.Id) ?? new List<InventoryCountItem>())
				.Where(l => l != null).OrderBy(l => l.Id, StringComparer.Ordinal).ToList();

			var parts = new List<(string, object)>
			{
				("kind", "inventory-count-witness/1"),
				("request", SignaturePointParts.Key(operation.RequestId)),
				("operation", SignaturePointParts.Key(operation.Id)),
				("count", SignaturePointParts.Key(count.Id)),
				("location", SignaturePointParts.Key(count.LocationId)),
				("performer", SignaturePointParts.Key(content.PerformerId))
			};
			foreach (var line in lines)
				parts.Add(("line", SignaturePointParts.Key(line.Id) + "|" + SignaturePointParts.Key(line.ItemId) + "|" + SignaturePointParts.Key(line.LocationId) + "|" +
					SignaturePointParts.Key(line.LotId) + "|" + SignaturePointParts.Key(line.AssetId) + "|" + SignaturePointParts.Number(line.ExpectedQuantity) + "|" +
					SignaturePointParts.Number(line.CountedQuantity)));

			var artifact = Artifact(parts.ToArray());
			var name = SignaturePointParts.Json<InventoryCountContent>(count.Content)?.Name;
			var label = string.IsNullOrWhiteSpace(name) ? count.Id.Substring(0, Math.Min(8, count.Id.Length)) : name.Trim();
			return new Pending { Operation = operation, Content = content, Subject = Subject(SignaturePointParts.Revision(artifact), artifact, label, false, hidden: true) };
		}

		public override async Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId)
		{
			var pending = await ReadAsync(departmentId, subjectId);
			if (pending == null)
				return null;
			var subject = pending.Subject;
			if (string.IsNullOrWhiteSpace(userId))
				return subject;

			if (pending.Operation.State != AwaitingWitness)
				return WorkOrderPointReads.Deny(subject, Reason(pending.Operation.State == Completed ? "Decided" : "NotReady"), true);
			if (string.Equals(pending.Content.PerformerId, userId, StringComparison.OrdinalIgnoreCase))
				return WorkOrderPointReads.Deny(subject, Reason("Separation"), false);
			try
			{
				await _authorization.Value.RequireAsync(new InventoryActor { DepartmentId = departmentId, UserId = userId, GrantToken = _grant?.GrantToken }, true,
					PermissionTypes.ManageControlledSubstances);
			}
			catch (InventoryException)
			{
				return WorkOrderPointReads.Deny(subject, Reason("NotAllowed"), true);
			}
			return WorkOrderPointReads.Allow(subject);
		}

		public override async Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default)
		{
			var pending = await ReadAsync(departmentId, subjectId);
			if (pending == null || !SignaturePointParts.Unchanged(pending.Subject, record))
				throw new InvalidOperationException(Reason("NotReady"));
			try
			{
				await _stock.Value.WitnessAsync(new InventoryActor { DepartmentId = departmentId, UserId = userId, GrantToken = _grant?.GrantToken }, subjectId,
					SignaturePointParts.Statement(record));
			}
			catch (InventoryException ex)
			{
				throw SignaturePointParts.Refused(typeof(Resgrid.Localization.Areas.User.Inventory.Inventory), ex.Code, ex);
			}
		}
	}
}
