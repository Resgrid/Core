using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Worker 105 (Shifts SM4, hourly): the look-ahead coverage analyzer. For every department with shift days in the next week (or an open
	/// alert) and Shifts.Coverage on, analyzes the shift days that have not started, upserts the shortfall alerts by fingerprint (one row per
	/// department and need, so two hosts write once), resolves filled ones, sends the scheduler digest once per new alert and raises
	/// ShiftUnderstaffed / ShiftCoverageRestored. Runs in its own lifetime scope; each department fails on its own.
	/// </summary>
	public class ShiftCoverageLogic
	{
		public async Task<Tuple<bool, string>> Process(CancellationToken cancellationToken)
		{
			try
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				return await Process(scope.Resolve<IShiftCoverageService>(), DateTime.UtcNow, cancellationToken);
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

		/// <summary>The testable core: one analyzer pass with the given service and clock.</summary>
		public static async Task<Tuple<bool, string>> Process(IShiftCoverageService coverage, DateTime utcNow, CancellationToken cancellationToken)
		{
			var changed = await coverage.RunAsync(utcNow, cancellationToken);
			return new Tuple<bool, string>(true, $"Coverage: {changed} alerts changed");
		}
	}
}
