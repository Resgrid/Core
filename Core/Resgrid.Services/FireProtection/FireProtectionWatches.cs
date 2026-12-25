using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Helpers;
using Resgrid.Model.Readiness;
using Resgrid.Model.Rotations;

namespace Resgrid.Services
{
	/// <summary>G3 FW2: watch types, watches, watchers, rounds and the missed-round escalation ladder (worker 101).</summary>
	public sealed partial class FireProtectionService
	{
		public const int MaxCheckpoints = 50;
		public const int MaxWatchers = 20;

		// ---------------------------------------------------------------- watch types

		public async Task<List<FireWatchType>> WatchTypesAsync(FireProtectionActor actor, bool includeInactive)
		{
			await RequireReadAsync(actor);
			// Every type, not the oldest repository page: the edit action and the start form look a saved type up in this list.
			var rows = await ListAllAsync<FireWatchType>(actor.DepartmentId, new { IsDeleted = false });
			return rows.Where(t => includeInactive || t.IsActive).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		private static void ValidateType(FireWatchTypeInput input)
		{
			if (input == null || !Enum.IsDefined(input.Kind)) throw new FireProtectionException(400, "InvalidInput");
			if (input.MinimumMinutes < 0 || input.MinimumMinutes > 1440 || input.MonitoringMinutes < 0 || input.MonitoringMinutes > 1440
				|| input.RoundIntervalMinutes < 5 || input.RoundIntervalMinutes > 240 || input.GraceMinutes < 0 || input.GraceMinutes > 60
				|| input.StepMinutes < 1 || input.StepMinutes > 120)
				throw new FireProtectionException(400, "WatchTypeTimesInvalid");
			if (input.MinimumMinutes == 0 && input.MonitoringMinutes > 0) throw new FireProtectionException(400, "WatchTypeTimesInvalid");
		}

		public async Task<string> SaveWatchTypeAsync(FireProtectionActor actor, FireWatchTypeInput input)
		{
			ValidateType(input);
			var name = Text(input.Name, 200, true);
			await RequireWriteAsync(actor);
			await RequireManageAsync(actor);
			var supervisor = await MemberIdAsync(actor.DepartmentId, input.SupervisorUserId);
			var lead = await MemberIdAsync(actor.DepartmentId, input.LeadUserId);
			await RequireRoleAsync(actor.DepartmentId, input.SupervisorRoleId);
			await RequireGroupAsync(actor.DepartmentId, input.LeadGroupId);
			await RequireGroupAsync(actor.DepartmentId, input.PageGroupId);
			return await WriteAsync(actor.DepartmentId, async events =>
			{
				var now = Now;
				var created = string.IsNullOrWhiteSpace(input.Id);
				var row = created ? new FireWatchType { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId }
					: await _rows.GetAsync<FireWatchType>(actor.DepartmentId, input.Id) ?? throw new FireProtectionException(404, "WatchTypeNotFound");
				if (row.IsDeleted) throw new FireProtectionException(404, "WatchTypeNotFound");
				row.Name = name; row.Kind = (int)input.Kind; row.MinimumMinutes = input.MinimumMinutes; row.MonitoringMinutes = input.MinimumMinutes == 0 ? 0 : input.MonitoringMinutes;
				row.RoundIntervalMinutes = input.RoundIntervalMinutes; row.GraceMinutes = input.GraceMinutes; row.StepMinutes = input.StepMinutes;
				row.SupervisorUserId = supervisor; row.SupervisorRoleId = input.SupervisorRoleId; row.LeadUserId = lead; row.LeadGroupId = input.LeadGroupId;
				row.PageGroupId = input.PageGroupId; row.RequireScan = input.RequireScan; row.IsActive = input.IsActive; row.UpdatedOn = now;
				if (created) await _rows.InsertAsync(row); else await _rows.UpdateAsync(row);
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchTypeChanged, row.Id, new
				{
					Action = created ? "Created" : "Updated", row.Id, row.Name, row.Kind, row.MinimumMinutes, row.MonitoringMinutes, row.RoundIntervalMinutes, row.GraceMinutes,
					row.StepMinutes, row.SupervisorUserId, row.SupervisorRoleId, row.LeadUserId, row.LeadGroupId, row.PageGroupId, row.RequireScan, row.IsActive
				});
				return row.Id;
			});
		}

		public async Task<int> AddPresetWatchTypesAsync(FireProtectionActor actor)
		{
			await RequireWriteAsync(actor);
			await RequireManageAsync(actor);
			return await WriteAsync(actor.DepartmentId, async events =>
			{
				// Every existing type is compared (a matching preset past the first page would otherwise be added a second time).
				var existing = await ListAllAsync<FireWatchType>(actor.DepartmentId, new { IsDeleted = false });
				var added = 0; var now = Now;
				foreach (var preset in FireWatchPresets.All())
				{
					if (existing.Any(t => t.Kind == preset.Kind && StarterLists.Same(preset.Name, t.Name))) continue;
					preset.Name = StarterLists.Text(preset.Name);
					preset.Id = Guid.NewGuid().ToString("D"); preset.DepartmentId = actor.DepartmentId; preset.CreatedOn = now; preset.CreatedBy = actor.UserId; preset.UpdatedOn = now;
					await _rows.InsertAsync(preset);
					await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchTypeChanged, preset.Id, new { Action = "PresetAdded", preset.Id, preset.Name, preset.Kind });
					added++;
				}
				return added;
			});
		}

		// ---------------------------------------------------------------- reads

		private async Task<FireWatch> WatchRowAsync(int departmentId, string id) =>
			await _rows.GetAsync<FireWatch>(departmentId, id) ?? throw new FireProtectionException(404, "WatchNotFound");

		private async Task<List<FireWatchWatcher>> ActiveWatchersAsync(int departmentId, string watchId) =>
			await _rows.ListAsync<FireWatchWatcher>(departmentId, new { FireWatchId = watchId, EndedOn = (DateTime?)null });

