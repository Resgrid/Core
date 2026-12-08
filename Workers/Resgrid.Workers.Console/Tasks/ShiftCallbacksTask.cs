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
	/// <summary>Worker 106 (ShiftCallbacksLogic): Shifts SM5 callback campaigns, vacancies and recall, every minute.</summary>
	public class ShiftCallbacksTask : IQuidjiboHandler<ShiftCallbacksCommand>
	{
		public string Name => "Shift Callbacks";
		public int Priority => 1;
		public ILogger _logger;

		public ShiftCallbacksTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(ShiftCallbacksCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				var result = await new ShiftCallbacksLogic().Process(cancellationToken);

				if (result != null && !result.Item1)
					_logger.LogWarning($"ShiftCallbacks::{result.Item2}");
				else if (!string.IsNullOrWhiteSpace(result?.Item2))
					_logger.LogInformation($"ShiftCallbacks::{result.Item2}");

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
