using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;

namespace Resgrid.Services
{
	public sealed partial class DepartmentTasksService
	{
		/// <summary>The departments with an open task due within a day or an active recurrence (SM10b), after <paramref name="afterDepartmentId"/>:
		/// both pages merged in department order and cut to <paramref name="take"/>, so the worker's paging by the last id stays exact.</summary>
		public async Task<List<int>> SweepDepartmentsAsync(int afterDepartmentId, int take = 500)
		{
			take = Math.Clamp(take, 1, 5000);
			var due = await _rows.DepartmentsWithDueTasksAsync(Now.AddDays(1), afterDepartmentId, take) ?? new List<int>();
			var recurring = await _rows.DepartmentsWithActiveRecurrencesAsync(afterDepartmentId, take) ?? new List<int>();
			return due.Concat(recurring).Where(d => d > afterDepartmentId).Distinct().OrderBy(d => d).Take(take).ToList();
		}

		/// <summary>
		/// The department's task sweep (§11.4 reminders and escalation, §11.3 system writes): nothing unless licensed and Workforce.Tasks is on
		/// (no backfill, nothing queued). For each open task due within the longest due-soon window: the DueSoon and Due reminders to the
		/// task's worker(s), the escalation rungs to their targets, and on becoming overdue TaskOverdue (once, OverdueRaisedOn) with an overdue
		/// notice to the creator; an owner who is no longer an active member is flagged once (event OwnerInactive) and the creator told. Each
		/// step is an event row written under the department lock before its notice goes out, so a re-run or a concurrent sweep sends nothing twice.
		/// </summary>
		public async Task<DepartmentTaskSweepResult> SweepDepartmentAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			var result = new DepartmentTaskSweepResult();
			if (departmentId <= 0) return result;
			var access = await WorkforceProAsync(departmentId);
			if (!access.Licensed || !await TasksFlagAsync(departmentId)) return result;

			// SM10b: recurrence occurrences first (they can be due within the reminder horizon of this same run).
			result.OccurrencesGenerated = await GenerateOccurrencesAsync(access, departmentId, cancellationToken);

			var now = Now;
			// Every category (each task's due-soon window and ladder), not the first page of them.
			var categories = new Dictionary<string, DepartmentTaskCategory>(StringComparer.OrdinalIgnoreCase);
			foreach (var category in await AllCategoriesAsync(departmentId, cancellationToken))
				categories[category.Id] = category;
			var horizon = now.AddMinutes(Math.Max(DefaultDueSoonMinutes, categories.Values.Select(c => c.DueSoonMinutes).DefaultIfEmpty(0).Max()));

			// Page through every open due task (keyset on DueOn, Id): tasks the sweep skips stay open, so a fixed first page would starve the rest.
			HashSet<string> active = null;
			DateTime? afterDueOn = null; string afterId = null;
			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var due = await _rows.DueTasksPageAsync(departmentId, horizon, afterDueOn, afterId, SweepPage, cancellationToken) ?? new List<DepartmentTask>();
				if (due.Count == 0) break;
				var last = due[due.Count - 1];
				if (last?.DueOn == null || afterId != null && last.DueOn == afterDueOn && string.Equals(last.Id, afterId, StringComparison.Ordinal)) break; // no progress
				afterDueOn = last.DueOn; afterId = last.Id;

