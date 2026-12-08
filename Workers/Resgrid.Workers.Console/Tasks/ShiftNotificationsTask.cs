using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Quidjibo.Handlers;
using Quidjibo.Misc;
using Resgrid.Workers.Console.Commands;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Workers.Console.Tasks
{
	/// <summary>Worker 107 (ShiftNotificationsLogic): Shifts SM1 held and digest notices, the lead reminder and ShiftDayStarting, every 5 minutes.</summary>
	public class ShiftNotificationsTask : IQuidjiboHandler<ShiftNotificationsCommand>
	{
		public string Name => "Shift Notifications";
		public int Priority => 1;
		public ILogger _logger;

		public ShiftNotificationsTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(ShiftNotificationsCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				var result = await new ShiftNotificationsLogic().Process(cancellationToken);

				if (result != null && !result.Item1)
					_logger.LogWarning($"ShiftNotifications::{result.Item2}");
				else if (!string.IsNullOrWhiteSpace(result?.Item2))
					_logger.LogInformation($"ShiftNotifications::{result.Item2}");

				progress.Report(100, $"Finishing the {Name} Task");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
				_logger.LogError(ex.ToString());
			}
		}
	}
}
