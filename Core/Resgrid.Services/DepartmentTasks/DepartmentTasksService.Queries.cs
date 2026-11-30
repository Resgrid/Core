using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Services
{
	public sealed partial class DepartmentTasksService
	{
		private static readonly Regex ColorPattern = new Regex("^#[0-9a-fA-F]{6}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

		/// <summary>The most timeline entries a task detail shows (the newest ones; the detail says when earlier ones exist).</summary>
		public const int MaxTimeline = 1000;

		// ---------------------------------------------------------------- categories

		/// <summary>The rows one category page reads; <see cref="AllCategoriesAsync"/> reads page after page.</summary>
		private const int CategoryPage = 500;

		/// <summary>Every category of the department (archived ones included), oldest first: selectors, the sweep's ladders and the evidence need
		/// the whole inventory, not its first page. Categories are small configuration rows. <paramref name="cancellationToken"/> reaches each page
		/// read and is checked before every page, so a cancelled caller's read stops with it.</summary>
		private async Task<List<DepartmentTaskCategory>> AllCategoriesAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			var all = new List<DepartmentTaskCategory>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (var skip = 0; ; skip += CategoryPage)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var page = await _rows.ListAsync<DepartmentTaskCategory>(departmentId, null, skip, CategoryPage, false, cancellationToken) ?? new List<DepartmentTaskCategory>();
				var added = 0;
				foreach (var category in page)
					if (category != null && category.DepartmentId == departmentId && seen.Add(category.Id ?? string.Empty)) { all.Add(category); added++; }
				// A short page is the last; a page with nothing new (a store ignoring skip) must not loop.
				if (page.Count < CategoryPage || added == 0) return all;
			}
		}

		public async Task<List<DepartmentTaskCategory>> GetCategoriesAsync(DepartmentTaskActor actor, bool includeArchived = false)
		{
			var ctx = await ReadGateAsync(actor);
			var categories = await AllCategoriesAsync(ctx.DepartmentId);
			// Presets are copied on first use, and only while the department can write (no write happens read-only or unoffered).
			if (categories.Count == 0 && ctx.Licensed)
				categories = await WriteAsync(ctx.DepartmentId, async after =>
				{
					var existing = await _rows.ListAsync<DepartmentTaskCategory>(ctx.DepartmentId, null, 0, 500) ?? new List<DepartmentTaskCategory>();
					if (existing.Count > 0) return existing;
					var now = Now;
					foreach (var preset in DepartmentTaskRules.Presets())
					{
						preset.Id = Guid.NewGuid().ToString("D"); preset.DepartmentId = ctx.DepartmentId; preset.CreatedOn = now; preset.CreatedBy = ctx.UserId;
						preset.UpdatedOn = now; preset.Revision = 1;
						await _rows.InsertAsync(preset);
						existing.Add(preset);
					}
					return existing;
				});
			return categories.Where(c => includeArchived || !c.IsArchived).OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		/// <summary>
		/// Creates (blank <paramref name="categoryId"/>) or edits a category. Categories stay department-admin configuration (§12.4 "task categories
		/// stay department-admin only"); as a Workforce Pro management action they also need the licence and the admin's own seat (§11.3).
		/// </summary>
		public async Task<DepartmentTaskCategory> SaveCategoryAsync(DepartmentTaskActor actor, string categoryId, DepartmentTaskCategoryInput input)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			if (!ctx.IsAdmin) throw Fail(403, "PermissionRequired");
			if (input == null) throw Fail(400, "InvalidInput");
			var name = Text(input.Name, DepartmentTaskRules.CategoryNameMaxLength, true);
			var color = string.IsNullOrWhiteSpace(input.Color) ? null : input.Color.Trim();
			if (color != null && !ColorPattern.IsMatch(color)) throw Fail(400, "InvalidInput");
			if (!Enum.IsDefined(typeof(DepartmentTaskPriorities), input.DefaultPriority)) throw Fail(400, "InvalidInput");
			if (input.DueSoonMinutes < 0 || input.DueSoonMinutes > 7 * 24 * 60) throw Fail(400, "InvalidInput");
			if (input.SortOrder < 0 || input.SortOrder > 10000) throw Fail(400, "InvalidInput");
			if (input.CompletionSignatureLevel.HasValue && !Enum.IsDefined(typeof(SignatureLevels), input.CompletionSignatureLevel.Value)) throw Fail(400, "InvalidInput");
			var ladder = new List<DepartmentTaskEscalationStep>();
			var steps = (input.Escalation ?? new List<DepartmentTaskEscalationStep>()).Where(s => s != null).ToList();
			if (steps.Count > 5) throw Fail(400, "InvalidInput");
			foreach (var step in steps)
			{
				if (step.AfterMinutes < 0 || step.AfterMinutes > 30 * 24 * 60) throw Fail(400, "InvalidInput");
				string target = null;
				if (step.TargetKind != 0)
				{
					if (step.TargetKind is not ((int)DepartmentTaskAudienceKinds.Person or (int)DepartmentTaskAudienceKinds.Role or (int)DepartmentTaskAudienceKinds.Group))
						throw Fail(400, "InvalidInput");
					target = (await AudienceAsync(ctx.DepartmentId, step.TargetKind, step.TargetId)).Id;
				}
				ladder.Add(new DepartmentTaskEscalationStep { AfterMinutes = step.AfterMinutes, TargetKind = step.TargetKind, TargetId = target });
			}
			var escalationJson = ladder.Count == 0 ? null : Newtonsoft.Json.JsonConvert.SerializeObject(ladder.OrderBy(s => s.AfterMinutes).ToList());

			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var now = Now;
				var created = string.IsNullOrWhiteSpace(categoryId);
				DepartmentTaskCategory row;
				if (created)
					row = new DepartmentTaskCategory { Id = Guid.NewGuid().ToString("D"), DepartmentId = ctx.DepartmentId, CreatedOn = now, CreatedBy = ctx.UserId, Revision = 1 };
				else
				{
					row = await CategoryAsync(ctx.DepartmentId, categoryId) ?? throw Fail(404, "CategoryNotFound");
					if (row.Revision != input.Revision) throw Fail(409, "Conflict");
				}
				var wasArchived = row.IsArchived;
				row.Name = name; row.Color = color; row.SortOrder = input.SortOrder; row.IsArchived = input.IsArchived; row.DefaultPriority = input.DefaultPriority;
				row.RequiresVerification = input.RequiresVerification; row.VerifierMustDiffer = input.VerifierMustDiffer; row.CompletionNoteRequired = input.CompletionNoteRequired;
				row.CompletionPhotoRequired = input.CompletionPhotoRequired; row.CompletionSignatureLevel = input.CompletionSignatureLevel; row.EscalationJson = escalationJson;
				row.DueSoonMinutes = input.DueSoonMinutes; row.UpdatedOn = now;
				if (created) await _rows.InsertAsync(row);
				else
				{
					var expected = row.Revision; row.Revision = expected + 1;
					if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
				}
				await AuditAsync(ctx.Actor, AuditLogTypes.DepartmentTaskCategoryChanged, row.Id, new
				{
					Action = created ? "Created" : row.IsArchived && !wasArchived ? "Archived" : !row.IsArchived && wasArchived ? "Restored" : "Updated",
					row.Id, row.Name, row.Color, row.SortOrder, row.IsArchived, row.DefaultPriority, row.RequiresVerification, row.VerifierMustDiffer, row.CompletionNoteRequired,
					row.CompletionPhotoRequired, row.CompletionSignatureLevel, row.DueSoonMinutes, Escalation = ladder, row.Revision
				});
				return row;
			});
		}

		// ---------------------------------------------------------------- lists

		/// <summary>The states a list shows: the asked ones, or open work plus Done (Done only while it awaits verification: see
		/// <see cref="ListRowQuery"/>). Awaiting verification alone keeps Done only.</summary>
		private static List<int> ListStates(DepartmentTaskQuery query)
		{
			var states = query.States?.Where(s => Enum.IsDefined(typeof(DepartmentTaskStates), s)).Distinct().ToList();
			if (query.OverdueOnly || query.OwnerInactiveOnly) states = (states ?? OpenWork.ToList()).Where(s => OpenWork.Contains(s)).ToList();
			if (query.AwaitingVerificationOnly) states = (states ?? new List<int> { (int)DepartmentTaskStates.Done }).Where(s => s == (int)DepartmentTaskStates.Done).ToList();
			return states;
		}

		private static int CompareListOrder(DepartmentTask a, DepartmentTask b)
		{
			// The repository's order: soonest due first, undated last, then newest created, then id.
			if (a.DueOn.HasValue != b.DueOn.HasValue) return a.DueOn.HasValue ? -1 : 1;
			if (a.DueOn.HasValue && a.DueOn.Value != b.DueOn.Value) return a.DueOn.Value.CompareTo(b.DueOn.Value);
			if (a.CreatedOn != b.CreatedOn) return b.CreatedOn.CompareTo(a.CreatedOn);
			return string.CompareOrdinal(a.Id, b.Id);
		}

		/// <summary>The list's filters as the repository applies them before counting and paging. Without asked states, and for "awaiting
		/// verification", a Done task shows only while its category requires verification (Done without verification is final); asked states
		/// otherwise return what they name.</summary>
		private DepartmentTaskRowQuery ListRowQuery(DepartmentTaskQuery query, List<int> states) => new DepartmentTaskRowQuery
		{
			States = states, CategoryId = string.IsNullOrWhiteSpace(query.CategoryId) ? null : query.CategoryId.Trim(), DueBefore = query.OverdueOnly ? Now : null,
			DoneAwaitingVerificationOnly = query.States == null || query.AwaitingVerificationOnly
		};

		/// <summary>An audience in a list of audiences: the kind exactly, the id as the repository matches it (case-insensitively).</summary>
		private static bool ContainsAudience(IEnumerable<(int Kind, string Id)> audiences, (int Kind, string Id) audience) =>
			audiences.Any(a => a.Kind == audience.Kind && Same(a.Id, audience.Id));

		public async Task<DepartmentTaskPage> ListAsync(DepartmentTaskActor actor, DepartmentTaskQuery query)
		{
			var ctx = await ReadGateAsync(actor);
			query ??= new DepartmentTaskQuery();
			var skip = Math.Clamp(query.Skip, 0, 100000);
			var take = Math.Clamp(query.Take <= 0 ? 50 : query.Take, 1, MaxTake);
			var states = ListStates(query);
			if (states != null && states.Count == 0) return new DepartmentTaskPage { Skip = skip, Take = take };
			var rowQuery = ListRowQuery(query, states);
			var filter = query.AudienceKind.HasValue && !string.IsNullOrWhiteSpace(query.AudienceId) ? ((int Kind, string Id)?)(query.AudienceKind.Value, query.AudienceId.Trim()) : null;

			// Every lane is one repository read: its predicates are applied in the database, so the total and the page cover the whole set.
			switch (query.Lane)
			{
				case DepartmentTaskLanes.MyAudiences:
				{
					var audiences = ctx.SharedAudiences.Where(a => filter == null || a.Kind == filter.Value.Kind && Same(a.Id, filter.Value.Id)).ToList();
					if (audiences.Count == 0) return new DepartmentTaskPage { Skip = skip, Take = take };
					rowQuery.Audiences = audiences; rowQuery.UnclaimedOnly = true;
					break;
				}
				case DepartmentTaskLanes.CreatedByMe:
					// "Created by me for others": my own self tasks are in Mine.
					rowQuery.Audiences = filter == null ? null : new[] { filter.Value };
					rowQuery.CreatedBy = ctx.UserId; rowQuery.ExcludeSelfTasks = true;
					break;
				case DepartmentTaskLanes.Board:
				{
					// The board: Manage tasks and the seat; read-only after a lapse (nobody holds a licensed seat then, D34), permission alone.
					if (!ctx.HasPermission) throw Fail(403, "PermissionRequired");
					if (ctx.Licensed && !ctx.Seated) throw Fail(403, "SeatRequired");
					var scope = await BoardScopeAsync(ctx);
					rowQuery.Audiences = scope;
					if (filter != null)
					{
						if (scope != null && !ContainsAudience(scope, filter.Value)) return new DepartmentTaskPage { Skip = skip, Take = take };
						rowQuery.Audiences = new[] { filter.Value };
					}
					break;
				}
				default:
					// Mine: tasks for me as a person, plus shared tasks I claimed.
					rowQuery.Audiences = filter == null ? null : new[] { filter.Value };
					rowQuery.MineOf = ctx.UserId;
					break;
			}

			if (query.OwnerInactiveOnly)
			{
				// "Needs an owner", as the board's tile counts it: the owners of the lane's open work (one row per owner, the whole set), those no
				// longer active, then those owners' tasks counted and paged in the database.
				var owners = await InactiveOwnersAsync(ctx.DepartmentId, rowQuery);
				if (owners.Count == 0) return new DepartmentTaskPage { Skip = skip, Take = take };
				rowQuery.OwnerIn = owners;
			}

			var (rows, total) = await _rows.QueryTasksAsync(ctx.DepartmentId, rowQuery, skip, take);
			var items = rows ?? new List<DepartmentTask>();
			var labels = await LabelsAsync(ctx.DepartmentId, items);
			return new DepartmentTaskPage { Items = items.Select(t => Summary(t, labels)).ToList(), Total = total, Skip = skip, Take = take };
		}

		/// <summary>The owners of a query's tasks who are no longer active members (the "needs an owner" definition of the board's tile).</summary>
		private async Task<List<string>> InactiveOwnersAsync(int departmentId, DepartmentTaskRowQuery rowQuery)
		{
			var active = await ActiveMembersAsync(departmentId);
			return ((await _rows.TaskOwnerCountsAsync(departmentId, rowQuery)) ?? new List<DepartmentTaskOwnerCount>())
				.Select(o => o.OwnerUserId).Where(o => !string.IsNullOrWhiteSpace(o) && !active.Contains(o)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>The board's audiences: null for a department-wide manager; for a locked-to-group manager their group, its members and the
		/// units stationed in it.</summary>
		private async Task<List<(int Kind, string Id)>> BoardScopeAsync(Ctx ctx)
		{
			if (!ctx.LockedToGroup) return null;
			var scope = new List<(int Kind, string Id)>();
			if (!ctx.GroupId.HasValue) return scope;
			var groupId = ctx.GroupId.Value;
			scope.Add(((int)DepartmentTaskAudienceKinds.Group, groupId.ToString(CultureInfo.InvariantCulture)));
			foreach (var member in (await _groups.GetAllMembersForGroupAsync(groupId)) ?? new List<DepartmentGroupMember>())
				if (member != null && member.DepartmentId == ctx.DepartmentId && !string.IsNullOrWhiteSpace(member.UserId))
					scope.Add(((int)DepartmentTaskAudienceKinds.Person, member.UserId));
			foreach (var unit in (await _units.GetUnitsForDepartmentAsync(ctx.DepartmentId)) ?? new List<Unit>())
				if (unit != null && unit.DepartmentId == ctx.DepartmentId && unit.StationGroupId == groupId)
					scope.Add(((int)DepartmentTaskAudienceKinds.Unit, unit.UnitId.ToString(CultureInfo.InvariantCulture)));
			return scope;
		}

		public async Task<DepartmentTaskBoardCounts> GetBoardCountsAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.HasPermission) throw Fail(403, "PermissionRequired");
			if (ctx.Licensed && !ctx.Seated) throw Fail(403, "SeatRequired");
			var scope = await BoardScopeAsync(ctx);
			var counts = new DepartmentTaskBoardCounts();
			if (scope != null && scope.Count == 0) return counts;
			var now = Now;
			// Open = all open work (Open, InProgress, Blocked); the other tiles overlap it. Every tile counts the whole scoped set in the database.
			async Task<int> Count(DepartmentTaskRowQuery rowQuery) => (await _rows.QueryTasksAsync(ctx.DepartmentId, rowQuery, 0, 1)).Total;
			counts.Open = await Count(new DepartmentTaskRowQuery { States = OpenWork, Audiences = scope });
			counts.Overdue = await Count(new DepartmentTaskRowQuery { States = OpenWork, Audiences = scope, DueBefore = now });
			counts.Blocked = await Count(new DepartmentTaskRowQuery { States = new[] { (int)DepartmentTaskStates.Blocked }, Audiences = scope });
			// Needs an owner: open work whose owner (claimer or Person audience) is no longer an active member, counted per owner (the list
			// behind the tile is ListAsync with OwnerInactiveOnly, the same owners).
			var active = await ActiveMembersAsync(ctx.DepartmentId);
			counts.NeedsOwner = ((await _rows.TaskOwnerCountsAsync(ctx.DepartmentId, new DepartmentTaskRowQuery { States = OpenWork, Audiences = scope }))
				?? new List<DepartmentTaskOwnerCount>()).Where(o => !string.IsNullOrWhiteSpace(o.OwnerUserId) && !active.Contains(o.OwnerUserId)).Sum(o => o.Count);
			// Awaiting verification: the list a "state=Done, awaiting verification" board shows (ListAsync with AwaitingVerificationOnly).
			counts.AwaitingVerification = await Count(new DepartmentTaskRowQuery { States = new[] { (int)DepartmentTaskStates.Done }, Audiences = scope, DoneAwaitingVerificationOnly = true });
			return counts;
		}

		public async Task<List<DepartmentTaskSummary>> GetMyOpenTasksAsync(DepartmentTaskActor actor, int take = 10)
		{
			var ctx = await ReadGateAsync(actor);
			take = Math.Clamp(take, 1, MaxTake);
			var rows = new Dictionary<string, DepartmentTask>(StringComparer.Ordinal);
			foreach (var task in (await _rows.QueryTasksAsync(ctx.DepartmentId, OpenWork, new[] { ((int)DepartmentTaskAudienceKinds.Person, ctx.UserId) }, null, null, false, null, null, 0, take)).Items)
				rows[task.Id] = task;
			foreach (var task in (await _rows.QueryTasksAsync(ctx.DepartmentId, OpenWork, null, ctx.UserId, null, false, null, null, 0, take)).Items)
				rows[task.Id] = task;
			if (ctx.SharedAudiences.Count > 0)
				foreach (var task in (await _rows.QueryTasksAsync(ctx.DepartmentId, OpenWork, ctx.SharedAudiences, null, null, true, null, null, 0, take)).Items)
					rows[task.Id] = task;
			var merged = rows.Values.ToList();
			merged.Sort(CompareListOrder);
			merged = merged.Take(take).ToList();
			var labels = await LabelsAsync(ctx.DepartmentId, merged);
			return merged.Select(t => Summary(t, labels)).ToList();
		}

		/// <summary>D36: the member's open record work assignments, read-only (the Records queue re-checks record visibility). Empty on any error.</summary>
		public async Task<List<DepartmentTaskRecordWorkItem>> GetRecordWorkAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			try
			{
				var queue = await _recordWork.Value.GetQueueAsync(ctx.DepartmentId, ctx.UserId, new FieldRecordContext(), 0) ?? new List<RmsRecordWorkAssignment>();
				return queue.Where(a => a != null && a.DepartmentId == ctx.DepartmentId && !a.DeletedOn.HasValue
						&& (a.State == (int)RmsWorkAssignmentState.Open || a.State == (int)RmsWorkAssignmentState.Acknowledged))
					.OrderBy(a => a.DueOn ?? DateTime.MaxValue).ThenBy(a => a.CreatedOn)
					.Select(a => new DepartmentTaskRecordWorkItem
					{
						AssignmentId = a.RmsRecordWorkAssignmentId, RecordId = a.RecordId,
						Purpose = RmsWorkAssignmentPurposes.IsKnown(a.Purpose) ? a.Purpose.Trim().ToLowerInvariant() : null,
						State = a.State, DueOn = a.DueOn, Label = null
					}).ToList();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return new List<DepartmentTaskRecordWorkItem>();
			}
		}

		// ---------------------------------------------------------------- detail

		public async Task<DepartmentTaskDetail> GetAsync(DepartmentTaskActor actor, string taskId)
		{
			var ctx = await ReadGateAsync(actor);
			var task = await TaskRowAsync(ctx, taskId);
			var category = await CategoryAsync(ctx.DepartmentId, task.CategoryId);
			// The newest entries in timeline order (one more is read to tell the page that earlier ones exist).
			var events = await _rows.EventsForTaskAsync(ctx.DepartmentId, task.Id, MaxTimeline + 1) ?? new List<DepartmentTaskEvent>();
			var timelineTruncated = events.Count > MaxTimeline;
			if (timelineTruncated) events = events.Skip(events.Count - MaxTimeline).ToList();
			var labels = await LabelsAsync(ctx.DepartmentId, new[] { task });
			var detail = new DepartmentTaskDetail
			{
				Task = Summary(task, labels), RequiresVerification = category?.RequiresVerification == true, CompletionNoteRequired = category?.CompletionNoteRequired == true,
				CompletedByUserId = task.CompletedByUserId, CompletedOn = task.CompletedOn, VerifiedByUserId = task.VerifiedByUserId, VerifiedOn = task.VerifiedOn,
				CancelKind = task.CancelKind, PromotedWorkOrderId = task.PromotedWorkOrderId, CallId = task.CallId,
				SourceRef = task.SourceKind == (int)DepartmentTaskSourceKinds.Manual ? null : task.SourceRef, CompletionPhotoRequired = category?.CompletionPhotoRequired == true,
				CompletionSignatureLevel = category?.CompletionSignatureLevel, CompletionSignatureId = task.CompletionSignatureId, RecurrenceId = task.RecurrenceId,
				OccurrenceKey = task.OccurrenceKey, TimelineTruncated = timelineTruncated
			};

			// SM10b: the files (names revealed for display), the promoted work order's live status, and an occurrence's recurrence description.
			detail.Files = await FileViewsAsync(ctx.Actor, task);
			detail.WorkOrder = await WorkOrderLinkAsync(ctx, task.PromotedWorkOrderId);
			if (!string.IsNullOrWhiteSpace(task.RecurrenceId))
			{
				var recurrence = await _rows.GetAsync<DepartmentTaskRecurrence>(ctx.DepartmentId, task.RecurrenceId);
				if (recurrence != null)
				{
					detail.RecurrenceTitle = recurrence.Title;
					if (!string.IsNullOrEmpty(recurrence.Content))
					{
						var hidden = await RevealForDisplayAsync(ctx.Actor, new[] { recurrence });
						if (hidden.Contains(recurrence)) { detail.RecurrenceDescription = ProtectedDataEnvelope.RedactionValue; detail.PrivateRedacted = true; }
						else detail.RecurrenceDescription = Decode<DepartmentTaskRecurrenceContent>(recurrence.Content)?.Description;
					}
				}
			}

			// Display reveal: the grant opens the private text; without one (or when the broker cannot answer) the detail still renders with
			// the redaction placeholder instead of failing. Lists never touch Content.
			if (!string.IsNullOrEmpty(task.Content))
			{
				if (await RevealForDisplayAsync(ctx.Actor, new[] { task }) is { Count: > 0 } redacted && redacted.Contains(task))
				{
					detail.PrivateRedacted = true;
					detail.Description = ProtectedDataEnvelope.RedactionValue;
					detail.CompletionNote = task.CompletedOn.HasValue ? ProtectedDataEnvelope.RedactionValue : null;
					detail.BlockReason = task.State == (int)DepartmentTaskStates.Blocked ? ProtectedDataEnvelope.RedactionValue : null;
					detail.CancelNote = task.CancelledOn.HasValue ? ProtectedDataEnvelope.RedactionValue : null;
				}
				else
				{
					var content = Decode<DepartmentTaskContent>(task.Content) ?? new DepartmentTaskContent();
					detail.Description = content.Description; detail.CompletionNote = content.CompletionNote; detail.BlockReason = content.BlockReason; detail.CancelNote = content.CancelNote;
				}
			}

			var withNotes = events.Where(e => !string.IsNullOrEmpty(e.Content)).ToList();
			var redactedEvents = withNotes.Count == 0 ? new HashSet<DepartmentTaskEvent>() : await RevealForDisplayAsync(ctx.Actor, withNotes);
			if (redactedEvents.Count > 0) detail.PrivateRedacted = true;
			var actors = await NamesAsync(ctx.DepartmentId, events.Select(e => e.CreatedBy));
			foreach (var row in events)
			{
				var entry = new DepartmentTaskTimelineEntry
				{
					Id = row.Id, Kind = row.Kind, Step = row.Step, FromState = row.FromState, ToState = row.ToState, ActorUserId = row.CreatedBy,
					ActorName = row.CreatedBy != null && actors.TryGetValue(row.CreatedBy, out var name) ? name : null, SubjectUserId = row.SubjectUserId, On = row.CreatedOn
				};
				if (!string.IsNullOrEmpty(row.Content))
				{
					if (redactedEvents.Contains(row)) { entry.Note = ProtectedDataEnvelope.RedactionValue; entry.NoteRedacted = true; }
					else entry.Note = Decode<DepartmentTaskEventContent>(row.Content)?.Note;
				}
				detail.Timeline.Add(entry);
			}

			detail.Can = await RightsAsync(ctx, task, category);
			return detail;
		}

		/// <summary>Resolves a batch for display; returns the rows that stay redacted (no grant, a broker failure, or protected text stored
		/// outside an envelope, which only the reveal path may show).</summary>
		private async Task<HashSet<T>> RevealForDisplayAsync<T>(DepartmentTaskActor actor, IReadOnlyList<T> rows) where T : WorkforceRow
		{
			var fields = WorkforceTables.Fields<T>();
			var redacted = new HashSet<T>();
			if (rows.Count == 0 || fields.Count == 0) return redacted;
			var unsealed = rows.Where(r => fields.Values.Any(f => !string.IsNullOrEmpty(f.Get(r)) && !ProtectedDataEnvelope.HasEnvelopePrefix(f.Get(r)))).ToHashSet();
			ProtectedReadResult result = null;
			try { result = await _read.Value.ResolveRecordsEntitiesForReadAsync(actor.DepartmentId, rows.Select(r => (r, r.Id)).ToList(), fields, actor.GrantToken, actor.UserId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			foreach (var row in rows)
			{
				var values = fields.Values.Select(f => f.Get(row)).Where(v => !string.IsNullOrEmpty(v)).ToList();
				if (result == null || result.IsProtected && unsealed.Contains(row) || values.Any(v => v == ProtectedDataEnvelope.RedactionValue || ProtectedDataEnvelope.HasEnvelopePrefix(v)))
					redacted.Add(row);
			}
			return redacted;
		}

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId, IEnumerable<string> userIds)
		{
			var ids = new HashSet<string>((userIds ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)), StringComparer.OrdinalIgnoreCase);
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (ids.Count == 0) return names;
			var profiles = await _profiles.GetAllProfilesForDepartmentAsync(departmentId) ?? new Dictionary<string, UserProfile>();
			foreach (var id in ids)
				names[id] = profiles.TryGetValue(id, out var profile) && profile != null ? profile.FullName?.AsFirstNameLastName?.Trim() ?? string.Empty : string.Empty;
			return names;
		}

		/// <summary>The per-task action flags (§12.4 rule 7): the same predicates the commands enforce.</summary>
		private async Task<DepartmentTaskPermissions> RightsAsync(Ctx ctx, DepartmentTask task, DepartmentTaskCategory category)
		{
			var can = new DepartmentTaskPermissions();
			if (!ctx.Licensed) return can;
			var state = (DepartmentTaskStates)task.State;
			var manage = await CanManageTaskAsync(ctx, task);
			var worker = IsWorker(ctx, task);
			var verifying = category?.RequiresVerification == true;
			var self = IsSelfTask(task) && Same(task.CreatedBy, ctx.UserId);
			var unclaimedShared = IsShared(task) && string.IsNullOrWhiteSpace(task.ClaimedByUserId);
			can.CanClaim = unclaimedShared && state == DepartmentTaskStates.Open && ctx.InAudience(task.AudienceKind, task.AudienceId);
			can.CanRelease = IsShared(task) && !string.IsNullOrWhiteSpace(task.ClaimedByUserId) && state is DepartmentTaskStates.InProgress or DepartmentTaskStates.Blocked
				&& (Same(task.ClaimedByUserId, ctx.UserId) || manage);
			can.CanStart = state == DepartmentTaskStates.Open && worker;
			can.CanBlock = DepartmentTaskRules.CanTransition(state, DepartmentTaskStates.Blocked, verifying) && (worker || manage);
			can.CanUnblock = state == DepartmentTaskStates.Blocked && (worker || manage);
			can.CanComplete = DepartmentTaskRules.CanTransition(state, DepartmentTaskStates.Done, verifying) && (worker || manage);
			can.CanVerify = verifying && state == DepartmentTaskStates.Done && manage && !(category.VerifierMustDiffer && Same(task.CompletedByUserId, ctx.UserId));
			can.CanReturn = verifying && state == DepartmentTaskStates.Done && manage;
			can.CanCancel = DepartmentTaskRules.CanTransition(state, DepartmentTaskStates.Cancelled, verifying) && (manage || self);
			can.CanReopen = DepartmentTaskRules.CanTransition(state, DepartmentTaskStates.Open, verifying) && manage;
			can.CanReassign = DepartmentTaskRules.IsOpenWork(state) && manage;
			can.CanEdit = DepartmentTaskRules.IsOpenWork(state) && (manage || self);
			can.CanComment = true; // the member sees the task (TaskRowAsync) and the add-on is licensed
			can.CanAttach = true;
			can.CanSkip = DepartmentTaskRules.IsOpenWork(state) && manage && !string.IsNullOrWhiteSpace(task.RecurrenceId);
			// A promotion reserved by an attempt that did not finish is resumed the same way (PromoteAsync links the order its request id made).
			can.CanPromote = (DepartmentTaskRules.IsOpenWork(state) || PromotionReserved(task)) && manage && await MaintenanceUsableAsync(ctx.DepartmentId);
			return can;
		}
	}
}
