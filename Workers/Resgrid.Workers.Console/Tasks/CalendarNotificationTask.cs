using Autofac;
using Microsoft.Extensions.Logging;
using Quidjibo.Handlers;
using Quidjibo.Misc;
using Resgrid.Model.Services;
using Resgrid.Workers.Console.Commands;
using Resgrid.Workers.Framework;
using Resgrid.Workers.Framework.Logic;
using Resgrid.Workers.Framework.Workers.CalendarNotifier;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Workers.Console.Tasks
{
	public class CalendarNotificationTask : IQuidjiboHandler<CalendarNotificationCommand>
	{
		public string Name => "Calendar Notifier";
		public int Priority => 1;
		public ILogger _logger;

		// One pass at a time in this process: an event is marked as notified after its last recipient, so an overlapping pass would
		// remind the first ones twice.
		private static int _passRunning;

		public CalendarNotificationTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(CalendarNotificationCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			if (Interlocked.CompareExchange(ref _passRunning, 1, 0) != 0)
			{
				_logger.LogInformation("CalendarNotification::Previous pass still running; this pass is skipped.");
				return;
			}

			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				//await Task.Run(async () =>
				//{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				var _calendarService = scope.Resolve<ICalendarService>();
				var logic = new CalendarNotifierLogic();

				var calendarItems = await _calendarService.GetCalendarItemsToNotifyAsync(DateTime.UtcNow);

				if (calendarItems != null)
				{
					_logger.LogInformation("CalendarNotification::Calendar Items to Notify: " + calendarItems.Count);

					foreach (var calendarItem in calendarItems)
					{
						var qi = new CalendarNotifierQueueItem();
						qi.CalendarItem = calendarItem;

						_logger.LogInformation("CalendarNotification::Processing Notification for CalendarId:" + qi.CalendarItem.CalendarItemId);

						Tuple<bool, string> result;
						try
						{
							result = await logic.Process(qi);
						}
						catch (Exception ex)
						{
							// One event that cannot be processed must not keep the other departments' reminders from going out.
							Resgrid.Framework.Logging.LogException(ex, $"Calendar notification failed for calendar item {qi.CalendarItem.CalendarItemId}.");
							continue;
						}

						if (result.Item1)
						{
							_logger.LogInformation($"CalendarNotification::Processed Calendar Notification {qi.CalendarItem.CalendarItemId} successfully.");
						}
						else
						{
							_logger.LogInformation($"CalendarNotification::Failed to Processed Calendar Notification {qi.CalendarItem.CalendarItemId} error {result.Item2}");
						}
					}
				}
				else
				{
					//progress.Report(6, "CalendarNotification::No Calendar Items to Notify");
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
