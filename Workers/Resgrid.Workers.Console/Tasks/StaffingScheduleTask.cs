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

				await RunStaffingSchedulesAsync();

				// Second phase (shifts plan §13.6): staffing that follows the shift roster. Its own failures never stop the first phase.
				await RunShiftStaffingAsync(cancellationToken);

				// A cancelled pass stops here (the worker is stopping); the time-off phase runs on the next pass. A failure that was not a
				// cancellation still lets it run.
				if (cancellationToken.IsCancellationRequested)
					return;

				// Third phase (shifts plan §4.7, SM4): time-off leave and return staffing, and escalation of waiting requests.
				await RunTimeOffAsync(cancellationToken);

				// Availability staffing (shifts plan §4.6, SM4): the staffing level of availability windows starting now. After time off: a
				// member whose staffing was written since a window came due keeps it. Its own failures never stop the pass.
				if (!cancellationToken.IsCancellationRequested)
					await RunAvailabilityStaffingAsync(cancellationToken);

				if (cancellationToken.IsCancellationRequested)
					return;

				// Fourth phase (shifts plan §4.9, SM4): the trade ledger's reconciliation and overdue notices, at most hourly.
				await RunTradeLedgerAsync(cancellationToken);

				progress.Report(100, $"Finishing the {Name} Task");
			}
			finally
			{
				Interlocked.Exchange(ref _passRunning, 0);
			}
		}

		private async Task RunStaffingSchedulesAsync()
		{
			try
			{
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
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
				_logger.LogError(ex.ToString());
			}
		}

		private async Task RunShiftStaffingAsync(CancellationToken cancellationToken)
		{
			try
			{
				var result = await new ShiftStaffingAutomationLogic().ProcessAsync(DateTime.UtcNow, cancellationToken);

				if (result.Applied > 0 || result.Failed > 0 || result.Errored > 0 || result.Locked > 0 || result.Pruned > 0)
					_logger.LogInformation($"StaffingSchedule::Shift staffing: {result.Departments} departments, {result.Applied} applied, {result.Skipped} skipped, " +
						$"{result.Deferred} deferred, {result.Failed} failed, {result.Errored} errored, {result.Locked} locked, {result.Pruned} pruned.");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				_logger.LogInformation("StaffingSchedule::Shift staffing pass cancelled.");
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Shift staffing automation pass failed");
				_logger.LogError(ex.ToString());
			}
		}

		private async Task RunTimeOffAsync(CancellationToken cancellationToken)
		{
			try
			{
				var acted = await new TimeOffSweepLogic().ProcessAsync(DateTime.UtcNow, cancellationToken);
				if (acted > 0)
					_logger.LogInformation($"StaffingSchedule::Time off: {acted} requests acted on.");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				_logger.LogInformation("StaffingSchedule::Time off pass cancelled.");
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Time off sweep pass failed");
				_logger.LogError(ex.ToString());
			}
		}

		private async Task RunAvailabilityStaffingAsync(CancellationToken cancellationToken)
		{
			try
			{
				var applied = await new AvailabilityStaffingLogic().ProcessAsync(DateTime.UtcNow, cancellationToken);
				if (applied > 0)
					_logger.LogInformation($"StaffingSchedule::Availability: {applied} staffing levels written.");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				_logger.LogInformation("StaffingSchedule::Availability staffing pass cancelled.");
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Availability staffing pass failed");
				_logger.LogError(ex.ToString());
			}
		}

		private async Task RunTradeLedgerAsync(CancellationToken cancellationToken)
		{
			try
			{
				var result = await new ShiftTradeLedgerSweepLogic().ProcessAsync(DateTime.UtcNow, cancellationToken);
				if (result != null && (result.RowsAdded > 0 || result.Errors > 0))
					_logger.LogInformation($"StaffingSchedule::Trade ledger: {result.Departments} departments, {result.TradesChecked} trades checked, " +
						$"{result.RowsAdded} rows added ({result.Reversed} reversed, {result.OverdueNotices} overdue notices), {result.Errors} errors.");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				_logger.LogInformation("StaffingSchedule::Trade ledger pass cancelled.");
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Trade ledger sweep pass failed");
				_logger.LogError(ex.ToString());
			}
		}
	}
}
