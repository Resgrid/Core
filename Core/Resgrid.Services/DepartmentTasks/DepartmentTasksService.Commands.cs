using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;

namespace Resgrid.Services
{
	public sealed partial class DepartmentTasksService
	{
		private static readonly Regex RequestIdPattern = new Regex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

		/// <summary>Sources a member may name on create. Recurrence occurrences are system writes only (the sweep and a recurrence save);
		/// InspectionViolation, Call, FireWatch and Impairment are checked against the source (it exists in the department and the member can
		/// see it; fire watches and impairments through the fire-protection read gate, 2026-12-07).</summary>
		private static readonly HashSet<int> CreatableSources = new HashSet<int>
		{
			(int)DepartmentTaskSourceKinds.Manual, (int)DepartmentTaskSourceKinds.ChecklistItem, (int)DepartmentTaskSourceKinds.RecordRow,
			(int)DepartmentTaskSourceKinds.InspectionViolation, (int)DepartmentTaskSourceKinds.Call, (int)DepartmentTaskSourceKinds.FireWatch,
			(int)DepartmentTaskSourceKinds.Impairment
		};

		/// <summary>The number in the department's local year: TSK-{year}-{sequence:D6} (call under the department lock).</summary>
		private async Task NumberAsync(DepartmentTask task, Department department)
		{
			var now = Now;
			var year = now.Year;
			if (!string.IsNullOrWhiteSpace(department?.TimeZone))
			{
				try { year = Framework.DateTimeHelpers.GetLocalDateTime(now, department.TimeZone).Year; }
				catch (Exception ex) { Framework.Logging.LogException(ex); }
			}
			task.NumberYear = year;
			task.NumberSequence = await _rows.NextTaskNumberAsync(task.DepartmentId, year);
			task.DisplayNumber = string.Format(CultureInfo.InvariantCulture, "TSK-{0}-{1:D6}", year, task.NumberSequence);
		}

