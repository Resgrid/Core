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
	public class StaffingScheduleTask : IQuidjiboHandler<Commands.StaffingScheduleCommand>
	{
		public string Name => "Staffing Scheduler";
		public int Priority => 1;
		public ILogger _logger;

		// The pass runs every 5 minutes; anything due before the next pass is picked up now.
		private static readonly TimeSpan LookAhead = new TimeSpan(0, 5, 30);

		// One pass at a time in this process: with catch-up, a pass overlapping a slow one could see a task the slow pass has not
		// logged yet and run it twice. A skipped pass costs nothing; the next one catches up.
		private static int _passRunning;

		public StaffingScheduleTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(Commands.StaffingScheduleCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			if (Interlocked.CompareExchange(ref _passRunning, 1, 0) != 0)
			{
				_logger.LogInformation("StaffingSchedule::Previous pass still running; this pass is skipped.");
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
				var logic = new StaffingScheduleLogic();

				var allDepartments = await _departmentsService.GetAllAsync();
				// Upcoming: no run logged for the task's local day yet; RanToday: already run that day (they decide what a late occurrence supersedes).
				var (allItems, ranToday) = await _scheduledTasksService.GetStaffingScheduledTasksForLocalDayAsync();

				if (allItems != null && allItems.Any())
				{
					// Due now: up to 5 minutes 30 seconds ahead, or passed earlier on the department's local day within the catch-up window
					// (a missed tick, lock deferral or failed attempt runs late instead of never). Oldest occurrence first, so a member's latest
					// change is applied last; an occurrence a later change that already ran today would undo is logged and skipped (DueItems).
					var utcNow = DateTime.UtcNow;
					var catchUp = TimeSpan.FromMinutes(Math.Max(0, Resgrid.Config.WorkerConfig.ScheduledTaskCatchUpMinutes));
					var items = StaffingScheduleLogic.DueItems(allItems, ranToday, allDepartments, utcNow, LookAhead, catchUp);

					if (items != null && items.Any())
					{
						_logger.LogInformation("StaffingSchedule::Staffing Levels to Change: " + items.Count());

						foreach (var qi in items)
						{
							_logger.LogInformation("StaffingSchedule::Processing Staffing Schedule:" + qi.ScheduledTask.ScheduledTaskId);

							var result = await logic.Process(qi);

							if (result.Item1)
							{
								_logger.LogInformation($"StaffingSchedule::Processed Staffing Schedule {qi.ScheduledTask.ScheduledTaskId} successfully.");
							}
							else
							{
								_logger.LogInformation($"StaffingSchedule::Failed to Process staffing schedule {qi.ScheduledTask.ScheduledTaskId} error {result.Item2}");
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
