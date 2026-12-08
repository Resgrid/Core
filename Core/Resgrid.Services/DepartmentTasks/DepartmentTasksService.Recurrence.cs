using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;

namespace Resgrid.Services
{
	/// <summary>
	/// SM10b recurring tasks (§11.4 "Recurrence"). A recurrence maps onto a <see cref="ChecklistSchedule"/> and expands through
	/// <see cref="ChecklistRecurrence.Expand"/> (the checklist rules: local calendar days, skipped and repeated clock times, PerShift on a static
	/// workshift's day starts, or on a Shift's day starts for D37). Each occurrence is one task keyed by (RecurrenceId, OccurrenceKey = the UTC
	/// start in "O" format), so regeneration is idempotent and a skipped occurrence (Cancelled, CancelKind Skipped) is never regenerated. The
	/// sweep generates up to <see cref="DepartmentTaskRules.RecurrenceHorizonDays"/> ahead while the add-on is licensed, resuming from
	/// max(GeneratedThroughUtc, now): no occurrence before the recurrence was created or switched on, none for the time the department was not
	/// licensed (§11.3 no backfill). Managing recurrences needs Manage tasks and a seat; templates are audited.
	/// </summary>
	public sealed partial class DepartmentTasksService
	{
		/// <summary>The "shift:" prefix marks a Shift-day anchor on the mapped schedule, so Expand takes the starts it is given.</summary>
		private const string ShiftAnchorPrefix = "shift:";
		/// <summary>The "crew:" prefix marks an SM3 crew anchor the same way (the starts are the crew's bound shifts' days).</summary>
		private const string CrewAnchorPrefix = "crew:";
		private const string RecurrenceChangedAudit = "DepartmentTaskRecurrenceChanged";

		private static readonly HashSet<int> RecurrenceFrequencies = new HashSet<int>
		{
			(int)ChecklistScheduleFrequency.PerShift, (int)ChecklistScheduleFrequency.Daily, (int)ChecklistScheduleFrequency.Weekly,
			(int)ChecklistScheduleFrequency.Monthly, (int)ChecklistScheduleFrequency.Quarterly, (int)ChecklistScheduleFrequency.SemiAnnual,
			(int)ChecklistScheduleFrequency.Annual
		};

		/// <summary>The recurrence as the checklist schedule shape (pure; no I/O).</summary>
		public static ChecklistSchedule ToSchedule(DepartmentTaskRecurrence recurrence) => new ChecklistSchedule
		{
			DepartmentId = recurrence.DepartmentId, Frequency = recurrence.Frequency, TimeZoneId = recurrence.TimeZoneId, StartDate = recurrence.StartDate.Date,
			EndDate = recurrence.EndDate?.Date, ClockMinutes = string.IsNullOrWhiteSpace(recurrence.ClockMinutes) ? "0" : recurrence.ClockMinutes, Weekdays = recurrence.Weekdays,
			DayOfMonth = recurrence.DayOfMonth, MonthOfYear = recurrence.MonthOfYear,
			WorkshiftId = !string.IsNullOrWhiteSpace(recurrence.WorkshiftId) ? recurrence.WorkshiftId
				: recurrence.ShiftId.HasValue ? ShiftAnchorPrefix + recurrence.ShiftId.Value.ToString(CultureInfo.InvariantCulture)
				: !string.IsNullOrWhiteSpace(recurrence.Crew) ? CrewAnchorPrefix + recurrence.Crew.Trim() : null,
			IsActive = recurrence.IsActive
		};

		/// <summary>The occurrence starts in [from, until) for a recurrence, given the anchor's starts (null for clock-based schedules).</summary>
		public static IReadOnlyList<DateTime> ExpandRecurrence(DepartmentTaskRecurrence recurrence, DateTime fromUtc, DateTime untilUtc, IEnumerable<DateTime> anchorStarts = null) =>
			ChecklistRecurrence.Expand(ToSchedule(recurrence), fromUtc, untilUtc, anchorStarts);

		private static string TimesOfDay(string clockMinutes)
		{
			if (string.IsNullOrWhiteSpace(clockMinutes)) return null;
			return string.Join(",", clockMinutes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? new TimeSpan(0, m, 0).ToString(@"hh\:mm", CultureInfo.InvariantCulture) : null)
				.Where(v => v != null));
		}

