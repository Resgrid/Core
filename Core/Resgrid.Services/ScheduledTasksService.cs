using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Providers;

namespace Resgrid.Services
{
	public class ScheduledTasksService : IScheduledTasksService
	{
		private static string CacheKey = "AllScheduledTasks";
		private static TimeSpan CacheLength = TimeSpan.FromDays(14);

		private readonly IScheduledTasksRepository _scheduledTaskRepository;
		private readonly IScheduledTaskLogsRepository _scheduledTaskLogRepository;
		private readonly IDepartmentsService _departmentsService;
		private readonly ICacheProvider _cacheProvider;

		public ScheduledTasksService(IScheduledTasksRepository scheduledTaskRepository, IScheduledTaskLogsRepository scheduledTaskLogRepository,
			IDepartmentsService departmentsService, ICacheProvider cacheProvider)
		{
			_scheduledTaskRepository = scheduledTaskRepository;
			_scheduledTaskLogRepository = scheduledTaskLogRepository;
			_departmentsService = departmentsService;
			_cacheProvider = cacheProvider;
		}

		public async Task<List<ScheduledTask>> GetScheduledStaffingTasksForUserAsync(string userId)
		{
			return (from st in await GetAllScheduledTasksAsync()
							where st.UserId == userId && st.TaskType == (int)TaskTypes.UserStaffingLevel
							select st).ToList();
		}

		public async Task<List<ScheduledTask>> GetScheduledReportingTasksForUserAsync(string userId)
		{
			return (from st in await GetAllScheduledTasksAsync()
							where st.UserId == userId && st.TaskType == (int)TaskTypes.ReportDelivery
							select st).ToList();
		}

		public async Task<ScheduledTask> SaveScheduledTaskAsync(ScheduledTask scheduledTask, CancellationToken cancellationToken = default(CancellationToken))
		{
			var saved = await _scheduledTaskRepository.SaveOrUpdateAsync(scheduledTask, cancellationToken);

			InvalidateScheduledTasksCache();

			return saved;
		}

		public async Task<ScheduledTask> GetScheduledTaskByIdAsync(int scheduledTaskId)
		{
			return await _scheduledTaskRepository.GetByIdAsync(scheduledTaskId);
		}

		public async Task<List<ScheduledTask>> GetScheduledTasksByUserTypeAsync(string userId, int taskType)
		{
			return (from st in await GetAllScheduledTasksAsync()
							where st.UserId == userId && st.TaskType == taskType
							select st).ToList();
		}

		public async Task<bool> DeleteDepartmentStaffingResetJobAsync(int departmentId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);

			// TODO: Possible bug here, if they change the managing user after setting up a job, it will miss here
			var tasks = (from st in await _scheduledTaskRepository.GetAllAsync()
						 where st.DepartmentId == departmentId && st.TaskType == (int)TaskTypes.DepartmentStaffingReset
					select st).ToList();

			//var tasks = GetScheduledTasksByUserType(department.ManagingUserId, (int)TaskTypes.DepartmentStaffingReset);

			foreach (var task in tasks)
			{
				await _scheduledTaskRepository.DeleteAsync(task, cancellationToken);
			}

			// Old rows carry no department and are found by the managing user. A row that names another department is that department's
			// own job, even when the same person manages both.
			var tasks2 = (from st in await _scheduledTaskRepository.GetAllAsync()
						  where st.UserId == department.ManagingUserId && st.DepartmentId == 0 && st.TaskType == (int)TaskTypes.DepartmentStaffingReset
						 select st).ToList();

			//var tasks = GetScheduledTasksByUserType(department.ManagingUserId, (int)TaskTypes.DepartmentStaffingReset);

			foreach (var task in tasks2)
			{
				await _scheduledTaskRepository.DeleteAsync(task, cancellationToken);
			}

			InvalidateScheduledTasksCache();

			return true;
		}

		public async Task<bool> DeleteDepartmentStatusResetJob(int departmentId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);

			// TODO: Possible bug here, if they change the managing user after setting up a job, it will miss here
			//var tasks = GetScheduledTasksByUserType(department.ManagingUserId, (int)TaskTypes.DepartmentStatusReset);

			// TODO: Possible bug here, if they change the managing user after setting up a job, it will miss here
			var tasks = (from st in await _scheduledTaskRepository.GetAllAsync()
						 where st.DepartmentId == departmentId && st.TaskType == (int)TaskTypes.DepartmentStatusReset
						 select st).ToList();

