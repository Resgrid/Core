using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM12 shift-log digests (shifts plan §11.6, §11.2 item 3): for a log's window and crew/group, the calls for the group's
	/// units or station, unit status changes and units out of service, checklist runs done and missed for the group's targets, SM10 tasks
	/// done and overdue for the crew, training sessions with the crew enrolled, inventory used by the group, work orders opened and closed
	/// (Readiness Pro only), and fire watches run and impairments in effect (Readiness Pro with Readiness.FireWatch; 2026-12-07). References and counts only (ids and times), never module text; each line opens the live item under that module's
	/// own permission. Each source runs behind its own try/catch: a failing source is "unavailable", never a failed log. A source whose module
	/// gate is off at compute time is left out. Also the Records seam for the definition's computed fields (<see cref="IRecordActivityDigestSource"/>).
	/// </summary>
	public sealed class ShiftLogDigestService : IShiftLogDigestService, IRecordActivityDigestSource
	{
		/// <summary>The most module rows one source reads for a window (calls, occurrences, orders, transactions).</summary>
		public const int SourceCap = 2000;
		/// <summary>The most department-wide rows a source scans before matching them to the group (checklist occurrences of the window); more
		/// than that reports the source unavailable rather than a count of the rows it happened to read.</summary>
		public const int DepartmentScanCap = 10000;
		/// <summary>The checklist occurrence report's page size (ChecklistRepository.ReportOccurrencesAsync returns at most this many rows a call).</summary>
		private const int OccurrencePage = 500;
		/// <summary>The work-order report page the opened-in-window read asks for.</summary>
		private const int WorkOrderPage = 500;

		/// <summary>The reader id the digest's department-wide work-order reads carry (the repository requires one even for an All scope).</summary>
		public const string DigestReaderUserId = "system:shift-log-digest";
		/// <summary>The most lines a page shows per section (the count is always the true count).</summary>
		public const int ViewLinesPerSection = 50;

		private static readonly int[] OpenWork = { (int)DepartmentTaskStates.Open, (int)DepartmentTaskStates.InProgress, (int)DepartmentTaskStates.Blocked };
		private static readonly int[] DoneStates = { (int)DepartmentTaskStates.Done, (int)DepartmentTaskStates.Verified };

		private readonly IWorkforceRowRepository _rows;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IFeatureToggleService _flags;
		private readonly ICallsService _calls;
		private readonly IUnitsService _units;
		private readonly IUnitStatesService _unitStates;
		private readonly IDepartmentsService _departments;
		private readonly IChecklistRepository _checklists;
		private readonly IWorkOrderRepository _workOrders;
		private readonly IReadinessAccessService _readiness;
		private readonly ILmsAccessService _lms;
		/// <summary>Training sessions come from the LMS layer's source (the digest never takes course types).</summary>
		private readonly Lazy<IShiftLogTrainingSource> _training;
		private readonly IInventoryService _inventory;
		/// <summary>The closed-in-window work-order read (ordered by closing time, so nothing in the window sits behind older closures).</summary>
		private readonly IShiftLogRepository _store;
		/// <summary>Task labels go through the Tasks read policy as the viewer (lazy: the task service reaches Records, whose typed values reach this seam).</summary>
		private readonly Lazy<IDepartmentTasksService> _tasks;
		private readonly TimeProvider _clock;
		/// <summary>Fire watches and impairments (Readiness Pro + Readiness.FireWatch; 2026-12-07). Lazy and optional: absent, those lines are left out.</summary>
		private readonly Lazy<IFireProtectionService> _fireProtection;

		public ShiftLogDigestService(IWorkforceRowRepository rows, IWorkforceProAccessService workforcePro, IFeatureToggleService flags, ICallsService calls, IUnitsService units,
			IUnitStatesService unitStates, IDepartmentsService departments, IChecklistRepository checklists, IWorkOrderRepository workOrders, IReadinessAccessService readiness,
			ILmsAccessService lms, Lazy<IShiftLogTrainingSource> training, IInventoryService inventory, IShiftLogRepository store, Lazy<IDepartmentTasksService> tasks,
			TimeProvider clock = null, Lazy<IFireProtectionService> fireProtection = null)
		{
			_rows = rows; _workforcePro = workforcePro; _flags = flags; _calls = calls; _units = units; _unitStates = unitStates; _departments = departments;
			_checklists = checklists; _workOrders = workOrders; _readiness = readiness; _lms = lms; _training = training; _inventory = inventory; _store = store; _tasks = tasks;
			_clock = clock ?? TimeProvider.System;
			_fireProtection = fireProtection;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

		private static bool InWindow(DateTime? value, DateTime start, DateTime end) => value.HasValue && value.Value >= start && value.Value < end;

		// ---------------------------------------------------------------- Records seam

		public async Task<string> ComputeAsync(int departmentId, string recordId, string digestKind, CancellationToken cancellationToken = default, bool freezing = false)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(recordId) || recordId.Length > 64 || !ShiftLogDigestKinds.All.Contains(digestKind ?? string.Empty)) return null;
			cancellationToken.ThrowIfCancellationRequested();
			// Reads need the add-on offered (a lapse leaves logs readable, D34); the child flag off hides the module, the record keeps its stored values.
			// Each gate result is kept and the token checked before branching on it: a caller that cancelled during the read gets the cancellation,
			// never a "no digest" that looks like a gate decision.
			var access = await _workforcePro.GetAccessAsync(departmentId);
			cancellationToken.ThrowIfCancellationRequested();
			if (access?.Offered != true) return null;
			// Workforce.ShiftLog off: a draft read computes nothing new from module data (fresh, fail closed). Finalize still freezes the window's
			// references and counts: it is the record's one-time write, and an empty freeze would lose a log finalized from Records while the
			// module was hidden (the stored value is what a finalized record shows either way).
			if (!freezing)
			{
				var moduleOn = await GateAsync(async () => (await _flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforceShiftLog, departmentId))?.IsEnabled == true);
				cancellationToken.ThrowIfCancellationRequested();
				if (!moduleOn) return null;
			}
			var link = (await _rows.ListAsync<ShiftLogLink>(departmentId, new { RecordId = recordId }, 0, 1))?.FirstOrDefault();
			if (link == null) return null;
			return ShiftLogDigest.Serialize(await ComputeAsync(link, digestKind, cancellationToken));
		}

		// ---------------------------------------------------------------- compute

		private sealed class Context
		{
			public ShiftLogLink Link { get; init; }
			public DateTime Start => Link.WindowStartUtc;
			public DateTime End => Link.WindowEndUtc;
			public HashSet<int> UnitIds { get; init; } = new HashSet<int>();
			/// <summary>False when the group's units could not be read: a source scoped by them is unavailable, never a zero (an empty group is not a failed read).</summary>
			public bool UnitsKnown { get; set; } = true;
			public HashSet<string> Crew { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			/// <summary>The SM3 crew label of a Crew-anchored log (its tasks for that crew and the on-duty crew are the crew's too); null otherwise.</summary>
			public string CrewLabel { get; set; }
			public CancellationToken Cancellation { get; init; }
		}

		/// <summary>A read stopped at its cap with more rows behind it: the source is unavailable rather than a short count.</summary>
		private sealed class SourceTruncatedException : Exception
		{
			public SourceTruncatedException(string what) : base(what + " exceeded the digest's read cap.") { }
		}

		public async Task<ShiftLogDigest> ComputeAsync(ShiftLogLink link, string kind, CancellationToken cancellationToken = default)
		{
			if (link == null) throw new ArgumentNullException(nameof(link));
			// A cancelled caller gets the cancellation, never a digest of "unavailable" sections (between sources too).
			cancellationToken.ThrowIfCancellationRequested();
			var digest = new ShiftLogDigest { Kind = kind, WindowStartUtc = link.WindowStartUtc, WindowEndUtc = link.WindowEndUtc, ComputedOn = Now };
			switch (kind)
			{
				case ShiftLogDigestKinds.Crew:
					digest.Sources.Add(Capped(ShiftLogDigestSources.Crew, link.RosterUserIds.Select(u => new ShiftLogDigestReference { Id = u, UserId = u })));
					return digest;
				case ShiftLogDigestKinds.HandoverSignoff:
					digest.Sources.Add(Capped(ShiftLogDigestSources.HandoverSignoff, link.HandoverSignedOn == null ? Enumerable.Empty<ShiftLogDigestReference>() : new[]
					{
						new ShiftLogDigestReference { Id = link.HandoverSignatureId?.ToString(CultureInfo.InvariantCulture), At = link.HandoverSignedOn, UserId = link.HandoverSignedByUserId }
					}));
					return digest;
				case ShiftLogDigestKinds.HandoverAcknowledgement:
					digest.Sources.Add(Capped(ShiftLogDigestSources.HandoverAcknowledgement, link.AcknowledgedOn == null ? Enumerable.Empty<ShiftLogDigestReference>() : new[]
					{
						new ShiftLogDigestReference { Id = link.Id, At = link.AcknowledgedOn, UserId = link.AcknowledgedByUserId }
					}));
					return digest;
			}

			var context = new Context { Link = link, Crew = new HashSet<string>(link.RosterUserIds, StringComparer.OrdinalIgnoreCase), Cancellation = cancellationToken };
			try
			{
				foreach (var unit in (await _units.GetAllUnitsForGroupAsync(link.GroupId)) ?? new List<Unit>())
					if (unit != null && unit.DepartmentId == link.DepartmentId && !unit.IsDeleted) context.UnitIds.Add(unit.UnitId);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
			catch (Exception ex)
			{
				context.UnitsKnown = false;
				context.UnitIds.Clear();
				Framework.Logging.LogException(ex, $"Shift log digest: units of group {link.GroupId} could not be read.");
			}
			context.CrewLabel = await CrewLabelAsync(link, cancellationToken);

			// Every source but training is scoped by the group's units too: with the unit lookup failed it would silently omit their part.
			Task<ShiftLogDigestSource> Scoped(string key, Func<Task<IEnumerable<ShiftLogDigestReference>>> read) =>
				context.UnitsKnown ? SourceAsync(key, read, cancellationToken) : Task.FromResult(Unavailable(key));

			if (kind == ShiftLogDigestKinds.OpenTasks)
			{
				var tasksOn = await TasksOnAsync(link.DepartmentId);
				cancellationToken.ThrowIfCancellationRequested();
				if (tasksOn)
					digest.Sources.Add(await Scoped(ShiftLogDigestSources.TasksOpen, () => OpenTasksAsync(context)));
				cancellationToken.ThrowIfCancellationRequested();
				return digest;
			}
			if (kind != ShiftLogDigestKinds.Activity) return digest;

			digest.Sources.Add(await Scoped(ShiftLogDigestSources.Calls, () => CallsAsync(context)));
			cancellationToken.ThrowIfCancellationRequested();
			var statuses = await UnitStatusesAsync(context);
			digest.Sources.Add(statuses.Changes);
			digest.Sources.Add(statuses.OutOfService);
			cancellationToken.ThrowIfCancellationRequested();
			if (await GateAsync(() => _readiness.CanUseChecklistsAsync(link.DepartmentId)))
			{
				var checks = await ChecklistsAsync(context);
				digest.Sources.Add(checks.Done);
				digest.Sources.Add(checks.Missed);
			}
			cancellationToken.ThrowIfCancellationRequested();
			if (await TasksOnAsync(link.DepartmentId))
			{
				digest.Sources.Add(await Scoped(ShiftLogDigestSources.TasksDone, () => TasksDoneAsync(context)));
				digest.Sources.Add(await Scoped(ShiftLogDigestSources.TasksOverdue, () => TasksOverdueAsync(context)));
			}
			cancellationToken.ThrowIfCancellationRequested();
			if (await GateAsync(() => _lms.IsFlagEnabledAsync(link.DepartmentId)))
				digest.Sources.Add(await SourceAsync(ShiftLogDigestSources.TrainingSessions, () => TrainingAsync(context), cancellationToken));
			cancellationToken.ThrowIfCancellationRequested();
			digest.Sources.Add(await Scoped(ShiftLogDigestSources.InventoryUsage, () => InventoryAsync(context)));
			cancellationToken.ThrowIfCancellationRequested();
			// Work orders are Readiness Pro (maintenance): only with the add-on at compute time.
			if (await GateAsync(() => _readiness.CanUseMaintenanceAsync(link.DepartmentId)))
			{
				var orders = await WorkOrdersAsync(context);
				digest.Sources.Add(orders.Opened);
				digest.Sources.Add(orders.Closed);
			}
			cancellationToken.ThrowIfCancellationRequested();
			// Fire watches and impairments are Readiness Pro with Readiness.FireWatch on: only with both at compute time.
			if (_fireProtection != null && await GateAsync(() => _readiness.CanUseFireProtectionAsync(link.DepartmentId)))
			{
				var fire = await FireProtectionAsync(context);
				digest.Sources.Add(fire.Watches);
				digest.Sources.Add(fire.Impairments);
			}
			cancellationToken.ThrowIfCancellationRequested();
			return digest;
		}

		/// <summary>A module gate read at compute time; a failing gate reads as off (the source is left out, as when the module is off).</summary>
		private static async Task<bool> GateAsync(Func<Task<bool>> gate)
		{
			try { return await gate(); }
			catch (Exception ex) { Framework.Logging.LogException(ex, "Shift log digest: a module gate could not be read."); return false; }
		}

		private Task<bool> TasksOnAsync(int departmentId) => GateAsync(async () => (await _flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTasks, departmentId))?.IsEnabled == true);

		private static ShiftLogDigestSource Capped(string key, IEnumerable<ShiftLogDigestReference> references)
		{
			var list = (references ?? Enumerable.Empty<ShiftLogDigestReference>()).Where(r => r != null && !string.IsNullOrWhiteSpace(r.Id))
				.GroupBy(r => (r.Id, r.ParentId)).Select(g => g.First())
				.OrderBy(r => r.At ?? DateTime.MaxValue).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
			return new ShiftLogDigestSource { Key = key, Count = list.Count, References = list.Take(ShiftLogDigest.MaxReferencesPerSource).ToList() };
		}

		private static ShiftLogDigestSource Unavailable(string key) => new ShiftLogDigestSource { Key = key, Unavailable = true };

		private static async Task<ShiftLogDigestSource> SourceAsync(string key, Func<Task<IEnumerable<ShiftLogDigestReference>>> read, CancellationToken cancellationToken)
		{
			try { return Capped(key, await read()); }
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
			catch (SourceTruncatedException ex)
			{
				Framework.Logging.LogInfo($"Shift log digest: source {key} is unavailable ({ex.Message})");
				return Unavailable(key);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Shift log digest: source {key} is unavailable.");
				return Unavailable(key);
			}
		}

		private async Task<IEnumerable<ShiftLogDigestReference>> CallsAsync(Context context)
		{
			// The department's calls of the window come back with their dispatches already loaded (CallsService), so the group and unit match
			// runs over every one of them: a cap before the match could report zero while the next call was the group's.
			var calls = ((await _calls.GetAllCallsByDepartmentDateRangeAsync(context.Link.DepartmentId, context.Start, context.End)) ?? new List<Call>())
				.Where(c => c != null && c.DepartmentId == context.Link.DepartmentId && !c.IsDeleted && InWindow(c.LoggedOn, context.Start, context.End)).ToList();
			var references = new List<ShiftLogDigestReference>();
			foreach (var call in calls)
			{
				context.Cancellation.ThrowIfCancellationRequested();
				var full = call.UnitDispatches == null && call.GroupDispatches == null
					? await _calls.PopulateCallData(call, false, false, false, true, true, false, false, false, false) ?? call
					: call;
				var forGroup = (full.GroupDispatches ?? new List<CallDispatchGroup>()).Any(d => d != null && d.DepartmentGroupId == context.Link.GroupId)
					|| (full.UnitDispatches ?? new List<CallDispatchUnit>()).Any(d => d != null && context.UnitIds.Contains(d.UnitId));
				if (forGroup) references.Add(new ShiftLogDigestReference { Id = Text(call.CallId), At = call.LoggedOn });
			}
			return references;
		}

		private async Task<(ShiftLogDigestSource Changes, ShiftLogDigestSource OutOfService)> UnitStatusesAsync(Context context)
		{
			// Without the group's units there is nothing to count from: unavailable, not "no changes" and "none out of service".
			if (!context.UnitsKnown) return (Unavailable(ShiftLogDigestSources.UnitStatusChanges), Unavailable(ShiftLogDigestSources.UnitsOutOfService));
			try
			{
				var changes = new List<ShiftLogDigestReference>();
				var outOfService = new List<ShiftLogDigestReference>();
				foreach (var unitId in context.UnitIds.OrderBy(u => u))
				{
					context.Cancellation.ThrowIfCancellationRequested();
					var states = ((await _unitStates.GetAllStatesForUnitInDateRangeAsync(unitId, context.Start, context.End)) ?? new List<UnitState>())
						.Where(s => s != null && s.UnitId == unitId && InWindow(s.Timestamp, context.Start, context.End)).OrderBy(s => s.Timestamp).ToList();
					changes.AddRange(states.Select(s => new ShiftLogDigestReference { Id = Text(s.UnitStateId), ParentId = Text(unitId), At = s.Timestamp }));
					var down = states.FirstOrDefault(s => s.State == (int)UnitStateTypes.OutOfService);
					if (down != null) outOfService.Add(new ShiftLogDigestReference { Id = Text(unitId), At = down.Timestamp });
				}
				return (Capped(ShiftLogDigestSources.UnitStatusChanges, changes), Capped(ShiftLogDigestSources.UnitsOutOfService, outOfService));
			}
			catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested) { throw; }
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Shift log digest: unit statuses are unavailable.");
				return (Unavailable(ShiftLogDigestSources.UnitStatusChanges), Unavailable(ShiftLogDigestSources.UnitsOutOfService));
			}
		}

		/// <summary>The group's checklist targets: the group (station) itself, its units and the crew.</summary>
		private static bool IsGroupTarget(Context context, int targetType, string targetId)
		{
			if (string.IsNullOrWhiteSpace(targetId)) return false;
			switch ((ChecklistTargetType)targetType)
			{
				case ChecklistTargetType.Group: return targetId == Text(context.Link.GroupId);
				case ChecklistTargetType.Unit: return int.TryParse(targetId, NumberStyles.None, CultureInfo.InvariantCulture, out var unitId) && context.UnitIds.Contains(unitId);
				case ChecklistTargetType.Personnel: return context.Crew.Contains(targetId);
				default: return false;
			}
		}

		private async Task<(ShiftLogDigestSource Done, ShiftLogDigestSource Missed)> ChecklistsAsync(Context context)
		{
			// Unit checks are part of the group's targets: unknown units would drop them silently.
			if (!context.UnitsKnown) return (Unavailable(ShiftLogDigestSources.ChecklistsDone), Unavailable(ShiftLogDigestSources.ChecklistsMissed));
			try
			{
				// The department's occurrences of the window, matched to the group's targets afterwards; a scan that stops at its cap with more
				// pages behind it reports the sources unavailable instead of a short count.
				var occurrences = new List<ChecklistOccurrence>();
				var exhausted = false;
				for (var skip = 0; skip < DepartmentScanCap; skip += OccurrencePage)
				{
					context.Cancellation.ThrowIfCancellationRequested();
					var page = (await _checklists.ReportOccurrencesAsync(context.Link.DepartmentId, context.Start, context.End, skip, context.Cancellation)) ?? new List<ChecklistOccurrence>();
					occurrences.AddRange(page);
					if (page.Count < OccurrencePage) { exhausted = true; break; }
				}
				// Every page full up to the cap: exactly the cap's rows is a complete scan, so one more page decides it (empty: complete; any row: more
				// than the scan reads, unavailable).
				if (!exhausted)
				{
					context.Cancellation.ThrowIfCancellationRequested();
					var beyond = await _checklists.ReportOccurrencesAsync(context.Link.DepartmentId, context.Start, context.End, DepartmentScanCap, context.Cancellation);
					if (beyond != null && beyond.Count > 0) throw new SourceTruncatedException("Checklist occurrences");
				}
				var mine = occurrences.Where(o => o != null && o.DepartmentId == context.Link.DepartmentId && IsGroupTarget(context, o.TargetType, o.TargetId)).ToList();
				var done = mine.Where(o => o.State == (int)ChecklistOccurrenceState.Submitted)
					.Select(o => new ShiftLogDigestReference { Id = o.Id, ParentId = o.CompletionId, At = o.PeriodStartUtc ?? o.CreatedOn });
				var missed = mine.Where(o => o.State == (int)ChecklistOccurrenceState.Missed)
					.Select(o => new ShiftLogDigestReference { Id = o.Id, At = o.MissedOn ?? o.WindowEndUtc ?? o.PeriodStartUtc });
				return (Capped(ShiftLogDigestSources.ChecklistsDone, done), Capped(ShiftLogDigestSources.ChecklistsMissed, missed));
			}
			catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested) { throw; }
			catch (SourceTruncatedException ex)
			{
				Framework.Logging.LogInfo("Shift log digest: checklists are unavailable (" + ex.Message + ")");
				return (Unavailable(ShiftLogDigestSources.ChecklistsDone), Unavailable(ShiftLogDigestSources.ChecklistsMissed));
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Shift log digest: checklists are unavailable.");
				return (Unavailable(ShiftLogDigestSources.ChecklistsDone), Unavailable(ShiftLogDigestSources.ChecklistsMissed));
			}
		}

		/// <summary>The crew's task audiences: each crew member, the group and its units.</summary>
		private static List<(int Kind, string Id)> Audiences(Context context)
		{
			var audiences = context.Crew.Select(u => ((int)DepartmentTaskAudienceKinds.Person, u)).ToList();
			audiences.Add(((int)DepartmentTaskAudienceKinds.Group, Text(context.Link.GroupId)));
			audiences.AddRange(context.UnitIds.Select(u => ((int)DepartmentTaskAudienceKinds.Unit, Text(u))));
			if (!string.IsNullOrWhiteSpace(context.CrewLabel))
			{
				audiences.Add(((int)DepartmentTaskAudienceKinds.Crew, context.CrewLabel));
				audiences.Add(((int)DepartmentTaskAudienceKinds.OnDutyCrew, DepartmentTaskAudiences.AnyCrew));
			}
			return audiences;
		}

		/// <summary>The crew's tasks for one source: the crew's audiences, then each crew member's claims, every filter applied in the store before
		/// the count. A read whose match is larger than <see cref="SourceCap"/> makes the source unavailable rather than a short count.</summary>
		private async Task<List<DepartmentTask>> CrewTasksAsync(Context context, IReadOnlyCollection<int> states, DateTime? dueBefore, DateTime? completedFrom = null,
			DateTime? completedBefore = null)
		{
			async Task<List<DepartmentTask>> Read(DepartmentTaskRowQuery query)
			{
				query.States = states; query.DueBefore = dueBefore; query.CompletedFrom = completedFrom; query.CompletedBefore = completedBefore;
				var (items, total) = await _rows.QueryTasksAsync(context.Link.DepartmentId, query, 0, SourceCap, context.Cancellation);
				if (total > SourceCap) throw new SourceTruncatedException("Crew tasks");
				return items ?? new List<DepartmentTask>();
			}
			var tasks = await Read(new DepartmentTaskRowQuery { Audiences = Audiences(context) });
			// Shared tasks a crew member claimed are the crew's too.
			foreach (var member in context.Crew)
				tasks.AddRange(await Read(new DepartmentTaskRowQuery { ClaimedBy = member }));
			return tasks.Where(t => t != null && t.DepartmentId == context.Link.DepartmentId).GroupBy(t => t.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
		}

		/// <summary>Crew tasks completed in the window: the window is a store filter, so earlier completions never fill the read.</summary>
		private async Task<IEnumerable<ShiftLogDigestReference>> TasksDoneAsync(Context context) =>
			(await CrewTasksAsync(context, DoneStates, null, context.Start, context.End)).Where(t => InWindow(t.CompletedOn, context.Start, context.End))
				.Select(t => new ShiftLogDigestReference { Id = t.Id, At = t.CompletedOn, UserId = t.CompletedByUserId });

		/// <summary>Open crew tasks already due at the window's end (or now, while the window runs).</summary>
		private async Task<IEnumerable<ShiftLogDigestReference>> TasksOverdueAsync(Context context)
		{
			var cutoff = Now < context.End ? Now : context.End;
			return (await CrewTasksAsync(context, OpenWork, cutoff)).Where(t => t.DueOn.HasValue && t.DueOn.Value <= cutoff)
				.Select(t => new ShiftLogDigestReference { Id = t.Id, At = t.DueOn });
		}

		private async Task<IEnumerable<ShiftLogDigestReference>> OpenTasksAsync(Context context) =>
			(await CrewTasksAsync(context, OpenWork, null)).Select(t => new ShiftLogDigestReference { Id = t.Id, At = t.DueOn });

		private async Task<IEnumerable<ShiftLogDigestReference>> TrainingAsync(Context context)
		{
			if (context.Crew.Count == 0 || _training == null) return Enumerable.Empty<ShiftLogDigestReference>();
			// One match past the cap: the source returns at most what it is asked for, so asking for the cap alone would report the cap as the count
			// of a crew with more sessions. Exactly the cap's sessions is complete; more is unavailable, never a short count.
			var sessions = (await _training.Value.SessionsForCrewAsync(context.Link.DepartmentId, context.Start, context.End, context.Crew.ToList(), SourceCap + 1, context.Cancellation))
				?? new List<ShiftLogDigestReference>();
			if (sessions.Count > SourceCap) throw new SourceTruncatedException("Training sessions");
			return sessions;
		}

		// Every matching transaction is counted (the references are capped by Capped; the count is the true count).
		private async Task<IEnumerable<ShiftLogDigestReference>> InventoryAsync(Context context) =>
			((await _inventory.GetAllTransactionsForDepartmentAsync(context.Link.DepartmentId)) ?? new List<Inventory>())
				.Where(i => i != null && i.DepartmentId == context.Link.DepartmentId && i.Amount < 0 && InWindow(i.TimeStamp, context.Start, context.End)
					&& (i.GroupId == context.Link.GroupId || i.UnitId.HasValue && context.UnitIds.Contains(i.UnitId.Value)))
				.Select(i => new ShiftLogDigestReference { Id = Text(i.InventoryId), ParentId = i.UnitId.HasValue ? Text(i.UnitId.Value) : null, At = i.TimeStamp }).ToList();

		/// <summary>The crew label of a Crew-anchored log; null for other anchors, a missing anchor or a failed read (the crew's tasks then come
		/// from its members, group and units only).</summary>
		private async Task<string> CrewLabelAsync(ShiftLogLink link, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(link.AnchorId)) return null;
			try
			{
				var anchor = await _rows.GetAsync<ShiftLogAnchor>(link.DepartmentId, link.AnchorId);
				return anchor != null && anchor.DepartmentId == link.DepartmentId && anchor.Kind == (int)ShiftLogAnchorKinds.Crew && !string.IsNullOrWhiteSpace(anchor.Crew) ? anchor.Crew : null;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Shift log digest: the anchor of log {link.Id} could not be read.");
				return null;
			}
		}

		/// <summary>
		/// Fire watches and impairments for the window (2026-12-07): references and times only. A watch is the group's when it names no lead group
		/// or names this one, or when a crew member held it during the window; impairments are site-wide (a system out of service concerns every
		/// crew on duty). One read for both; a failure makes both unavailable.
		/// </summary>
		private async Task<(ShiftLogDigestSource Watches, ShiftLogDigestSource Impairments)> FireProtectionAsync(Context context)
		{
			FireProtectionActivity activity;
			try { activity = await _fireProtection.Value.ActivityAsync(context.Link.DepartmentId, context.Start, context.End) ?? new FireProtectionActivity(); }
			catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested) { throw; }
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Shift log digest: fire protection is unavailable.");
				return (Unavailable(ShiftLogDigestSources.FireWatches), Unavailable(ShiftLogDigestSources.Impairments));
			}
			var watches = (activity.Watches ?? new List<FireWatchActivity>()).Where(w => w != null
				&& (!w.LeadGroupId.HasValue || w.LeadGroupId.Value == context.Link.GroupId || (w.WatcherUserIds ?? new List<string>()).Any(context.Crew.Contains)))
				.Select(w => new ShiftLogDigestReference { Id = w.Id, At = w.StartedOn });
			var impairments = (activity.Impairments ?? new List<FireImpairmentActivity>()).Where(i => i != null)
				.Select(i => new ShiftLogDigestReference { Id = i.Id, At = i.StartedOn });
			return (Capped(ShiftLogDigestSources.FireWatches, watches), Capped(ShiftLogDigestSources.Impairments, impairments));
		}

		private async Task<(ShiftLogDigestSource Opened, ShiftLogDigestSource Closed)> WorkOrdersAsync(Context context)
		{
			if (!context.UnitsKnown) return (Unavailable(ShiftLogDigestSources.WorkOrdersOpened), Unavailable(ShiftLogDigestSources.WorkOrdersClosed));
			return (await SourceAsync(ShiftLogDigestSources.WorkOrdersOpened, () => WorkOrdersOpenedAsync(context), context.Cancellation),
				await SourceAsync(ShiftLogDigestSources.WorkOrdersClosed, () => WorkOrdersClosedAsync(context), context.Cancellation));
		}

		private async Task<IEnumerable<ShiftLogDigestReference>> WorkOrdersOpenedAsync(Context context)
		{
			// The work-order reads require a non-empty UserId even for an All scope (WorkOrderRepository/ReportScope refuse otherwise).
			// The digest is a department-level reference list; each line opens under the viewer's own work-order permission.
			var scope = new WorkOrderReadScope { All = true, UserId = DigestReaderUserId };
			var opened = new Dictionary<string, WorkOrder>(StringComparer.Ordinal);
			var queries = new List<WorkOrderReportQuery> { new WorkOrderReportQuery { FromUtc = context.Start, UntilUtc = context.End, GroupId = context.Link.GroupId } };
			queries.AddRange(context.UnitIds.Select(u => new WorkOrderReportQuery { FromUtc = context.Start, UntilUtc = context.End, UnitId = u }));
			foreach (var query in queries)
			{
				var exhausted = false;
				for (var page = 0; page < SourceCap / WorkOrderPage; page++)
				{
					context.Cancellation.ThrowIfCancellationRequested();
					var rows = (await _workOrders.ReportOrdersAsync(context.Link.DepartmentId, scope, query, WorkOrderPage)) ?? new List<WorkOrder>();
					foreach (var row in rows.Where(r => r != null && r.DepartmentId == context.Link.DepartmentId)) opened[row.Id] = row;
					if (rows.Count < WorkOrderPage) { exhausted = true; break; }
					query.AfterId = rows[rows.Count - 1].Id;
				}
				// Created in the window, oldest first: every page full up to the cap is exactly the cap's orders or more. One row after the last
				// page decides it (none: the scan read them all; one: more than the cap, unavailable).
				if (!exhausted)
				{
					context.Cancellation.ThrowIfCancellationRequested();
					var beyond = await _workOrders.ReportOrdersAsync(context.Link.DepartmentId, scope, query, 1);
					if (beyond != null && beyond.Count > 0) throw new SourceTruncatedException("Work orders opened");
				}
			}
			return opened.Values.Select(o => new ShiftLogDigestReference { Id = o.Id, At = o.CreatedOn }).ToList();
		}

		/// <summary>
		/// Work orders of the group or its units closed in the window, read by closing time (IShiftLogRepository): the work-order list is in number
		/// order, so a page of newer orders closed before the window says nothing about an older order closed inside it. The count is the true
		/// count; the references are the earliest closures.
		/// </summary>
		private async Task<IEnumerable<ShiftLogDigestReference>> WorkOrdersClosedAsync(Context context)
		{
			context.Cancellation.ThrowIfCancellationRequested();
			var (rows, truncated) = await _store.ClosedWorkOrdersAsync(context.Link.DepartmentId, context.Link.GroupId, context.UnitIds.ToList(), context.Start, context.End, SourceCap,
				context.Cancellation);
			context.Cancellation.ThrowIfCancellationRequested();
			if (truncated) throw new SourceTruncatedException("Work orders closed");
			return (rows ?? new List<WorkOrder>()).Where(r => r != null && r.DepartmentId == context.Link.DepartmentId && InWindow(r.ClosedOn, context.Start, context.End))
				.Select(o => new ShiftLogDigestReference { Id = o.Id, At = o.ClosedOn }).ToList();
		}

		// ---------------------------------------------------------------- view

		/// <summary>The live item's page for a reference (opens under that module's own permission).</summary>
		public static string PathFor(string source, ShiftLogDigestReference reference)
		{
			if (reference == null || string.IsNullOrWhiteSpace(reference.Id)) return null;
			var id = Uri.EscapeDataString(reference.Id);
			switch (source)
			{
				case ShiftLogDigestSources.Calls: return "/User/Dispatch/ViewCall?callId=" + id;
				case ShiftLogDigestSources.UnitStatusChanges: return string.IsNullOrWhiteSpace(reference.ParentId) ? null : "/User/Units/ViewEvents?unitId=" + Uri.EscapeDataString(reference.ParentId);
				case ShiftLogDigestSources.UnitsOutOfService: return "/User/Units/ViewEvents?unitId=" + id;
				case ShiftLogDigestSources.ChecklistsDone:
				case ShiftLogDigestSources.ChecklistsMissed: return "/User/ChecklistsScheduling/Occurrence/" + id;
				case ShiftLogDigestSources.TasksDone:
				case ShiftLogDigestSources.TasksOverdue:
				case ShiftLogDigestSources.TasksOpen: return "/User/Tasks/View/" + id;
				case ShiftLogDigestSources.TrainingSessions: return "/User/LmsClasses/Session/" + id;
				// The transaction itself (InventoryController.ViewEntry resolves the legacy id under the inventory read policy), not the module index.
				case ShiftLogDigestSources.InventoryUsage: return "/User/Inventory/ViewEntry?inventoryId=" + id;
				case ShiftLogDigestSources.WorkOrdersOpened:
				case ShiftLogDigestSources.WorkOrdersClosed: return "/User/WorkOrders/Detail/" + id;
				case ShiftLogDigestSources.FireWatches: return "/User/FireProtection/Watch/" + id;
				case ShiftLogDigestSources.Impairments: return "/User/FireProtection/Impairment/" + id;
				default: return null;
			}
		}

		public async Task<ShiftLogDigestView> ViewAsync(int departmentId, string recordId, ShiftLogDigest digest, bool frozen, DepartmentTaskActor viewer = null)
		{
			var view = new ShiftLogDigestView { RecordId = recordId, Frozen = frozen };
			if (digest == null) return view;
			var json = ShiftLogDigest.Serialize(digest);
			view.Kind = digest.Kind; view.WindowStartUtc = digest.WindowStartUtc; view.WindowEndUtc = digest.WindowEndUtc; view.ComputedOn = digest.ComputedOn;
			view.Fingerprint = ShiftLogDigest.Fingerprint(json);

			var labels = await LabelsAsync(departmentId, digest, viewer);
			foreach (var source in digest.Sources ?? new List<ShiftLogDigestSource>())
			{
				var section = new ShiftLogDigestSection { Source = source.Key, Count = source.Count, Unavailable = source.Unavailable };
				foreach (var reference in (source.References ?? new List<ShiftLogDigestReference>()).Take(ViewLinesPerSection))
				{
					labels.TryGetValue(source.Key + "|" + reference.Id, out var label);
					if (label == null && !string.IsNullOrWhiteSpace(reference.ParentId)) labels.TryGetValue("unit|" + reference.ParentId, out label);
					section.Lines.Add(new ShiftLogDigestLine
					{
						Source = source.Key, Id = reference.Id, Time = reference.At, UserId = reference.UserId, Path = PathFor(source.Key, reference),
						Label = label ?? (reference.UserId != null && labels.TryGetValue("user|" + reference.UserId, out var name) ? name : reference.Id)
					});
				}
				view.Sections.Add(section);
			}
			return view;
		}

		/// <summary>
		/// Live labels for a page (never stored): call numbers, unit names, task numbers and titles, work order numbers, member names. A task's
		/// number and title show only for a task the viewer may read under the Tasks read policy (its audience, claimer, creator or completer, or
		/// Manage tasks in scope): the shift log's audience (crew, group, next crew, managers) is wider, so any other task line keeps its id only.
		/// </summary>
		private async Task<Dictionary<string, string>> LabelsAsync(int departmentId, ShiftLogDigest digest, DepartmentTaskActor viewer)
		{
			var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			IEnumerable<ShiftLogDigestReference> Of(params string[] keys) => (digest.Sources ?? new List<ShiftLogDigestSource>())
				.Where(s => keys.Contains(s.Key)).SelectMany(s => (s.References ?? new List<ShiftLogDigestReference>()).Take(ViewLinesPerSection));
			// Labels are a convenience; the ids and links still show. Each kind of label is read on its own, so one module's failing lookup (a
			// checklist occurrence, say) never leaves the other sections with raw ids.
			async Task Part(string what, Func<Task> read)
			{
				try { await read(); }
				catch (Exception ex) { Framework.Logging.LogException(ex, $"Shift log digest: {what} labels could not be read."); }
			}

			Dictionary<string, string> unitNames = null;
			async Task<Dictionary<string, string>> UnitNamesAsync() => unitNames ??= ((await _units.GetUnitsForDepartmentAsync(departmentId)) ?? new List<Unit>())
				.Where(u => u != null).GroupBy(u => Text(u.UnitId)).ToDictionary(g => g.Key, g => g.First().Name);

			if (Of(ShiftLogDigestSources.UnitStatusChanges, ShiftLogDigestSources.UnitsOutOfService, ShiftLogDigestSources.InventoryUsage).Any())
				await Part("unit", async () =>
				{
					foreach (var unit in await UnitNamesAsync()) { labels["unit|" + unit.Key] = unit.Value; labels[ShiftLogDigestSources.UnitsOutOfService + "|" + unit.Key] = unit.Value; }
				});

			await Part("call", async () =>
			{
				foreach (var reference in Of(ShiftLogDigestSources.Calls))
					if (int.TryParse(reference.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var callId))
					{
						var call = await _calls.GetCallByIdAsync(callId);
						if (call != null && call.DepartmentId == departmentId) labels[ShiftLogDigestSources.Calls + "|" + reference.Id] = string.IsNullOrWhiteSpace(call.Number) ? reference.Id : call.Number;
					}
			});

			var taskKeys = new[] { ShiftLogDigestSources.TasksDone, ShiftLogDigestSources.TasksOverdue, ShiftLogDigestSources.TasksOpen };
			var taskIds = Of(taskKeys).Select(r => r.Id).Distinct(StringComparer.Ordinal).ToList();
			if (taskIds.Count > 0 && viewer != null && viewer.DepartmentId == departmentId && _tasks != null)
				await Part("task", async () =>
				{
					// Read as the viewer through the Tasks gate (Workforce.Tasks off or not a member: nothing comes back, the lines keep their ids).
					var visible = await _tasks.Value.GetTasksByIdAsync(viewer, taskIds);
					foreach (var task in visible?.Items ?? new List<DepartmentTaskSummary>())
						if (task != null && !string.IsNullOrWhiteSpace(task.Id))
							foreach (var key in taskKeys) labels[key + "|" + task.Id] = string.Join(" ", new[] { task.DisplayNumber, task.Title }.Where(s => !string.IsNullOrWhiteSpace(s)));
				});

			// Checklist runs: the checklist's name (configuration, never protected) and, for a unit check, the unit's name.
			var checkKeys = new[] { ShiftLogDigestSources.ChecklistsDone, ShiftLogDigestSources.ChecklistsMissed };
			if (Of(checkKeys).Any())
				await Part("checklist", async () =>
				{
					var formNames = new Dictionary<string, string>(StringComparer.Ordinal);
					foreach (var key in checkKeys)
						foreach (var reference in (digest.Sources ?? new List<ShiftLogDigestSource>()).Where(s => s.Key == key)
							.SelectMany(s => (s.References ?? new List<ShiftLogDigestReference>()).Take(ViewLinesPerSection)))
						{
							var occurrence = await _checklists.GetAsync<ChecklistOccurrence>(departmentId, reference.Id);
							if (occurrence == null || occurrence.DepartmentId != departmentId || string.IsNullOrWhiteSpace(occurrence.VersionId)) continue;
							if (!formNames.TryGetValue(occurrence.VersionId, out var formName))
							{
								var version = await _checklists.GetAsync<ChecklistDefinitionVersion>(departmentId, occurrence.VersionId);
								try { formName = version == null ? null : Newtonsoft.Json.JsonConvert.DeserializeObject<ChecklistForm>(version.Content ?? "{}")?.Name; }
								catch (Newtonsoft.Json.JsonException) { formName = null; }
								formNames[occurrence.VersionId] = formName;
							}
							if (string.IsNullOrWhiteSpace(formName)) continue;
							string target = null;
							if (occurrence.TargetType == (int)ChecklistTargetType.Unit)
							{
								// The unit's name when it can be read; the checklist's name stands alone otherwise.
								try { target = (await UnitNamesAsync()).TryGetValue(occurrence.TargetId ?? "", out var unit) ? unit : null; }
								catch (Exception ex) { Framework.Logging.LogException(ex, "Shift log digest: unit labels could not be read."); }
							}
							labels[key + "|" + reference.Id] = string.IsNullOrWhiteSpace(target) ? formName : formName + " — " + target;
						}
				});

			var watchIds = Of(ShiftLogDigestSources.FireWatches).Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			var impairmentIds = Of(ShiftLogDigestSources.Impairments).Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if ((watchIds.Count > 0 || impairmentIds.Count > 0) && viewer != null && viewer.DepartmentId == departmentId && _fireProtection != null)
				await Part("fire protection", async () =>
				{
					// Read as the viewer through the fire-protection read gate (module off or not a member: the lines keep their ids).
					var found = await _fireProtection.Value.ReferenceLabelsAsync(new FireProtectionActor { DepartmentId = viewer.DepartmentId, UserId = viewer.UserId }, watchIds, impairmentIds)
						?? new Dictionary<string, string>();
					foreach (var id in watchIds) if (found.TryGetValue(id, out var label)) labels[ShiftLogDigestSources.FireWatches + "|" + id] = label;
					foreach (var id in impairmentIds) if (found.TryGetValue(id, out var label)) labels[ShiftLogDigestSources.Impairments + "|" + id] = label;
				});

			await Part("work order", async () =>
			{
				foreach (var reference in Of(ShiftLogDigestSources.WorkOrdersOpened, ShiftLogDigestSources.WorkOrdersClosed).GroupBy(r => r.Id).Select(g => g.First()))
				{
					var order = await _workOrders.GetAsync<WorkOrder>(departmentId, reference.Id, false);
					if (order != null && order.DepartmentId == departmentId)
					{
						labels[ShiftLogDigestSources.WorkOrdersOpened + "|" + order.Id] = order.DisplayNumber;
						labels[ShiftLogDigestSources.WorkOrdersClosed + "|" + order.Id] = order.DisplayNumber;
					}
				}
			});

			if ((digest.Sources ?? new List<ShiftLogDigestSource>()).Any(s => (s.References ?? new List<ShiftLogDigestReference>()).Any(r => r.UserId != null)))
				await Part("member", async () =>
				{
					foreach (var person in (await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId)) ?? new List<PersonName>())
						if (person != null && !string.IsNullOrWhiteSpace(person.UserId)) labels["user|" + person.UserId] = person.Name;
				});
			return labels;
		}
	}
}
