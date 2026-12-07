using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Shifts SM4 time off's worker phase: rides the staffing schedule command (7, every 5 minutes) after shift-driven staffing. Writes the
	/// time-off type's leave staffing when approved time off starts and the return staffing when it ends, and escalates requests that waited
	/// past their policy's hours to the backup approvers. Runs in its own lifetime scope (a worker has no request scope); the service fails
	/// each department on its own.
	/// </summary>
	public class TimeOffSweepLogic
	{
		public async Task<int> ProcessAsync(DateTime utcNow, CancellationToken cancellationToken)
		{
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			return await scope.Resolve<ITimeOffService>().SweepAsync(utcNow, cancellationToken);
		}
	}
}