			//var tasks = GetScheduledTasksByUserType(department.ManagingUserId, (int)TaskTypes.DepartmentStaffingReset);

			foreach (var task in tasks)
			{
				await _scheduledTaskRepository.DeleteAsync(task, cancellationToken);
			}

			// Old rows carry no department and are found by the managing user. A row that names another department is that department's
			// own job, even when the same person manages both.
			var tasks2 = (from st in await _scheduledTaskRepository.GetAllAsync()
						  where st.UserId == department.ManagingUserId && st.DepartmentId == 0 && st.TaskType == (int)TaskTypes.DepartmentStatusReset
						  select st).ToList();

			//var tasks = GetScheduledTasksByUserType(department.ManagingUserId, (int)TaskTypes.DepartmentStaffingReset);

			foreach (var task in tasks2)
			{
				await _scheduledTaskRepository.DeleteAsync(task, cancellationToken);
			}

			InvalidateScheduledTasksCache();

			return true;
		}

		public async Task<ScheduledTask> DisabledScheduledTaskByIdAsync(int scheduledTaskId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var scheduledTask = await GetScheduledTaskByIdAsync(scheduledTaskId);

			if (scheduledTask != null)
			{
				scheduledTask.Active = false;
				return await SaveScheduledTaskAsync(scheduledTask, cancellationToken);
			}

			return null;
		}

		public async Task<ScheduledTask> EnableScheduledTaskByIdAsync(int scheduledTaskId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var scheduledTask = await GetScheduledTaskByIdAsync(scheduledTaskId);

			if (scheduledTask != null)
			{
				scheduledTask.Active = true;
				return await SaveScheduledTaskAsync(scheduledTask, cancellationToken);
			}

			return null;
		}

		public async Task<bool> DeleteScheduledTask(int scheduledTaskId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var scheduledTask = await GetScheduledTaskByIdAsync(scheduledTaskId);

			if (scheduledTask != null)
			{
				var result = await _scheduledTaskRepository.DeleteAsync(scheduledTask, cancellationToken);
				InvalidateScheduledTasksCache();
				return result;
			}

			return false;
		}

		public void InvalidateScheduledTasksCache()
		{
			_cacheProvider.Remove(CacheKey);
		}

		public async Task<List<ScheduledTask>> GetAllScheduledTasksAsync(bool bypassCache = false)
		{
			async Task<List<ScheduledTask>> getAllScheduledTasks()
			{
				var items = await _scheduledTaskRepository.GetAllAsync();

				if (items != null && items.Any())
					return items.ToList();

				return new List<ScheduledTask>();
			}


			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
				return await _cacheProvider.RetrieveAsync<List<ScheduledTask>>(CacheKey, getAllScheduledTasks, CacheLength);
			else
				return await getAllScheduledTasks();
		}

		public async Task<List<ScheduledTask>> GetAllUpcomingStaffingScheduledTasksAsync()
		{
			//var tasks = (from st in GetAllScheduledTasks()
			//						 where st.Active == true && (st.TaskType == (int)TaskTypes.DepartmentStaffingReset || st.TaskType == (int)TaskTypes.UserStaffingLevel)
			//						 select st).ToList();

			var tasks = await _scheduledTaskRepository.GetAllActiveTasksForTypesAsync(new[] { (int)TaskTypes.DepartmentStaffingReset, (int)TaskTypes.UserStaffingLevel }.ToList());

			return await GetUpcomingScheduledTasksAsync(DateTime.UtcNow, tasks.ToList());
		}

		public async Task<(List<ScheduledTask> Upcoming, List<ScheduledTask> RanToday)> GetStaffingScheduledTasksForLocalDayAsync()
		{
			// Active and inactive: a change that ran today and was deactivated afterwards still supersedes an older catch-up (RanToday), but only
			// an active task may run (Upcoming).
			var tasks = await _scheduledTaskRepository.GetAllTasksForTypesAsync(new[] { (int)TaskTypes.DepartmentStaffingReset, (int)TaskTypes.UserStaffingLevel }.ToList());

			// An empty list stays empty here (GetUpcomingScheduledTasksAsync reads every task for one).
			var list = tasks?.Where(t => t != null).ToList() ?? new List<ScheduledTask>();
			if (list.Count == 0)
				return (new List<ScheduledTask>(), new List<ScheduledTask>());

			var (upcoming, ranToday) = await ForLocalDayAsync(DateTime.UtcNow, list);
			return (upcoming.Where(t => t.Active).ToList(), ranToday);
		}

		public async Task<List<ScheduledTask>> GetAllUpcomingStatusScheduledTasksAsync()
		{
			var tasks = await _scheduledTaskRepository.GetAllActiveTasksForTypesAsync(new[] { (int)TaskTypes.DepartmentStatusReset }.ToList());

			return await GetUpcomingScheduledTasksAsync(DateTime.UtcNow, tasks.ToList());
		}

		public async Task<List<ScheduledTask>> GetUpcomingScheduledTasksAsync()
		{
			return await GetUpcomingScheduledTasksAsync(DateTime.UtcNow, null);
		}

		public async Task<List<ScheduledTask>> GetAllUpcomingOrRecurringReportDeliveryTasksAsync()
		{
			var items = await _scheduledTaskRepository.GetAllUpcomingOrRecurringReportDeliveryTasksAsync();

			// An empty list stays empty here (GetUpcomingScheduledTasksAsync reads every task for one).
			var list = items?.Where(t => t != null).ToList() ?? new List<ScheduledTask>();
			if (list.Count == 0)
				return list;

			// Without the ones already delivered on their department's local day, as for the staffing and status schedules.
			return await GetUpcomingScheduledTasksAsync(DateTime.UtcNow, list);
		}

		public async Task<bool> DeleteAllTasksForUserAsync(string userId, CancellationToken cancellationToken = default(CancellationToken))
		{
			cancellationToken.ThrowIfCancellationRequested();

			var result = await _scheduledTaskRepository.DeleteAllTasksForUserAsync(userId, cancellationToken);
			InvalidateScheduledTasksCache();

			return result;
		}

		public async Task<bool> DeleteAllTasksForUserInDepartmentAsync(string userId, int departmentId, CancellationToken cancellationToken = default(CancellationToken))
		{
			cancellationToken.ThrowIfCancellationRequested();

			var result = await _scheduledTaskRepository.DeleteAllTasksForUserInDepartmentAsync(userId, departmentId, cancellationToken);
			InvalidateScheduledTasksCache();

			return result;
		}

		public async Task<List<ScheduledTask>> GetUpcomingScheduledTasksAsync(DateTime currentTime, List<ScheduledTask> tasks)
		{
			//Logging.LogTrace("ScheduledTasksService: Entering GetUpcomingScheduledTaks");

			if (tasks == null || !tasks.Any())
			{
				tasks = (from st in await GetAllScheduledTasksAsync()
								 where st.Active == true
								 select st).ToList();
			}

			return (await ForLocalDayAsync(currentTime, tasks)).Upcoming;
		}

		/// <summary>The tasks split for their department-local day: not yet run (and due on it), and already run on it (a run log that day).</summary>
		private async Task<(List<ScheduledTask> Upcoming, List<ScheduledTask> RanToday)> ForLocalDayAsync(DateTime currentTime, List<ScheduledTask> tasks)
		{
			var upcomingTasks = new List<ScheduledTask>();
			var ranToday = new List<ScheduledTask>();

			/* A task runs at most once per DEPARTMENT-LOCAL day (SF-27): its run log counts for the local day it was written on, so
			 * the dedup no longer resets at UTC midnight, which re-ran a task early in the evening west of UTC (or after midnight east of
			 * it) and, with catch-up, would run it twice. A local day can span two or three UTC dates, so the logs come from every UTC
			 * date back to the earliest local midnight among these tasks (an hour earlier for a DST change).
			 */
			var localized = tasks.Select(x =>
			{
				var department = new Department() { TimeZone = x.DepartmentTimeZone };
				return (Item: x, Department: department, LocalNow: TimeConverterHelper.TimeConverter(currentTime, department));
			}).ToList();

			var earliestLocalDayStartUtc = currentTime;
			foreach (var item in localized)
			{
				var localDayStartUtc = currentTime - item.LocalNow.TimeOfDay - TimeSpan.FromHours(1);
				if (localDayStartUtc < earliestLocalDayStartUtc)
					earliestLocalDayStartUtc = localDayStartUtc;
			}

			var logs = new List<ScheduledTaskLog>();
			for (var utcDate = earliestLocalDayStartUtc.Date; utcDate <= currentTime.Date; utcDate = utcDate.AddDays(1))
			{
				var dayLogs = await _scheduledTaskLogRepository.GetAllLogForDateAsync(utcDate);

				if (dayLogs != null)
					logs.AddRange(dayLogs);
			}

			var logsByTask = logs.ToLookup(x => x.ScheduledTaskId);

			foreach (var (scheduledTask, department, runDate) in localized)
			{
				try
				{
					var log = logsByTask[scheduledTask.ScheduledTaskId]
						.FirstOrDefault(stl => TimeConverterHelper.TimeConverter(stl.RunDate, department).Date == runDate.Date);

					var runTime = scheduledTask.WhenShouldJobBeRun(runDate);

					// Not yet run on this local day: the scheduler then decides whether it is due now (ahead, or late within catch-up).
					if (runTime.HasValue && log == null && (!scheduledTask.AddedOn.HasValue || scheduledTask.AddedOn.Value < DateTime.UtcNow))
						upcomingTasks.Add(scheduledTask);
					else if (log != null)
						ranToday.Add(scheduledTask);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			return (upcomingTasks, ranToday);
		}

		public async Task<List<ScheduledTask>> GetUpcomingScheduledTasksByUserIdAsync(string userId)
		{
			var upcomingTasks = new List<ScheduledTask>();

			var tasks = (from st in await GetAllScheduledTasksAsync()
									 where st.Active == true && st.UserId == userId
									 select st).ToList();

			var department = await _departmentsService.GetDepartmentByUserIdAsync(userId);
			var runDate = TimeConverterHelper.TimeConverter(DateTime.UtcNow, department);

			foreach (var scheduledTask in tasks)
			{
				var log = await _scheduledTaskLogRepository.GetLogForTaskAndDateAsync(scheduledTask.ScheduledTaskId, DateTime.UtcNow);

				var runTime = scheduledTask.WhenShouldJobBeRun(runDate);

				if (runTime.HasValue)
				{
					if (scheduledTask.AddedOn.HasValue)
					{
						if (scheduledTask.AddedOn.Value < DateTime.UtcNow)
						{
							if (runTime.Value > runDate && log == null)
								upcomingTasks.Add(scheduledTask);
							else if (runTime.Value < runDate && log == null)
								upcomingTasks.Add(scheduledTask);
						}
					}
					else
					{
						if (runTime.Value > runDate && log == null)
							upcomingTasks.Add(scheduledTask);
						else if (runTime.Value < runDate && log == null)
							upcomingTasks.Add(scheduledTask);
					}
				}
			}

			return upcomingTasks;
		}

		public async Task<List<ScheduledTask>> GetUpcomingScheduledTasksByUserIdTaskTypeAsync(string userId, TaskTypes? type)
		{
			var upcomingTasks = new List<ScheduledTask>();
			var tasks = new List<ScheduledTask>();

			if (type == null)
				tasks = (from st in await GetAllScheduledTasksAsync()
								 where st.Active == true && st.UserId == userId
								 select st).ToList();
			else
				tasks = (from st in await GetAllScheduledTasksAsync()
								 where st.Active == true && st.UserId == userId && st.TaskType == (int)type.Value
								 select st).ToList();

			var department = await _departmentsService.GetDepartmentByUserIdAsync(userId);
			var runDate = TimeConverterHelper.TimeConverter(DateTime.UtcNow, department);

			foreach (var scheduledTask in tasks)
			{
				var log = await _scheduledTaskLogRepository.GetLogForTaskAndDateAsync(scheduledTask.ScheduledTaskId, DateTime.UtcNow);

				var runTime = scheduledTask.WhenShouldJobBeRun(runDate);

				if (runTime.HasValue)
				{
					if (scheduledTask.AddedOn.HasValue)
					{
						if (scheduledTask.AddedOn.Value < DateTime.UtcNow)
						{
							if (runTime.Value > runDate && log == null)
								upcomingTasks.Add(scheduledTask);
							else if (runTime.Value < runDate && log == null)
								upcomingTasks.Add(scheduledTask);
						}
					}
					else
					{
						if (runTime.Value > runDate && log == null)
							upcomingTasks.Add(scheduledTask);
						else if (runTime.Value < runDate && log == null)
							upcomingTasks.Add(scheduledTask);
					}
				}
			}

			return upcomingTasks;
		}

		public async Task<ScheduledTaskLog> CreateScheduleTaskLogAsync(ScheduledTask task, CancellationToken cancellationToken = default(CancellationToken))
		{
			var log = new ScheduledTaskLog();
			log.RunDate = DateTime.UtcNow;
			log.Successful = true;
			log.ScheduledTaskId = task.ScheduledTaskId;

			return await _scheduledTaskLogRepository.SaveOrUpdateAsync(log, cancellationToken);
		}
	}
}
