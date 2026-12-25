using Autofac;
using Microsoft.Extensions.Logging;
using Quidjibo.Handlers;
using Quidjibo.Misc;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Workers.Console.Commands;
using Resgrid.Workers.Framework;
using Resgrid.Workers.Framework.Logic;
using Resgrid.Workers.Framework.Workers.ReportDelivery;
using Serilog.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver.Linq;
using Resgrid.Framework;

namespace Resgrid.Workers.Console.Tasks
{
	public class ReportDeliveryTask : IQuidjiboHandler<ReportDeliveryTaskCommand>
	{
		public string Name => "Report Delivery";
		public int Priority => 1;
		public ILogger _logger;

		// The pass runs every 5 minutes; anything due before the next pass is picked up now.
		private static readonly TimeSpan LookAhead = new TimeSpan(0, 5, 30);

		// One pass at a time in this process: a pass overlapping a slow one would see a report it has not logged yet and send it twice.
		private static int _passRunning;

		// A failed delivery is tried again on the next passes, but not on every one of the catch-up window: a report that cannot be built
		// stays that way, and if only the run log cannot be written each try mails the report again.
		private const int MaxAttempts = 3;
		private static readonly Dictionary<(int TaskId, DateTime Occurrence), int> Attempts = new Dictionary<(int TaskId, DateTime Occurrence), int>();

		public ReportDeliveryTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(ReportDeliveryTaskCommand command, IQuidjiboProgress progress,
			CancellationToken cancellationToken)
		{
			if (Interlocked.CompareExchange(ref _passRunning, 1, 0) != 0)
			{
				_logger.LogInformation("ReportDelivery::Previous pass still running; this pass is skipped.");
				return;
			}

			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				var _scheduledTasksService = scope.Resolve<IScheduledTasksService>();
				var logic = new ReportDeliveryLogic(scope);

				// Not yet delivered on the department's local day (the run log), as the staffing and status schedules work.
				var allItems = await _scheduledTasksService.GetAllUpcomingOrRecurringReportDeliveryTasksAsync();

				var items = new List<(ScheduledTask ScheduledTask, Department Department, string Email, DateTime Occurrence)>();
				if (allItems != null && allItems.Any())
				{
					var utcNow = DateTime.UtcNow;
					var catchUp = TimeSpan.FromMinutes(Math.Max(0, Resgrid.Config.WorkerConfig.ScheduledTaskCatchUpMinutes));

					foreach (var st in allItems)
					{
						var department = new Department();
						department.DepartmentId = st.DepartmentId;
						department.TimeZone = st.DepartmentTimeZone;

						var occurrence = st.GetDueOccurrence(department, utcNow, LookAhead, catchUp);

						if (occurrence.HasValue && CountAttempt(st.ScheduledTaskId, occurrence.Value))
							items.Add((st, department, st.UserEmailAddress, occurrence.Value));
					}

					if (items.Any())
					{
						_logger.LogInformation("ReportDelivery::Reports to Deliver: " + items.Count());

						foreach (var i in items)
						{
							var qi = new ReportDeliveryQueueItem();
							qi.ScheduledTask = i.ScheduledTask;
							qi.Department = i.Department;
							qi.Email = i.Email;

							_logger.LogInformation("ReportDelivery::Processing Report:" +
							                       qi.ScheduledTask.ScheduledTaskId);

							var result = await logic.Process(qi);

							if (result.Item1)
							{
								_logger.LogInformation(
									$"ReportDelivery::Processed Report {qi.ScheduledTask.ScheduledTaskId} successfully.");
							}
							else
							{
								_logger.LogInformation(
									$"ReportDelivery::Failed to Process report {qi.ScheduledTask.ScheduledTaskId} error {result.Item2}");
							}
						}
					}
				}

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

		/// <summary>False once an occurrence was tried <see cref="MaxAttempts"/> times. Only called within a pass, so one thread at a time.</summary>
		private static bool CountAttempt(int scheduledTaskId, DateTime occurrence)
		{
			foreach (var old in Attempts.Keys.Where(x => x.Occurrence < DateTime.UtcNow.AddDays(-2)).ToList())
				Attempts.Remove(old);

			var key = (scheduledTaskId, occurrence);
			Attempts.TryGetValue(key, out var tried);
			if (tried >= MaxAttempts)
				return false;

			Attempts[key] = tried + 1;
			return true;
		}
	}
}
