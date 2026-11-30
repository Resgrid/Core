using Autofac;
using Microsoft.Extensions.Logging;
using Quidjibo.Handlers;
using Quidjibo.Misc;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Workers.Framework;
using Resgrid.Workers.Framework.Logic;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Workers.Console.Tasks
{
	public class StatusScheduleTask : IQuidjiboHandler<Commands.StatusScheduleCommand>
	{
		public string Name => "Status Scheduler";
		public int Priority => 1;
		public ILogger _logger;

		// The pass runs every 5 minutes; anything due before the next pass is picked up now.
		private static readonly TimeSpan LookAhead = new TimeSpan(0, 5, 30);

		// One pass at a time in this process: with catch-up, a pass overlapping a slow one could see a task the slow pass has not
		// logged yet and run it twice. A skipped pass costs nothing; the next one catches up.
		private static int _passRunning;

		public StatusScheduleTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(Commands.StatusScheduleCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			if (Interlocked.CompareExchange(ref _passRunning, 1, 0) != 0)
			{
				_logger.LogInformation("StatusSchedule::Previous pass still running; this pass is skipped.");
				return;
			}

			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				//await Task.Run(async () =>
				//{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				var _departmentsService = scope.Resolve<IDepartmentsService>();
				var _scheduledTasksService = scope.Resolve<IScheduledTasksService>();
				var logic = new StatusScheduleLogic();

				var allDepartments = await _departmentsService.GetAllAsync();
				var allItems = await _scheduledTasksService.GetAllUpcomingStatusScheduledTasksAsync();

				if (allItems != null && allItems.Any())
				{
					// Due now: up to 5 minutes 30 seconds ahead, or passed earlier on the department's local day within the catch-up window
					// (a missed tick, lock deferral or failed attempt runs late instead of never). allItems has no run logged for that local day.
					var utcNow = DateTime.UtcNow;
					var catchUp = TimeSpan.FromMinutes(Math.Max(0, Resgrid.Config.WorkerConfig.ScheduledTaskCatchUpMinutes));
					var items = (from st in allItems
								 let department = allDepartments.FirstOrDefault(x => x.DepartmentId == st.DepartmentId)
								 let runTime = st.GetDueOccurrence(department, utcNow, LookAhead, catchUp)
								 where runTime.HasValue
								 select new
								 {
									 ScheduledTask = st,
									 Department = department
								 }).ToList();

					if (items != null && items.Any())
					{
						_logger.LogInformation("StatusSchedule::Status Levels to Change: " + items.Count());

						foreach (var i in items)
						{
							var qi = new StatusScheduleQueueItem();
							qi.ScheduledTask = i.ScheduledTask;
							qi.Department = i.Department;

							_logger.LogInformation("StatusSchedule::Processing Status Schedule:" + qi.ScheduledTask.ScheduledTaskId);

							var result = await logic.Process(qi);

							if (result.Item1)
							{
								_logger.LogInformation($"StatusSchedule::Processed Status Schedule {qi.ScheduledTask.ScheduledTaskId} successfully.");
							}
							else
							{
								_logger.LogInformation($"StatusSchedule::Failed to Process status schedule {qi.ScheduledTask.ScheduledTaskId} error {result.Item2}");
							}
						}
					}

				}
				//}, cancellationToken);

				progress.Report(100, $"Finishing the {Name} Task");
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
				_logger.LogError(ex.ToString());
			}
			finally
			{
				Interlocked.Exchange(ref _passRunning, 0);
			}
		}
	}
}