		/// <summary>The anchor's starts for the window: a static workshift's days (UTC, as checklists read them), a Shift's days at the shift's
		/// local start converted with the recurrence's zone, or an SM3 crew's tours: the Shift-day starts of every shift the crew label is bound to
		/// now (each read through the Shift branch below, so the crew follows a rebinding and whatever time model that branch uses).</summary>
		private async Task<IReadOnlyList<DateTime>> AnchorStartsAsync(DepartmentTaskRecurrence recurrence, DateTime fromUtc, DateTime untilUtc)
		{
			if (string.IsNullOrWhiteSpace(recurrence.WorkshiftId) && !recurrence.ShiftId.HasValue && !string.IsNullOrWhiteSpace(recurrence.Crew))
			{
				var crewStarts = new List<DateTime>();
				foreach (var shiftId in await CrewShiftIdsAsync(recurrence.DepartmentId, recurrence.Crew))
				{
					var probe = new DepartmentTaskRecurrence { DepartmentId = recurrence.DepartmentId, TimeZoneId = recurrence.TimeZoneId, ShiftId = shiftId };
					crewStarts.AddRange((await AnchorStartsAsync(probe, fromUtc, untilUtc)) ?? new List<DateTime>());
				}
				return crewStarts.Distinct().OrderBy(d => d).ToList();
			}
			if (!string.IsNullOrWhiteSpace(recurrence.WorkshiftId))
				return (await _rows.WorkshiftStartsAsync(recurrence.DepartmentId, recurrence.WorkshiftId, fromUtc, untilUtc)) ?? new List<DateTime>();
			if (!recurrence.ShiftId.HasValue) return null;
			var zone = ChecklistRecurrence.Zone(recurrence.TimeZoneId);
			var firstDay = TimeZoneInfo.ConvertTimeFromUtc(ChecklistRecurrence.Utc(fromUtc), zone).Date.AddDays(-1);
			var lastDay = TimeZoneInfo.ConvertTimeFromUtc(ChecklistRecurrence.Utc(untilUtc), zone).Date.AddDays(1);
			var starts = new List<DateTime>();
			// SM1: the day's stored start first, else the shift's start minute (the legacy text times for a shift saved before SM1), in the recurrence's zone.
			foreach (var day in ((await _rows.ShiftDaysAsync(recurrence.DepartmentId, recurrence.ShiftId.Value, firstDay, lastDay)) ?? new List<ShiftDay>()).Where(d => d != null))
				starts.Add(Resgrid.Model.Roster.ShiftTimes.UtcWindowIn(day, day.Shift, local => ChecklistRecurrence.ToUtc(local, zone)).StartUtc);
			return starts;
		}

		// ---------------------------------------------------------------- reads

		/// <summary>The Recurring tab and its detail: Manage tasks, and the seat while licensed (read-only after a lapse, D34).</summary>
		private static void RequireManagerRead(Ctx ctx)
		{
			if (!ctx.HasPermission) throw Fail(403, "PermissionRequired");
			if (ctx.Licensed && !ctx.Seated) throw Fail(403, "SeatRequired");
		}

		private async Task<DepartmentTaskRecurrenceView> RecurrenceViewAsync(Ctx ctx, DepartmentTaskRecurrence row, bool detail)
		{
			var view = new DepartmentTaskRecurrenceView { TimesOfDay = TimesOfDay(row.ClockMinutes) };
			if (!string.IsNullOrWhiteSpace(row.CategoryId)) view.CategoryName = (await CategoryAsync(ctx.DepartmentId, row.CategoryId))?.Name;
			var probe = new DepartmentTask { DepartmentId = row.DepartmentId, AudienceKind = row.AudienceKind, AudienceId = row.AudienceId };
			var labels = await LabelsAsync(ctx.DepartmentId, new[] { probe });
			view.AudienceLabel = row.AudienceKind == (int)DepartmentTaskAudienceKinds.Person
				? labels.Names.TryGetValue(row.AudienceId ?? string.Empty, out var name) ? name : null
				: labels.Audiences.TryGetValue(AudienceKey(row.AudienceKind, row.AudienceId), out var audience) ? audience : null;
			if (detail)
			{
				if (!string.IsNullOrEmpty(row.Content))
				{
					var redacted = await RevealForDisplayAsync(ctx.Actor, new[] { row });
					view.DescriptionRedacted = redacted.Contains(row);
					view.Description = view.DescriptionRedacted ? ProtectedDataEnvelope.RedactionValue : Decode<DepartmentTaskRecurrenceContent>(row.Content)?.Description;
				}
				var open = (await _rows.ListAsync<DepartmentTask>(ctx.DepartmentId, new { RecurrenceId = row.Id, State = OpenWork }, 0, 200)) ?? new List<DepartmentTask>();
				open.Sort(CompareListOrder);
				var taskLabels = await LabelsAsync(ctx.DepartmentId, open);
				view.Upcoming = open.Select(t => Summary(t, taskLabels)).ToList();
				if (row.IsActive)
				{
					try
					{
						var now = Now;
						var from = new[] { now, DateTime.SpecifyKind(row.ActiveFromUtc, DateTimeKind.Utc) }.Max();
						view.NextStarts = ExpandRecurrence(row, from, from.AddDays(DepartmentTaskRules.RecurrenceHorizonDays), await AnchorStartsAsync(row, from, from.AddDays(DepartmentTaskRules.RecurrenceHorizonDays)))
							.Take(10).ToList();
					}
					catch (Exception ex) when (ex is ChecklistException or ArgumentException) { view.NextStarts = new List<DateTime>(); }
				}
			}
			row.Content = null; // the view never carries the stored envelope
			view.Recurrence = row;
			return view;
		}

