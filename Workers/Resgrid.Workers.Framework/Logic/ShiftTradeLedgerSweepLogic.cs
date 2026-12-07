using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Shifts SM4 trade ledger's worker phase: rides the staffing schedule command (7, every 5 minutes) after time off, at most once an hour
	/// in a process. Brings recent trades and the ledger in line (records a completed trade the trade screens missed, reverses rows whose trade
	/// is gone) and records an overdue notice once per debt past the department's repayment window, raising TradeLedgerOverdue (337). Every
	/// write is idempotent (unique entry keys), so two hosts running it record once. Runs in its own lifetime scope; the service fails each
	/// department on its own.
	/// </summary>
	public class ShiftTradeLedgerSweepLogic
	{
		/// <summary>How often a process sweeps.</summary>
		public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

		private static long _lastRunTicks;

		/// <summary>The sweep's result, or null when this process swept less than <see cref="Interval"/> ago.</summary>
		public async Task<ShiftTradeLedgerSweepResult> ProcessAsync(DateTime utcNow, CancellationToken cancellationToken)
		{
			var last = Interlocked.Read(ref _lastRunTicks);
			if (last > 0 && utcNow.Ticks - last < Interval.Ticks)
				return null;
			if (Interlocked.CompareExchange(ref _lastRunTicks, utcNow.Ticks, last) != last)
				return null;

			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			return await scope.Resolve<IShiftTradeLedgerService>().SweepAsync(utcNow, cancellationToken);
		}
	}
}
