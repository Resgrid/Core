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
	/// <summary>Worker 103 (WorkforceProSweepLogic): Workforce Pro task reminders and escalation, then the add-on state announcer, every 5 minutes.</summary>
	public class WorkforceProSweepTask : IQuidjiboHandler<WorkforceProSweepCommand>
	{
		public string Name => "Workforce Pro Sweep";
		public int Priority => 1;
		public ILogger _logger;

		public WorkforceProSweepTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(WorkforceProSweepCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				var result = await new WorkforceProSweepLogic().Process(cancellationToken);

				if (result != null && !result.Item1)
					_logger.LogWarning($"WorkforceProSweep::{result.Item2}");
				else if (!string.IsNullOrWhiteSpace(result?.Item2))
					_logger.LogInformation($"WorkforceProSweep::{result.Item2}");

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
