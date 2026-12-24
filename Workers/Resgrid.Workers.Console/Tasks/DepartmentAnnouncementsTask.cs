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
	/// <summary>Worker 110 (DepartmentAnnouncementsLogic): sends the push of announcements that have started, every minute.</summary>
	public class DepartmentAnnouncementsTask : IQuidjiboHandler<DepartmentAnnouncementsCommand>
	{
		public string Name => "Department Announcements";
		public int Priority => 1;
		public ILogger _logger;

		public DepartmentAnnouncementsTask(ILogger logger)
		{
			_logger = logger;
		}

		public async Task ProcessAsync(DepartmentAnnouncementsCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			try
			{
				progress.Report(1, $"Starting the {Name} Task");

				var result = await new DepartmentAnnouncementsLogic().Process(cancellationToken);

				if (result != null && !result.Item1)
					_logger.LogWarning($"DepartmentAnnouncements::{result.Item2}");
				else if (!string.IsNullOrWhiteSpace(result?.Item2))
					_logger.LogInformation($"DepartmentAnnouncements::{result.Item2}");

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
