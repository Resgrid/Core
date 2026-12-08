using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Services
{
	/// <summary>
	/// SM10 tasks in a member's GDPR export (§12.6; gap closed 2026-12-07). Every stored task the member is on, in every state and whether or
	/// not Workforce Pro is still licensed: the tasks they created, the tasks that were theirs (a Person audience naming them, or a claim), the
	/// tasks they completed, verified or cancelled, and the tasks whose timeline names them. Titles, numbers, states, audiences and dates are
	/// operational columns and come out as stored. The description and notes are Advanced Data Protection private text: they come out through
	/// the display path with no grant, so a protected department's text stays as the redaction placeholder (the export never shows more than
	/// the member could see without a grant). Timeline rows are the ones the member wrote or that name them; the note only on rows they wrote.
	/// </summary>
	public sealed partial class DepartmentTasksService
	{
		private const int ExportPage = 500;
		private const int ExportCap = 5000;

		public async Task<List<DepartmentTaskExportRow>> GetMemberExportAsync(int departmentId, string userId)
		{
			var export = new List<DepartmentTaskExportRow>();
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return export;
			var member = userId.Trim();

			var relations = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
			var tasks = new Dictionary<string, DepartmentTask>(StringComparer.OrdinalIgnoreCase);
			void Relate(DepartmentTask task, string relation)
			{
				if (task == null || task.DepartmentId != departmentId || string.IsNullOrWhiteSpace(task.Id)) return;
				tasks[task.Id] = task;
				if (!relations.TryGetValue(task.Id, out var set)) relations[task.Id] = set = new HashSet<string>(StringComparer.Ordinal);
				if (relation != null) set.Add(relation);
			}

			foreach (var task in await ExportListAsync<DepartmentTask>(departmentId, new { CreatedBy = member })) Relate(task, "Creator");
			foreach (var task in await ExportListAsync<DepartmentTask>(departmentId, new { AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = member })) Relate(task, "Owner");
			foreach (var task in await ExportListAsync<DepartmentTask>(departmentId, new { ClaimedByUserId = member })) Relate(task, "Owner");
			foreach (var task in await ExportListAsync<DepartmentTask>(departmentId, new { CompletedByUserId = member })) Relate(task, "Completer");
			foreach (var task in await ExportListAsync<DepartmentTask>(departmentId, new { VerifiedByUserId = member })) Relate(task, "Verifier");
			foreach (var task in await ExportListAsync<DepartmentTask>(departmentId, new { CancelledByUserId = member })) Relate(task, "Canceller");

			// The member's own timeline rows (as actor or subject), grouped by task; a task reached only this way is a Participant.
			var events = new Dictionary<string, DepartmentTaskEvent>(StringComparer.OrdinalIgnoreCase);
			foreach (var row in await ExportListAsync<DepartmentTaskEvent>(departmentId, new { CreatedBy = member })) events[row.Id] = row;
			foreach (var row in await ExportListAsync<DepartmentTaskEvent>(departmentId, new { SubjectUserId = member })) events[row.Id] = row;
			var missing = events.Values.Select(e => e.TaskId).Where(id => !string.IsNullOrWhiteSpace(id) && !tasks.ContainsKey(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			for (var i = 0; i < missing.Count; i += ExportPage)
				foreach (var task in (await _rows.GetManyAsync<DepartmentTask>(departmentId, missing.Skip(i).Take(ExportPage).ToList())) ?? new List<DepartmentTask>())
					Relate(task, "Participant");
			if (tasks.Count == 0) return export;

			var categories = ((await _rows.ListAsync<DepartmentTaskCategory>(departmentId, null, 0, 500)) ?? new List<DepartmentTaskCategory>())
				.Where(c => c != null && !string.IsNullOrWhiteSpace(c.Id)).GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);

			// Display reveal without a grant: protected text stays redacted; a department without ADP reads as stored.
			var actor = new DepartmentTaskActor { DepartmentId = departmentId, UserId = member };
			var withContent = tasks.Values.Where(t => !string.IsNullOrEmpty(t.Content)).ToList();
			var redactedTasks = withContent.Count == 0 ? new HashSet<DepartmentTask>() : await RevealForDisplayAsync(actor, withContent);
			var ownNotes = events.Values.Where(e => !string.IsNullOrEmpty(e.Content) && Same(e.CreatedBy, member)).ToList();
			var redactedNotes = ownNotes.Count == 0 ? new HashSet<DepartmentTaskEvent>() : await RevealForDisplayAsync(actor, ownNotes);

			foreach (var task in tasks.Values.OrderBy(t => t.CreatedOn).ThenBy(t => t.Id, StringComparer.Ordinal))
			{
				var row = new DepartmentTaskExportRow
				{
					TaskId = task.Id, DisplayNumber = task.DisplayNumber, Title = task.Title,
					CategoryName = task.CategoryId != null && categories.TryGetValue(task.CategoryId, out var category) ? category : null,
					Priority = EnumName<DepartmentTaskPriorities>(task.Priority), State = EnumName<DepartmentTaskStates>(task.State),
					AudienceKind = EnumName<DepartmentTaskAudienceKinds>(task.AudienceKind), AudienceId = task.AudienceId,
					Relations = relations[task.Id].OrderBy(r => r, StringComparer.Ordinal).ToList(),
					CreatedOn = task.CreatedOn, DueOn = task.DueOn, CompletedOn = task.CompletedOn, VerifiedOn = task.VerifiedOn, CancelledOn = task.CancelledOn,
					SourceKind = EnumName<DepartmentTaskSourceKinds>(task.SourceKind), SourceLabel = task.SourceLabel
				};
				if (!string.IsNullOrEmpty(task.Content))
				{
					if (redactedTasks.Contains(task))
					{
						row.Redacted = true;
						row.Description = ProtectedDataEnvelope.RedactionValue;
						row.CompletionNote = Same(task.CompletedByUserId, member) && task.CompletedOn.HasValue ? ProtectedDataEnvelope.RedactionValue : null;
					}
					else
					{
						var content = Decode<DepartmentTaskContent>(task.Content) ?? new DepartmentTaskContent();
						row.Description = content.Description;
						row.CompletionNote = Same(task.CompletedByUserId, member) ? content.CompletionNote : null;
					}
				}
				foreach (var entry in events.Values.Where(e => string.Equals(e.TaskId, task.Id, StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.CreatedOn).ThenBy(e => e.Id, StringComparer.Ordinal))
				{
					var line = new DepartmentTaskExportEvent
					{
						Kind = EnumName<DepartmentTaskEventKinds>(entry.Kind), OccurredOn = entry.CreatedOn, ActorUserId = entry.CreatedBy, SubjectUserId = entry.SubjectUserId
					};
					if (!string.IsNullOrEmpty(entry.Content) && Same(entry.CreatedBy, member))
					{
						if (redactedNotes.Contains(entry)) { line.Note = ProtectedDataEnvelope.RedactionValue; line.NoteRedacted = true; row.Redacted = true; }
						else line.Note = Decode<DepartmentTaskEventContent>(entry.Content)?.Note;
					}
					row.Timeline.Add(line);
				}
				export.Add(row);
			}
			return export;
		}

		/// <summary>Every row matching <paramref name="filter"/>, paged, up to <see cref="ExportCap"/> (a member with more is an outlier; the
		/// export stays bounded rather than failing).</summary>
		private async Task<List<T>> ExportListAsync<T>(int departmentId, object filter) where T : WorkforceRow
		{
			var all = new List<T>();
			for (var skip = 0; skip < ExportCap; skip += ExportPage)
			{
				var page = (await _rows.ListAsync<T>(departmentId, filter, skip, ExportPage)) ?? new List<T>();
				all.AddRange(page.Where(r => r != null && r.DepartmentId == departmentId));
				if (page.Count < ExportPage) break;
			}
			return all;
		}

		private static string EnumName<TEnum>(int value) where TEnum : struct, Enum =>
			Enum.IsDefined(typeof(TEnum), value) ? ((TEnum)(object)value).ToString() : value.ToString(System.Globalization.CultureInfo.InvariantCulture);
	}
}
