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
	/// <summary>Worker 102 (AssetLifecycleLogic): asset service due events, hourly.</summary>
	public class AssetLifecycleTask : IQuidjiboHandler<AssetLifecycleCommand>
	{
		public string Name => "Asset Lifecycle";
		public int Priority => 1;
		public ILogger _logger;

		public AssetLifecycleTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(AssetLifecycleCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			try
			{
				progress.Report(1, $"Starting the {Name} Task");
				var result = await new AssetLifecycleLogic().Process(cancellationToken);
				if (result.DueRaised > 0 || result.Failures > 0)
					_logger.LogInformation("AssetLifecycle::Departments {Departments}, due raised {DueRaised}, failures {Failures}",
						result.Departments, result.DueRaised, result.Failures);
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
