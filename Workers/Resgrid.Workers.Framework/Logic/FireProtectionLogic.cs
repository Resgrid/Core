using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Worker 101 (Industrial ERT G3 FW1/FW2, every minute): impairments whose out-of-service time reached the threshold in a rolling 24
	/// hours (one alert and trigger 300 each), and fire watches with a round past its grace (trigger 303 once per miss, then the escalation
	/// ladder: watchers, supervisor, lead or control room, page group, one step every StepMinutes). Starts from a query of departments with
	/// an open impairment or an active watch, never a sweep of every department. The flag Readiness.FireWatch is the kill switch.
	/// </summary>
	public class FireProtectionLogic
	{
		public async Task<FireProtectionSweepResult> Process(CancellationToken cancellationToken = default)
		{
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			return await Process(scope.Resolve<IFireProtectionService>(), DateTime.UtcNow, cancellationToken);
		}

		public static async Task<FireProtectionSweepResult> Process(IFireProtectionService service, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			try
			{
				return await service.SweepAsync(utcNow, cancellationToken) ?? new FireProtectionSweepResult();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return new FireProtectionSweepResult { Failures = 1 };
			}
		}
	}
}
