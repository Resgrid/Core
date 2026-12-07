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
	/// <summary>Worker 104 (RotationGenerationLogic): rolling rotation day generation and relief days (Shifts SM3), daily.</summary>
	public class RotationGenerationTask : IQuidjiboHandler<RotationGenerationCommand>
	{
		public string Name => "Rotation Generation";
		public int Priority => 1;
		public ILogger _logger;

		public RotationGenerationTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(RotationGenerationCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				var result = await new RotationGenerationLogic().Process(cancellationToken);

				if (result != null && !result.Item1)
					_logger.LogWarning($"RotationGeneration::{result.Item2}");
				else if (!string.IsNullOrWhiteSpace(result?.Item2))
					_logger.LogInformation($"RotationGeneration::{result.Item2}");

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
