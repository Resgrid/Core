using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.Readiness;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Worker 102 (Industrial ERT G6 RDY4-WE, hourly): raises AssetServiceDue (trigger 305) once per due date for each confirmed asset
	/// service requirement that entered its lead window, for departments with Readiness Pro. Starts from a query of departments with such
	/// rows, never a sweep of every department.
	/// </summary>
	public class AssetLifecycleLogic
	{
		public async Task<AssetLifecycleSweepResult> Process(CancellationToken cancellationToken = default)
		{
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			return await Process(scope.Resolve<IAssetLifecycleService>(), DateTime.UtcNow, cancellationToken);
		}

		public static async Task<AssetLifecycleSweepResult> Process(IAssetLifecycleService service, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			try { return await service.SweepAsync(utcNow, cancellationToken) ?? new AssetLifecycleSweepResult(); }
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
			catch (Exception ex) { Logging.LogException(ex); return new AssetLifecycleSweepResult { Failures = 1 }; }
		}
	}
}
