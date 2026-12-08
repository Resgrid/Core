using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Worker 104 (Shifts SM3, daily): extends every active rotation binding to its horizon (days from tomorrow on; today and past days are
	/// never added or removed) and writes each rotation shift's relief (Kelly) days ahead. A binding a pattern edit could not finish gets that
	/// edit's removals (days nobody signed up for). Departments with Shifts.Rotations off are skipped. Every write is
	/// idempotent (a day the shift has is not added again; relief days are unique per rule, member and date), so two hosts running it
	/// record once. Runs in its own lifetime scope; each binding fails on its own.
	/// </summary>
	public class RotationGenerationLogic
	{
		public async Task<Tuple<bool, string>> Process(CancellationToken cancellationToken)
		{
			try
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				return await Process(scope.Resolve<IShiftRotationService>(), DateTime.UtcNow, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return new Tuple<bool, string>(false, ex.ToString());
			}
		}

		/// <summary>The testable core: one generation pass with the given service and clock.</summary>
		public static async Task<Tuple<bool, string>> Process(IShiftRotationService rotations, DateTime utcNow, CancellationToken cancellationToken)
		{
			var result = await rotations.GenerateAllAsync(utcNow, cancellationToken);
			var message = $"Rotations: {result.Bindings} bindings, {result.DaysAdded} days added, {result.ReliefDaysWritten} relief days, {result.Failures} failures";
			return new Tuple<bool, string>(result.Failures == 0, message);
		}
	}
}
