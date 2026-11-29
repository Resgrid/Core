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
			var anchors = (await _rows.ListAsync<ShiftLogAnchor>(departmentId, new { IsActive = true }, 0, 500)) ?? new List<ShiftLogAnchor>();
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
						var (opened, _) = await OpenWindowAsync(access, department, anchor, window, null);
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
			return await DetailAsync(ctx, link, anchor);
		}

		/// <summary>
		/// Opens one anchor window: the link row (once, under the lock; a unique-key loss to a concurrent sweep reads the winner) and its record.
		/// Returns whether this call opened it.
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
					var now = Now;
					var row = new ShiftLogLink
					{
						Id = Guid.NewGuid().ToString("D"), DepartmentId = departmentId, CreatedOn = now, CreatedBy = actorUserId ?? SystemUserId,
						RecordId = ShiftLogRules.RecordIdFor(departmentId, anchor.Id, start), AnchorId = anchor.Id, ShiftId = anchor.ShiftId, ShiftDayId = window.Window.ShiftDayId,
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

			if (!created)
			{
				// A link whose record is missing (a failed create) gets it now; the record id is the window's, so this converges.
				if ((await _records.GetProjectionsByIdsAsync(departmentId, new[] { link.RecordId }))?.Any() != true)
					await EnsureRecordAsync(department, link, anchor, window.ShiftName);
				return (false, link);
			}
			await EnsureRecordAsync(department, link, anchor, window.ShiftName);
			Publish(access, Workflow(link, anchor, ShiftLogWorkflowChanges.Opened, 0, 0));
			return (true, link);
		}

		/// <summary>The link's Records draft, created under its deterministic id when missing (a concurrent create converges on one record).</summary>
		private async Task<RecordAggregate> EnsureRecordAsync(Department department, ShiftLogLink link, ShiftLogAnchor anchor, string shiftName)
		{
			var existing = await RecordOrNullAsync(link.DepartmentId, link.RecordId);
			if (existing != null) return existing;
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
			if (anchor.Kind != (int)ShiftLogAnchorKinds.ShiftGroup || !anchor.ShiftId.HasValue) return new List<AnchorWindow>();
			var local = ShiftLogRules.ToLocal(utc, zone).Date;
			return await ShiftWindowsAsync(anchor, zone, local.AddDays(-1), local);
		}

		private async Task<List<AnchorWindow>> ShiftWindowsAsync(ShiftLogAnchor anchor, DateTimeZone zone, DateTime fromLocalDate, DateTime toLocalDate)
		{
			var windows = new List<AnchorWindow>();
			var schedules = (await _shifts.GetShiftDaySchedulesForDateRangeAsync(anchor.DepartmentId, fromLocalDate, toLocalDate, anchor.ShiftId)) ?? new List<ShiftDaySchedule>();
			foreach (var schedule in schedules.Where(s => s?.Day != null && s.Shift != null && s.Shift.ShiftId == anchor.ShiftId && s.Shift.DepartmentId == anchor.DepartmentId))
			{
				var window = ShiftLogRules.ShiftDayWindow(schedule.Day.Day, schedule.Shift.StartTime, schedule.Shift.EndTime, schedule.Shift.Hours, zone, schedule.Day.ShiftDayId);
				// The day's roster for the group (ShiftRosterBuilder via the schedule): on-duty entries only; pending sign-ups are not the crew.
				var crew = (schedule.Roster ?? new List<ShiftDayRosterEntry>()).Where(e => e != null && e.DepartmentGroupId == anchor.GroupId && e.IsOnDuty() && !string.IsNullOrWhiteSpace(e.UserId))
					.Select(e => e.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				windows.Add(new AnchorWindow { Window = window, Crew = crew, ShiftName = schedule.Shift.Name });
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
		/// The next window's crew for the same anchor (who acknowledges the handover): the next log's roster when it is open, otherwise the
		/// crew the resolver gives for the anchor's next window. Empty when there is none or it cannot be read.
		/// </summary>
		private async Task<List<string>> NextCrewAsync(Department department, ShiftLogLink link, ShiftLogAnchor anchor)
		{
			try
			{
				var later = ((await _rows.ListAsync<ShiftLogLink>(link.DepartmentId, new { AnchorId = link.AnchorId }, 0, 20, true)) ?? new List<ShiftLogLink>())
					.Where(l => l.WindowStartUtc > link.WindowStartUtc).OrderBy(l => l.WindowStartUtc).FirstOrDefault();
				if (later != null) return later.RosterUserIds;
				if (anchor == null) return new List<string>();
				var zone = ShiftLogRules.Zone(anchor.TimeZoneId ?? department?.TimeZone);
				if (anchor.Kind == (int)ShiftLogAnchorKinds.DailyGroup) return await GroupCrewAsync(anchor.DepartmentId, anchor.GroupId);
				if (anchor.Kind != (int)ShiftLogAnchorKinds.ShiftGroup || !anchor.ShiftId.HasValue) return new List<string>();
				var localEnd = ShiftLogRules.ToLocal(link.WindowEndUtc, zone).Date;
				var next = (await ShiftWindowsAsync(anchor, zone, localEnd.AddDays(-1), localEnd.AddDays(14)))
					.Where(w => w.Window.StartUtc > link.WindowStartUtc).OrderBy(w => w.Window.StartUtc).FirstOrDefault();
				return next?.Crew ?? new List<string>();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"The next crew of shift log {link.Id} could not be resolved.");
				return new List<string>();
			}
		}
	}
}