		private async Task<List<FireWatchSummary>> WatchSummariesAsync(FireProtectionActor actor, List<FireWatch> watches)
		{
			var result = new List<FireWatchSummary>();
			if (watches.Count == 0) return result;
			var watchers = (await ListForAsync<FireWatchWatcher>(actor.DepartmentId, watches.Select(w => w.Id), ids => new { FireWatchId = ids, EndedOn = (DateTime?)null })).ToLookup(w => w.FireWatchId);
			var names = await NamesAsync(actor.DepartmentId, watchers.SelectMany(g => g).Select(w => w.UserId));
			var now = Now;
			foreach (var watch in watches)
			{
				var rows = watchers[watch.Id].ToList();
				result.Add(new FireWatchSummary
				{
					Watch = watch,
					Watchers = rows.Where(w => w.AcceptedOn.HasValue).Select(w => names.TryGetValue(w.UserId, out var n) && !string.IsNullOrEmpty(n) ? n : w.UserId).ToList(),
					// One overdue rule for the board, the detail and the counts (dashboard widget, ERT report).
					Overdue = IsOverdue(watch, now),
					Mine = rows.Any(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase)),
					PendingForMe = rows.Any(w => !w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase))
				});
			}
			return result;
		}

		public async Task<List<FireWatchSummary>> WatchesAsync(FireProtectionActor actor, bool includeClosed, int page = 0)
		{
			await RequireReadAsync(actor);
			if (page < 0 || page > MaxPage) throw new FireProtectionException(400, "InvalidInput");
			var rows = includeClosed
				? await _rows.ListAsync<FireWatch>(actor.DepartmentId, null, page * PageSize, PageSize + 1, true)
				: await _rows.ListAsync<FireWatch>(actor.DepartmentId, new { State = (int)FireWatchState.Active }, page * PageSize, PageSize + 1, true);
			return await WatchSummariesAsync(actor, rows);
		}

		public async Task<List<FireWatchSummary>> MyWatchesAsync(FireProtectionActor actor)
		{
			await RequireReadAsync(actor);
			var mine = await ListAllAsync<FireWatchWatcher>(actor.DepartmentId, new { UserId = actor.UserId, EndedOn = (DateTime?)null });
			var watches = new List<FireWatch>();
			foreach (var id in mine.Select(m => m.FireWatchId).Distinct())
			{
				var watch = await _rows.GetAsync<FireWatch>(actor.DepartmentId, id);
				if (watch?.State == (int)FireWatchState.Active) watches.Add(watch);
			}
			return await WatchSummariesAsync(actor, watches);
		}

		public async Task<FireWatchView> WatchAsync(FireProtectionActor actor, string id)
		{
			await RequireReadAsync(actor);
			var watch = await WatchRowAsync(actor.DepartmentId, id);
			var view = new FireWatchView
			{
				Watch = watch, CanManage = await CanManageAsync(actor),
				Type = string.IsNullOrWhiteSpace(watch.FireWatchTypeId) ? null : await _rows.GetAsync<FireWatchType>(actor.DepartmentId, watch.FireWatchTypeId),
				// The whole assignment history (the controls below come from its current rows), and every round and log entry: the evidence
				// exports are built from this view, so a long watch must not lose its latest rounds to a repository page.
				Watchers = await ListAllAsync<FireWatchWatcher>(actor.DepartmentId, new { FireWatchId = id }),
				Checkpoints = (await _rows.ListAsync<FireWatchCheckpoint>(actor.DepartmentId, new { FireWatchId = id, IsDeleted = false })).OrderBy(c => c.Sequence).ToList(),
				Rounds = (await ListAllAsync<FireWatchRound>(actor.DepartmentId, new { FireWatchId = id })).OrderByDescending(r => r.Sequence).ToList(),
				Events = await ListAllAsync<FireWatchEvent>(actor.DepartmentId, new { FireWatchId = id }, true)
			};
			var now = Now;
			var active = view.Watchers.Where(w => w.EndedOn == null).ToList();
			view.IsWatcher = active.Any(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase));
			view.HasPendingAssignment = active.Any(w => !w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase));
			view.CanRecord = watch.State == (int)FireWatchState.Active && (view.IsWatcher || view.CanManage);
			view.CanClose = (view.IsWatcher || view.CanManage) && FireWatchClock.CanClose(watch, now);
			view.Overdue = IsOverdue(watch, now);
			view.Names = await NamesAsync(actor.DepartmentId, view.Watchers.Select(w => w.UserId).Concat(view.Watchers.Select(w => w.HandoverFromUserId))
				.Concat(view.Rounds.Select(r => r.PerformedBy)).Concat(new[] { watch.OperatorUserId, watch.ClosedBy, watch.CreatedBy, watch.SupervisorUserId, watch.LeadUserId })
				.Concat(view.Events.Select(e => e.SubjectUserId)));
			foreach (var labelId in view.Checkpoints.Select(c => c.LabelId).Where(l => !string.IsNullOrWhiteSpace(l)).Distinct())
			{
				var label = await _rows.GetAsync<ReadinessLabel>(actor.DepartmentId, labelId);
				if (label != null) view.LabelCodes[labelId] = label.Code;
			}
			return view;
		}

		// ---------------------------------------------------------------- start, assign, accept, hand over

		public async Task<string> StartWatchAsync(FireProtectionActor actor, FireWatchStartInput input)
		{
			if (input == null || !Enum.IsDefined(input.Source) || string.IsNullOrWhiteSpace(input.FireWatchTypeId)) throw new FireProtectionException(400, "InvalidInput");
			if ((input.WatcherUserIds?.Count ?? 0) > MaxWatchers || (input.CheckpointLabelIds?.Count ?? 0) + (input.CheckpointNames?.Count ?? 0) > MaxCheckpoints) throw new FireProtectionException(400, "TooMany");
			var title = Text(input.Title, 200, true); var area = Text(input.Area, 500);
			var names = (input.CheckpointNames ?? new List<string>()).Select(n => Text(n, 200)).Where(n => n != null).ToList();
			await RequireWriteAsync(actor);
			await RequireManageAsync(actor);
			var id = Guid.TryParse(input.RequestId, out var requested) ? requested.ToString("D") : Guid.NewGuid().ToString("D");
			// A retried start whose first try committed (the reply was lost) returns that watch before the checks that only a new watch needs:
			// its type may have been deactivated, a watcher may have left, or its start time may have aged out of the window since.
			var committed = await _rows.GetAsync<FireWatch>(actor.DepartmentId, id);
			if (committed != null) return SameStart(committed, input);
			var type = await _rows.GetAsync<FireWatchType>(actor.DepartmentId, input.FireWatchTypeId);
			if (type == null || type.IsDeleted || !type.IsActive) throw new FireProtectionException(400, "WatchTypeNotFound");
			var operatorId = await MemberIdAsync(actor.DepartmentId, input.OperatorUserId);
			var watcherIds = new List<string>();
			foreach (var userId in (input.WatcherUserIds ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
				watcherIds.Add(await MemberIdAsync(actor.DepartmentId, userId));
			RmsPermit permit = null;
			if (input.Source == FireWatchSource.Permit)
			{
				permit = await _permits.GetByIdForDepartmentAsync(actor.DepartmentId, input.RmsPermitId);
				if (permit == null || permit.DeletedOn != null) throw new FireProtectionException(400, "PermitNotFound");
				if (!string.IsNullOrWhiteSpace(permit.OperatorUserId))
				{
					// The permit's recorded operator is the watch's operator (it passes the same membership check an explicit one does, so a
					// departed or foreign id fails). The watch keeps that member out of later assignments and handovers, so a start naming
					// someone else would let the hot work operator watch the job: it is refused rather than taken as an override.
					var permitOperator = await MemberIdAsync(actor.DepartmentId, permit.OperatorUserId);
					if (operatorId != null && !string.Equals(operatorId, permitOperator, StringComparison.OrdinalIgnoreCase)) throw new FireProtectionException(400, "OperatorNotOnPermit");
					operatorId = permitOperator;
				}
				// A retried start (same request id) finds its own watch in the write below; any other linked watch is a conflict.
				if (!string.IsNullOrWhiteSpace(permit.FireWatchId) && !string.Equals(permit.FireWatchId, id, StringComparison.OrdinalIgnoreCase))
					throw new FireProtectionException(409, "PermitHasWatch");
			}
			if (input.Source == FireWatchSource.Call && (!input.CallId.HasValue || input.CallId.Value <= 0)) throw new FireProtectionException(400, "InvalidInput");
			if (operatorId != null && watcherIds.Contains(operatorId, StringComparer.OrdinalIgnoreCase)) throw new FireProtectionException(400, "OperatorCannotWatch");
			// The permit's recorded operator did the hot work, so that member never watches the job, whoever this start names as operator.
			if (OperatorWatches(permit, watcherIds)) throw new FireProtectionException(400, "OperatorCannotWatch");
			// Shifts SM3: the crew's members on duty now join the picked watchers. The operators are left out of the crew rather than refused:
			// nobody picked them, and the rest of the crew can still watch.
			if (!string.IsNullOrWhiteSpace(input.WatcherCrew))
			{
				foreach (var userId in await CrewWatchersAsync(actor.DepartmentId, input.WatcherCrew, operatorId, permit?.OperatorUserId))
					if (!watcherIds.Contains(userId, StringComparer.OrdinalIgnoreCase)) watcherIds.Add(userId);
				if (watcherIds.Count > MaxWatchers) throw new FireProtectionException(400, "TooMany");
			}
			// A type that requires scanning needs every checkpoint scanned: a named (unlabelled) checkpoint could only ever be ticked by hand.
			if (type.RequireScan && names.Count > 0) throw new FireProtectionException(400, "ScanCheckpointRequired");
			var now = Now;
			if (permit?.WorkCompletedOn == null) StartTime(input.StartedOn ?? now, now, false);

			var (watchId, notify) = await WriteAsync(actor.DepartmentId, async events =>
			{
				var existing = await _rows.GetAsync<FireWatch>(actor.DepartmentId, id);
				if (existing != null) return (SameStart(existing, input), new List<string>());
				// The type read above was outside the lock: a manager may have deactivated it or turned Require scan on since. A new watch is
				// built from the type as it is now (a committed start was returned above whatever its type became).
				var watchType = await _rows.GetAsync<FireWatchType>(actor.DepartmentId, type.Id);
				if (watchType == null || watchType.IsDeleted || !watchType.IsActive) throw new FireProtectionException(400, "WatchTypeNotFound");
				if (watchType.RequireScan && names.Count > 0) throw new FireProtectionException(400, "ScanCheckpointRequired");
				// The permit read above was outside the lock: read it again here so two starts cannot both link it (the last would win and
				// overwrite the permit with its stale copy).
				RmsPermit current = null;
				if (permit != null)
				{
					current = await _permits.GetByIdForDepartmentAsync(actor.DepartmentId, permit.RmsPermitId);
					if (current == null || current.DeletedOn != null) throw new FireProtectionException(400, "PermitNotFound");
					if (!string.IsNullOrWhiteSpace(current.FireWatchId)) throw new FireProtectionException(409, "PermitHasWatch");
					if (OperatorWatches(current, watcherIds)) throw new FireProtectionException(400, "OperatorCannotWatch");
					// The operator was chosen from the first read: one recorded or changed on the permit since makes this start stale.
					if (!string.Equals(current.OperatorUserId ?? string.Empty, permit.OperatorUserId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
						throw new FireProtectionException(409, "ChangedSinceLoaded");
					// A work completion records itself by moving the permit's row version on, without this lock. Claiming the version read
					// here means a completion that commits after this read cannot be overwritten by this copy: if one already moved it on,
					// the start stops before it writes anything and is retried.
					if (!await _permits.TryBumpRowVersionAsync(actor.DepartmentId, current.RmsPermitId, current.RowVersion, CancellationToken.None))
						throw new FireProtectionException(409, "ChangedSinceLoaded");
					current.RowVersion++;
				}
				// The clock is chosen from the permit read under the lock: a completion recorded since the first read is the start, so the watch
				// and the permit keep the same time. The submitted time is the fallback for a permit with no completion yet and for other sources.
				var startedOn = StartTime(current?.WorkCompletedOn ?? input.StartedOn ?? now, now, current?.WorkCompletedOn != null);
				var labels = new List<ReadinessLabel>();
				foreach (var labelId in (input.CheckpointLabelIds ?? new List<string>()).Where(l => !string.IsNullOrWhiteSpace(l)).Distinct())
				{
					var label = await _rows.GetAsync<ReadinessLabel>(actor.DepartmentId, labelId);
					if (label == null || label.RetiredOn != null || label.TargetType != (int)ReadinessLabelTarget.FireWatchCheckpoint) throw new FireProtectionException(400, "LabelNotFound");
					labels.Add(label);
				}
				// A type that requires scanning needs something to scan (named checkpoints were refused above): with no label, every round would
				// pass on a manual tick.
				if (watchType.RequireScan && labels.Count == 0) throw new FireProtectionException(400, "ScanCheckpointRequired");
				FireImpairment impairment = null;
				if (input.Source == FireWatchSource.Impairment)
				{
					impairment = await ImpairmentRowAsync(actor.DepartmentId, input.FireImpairmentId);
					if (impairment.State is not ((int)FireImpairmentState.Active or (int)FireImpairmentState.Suspended or (int)FireImpairmentState.Planned)) throw new FireProtectionException(409, "ImpairmentClosed");
				}
				var (minimumEnd, monitoringEnd) = FireWatchClock.Ends(watchType, startedOn);
				var watch = new FireWatch
				{
					Id = id, DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireWatchTypeId = watchType.Id, Kind = watchType.Kind, Source = (int)input.Source,
					RmsPermitId = permit?.RmsPermitId, FireImpairmentId = impairment?.Id, CallId = input.Source == FireWatchSource.Call ? input.CallId : null,
					Title = title, Area = area ?? impairment?.Area ?? permit?.WorkArea, RmsOccupancyId = permit?.RmsOccupancyId ?? impairment?.RmsOccupancyId, PoiId = impairment?.PoiId,
					OperatorUserId = operatorId, State = (int)FireWatchState.Active, StartedOn = startedOn, MinimumEndOn = minimumEnd, MonitoringEndOn = monitoringEnd,
					RoundIntervalMinutes = watchType.RoundIntervalMinutes, GraceMinutes = watchType.GraceMinutes, StepMinutes = watchType.StepMinutes,
					SupervisorUserId = watchType.SupervisorUserId, SupervisorRoleId = watchType.SupervisorRoleId, LeadUserId = watchType.LeadUserId, LeadGroupId = watchType.LeadGroupId,
					PageGroupId = watchType.PageGroupId, RequireScan = watchType.RequireScan, UpdatedOn = now
				};
				watch.NextRoundDueOn = FireWatchClock.NextDue(watch, null);
				await _rows.InsertAsync(watch);
				foreach (var userId in watcherIds)
					await _rows.InsertAsync(new FireWatchWatcher
					{
						Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireWatchId = watch.Id, UserId = userId,
						AcceptedOn = string.Equals(userId, actor.UserId, StringComparison.OrdinalIgnoreCase) ? now : null
					});
				var sequence = 0;
				foreach (var label in labels)
					await _rows.InsertAsync(new FireWatchCheckpoint { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireWatchId = watch.Id, Sequence = ++sequence, Name = label.Caption ?? label.Code, LabelId = label.Id });
				foreach (var name in names)
					await _rows.InsertAsync(new FireWatchCheckpoint { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireWatchId = watch.Id, Sequence = ++sequence, Name = name });
				await LogAsync(watch, FireWatchEventKind.Started, 0, null, 0, actor.UserId);
				if (impairment != null)
				{
					impairment.FireWatchId = watch.Id;
					if (impairment.Measure == (int)FireImpairmentMeasure.None) impairment.Measure = (int)FireImpairmentMeasure.FireWatch;
					await SaveRowAsync(impairment);
				}
				if (current != null)
				{
					// The row version was claimed above, so this write carries the version the claim moved on to.
					current.FireWatchId = watch.Id; current.WorkCompletedOn ??= startedOn; current.ModifiedOn = now;
					await _permits.UpdateAsync(current, CancellationToken.None, true);
				}
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchChanged, watch.Id, new
				{
					Action = "Started", watch.Id, watch.Kind, watch.Source, watch.FireWatchTypeId, watch.RmsPermitId, watch.FireImpairmentId, watch.CallId, watch.Title, watch.Area,
					watch.OperatorUserId, watch.StartedOn, watch.MinimumEndOn, watch.MonitoringEndOn, watch.RoundIntervalMinutes, Watchers = watcherIds, Checkpoints = sequence
				});
				await EventAsync(events, actor.DepartmentId, WorkflowTriggerEventType.FireWatchStarted, "FireWatch", watch.Id, watch.Revision, WatchPayload(watch, watcherIds.Count));
				return (watch.Id, watcherIds.Where(u => !string.Equals(u, actor.UserId, StringComparison.OrdinalIgnoreCase)).ToList());
			});
			await AlertAfterCommitAsync(actor.DepartmentId, () => NotifyAsync(actor.DepartmentId, notify, "AlertWatchTitle", "AlertWatchAssigned", PushCode(watchId), title));
			return watchId;
		}

		/// <summary>
		/// The watchers a crew gives at the start (Shifts SM3, D28): a crew label is that crew's members on duty now, "*" every crew's, through
		/// the roster resolver; active members only, without <paramref name="excluded"/> (the operators). A label that names no crew (or rotations
		/// turned off) is CrewNotFound; a crew that gives nobody is CrewNoneOnDuty, so a watch never starts believing a crew is on it.
		/// </summary>
		private async Task<List<string>> CrewWatchersAsync(int departmentId, string crew, params string[] excluded)
		{
			var token = crew.Trim();
			var rotations = _rotations?.Value;
			var now = Now;
			var labels = rotations == null ? new List<string>() : CrewAudience.Labels(await rotations.GetCrewsAsync(departmentId, now));
			// The crew as the department spells it (a label is matched without case).
			var label = CrewAudience.IsOnDutyCrew(token) ? (labels.Count > 0 ? CrewAudience.OnDutyCrew : null)
				: labels.FirstOrDefault(l => string.Equals(l, token, StringComparison.OrdinalIgnoreCase));
			if (label == null) throw new FireProtectionException(400, "CrewNotFound");
			var watchers = new List<string>();
			foreach (var userId in await CrewAudience.ResolveAsync(rotations, departmentId, new[] { label }, now, labelsOnDutyOnly: true))
			{
				if (excluded.Any(e => string.Equals(e, userId, StringComparison.OrdinalIgnoreCase))) continue;
				var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
				if (DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) watchers.Add(member.UserId);
			}
			if (watchers.Count == 0) throw new FireProtectionException(400, "CrewNoneOnDuty");
			return watchers;
		}

		/// <summary>
		/// The watch an earlier try of this start request created. The request id names one start: the same id sent for another source (another
		/// permit, impairment or call, or another type) is refused, so it can never report someone else's watch as this start's success.
		/// </summary>
		private static string SameStart(FireWatch existing, FireWatchStartInput input)
		{
			static bool Same(string a, string b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.OrdinalIgnoreCase);
			var same = existing.Source == (int)input.Source && Same(existing.FireWatchTypeId, input.FireWatchTypeId)
				&& Same(existing.RmsPermitId, input.Source == FireWatchSource.Permit ? input.RmsPermitId : null)
				&& Same(existing.FireImpairmentId, input.Source == FireWatchSource.Impairment ? input.FireImpairmentId : null)
				&& existing.CallId == (input.Source == FireWatchSource.Call ? input.CallId : null);
			if (!same) throw new FireProtectionException(400, "InvalidInput");
			return existing.Id;
		}

		/// <summary>True when the permit's recorded hot-work operator is among the watchers (REQ-G3-04: the operator never watches the same job).</summary>
		private static bool OperatorWatches(RmsPermit permit, List<string> watcherIds) =>
			!string.IsNullOrWhiteSpace(permit?.OperatorUserId) && watcherIds.Contains(permit.OperatorUserId, StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// A watch start: never in the future, and a submitted time no more than the permit completion backdate window old. A permit's recorded
		/// completion passed that window when it was recorded, so it stays startable however long ago that was (the watch then shows as overdue).
		/// </summary>
		private static DateTime StartTime(DateTime startedOn, DateTime now, bool recordedOnPermit)
		{
			if (startedOn > now.AddMinutes(5)) throw new FireProtectionException(400, "StartTimeInvalid");
			if (!recordedOnPermit && startedOn < now.AddHours(-Resgrid.Services.Records.RecordsPermitsService.WorkCompletedBackdateHours)) throw new FireProtectionException(400, "StartTimeInvalid");
			return startedOn;
		}

		/// <summary>
		/// Sends a committed command's alert. The command already succeeded: a failure while building or sending the alert (a department or
		/// settings read) is logged and never reported back as the command failing. The alert itself is not retried.
		/// </summary>
		private static async Task AlertAfterCommitAsync(int departmentId, Func<Task> alert)
		{
			try { await alert(); }
			catch (Exception ex) { Framework.Logging.LogException(ex, $"Fire protection alert after a committed change failed for department {departmentId}."); }
		}

		public static string PushCode(string watchId) => "FW:" + watchId;

		/// <summary>
		/// How far an offline round's device time may run ahead of its receipt, and how far before the watch's start it may fall, and still be
		/// the round's time (clock drift between devices). The interval counts widen their watch selection by the same margins.
		/// </summary>
		internal const int RoundClockAheadMinutes = 2, RoundClockBehindMinutes = 5;

		private async Task LogAsync(FireWatch watch, FireWatchEventKind kind, int step, DateTime? dueOn, int recipients, string subjectUserId)
		{
			await _rows.InsertAsync(new FireWatchEvent
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = watch.DepartmentId, CreatedOn = Now, CreatedBy = subjectUserId, FireWatchId = watch.Id, Kind = (int)kind,
				Step = step, DueOn = dueOn, Recipients = recipients, SubjectUserId = subjectUserId
			});
		}

		private async Task SaveWatchAsync(FireWatch watch)
		{
			var expected = watch.Revision; watch.Revision++; watch.UpdatedOn = Now;
			if (!await _rows.UpdateAsync(watch, expected)) throw new FireProtectionException(409, "ChangedSinceLoaded");
		}

		public async Task AssignWatcherAsync(FireProtectionActor actor, string watchId, string userId)
		{
			await RequireWriteAsync(actor);
			await RequireManageAsync(actor);
			var member = await MemberIdAsync(actor.DepartmentId, userId) ?? throw new FireProtectionException(400, "MemberNotFound");
			var title = await WriteAsync(actor.DepartmentId, async events =>
			{
				var watch = await WatchRowAsync(actor.DepartmentId, watchId);
				if (watch.State != (int)FireWatchState.Active) throw new FireProtectionException(409, "WatchClosed");
				if (string.Equals(watch.OperatorUserId, member, StringComparison.OrdinalIgnoreCase)) throw new FireProtectionException(400, "OperatorCannotWatch");
				var active = await ActiveWatchersAsync(actor.DepartmentId, watchId);
				if (active.Any(w => string.Equals(w.UserId, member, StringComparison.OrdinalIgnoreCase))) return null;
				if (active.Count >= MaxWatchers) throw new FireProtectionException(400, "TooMany");
				await _rows.InsertAsync(new FireWatchWatcher { Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = Now, CreatedBy = actor.UserId, FireWatchId = watchId, UserId = member });
				await LogAsync(watch, FireWatchEventKind.WatcherAssigned, 0, null, 1, member);
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchChanged, watchId, new { Action = "WatcherAssigned", watchId, UserId = member });
				return watch.Title;
			});
			if (title != null) await AlertAfterCommitAsync(actor.DepartmentId, () => NotifyAsync(actor.DepartmentId, new[] { member }, "AlertWatchTitle", "AlertWatchAssigned", PushCode(watchId), title));
		}

		public async Task AcceptWatchAsync(FireProtectionActor actor, string watchId)
		{
			await RequireReadAsync(actor);
			await WriteAsync(actor.DepartmentId, async events =>
			{
				var watch = await WatchRowAsync(actor.DepartmentId, watchId);
				if (watch.State != (int)FireWatchState.Active)
				{
					// A resent accept whose first try committed before the watch ended (the reply was lost) is still the same command: success.
					if ((await _rows.ListAsync<FireWatchWatcher>(actor.DepartmentId, new { FireWatchId = watchId, UserId = actor.UserId })).Any(w => w.AcceptedOn.HasValue)) return true;
					throw new FireProtectionException(409, "WatchClosed");
				}
				var active = await ActiveWatchersAsync(actor.DepartmentId, watchId);
				var mine = active.FirstOrDefault(w => !w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase));
				if (mine == null)
				{
					// A resent accept whose first try committed (the reply was lost) is the same command: success, nothing changes.
					if (active.Any(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase))) return true;
					throw new FireProtectionException(409, "NoPendingAssignment");
				}
				var now = Now;
				mine.AcceptedOn = now;
				await _rows.UpdateAsync(mine);
				var expired = 0;
				if (!string.IsNullOrWhiteSpace(mine.HandoverFromUserId))
				{
					// The offer hands over the assignment the giver held when it was made; an assignment the same member was given later is
					// another one and stays.
					foreach (var giver in active.Where(w => w.AcceptedOn.HasValue && w.AcceptedOn.Value <= mine.CreatedOn && string.Equals(w.UserId, mine.HandoverFromUserId, StringComparison.OrdinalIgnoreCase)))
					{ giver.EndedOn = now; await _rows.UpdateAsync(giver); }
					// That assignment has now been handed over, so the giver's other open offers for it expire: accepting one later must not end
					// an assignment the giver was given again since.
					foreach (var sibling in active.Where(w => w.Id != mine.Id && !w.AcceptedOn.HasValue && string.Equals(w.HandoverFromUserId, mine.HandoverFromUserId, StringComparison.OrdinalIgnoreCase)))
					{ sibling.EndedOn = now; await _rows.UpdateAsync(sibling); expired++; }
				}
				await LogAsync(watch, string.IsNullOrWhiteSpace(mine.HandoverFromUserId) ? FireWatchEventKind.WatcherAccepted : FireWatchEventKind.HandoverAccepted, 0, null, 0, actor.UserId);
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchChanged, watchId, new { Action = string.IsNullOrWhiteSpace(mine.HandoverFromUserId) ? "Accepted" : "HandoverAccepted", watchId, From = mine.HandoverFromUserId, OffersExpired = expired });
				return true;
			});
		}

		public async Task HandOverAsync(FireProtectionActor actor, string watchId, string toUserId)
		{
			await RequireReadAsync(actor);
			var to = await MemberIdAsync(actor.DepartmentId, toUserId) ?? throw new FireProtectionException(400, "MemberNotFound");
			if (string.Equals(to, actor.UserId, StringComparison.OrdinalIgnoreCase)) throw new FireProtectionException(400, "InvalidInput");
			var canManage = await CanManageAsync(actor);
			var title = await WriteAsync(actor.DepartmentId, async events =>
			{
				var watch = await WatchRowAsync(actor.DepartmentId, watchId);
				if (watch.State != (int)FireWatchState.Active)
				{
					// A resent offer whose first try committed before the watch ended is the same command: success, nobody to tell again. Only an
					// offer counts, not a normal assignment of the same member by the same manager: a watcher's offer names this member as giver,
					// and a manager's offer (no giver) left a HandoverOffered entry for the member, which an assignment never logs.
					var sent = (await _rows.ListAsync<FireWatchWatcher>(actor.DepartmentId, new { FireWatchId = watchId, UserId = to }))
						.Where(w => string.Equals(w.CreatedBy, actor.UserId, StringComparison.OrdinalIgnoreCase)).ToList();
					if (sent.Any(w => string.Equals(w.HandoverFromUserId, actor.UserId, StringComparison.OrdinalIgnoreCase))) return null;
					if (sent.Any(w => string.IsNullOrWhiteSpace(w.HandoverFromUserId))
						&& (await _rows.ListAsync<FireWatchEvent>(actor.DepartmentId, new { FireWatchId = watchId, Kind = (int)FireWatchEventKind.HandoverOffered, SubjectUserId = to })).Count > 0) return null;
					throw new FireProtectionException(409, "WatchClosed");
				}
				if (string.Equals(watch.OperatorUserId, to, StringComparison.OrdinalIgnoreCase)) throw new FireProtectionException(400, "OperatorCannotWatch");
				var active = await ActiveWatchersAsync(actor.DepartmentId, watchId);
				var isWatcher = active.Any(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase));
				if (!isWatcher && !canManage) throw new FireProtectionException(403, "PermissionRequired");
				var giver = isWatcher ? actor.UserId : null;
				var offered = active.FirstOrDefault(w => string.Equals(w.UserId, to, StringComparison.OrdinalIgnoreCase));
				if (offered != null)
				{
					// A resent offer (same sender, same giver, still pending) is the committed command: nothing to add, nobody to tell again.
					if (!offered.AcceptedOn.HasValue && string.Equals(offered.CreatedBy, actor.UserId, StringComparison.OrdinalIgnoreCase)
						&& string.Equals(offered.HandoverFromUserId ?? string.Empty, giver ?? string.Empty, StringComparison.OrdinalIgnoreCase)) return null;
					throw new FireProtectionException(409, "AlreadyWatcher");
				}
				// The assignment limit holds for offers too. A watcher's first open offer reserves the one replacement slot (the giver ends when
				// the taker accepts); a second offer from the same giver, or a manager's offer, needs a free slot like an assignment does.
				var replacesGiver = isWatcher && !active.Any(w => !w.AcceptedOn.HasValue && string.Equals(w.HandoverFromUserId, actor.UserId, StringComparison.OrdinalIgnoreCase));
				if (!replacesGiver && active.Count >= MaxWatchers) throw new FireProtectionException(400, "TooMany");
				await _rows.InsertAsync(new FireWatchWatcher
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = Now, CreatedBy = actor.UserId, FireWatchId = watchId, UserId = to,
					HandoverFromUserId = giver
				});
				await LogAsync(watch, FireWatchEventKind.HandoverOffered, 0, null, 1, to);
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchChanged, watchId, new { Action = "HandoverOffered", watchId, To = to });
				return watch.Title;
			});
			if (title != null) await AlertAfterCommitAsync(actor.DepartmentId, () => NotifyAsync(actor.DepartmentId, new[] { to }, "AlertWatchTitle", "AlertWatchHandover", PushCode(watchId), title));
		}

		// ---------------------------------------------------------------- rounds

		/// <summary>
		/// Records a round. Life safety: an active watch keeps taking rounds even when the Readiness Pro entitlement lapses (the flag and
		/// membership still apply). A round is written once per client request id; a resent offline round returns the stored one.
		/// </summary>
		public async Task<FireWatchRound> RecordRoundAsync(FireProtectionActor actor, FireWatchRoundInput input)
		{
			if (input == null || !Enum.IsDefined(input.Method) || !Enum.IsDefined(input.Observation)) throw new FireProtectionException(400, "InvalidInput");
			if ((input.LabelCodes?.Count ?? 0) > MaxCheckpoints || (input.CheckpointIds?.Count ?? 0) > MaxCheckpoints) throw new FireProtectionException(400, "TooMany");
			if (input.Latitude is < -90 or > 90 || input.Longitude is < -180 or > 180) throw new FireProtectionException(400, "InvalidInput");
			await RequireReadAsync(actor);
			var canManage = await CanManageAsync(actor);
			var (round, issue) = await WriteAsync(actor.DepartmentId, async events =>
			{
				var watch = await WatchRowAsync(actor.DepartmentId, input.WatchId);
				var id = Guid.TryParse(input.RequestId, out var requested) ? requested.ToString("D") : Guid.NewGuid().ToString("D");
				var stored = await _rows.GetAsync<FireWatchRound>(actor.DepartmentId, id);
				if (stored != null)
				{
					// A request id names one round of one watch: a resend for this watch returns it; the same id sent for another watch is refused
					// (it would otherwise report another watch's round as this watch's success and record nothing).
					if (!string.Equals(stored.FireWatchId, watch.Id, StringComparison.OrdinalIgnoreCase)) throw new FireProtectionException(400, "InvalidInput");
					// It is also one performer's round: another member's round under this id is refused the same way, never returned as this
					// member's success (their observation, an issue found included, would be lost without an error).
					if (!string.Equals(stored.PerformedBy, actor.UserId, StringComparison.OrdinalIgnoreCase)) throw new FireProtectionException(400, "InvalidInput");
					return (stored, false);
				}
				if (watch.State != (int)FireWatchState.Active) throw new FireProtectionException(409, "WatchClosed");
				var active = await ActiveWatchersAsync(actor.DepartmentId, watch.Id);
				if (!canManage && !active.Any(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase)))
					throw new FireProtectionException(403, "NotWatcher");
				var checkpoints = await _rows.ListAsync<FireWatchCheckpoint>(actor.DepartmentId, new { FireWatchId = watch.Id, IsDeleted = false });
				// Scan evidence (checkpoints matched by a label code) is kept apart from manual ticks: only the former satisfies Require scan.
				var byScan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				var codes = new HashSet<string>((input.LabelCodes ?? new List<string>()).Where(c => !string.IsNullOrWhiteSpace(c)).Select(ReadinessLabelService.NormalizeCode), StringComparer.Ordinal);
				foreach (var checkpoint in checkpoints.Where(c => !string.IsNullOrWhiteSpace(c.LabelId)))
				{
					var label = await _rows.GetAsync<ReadinessLabel>(actor.DepartmentId, checkpoint.LabelId);
					if (label != null && codes.Contains(label.Code)) byScan.Add(checkpoint.Id);
				}
				if (codes.Count > 0 && byScan.Count == 0) throw new FireProtectionException(400, "CheckpointNotOnWatch");
				var scanned = new HashSet<string>(byScan, StringComparer.OrdinalIgnoreCase);
				foreach (var confirmed in (input.CheckpointIds ?? new List<string>()).Where(c => checkpoints.Any(k => k.Id == c))) scanned.Add(confirmed);
				var method = input.Method;
				if (method == FireWatchRoundMethod.Scan && codes.Count == 0) method = FireWatchRoundMethod.Attestation;
				if (watch.RequireScan && checkpoints.Any(c => !string.IsNullOrWhiteSpace(c.LabelId) && !byScan.Contains(c.Id)))
					throw new FireProtectionException(400, "ScanRequired");
				var now = Now;
				// An offline round keeps its device time when that time is plausible (inside the watch, not in the future).
				var performed = input.RecordedOffline && input.DeviceRecordedOn.HasValue && input.DeviceRecordedOn.Value <= now.AddMinutes(RoundClockAheadMinutes)
					&& input.DeviceRecordedOn.Value >= watch.StartedOn.AddMinutes(-RoundClockBehindMinutes)
					? input.DeviceRecordedOn.Value : now;
				var due = watch.NextRoundDueOn;
				var row = new FireWatchRound
				{
					// PerformedOn is the accepted round time (the one the schedule and Late use); CreatedOn stays the receipt time and
					// DeviceRecordedOn the raw device claim, which can be a time this check refused.
					Id = id, DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireWatchId = watch.Id, Sequence = watch.Rounds + 1, DueOn = due,
					PerformedOn = performed, DeviceRecordedOn = input.DeviceRecordedOn, PerformedBy = actor.UserId, Method = (int)method, Observation = (int)input.Observation,
					CheckpointIdsJson = JsonConvert.SerializeObject(scanned.OrderBy(s => s).ToList()), CheckpointsScanned = byScan.Count, CheckpointsTotal = checkpoints.Count,
					RecordedOffline = input.RecordedOffline, Latitude = input.Latitude, Longitude = input.Longitude,
					Late = due.HasValue && performed > due.Value.AddMinutes(watch.GraceMinutes), RequestId = input.RequestId?.Length <= 64 ? input.RequestId : null
				};
				await _rows.InsertAsync(row);
				watch.Rounds++;
				if (!watch.LastRoundOn.HasValue || performed > watch.LastRoundOn.Value)
				{
					watch.LastRoundOn = performed;
					watch.NextRoundDueOn = FireWatchClock.NextDue(watch, performed);
					// Only a round that moves the deadline clears the missed state. An offline round older than the latest one is history:
					// the deadline it leaves unchanged keeps its place on the escalation ladder (a reset would restart the ladder next sweep).
					watch.MissedSince = null; watch.EscalationStep = 0;
				}
				await SaveWatchAsync(watch);
				var found = input.Observation == FireWatchObservation.IssueFound;
				if (found) await LogAsync(watch, FireWatchEventKind.IssueReported, 0, due, 0, actor.UserId);
				return (row, found);
			});
			if (issue)
				await AlertAfterCommitAsync(actor.DepartmentId, async () =>
				{
					var watch = await _rows.GetAsync<FireWatch>(actor.DepartmentId, round.FireWatchId);
					// Blank ids (no supervisor or lead configured) and members who have left are dropped before the count, so the managers
					// fallback still applies when nobody configured can receive the alert.
					var recipients = await ActiveMembersAsync(actor.DepartmentId, (await RoleMembersAsync(actor.DepartmentId, watch.SupervisorRoleId)).Append(watch.SupervisorUserId).Append(watch.LeadUserId)
						.Where(u => !string.Equals(u, actor.UserId, StringComparison.OrdinalIgnoreCase)));
					if (recipients.Count == 0) recipients = (await ManagersAsync(actor.DepartmentId)).Where(u => !string.Equals(u, actor.UserId, StringComparison.OrdinalIgnoreCase)).ToList();
					await NotifyAsync(actor.DepartmentId, recipients, "AlertWatchTitle", "AlertWatchIssue", PushCode(watch.Id), watch.Title);
				});
			return round;
		}

		// ---------------------------------------------------------------- close and cancel

		public async Task CloseWatchAsync(FireProtectionActor actor, string watchId, int revision)
		{
			await RequireReadAsync(actor);
			var canManage = await CanManageAsync(actor);
			await WriteAsync(actor.DepartmentId, async events =>
			{
				var watch = await WatchRowAsync(actor.DepartmentId, watchId);
				// A resent close of a watch this member already closed (the reply was lost) is the committed command: success, no second close.
				if (watch.State == (int)FireWatchState.Closed && string.Equals(watch.ClosedBy, actor.UserId, StringComparison.OrdinalIgnoreCase)) return true;
				if (watch.Revision != revision) throw new FireProtectionException(409, "ChangedSinceLoaded");
				var active = await ActiveWatchersAsync(actor.DepartmentId, watchId);
				if (!canManage && !active.Any(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase))) throw new FireProtectionException(403, "NotWatcher");
				if (!FireWatchClock.CanClose(watch, Now)) throw new FireProtectionException(409, "WatchNotFinished");
				await EndWatchAsync(actor, watch, active, FireWatchState.Closed, events);
				return true;
			});
		}

		public async Task CancelWatchAsync(FireProtectionActor actor, string watchId, int revision)
		{
			await RequireReadAsync(actor);
			await RequireManageAsync(actor);
			await WriteAsync(actor.DepartmentId, async events =>
			{
				var watch = await WatchRowAsync(actor.DepartmentId, watchId);
				if (watch.Revision != revision) throw new FireProtectionException(409, "ChangedSinceLoaded");
				if (watch.State != (int)FireWatchState.Active) throw new FireProtectionException(409, "WatchClosed");
				await EndWatchAsync(actor, watch, await ActiveWatchersAsync(actor.DepartmentId, watchId), FireWatchState.Cancelled, events);
				return true;
			});
		}

		private async Task EndWatchAsync(FireProtectionActor actor, FireWatch watch, List<FireWatchWatcher> active, FireWatchState state, List<long> events)
		{
			var now = Now;
			watch.State = (int)state; watch.ClosedOn = now; watch.ClosedBy = actor.UserId; watch.NextRoundDueOn = null; watch.MissedSince = null; watch.EscalationStep = 0;
			await SaveWatchAsync(watch);
			foreach (var watcher in active) { watcher.EndedOn = now; await _rows.UpdateAsync(watcher); }
			await EndImpairmentMeasureAsync(actor, watch);
			await LogAsync(watch, state == FireWatchState.Closed ? FireWatchEventKind.Closed : FireWatchEventKind.Cancelled, 0, null, 0, actor.UserId);
			await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchChanged, watch.Id, new { Action = state.ToString(), watch.Id, watch.ClosedOn, watch.Rounds, watch.MissedRounds });
			await EventAsync(events, watch.DepartmentId, WorkflowTriggerEventType.FireWatchClosed, "FireWatch", watch.Id, watch.Revision, WatchPayload(watch, active.Count(w => w.AcceptedOn.HasValue)));
		}

		/// <summary>
		/// An impairment's fire watch measure lasts as long as the watch that provides it. When the impairment's linked watch ends while the
		/// impairment is still open, another running watch for it takes over the link; with none, a fire watch measure goes back to none so the
		/// board warns again and a replacement can be started. Another measure (evacuation, a temporary system) stays, and the ended watch and
		/// its history are kept.
		/// </summary>
		private async Task EndImpairmentMeasureAsync(FireProtectionActor actor, FireWatch watch)
		{
			if (string.IsNullOrWhiteSpace(watch.FireImpairmentId)) return;
			var impairment = await _rows.GetAsync<FireImpairment>(watch.DepartmentId, watch.FireImpairmentId);
			if (impairment == null || !string.Equals(impairment.FireWatchId, watch.Id, StringComparison.OrdinalIgnoreCase)
				|| impairment.State is not ((int)FireImpairmentState.Planned or (int)FireImpairmentState.Active or (int)FireImpairmentState.Suspended)) return;
			var running = (await ListAllAsync<FireWatch>(watch.DepartmentId, new { FireImpairmentId = impairment.Id, State = (int)FireWatchState.Active }))
				.FirstOrDefault(w => !string.Equals(w.Id, watch.Id, StringComparison.OrdinalIgnoreCase));
			if (running != null) impairment.FireWatchId = running.Id;
			else if (impairment.Measure == (int)FireImpairmentMeasure.FireWatch) impairment.Measure = (int)FireImpairmentMeasure.None;
			else return;
			await SaveRowAsync(impairment);
			await AuditAsync(watch.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, impairment.Id, new { Action = "WatchEnded", impairment.Id, EndedWatchId = watch.Id, impairment.FireWatchId, impairment.Measure });
		}

		private static object WatchPayload(FireWatch watch, int watchers) => new
		{
			WatchId = watch.Id, watch.Kind, watch.Source, watch.State, PermitId = watch.RmsPermitId, ImpairmentId = watch.FireImpairmentId, watch.CallId,
			watch.RoundIntervalMinutes, watch.Rounds, watch.MissedRounds, watch.EscalationStep, DueOn = watch.NextRoundDueOn, watch.StartedOn, watch.ClosedOn, Watchers = watchers
		};

		// ---------------------------------------------------------------- worker 101

		public async Task<FireProtectionSweepResult> SweepAsync(DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var result = new FireProtectionSweepResult();
			var after = 0;
			while (!cancellationToken.IsCancellationRequested)
			{
				List<int> departments;
				// A failed read of the next department page ends this pass with the work already done counted (alerts raised, departments
				// swept), not a result of zeros; the next pass starts from the first page again.
				try { departments = await _rows.OpenFireProtectionDepartmentsAsync(after, 200); }
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
				catch (Exception ex)
				{
					result.Failures++;
					Framework.Logging.LogException(ex, $"Fire protection sweep could not read the departments after {after}.");
					break;
				}
				if (departments.Count == 0) break;
				foreach (var departmentId in departments)
				{
					after = departmentId;
					cancellationToken.ThrowIfCancellationRequested();
					try
					{
						// The flag is the kill switch. The paid gate is not checked here: escalation for a watch already running, and the
						// threshold alert for an impairment already out of service, are life safety and keep going if the add-on lapses.
						if ((await _flags.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, departmentId))?.IsEnabled != true) continue;
						result.Departments++;
						// Each sweep fails on its own: an impairment that keeps failing must not stop this department's missed-round escalation.
						await SweepPartAsync(departmentId, "impairment", () => SweepImpairmentsAsync(departmentId, utcNow, result, cancellationToken), result, cancellationToken);
						await SweepPartAsync(departmentId, "watch", () => SweepWatchesAsync(departmentId, utcNow, result, cancellationToken), result, cancellationToken);
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
					catch (Exception ex)
					{
						result.Failures++;
						Framework.Logging.LogException(ex, $"Fire protection sweep failed for department {departmentId}.");
					}
				}
				if (departments.Count < 200) break;
			}
			return result;
		}

		private static async Task SweepPartAsync(int departmentId, string part, Func<Task> sweep, FireProtectionSweepResult result, CancellationToken cancellationToken)
		{
			try { await sweep(); }
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
			catch (Exception ex)
			{
				result.Failures++;
				Framework.Logging.LogException(ex, $"Fire protection {part} sweep failed for department {departmentId}.");
			}
		}

		private async Task SweepImpairmentsAsync(int departmentId, DateTime now, FireProtectionSweepResult result, CancellationToken cancellationToken = default)
		{
			// Every page of candidates is read before any is marked (marking removes a row from this filter and would shift an offset page).
			var active = await ListAllAsync<FireImpairment>(departmentId, new { State = (int)FireImpairmentState.Active, ThresholdExceededOn = (DateTime?)null });
			// Every interval of every candidate in batched reads (not one query per impairment, and not cut at one repository page, which
			// would leave out the current interval of a long-running impairment).
			var intervals = (await ListForAsync<FireImpairmentInterval>(departmentId, active.Select(a => a.Id), ids => new { FireImpairmentId = ids })).ToLookup(i => i.FireImpairmentId);
			foreach (var candidate in active)
			{
				// A cancelled worker starts no further candidate; a write already started commits or rolls back.
				cancellationToken.ThrowIfCancellationRequested();
				result.ImpairmentsChecked++;
				if (FireImpairmentClock.RollingMinutes(intervals[candidate.Id], now) < candidate.ThresholdMinutes) continue;
				// One candidate whose write rolls back (an audit or outbox failure, a concurrent edit) is counted and left for the next pass;
				// the impairments after it are still checked.
				(FireImpairment Row, double Minutes)? decided;
				try { decided = await DecideThresholdAsync(departmentId, candidate, now); }
				catch (OperationCanceledException) { throw; }
				catch (Exception ex)
				{
					result.Failures++;
					Framework.Logging.LogException(ex, $"Fire protection threshold check failed for an impairment in department {departmentId}.");
					continue;
				}
				if (decided == null) continue;
				var (alert, minutes) = decided.Value;
				result.ThresholdAlerts++;
				try
				{
					var recipients = (await ManagersAsync(departmentId)).Append(alert.CoordinatorUserId).ToList();
					var hours = Math.Round(minutes / 60d, 1).ToString("0.#", CultureInfo.InvariantCulture);
					var limit = Math.Round(alert.ThresholdMinutes / 60d, 1).ToString("0.#", CultureInfo.InvariantCulture);
					await NotifyAsync(departmentId, recipients, "AlertImpairmentTitle", alert.Measure == (int)FireImpairmentMeasure.None ? "AlertImpairmentThreshold" : "AlertImpairmentThresholdMeasured",
						"FIM:" + alert.Id, alert.Title, hours, limit);
				}
				catch (Exception ex)
				{
					// The marker is committed; one impairment's failed delivery is counted and the sweep goes on to the next one.
					result.Failures++;
					Framework.Logging.LogException(ex, $"Fire protection threshold alert failed for department {departmentId}.");
				}
			}
		}

		/// <summary>The threshold decision and marker for one impairment, in its own transaction under the department lock.</summary>
		private Task<(FireImpairment Row, double Minutes)?> DecideThresholdAsync(int departmentId, FireImpairment candidate, DateTime now) =>
			WriteAsync<(FireImpairment Row, double Minutes)?>(departmentId, async events =>
			{
				var row = await _rows.GetAsync<FireImpairment>(departmentId, candidate.Id);
				if (row == null || row.State != (int)FireImpairmentState.Active || row.ThresholdExceededOn.HasValue) return null;
				// Decide again on the row and intervals read under the lock: an edit may have raised the threshold since the first read.
				// The audit, the event and the alert all use these same minutes. (Only candidates over the threshold on the batched read get
				// here, and this read must stay inside the lock: it is the decision, not a lookup the batch could answer.)
				var current = FireImpairmentClock.RollingMinutes(await ListAllAsync<FireImpairmentInterval>(departmentId, new { FireImpairmentId = row.Id }), now);
				if (current < row.ThresholdMinutes) return null;
				row.ThresholdExceededOn = now;
				await SaveRowAsync(row);
				await AuditAsync(departmentId, null, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "ThresholdExceeded", row.Id, OutOfServiceMinutes = (int)Math.Round(current), row.ThresholdMinutes, row.Measure });
				var systems = await _rows.CountAsync<FireImpairmentSystem>(departmentId, new { FireImpairmentId = row.Id });
				await EventAsync(events, departmentId, WorkflowTriggerEventType.FireImpairmentThresholdExceeded, "FireImpairment", row.Id, row.Revision, ImpairmentPayload(row, systems, (int)Math.Round(current)));
				return (row, current);
			});

		/// <summary>
		/// The ladder: 1 the watchers, 2 the supervisor (person and role), 3 the lead or control room (person and group), 4 the page group.
		/// Only active members count, so a step whose configured people have all left is an empty step and the ladder moves past it.
		/// </summary>
		private async Task<List<string>> StepRecipientsAsync(FireWatch watch, int step) =>
			await ActiveMembersAsync(watch.DepartmentId, await ConfiguredStepRecipientsAsync(watch, step));

		private async Task<List<string>> ConfiguredStepRecipientsAsync(FireWatch watch, int step)
		{
			switch (step)
			{
				case 1: return (await ActiveWatchersAsync(watch.DepartmentId, watch.Id)).Select(w => w.UserId).ToList();
				case 2: return (await RoleMembersAsync(watch.DepartmentId, watch.SupervisorRoleId)).Append(watch.SupervisorUserId).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				case 3:
				{
					var lead = new List<string>();
					if (!string.IsNullOrWhiteSpace(watch.LeadUserId)) lead.Add(watch.LeadUserId);
					if (watch.LeadGroupId.HasValue)
					{
						var group = await _groups.GetGroupByIdAsync(watch.LeadGroupId.Value, false);
						if (group?.DepartmentId == watch.DepartmentId)
						{
							// The group's active admins, or (when none of its admins is still active) its active members: the fallback is chosen
							// after the membership filter, so a departed admin never hides the group's remaining members.
							var members = group.Members ?? new List<DepartmentGroupMember>();
							var admins = await ActiveMembersAsync(watch.DepartmentId, members.Where(m => m.IsAdmin == true).Select(m => m.UserId));
							lead.AddRange(admins.Count > 0 ? admins : await ActiveMembersAsync(watch.DepartmentId, members.Select(m => m.UserId)));
						}
					}
					return lead.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				}
				case 4: return await GroupMembersAsync(watch.DepartmentId, watch.PageGroupId);
				default: return new List<string>();
			}
		}

		private async Task SweepWatchesAsync(int departmentId, DateTime now, FireProtectionSweepResult result, CancellationToken cancellationToken = default)
		{
			var watches = await ListAllAsync<FireWatch>(departmentId, new { State = (int)FireWatchState.Active });
			foreach (var candidate in watches)
			{
				cancellationToken.ThrowIfCancellationRequested();
				result.WatchesChecked++;
				if (!candidate.NextRoundDueOn.HasValue) continue;
				var missedAt = candidate.NextRoundDueOn.Value.AddMinutes(candidate.GraceMinutes);
				if (now < missedAt) continue;
				if (candidate.MissedSince.HasValue && (candidate.EscalationStep >= 4 || candidate.LastEscalatedOn.HasValue && now < candidate.LastEscalatedOn.Value.AddMinutes(Math.Max(1, candidate.StepMinutes)))) continue;

				// One watch whose write rolls back (a recipient lookup or outbox failure, a concurrent change) is counted and left for the next
				// pass; the watches after it still escalate.
				(FireWatch Watch, int Step, List<string> Recipients, bool FirstMiss)? sends;
				try { sends = await EscalateAsync(departmentId, candidate, missedAt, now); }
				catch (OperationCanceledException) { throw; }
				catch (Exception ex)
				{
					result.Failures++;
					Framework.Logging.LogException(ex, $"Fire protection missed-round escalation failed for a watch in department {departmentId}.");
					continue;
				}
				if (sends?.FirstMiss == true) result.RoundsMissed++;
				if (sends == null) continue;
				if (sends.Value.Recipients.Count == 0)
				{
					// The ladder ran out at a page group with nobody active in it: the final step reached nobody, so the watch goes back a step
					// and a later sweep pages the group again (a member may have joined it). With no page group configured the ladder simply ends.
					if (sends.Value.Step == 4 && sends.Value.Watch.PageGroupId.HasValue) await RetryLastStepAsync(departmentId, sends.Value.Watch, result);
					continue;
				}
				// The step committed and released the lock before this send: a round recorded since then clears the miss (and moves the revision
				// on), so the alert would report a round as missed that was already done. Re-read and skip it. This narrows the gap rather than
				// closing it: a round between this read and the send still crosses it.
				FireWatch current;
				try { current = await _rows.GetAsync<FireWatch>(departmentId, sends.Value.Watch.Id); }
				catch (OperationCanceledException) { throw; }
				catch (Exception ex)
				{
					result.Failures++;
					Framework.Logging.LogException(ex, $"Fire protection escalation alert could not re-read its watch in department {departmentId}.");
					continue;
				}
				if (current == null || current.State != (int)FireWatchState.Active || !current.MissedSince.HasValue || current.Revision != sends.Value.Watch.Revision) continue;
				var delivered = false;
				try
				{
					var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
					var dueLocal = department == null ? sends.Value.Watch.NextRoundDueOn.Value : sends.Value.Watch.NextRoundDueOn.Value.TimeConverter(department);
					var sent = await NotifyAsync(departmentId, sends.Value.Recipients, "AlertWatchTitle", sends.Value.Step == 1 ? "AlertRoundMissedWatcher" : "AlertRoundMissedEscalation",
						PushCode(sends.Value.Watch.Id), sends.Value.Watch.Title, dueLocal.ToString("HH:mm", CultureInfo.InvariantCulture), sends.Value.Step);
					result.EscalationsSent += sent;
					delivered = sent > 0;
				}
				catch (Exception ex)
				{
					// The step is committed; one watch's failed delivery is counted and the sweep goes on to the next watch.
					result.Failures++;
					Framework.Logging.LogException(ex, $"Fire protection escalation alert failed for department {departmentId}.");
				}
				// The last step has no later step to fall back on: when nobody received it, the watch goes back a step so the next sweep (after
				// StepMinutes) pages the group again, instead of treating the miss as fully escalated.
				if (!delivered && sends.Value.Step == 4) await RetryLastStepAsync(departmentId, sends.Value.Watch, result);
			}
		}

		/// <summary>One missed-round escalation step for one watch, in its own transaction under the department lock.</summary>
		private Task<(FireWatch Watch, int Step, List<string> Recipients, bool FirstMiss)?> EscalateAsync(int departmentId, FireWatch candidate, DateTime missedAt, DateTime now) =>
			WriteAsync<(FireWatch Watch, int Step, List<string> Recipients, bool FirstMiss)?>(departmentId, async events =>
				{
					var watch = await _rows.GetAsync<FireWatch>(departmentId, candidate.Id);
					if (watch == null || watch.State != (int)FireWatchState.Active || watch.NextRoundDueOn != candidate.NextRoundDueOn || watch.Revision != candidate.Revision) return null;
					var firstMiss = !watch.MissedSince.HasValue;
					if (firstMiss)
					{
						watch.MissedSince = missedAt; watch.MissedRounds++;
						await LogAsync(watch, FireWatchEventKind.RoundMissed, 0, watch.NextRoundDueOn, 0, null);
					}
					// The next step that has anyone to reach (an empty step is skipped, so nobody waits a step for nothing).
					var step = watch.EscalationStep; List<string> recipients = null;
					while (step < 4)
					{
						step++;
						recipients = await StepRecipientsAsync(watch, step);
						if (recipients.Count > 0) break;
					}
					watch.EscalationStep = step; watch.LastEscalatedOn = now;
					await SaveWatchAsync(watch);
					if (recipients?.Count > 0) await LogAsync(watch, FireWatchEventKind.Escalated, step, watch.NextRoundDueOn, recipients.Count, null);
					if (firstMiss)
					{
						var watchers = (await ActiveWatchersAsync(departmentId, watch.Id)).Count(w => w.AcceptedOn.HasValue);
						await AuditAsync(departmentId, null, AuditLogTypes.FireWatchChanged, watch.Id, new { Action = "RoundMissed", watch.Id, DueOn = watch.NextRoundDueOn, watch.MissedRounds });
						await EventAsync(events, departmentId, WorkflowTriggerEventType.FireWatchRoundMissed, "FireWatch", watch.Id, watch.Revision, WatchPayload(watch, watchers));
					}
					return (Watch: watch, Step: step, Recipients: recipients ?? new List<string>(), FirstMiss: firstMiss);
				});

		/// <summary>
		/// Puts a watch whose last escalation step reached nobody back to the step before it, so the next sweep pages that step again. Only the
		/// state this sweep committed is put back: a round, a close or another sweep since then leaves the watch as it is.
		/// </summary>
		private async Task RetryLastStepAsync(int departmentId, FireWatch committed, FireProtectionSweepResult result)
		{
			try
			{
				var retried = await WriteAsync(departmentId, async events =>
				{
					var watch = await _rows.GetAsync<FireWatch>(departmentId, committed.Id);
					if (watch == null || watch.State != (int)FireWatchState.Active || watch.Revision != committed.Revision || watch.EscalationStep != 4) return false;
					watch.EscalationStep = 3;
					await SaveWatchAsync(watch);
					return true;
				});
				if (retried)
				{
					result.Failures++;
					Framework.Logging.LogError($"Fire protection final escalation reached nobody in department {departmentId}; it is retried on the next sweep.");
				}
			}
			catch (Exception ex)
			{
				result.Failures++;
				Framework.Logging.LogException(ex, $"Fire protection final escalation retry could not be set for department {departmentId}.");
			}
		}
	}
}
