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
			var rows = await _rows.ListAsync<FireWatchType>(actor.DepartmentId, new { IsDeleted = false }, 0, 500);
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
				var existing = await _rows.ListAsync<FireWatchType>(actor.DepartmentId, new { IsDeleted = false }, 0, 500);
				var added = 0; var now = Now;
				foreach (var preset in FireWatchPresets.All())
				{
					if (existing.Any(t => t.Kind == preset.Kind && string.Equals(t.Name, preset.Name, StringComparison.OrdinalIgnoreCase))) continue;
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
					Overdue = watch.State == (int)FireWatchState.Active && (watch.MissedSince.HasValue || watch.NextRoundDueOn.HasValue && watch.NextRoundDueOn.Value < now),
					Mine = rows.Any(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase)),
					PendingForMe = rows.Any(w => !w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase))
				});
			}
			return result;
		}

		public async Task<List<FireWatchSummary>> WatchesAsync(FireProtectionActor actor, bool includeClosed, int page = 0)
		{
			await RequireReadAsync(actor);
			if (page < 0 || page > 10000) throw new FireProtectionException(400, "InvalidInput");
			var rows = includeClosed
				? await _rows.ListAsync<FireWatch>(actor.DepartmentId, null, page * PageSize, PageSize + 1, true)
				: await _rows.ListAsync<FireWatch>(actor.DepartmentId, new { State = (int)FireWatchState.Active }, page * PageSize, PageSize + 1, true);
			return await WatchSummariesAsync(actor, rows);
		}

		public async Task<List<FireWatchSummary>> MyWatchesAsync(FireProtectionActor actor)
		{
			await RequireReadAsync(actor);
			var mine = await _rows.ListAsync<FireWatchWatcher>(actor.DepartmentId, new { UserId = actor.UserId, EndedOn = (DateTime?)null }, 0, 200);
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
				Watchers = await _rows.ListAsync<FireWatchWatcher>(actor.DepartmentId, new { FireWatchId = id }),
				Checkpoints = (await _rows.ListAsync<FireWatchCheckpoint>(actor.DepartmentId, new { FireWatchId = id, IsDeleted = false })).OrderBy(c => c.Sequence).ToList(),
				Rounds = (await _rows.ListAsync<FireWatchRound>(actor.DepartmentId, new { FireWatchId = id }, 0, 5000)).OrderByDescending(r => r.Sequence).ToList(),
				Events = await _rows.ListAsync<FireWatchEvent>(actor.DepartmentId, new { FireWatchId = id }, 0, 5000, true)
			};
			var now = Now;
			var active = view.Watchers.Where(w => w.EndedOn == null).ToList();
			view.IsWatcher = active.Any(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase));
			view.HasPendingAssignment = active.Any(w => !w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase));
			view.CanRecord = watch.State == (int)FireWatchState.Active && (view.IsWatcher || view.CanManage);
			view.CanClose = (view.IsWatcher || view.CanManage) && FireWatchClock.CanClose(watch, now);
			view.Overdue = watch.State == (int)FireWatchState.Active && (watch.MissedSince.HasValue || watch.NextRoundDueOn.HasValue && watch.NextRoundDueOn.Value < now);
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
			var type = await _rows.GetAsync<FireWatchType>(actor.DepartmentId, input.FireWatchTypeId);
			if (type == null || type.IsDeleted || !type.IsActive) throw new FireProtectionException(400, "WatchTypeNotFound");
			var operatorId = await MemberIdAsync(actor.DepartmentId, input.OperatorUserId);
			var watcherIds = new List<string>();
			foreach (var userId in (input.WatcherUserIds ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
				watcherIds.Add(await MemberIdAsync(actor.DepartmentId, userId));
			var id = Guid.TryParse(input.RequestId, out var requested) ? requested.ToString("D") : Guid.NewGuid().ToString("D");
			RmsPermit permit = null;
			if (input.Source == FireWatchSource.Permit)
			{
				permit = await _permits.GetByIdForDepartmentAsync(actor.DepartmentId, input.RmsPermitId);
				if (permit == null || permit.DeletedOn != null) throw new FireProtectionException(400, "PermitNotFound");
				// The permit's operator passes the same membership check an explicit operator does (a departed or foreign id fails).
				operatorId ??= await MemberIdAsync(actor.DepartmentId, permit.OperatorUserId);
				// A retried start (same request id) finds its own watch in the write below; any other linked watch is a conflict.
				if (!string.IsNullOrWhiteSpace(permit.FireWatchId) && !string.Equals(permit.FireWatchId, id, StringComparison.OrdinalIgnoreCase))
					throw new FireProtectionException(409, "PermitHasWatch");
			}
			if (input.Source == FireWatchSource.Call && (!input.CallId.HasValue || input.CallId.Value <= 0)) throw new FireProtectionException(400, "InvalidInput");
			if (operatorId != null && watcherIds.Contains(operatorId, StringComparer.OrdinalIgnoreCase)) throw new FireProtectionException(400, "OperatorCannotWatch");
			var now = Now;
			// A permit that recorded its work completion starts the clock there, so the watch and the permit agree; the submitted time is the
			// fallback for a permit with no completion recorded yet (and for every other source).
			var startedOn = permit?.WorkCompletedOn ?? input.StartedOn ?? now;
			// The same backdate window as a permit's recorded work completion, so a recorded completion can always start its watch.
			if (startedOn > now.AddMinutes(5) || startedOn < now.AddHours(-Resgrid.Services.Records.RecordsPermitsService.WorkCompletedBackdateHours)) throw new FireProtectionException(400, "StartTimeInvalid");

			var (watchId, notify) = await WriteAsync(actor.DepartmentId, async events =>
			{
				var existing = await _rows.GetAsync<FireWatch>(actor.DepartmentId, id);
				if (existing != null) return (existing.Id, new List<string>());
				// The permit read above was outside the lock: read it again here so two starts cannot both link it (the last would win and
				// overwrite the permit with its stale copy).
				RmsPermit current = null;
				if (permit != null)
				{
					current = await _permits.GetByIdForDepartmentAsync(actor.DepartmentId, permit.RmsPermitId);
					if (current == null || current.DeletedOn != null) throw new FireProtectionException(400, "PermitNotFound");
					if (!string.IsNullOrWhiteSpace(current.FireWatchId)) throw new FireProtectionException(409, "PermitHasWatch");
				}
				var labels = new List<ReadinessLabel>();
				foreach (var labelId in (input.CheckpointLabelIds ?? new List<string>()).Where(l => !string.IsNullOrWhiteSpace(l)).Distinct())
				{
					var label = await _rows.GetAsync<ReadinessLabel>(actor.DepartmentId, labelId);
					if (label == null || label.RetiredOn != null || label.TargetType != (int)ReadinessLabelTarget.FireWatchCheckpoint) throw new FireProtectionException(400, "LabelNotFound");
					labels.Add(label);
				}
				FireImpairment impairment = null;
				if (input.Source == FireWatchSource.Impairment)
				{
					impairment = await ImpairmentRowAsync(actor.DepartmentId, input.FireImpairmentId);
					if (impairment.State is not ((int)FireImpairmentState.Active or (int)FireImpairmentState.Suspended or (int)FireImpairmentState.Planned)) throw new FireProtectionException(409, "ImpairmentClosed");
				}
				var (minimumEnd, monitoringEnd) = FireWatchClock.Ends(type, startedOn);
				var watch = new FireWatch
				{
					Id = id, DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireWatchTypeId = type.Id, Kind = type.Kind, Source = (int)input.Source,
					RmsPermitId = permit?.RmsPermitId, FireImpairmentId = impairment?.Id, CallId = input.Source == FireWatchSource.Call ? input.CallId : null,
					Title = title, Area = area ?? impairment?.Area ?? permit?.WorkArea, RmsOccupancyId = permit?.RmsOccupancyId ?? impairment?.RmsOccupancyId, PoiId = impairment?.PoiId,
					OperatorUserId = operatorId, State = (int)FireWatchState.Active, StartedOn = startedOn, MinimumEndOn = minimumEnd, MonitoringEndOn = monitoringEnd,
					RoundIntervalMinutes = type.RoundIntervalMinutes, GraceMinutes = type.GraceMinutes, StepMinutes = type.StepMinutes,
					SupervisorUserId = type.SupervisorUserId, SupervisorRoleId = type.SupervisorRoleId, LeadUserId = type.LeadUserId, LeadGroupId = type.LeadGroupId,
					PageGroupId = type.PageGroupId, RequireScan = type.RequireScan, UpdatedOn = now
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
					current.FireWatchId = watch.Id; current.WorkCompletedOn ??= startedOn; current.ModifiedOn = now; current.RowVersion++;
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
			await NotifyAsync(actor.DepartmentId, notify, "AlertWatchTitle", "AlertWatchAssigned", PushCode(watchId), title);
			return watchId;
		}

		public static string PushCode(string watchId) => "FW:" + watchId;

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
			if (title != null) await NotifyAsync(actor.DepartmentId, new[] { member }, "AlertWatchTitle", "AlertWatchAssigned", PushCode(watchId), title);
		}

		public async Task AcceptWatchAsync(FireProtectionActor actor, string watchId)
		{
			await RequireReadAsync(actor);
			await WriteAsync(actor.DepartmentId, async events =>
			{
				var watch = await WatchRowAsync(actor.DepartmentId, watchId);
				if (watch.State != (int)FireWatchState.Active) throw new FireProtectionException(409, "WatchClosed");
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
				if (!string.IsNullOrWhiteSpace(mine.HandoverFromUserId))
					foreach (var giver in active.Where(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, mine.HandoverFromUserId, StringComparison.OrdinalIgnoreCase)))
					{ giver.EndedOn = now; await _rows.UpdateAsync(giver); }
				await LogAsync(watch, string.IsNullOrWhiteSpace(mine.HandoverFromUserId) ? FireWatchEventKind.WatcherAccepted : FireWatchEventKind.HandoverAccepted, 0, null, 0, actor.UserId);
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchChanged, watchId, new { Action = string.IsNullOrWhiteSpace(mine.HandoverFromUserId) ? "Accepted" : "HandoverAccepted", watchId, From = mine.HandoverFromUserId });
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
				if (watch.State != (int)FireWatchState.Active) throw new FireProtectionException(409, "WatchClosed");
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
			if (title != null) await NotifyAsync(actor.DepartmentId, new[] { to }, "AlertWatchTitle", "AlertWatchHandover", PushCode(watchId), title);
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
				var performed = input.RecordedOffline && input.DeviceRecordedOn.HasValue && input.DeviceRecordedOn.Value <= now.AddMinutes(2) && input.DeviceRecordedOn.Value >= watch.StartedOn.AddMinutes(-5)
					? input.DeviceRecordedOn.Value : now;
				var due = watch.NextRoundDueOn;
				var row = new FireWatchRound
				{
					Id = id, DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireWatchId = watch.Id, Sequence = watch.Rounds + 1, DueOn = due,
					PerformedOn = now, DeviceRecordedOn = input.DeviceRecordedOn, PerformedBy = actor.UserId, Method = (int)method, Observation = (int)input.Observation,
					CheckpointIdsJson = JsonConvert.SerializeObject(scanned.OrderBy(s => s).ToList()), CheckpointsScanned = scanned.Count, CheckpointsTotal = checkpoints.Count,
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
			{
				var watch = await _rows.GetAsync<FireWatch>(actor.DepartmentId, round.FireWatchId);
				// Blank ids (no supervisor or lead configured) are dropped before the count, so the managers fallback still applies.
				var recipients = (await RoleMembersAsync(actor.DepartmentId, watch.SupervisorRoleId)).Append(watch.SupervisorUserId).Append(watch.LeadUserId)
					.Where(u => !string.IsNullOrWhiteSpace(u) && !string.Equals(u, actor.UserId, StringComparison.OrdinalIgnoreCase)).ToList();
				if (recipients.Count == 0) recipients = (await ManagersAsync(actor.DepartmentId)).Where(u => !string.Equals(u, actor.UserId, StringComparison.OrdinalIgnoreCase)).ToList();
				await NotifyAsync(actor.DepartmentId, recipients, "AlertWatchTitle", "AlertWatchIssue", PushCode(watch.Id), watch.Title);
			}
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
			await LogAsync(watch, state == FireWatchState.Closed ? FireWatchEventKind.Closed : FireWatchEventKind.Cancelled, 0, null, 0, actor.UserId);
			await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireWatchChanged, watch.Id, new { Action = state.ToString(), watch.Id, watch.ClosedOn, watch.Rounds, watch.MissedRounds });
			await EventAsync(events, watch.DepartmentId, WorkflowTriggerEventType.FireWatchClosed, "FireWatch", watch.Id, watch.Revision, WatchPayload(watch, active.Count(w => w.AcceptedOn.HasValue)));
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
				var departments = await _rows.OpenFireProtectionDepartmentsAsync(after, 200);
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
						await SweepImpairmentsAsync(departmentId, utcNow, result);
						await SweepWatchesAsync(departmentId, utcNow, result);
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

		private async Task SweepImpairmentsAsync(int departmentId, DateTime now, FireProtectionSweepResult result)
		{
			// Every page of candidates is read before any is marked (marking removes a row from this filter and would shift an offset page).
			var active = await ListAllAsync<FireImpairment>(departmentId, new { State = (int)FireImpairmentState.Active, ThresholdExceededOn = (DateTime?)null });
			foreach (var candidate in active)
			{
				result.ImpairmentsChecked++;
				var intervals = await _rows.ListAsync<FireImpairmentInterval>(departmentId, new { FireImpairmentId = candidate.Id });
				if (FireImpairmentClock.RollingMinutes(intervals, now) < candidate.ThresholdMinutes) continue;
				var decided = await WriteAsync<(FireImpairment Row, double Minutes)?>(departmentId, async events =>
				{
					var row = await _rows.GetAsync<FireImpairment>(departmentId, candidate.Id);
					if (row == null || row.State != (int)FireImpairmentState.Active || row.ThresholdExceededOn.HasValue) return null;
					// Decide again on the row and intervals read under the lock: an edit may have raised the threshold since the first read.
					// The audit, the event and the alert all use these same minutes.
					var current = FireImpairmentClock.RollingMinutes(await _rows.ListAsync<FireImpairmentInterval>(departmentId, new { FireImpairmentId = row.Id }), now);
					if (current < row.ThresholdMinutes) return null;
					row.ThresholdExceededOn = now;
					await SaveRowAsync(row);
					await AuditAsync(departmentId, null, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "ThresholdExceeded", row.Id, OutOfServiceMinutes = (int)Math.Round(current), row.ThresholdMinutes, row.Measure });
					var systems = await _rows.CountAsync<FireImpairmentSystem>(departmentId, new { FireImpairmentId = row.Id });
					await EventAsync(events, departmentId, WorkflowTriggerEventType.FireImpairmentThresholdExceeded, "FireImpairment", row.Id, row.Revision, ImpairmentPayload(row, systems, (int)Math.Round(current)));
					return (row, current);
				});
				if (decided == null) continue;
				var (alert, minutes) = decided.Value;
				result.ThresholdAlerts++;
				var recipients = (await ManagersAsync(departmentId)).Append(alert.CoordinatorUserId).ToList();
				var hours = Math.Round(minutes / 60d, 1).ToString("0.#", CultureInfo.InvariantCulture);
				var limit = Math.Round(alert.ThresholdMinutes / 60d, 1).ToString("0.#", CultureInfo.InvariantCulture);
				await NotifyAsync(departmentId, recipients, "AlertImpairmentTitle", alert.Measure == (int)FireImpairmentMeasure.None ? "AlertImpairmentThreshold" : "AlertImpairmentThresholdMeasured",
					"FIM:" + alert.Id, alert.Title, hours, limit);
			}
		}

		/// <summary>The ladder: 1 the watchers, 2 the supervisor (person and role), 3 the lead or control room (person and group), 4 the page group.</summary>
		private async Task<List<string>> StepRecipientsAsync(FireWatch watch, int step)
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
							var admins = (group.Members ?? new List<DepartmentGroupMember>()).Where(m => m.IsAdmin == true).Select(m => m.UserId).ToList();
							lead.AddRange(admins.Count > 0 ? admins : (group.Members ?? new List<DepartmentGroupMember>()).Select(m => m.UserId));
						}
					}
					return lead.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				}
				case 4: return await GroupMembersAsync(watch.DepartmentId, watch.PageGroupId);
				default: return new List<string>();
			}
		}

		private async Task SweepWatchesAsync(int departmentId, DateTime now, FireProtectionSweepResult result)
		{
			var watches = await ListAllAsync<FireWatch>(departmentId, new { State = (int)FireWatchState.Active });
			foreach (var candidate in watches)
			{
				result.WatchesChecked++;
				if (!candidate.NextRoundDueOn.HasValue) continue;
				var missedAt = candidate.NextRoundDueOn.Value.AddMinutes(candidate.GraceMinutes);
				if (now < missedAt) continue;
				if (candidate.MissedSince.HasValue && (candidate.EscalationStep >= 4 || candidate.LastEscalatedOn.HasValue && now < candidate.LastEscalatedOn.Value.AddMinutes(Math.Max(1, candidate.StepMinutes)))) continue;

				var sends = await WriteAsync<(FireWatch Watch, int Step, List<string> Recipients)?>(departmentId, async events =>
				{
					var watch = await _rows.GetAsync<FireWatch>(departmentId, candidate.Id);
					if (watch == null || watch.State != (int)FireWatchState.Active || watch.NextRoundDueOn != candidate.NextRoundDueOn || watch.Revision != candidate.Revision) return null;
					var firstMiss = !watch.MissedSince.HasValue;
					if (firstMiss)
					{
						watch.MissedSince = missedAt; watch.MissedRounds++;
						await LogAsync(watch, FireWatchEventKind.RoundMissed, 0, watch.NextRoundDueOn, 0, null);
						result.RoundsMissed++;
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
					return (Watch: watch, Step: step, Recipients: recipients ?? new List<string>());
				});
				if (sends == null || sends.Value.Recipients.Count == 0) continue;
				var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
				var dueLocal = department == null ? sends.Value.Watch.NextRoundDueOn.Value : sends.Value.Watch.NextRoundDueOn.Value.TimeConverter(department);
				var sent = await NotifyAsync(departmentId, sends.Value.Recipients, "AlertWatchTitle", sends.Value.Step == 1 ? "AlertRoundMissedWatcher" : "AlertRoundMissedEscalation",
					PushCode(sends.Value.Watch.Id), sends.Value.Watch.Title, dueLocal.ToString("HH:mm", CultureInfo.InvariantCulture), sends.Value.Step);
				result.EscalationsSent += sent;
			}
		}
	}
}
