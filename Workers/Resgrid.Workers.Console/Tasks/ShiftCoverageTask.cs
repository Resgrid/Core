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
	/// <summary>Worker 105 (ShiftCoverageLogic): the look-ahead coverage analyzer and shortfall alerts (Shifts SM4), hourly.</summary>
	public class ShiftCoverageTask : IQuidjiboHandler<ShiftCoverageCommand>
	{
		public string Name => "Shift Coverage";
		public int Priority => 1;
		public ILogger _logger;

		public ShiftCoverageTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(ShiftCoverageCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				var result = await new ShiftCoverageLogic().Process(cancellationToken);

				if (result != null && !result.Item1)
					_logger.LogWarning($"ShiftCoverage::{result.Item2}");
				else if (!string.IsNullOrWhiteSpace(result?.Item2))
					_logger.LogInformation($"ShiftCoverage::{result.Item2}");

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
