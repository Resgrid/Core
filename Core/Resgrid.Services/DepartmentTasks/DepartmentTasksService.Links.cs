using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// SM10b part 2 (§11.4 "Sources", "Surfaces"): tasks opened by failed checklist items (a system write after the run's commit), the Records row
	/// source and the RmsFieldType.TaskReference seam, the links a source page lists (several references at once), live task references, and the
	/// member's calendar layer.
	/// </summary>
	public sealed partial class DepartmentTasksService : IRecordTaskReferenceSource
	{
		public const string FailedItemTitleKey = "ChecklistFailureTaskTitle";
		public const string DefaultFailedItemTitle = "{0}: failed check";
		public const string RecordRowTitleKey = "RecordRowTaskTitle";
		public const string DefaultRecordRowTitle = "Corrective action from {0}";
		/// <summary>The scalar section's row key in a Records row reference (a non-repeating section is one row).</summary>
		public const string ScalarRowKey = "0";
		public const int MaxCalendarDays = 93;
		private const int MaxLinkedRefs = 500;

		// ---------------------------------------------------------------- failed checklist items

		/// <summary>
		/// One task per failed item with CreateTaskOnFail, after the run's submission committed (the Checklists service's hook; the submission stands
		/// whatever happens here). Licensed and Workforce.Tasks on, or nothing at all (no intent is stored, nothing is backfilled). Idempotent per
		/// (completion, item) through the source index under the department lock, so a replayed submit or a retried hook creates nothing twice. The
		/// failed answer's note goes into the private description (sealed like any task text); the title and source label carry the definition's
		/// operational names only. Due by the category's default: categories carry none today, so no due date.
		/// </summary>
		public async Task<int> CreateFromChecklistFailureAsync(DepartmentTaskChecklistFailure failure, CancellationToken cancellationToken = default)
		{
			try
			{
				if (failure?.Items == null || failure.Items.Count == 0 || failure.DepartmentId <= 0 || !Guid.TryParse(failure.CompletionId, out _)) return 0;
				var departmentId = failure.DepartmentId;
				var access = await WorkforceProAsync(departmentId);
				if (!access.Licensed || !await TasksFlagAsync(departmentId)) return 0;
				cancellationToken.ThrowIfCancellationRequested();

				var active = await ActiveMembersAsync(departmentId);
				var plans = new List<(DepartmentTaskChecklistFailedItem Item, string SourceRef, (int Kind, string Id) Audience, DepartmentTaskCategory Category, HashSet<string> Recipients)>();
				foreach (var item in failure.Items.Where(i => i != null).GroupBy(i => DepartmentTaskRules.ChecklistItemSourceRef(failure.CompletionId, i.ItemId)).Where(g => g.Key != null).Select(g => g.First()))
				{
					var audience = await FailureAudienceAsync(departmentId, failure, item, active);
					if (audience == null) continue; // nobody active to give it to (the inactive-member policy)
					var category = await CategoryAsync(departmentId, string.IsNullOrWhiteSpace(item.CategoryId) ? null : item.CategoryId.Trim());
					if (category?.IsArchived == true) category = null;
					var recipients = await AudienceMembersAsync(departmentId, audience.Value.Kind, audience.Value.Id, active);
					recipients.RemoveWhere(u => Same(u, failure.SubmitterUserId)); // the submitter sees the task on the page they just submitted
					plans.Add((item, DepartmentTaskRules.ChecklistItemSourceRef(failure.CompletionId, item.ItemId), audience.Value, category, recipients));
				}
				if (plans.Count == 0) return 0;

				var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
				var culture = CultureInfo.CurrentUICulture;
				// The seal runs as the submitter (their grant, as their own writes pass it); the rows and events are system writes.
				var sealer = new DepartmentTaskActor { DepartmentId = departmentId, UserId = failure.SubmitterUserId, GrantToken = failure.GrantToken };
				return await WriteAsync(departmentId, async after =>
				{
					var created = 0;
					foreach (var plan in plans)
					{
						if (await _rows.CountAsync<DepartmentTask>(departmentId, new { SourceKind = (int)DepartmentTaskSourceKinds.ChecklistItem, SourceRef = plan.SourceRef }) > 0) continue;
						var now = Now;
						var itemName = Bounded(plan.Item.ItemName, DepartmentTaskRules.TitleMaxLength) ?? Bounded(failure.ChecklistName, DepartmentTaskRules.TitleMaxLength) ?? "Checklist";
						var task = new DepartmentTask
						{
							Id = Guid.NewGuid().ToString("D"), DepartmentId = departmentId, CreatedOn = now, CreatedBy = SystemUserId,
							Title = Bounded(string.Format(culture, Localized(FailedItemTitleKey, DefaultFailedItemTitle, culture), itemName), DepartmentTaskRules.TitleMaxLength),
							CategoryId = plan.Category?.Id, Priority = plan.Category?.DefaultPriority ?? (int)DepartmentTaskPriorities.Normal, State = (int)DepartmentTaskStates.Open,
							AudienceKind = plan.Audience.Kind, AudienceId = plan.Audience.Id, SourceKind = (int)DepartmentTaskSourceKinds.ChecklistItem, SourceRef = plan.SourceRef,
							SourceLabel = Bounded(string.Join(" — ", new[] { failure.ChecklistName, plan.Item.ItemName }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())), 500),
							Content = Encode(new DepartmentTaskContent { Description = Bounded(plan.Item.Note, DepartmentTaskRules.TextMaxLength) }), UpdatedOn = now, Revision = 1
						};
						if (!Enum.IsDefined(typeof(DepartmentTaskPriorities), task.Priority)) task.Priority = (int)DepartmentTaskPriorities.Normal;
						await NumberAsync(task, department);
						await SealAsync(sealer, task);
						await _rows.InsertAsync(task);
						var person = task.AudienceKind == (int)DepartmentTaskAudienceKinds.Person ? task.AudienceId : null;
						await AppendEventAsync(null, task, DepartmentTaskEventKinds.Created, null, task.State, subjectUserId: person);
						await AppendEventAsync(null, task, DepartmentTaskEventKinds.Assigned, null, task.State, subjectUserId: person, recipients: plan.Recipients.Count);
						var snapshot = Copy(task);
						var category = plan.Category;
						var recipients = plan.Recipients;
						after.Add(() => { Publish(access, Workflow(snapshot, category, DepartmentTaskWorkflowChanges.Assigned, null)); return Task.CompletedTask; });
						if (recipients.Count > 0) after.Add(() => NotifyAsync(departmentId, recipients, NotifyAssignedKey, snapshot, MembersNow(departmentId, snapshot.AudienceKind, snapshot.AudienceId)));
						created++;
					}
					return created;
				});
			}
			catch (Exception ex)
			{
				// The submission stands: a task that could not be opened is logged, never surfaced to the submitter.
				Framework.Logging.LogException(ex, $"Tasks for failed checklist items could not be created for department {failure?.DepartmentId}.");
				return 0;
			}
		}

		/// <summary>The item's audience: the submitter, the checklist's assignee (the schedule's assignment), or a role; anything that no longer
		/// resolves (a deleted role, an inactive member) falls back to the submitter, and to nobody when the submitter is inactive too.</summary>
		private async Task<(int Kind, string Id)?> FailureAudienceAsync(int departmentId, DepartmentTaskChecklistFailure failure, DepartmentTaskChecklistFailedItem item, HashSet<string> active)
		{
			(int Kind, string Id)? submitter = !string.IsNullOrWhiteSpace(failure.SubmitterUserId) && active.Contains(failure.SubmitterUserId)
				? ((int)DepartmentTaskAudienceKinds.Person, failure.SubmitterUserId) : null;
			async Task<(int Kind, string Id)?> Resolve(int kind, string id)
			{
				try { return await AudienceAsync(departmentId, kind, id); }
				catch (DepartmentTaskException) { return null; }
			}
			switch ((ChecklistTaskAudience)item.Audience)
			{
				case ChecklistTaskAudience.Role:
					return await Resolve((int)DepartmentTaskAudienceKinds.Role, item.RoleId) ?? submitter;
				case ChecklistTaskAudience.ChecklistAssignee:
					var kind = (ChecklistAssignmentType?)failure.AssigneeType switch
					{
						ChecklistAssignmentType.User => (int)DepartmentTaskAudienceKinds.Person,
						ChecklistAssignmentType.Role => (int)DepartmentTaskAudienceKinds.Role,
						ChecklistAssignmentType.Group => (int)DepartmentTaskAudienceKinds.Group,
						ChecklistAssignmentType.Unit => (int)DepartmentTaskAudienceKinds.Unit,
						_ => 0
					};
					return (kind == 0 ? null : await Resolve(kind, failure.AssigneeId)) ?? submitter;
				default:
					return submitter;
			}
		}

		// ---------------------------------------------------------------- Records rows

		/// <summary>The task number for a TaskReference cell: the id must be a task of the department (any state, no add-on gate).</summary>
		public async Task<string> TaskNumberAsync(int departmentId, string taskId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(taskId) || taskId.Trim().Length > 64) return null;
			var task = await _rows.GetAsync<DepartmentTask>(departmentId, taskId.Trim());
			if (task == null || task.DepartmentId != departmentId) return null;
			return string.IsNullOrWhiteSpace(task.DisplayNumber) ? task.Id : task.DisplayNumber;
		}

		/// <summary>A Records row the member can read: "{recordId}:{sectionKey}:{rowKey}" names a section with a TaskReference field and a stored row
		/// (a scalar section's row key is <see cref="ScalarRowKey"/>). 404 SourceNotFound otherwise.</summary>
		private async Task<(RecordAggregate Record, RecordSectionSchema Section, RecordValueRow Row)> VisibleRecordRowAsync(Ctx ctx, string sourceRef)
		{
			if (_records == null || _recordsAuthorization == null || !DepartmentTaskRules.TryParseRecordRowSourceRef(sourceRef, out var recordId, out var sectionKey, out var rowKey))
				throw Fail(404, "SourceNotFound");
			RecordAggregate aggregate;
			try
			{
				if (!await _recordsAuthorization.Value.CanUserViewRecordAsync(ctx.UserId, recordId, ctx.DepartmentId)) throw Fail(404, "SourceNotFound");
				aggregate = await _records.Value.GetAsync(ctx.DepartmentId, recordId);
			}
			catch (DepartmentTaskException) { throw; }
			catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or InvalidOperationException) { throw Fail(404, "SourceNotFound"); }
			if (aggregate?.Record == null || aggregate.Record.DepartmentId != ctx.DepartmentId) throw Fail(404, "SourceNotFound");
			var section = aggregate.DefinitionVersionRow?.Schema?.FindSection(sectionKey);
			if (section == null || section.Fields.All(f => f.Type != RmsFieldType.TaskReference)) throw Fail(404, "SourceNotFound");
			var rows = aggregate.Values?.Section(section.Key)?.Rows ?? new List<RecordValueRow>();
			var row = section.Repeating
				? rows.FirstOrDefault(r => string.Equals(r.RowKey, rowKey, StringComparison.Ordinal) || string.Equals(r.GroupId, rowKey, StringComparison.Ordinal))
				: rowKey == ScalarRowKey ? rows.FirstOrDefault() : null;
			if (row == null) throw Fail(404, "SourceNotFound");
			return (aggregate, section, row);
		}

		/// <summary>
		/// The one stored spelling of a Records row reference, whichever form the caller used (a repeating row's RowKey or its GroupId, any id
		/// casing): the record's id, the schema's section key and the row's RowKey (its GroupId when it has none), the form the Records page builds
		/// to look its row's tasks up (RecordTaskReferencesView.RowRef). Every path that stores a RecordRow source uses this.
		/// </summary>
		private static string CanonicalRecordRowRef(RecordAggregate aggregate, RecordSectionSchema section, RecordValueRow row, string sourceRef) =>
			DepartmentTaskRules.RecordRowSourceRef(aggregate.Record.RmsOperationalRecordId, section.Key, section.Repeating ? row.RowKey ?? row.GroupId : ScalarRowKey)
			?? sourceRef?.Trim();

		private static string RecordReference(RecordAggregate aggregate) =>
			!string.IsNullOrWhiteSpace(aggregate.Record.RecordNumber) ? aggregate.Record.RecordNumber.Trim()
			: !string.IsNullOrWhiteSpace(aggregate.Record.DraftReference) ? aggregate.Record.DraftReference.Trim() : aggregate.Record.RmsOperationalRecordId;

		private static string RecordRowLabel(RecordAggregate aggregate, RecordSectionSchema section, RecordValueRow row) =>
			Bounded(RecordReference(aggregate) + " · " + (section.Label ?? section.Key) + (section.Repeating ? " #" + (row.Ordinal + 1).ToString(CultureInfo.InvariantCulture) : string.Empty), 500);

		/// <summary>A cell whose value may be copied into a task: a Standard field the reader sees in plaintext (never Restricted or Protected, never
		/// withheld, never the redaction placeholder or an envelope).</summary>
		private static string OpenCellText(RecordFieldSchema field, RecordValueRow row)
		{
			if (field == null || field.Classification != RmsFieldClassification.Standard) return null;
			var cell = row.Cell(field.Key);
			if (cell == null || cell.Withheld || string.IsNullOrWhiteSpace(cell.Display)) return null;
			var text = cell.Display.Trim();
			return text == ProtectedDataEnvelope.RedactionValue || text == "REDACTED" || ProtectedDataEnvelope.HasEnvelopePrefix(text) ? null : text;
		}

		private static readonly string[] ActionFieldKeys = { "action", "action_required", "corrective_action" };

		/// <summary>A row's draft: the title from its action text when that column is open (otherwise a generic title naming the record), due from its
		/// Date (end of that local day) or DateTime column, the owner from its Person column when that member is active.</summary>
		private async Task<DepartmentTaskSourceDraft> RecordRowDraftAsync(Ctx ctx, string sourceRef, CultureInfo culture)
		{
			var (aggregate, section, row) = await VisibleRecordRowAsync(ctx, sourceRef);
			var actionField = section.Fields.FirstOrDefault(f => ActionFieldKeys.Contains(f.Key, StringComparer.OrdinalIgnoreCase) && f.Type is RmsFieldType.ShortText or RmsFieldType.LongText)
				?? section.Fields.FirstOrDefault(f => f.Type == RmsFieldType.ShortText) ?? section.Fields.FirstOrDefault(f => f.Type == RmsFieldType.LongText);
			var title = Bounded(OpenCellText(actionField, row), DepartmentTaskRules.TitleMaxLength)
				?? Bounded(string.Format(culture, Localized(RecordRowTitleKey, DefaultRecordRowTitle, culture), RecordReference(aggregate)), DepartmentTaskRules.TitleMaxLength);

			DateTime? due = null;
			var dueField = section.Fields.FirstOrDefault(f => f.Type is RmsFieldType.Date or RmsFieldType.DateTime && f.Classification == RmsFieldClassification.Standard);
			var dueCell = dueField == null ? null : row.Cell(dueField.Key);
			if (dueCell != null && !dueCell.Withheld && !string.IsNullOrWhiteSpace(dueCell.Value))
			{
				if (dueField.Type == RmsFieldType.DateTime && DateTime.TryParse(dueCell.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant))
					due = instant.Kind == DateTimeKind.Local ? instant.ToUniversalTime() : DateTime.SpecifyKind(instant, DateTimeKind.Utc);
				else if (dueField.Type == RmsFieldType.Date && DateTime.TryParseExact(dueCell.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
					due = EndOfLocalDay(day, (await _departments.GetDepartmentByIdAsync(ctx.DepartmentId, false))?.TimeZone);
			}

			string owner = null;
			var ownerField = section.Fields.FirstOrDefault(f => f.Type == RmsFieldType.Person && f.Classification == RmsFieldClassification.Standard);
			var ownerCell = ownerField == null ? null : row.Cell(ownerField.Key);
			if (ownerCell != null && !ownerCell.Withheld && !string.IsNullOrWhiteSpace(ownerCell.ReferenceId)
				&& (await ActiveMembersAsync(ctx.DepartmentId)).Contains(ownerCell.ReferenceId)) owner = ownerCell.ReferenceId;

			return new DepartmentTaskSourceDraft
			{
				SourceKind = (int)DepartmentTaskSourceKinds.RecordRow, SourceRef = CanonicalRecordRowRef(aggregate, section, row, sourceRef), SourceLabel = RecordRowLabel(aggregate, section, row), Title = title, DueOn = due,
				OwnerUserId = owner
			};
		}

		private static DateTime EndOfLocalDay(DateTime day, string timeZone)
		{
			var local = day.Date.AddHours(23).AddMinutes(59);
			if (string.IsNullOrWhiteSpace(timeZone)) return DateTime.SpecifyKind(local, DateTimeKind.Utc);
			try { return ChecklistRecurrence.ToUtc(local, ChecklistRecurrence.Zone(timeZone)); }
			catch (ChecklistException) { return DateTime.SpecifyKind(local, DateTimeKind.Utc); }
		}

		// ---------------------------------------------------------------- links and references

		public async Task<DepartmentTaskLinkedTasks> GetLinkedTasksAsync(DepartmentTaskActor actor, int sourceKind, IReadOnlyCollection<string> sourceRefs)
		{
			var refs = (sourceRefs ?? Array.Empty<string>()).Where(r => !string.IsNullOrWhiteSpace(r) && r.Trim().Length <= 200).Select(r => r.Trim())
				.Distinct(StringComparer.Ordinal).Take(MaxLinkedRefs).ToArray();
			if (refs.Length == 0 || sourceKind == (int)DepartmentTaskSourceKinds.Manual || !Enum.IsDefined(typeof(DepartmentTaskSourceKinds), sourceKind)) return new DepartmentTaskLinkedTasks();
			Ctx ctx;
			try { ctx = await ReadGateAsync(actor); }
			catch (DepartmentTaskException) { return new DepartmentTaskLinkedTasks(); }
			var rows = (await _rows.ListAsync<DepartmentTask>(ctx.DepartmentId, new { SourceKind = sourceKind, SourceRef = refs }, 0, MaxLinkedRefs, newestFirst: true)) ?? new List<DepartmentTask>();
			var visible = new List<DepartmentTask>();
			foreach (var row in rows.Where(r => r != null && r.DepartmentId == ctx.DepartmentId))
				if (await CanSeeAsync(ctx, row)) visible.Add(row);
			var labels = await LabelsAsync(ctx.DepartmentId, visible);
			return new DepartmentTaskLinkedTasks { Offered = true, CanCreate = ctx.Licensed && IsLinkableSource(sourceKind), Items = visible.Select(t => Summary(t, labels)).ToList() };
		}

		public async Task<DepartmentTaskLinkedTasks> GetTasksByIdAsync(DepartmentTaskActor actor, IReadOnlyCollection<string> taskIds)
		{
			var ids = (taskIds ?? Array.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i) && i.Trim().Length <= 64).Select(i => i.Trim())
				.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTake).ToList();
			Ctx ctx;
			try { ctx = await ReadGateAsync(actor); }
			catch (DepartmentTaskException) { return new DepartmentTaskLinkedTasks(); }
			var result = new DepartmentTaskLinkedTasks { Offered = true, CanCreate = ctx.Licensed };
			if (ids.Count == 0) return result;
			var visible = new List<DepartmentTask>();
			foreach (var row in (await _rows.GetManyAsync<DepartmentTask>(ctx.DepartmentId, ids)) ?? new List<DepartmentTask>())
				if (row != null && row.DepartmentId == ctx.DepartmentId && await CanSeeAsync(ctx, row)) visible.Add(row);
			var labels = await LabelsAsync(ctx.DepartmentId, visible);
			result.Items = visible.Select(t => Summary(t, labels)).ToList();
			return result;
		}

		// ---------------------------------------------------------------- calendar

		/// <summary>The most tasks one of the calendar's three reads takes (pages of <see cref="MemoryCap"/>, soonest due first).</summary>
		public const int CalendarReadCap = 10 * MemoryCap;

		/// <summary>The member's calendar layer: open work with a due date in [from, until) that is theirs (the Person audience, claimed by them, or
		/// unclaimed in one of their shared audiences). Each read pages to its end; a read that reaches <see cref="CalendarReadCap"/> stops, and the
		/// layer then ends before the due time it stopped at (logged), so what it shows is every such task up to that time, never a gap. Empty while
		/// Workforce Pro or Workforce.Tasks is off; read-only after a lapse like every read.</summary>
		public async Task<List<DepartmentTaskCalendarEntry>> GetCalendarAsync(DepartmentTaskActor actor, DateTime fromUtc, DateTime untilUtc)
		{
			var from = fromUtc.Kind == DateTimeKind.Local ? fromUtc.ToUniversalTime() : DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
			var until = untilUtc.Kind == DateTimeKind.Local ? untilUtc.ToUniversalTime() : DateTime.SpecifyKind(untilUtc, DateTimeKind.Utc);
			if (until <= from || (until - from).TotalDays > MaxCalendarDays) throw Fail(400, "CalendarRange");
			Ctx ctx;
			try { ctx = await ReadGateAsync(actor); }
			catch (DepartmentTaskException) { return new List<DepartmentTaskCalendarEntry>(); }
			var rows = new Dictionary<string, DepartmentTask>(StringComparer.Ordinal);
			DateTime? cutoff = null;
			// Both bounds go to the repository, so open tasks due before the range never fill a read ahead of the range's own tasks. Pages follow the
			// repository's order (soonest due first, then newest created, then id).
			async Task Add(DepartmentTaskRowQuery query)
			{
				query.States = OpenWork; query.DueFrom = from; query.DueBefore = until;
				for (var skip = 0; ; skip += MemoryCap)
				{
					var (items, total) = await _rows.QueryTasksAsync(ctx.DepartmentId, query, skip, MemoryCap);
					items ??= new List<DepartmentTask>();
					foreach (var task in items) rows[task.Id] = task;
					if (items.Count < MemoryCap || skip + items.Count >= total) return;
					if (skip + items.Count >= CalendarReadCap)
					{
						// Complete only before the last due time read (more tasks may share it).
						var last = items[items.Count - 1].DueOn ?? until;
						cutoff = cutoff.HasValue && cutoff.Value < last ? cutoff : last;
						return;
					}
				}
			}
			await Add(new DepartmentTaskRowQuery { Audiences = new[] { ((int)DepartmentTaskAudienceKinds.Person, ctx.UserId) } });
			await Add(new DepartmentTaskRowQuery { ClaimedBy = ctx.UserId });
			if (ctx.SharedAudiences.Count > 0)
				await Add(new DepartmentTaskRowQuery { Audiences = ctx.SharedAudiences, UnclaimedOnly = true });
			if (cutoff.HasValue)
			{
				Framework.Logging.LogInfo($"Task calendar for department {ctx.DepartmentId} reached its read cap of {CalendarReadCap}; it ends at {cutoff.Value:O}.");
				until = cutoff.Value;
			}
			var now = Now;
			return rows.Values.Where(t => t.DepartmentId == ctx.DepartmentId && t.DueOn.HasValue && t.DueOn.Value >= from && t.DueOn.Value < until)
				.OrderBy(t => t.DueOn).ThenBy(t => t.DisplayNumber, StringComparer.Ordinal)
				.Select(t => new DepartmentTaskCalendarEntry
				{
					Id = "task:" + t.Id, TaskId = t.Id, DisplayNumber = t.DisplayNumber, Title = t.Title, DueUtc = DateTime.SpecifyKind(t.DueOn.Value, DateTimeKind.Utc), State = t.State,
					Priority = t.Priority, Overdue = DepartmentTaskRules.IsOverdue(t, now)
				}).ToList();
		}
	}
}
