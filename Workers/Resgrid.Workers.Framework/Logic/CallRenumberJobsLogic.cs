using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	public sealed class CallRenumberJobsLogic
	{
		public async Task<int> ProcessAsync(CancellationToken cancellationToken)
		{
			var until = DateTime.UtcNow.AddSeconds(45);
			var processed = 0;
			while (DateTime.UtcNow < until)
			{
				cancellationToken.ThrowIfCancellationRequested();
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				if (!await scope.Resolve<ICallRenumberJobService>().ProcessNextAsync(cancellationToken))
					break;
				processed++;
			}
			return processed;
		}
	}
}
