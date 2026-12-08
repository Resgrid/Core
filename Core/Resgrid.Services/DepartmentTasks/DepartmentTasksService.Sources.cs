using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Services
{
	/// <summary>
	/// SM10b: promote to a Readiness Pro work order, the inspection-violation and call sources (linked both ways through the source index
	/// (DepartmentId, SourceKind, SourceRef)), and the board's bulk reassign and cancel.
	/// </summary>
	public sealed partial class DepartmentTasksService
	{
		private const string PromotedAudit = "DepartmentTaskPromoted";
		public const string ViolationTitleKey = "ViolationTaskTitle";
		public const string DefaultViolationTitle = "Corrective action for violation {0}";
		public const string CallTitleKey = "CallTaskTitle";
		public const string DefaultCallTitle = "Follow-up for call {0}";
		public const string FireWatchTitleKey = "FireWatchTaskTitle";
		public const string DefaultFireWatchTitle = "Fire watch follow-up: {0}";
		public const string ImpairmentTitleKey = "ImpairmentTaskTitle";
		public const string DefaultImpairmentTitle = "Impairment follow-up: {0}";

		// ---------------------------------------------------------------- promote

		/// <summary>The work order's request id for a task's promotion: a stable GUID from the task id, so a retried promote returns the same order.</summary>
		public static string PromoteRequestId(string taskId)
		{
			var hash = SHA256.HashData(Encoding.UTF8.GetBytes("department-task-promote:" + (taskId ?? string.Empty).ToLowerInvariant()));
			var bytes = new byte[16];
			Array.Copy(hash, bytes, 16);
			return new Guid(bytes).ToString("D");
		}

		public static WorkOrderPriority WorkOrderPriorityFor(int taskPriority) => (DepartmentTaskPriorities)taskPriority switch
		{
			DepartmentTaskPriorities.Low => WorkOrderPriority.Low,
			DepartmentTaskPriorities.High => WorkOrderPriority.High,
			DepartmentTaskPriorities.Urgent => WorkOrderPriority.Emergency,
			_ => WorkOrderPriority.Normal
		};

		private static ChecklistActor WorkOrderActor(Ctx ctx) => new ChecklistActor { DepartmentId = ctx.DepartmentId, UserId = ctx.UserId, GrantToken = ctx.Actor.GrantToken };

		private async Task<bool> MaintenanceUsableAsync(int departmentId)
		{
			if (_workOrders == null || _readiness == null) return false;
			try { return await _readiness.Value.CanUseMaintenanceAsync(departmentId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); return false; }
		}

		/// <summary>A promotion an earlier attempt reserved and did not finish: the task closed as Promoted, no work order linked yet.</summary>
		private static bool PromotionReserved(DepartmentTask task) =>
			task.State == (int)DepartmentTaskStates.Cancelled && task.CancelKind == (int)DepartmentTaskCancelKinds.Promoted && string.IsNullOrWhiteSpace(task.PromotedWorkOrderId);

		/// <summary>
		/// Promotes open work to a Readiness Pro work order in three steps, so a failure never leaves an order no task points at:
		/// (1) reserve: under the lock and the task's revision the task closes as Promoted (no order linked yet), so no other command can
		/// complete, reassign or cancel it while the order is created; (2) the order: the one the stable request id already created (an earlier
		/// attempt) or a new one; (3) link it. When step 2 fails the reservation is released (the task goes back as it was). A reserved task
		/// whose attempt did not finish (step 3 never ran) is resumed by promoting it again at its current revision: the resumed attempt takes
		/// the reservation over (its revision moves on, so the first attempt can no longer release it), keeps the reservation's note unless it
		/// brings its own, and links the same order. The link accepts whichever attempt's reservation is outstanding (the request id makes the
		/// order the task's one order), and a task an attempt at the same reservation already linked to that order is answered as promoted.
		/// </summary>
		public async Task<DepartmentTaskPromoteResult> PromoteAsync(DepartmentTaskActor actor, string taskId, int revision, string note)
		{
			var text = Text(note, DepartmentTaskRules.TextMaxLength);
			var ctx = await WriteGateAsync(actor);
			var task = await TaskRowAsync(ctx, taskId);
			if (task.Revision != revision) throw Fail(409, "Conflict");
			var resuming = PromotionReserved(task);
			if (!resuming && !DepartmentTaskRules.IsOpenWork((DepartmentTaskStates)task.State)) throw Fail(400, "InvalidTransition");
			await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
			if (!await MaintenanceUsableAsync(ctx.DepartmentId)) throw Fail(402, "MaintenanceRequired");

			// The work order copies the description: revealed through the grant (403 ProtectedDataRequired without one), never the redaction.
			var description = (await OpenContentForWriteAsync(ctx.Actor, task)).Description;
			if (string.IsNullOrWhiteSpace(description) && !string.IsNullOrWhiteSpace(task.RecurrenceId))
			{
				var recurrence = await _rows.GetAsync<DepartmentTaskRecurrence>(ctx.DepartmentId, task.RecurrenceId);
				if (recurrence != null) description = await OpenRecurrenceDescriptionForWriteAsync(ctx.Actor, recurrence);
			}
			var reference = string.IsNullOrWhiteSpace(task.DisplayNumber) ? null : task.DisplayNumber;
			var body = string.Join("\n\n", new[] { description, reference }.Where(s => !string.IsNullOrWhiteSpace(s)));
			if (body.Length > 20000) body = body.Substring(0, 20000);
			var input = new WorkOrderInput
			{
				RequestId = PromoteRequestId(task.Id), Type = WorkOrderType.Corrective, Priority = WorkOrderPriorityFor(task.Priority),
				TargetUnitId = task.AudienceKind == (int)DepartmentTaskAudienceKinds.Unit && int.TryParse(task.AudienceId, NumberStyles.None, CultureInfo.InvariantCulture, out var unit) ? unit : null,
				TargetGroupId = task.AudienceKind == (int)DepartmentTaskAudienceKinds.Group && int.TryParse(task.AudienceId, NumberStyles.None, CultureInfo.InvariantCulture, out var group) ? group : null,
				DueOn = task.DueOn, Content = new WorkOrderContent { Title = task.Title, Description = string.IsNullOrWhiteSpace(body) ? null : body }
			};

			// (1) Reserve, or take over the reservation of the attempt that did not finish.
			int reservedRevision;
			int? from = null;
			PromotionSnapshot before = null;
			var reservationNote = text;
			if (resuming)
			{
				(reservedRevision, reservationNote) = await WriteAsync(ctx.DepartmentId, async after =>
				{
					var row = await TaskRowAsync(ctx, taskId);
					if (row.Revision != revision || !PromotionReserved(row)) throw Fail(409, "Conflict");
					await RequireManageAsync(ctx, row.AudienceKind, row.AudienceId);
					// The reservation's note stays unless this attempt brings one; either way it is the note the Promoted event records.
					var stored = row.Content;
					var content = await OpenContentForWriteAsync(ctx.Actor, row);
					var changed = text != null && !string.Equals(content.CancelNote, text, StringComparison.Ordinal);
					if (changed) { content.CancelNote = text; row.Content = Encode(content); }
					else row.Content = stored; // opened only to read the note: the stored envelope stays as it was
					await SaveTaskAsync(ctx.Actor, row, changed);
					return (row.Revision, content.CancelNote);
				});
			}
			else
			{
				(reservedRevision, from, before) = await WriteAsync(ctx.DepartmentId, async after =>
				{
					var row = await TaskRowAsync(ctx, taskId);
					if (row.Revision != revision) throw Fail(409, "Conflict");
					if (!DepartmentTaskRules.IsOpenWork((DepartmentTaskStates)row.State)) throw Fail(400, "InvalidTransition");
					await RequireManageAsync(ctx, row.AudienceKind, row.AudienceId);
					var snapshot = new PromotionSnapshot
					{
						State = row.State, Content = row.Content, IsProtected = row.IsProtected, CancelledOn = row.CancelledOn, CancelledByUserId = row.CancelledByUserId,
						CancelKind = row.CancelKind, PromotedWorkOrderId = row.PromotedWorkOrderId
					};
					var changed = false;
					if (text != null)
					{
						var content = await OpenContentForWriteAsync(ctx.Actor, row);
						content.CancelNote = text; row.Content = Encode(content); changed = true;
					}
					row.State = (int)DepartmentTaskStates.Cancelled; row.CancelledOn = Now; row.CancelledByUserId = ctx.UserId; row.CancelKind = (int)DepartmentTaskCancelKinds.Promoted;
					row.PromotedWorkOrderId = null;
					await SaveTaskAsync(ctx.Actor, row, changed);
					return (row.Revision, (int?)snapshot.State, snapshot);
				});
			}

			// (2) The work order.
			string orderId, orderNumber;
			try
			{
				(orderId, orderNumber) = await PromotionOrderAsync(ctx, input);
			}
			catch
			{
				if (before != null) await ReleasePromotionAsync(ctx, taskId, reservedRevision, before);
				throw;
			}

			// (3) Link it to the task's outstanding reservation, whichever attempt holds it now: a manager who reopened the task meanwhile wins
			// (409), and promoting it again later links this same order (step 2 finds it by the request id).
			var summary = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await TaskRowAsync(ctx, taskId);
				// An attempt at the same reservation linked this order first: the task is promoted, and its event and audit are written.
				if (row.State == (int)DepartmentTaskStates.Cancelled && row.CancelKind == (int)DepartmentTaskCancelKinds.Promoted && Same(row.PromotedWorkOrderId, orderId))
					return await SummaryAsync(ctx.DepartmentId, row);
				if (!PromotionReserved(row)) throw Fail(409, "Conflict");
				var eventNote = reservationNote; var eventFrom = from;
				if (row.Revision != reservedRevision)
				{
					// Another attempt took the reservation over since: the note is the one it saved, and the state before it is not known here. A
					// note that cannot be opened now (the grant lapsed) is left out of the event rather than the order left unlinked.
					var stored = row.Content;
					try { eventNote = (await OpenContentForWriteAsync(ctx.Actor, row)).CancelNote; }
					catch (DepartmentTaskException) { eventNote = null; }
					finally { row.Content = stored; }
					eventFrom = null;
				}
				var category = await CategoryAsync(ctx.DepartmentId, row.CategoryId);
				row.PromotedWorkOrderId = orderId;
				await SaveTaskAsync(ctx.Actor, row, false);
				await AppendEventAsync(ctx.Actor, row, DepartmentTaskEventKinds.Promoted, eventFrom, row.State, eventNote);
				await AuditByNameAsync(ctx.Actor, PromotedAudit, row.Id, new
				{
					TaskId = row.Id, row.DisplayNumber, FromState = eventFrom, ToState = row.State, row.CancelKind, WorkOrderId = orderId, WorkOrderNumber = orderNumber,
					row.AudienceKind, row.AudienceId, AssigneeUserId = OwnerOf(row), row.Revision
				});
				AfterPublish(after, ctx, row, category, DepartmentTaskWorkflowChanges.Cancelled);
				return await SummaryAsync(ctx.DepartmentId, row);
			});
			return new DepartmentTaskPromoteResult { Task = summary, WorkOrderId = orderId, WorkOrderNumber = orderNumber };
		}

		/// <summary>What a promotion's reservation changed on the task, to put back when no work order could be had.</summary>
		private sealed class PromotionSnapshot
		{
			public int State { get; init; }
			public string Content { get; init; }
			public bool IsProtected { get; init; }
			public DateTime? CancelledOn { get; init; }
			public string CancelledByUserId { get; init; }
			public int? CancelKind { get; init; }
			/// <summary>A task reopened after an earlier promotion keeps that order's id.</summary>
			public string PromotedWorkOrderId { get; init; }
		}

		/// <summary>The order for a promotion: the one its stable request id already created (an attempt that failed before linking it; a
		/// request rebuilt from a since-changed task would be refused under the same id), otherwise a new one.</summary>
		private async Task<(string Id, string Number)> PromotionOrderAsync(Ctx ctx, WorkOrderInput input)
		{
			try
			{
				var existingId = await _workOrders.Value.OrderIdForRequestAsync(WorkOrderActor(ctx), input.RequestId);
				if (!string.IsNullOrWhiteSpace(existingId))
				{
					// The number is optional and the order is known: a failed read never stops the link (the task page reads the order's live status).
					string number = null;
					try { number = (await _workOrders.Value.GetAsync(WorkOrderActor(ctx), existingId))?.Order?.Number; }
					catch (WorkOrderException) { /* linked without its number */ }
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						Framework.Logging.LogException(ex, $"A promoted task's work order number could not be read in department {ctx.DepartmentId}; linked without it.");
					}
					return (existingId, number);
				}
				var order = await _workOrders.Value.CreateAsync(WorkOrderActor(ctx), input);
				var orderId = order?.Order?.Id ?? throw Fail(400, "WorkOrderUnavailable");
				return (orderId, order.Order.Number);
			}
			catch (WorkOrderException ex)
			{
				throw Fail(ex.StatusCode is 400 or 402 or 403 or 404 or 409 ? ex.StatusCode : 400, ex.Code == "ProtectedDataRequired" ? "ProtectedDataRequired" : "WorkOrder" + ex.Code);
			}
		}

		/// <summary>Puts a reserved task back as it was (no work order was had). Only this call's reservation, still unchanged, is released (one a
		/// resumed attempt took over has a later revision and stays with that attempt); a failure here is logged (the task stays reserved, and
		/// promoting it again resumes it) so the original refusal reaches the caller.</summary>
		private async Task ReleasePromotionAsync(Ctx ctx, string taskId, int reservedRevision, PromotionSnapshot before)
		{
			try
			{
				await WriteAsync(ctx.DepartmentId, async after =>
				{
					var row = await TaskRowAsync(ctx, taskId);
					if (row.Revision != reservedRevision || !PromotionReserved(row)) return false;
					row.State = before.State; row.Content = before.Content; row.IsProtected = before.IsProtected;
					row.CancelledOn = before.CancelledOn; row.CancelledByUserId = before.CancelledByUserId; row.CancelKind = before.CancelKind;
					row.PromotedWorkOrderId = before.PromotedWorkOrderId;
					await SaveTaskAsync(ctx.Actor, row, false);
					return true;
				});
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"A task promotion reservation could not be released in department {ctx.DepartmentId}.");
			}
		}

		/// <summary>The promoted work order's live status for the task page (null link fields when the member cannot read it).</summary>
		private async Task<DepartmentTaskWorkOrderLink> WorkOrderLinkAsync(Ctx ctx, string workOrderId)
		{
			if (string.IsNullOrWhiteSpace(workOrderId)) return null;
			var link = new DepartmentTaskWorkOrderLink { Id = workOrderId };
			if (_workOrders == null) return link;
			try
			{
				var order = await _workOrders.Value.GetAsync(WorkOrderActor(ctx), workOrderId);
				if (order?.Order != null)
				{
					link.Number = order.Order.Number; link.Status = (int)order.Order.Status; link.StatusName = order.Order.Status.ToString(); link.Readable = true;
				}
			}
			catch (Exception ex) when (ex is WorkOrderException or UnauthorizedAccessException or InvalidOperationException) { /* shown as a plain link */ }
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			return link;
		}

		// ---------------------------------------------------------------- sources

		/// <summary>A short, stable reference for a violation (violations have no number): "V-" and the id's first eight characters.</summary>
		public static string ViolationReference(string violationId) =>
			string.IsNullOrWhiteSpace(violationId) ? null : "V-" + new string(violationId.Where(char.IsLetterOrDigit).Take(8).ToArray()).ToUpperInvariant();

		private static string CallReference(Call call) => !string.IsNullOrWhiteSpace(call?.Number) ? call.Number : call?.CallId.ToString(CultureInfo.InvariantCulture);

		private static string Bounded(string value, int max) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length > max ? value.Trim().Substring(0, max) : value.Trim();

		/// <summary>A call the member can see in the department (404 SourceNotFound otherwise).</summary>
		private async Task<Call> VisibleCallAsync(Ctx ctx, int callId)
		{
			if (callId <= 0 || _calls == null) throw Fail(404, "SourceNotFound");
			Call call;
			try { call = await _calls.Value.GetCallByIdAsync(callId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); throw Fail(404, "SourceNotFound"); }
			if (call == null || call.DepartmentId != ctx.DepartmentId || call.IsDeleted) throw Fail(404, "SourceNotFound");
			if (_authorization != null && !await _authorization.Value.CanUserViewCallAsync(ctx.UserId, call.CallId)) throw Fail(404, "SourceNotFound");
			return call;
		}

		/// <summary>A violation the member can see (its inspection through the Records gate, which also reveals its text for display).</summary>
		private async Task<(RmsViolation Violation, InspectionAggregate Inspection)> VisibleViolationAsync(Ctx ctx, string violationId)
		{
			if (string.IsNullOrWhiteSpace(violationId) || violationId.Length > 64 || _violations == null || _inspections == null) throw Fail(404, "SourceNotFound");
			try
			{
				var stored = await _violations.Value.GetByIdForDepartmentAsync(ctx.DepartmentId, violationId.Trim());
				if (stored == null || stored.DepartmentId != ctx.DepartmentId || stored.DeletedOn.HasValue) throw Fail(404, "SourceNotFound");
				var inspection = await _inspections.Value.GetAsync(ctx.DepartmentId, ctx.UserId, stored.RmsInspectionId);
				var shown = inspection?.Violations?.FirstOrDefault(v => string.Equals(v.RmsViolationId, stored.RmsViolationId, StringComparison.OrdinalIgnoreCase));
				if (shown == null) throw Fail(404, "SourceNotFound");
				return (shown, inspection);
			}
			catch (DepartmentTaskException) { throw; }
			catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or InvalidOperationException) { throw Fail(404, "SourceNotFound"); }
		}

		private static string ViolationLabel(RmsViolation violation) => ViolationReference(violation.RmsViolationId);

		private static string CallLabel(Call call) => Bounded(CallReference(call) + (string.IsNullOrWhiteSpace(call.Name) ? null : " " + call.Name.Trim()), 500);

		private FireProtectionActor FireActor(Ctx ctx) => new FireProtectionActor { DepartmentId = ctx.DepartmentId, UserId = ctx.UserId };

		/// <summary>A Readiness Pro fire watch the member can read (the fire-protection read gate: Readiness.FireWatch on and membership; history
		/// stays readable after Readiness Pro lapses). 404 SourceNotFound otherwise.</summary>
		private async Task<FireWatch> VisibleFireWatchAsync(Ctx ctx, string watchId)
		{
			if (string.IsNullOrWhiteSpace(watchId) || watchId.Length > 64 || _fireProtection == null) throw Fail(404, "SourceNotFound");
			try
			{
				var view = await _fireProtection.Value.WatchAsync(FireActor(ctx), watchId.Trim());
				if (view?.Watch == null || view.Watch.DepartmentId != ctx.DepartmentId) throw Fail(404, "SourceNotFound");
				return view.Watch;
			}
			catch (DepartmentTaskException) { throw; }
			catch (FireProtectionException) { throw Fail(404, "SourceNotFound"); }
		}

		/// <summary>A Readiness Pro impairment the member can read (same gate as a fire watch). 404 SourceNotFound otherwise.</summary>
		private async Task<FireImpairment> VisibleImpairmentAsync(Ctx ctx, string impairmentId)
		{
			if (string.IsNullOrWhiteSpace(impairmentId) || impairmentId.Length > 64 || _fireProtection == null) throw Fail(404, "SourceNotFound");
			try
			{
				var view = await _fireProtection.Value.ImpairmentAsync(FireActor(ctx), impairmentId.Trim());
				if (view?.Impairment == null || view.Impairment.DepartmentId != ctx.DepartmentId) throw Fail(404, "SourceNotFound");
				return view.Impairment;
			}
			catch (DepartmentTaskException) { throw; }
			catch (FireProtectionException) { throw Fail(404, "SourceNotFound"); }
		}

		/// <summary>A fire watch's label: its title (operational, never protected), else a short reference from its id.</summary>
		private static string FireWatchLabel(FireWatch watch) => Bounded(!string.IsNullOrWhiteSpace(watch.Title) ? watch.Title : "FW-" + ShortId(watch.Id), 500);

		/// <summary>An impairment's label: its tag number and title (operational), else a short reference from its id.</summary>
		private static string ImpairmentLabel(FireImpairment impairment)
		{
			var label = string.Join(" ", new[] { impairment.TagNumber, impairment.Title }.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()));
			return Bounded(label.Length > 0 ? label : "IMP-" + ShortId(impairment.Id), 500);
		}

		private static string ShortId(string id) => new string((id ?? string.Empty).Where(char.IsLetterOrDigit).Take(8).ToArray()).ToUpperInvariant();

		/// <summary>The call a Call-sourced create names: its CallId, else its reference read as a call id (0 when it is neither). A create and the
		/// recognition of its replay both read it this way.</summary>
		private static int CallIdFrom(int? callId, string sourceRef) =>
			callId ?? (int.TryParse(sourceRef?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0);

		/// <summary>Validates a create's source and returns the reference, label and call id taken from it.</summary>
		private async Task<(string SourceRef, string SourceLabel, int? CallId)> ResolveSourceAsync(Ctx ctx, int sourceKind, string sourceRef, int? callId)
		{
			if (sourceKind == (int)DepartmentTaskSourceKinds.InspectionViolation)
			{
				var (violation, _) = await VisibleViolationAsync(ctx, sourceRef);
				return (violation.RmsViolationId, ViolationLabel(violation), callId.HasValue ? (await VisibleCallAsync(ctx, callId.Value)).CallId : null);
			}
			if (sourceKind == (int)DepartmentTaskSourceKinds.Call)
			{
				var call = await VisibleCallAsync(ctx, CallIdFrom(callId, sourceRef));
				return (call.CallId.ToString(CultureInfo.InvariantCulture), CallLabel(call), call.CallId);
			}
			if (sourceKind == (int)DepartmentTaskSourceKinds.RecordRow)
			{
				// SM10b part 2: a Records row the member can read; the reference is normalized and the label taken from the record.
				var (record, section, row) = await VisibleRecordRowAsync(ctx, sourceRef);
				return (CanonicalRecordRowRef(record, section, row, sourceRef), RecordRowLabel(record, section, row), callId.HasValue ? (await VisibleCallAsync(ctx, callId.Value)).CallId : null);
			}
			if (sourceKind == (int)DepartmentTaskSourceKinds.FireWatch)
			{
				// A watch started from a call carries it; a call the member names must be visible to them as for any source.
				var watch = await VisibleFireWatchAsync(ctx, sourceRef);
				var watchCall = callId ?? watch.CallId;
				return (watch.Id, FireWatchLabel(watch), watchCall.HasValue ? (await VisibleCallOrNullAsync(ctx, watchCall.Value, callId.HasValue))?.CallId : null);
			}
			if (sourceKind == (int)DepartmentTaskSourceKinds.Impairment)
			{
				var impairment = await VisibleImpairmentAsync(ctx, sourceRef);
				return (impairment.Id, ImpairmentLabel(impairment), callId.HasValue ? (await VisibleCallAsync(ctx, callId.Value)).CallId : null);
			}
			// Any other source with a call id: the call must be the department's and visible.
			return (sourceRef, null, callId.HasValue ? (await VisibleCallAsync(ctx, callId.Value)).CallId : null);
		}

		/// <summary>The call a source carries: the member's own choice must be visible (404 otherwise); the call a fire watch was started from is
		/// kept only when the member can see it (null otherwise, so the watch still works as a source).</summary>
		private async Task<Call> VisibleCallOrNullAsync(Ctx ctx, int callId, bool required)
		{
			if (required) return await VisibleCallAsync(ctx, callId);
			try { return await VisibleCallAsync(ctx, callId); }
			catch (DepartmentTaskException) { return null; }
		}

		private static bool IsLinkableSource(int sourceKind) =>
			sourceKind is (int)DepartmentTaskSourceKinds.InspectionViolation or (int)DepartmentTaskSourceKinds.Call or (int)DepartmentTaskSourceKinds.RecordRow
				or (int)DepartmentTaskSourceKinds.FireWatch or (int)DepartmentTaskSourceKinds.Impairment;

		/// <summary>The source kinds a member creates a task from on the source's page (web "Create task", v4 CreateTask with a source).</summary>
		public static bool IsCreatableSource(int sourceKind) => IsLinkableSource(sourceKind);

		public async Task<DepartmentTaskSourceDraft> GetSourceDraftAsync(DepartmentTaskActor actor, int sourceKind, string sourceRef)
		{
			if (!IsLinkableSource(sourceKind)) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			var culture = CultureInfo.CurrentUICulture;
			if (sourceKind == (int)DepartmentTaskSourceKinds.RecordRow) return await RecordRowDraftAsync(ctx, sourceRef, culture);
			if (sourceKind == (int)DepartmentTaskSourceKinds.FireWatch)
			{
				var watch = await VisibleFireWatchAsync(ctx, sourceRef);
				var call = watch.CallId.HasValue ? await VisibleCallOrNullAsync(ctx, watch.CallId.Value, false) : null;
				return new DepartmentTaskSourceDraft
				{
					SourceKind = sourceKind, SourceRef = watch.Id, SourceLabel = FireWatchLabel(watch), CallId = call?.CallId,
					Title = Bounded(string.Format(culture, Localized(FireWatchTitleKey, DefaultFireWatchTitle, culture), FireWatchLabel(watch)), DepartmentTaskRules.TitleMaxLength)
				};
			}
			if (sourceKind == (int)DepartmentTaskSourceKinds.Impairment)
			{
				var impairment = await VisibleImpairmentAsync(ctx, sourceRef);
				// Due when the system is expected back in service (an open impairment's restore target), when one is set and still ahead.
				var due = impairment.ExpectedRestoreOn.HasValue && impairment.ExpectedRestoreOn.Value > Now ? impairment.ExpectedRestoreOn : null;
				return new DepartmentTaskSourceDraft
				{
					SourceKind = sourceKind, SourceRef = impairment.Id, SourceLabel = ImpairmentLabel(impairment), DueOn = due,
					Title = Bounded(string.Format(culture, Localized(ImpairmentTitleKey, DefaultImpairmentTitle, culture), ImpairmentLabel(impairment)), DepartmentTaskRules.TitleMaxLength)
				};
			}
			if (sourceKind == (int)DepartmentTaskSourceKinds.Call)
			{
				var call = await VisibleCallAsync(ctx, int.TryParse(sourceRef, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0);
				return new DepartmentTaskSourceDraft
				{
					SourceKind = sourceKind, SourceRef = call.CallId.ToString(CultureInfo.InvariantCulture), CallId = call.CallId, SourceLabel = CallLabel(call),
					Title = Bounded(string.Format(culture, Localized(CallTitleKey, DefaultCallTitle, culture), CallLabel(call)), DepartmentTaskRules.TitleMaxLength)
				};
			}
			var (violation, inspection) = await VisibleViolationAsync(ctx, sourceRef);
			// The corrective action is a protected Records field: the title stays generic (titles are plaintext metadata) and the text goes into
			// the private description only when the member's grant revealed it.
			var action = violation.CorrectiveAction;
			var redacted = string.IsNullOrWhiteSpace(action) ? false
				: action == ProtectedDataEnvelope.RedactionValue || ProtectedDataEnvelope.HasEnvelopePrefix(action)
				  || inspection?.Protection?.RedactedFields?.Any(f => string.Equals(f, "rmsviolations.correctiveaction", StringComparison.OrdinalIgnoreCase)) == true;
			return new DepartmentTaskSourceDraft
			{
				SourceKind = sourceKind, SourceRef = violation.RmsViolationId, SourceLabel = ViolationLabel(violation), DueOn = violation.DueOn,
				Title = Bounded(string.Format(culture, Localized(ViolationTitleKey, DefaultViolationTitle, culture), ViolationReference(violation.RmsViolationId)), DepartmentTaskRules.TitleMaxLength),
				Description = redacted ? null : Bounded(action, DepartmentTaskRules.TextMaxLength), DescriptionRedacted = redacted
			};
		}

		public async Task<DepartmentTaskLinkedTasks> GetLinkedTasksAsync(DepartmentTaskActor actor, int sourceKind, string sourceRef)
		{
			if (!IsLinkableSource(sourceKind) || string.IsNullOrWhiteSpace(sourceRef) || sourceRef.Length > 200) return new DepartmentTaskLinkedTasks();
			Ctx ctx;
			try { ctx = await ReadGateAsync(actor); }
			catch (DepartmentTaskException) { return new DepartmentTaskLinkedTasks(); }
			var rows = (await _rows.ListAsync<DepartmentTask>(ctx.DepartmentId, new { SourceKind = sourceKind, SourceRef = sourceRef.Trim() }, 0, 100, newestFirst: true)) ?? new List<DepartmentTask>();
			var visible = new List<DepartmentTask>();
			foreach (var row in rows.Where(r => r != null && r.DepartmentId == ctx.DepartmentId))
				if (await CanSeeAsync(ctx, row)) visible.Add(row);
			var labels = await LabelsAsync(ctx.DepartmentId, visible);
			return new DepartmentTaskLinkedTasks { Offered = true, CanCreate = ctx.Licensed, Items = visible.Select(t => Summary(t, labels)).ToList() };
		}

		// ---------------------------------------------------------------- bulk

		public async Task<DepartmentTaskBulkResult> BulkAsync(DepartmentTaskActor actor, DepartmentTaskBulkInput input)
		{
			if (input?.Items == null || !Enum.IsDefined(typeof(DepartmentTaskBulkActions), input.Action)) throw Fail(400, "InvalidInput");
			var items = input.Items.Where(i => i != null && !string.IsNullOrWhiteSpace(i.TaskId)).GroupBy(i => i.TaskId.Trim(), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
			if (items.Count == 0 || items.Count > DepartmentTaskRules.MaxBulkItems) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var action = (DepartmentTaskBulkActions)input.Action;
			if (action == DepartmentTaskBulkActions.Reassign) await AudienceAsync(ctx.DepartmentId, input.AudienceKind, input.AudienceId); // a bad target fails the whole batch once

			var result = new DepartmentTaskBulkResult();
			foreach (var item in items)
			{
				var id = item.TaskId.Trim();
				try
				{
					// The single-task path: its own gate, scope check, revision and transaction; one item's refusal never stops the rest.
					if (action == DepartmentTaskBulkActions.Reassign) await ReassignAsync(actor, id, item.Revision, input.AudienceKind, input.AudienceId);
					else await CancelAsync(actor, id, item.Revision, input.Note);
					result.Succeeded.Add(id);
				}
				catch (DepartmentTaskException ex)
				{
					result.Failed.Add(new DepartmentTaskBulkFailure { TaskId = id, StatusCode = ex.StatusCode, Code = ex.Code });
				}
				catch (Exception ex)
				{
					// A store or provider fault on one item: its transaction was discarded, so it is reported as not applied (the board shows
					// the generic error for an unknown code) and the remaining items are still attempted with their own results.
					Framework.Logging.LogException(ex, $"Bulk task {action} failed for one task in department {ctx.DepartmentId}.");
					result.Failed.Add(new DepartmentTaskBulkFailure { TaskId = id, StatusCode = 500, Code = BulkServerErrorCode });
				}
			}
			return result;
		}

		/// <summary>The bulk failure code for an item that failed on a server fault rather than a task rule.</summary>
		public const string BulkServerErrorCode = "ServerError";
	}
}
