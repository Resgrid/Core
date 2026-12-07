using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Shifts SM4 availability's worker phase: rides the staffing schedule command (7, every 5 minutes) beside the time-off sweep. Writes the
	/// staffing level of availability windows (converted Staffing Schedules among them) whose occurrence starts in the scheduler's look-ahead
	/// and catch-up interval. Runs in its own lifetime scope (a worker has no request scope); the service fails each department on its own.
	/// </summary>
	public class AvailabilityStaffingLogic
	{
		public async Task<int> ProcessAsync(DateTime utcNow, CancellationToken cancellationToken)
		{
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			return await scope.Resolve<IMemberAvailabilityService>().ApplyStaffingLevelsAsync(utcNow, cancellationToken);
		}
	}
}