		public async Task<List<DepartmentTaskRecurrenceView>> GetRecurrencesAsync(DepartmentTaskActor actor, bool includeInactive = false)
		{
			var ctx = await ReadGateAsync(actor);
			RequireManagerRead(ctx);
			var rows = (await _rows.ListAsync<DepartmentTaskRecurrence>(ctx.DepartmentId, includeInactive ? null : new { IsActive = true }, 0, 500)) ?? new List<DepartmentTaskRecurrence>();
			var views = new List<DepartmentTaskRecurrenceView>();
			foreach (var row in rows.Where(r => r != null && r.DepartmentId == ctx.DepartmentId))
				if (await InScopeAsync(ctx, row.AudienceKind, row.AudienceId))
					views.Add(await RecurrenceViewAsync(ctx, row, false));
			return views.OrderByDescending(v => v.Recurrence.IsActive).ThenBy(v => v.Recurrence.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		private async Task<DepartmentTaskRecurrence> RecurrenceRowAsync(Ctx ctx, string recurrenceId)
		{
			if (string.IsNullOrWhiteSpace(recurrenceId) || recurrenceId.Length > 64) throw Fail(404, "RecurrenceNotFound");
			var row = await _rows.GetAsync<DepartmentTaskRecurrence>(ctx.DepartmentId, recurrenceId.Trim());
			if (row == null || row.DepartmentId != ctx.DepartmentId || !await InScopeAsync(ctx, row.AudienceKind, row.AudienceId)) throw Fail(404, "RecurrenceNotFound");
			return row;
		}

		public async Task<DepartmentTaskRecurrenceView> GetRecurrenceAsync(DepartmentTaskActor actor, string recurrenceId)
		{
			var ctx = await ReadGateAsync(actor);
			RequireManagerRead(ctx);
			return await RecurrenceViewAsync(ctx, await RecurrenceRowAsync(ctx, recurrenceId), true);
		}

		// ---------------------------------------------------------------- writes

		private sealed class RecurrenceSpec
		{
			public string Title { get; init; }
			public string Description { get; init; }
			public DepartmentTaskCategory Category { get; init; }
			public int Priority { get; init; }
			public (int Kind, string Id) Audience { get; init; }
			public int Frequency { get; init; }
			public string TimeZoneId { get; init; }
			public DateTime StartDate { get; init; }
			public DateTime? EndDate { get; init; }
			public string ClockMinutes { get; init; }
			public int Weekdays { get; init; }
			public int DayOfMonth { get; init; }
			public int MonthOfYear { get; init; }
			public int DueAfterMinutes { get; init; }
			public string WorkshiftId { get; init; }
			public int? ShiftId { get; init; }
			public string Crew { get; init; }
		}

		/// <summary>Validates a recurrence input (400 InvalidSchedule for the schedule, the usual codes for the rest) and the manager's reach over
		/// its audience.</summary>
		private async Task<RecurrenceSpec> RecurrenceSpecAsync(Ctx ctx, DepartmentTaskRecurrenceInput input)
		{
			if (input == null) throw Fail(400, "InvalidInput");
			var title = Text(input.Title, DepartmentTaskRules.TitleMaxLength, true);
			var description = Text(input.Description, DepartmentTaskRules.TextMaxLength);
			if (input.Priority.HasValue && !Enum.IsDefined(typeof(DepartmentTaskPriorities), input.Priority.Value)) throw Fail(400, "InvalidInput");
			if (!RecurrenceFrequencies.Contains(input.Frequency)) throw Fail(400, "InvalidSchedule");
			if (input.StartDate.Year < 2000 || input.StartDate.Year > 2200 || input.EndDate.HasValue && (input.EndDate.Value.Date < input.StartDate.Date || input.EndDate.Value.Year > 2200)
				|| input.Weekdays < 1 || input.Weekdays > 127 || input.DayOfMonth < 1 || input.DayOfMonth > 31 || input.MonthOfYear < 1 || input.MonthOfYear > 12
				|| input.DueAfterMinutes < 0 || input.DueAfterMinutes > DepartmentTaskRules.MaxDueAfterMinutes)
				throw Fail(400, "InvalidSchedule");
			TimeZoneInfo zone;
			try { zone = ChecklistRecurrence.Zone(string.IsNullOrWhiteSpace(input.TimeZoneId) ? "UTC" : input.TimeZoneId.Trim()); }
			catch (ChecklistException) { throw Fail(400, "InvalidSchedule"); }

			var workshift = string.IsNullOrWhiteSpace(input.WorkshiftId) ? null : input.WorkshiftId.Trim();
			var shift = input.ShiftId.HasValue && input.ShiftId.Value > 0 ? input.ShiftId : null;
			var crew = string.IsNullOrWhiteSpace(input.Crew) ? null : input.Crew.Trim();
			string minutes = null;
			if (input.Frequency == (int)ChecklistScheduleFrequency.PerShift)
			{
				// Per shift needs exactly one anchor: a static workshift (as checklists), a Shift's days (D37) or an SM3 crew's tours.
				if ((workshift != null ? 1 : 0) + (shift != null ? 1 : 0) + (crew != null ? 1 : 0) != 1) throw Fail(400, "InvalidSchedule");
				if (workshift != null && (workshift.Length > 64 || !await _rows.WorkshiftExistsAsync(ctx.DepartmentId, workshift))) throw Fail(400, "InvalidSchedule");
				if (shift != null && !await _rows.ShiftExistsAsync(ctx.DepartmentId, shift.Value)) throw Fail(400, "InvalidSchedule");
				// A crew the rotations bind now, stored with the binding's spelling.
				if (crew != null && (crew = CrewLabel(await CrewsNowAsync(ctx.DepartmentId), crew)) == null) throw Fail(400, "InvalidSchedule");
			}
			else
			{
				if (workshift != null || shift != null || crew != null) throw Fail(400, "InvalidSchedule");
				try { minutes = string.Join(",", ChecklistRecurrence.ParseTimes(input.TimesOfDay).Select(m => m.ToString(CultureInfo.InvariantCulture))); }
				catch (ChecklistException) { throw Fail(400, "InvalidSchedule"); }
			}

			var audience = await AudienceAsync(ctx.DepartmentId, input.AudienceKind, input.AudienceKind == (int)DepartmentTaskAudienceKinds.Person && string.IsNullOrWhiteSpace(input.AudienceId) ? ctx.UserId : input.AudienceId);
			await RequireManageAsync(ctx, audience.Kind, audience.Id);
			DepartmentTaskCategory category = null;
			if (!string.IsNullOrWhiteSpace(input.CategoryId))
			{
				category = await CategoryAsync(ctx.DepartmentId, input.CategoryId.Trim());
				if (category == null || category.IsArchived) throw Fail(400, "CategoryNotFound");
			}
			return new RecurrenceSpec
			{
				Title = title, Description = description, Category = category, Priority = input.Priority ?? category?.DefaultPriority ?? (int)DepartmentTaskPriorities.Normal,
				Audience = audience, Frequency = input.Frequency, TimeZoneId = zone.Id, StartDate = input.StartDate.Date, EndDate = input.EndDate?.Date, ClockMinutes = minutes,
				Weekdays = input.Weekdays, DayOfMonth = input.DayOfMonth, MonthOfYear = input.MonthOfYear, DueAfterMinutes = input.DueAfterMinutes, WorkshiftId = workshift, ShiftId = shift,
				Crew = crew
			};
		}

		private static object RecurrenceAudit(DepartmentTaskRecurrence row, string action) => new
		{
			Action = action, RecurrenceId = row.Id, row.Title, row.CategoryId, row.Priority, row.AudienceKind, row.AudienceId, row.Frequency, row.TimeZoneId,
			row.StartDate, row.EndDate, row.ClockMinutes, row.Weekdays, row.DayOfMonth, row.MonthOfYear, row.DueAfterMinutes, row.WorkshiftId, row.ShiftId, row.Crew, row.IsActive,
			Description = string.IsNullOrEmpty(row.Content) ? null : "[protected]", row.Revision
		};

		public async Task<DepartmentTaskRecurrenceView> SaveRecurrenceAsync(DepartmentTaskActor actor, string recurrenceId, DepartmentTaskRecurrenceInput input)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var spec = await RecurrenceSpecAsync(ctx, input);
			var saved = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var now = Now;
				var created = string.IsNullOrWhiteSpace(recurrenceId);
				DepartmentTaskRecurrence row;
				if (created)
					row = new DepartmentTaskRecurrence { Id = Guid.NewGuid().ToString("D"), DepartmentId = ctx.DepartmentId, CreatedOn = now, CreatedBy = ctx.UserId, Revision = 1, ActiveFromUtc = now, GeneratedThroughUtc = now };
				else
				{
					row = await RecurrenceRowAsync(ctx, recurrenceId);
					if (row.Revision != input.Revision) throw Fail(409, "Conflict");
					await RequireManageAsync(ctx, row.AudienceKind, row.AudienceId); // the manager reaches the audience it had, too
				}
				var reactivated = !created && !row.IsActive && input.IsActive;
				row.Title = spec.Title; row.CategoryId = spec.Category?.Id; row.Priority = spec.Priority; row.AudienceKind = spec.Audience.Kind; row.AudienceId = spec.Audience.Id;
				row.Frequency = spec.Frequency; row.TimeZoneId = spec.TimeZoneId; row.StartDate = spec.StartDate; row.EndDate = spec.EndDate; row.ClockMinutes = spec.ClockMinutes;
				row.Weekdays = spec.Weekdays; row.DayOfMonth = spec.DayOfMonth; row.MonthOfYear = spec.MonthOfYear; row.DueAfterMinutes = spec.DueAfterMinutes;
				row.WorkshiftId = spec.WorkshiftId; row.ShiftId = spec.ShiftId; row.Crew = spec.Crew; row.IsActive = input.IsActive; row.UpdatedOn = now;
				// Switched on again: nothing between the switch-off and now is generated (no backfill). Any edit regenerates from now: the
				// occurrence keys keep what already exists, and the reconcile below moved or cancelled the untouched future ones.
				if (reactivated) row.ActiveFromUtc = now;
				if (!created) row.GeneratedThroughUtc = now;

				// A form rendered without a grant posts the redaction placeholder back: keep the stored text.
				var contentChanged = false;
				if (spec.Description != ProtectedDataEnvelope.RedactionValue)
				{
					var stored = row.Content;
					var description = await OpenRecurrenceDescriptionForWriteAsync(ctx.Actor, row);
					contentChanged = created || !string.Equals(description ?? string.Empty, spec.Description ?? string.Empty, StringComparison.Ordinal);
					row.Content = contentChanged
						? string.IsNullOrEmpty(spec.Description) ? null : JsonConvert.SerializeObject(new DepartmentTaskRecurrenceContent { Description = spec.Description })
						: stored;
					if (contentChanged && row.Content == null) row.IsProtected = false;
				}
				if (contentChanged) await SealAsync(ctx.Actor, row);

				if (created) await _rows.InsertAsync(row);
				else
				{
					var expected = row.Revision; row.Revision = expected + 1;
					if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
				}

				// Future occurrences nobody has touched follow the edit (or are cancelled when the schedule no longer has them); then the next
				// week is generated so the Recurring tab shows it at once.
				if (!created) await ReconcileOccurrencesAsync(ctx.Actor, row, now, row.IsActive);
				if (row.IsActive && ctx.Licensed) await GenerateAsync(ctx.Access, row, now, after);
				await AuditByNameAsync(ctx.Actor, RecurrenceChangedAudit, row.Id, RecurrenceAudit(row, created ? "Created" : reactivated ? "Reactivated" : row.IsActive ? "Updated" : "Deactivated"));
				return row;
			});
			return await RecurrenceViewAsync(ctx, saved, true);
		}

		public async Task<DepartmentTaskRecurrenceView> SetRecurrenceActiveAsync(DepartmentTaskActor actor, string recurrenceId, int revision, bool active)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var saved = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await RecurrenceRowAsync(ctx, recurrenceId);
				if (row.Revision != revision) throw Fail(409, "Conflict");
				await RequireManageAsync(ctx, row.AudienceKind, row.AudienceId);
				if (row.IsActive == active) return row;
				var now = Now;
				row.IsActive = active; row.UpdatedOn = now;
				if (active) { row.ActiveFromUtc = now; row.GeneratedThroughUtc = now; }
				var expected = row.Revision; row.Revision = expected + 1;
				if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
				if (!active) await ReconcileOccurrencesAsync(ctx.Actor, row, now, false);
				else if (ctx.Licensed) await GenerateAsync(ctx.Access, row, now, after);
				await AuditByNameAsync(ctx.Actor, RecurrenceChangedAudit, row.Id, RecurrenceAudit(row, active ? "Reactivated" : "Deactivated"));
				return row;
			});
			return await RecurrenceViewAsync(ctx, saved, true);
		}

		/// <summary>The recurrence's description for a write that compares or replaces it (the grant opens a sealed one; refused without it).</summary>
		private async Task<string> OpenRecurrenceDescriptionForWriteAsync(DepartmentTaskActor actor, DepartmentTaskRecurrence row)
		{
			if (string.IsNullOrEmpty(row.Content)) return null;
			if (ProtectedDataEnvelope.HasEnvelopePrefix(row.Content))
			{
				ProtectedReadResult result;
				try { result = await _read.Value.ResolveRecordsEntitiesForReadAsync(row.DepartmentId, new[] { (row, row.Id) }, WorkforceTables.Fields<DepartmentTaskRecurrence>(), actor.GrantToken, actor.UserId); }
				catch (Exception ex) { Framework.Logging.LogException(ex); throw Fail(403, "ProtectedDataRequired"); }
				if (result == null || result.RedactedFields.Count > 0 || ProtectedDataEnvelope.HasEnvelopePrefix(row.Content) || row.Content == ProtectedDataEnvelope.RedactionValue)
					throw Fail(403, "ProtectedDataRequired");
			}
			return Decode<DepartmentTaskRecurrenceContent>(row.Content)?.Description;
		}

		/// <summary>The occurrence's start from its key (null for a key that is not a round-trip instant).</summary>
		private static DateTime? OccurrenceStart(string key) =>
			DateTime.TryParseExact(key, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var start)
				? start.Kind == DateTimeKind.Local ? start.ToUniversalTime() : DateTime.SpecifyKind(start, DateTimeKind.Utc)
				: null;

		/// <summary>
		/// After an edit or a switch-off: future occurrences that are still Open and unclaimed follow the template (title, category, priority,
		/// audience, due) when the schedule still has them, and are withdrawn otherwise (or all of them when the recurrence is off): Cancelled
		/// with CancelKind Unscheduled, which <see cref="GenerateAsync"/> restores when the schedule has the start again while it is still ahead.
		/// Anything a member already took, started, blocked or finished, and anything a manager skipped or cancelled, is left as it is.
		/// </summary>
		private async Task ReconcileOccurrencesAsync(DepartmentTaskActor actor, DepartmentTaskRecurrence row, DateTime now, bool keepScheduled)
		{
			var open = (await _rows.ListAsync<DepartmentTask>(row.DepartmentId, new { RecurrenceId = row.Id, State = (int)DepartmentTaskStates.Open }, 0, 1000)) ?? new List<DepartmentTask>();
			var future = open.Where(t => string.IsNullOrWhiteSpace(t.ClaimedByUserId) && OccurrenceStart(t.OccurrenceKey) is { } start && start >= now).ToList();
			if (future.Count == 0) return;
			var keep = new HashSet<string>(StringComparer.Ordinal);
			if (keepScheduled)
			{
				var last = future.Max(t => OccurrenceStart(t.OccurrenceKey).Value).AddMinutes(1);
				var until = new[] { last, now.AddDays(DepartmentTaskRules.RecurrenceHorizonDays) }.Max();
				if (until > now.AddDays(8)) until = now.AddDays(8);
				var from = new[] { now, DateTime.SpecifyKind(row.ActiveFromUtc, DateTimeKind.Utc) }.Max();
				if (until > from)
					foreach (var start in ExpandRecurrence(row, from, until, await AnchorStartsAsync(row, from, until)))
						keep.Add(DepartmentTaskRules.OccurrenceKey(start));
			}
			foreach (var task in future)
			{
				var from = task.State;
				if (keep.Contains(task.OccurrenceKey))
				{
					var start = OccurrenceStart(task.OccurrenceKey).Value;
					var due = start.AddMinutes(row.DueAfterMinutes);
					if (task.Title == row.Title && task.SourceLabel == row.Title && task.CategoryId == row.CategoryId && task.Priority == row.Priority && task.AudienceKind == row.AudienceKind
						&& string.Equals(task.AudienceId, row.AudienceId, StringComparison.OrdinalIgnoreCase) && task.DueOn == due) continue;
					var dueChanged = task.DueOn != due;
					task.Title = row.Title; task.SourceLabel = row.Title; task.CategoryId = row.CategoryId; task.Priority = row.Priority; task.AudienceKind = row.AudienceKind;
					task.AudienceId = row.AudienceId; task.DueOn = due;
					if (dueChanged) task.OverdueRaisedOn = null;
					await SaveTaskAsync(actor, task, false);
					if (dueChanged) await AppendEventAsync(actor, task, DepartmentTaskEventKinds.DueChanged, from, task.State);
				}
				else
				{
					task.State = (int)DepartmentTaskStates.Cancelled; task.CancelledOn = now; task.CancelledByUserId = actor?.UserId ?? SystemUserId;
					task.CancelKind = (int)DepartmentTaskCancelKinds.Unscheduled;
					await SaveTaskAsync(actor, task, false);
					await AppendEventAsync(actor, task, DepartmentTaskEventKinds.Cancelled, from, task.State);
				}
			}
		}

		/// <summary>An occurrence its recurrence withdrew (switched off, or an edit dropped its start), as opposed to one a manager skipped or
		/// cancelled or a member worked on.</summary>
		private static bool IsUnscheduled(DepartmentTask task) =>
			task.State == (int)DepartmentTaskStates.Cancelled && task.CancelKind == (int)DepartmentTaskCancelKinds.Unscheduled;

		/// <summary>
		/// Generates the recurrence's missing occurrences in [GenerationStart, now + horizon) inside the caller's transaction (under the department
		/// lock): one task per start whose (RecurrenceId, OccurrenceKey) does not exist yet. An existing key keeps its task as it is (a skipped,
		/// cancelled, promoted or worked occurrence stays so), except an occurrence the recurrence itself withdrew (CancelKind Unscheduled): it is
		/// opened again, following the template, when the start is still ahead (switching a recurrence off and on, or an edit and its undo, never
		/// leaves an active recurrence without its scheduled tasks; a start already passed is not brought back). A Person audience who is no
		/// longer an active member gets none (inactive-member policy; nothing is backfilled on return). Returns how many were created or restored.
		/// Occurrences carry no private text: their description is the recurrence's, shown through the reveal path.
		/// </summary>
		private async Task<int> GenerateAsync(WorkforceProAccess access, DepartmentTaskRecurrence row, DateTime now, List<Func<Task>> after)
		{
			if (access?.Licensed != true || !row.IsActive) return 0;
			var from = DepartmentTaskRules.GenerationStart(row, now);
			var until = now.AddDays(DepartmentTaskRules.RecurrenceHorizonDays);
			if (until <= from) return 0;
			var active = await ActiveMembersAsync(row.DepartmentId);
			if (row.AudienceKind == (int)DepartmentTaskAudienceKinds.Person && !active.Contains(row.AudienceId ?? string.Empty)) return 0;

			IReadOnlyList<DateTime> starts;
			try { starts = ExpandRecurrence(row, from, until, await AnchorStartsAsync(row, from, until)); }
			catch (Exception ex) when (ex is ChecklistException or ArgumentException)
			{
				Framework.Logging.LogError($"Task recurrence {row.Id} in department {row.DepartmentId} has a schedule that cannot be expanded: {ex.GetType().FullName}.");
				return 0;
			}
			var keys = starts.Select(DepartmentTaskRules.OccurrenceKey).Distinct(StringComparer.Ordinal).ToList();
			var generated = 0;
			if (keys.Count > 0)
			{
				var stored = new Dictionary<string, DepartmentTask>(StringComparer.Ordinal);
				foreach (var occurrence in (await _rows.ListAsync<DepartmentTask>(row.DepartmentId, new { RecurrenceId = row.Id, OccurrenceKey = keys.ToArray() }, 0, Math.Max(1, keys.Count)))
					?? new List<DepartmentTask>())
					if (occurrence?.OccurrenceKey != null && occurrence.DepartmentId == row.DepartmentId) stored[occurrence.OccurrenceKey] = occurrence;
				var handled = new HashSet<string>(StringComparer.Ordinal);
				var department = await _departments.GetDepartmentByIdAsync(row.DepartmentId, false);
				// SM10b part 2: each new occurrence is assigned to the audience (F12 TaskAssigned and the assigned notice), once: an occurrence is
				// created once per key, and the sweep only generates while licensed, so nothing is announced for time the department was not.
				// A restored occurrence was withdrawn from its audience's work, so it is assigned again the same way.
				HashSet<string> recipients = null;
				DepartmentTaskCategory category = null;
				foreach (var start in starts)
				{
					var key = DepartmentTaskRules.OccurrenceKey(start);
					if (!handled.Add(key)) continue;
					DepartmentTask task;
					var person = row.AudienceKind == (int)DepartmentTaskAudienceKinds.Person ? row.AudienceId : null;
					if (stored.TryGetValue(key, out var existing))
					{
						if (!IsUnscheduled(existing) || start < now) continue;
						task = existing;
						var withdrawnState = task.State;
						task.State = (int)DepartmentTaskStates.Open; task.CancelledOn = null; task.CancelledByUserId = null; task.CancelKind = null;
						task.ClaimedByUserId = null; task.StartedOn = null; task.OverdueRaisedOn = null;
						// The current template, as a new occurrence gets it (the source label is the recurrence's title too); the key stays.
						task.Title = row.Title; task.SourceLabel = row.Title; task.CategoryId = row.CategoryId; task.AudienceKind = row.AudienceKind; task.AudienceId = row.AudienceId;
						task.Priority = Enum.IsDefined(typeof(DepartmentTaskPriorities), row.Priority) ? row.Priority : (int)DepartmentTaskPriorities.Normal;
						task.DueOn = start.AddMinutes(row.DueAfterMinutes);
						await SaveTaskAsync(null, task, false);
						await AppendEventAsync(null, task, DepartmentTaskEventKinds.Reopened, withdrawnState, task.State, subjectUserId: person);
					}
					else
					{
						task = new DepartmentTask
						{
							Id = Guid.NewGuid().ToString("D"), DepartmentId = row.DepartmentId, CreatedOn = now, CreatedBy = SystemUserId, Title = row.Title, CategoryId = row.CategoryId,
							Priority = Enum.IsDefined(typeof(DepartmentTaskPriorities), row.Priority) ? row.Priority : (int)DepartmentTaskPriorities.Normal,
							State = (int)DepartmentTaskStates.Open, DueOn = start.AddMinutes(row.DueAfterMinutes), AudienceKind = row.AudienceKind, AudienceId = row.AudienceId,
							SourceKind = (int)DepartmentTaskSourceKinds.Recurrence, SourceRef = row.Id, SourceLabel = row.Title, RecurrenceId = row.Id, OccurrenceKey = key,
							UpdatedOn = now, Revision = 1
						};
						await NumberAsync(task, department);
						await _rows.InsertAsync(task);
						await AppendEventAsync(null, task, DepartmentTaskEventKinds.Created, null, task.State, subjectUserId: person);
					}
					if (recipients == null)
					{
						recipients = await AudienceMembersAsync(row.DepartmentId, row.AudienceKind, row.AudienceId, active);
						category = await CategoryAsync(row.DepartmentId, row.CategoryId);
					}
					await AppendEventAsync(null, task, DepartmentTaskEventKinds.Assigned, null, task.State, subjectUserId: person, recipients: recipients.Count);
					var snapshot = Copy(task);
					var assignedCategory = category;
					var notified = recipients;
					after?.Add(() => { Publish(access, Workflow(snapshot, assignedCategory, DepartmentTaskWorkflowChanges.Assigned, null)); return Task.CompletedTask; });
					if (notified.Count > 0) after?.Add(() => NotifyAsync(row.DepartmentId, notified, NotifyAssignedKey, snapshot, MembersNow(row.DepartmentId, snapshot.AudienceKind, snapshot.AudienceId)));
					generated++;
				}
			}
			if (until > DateTime.SpecifyKind(row.GeneratedThroughUtc, DateTimeKind.Utc))
			{
				// The sweep's bookkeeping, not an edit: no revision bump, so a manager's open form is not made stale.
				row.GeneratedThroughUtc = until;
				await _rows.UpdateAsync(row);
			}
			return generated;
		}

		/// <summary>How many recurrences the sweep reads at a time, and how many pages it reads at most in one department and pass.</summary>
		public const int RecurrenceSweepPage = 500;
		public const int RecurrenceSweepMaxPages = 200;

		/// <summary>
		/// The sweep's generation pass: every active recurrence of the department, read a page at a time in creation order (CreatedOn, Id: a new
		/// recurrence sorts last and generating never removes one from the list, so each is reached on every pass; a department with more than
		/// one page no longer starves the rest; one switched off during the pass can shift its successor into a page already read, and that one
		/// is reached on the next pass), each in its own transaction with the row read again under the lock (one bad schedule never stops the rest).
		/// </summary>
		private async Task<int> GenerateOccurrencesAsync(WorkforceProAccess access, int departmentId, CancellationToken cancellationToken)
		{
			var total = 0;
			for (var page = 0; page < RecurrenceSweepMaxPages; page++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var recurrences = (await _rows.ListAsync<DepartmentTaskRecurrence>(departmentId, new { IsActive = true }, page * RecurrenceSweepPage, RecurrenceSweepPage))
					?? new List<DepartmentTaskRecurrence>();
				foreach (var candidate in recurrences.Where(r => r != null && r.DepartmentId == departmentId))
				{
					cancellationToken.ThrowIfCancellationRequested();
					try
					{
						total += await WriteAsync(departmentId, async after =>
						{
							var row = await _rows.GetAsync<DepartmentTaskRecurrence>(departmentId, candidate.Id);
							return row == null || !row.IsActive ? 0 : await GenerateAsync(access, row, Now, after);
						});
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
					catch (Exception ex) { Framework.Logging.LogException(ex, $"Task recurrence {candidate.Id} could not be generated for department {departmentId}."); }
				}
				if (recurrences.Count < RecurrenceSweepPage) break;
			}
			return total;
		}

		/// <summary>A seated manager skips one occurrence: Cancelled with CancelKind Skipped, kept (the occurrence key stays taken).</summary>
		public Task<DepartmentTaskSummary> SkipOccurrenceAsync(DepartmentTaskActor actor, string taskId, int revision, string note)
		{
			var text = Text(note, DepartmentTaskRules.TextMaxLength);
			return StepAsync(actor, taskId, revision, async (ctx, task, category, after) =>
			{
				if (string.IsNullOrWhiteSpace(task.RecurrenceId)) throw Fail(400, "InvalidTransition");
				Transition(task, DepartmentTaskStates.Cancelled, category);
				await RequireManageAsync(ctx, task.AudienceKind, task.AudienceId);
				var from = task.State;
				var changed = false;
				if (text != null)
				{
					var content = await OpenContentForWriteAsync(ctx.Actor, task);
					content.CancelNote = text; task.Content = Encode(content); changed = true;
				}
				task.State = (int)DepartmentTaskStates.Cancelled; task.CancelledOn = Now; task.CancelledByUserId = ctx.UserId; task.CancelKind = (int)DepartmentTaskCancelKinds.Skipped;
				await SaveTaskAsync(ctx.Actor, task, changed);
				await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.Cancelled, from, task.State, text);
				await AuditAsync(ctx.Actor, AuditLogTypes.DepartmentTaskCancelledByManager, task.Id, new
				{
					TaskId = task.Id, task.DisplayNumber, FromState = from, ToState = task.State, task.CancelKind, task.RecurrenceId, task.OccurrenceKey, task.AudienceKind, task.AudienceId,
					AssigneeUserId = OwnerOf(task), task.Revision
				});
				AfterPublish(after, ctx, task, category, DepartmentTaskWorkflowChanges.Cancelled);
			});
		}
	}
}
