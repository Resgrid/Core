using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NodaTime;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;

namespace Resgrid.Services
{
	public sealed partial class ShiftLogService
	{
		/// <summary>One anchor window with the crew it opens for and the shift's name (ShiftGroup anchors).</summary>
		private sealed class AnchorWindow
		{
			public ShiftLogWindow Window { get; init; }
			public List<string> Crew { get; init; } = new List<string>();
			public string ShiftName { get; init; }
			/// <summary>The shift the window is a day of (a Crew anchor's windows come from every shift bound to its crew label).</summary>
			public int? ShiftId { get; init; }
		}

		public Task<List<int>> SweepDepartmentsAsync(int afterDepartmentId, int take = 500) => _store.DepartmentsWithActiveAnchorsAsync(afterDepartmentId, Math.Clamp(take, 1, 5000));

		/// <summary>
		/// The department's shift log sweep (§11.7): nothing unless licensed and Workforce.ShiftLog is on (system writes: skipped, nothing queued).
		/// For each active anchor, the windows running now that started at or after the anchor's OpensFromUtc and within the open grace are
		/// opened once: the link first (unique on DepartmentId, AnchorId, WindowStartUtc, under the department lock), then the Records draft
		/// under the window's deterministic record id. A re-run or the other worker host opens nothing twice.
		/// </summary>
		public async Task<ShiftLogSweepResult> SweepDepartmentAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			var result = new ShiftLogSweepResult();
			if (departmentId <= 0) return result;
			var access = await WorkforceProAsync(departmentId);
			if (!access.Licensed || !await FlagAsync(departmentId)) return result;
			var anchors = (await _rows.ListAsync<ShiftLogAnchor>(departmentId, new { IsActive = true }, 0, MaxAnchors)) ?? new List<ShiftLogAnchor>();
			if (anchors.Count == 0) return result;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var now = Now;
			foreach (var anchor in anchors.Where(a => a.DepartmentId == departmentId))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					foreach (var window in await CurrentWindowsAsync(department, anchor, now))
					{
						if (!ShiftLogRules.SweepMayOpen(window.Window, now, anchor.OpensFromUtc)) continue;
						var (opened, link) = await OpenWindowAsync(access, department, anchor, window, null);
						if (link == null) { result.Skipped++; break; } // the anchor changed since it was read: the next sweep resolves it again
						if (opened) result.Opened++; else result.AlreadyOpen++;
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
				catch (Exception ex)
				{
					result.Failed++;
					Framework.Logging.LogException(ex, $"Shift log sweep failed for anchor {anchor.Id} of department {departmentId}.");
				}
			}
			return result;
		}

		public async Task<ShiftLogDetail> OpenCurrentAsync(DepartmentTaskActor actor, string anchorId)
		{
			var ctx = await WriteGateAsync(actor);
			var anchor = await AnchorRowAsync(ctx.DepartmentId, anchorId) ?? throw Fail(404, "AnchorNotFound");
			if (!ctx.IsSeatedManagerOf(anchor.GroupId)) throw Fail(403, ctx.IsManagerOf(anchor.GroupId) ? "SeatRequired" : "PermissionRequired");
			if (!anchor.IsActive) throw Fail(409, "AnchorInactive");
			var now = Now;
			// The current window only, and never one from before the anchor existed: opening by hand is not a backfill.
			var window = (await CurrentWindowsAsync(ctx.Department, anchor, now)).Where(w => w.Window.Contains(now) && w.Window.StartUtc >= anchor.OpensFromUtc)
				.OrderBy(w => w.Window.StartUtc).FirstOrDefault() ?? throw Fail(409, "NoCurrentWindow");
			var (_, link) = await OpenWindowAsync(ctx.Access, ctx.Department, anchor, window, ctx.UserId);
			if (link == null) throw Fail(409, "Conflict"); // an administrator changed the anchor meanwhile
			return await DetailAsync(ctx, link, anchor);
		}

