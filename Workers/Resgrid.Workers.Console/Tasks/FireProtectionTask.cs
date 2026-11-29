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
	/// <summary>Worker 101 (FireProtectionLogic): impairment threshold alerts and missed fire-watch round escalation, every minute.</summary>
	public class FireProtectionTask : IQuidjiboHandler<FireProtectionCommand>
	{
		public string Name => "Fire Protection";
		public int Priority => 1;
		public ILogger _logger;

		public FireProtectionTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(FireProtectionCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				var result = await new FireProtectionLogic().Process(cancellationToken);

				if (result.ThresholdAlerts > 0 || result.RoundsMissed > 0 || result.EscalationsSent > 0 || result.Failures > 0)
					_logger.LogInformation("FireProtection::Departments {Departments}, threshold alerts {ThresholdAlerts}, rounds missed {RoundsMissed}, escalations sent {EscalationsSent}, failures {Failures}",
						result.Departments, result.ThresholdAlerts, result.RoundsMissed, result.EscalationsSent, result.Failures);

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