				var sent = (await _rows.SentStepsAsync(departmentId, due.Where(t => t != null).Select(t => t.Id).ToList())) ?? new List<(string TaskId, int Kind, int Step)>();
				active ??= await ActiveMembersAsync(departmentId);
				foreach (var task in due)
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (task?.DepartmentId != departmentId || !NeedsSweep(task, Category(categories, task), sent, active, now)) continue;
					try
					{
						var delta = await SweepTaskAsync(access, departmentId, task.Id, categories, active, now, cancellationToken);
						result.RemindersSent += delta.RemindersSent; result.Escalations += delta.Escalations;
						result.OverdueRaised += delta.OverdueRaised; result.OwnersInactive += delta.OwnersInactive;
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
					catch (Exception ex) { Framework.Logging.LogException(ex, $"Task sweep failed for department {departmentId}."); }
				}
				if (due.Count < SweepPage) break;
			}
			return result;
		}

		/// <summary>The open due tasks one sweep read takes (the sweep reads page after page until none are left).</summary>
		private const int SweepPage = 1000;

		/// <summary>Whether the member is an active member now (a fresh read, not the sweep's snapshot).</summary>
		private async Task<bool> IsActiveMemberNowAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId)) return false;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			return DepartmentMemberStateHelper.IsActiveMember(member, departmentId);
		}

		private static DepartmentTaskCategory Category(Dictionary<string, DepartmentTaskCategory> categories, DepartmentTask task) =>
			categories.TryGetValue(task.CategoryId ?? string.Empty, out var category) ? category : null;

		private static (HashSet<int> Reminders, HashSet<int> Rungs) Sent(IEnumerable<(string TaskId, int Kind, int Step)> sent, string taskId)
		{
			var reminders = new HashSet<int>(); var rungs = new HashSet<int>();
			foreach (var (id, kind, step) in sent ?? Enumerable.Empty<(string, int, int)>())
			{
				if (!string.Equals(id, taskId, StringComparison.Ordinal)) continue;
				if (kind == (int)DepartmentTaskEventKinds.ReminderSent) reminders.Add(step);
				else if (kind == (int)DepartmentTaskEventKinds.Escalated) rungs.Add(step);
			}
			return (reminders, rungs);
		}

		/// <summary>A cheap check before taking the lock: something is due for the task (re-checked under the lock).</summary>
		private static bool NeedsSweep(DepartmentTask task, DepartmentTaskCategory category, List<(string TaskId, int Kind, int Step)> sent, HashSet<string> active, DateTime now)
		{
			if (task.DueOn == null || !DepartmentTaskRules.IsOpenWork((DepartmentTaskStates)task.State)) return false;
			var (reminders, rungs) = Sent(sent, task.Id);
			if (DepartmentTaskRules.DueReminders(task, category?.DueSoonMinutes ?? DefaultDueSoonMinutes, reminders, now).Any()) return true;
			if (DepartmentTaskRules.IsOverdue(task, now) && task.OverdueRaisedOn == null) return true;
			if (DepartmentTaskRules.DueEscalations(task, DepartmentTaskRules.Ladder(category?.EscalationJson), rungs, now).Any()) return true;
			var owner = OwnerOf(task);
			return owner != null && !active.Contains(owner);
		}

		private async Task<DepartmentTaskSweepResult> SweepTaskAsync(WorkforceProAccess access, int departmentId, string taskId, Dictionary<string, DepartmentTaskCategory> categories,
			HashSet<string> active, DateTime now, CancellationToken cancellationToken = default)
		{
			var delta = new DepartmentTaskSweepResult();
			// The token reaches the connection, the department lock and the step before the commit (a cancelled wait discards the transaction and
			// nothing is written, so the next sweep processes the task again); the post-commit notices run on their own provider limits.
			await WriteAsync(departmentId, async after =>
			{
				var task = await _rows.GetAsync<DepartmentTask>(departmentId, taskId);
				if (task == null || task.DepartmentId != departmentId || task.DueOn == null || !DepartmentTaskRules.IsOpenWork((DepartmentTaskStates)task.State)) return false;
				var category = Category(categories, task);
				var (reminders, rungs) = Sent(await _rows.SentStepsAsync(departmentId, new[] { task.Id }), task.Id);
				var owner = OwnerOf(task);
				// The owner's membership as of this write, read under the lock for every owned task: the run's snapshot can be older than the lock
				// either way (an owner it lists as active may have left since, one it calls inactive may be back), and the reminder recipients and
				// the one recorded OwnerInactive per task both follow this read.
				var ownerActive = owner != null && await IsActiveMemberNowAsync(departmentId, owner);
				// The worker(s): the person or claimer while active, otherwise the members of an unclaimed shared audience (inactive-member policy).
				var workers = owner != null
					? new HashSet<string>(ownerActive ? new[] { owner } : Array.Empty<string>(), StringComparer.OrdinalIgnoreCase)
					: await AudienceMembersAsync(departmentId, task.AudienceKind, task.AudienceId, active);
				var creator = !string.IsNullOrWhiteSpace(task.CreatedBy) && active.Contains(task.CreatedBy) && !Same(task.CreatedBy, owner) ? new[] { task.CreatedBy } : Array.Empty<string>();
				// Each notice with the audience it is meant for, read again at the handoff (an owner or the creator: membership only).
				var workerAudience = owner != null ? null : MembersNow(departmentId, task.AudienceKind, task.AudienceId);
				var notices = new List<(IReadOnlyCollection<string> Users, string Key, Func<HashSet<string>, Task<HashSet<string>>> Audience)>();

				foreach (var step in DepartmentTaskRules.DueReminders(task, category?.DueSoonMinutes ?? DefaultDueSoonMinutes, reminders, now).ToList())
				{
					await AppendEventAsync(null, task, DepartmentTaskEventKinds.ReminderSent, task.State, task.State, step: (int)step, recipients: workers.Count);
					notices.Add((workers, step == DepartmentTaskReminderSteps.DueSoon ? NotifyDueSoonKey : NotifyDueKey, workerAudience));
					delta.RemindersSent++;
				}

				var overdue = false;
				if (DepartmentTaskRules.IsOverdue(task, now) && task.OverdueRaisedOn == null)
				{
					task.OverdueRaisedOn = now;
					await SaveTaskAsync(null, task, false);
					await AppendEventAsync(null, task, DepartmentTaskEventKinds.ReminderSent, task.State, task.State, step: (int)DepartmentTaskReminderSteps.Overdue, recipients: creator.Length);
					notices.Add((creator, NotifyOverdueKey, null));
					overdue = true;
					delta.OverdueRaised++;
				}

				var ladder = DepartmentTaskRules.Ladder(category?.EscalationJson);
				foreach (var rung in DepartmentTaskRules.DueEscalations(task, ladder, rungs, now).ToList())
				{
					var target = ladder[rung - 1];
					var users = target.TargetKind == 0 ? await AdminsAsync(departmentId, active) : await AudienceMembersAsync(departmentId, target.TargetKind, target.TargetId, active);
					await AppendEventAsync(null, task, DepartmentTaskEventKinds.Escalated, task.State, task.State, step: rung, recipients: users.Count);
					notices.Add((users, NotifyEscalatedKey, target.TargetKind == 0
						? current => AdminsAsync(departmentId, current)
						: MembersNow(departmentId, target.TargetKind, target.TargetId)));
					delta.Escalations++;
				}

				if (owner != null && !ownerActive
					&& await _rows.CountAsync<DepartmentTaskEvent>(departmentId, new { TaskId = task.Id, Kind = (int)DepartmentTaskEventKinds.OwnerInactive }) == 0)
				{
					await AppendEventAsync(null, task, DepartmentTaskEventKinds.OwnerInactive, task.State, task.State, subjectUserId: owner, recipients: creator.Length);
					notices.Add((creator, NotifyOwnerInactiveKey, null));
					delta.OwnersInactive++;
				}

				var snapshot = Copy(task);
				foreach (var (users, key, audience) in notices.Where(n => n.Users.Count > 0))
					after.Add(() => NotifyAsync(departmentId, users, key, snapshot, audience));
				if (overdue)
					after.Add(() => { Publish(access, Workflow(snapshot, category, DepartmentTaskWorkflowChanges.Overdue, null)); return Task.CompletedTask; });
				return true;
			}, cancellationToken);
			return delta;
		}

		/// <summary>The department's active administrators (escalation rungs with no target).</summary>
		private async Task<HashSet<string>> AdminsAsync(int departmentId, HashSet<string> active)
		{
			var admins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (!string.IsNullOrWhiteSpace(department?.ManagingUserId)) admins.Add(department.ManagingUserId);
			foreach (var member in (await _departments.GetAllMembersForDepartmentAsync(departmentId)) ?? new List<DepartmentMember>())
				if (member?.IsAdmin == true && DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) admins.Add(member.UserId);
			admins.IntersectWith(active);
			return admins;
		}
	}
}