		/// <summary>
		/// Opens one anchor window: the link row (once, under the lock; a unique-key loss to a concurrent sweep reads the winner) and its record.
		/// Returns whether this call opened it; the link is null when the anchor changed (switched off, reshaped or deleted) after it was read
		/// and before the lock: nothing opens from the configuration it no longer has.
		/// </summary>
		private async Task<(bool Opened, ShiftLogLink Link)> OpenWindowAsync(WorkforceProAccess access, Department department, ShiftLogAnchor anchor, AnchorWindow window, string actorUserId)
		{
			var departmentId = anchor.DepartmentId;
			var start = window.Window.StartUtc;
			var created = false;
			ShiftLogLink link;
			try
			{
				link = await WriteAsync(departmentId, async after =>
				{
					var existing = (await _rows.ListAsync<ShiftLogLink>(departmentId, new { AnchorId = anchor.Id, WindowStartUtc = start }, 0, 1))?.FirstOrDefault();
					if (existing != null) return existing;
					// The anchor again, under the lock that SaveAnchorAsync writes under: an edit since the read (any edit bumps its revision) skips
					// this window; an unchanged active anchor opens it.
					var current = await AnchorRowAsync(departmentId, anchor.Id);
					if (current == null || !current.IsActive || current.Revision != anchor.Revision) return null;
					var now = Now;
					var row = new ShiftLogLink
					{
						Id = Guid.NewGuid().ToString("D"), DepartmentId = departmentId, CreatedOn = now, CreatedBy = actorUserId ?? SystemUserId,
						RecordId = ShiftLogRules.RecordIdFor(departmentId, anchor.Id, start), AnchorId = anchor.Id, ShiftId = window.ShiftId ?? anchor.ShiftId, ShiftDayId = window.Window.ShiftDayId,
						GroupId = anchor.GroupId, WindowStartUtc = start, WindowEndUtc = window.Window.EndUtc, RosterUserIdsJson = ShiftLogRules.WriteIds(window.Crew), UpdatedOn = now, Revision = 1
					};
					await _rows.InsertAsync(row);
					created = true;
					return row;
				});
			}
			catch (DbException)
			{
				// The other worker host (or a concurrent request) inserted this window first; the unique index kept exactly one.
				created = false;
				link = (await _rows.ListAsync<ShiftLogLink>(departmentId, new { AnchorId = anchor.Id, WindowStartUtc = start }, 0, 1))?.FirstOrDefault();
				if (link == null) throw;
			}
			if (link == null) return (false, null);

			// A new link, one whose Opened event was never claimed (still at its first revision: the claim failed after the draft was made), or one
			// whose record is missing (the draft create failed after the link committed): the record is made now under the window's record id (so
			// this converges), and the Opened event goes out once, from whichever call claims it.
			if (created || link.Revision == UnclaimedRevision || (await _records.GetProjectionsByIdsAsync(departmentId, new[] { link.RecordId }))?.Any() != true)
				(_, link) = await RepairRecordAsync(access, department, link, anchor, window.ShiftName, created);
			return (created, link);
		}

