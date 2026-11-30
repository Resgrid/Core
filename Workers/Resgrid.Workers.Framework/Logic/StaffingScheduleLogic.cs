using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;

namespace Resgrid.Workers.Framework.Logic
{
	public class StaffingScheduleLogic
	{
		/// <summary>
		/// The scheduler pass's due items in occurrence order (UTC, then the task id), each carrying its occurrence. Applied in that order, a pass
		/// that catches up several changes for one member leaves the latest as the member's state. An occurrence is superseded when a later
		/// scheduled change (in that same order) already applied on the same local day (<paramref name="ranToday"/>, deactivated tasks included)
		/// would be undone by it: for a member's own staffing change, the member's later change or a later department reset; for a reset, a later
		/// reset (all of it) or a member's later change (that member). A failed or deferred occurrence retried after a newer one ran is then logged
		/// and skipped instead of overwriting it.
		/// </summary>
		public static List<StaffingScheduleQueueItem> DueItems(IEnumerable<ScheduledTask> upcoming, IEnumerable<ScheduledTask> ranToday, IEnumerable<Department> departments,
			DateTime utcNow, TimeSpan lookAhead, TimeSpan catchUp)
		{
			var known = (departments ?? Enumerable.Empty<Department>()).Where(d => d != null).ToList();
			Department DepartmentOf(ScheduledTask task) => known.FirstOrDefault(d => d.DepartmentId == task.DepartmentId);
			// The occurrence is department-local wall clock; its distance from the local "now" is its distance from utcNow.
			DateTime ToUtc(DateTime occurrence, Department department) => DateTime.SpecifyKind(utcNow, DateTimeKind.Utc) + (occurrence - utcNow.TimeConverter(department));

			// The occurrences already applied today (run early or late, they ran): their time on the local day.
			var applied = new List<(ScheduledTask Task, DateTime OccurrenceUtc)>();
			foreach (var task in ranToday ?? Enumerable.Empty<ScheduledTask>())
			{
				if (task == null)
					continue;
				var department = DepartmentOf(task);
				var occurrence = task.GetDueOccurrence(utcNow.TimeConverter(department), TimeSpan.FromDays(1), TimeSpan.FromDays(1));
				if (occurrence.HasValue)
					applied.Add((task, ToUtc(occurrence.Value, department)));
			}

			var items = new List<StaffingScheduleQueueItem>();
			foreach (var task in upcoming ?? Enumerable.Empty<ScheduledTask>())
			{
				if (task == null)
					continue;
				var department = DepartmentOf(task);
				var occurrence = task.GetDueOccurrence(department, utcNow, lookAhead, catchUp);
				if (!occurrence.HasValue)
					continue;

				var dueUtc = ToUtc(occurrence.Value, department);
				// "Later" in dispatch order (the occurrence, then the task id): of two changes at the same time, the higher id is applied last.
				var later = applied.Where(a => a.Task.DepartmentId == task.DepartmentId
					&& (a.OccurrenceUtc > dueUtc || (a.OccurrenceUtc == dueUtc && a.Task.ScheduledTaskId > task.ScheduledTaskId))).Select(a => a.Task).ToList();
				var item = new StaffingScheduleQueueItem { ScheduledTask = task, Department = department, DueUtc = dueUtc };
				if (task.TaskType == (int)TaskTypes.UserStaffingLevel)
				{
					item.Superseded = later.Any(t => t.TaskType == (int)TaskTypes.DepartmentStaffingReset
						|| t.TaskType == (int)TaskTypes.UserStaffingLevel && string.Equals(t.UserId, task.UserId, StringComparison.OrdinalIgnoreCase));
				}
				else if (task.TaskType == (int)TaskTypes.DepartmentStaffingReset)
				{
					item.Superseded = later.Any(t => t.TaskType == (int)TaskTypes.DepartmentStaffingReset);
					foreach (var change in later.Where(t => t.TaskType == (int)TaskTypes.UserStaffingLevel && !string.IsNullOrWhiteSpace(t.UserId)))
						item.SupersededUserIds.Add(change.UserId);
				}
				items.Add(item);
			}
			return items.OrderBy(i => i.DueUtc).ThenBy(i => i.ScheduledTask.ScheduledTaskId).ToList();
		}

		public async Task<Tuple<bool, string>> Process(StaffingScheduleQueueItem item)
		{
			if (item == null || item.ScheduledTask == null)
				return new Tuple<bool, string>(true, "");

			// Own scope per item: root-scope services would share the process-wide root unit of work.
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			return await Process(item, scope.Resolve<IUserStateService>(), scope.Resolve<IDepartmentsService>(), scope.Resolve<IScheduledTasksService>(),
				scope.Resolve<ICustomStateService>(), DepartmentLockGuard.IsDepartmentLockedAsync);
		}