		/// <summary>
		/// Creates a task. A Person audience equal to the actor is a self task (D35: the licence only); anything else is managing others (seat +
		/// Manage tasks, within a locked manager's group). With <see cref="DepartmentTaskInput.RequestId"/> the create is idempotent for every
		/// source: the id is stored in <see cref="DepartmentTask.RequestId"/> (unique per creator in the department, never in SourceRef) and a
		/// resent request returns the task the same member already stored, before the mutable inputs (category, audience, source) are checked
		/// again. The same id with a different source is refused (409 Conflict), never answered with another task.
		/// </summary>
		public async Task<DepartmentTaskSummary> CreateAsync(DepartmentTaskActor actor, DepartmentTaskInput input, CancellationToken cancellationToken = default)
		{
			if (input == null) throw Fail(400, "InvalidInput");
			cancellationToken.ThrowIfCancellationRequested();
			var ctx = await WriteGateAsync(actor);
			var title = Text(input.Title, DepartmentTaskRules.TitleMaxLength, true);
			var description = Text(input.Description, DepartmentTaskRules.TextMaxLength);
			var due = Due(input.DueOn);
			if (!CreatableSources.Contains(input.SourceKind)) throw Fail(400, "InvalidInput");
			if (input.Priority.HasValue && !Enum.IsDefined(typeof(DepartmentTaskPriorities), input.Priority.Value)) throw Fail(400, "InvalidInput");
			var requestId = string.IsNullOrWhiteSpace(input.RequestId) ? null : input.RequestId.Trim();
			if (requestId != null && !RequestIdPattern.IsMatch(requestId)) throw Fail(400, "InvalidInput");
			if (input.CallId.HasValue && input.CallId.Value <= 0) throw Fail(400, "InvalidInput");
			// A create that was stored and whose response was lost: answered as stored, before the category (since archived), the audience (since
			// inactive) or the source (since deleted) could refuse the replay. The lookup repeats under the lock for concurrent duplicates.
			if (requestId != null)
			{
				var replay = await StoredRequestAsync(ctx, requestId, input);
				if (replay != null) return await SummaryAsync(ctx.DepartmentId, replay);
			}
			var sourceRef = input.SourceKind == (int)DepartmentTaskSourceKinds.Manual ? null : Text(input.SourceRef, 200);
			var requestedRef = sourceRef;
			var sourceLabel = Text(input.SourceLabel, 500);
			// SM10b sources: the call or violation must exist in the department and be visible to the member; the reference, label and call id
			// are taken from the source, never from the request. Fire watches and impairments the same, through the fire-protection read gate.
			var callId = input.CallId;
			if (IsLinkableSource(input.SourceKind) || callId.HasValue)
			{
				var linked = await ResolveSourceAsync(ctx, input.SourceKind, input.SourceKind == (int)DepartmentTaskSourceKinds.Manual ? null : sourceRef, callId);
				if (input.SourceKind != (int)DepartmentTaskSourceKinds.Manual) { sourceRef = linked.SourceRef; sourceLabel = linked.SourceLabel; }
				callId = linked.CallId;
			}

			var audienceId = input.AudienceKind == (int)DepartmentTaskAudienceKinds.Person && string.IsNullOrWhiteSpace(input.AudienceId) ? ctx.UserId : input.AudienceId;
			var audience = await AudienceAsync(ctx.DepartmentId, input.AudienceKind, audienceId);
			var self = audience.Kind == (int)DepartmentTaskAudienceKinds.Person && Same(audience.Id, ctx.UserId);
			if (!self) await RequireManageAsync(ctx, audience.Kind, audience.Id);

			DepartmentTaskCategory category = null;
			if (!string.IsNullOrWhiteSpace(input.CategoryId))
			{
				category = await CategoryAsync(ctx.DepartmentId, input.CategoryId.Trim());
				if (category == null || category.IsArchived) throw Fail(400, "CategoryNotFound");
			}
			var department = await _departments.GetDepartmentByIdAsync(ctx.DepartmentId, false);
			var recipients = self ? new HashSet<string>() : await AudienceMembersAsync(ctx.DepartmentId, audience.Kind, audience.Id, await ActiveMembersAsync(ctx.DepartmentId));
			recipients.RemoveWhere(u => Same(u, ctx.UserId));

			// The last point a cancelled request stops at: once the write starts, the create commits and its notices go out.
			cancellationToken.ThrowIfCancellationRequested();
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				if (requestId != null)
				{
					var existing = await StoredRequestAsync(ctx, requestId, input);
					if (existing != null) return await SummaryAsync(ctx.DepartmentId, existing);
				}
				var now = Now;
				var task = new DepartmentTask
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = ctx.DepartmentId, CreatedOn = now, CreatedBy = ctx.UserId, Title = title, CategoryId = category?.Id,
					Priority = input.Priority ?? category?.DefaultPriority ?? (int)DepartmentTaskPriorities.Normal, State = (int)DepartmentTaskStates.Open, DueOn = due,
					AudienceKind = audience.Kind, AudienceId = audience.Id, SourceKind = input.SourceKind, SourceRef = sourceRef, SourceLabel = sourceLabel, CallId = callId,
					Content = Encode(new DepartmentTaskContent { Description = description }), UpdatedOn = now, Revision = 1, RequestId = requestId,
					// The request's own spelling of a source the stored reference normalizes (a Records row's GroupId), for recognizing its replay.
					RequestSourceRef = requestId != null && requestedRef != null && !Same(requestedRef, sourceRef) ? requestedRef : null
				};
				if (!Enum.IsDefined(typeof(DepartmentTaskPriorities), task.Priority)) task.Priority = (int)DepartmentTaskPriorities.Normal;
				await NumberAsync(task, department);
				await SealAsync(ctx.Actor, task);
				await _rows.InsertAsync(task);
				await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Created, null, task.State,
					subjectUserId: audience.Kind == (int)DepartmentTaskAudienceKinds.Person ? audience.Id : null);
				if (!self)
				{
					await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Assigned, null, task.State,
						subjectUserId: audience.Kind == (int)DepartmentTaskAudienceKinds.Person ? audience.Id : null, recipients: recipients.Count);
					var snapshot = Copy(task);
					after.Add(() => { Publish(ctx.Access, Workflow(snapshot, category, DepartmentTaskWorkflowChanges.Assigned, ctx.UserId)); return Task.CompletedTask; });
					after.Add(() => NotifyAsync(ctx.DepartmentId, recipients, NotifyAssignedKey, snapshot, MembersNow(ctx.DepartmentId, snapshot.AudienceKind, snapshot.AudienceId)));
				}
				return await SummaryAsync(ctx.DepartmentId, task);
			});
		}

		/// <summary>
		/// The task this member already created under the request id, or null. One request id names one create: a stored task from another
		/// source (another kind, reference or call) is refused 409 Conflict, so a manual task never answers a sourced create or the reverse.
		/// </summary>
		private async Task<DepartmentTask> StoredRequestAsync(Ctx ctx, string requestId, DepartmentTaskInput input)
		{
			var stored = (await _rows.ListAsync<DepartmentTask>(ctx.DepartmentId, new { CreatedBy = ctx.UserId, RequestId = requestId }, 0, 1))?.FirstOrDefault();
			if (stored == null || stored.DepartmentId != ctx.DepartmentId) return null;
			if (!SameRequestSource(stored, input)) throw Fail(409, "Conflict");
			return stored;
		}

		/// <summary>
		/// Whether a resent create names the source its stored task came from, compared the way the create resolved it: a call by its id (the
		/// request's CallId, else its reference read as one: the precedence of creation, so "0042" is call 42), any other source by its reference
		/// as stored or as the request spelled it (<see cref="DepartmentTask.RequestSourceRef"/>, e.g. a Records row's GroupId), and a call id
		/// sent with another source by that id. The source is not read again, so a replay is still recognized after it was deleted.
		/// </summary>
		private static bool SameRequestSource(DepartmentTask stored, DepartmentTaskInput input)
		{
			if (stored.SourceKind != input.SourceKind) return false;
			var sourceRef = string.IsNullOrWhiteSpace(input.SourceRef) ? null : input.SourceRef.Trim();
			if (input.SourceKind == (int)DepartmentTaskSourceKinds.Call)
			{
				var callId = CallIdFrom(input.CallId, sourceRef);
				return callId > 0 && stored.CallId == callId;
			}
			if (input.CallId.HasValue && stored.CallId != input.CallId) return false;
			if (input.SourceKind == (int)DepartmentTaskSourceKinds.Manual) return true; // a manual create stores no reference
			if (sourceRef == null) return string.IsNullOrWhiteSpace(stored.SourceRef);
			return Same(stored.SourceRef, sourceRef) || Same(stored.RequestSourceRef, sourceRef);
		}

		/// <summary>A detached copy for after-commit work (the workflow payload never sees later mutations or revealed text).</summary>
		private static DepartmentTask Copy(DepartmentTask task)
		{
			var copy = JsonConvert.DeserializeObject<DepartmentTask>(JsonConvert.SerializeObject(task));
			copy.Content = null;
			return copy;
		}

		public async Task<DepartmentTaskSummary> EditAsync(DepartmentTaskActor actor, string taskId, DepartmentTaskEdit edit)
		{
			if (edit == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			var title = Text(edit.Title, DepartmentTaskRules.TitleMaxLength, true);
			var description = Text(edit.Description, DepartmentTaskRules.TextMaxLength);
			var due = Due(edit.DueOn);
			if (!Enum.IsDefined(typeof(DepartmentTaskPriorities), edit.Priority)) throw Fail(400, "InvalidInput");
			DepartmentTaskCategory category = null;
			if (!string.IsNullOrWhiteSpace(edit.CategoryId))
			{
				category = await CategoryAsync(ctx.DepartmentId, edit.CategoryId.Trim());
				if (category == null) throw Fail(400, "CategoryNotFound");
			}
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var task = await TaskRowAsync(ctx, taskId);
				if (task.Revision != edit.Revision) throw Fail(409, "Conflict");
				if (!DepartmentTaskRules.IsOpenWork((DepartmentTaskStates)task.State)) throw Fail(400, "InvalidTransition");
				if (!(IsSelfTask(task) && Same(task.CreatedBy, ctx.UserId))) await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
				if (category != null && category.IsArchived && !string.Equals(category.Id, task.CategoryId, StringComparison.OrdinalIgnoreCase)) throw Fail(400, "CategoryNotFound");
				// A form rendered without a grant posts the redaction placeholder back: that keeps the stored text (never writes "REDACTED").
				var contentChanged = false;
				if (description != ProtectedDataEnvelope.RedactionValue)
				{
					var stored = task.Content;
					var content = await OpenContentForWriteAsync(ctx.Actor, task);
					contentChanged = !string.Equals(content.Description ?? string.Empty, description ?? string.Empty, StringComparison.Ordinal);
					if (contentChanged) { content.Description = description; task.Content = Encode(content); }
					else task.Content = stored; // opened only for the compare: the stored envelope stays as it was
				}
				var dueChanged = task.DueOn != due;
				task.Title = title; task.CategoryId = category?.Id; task.Priority = edit.Priority; task.DueOn = due;
				// A new due date can become overdue again (the overdue marker belongs to the date it was raised for).
				if (dueChanged) task.OverdueRaisedOn = null;
				await SaveTaskAsync(ctx.Actor, task, contentChanged);
				if (dueChanged) await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.DueChanged, task.State, task.State);
				return await SummaryAsync(ctx.DepartmentId, task);
			});
		}

		/// <summary>The shared shape of every state step: gate, the row under the lock, the revision, then the command.</summary>
		private async Task<DepartmentTaskSummary> StepAsync(DepartmentTaskActor actor, string taskId, int revision, Func<Ctx, DepartmentTask, DepartmentTaskCategory, List<Func<Task>>, Task> command)
		{
			var ctx = await WriteGateAsync(actor);
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var task = await TaskRowAsync(ctx, taskId);
				if (task.Revision != revision) throw Fail(409, "Conflict");
				var category = await CategoryAsync(ctx.DepartmentId, task.CategoryId);
				await command(ctx, task, category, after);
				return await SummaryAsync(ctx.DepartmentId, task);
			});
		}

		private static void Transition(DepartmentTask task, DepartmentTaskStates to, DepartmentTaskCategory category)
		{
			if (!DepartmentTaskRules.CanTransition((DepartmentTaskStates)task.State, to, category?.RequiresVerification == true)) throw Fail(400, "InvalidTransition");
		}

		/// <summary>The work belongs to the actor (person, claimer, or audience of an unclaimed shared task), or the actor manages it.</summary>
		private async Task RequireWorkerOrManagerAsync(Ctx ctx, DepartmentTask task)
		{
			if (IsWorker(ctx, task)) return;
			await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
		}

		private void AfterPublish(List<Func<Task>> after, Ctx ctx, DepartmentTask task, DepartmentTaskCategory category, DepartmentTaskWorkflowChanges change)
		{
			var snapshot = Copy(task);
			after.Add(() => { Publish(ctx.Access, Workflow(snapshot, category, change, ctx.UserId)); return Task.CompletedTask; });
		}

		/// <summary>First claim wins: the conditional write on Revision gives a concurrent second claimer 409 Conflict.</summary>
		public Task<DepartmentTaskSummary> ClaimAsync(DepartmentTaskActor actor, string taskId, int revision) => StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
		{
			if (!IsShared(task)) throw Fail(400, "InvalidTransition");
			if (!string.IsNullOrWhiteSpace(task.ClaimedByUserId)) throw Fail(409, "Conflict");
			Transition(task, DepartmentTaskStates.InProgress, category);
			if (task.State != (int)DepartmentTaskStates.Open) throw Fail(400, "InvalidTransition");
			if (!ctx.InAudience(task.AudienceKind, task.AudienceId)) throw Fail(403, "NotInAudience");
			var from = task.State;
			task.ClaimedByUserId = ctx.UserId; task.StartedOn ??= Now; task.State = (int)DepartmentTaskStates.InProgress;
			await SaveTaskAsync(ctx.Actor, task, false);
			await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Claimed, from, task.State, subjectUserId: ctx.UserId);
		});

		/// <summary>The claimer or a manager hands a shared task back to its audience (InProgress or Blocked → Open, unclaimed).</summary>
		public Task<DepartmentTaskSummary> ReleaseAsync(DepartmentTaskActor actor, string taskId, int revision) => StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
		{
			if (!IsShared(task) || string.IsNullOrWhiteSpace(task.ClaimedByUserId)
				|| task.State is not ((int)DepartmentTaskStates.InProgress or (int)DepartmentTaskStates.Blocked)) throw Fail(400, "InvalidTransition");
			if (!Same(task.ClaimedByUserId, ctx.UserId)) await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
			var from = task.State; var previous = task.ClaimedByUserId;
			task.ClaimedByUserId = null; task.StartedOn = null; task.State = (int)DepartmentTaskStates.Open;
			await SaveTaskAsync(ctx.Actor, task, false);
			await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Released, from, task.State, subjectUserId: previous);
		});

		/// <summary>Open → InProgress by the person it is for or its claimer; on an unclaimed shared task starting is claiming.</summary>
		public Task<DepartmentTaskSummary> StartAsync(DepartmentTaskActor actor, string taskId, int revision) => StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
		{
			if (task.State != (int)DepartmentTaskStates.Open) throw Fail(400, "InvalidTransition");
			Transition(task, DepartmentTaskStates.InProgress, category);
			if (!IsWorker(ctx, task)) throw Fail(403, "NotInAudience");
			var claim = IsShared(task) && string.IsNullOrWhiteSpace(task.ClaimedByUserId);
			var from = task.State;
			task.ClaimedByUserId ??= ctx.UserId; task.StartedOn ??= Now; task.State = (int)DepartmentTaskStates.InProgress;
			await SaveTaskAsync(ctx.Actor, task, false);
			await AppendEventAsync(ctx.Actor, task, claim ? DepartmentTaskEventKinds.Claimed : DepartmentTaskEventKinds.Started, from, task.State, subjectUserId: ctx.UserId);
		});

		public Task<DepartmentTaskSummary> BlockAsync(DepartmentTaskActor actor, string taskId, int revision, string reason)
		{
			var note = Text(reason, DepartmentTaskRules.TextMaxLength);
			return StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
			{
				Transition(task, DepartmentTaskStates.Blocked, category);
				await RequireWorkerOrManagerAsync(ctx, task);
				var from = task.State;
				var changed = false;
				if (note != null)
				{
					var content = await OpenContentForWriteAsync(ctx.Actor, task);
					content.BlockReason = note; task.Content = Encode(content); changed = true;
				}
				task.State = (int)DepartmentTaskStates.Blocked;
				await SaveTaskAsync(ctx.Actor, task, changed);
				await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Blocked, from, task.State, note);
			});
		}

		/// <summary>Blocked → InProgress; the unblocker takes an unclaimed shared task they belong to, and a Person task stays with its person.</summary>
		public Task<DepartmentTaskSummary> UnblockAsync(DepartmentTaskActor actor, string taskId, int revision) => StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
		{
			if (task.State != (int)DepartmentTaskStates.Blocked) throw Fail(400, "InvalidTransition");
			Transition(task, DepartmentTaskStates.InProgress, category);
			await RequireWorkerOrManagerAsync(ctx, task);
			var from = task.State;
			if (task.AudienceKind == (int)DepartmentTaskAudienceKinds.Person) task.ClaimedByUserId ??= task.AudienceId;
			else if (string.IsNullOrWhiteSpace(task.ClaimedByUserId) && ctx.InAudience(task.AudienceKind, task.AudienceId)) task.ClaimedByUserId = ctx.UserId;
			task.StartedOn ??= Now; task.State = (int)DepartmentTaskStates.InProgress;
			await SaveTaskAsync(ctx.Actor, task, false);
			await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Unblocked, from, task.State);
		});

		/// <summary>Open or InProgress → Done with a note only. A category that asks for a photo or a signature refuses this path (400 PhotoRequired /
		/// SignatureRequired): use the completion input.</summary>
		public Task<DepartmentTaskSummary> CompleteAsync(DepartmentTaskActor actor, string taskId, int revision, string note) =>
			CompleteAsync(actor, taskId, revision, new DepartmentTaskCompletionInput { Note = note });

		/// <summary>Done → Verified by a seated manager; with VerifierMustDiffer (default) never by the completer (403 SeparationOfDuties).</summary>
		public Task<DepartmentTaskSummary> VerifyAsync(DepartmentTaskActor actor, string taskId, int revision) => StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
		{
			if (category?.RequiresVerification != true) throw Fail(400, "InvalidTransition");
			Transition(task, DepartmentTaskStates.Verified, category);
			await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
			if (category.VerifierMustDiffer && Same(task.CompletedByUserId, ctx.UserId)) throw Fail(403, "SeparationOfDuties");
			var from = task.State;
			task.VerifiedByUserId = ctx.UserId; task.VerifiedOn = Now; task.State = (int)DepartmentTaskStates.Verified;
			await SaveTaskAsync(ctx.Actor, task, false);
			await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Verified, from, task.State);
			AfterPublish(after, ctx, task, category, DepartmentTaskWorkflowChanges.Verified);
		});

		/// <summary>The verifier sends a Done task back (InProgress, event Returned) with a note.</summary>
		public Task<DepartmentTaskSummary> ReturnAsync(DepartmentTaskActor actor, string taskId, int revision, string note)
		{
			var text = Text(note, DepartmentTaskRules.TextMaxLength);
			return StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
			{
				if (category?.RequiresVerification != true || task.State != (int)DepartmentTaskStates.Done) throw Fail(400, "InvalidTransition");
				Transition(task, DepartmentTaskStates.InProgress, category);
				await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
				if (text == null) throw Fail(400, "NoteRequired");
				var from = task.State;
				task.CompletedByUserId = null; task.CompletedOn = null; task.State = (int)DepartmentTaskStates.InProgress;
				await SaveTaskAsync(ctx.Actor, task, false);
				await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Returned, from, task.State, text, OwnerOf(task));
			});
		}

		/// <summary>Cancels open work: a manager (audited when it is not their own self task), or the creator of their own self task.</summary>
		public Task<DepartmentTaskSummary> CancelAsync(DepartmentTaskActor actor, string taskId, int revision, string note)
		{
			var text = Text(note, DepartmentTaskRules.TextMaxLength);
			return StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
			{
				Transition(task, DepartmentTaskStates.Cancelled, category);
				var ownSelfTask = IsSelfTask(task) && Same(task.CreatedBy, ctx.UserId);
				if (!ownSelfTask) await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
				var from = task.State;
				var changed = false;
				if (text != null)
				{
					var content = await OpenContentForWriteAsync(ctx.Actor, task);
					content.CancelNote = text; task.Content = Encode(content); changed = true;
				}
				task.State = (int)DepartmentTaskStates.Cancelled; task.CancelledOn = Now; task.CancelledByUserId = ctx.UserId; task.CancelKind = (int)DepartmentTaskCancelKinds.Cancelled;
				await SaveTaskAsync(ctx.Actor, task, changed);
				await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Cancelled, from, task.State, text);
				if (!ownSelfTask)
					await AuditAsync(ctx.Actor, AuditLogTypes.DepartmentTaskCancelledByManager, task.Id, new
					{
						TaskId = task.Id, task.DisplayNumber, FromState = from, ToState = task.State, task.CancelKind, task.AudienceKind, task.AudienceId,
						AssigneeUserId = OwnerOf(task), task.CreatedBy, task.Revision
					});
				AfterPublish(after, ctx, task, category, DepartmentTaskWorkflowChanges.Cancelled);
			});
		}

		/// <summary>A seated manager reopens a Done, Verified or Cancelled task (Open, unclaimed; audited).</summary>
		public Task<DepartmentTaskSummary> ReopenAsync(DepartmentTaskActor actor, string taskId, int revision, string note)
		{
			var text = Text(note, DepartmentTaskRules.TextMaxLength);
			return StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
			{
				Transition(task, DepartmentTaskStates.Open, category);
				await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
				var from = task.State;
				task.State = (int)DepartmentTaskStates.Open; task.ClaimedByUserId = null; task.StartedOn = null; task.CompletedByUserId = null; task.CompletedOn = null;
				task.VerifiedByUserId = null; task.VerifiedOn = null; task.CancelledOn = null; task.CancelledByUserId = null; task.CancelKind = null;
				await SaveTaskAsync(ctx.Actor, task, false);
				await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Reopened, from, task.State, text);
				await AuditAsync(ctx.Actor, AuditLogTypes.DepartmentTaskReopened, task.Id, new
				{
					TaskId = task.Id, task.DisplayNumber, FromState = from, ToState = task.State, task.AudienceKind, task.AudienceId, task.Revision
				});
			});
		}

		/// <summary>A seated manager gives open work to another audience (Open again unless Blocked; audited; TaskAssigned unless it is now the
		/// manager's own).</summary>
		public async Task<DepartmentTaskSummary> ReassignAsync(DepartmentTaskActor actor, string taskId, int revision, int audienceKind, string audienceId)
		{
			var ctx = await WriteGateAsync(actor);
			var audience = await AudienceAsync(ctx.DepartmentId, audienceKind, audienceId);
			await RequireManageAsync(ctx, audience.Kind, audience.Id);
			var toSelf = audience.Kind == (int)DepartmentTaskAudienceKinds.Person && Same(audience.Id, ctx.UserId);
			var recipients = toSelf ? new HashSet<string>() : await AudienceMembersAsync(ctx.DepartmentId, audience.Kind, audience.Id, await ActiveMembersAsync(ctx.DepartmentId));
			recipients.RemoveWhere(u => Same(u, ctx.UserId));
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var task = await TaskRowAsync(ctx, taskId);
				if (task.Revision != revision) throw Fail(409, "Conflict");
				if (!DepartmentTaskRules.IsOpenWork((DepartmentTaskStates)task.State)) throw Fail(400, "InvalidTransition");
				await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
				if (task.AudienceKind == audience.Kind && string.Equals(task.AudienceId, audience.Id, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(task.ClaimedByUserId))
					throw Fail(400, "InvalidInput");
				var category = await CategoryAsync(ctx.DepartmentId, task.CategoryId);
				var from = task.State; var fromKind = task.AudienceKind; var fromId = task.AudienceId; var fromOwner = OwnerOf(task);
				task.AudienceKind = audience.Kind; task.AudienceId = audience.Id; task.ClaimedByUserId = null; task.StartedOn = null;
				if (task.State == (int)DepartmentTaskStates.InProgress) task.State = (int)DepartmentTaskStates.Open;
				await SaveTaskAsync(ctx.Actor, task, false);
				await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Assigned, from, task.State,
					subjectUserId: audience.Kind == (int)DepartmentTaskAudienceKinds.Person ? audience.Id : null, recipients: recipients.Count);
				await AuditAsync(ctx.Actor, AuditLogTypes.DepartmentTaskReassigned, task.Id, new
				{
					TaskId = task.Id, task.DisplayNumber, FromState = from, ToState = task.State, FromAudienceKind = fromKind, FromAudienceId = fromId,
					ToAudienceKind = task.AudienceKind, ToAudienceId = task.AudienceId, PreviousAssigneeUserId = fromOwner, task.Revision
				});
				if (!toSelf)
				{
					var snapshot = Copy(task);
					after.Add(() => { Publish(ctx.Access, Workflow(snapshot, category, DepartmentTaskWorkflowChanges.Assigned, ctx.UserId)); return Task.CompletedTask; });
					after.Add(() => NotifyAsync(ctx.DepartmentId, recipients, NotifyAssignedKey, snapshot, MembersNow(ctx.DepartmentId, snapshot.AudienceKind, snapshot.AudienceId)));
				}
				return await SummaryAsync(ctx.DepartmentId, task);
			});
		}

		/// <summary>A comment on the timeline (append-only, private note); anyone who sees the task while the add-on is licensed. The task row
		/// is not touched, so a comment never conflicts with a claim.</summary>
		public async Task CommentAsync(DepartmentTaskActor actor, string taskId, string note)
		{
			var text = Text(note, DepartmentTaskRules.TextMaxLength);
			if (text == null) throw Fail(400, "NoteRequired");
			var ctx = await WriteGateAsync(actor);
			await WriteAsync(ctx.DepartmentId, async after =>
			{
				var task = await TaskRowAsync(ctx, taskId);
				await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Commented, task.State, task.State, text);
				return true;
			});
		}
	}
}