		/// <summary>
		/// The link's Records draft, made when missing, and the log's Opened event (F14), raised once when the log becomes usable: by the call that
		/// created the link, or, when the draft create or the event's claim failed after the link committed, by the call that later finds the log
		/// unclaimed (a sweep re-run, the log page, the other worker host). A link whose record exists and whose claim committed (its revision moved
		/// past <see cref="UnclaimedRevision"/>) has nothing to repair. The claim is the link's first write, so its revision as read decides it: a
		/// conditional bump of it under the lock picks the one caller that raises the event when several repair the same log at once.
		/// <para>
		/// The event itself is a domain event outbox row written in the claim's transaction (<see cref="ShiftLogOutboxListener"/>): dispatched
		/// after the commit and, when that does not happen (the process stops, the dispatch fails), by worker command 40's sweep, so a committed
		/// claim never loses its event. Only while licensed (§12.2 rule 5).
		/// </para>
		/// </summary>
		private async Task<(RecordAggregate Record, ShiftLogLink Link)> RepairRecordAsync(WorkforceProAccess access, Department department, ShiftLogLink link, ShiftLogAnchor anchor, string shiftName,
			bool linkCreated)
		{
			var existing = await RecordOrNullAsync(link.DepartmentId, link.RecordId);
			if (existing != null && !linkCreated && link.Revision != UnclaimedRevision) return (existing, link);
			var aggregate = existing ?? await CreateRecordAsync(department, link, anchor, shiftName);
			if (aggregate == null) return (null, link);
			ShiftLogLink claimed = null;
			try
			{
				claimed = await WriteAsync(link.DepartmentId, async after =>
				{
					var row = await _rows.GetAsync<ShiftLogLink>(link.DepartmentId, link.Id);
					if (row == null || row.DepartmentId != link.DepartmentId || row.Revision != link.Revision) return null;
					await SaveLinkAsync(row);
					if (access?.Licensed == true)
					{
						var entry = await _outbox.EnqueueAsync(link.DepartmentId, ShiftLogOutboxListener.ProducerSubsystem, new DomainEventEnvelope
						{
							EventName = ShiftLogOutboxListener.OpenedEventName, AggregateType = ShiftLogOutboxListener.LogAggregateType, AggregateId = row.Id, AggregateVersion = row.Revision,
							Payload = Workflow(row, anchor, ShiftLogWorkflowChanges.Opened, 0, 0), OriginClient = RmsOriginClient.System, OccurredOn = Now
						}, CancellationToken.None);
						after.Add(() => _outbox.DispatchAfterCommitAsync(new[] { entry.DomainEventOutboxId }, CancellationToken.None));
					}
					return row;
				});
			}
			catch (ShiftLogException ex) when (ex.StatusCode == 409) { claimed = null; } // another caller claimed it
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				// The log is usable (its record exists); only the claim failed (nothing of it committed). The link stays unclaimed, so the next
				// sweep or a view of the log claims it and raises the event then (never twice: the claim is conditional).
				Framework.Logging.LogException(ex, $"The Opened event of shift log {link.Id} could not be claimed; it is retried.");
			}
			return (aggregate, claimed ?? await _rows.GetAsync<ShiftLogLink>(link.DepartmentId, link.Id) ?? link);
		}

		/// <summary>Creates the link's Records draft under its deterministic id (a concurrent create of the same id converges on one record).</summary>
		private async Task<RecordAggregate> CreateRecordAsync(Department department, ShiftLogLink link, ShiftLogAnchor anchor, string shiftName)
		{
			var writer = WriterOf(department);
			var version = await _definitions.GetCurrentPublishedAsync(link.DepartmentId, ShiftLogRules.DefinitionKey) ?? throw Fail(409, "RecordsDefinitionUnavailable");
			if (shiftName == null && link.ShiftId.HasValue)
			{
				try { shiftName = (await _shifts.GetShiftByIdAsync(link.ShiftId.Value))?.Name; }
				catch (Exception ex) { Framework.Logging.LogException(ex); }
			}
			var zone = ShiftLogRules.Zone(anchor?.TimeZoneId ?? department?.TimeZone);
			int Offset(DateTime utc) => (int)zone.GetUtcOffset(Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc))).ToTimeSpan().TotalMinutes;
			var schema = version.Schema ?? new RecordDefinitionSchema();
			var values = new List<RecordValueInput>();
			void Add(string field, Func<RecordValueInput> make) { if (schema.FindField(field) != null && schema.SectionOf(field)?.Repeating == false) values.Add(make()); }
			Add(FieldWindowStart, () => new RecordValueInput { SectionKey = HeaderSection, FieldKey = FieldWindowStart, Value = link.WindowStartUtc.ToString("O", CultureInfo.InvariantCulture), OffsetMinutes = Offset(link.WindowStartUtc) });
			Add(FieldWindowEnd, () => new RecordValueInput { SectionKey = HeaderSection, FieldKey = FieldWindowEnd, Value = link.WindowEndUtc.ToString("O", CultureInfo.InvariantCulture), OffsetMinutes = Offset(link.WindowEndUtc) });
			Add(FieldGroup, () => new RecordValueInput { SectionKey = HeaderSection, FieldKey = FieldGroup, ReferenceId = Text(link.GroupId) });
			if (!string.IsNullOrWhiteSpace(shiftName))
				Add(FieldShift, () => new RecordValueInput { SectionKey = HeaderSection, FieldKey = FieldShift, Value = shiftName.Length > 200 ? shiftName.Substring(0, 200) : shiftName });
			try
			{
				return await _records.CreateDraftAsync(link.DepartmentId, writer, new RecordDraftInput
				{
					DefinitionKey = ShiftLogRules.DefinitionKey, Values = values, StationGroupId = link.GroupId, StartedOn = link.WindowStartUtc, EndedOn = link.WindowEndUtc,
					ClientRecordId = link.RecordId, IdempotencyKey = "shift-log:" + link.RecordId, OriginClient = RmsOriginClient.System
				});
			}
			catch (Exception ex) when (ex is DbException || ex is RecordIdempotencyException)
			{
				// A concurrent create of the same record id won: read it.
				var winner = await RecordOrNullAsync(link.DepartmentId, link.RecordId);
				if (winner != null) return winner;
				throw;
			}
		}

		// ---------------------------------------------------------------- windows and crews

		/// <summary>The anchor's windows around <paramref name="utc"/>: DailyGroup the one containing it; ShiftGroup the shift days of the local day
		/// before and the day itself (a night shift that began yesterday evening).</summary>
		private async Task<List<AnchorWindow>> CurrentWindowsAsync(Department department, ShiftLogAnchor anchor, DateTime utc)
		{
			var zone = ShiftLogRules.Zone(anchor.TimeZoneId ?? department?.TimeZone);
			if (anchor.Kind == (int)ShiftLogAnchorKinds.DailyGroup)
			{
				if (!anchor.DailyStartMinute.HasValue) return new List<AnchorWindow>();
				return new List<AnchorWindow>
				{
					new AnchorWindow { Window = ShiftLogRules.DailyWindowAt(utc, anchor.DailyStartMinute.Value, zone), Crew = await GroupCrewAsync(anchor.DepartmentId, anchor.GroupId) }
				};
			}
			var local = ShiftLogRules.ToLocal(utc, zone).Date;
			if (anchor.Kind == (int)ShiftLogAnchorKinds.Crew) return await CrewWindowsAsync(anchor, anchor.Crew, zone, local.AddDays(-1), local);
			if (anchor.Kind != (int)ShiftLogAnchorKinds.ShiftGroup || !anchor.ShiftId.HasValue) return new List<AnchorWindow>();
			return await ShiftWindowsAsync(anchor, zone, local.AddDays(-1), local);
		}

		private async Task<List<AnchorWindow>> ShiftWindowsAsync(ShiftLogAnchor anchor, DateTimeZone zone, DateTime fromLocalDate, DateTime toLocalDate)
		{
			var windows = new List<AnchorWindow>();
			var schedules = (await _shifts.GetShiftDaySchedulesForDateRangeAsync(anchor.DepartmentId, fromLocalDate, toLocalDate, anchor.ShiftId)) ?? new List<ShiftDaySchedule>();
			foreach (var schedule in schedules.Where(s => s?.Day != null && s.Shift != null && s.Shift.ShiftId == anchor.ShiftId && s.Shift.DepartmentId == anchor.DepartmentId))
			{
				// SM1: the day's stored instants first, else the shift's start minute and duration (a 48-hour tour keeps its length).
				var window = ShiftLogRules.ShiftDayWindow(schedule.Day, schedule.Shift, zone);
				// The day's roster for the group (ShiftRosterBuilder via the schedule): on-duty entries only; pending sign-ups are not the crew.
				var crew = (schedule.Roster ?? new List<ShiftDayRosterEntry>()).Where(e => e != null && e.DepartmentGroupId == anchor.GroupId && e.IsOnDuty() && !string.IsNullOrWhiteSpace(e.UserId))
					.Select(e => e.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				windows.Add(new AnchorWindow { Window = window, Crew = crew, ShiftName = schedule.Shift.Name, ShiftId = schedule.Shift.ShiftId });
			}
			return windows;
		}

		/// <summary>A DailyGroup crew: the group's active members (the inactive-member policy).</summary>
		private async Task<List<string>> GroupCrewAsync(int departmentId, int groupId)
		{
			var active = (await _departments.GetActiveMemberUserIdsAsync(departmentId)) ?? new HashSet<string>();
			var activeSet = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
			return ((await _groups.GetAllMembersForGroupAsync(groupId)) ?? new List<DepartmentGroupMember>())
				.Where(m => m != null && !string.IsNullOrWhiteSpace(m.UserId) && activeSet.Contains(m.UserId)).Select(m => m.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>
		/// The next window's crew for the same anchor (who acknowledges the handover): the immediate successor window, then its log's roster when
		/// that window was opened and the crew the schedule gives for it otherwise. A later log is the successor only when no scheduled window
		/// comes before it: a window that was scheduled but never opened (W2) keeps its own crew, never the crew of the log after it (W3).
		/// Empty when there is none or it cannot be read.
		/// </summary>
		private async Task<List<string>> NextCrewAsync(Department department, ShiftLogLink link, ShiftLogAnchor anchor)
		{
			try
			{
				var later = ((await _rows.ListAsync<ShiftLogLink>(link.DepartmentId, new { AnchorId = link.AnchorId }, 0, 20, true)) ?? new List<ShiftLogLink>())
					.Where(l => l.WindowStartUtc > link.WindowStartUtc).OrderBy(l => l.WindowStartUtc).FirstOrDefault();
				if (anchor == null) return later?.RosterUserIds ?? new List<string>();
				var zone = ShiftLogRules.Zone(anchor.TimeZoneId ?? department?.TimeZone);

				// The anchor's own next window after this log's start.
				ShiftLogWindow successor = null;
				List<string> scheduledCrew = null;
				var successorAnchorId = link.AnchorId;
				if (anchor.Kind == (int)ShiftLogAnchorKinds.Crew)
				{
					// A crew hands over to the crew that comes on next in the group, whichever crew that is (A to B, not A to A's next tour), so
					// the successor is the earliest window of any crew's shifts; its log lives on that crew's anchor when one is set up.
					var next = await NextCrewWindowAsync(link, anchor, zone);
					if (next.Window == null) return later?.RosterUserIds ?? new List<string>();
					successor = next.Window.Window;
					scheduledCrew = next.Window.Crew;
					// No anchor for that crew in the group: nobody opens its log, so the schedule's crew acknowledges.
					if (next.AnchorId == null) return scheduledCrew ?? new List<string>();
					successorAnchorId = next.AnchorId;
					// Another crew's log: this anchor's own later log (the same crew's next tour) is not the successor.
					if (!string.Equals(successorAnchorId, link.AnchorId, StringComparison.OrdinalIgnoreCase)) later = null;
				}
				else if (anchor.Kind == (int)ShiftLogAnchorKinds.DailyGroup && anchor.DailyStartMinute.HasValue)
				{
					successor = ShiftLogRules.DailyWindowAt(link.WindowEndUtc, anchor.DailyStartMinute.Value, zone);
					if (successor.StartUtc <= link.WindowStartUtc) successor = ShiftLogRules.DailyWindowAt(successor.EndUtc, anchor.DailyStartMinute.Value, zone);
				}
				else if (anchor.Kind == (int)ShiftLogAnchorKinds.ShiftGroup && anchor.ShiftId.HasValue)
				{
					var localEnd = ShiftLogRules.ToLocal(link.WindowEndUtc, zone).Date;
					var next = (await ShiftWindowsAsync(anchor, zone, localEnd.AddDays(-1), localEnd.AddDays(14)))
						.Where(w => w.Window.StartUtc > link.WindowStartUtc).OrderBy(w => w.Window.StartUtc).FirstOrDefault();
					successor = next?.Window;
					scheduledCrew = next?.Crew;
				}

				if (successor == null || later != null && later.WindowStartUtc <= successor.StartUtc) return later?.RosterUserIds ?? new List<string>();
				// The successor window comes first: its log's roster when it was opened (the newest-twenty read above may not reach it), its
				// scheduled crew otherwise (a DailyGroup crew is the group's active members).
				var opened = (await _rows.ListAsync<ShiftLogLink>(link.DepartmentId, new { AnchorId = successorAnchorId, WindowStartUtc = successor.StartUtc }, 0, 1))?.FirstOrDefault();
				if (opened != null) return opened.RosterUserIds;
				if (anchor.Kind == (int)ShiftLogAnchorKinds.DailyGroup) return await GroupCrewAsync(anchor.DepartmentId, anchor.GroupId);
				return scheduledCrew ?? new List<string>();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"The next crew of shift log {link.Id} could not be resolved.");
				return new List<string>();
			}
		}
	}
}