		/// <summary>The run itself, with its services passed in (tests). <paramref name="isDepartmentLocked"/> null: no department is locked.</summary>
		public static async Task<Tuple<bool, string>> Process(StaffingScheduleQueueItem item, IUserStateService userStateService, IDepartmentsService departmentsService,
			IScheduledTasksService scheduledTasksService, ICustomStateService customStateService, Func<int, Task<bool>> isDepartmentLocked)
		{
			bool success = true;
			string result = "";

			if (item != null && item.ScheduledTask != null)
			{
				// ADP department operation lock: staffing mutations are deferred, not dropped — the
				// occurrence is skipped WITHOUT a completion log, so a later scheduler pass runs it late
				// once the lock releases (plan section 20.2), as long as that is still the department's
				// local day and within WorkerConfig.ScheduledTaskCatchUpMinutes of the scheduled time.
				if (isDepartmentLocked != null && await isDepartmentLocked(item.ScheduledTask.DepartmentId))
					return new Tuple<bool, string>(true, $"deferred: department {item.ScheduledTask.DepartmentId} is locked");

				try
				{
					if (item.ScheduledTask.TaskType == (int)TaskTypes.UserStaffingLevel)
					{
						if (item.Superseded)
						{
							// A later scheduled change for the member (or a later reset) already ran today: this older one would undo it.
							result = $"superseded: a later staffing change already ran for scheduled task {item.ScheduledTask.ScheduledTaskId}";
						}
						else if (int.TryParse(item.ScheduledTask.Data, out var staffingLevel))
						{
							await userStateService.CreateUserState(item.ScheduledTask.UserId, item.ScheduledTask.DepartmentId, staffingLevel, item.ScheduledTask.Note, autoGenerated: true);
						}
						else
						{
							// Stored configuration, not a transient fault: logged as handled so catch-up does not retry it on every pass.
							Logging.LogWarning($"Scheduled staffing change {item.ScheduledTask.ScheduledTaskId}: '{item.ScheduledTask.Data}' is not a staffing level; nothing was changed.");
						}
					}
					else if (item.ScheduledTask.TaskType == (int)TaskTypes.DepartmentStaffingReset)
					{
						// The stored target is a meaning ("b{n}") or a level saved before meanings; either way it becomes the
						// department's own staffing level (custom or built-in) when the reset runs.
						var staffing = item.Superseded ? null : await customStateService.ResolveStaffingResetAsync(item.ScheduledTask.DepartmentId, item.ScheduledTask.Data);

						if (item.Superseded)
						{
							// A later reset already ran today: this older one would undo it (and every change since).
							result = $"superseded: a later staffing reset already ran for scheduled task {item.ScheduledTask.ScheduledTaskId}";
						}
						else if (staffing.HasValue)
						{
							// Active members only (hidden members are left alone, like every other sweep); one failure doesn't stop the rest.
							var users = await departmentsService.GetAllUsersForDepartment(item.ScheduledTask.DepartmentId, false);

							foreach (var user in users)
							{
								// A member whose own later scheduled change already ran today keeps it.
								if (item.SupersededUserIds.Contains(user.UserId ?? string.Empty))
									continue;

								try
								{
									await userStateService.CreateUserState(user.UserId, item.ScheduledTask.DepartmentId, staffing.Value, $"Department Staffing Reset {item.ScheduledTask.ScheduledTaskId}", autoGenerated: true);
								}
								catch (Exception ex)
								{
									Logging.LogException(ex, $"Department Staffing Reset {item.ScheduledTask.ScheduledTaskId}: user {user.UserId}");
								}
							}
						}
						else
						{
							// The department's configuration, not a fault: Department Settings shows it beside the reset (no Sentry event).
							Logging.LogWarning($"Department Staffing Reset {item.ScheduledTask.ScheduledTaskId}: '{item.ScheduledTask.Data}' matches none of department {item.ScheduledTask.DepartmentId}'s staffing levels; nobody was reset.");
						}
					}
				}
				catch (Exception ex)
				{
					// No completion log: a later pass retries the occurrence within the catch-up window (same local day only).
					Logging.LogException(ex);
					success = false;
					result = ex.ToString();
				}

				// A superseded occurrence is resolved too: it is logged, so it is not retried.
				if (success)
					await scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
			}

			return new Tuple<bool, string>(success, result);
		}
	}
}
