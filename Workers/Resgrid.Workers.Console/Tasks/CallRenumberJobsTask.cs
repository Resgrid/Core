using System.Threading;
using System.Threading.Tasks;
using Quidjibo.Handlers;
using Quidjibo.Misc;
using Resgrid.Workers.Console.Commands;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Workers.Console.Tasks
{
	public sealed class CallRenumberJobsTask : IQuidjiboHandler<CallRenumberJobsCommand>
	{
		public string Name => "Call Renumbering Jobs";
		public int Priority => 1;
		public async Task ProcessAsync(CallRenumberJobsCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
		{
			var processed = await new CallRenumberJobsLogic().ProcessAsync(cancellationToken);
			progress?.Report(100, $"Processed {processed} numbering job steps.");
		}
	}
}
