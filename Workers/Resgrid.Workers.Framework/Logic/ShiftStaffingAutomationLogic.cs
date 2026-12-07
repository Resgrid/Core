using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>What one shift staffing pass did across departments.</summary>
	public sealed class ShiftStaffingAutomationPassResult
	{
		public int Departments { get; set; }

		/// <summary>
		/// Departments skipped, or stopped before a staffing write, because an ADP department lock is held (they catch up on a later pass).
		/// </summary>
		public int Locked { get; set; }

		/// <summary>Departments whose pass threw.</summary>
		public int Errored { get; set; }

		public int Applied { get; set; }

		public int Skipped { get; set; }

		public int Deferred { get; set; }

		public int Failed { get; set; }

		public int Pruned { get; set; }
	}

	/// <summary>
	/// Shift-driven staffing's worker phase (shifts plan §13.6): rides the staffing schedule command (7, every 5 minutes) after the
	/// scheduled staffing changes. Each department runs in its own lifetime scope, so one department's unit of work or failure never
	/// reaches another; a department under an ADP lock is skipped and caught up later (the department's pass also checks the lock before
	/// each staffing write, for a lock taken while it runs). Closed history is pruned once a day, in batches until none is left.
	/// </summary>
	public class ShiftStaffingAutomationLogic
	{
		private static readonly TimeSpan PruneEvery = TimeSpan.FromDays(1);
		private static DateTime _lastPruneUtc = DateTime.MinValue;

		public async Task<ShiftStaffingAutomationPassResult> ProcessAsync(DateTime utcNow, CancellationToken cancellationToken)
		{
			List<int> departmentIds;
			using (var scope = Bootstrapper.GetKernel().BeginLifetimeScope())
			{
				departmentIds = await scope.Resolve<IShiftStaffingAutomationService>().GetDepartmentIdsToRunAsync(cancellationToken);
			}

			var result = await RunDepartmentsAsync(departmentIds, DepartmentLockGuard.IsDepartmentLockedAsync, async departmentId =>
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				return await scope.Resolve<IShiftStaffingAutomationService>().RunDepartmentAsync(departmentId, utcNow, cancellationToken);
			}, cancellationToken);

			if (utcNow - _lastPruneUtc >= PruneEvery)
			{
				try
				{
					using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
					result.Pruned = await scope.Resolve<IShiftStaffingAutomationService>().PruneAsync(utcNow, cancellationToken);
					_lastPruneUtc = utcNow;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "Shift staffing automation: prune failed");
				}
			}

			return result;
		}

		/// <summary>Runs each department in turn; a locked department is skipped and one department's failure never stops the rest.</summary>
		public static async Task<ShiftStaffingAutomationPassResult> RunDepartmentsAsync(IEnumerable<int> departmentIds, Func<int, Task<bool>> isLocked,
			Func<int, Task<ShiftStaffingAutomationRunResult>> runDepartment, CancellationToken cancellationToken)
		{
			var result = new ShiftStaffingAutomationPassResult();

			foreach (var departmentId in departmentIds ?? new List<int>())
			{
				cancellationToken.ThrowIfCancellationRequested();
				result.Departments++;

				if (await isLocked(departmentId))
				{
					result.Locked++;
					continue;
				}

				try
				{
					var run = await runDepartment(departmentId);
					if (run == null)
						continue;

					result.Applied += run.Applied;
					result.Skipped += run.Skipped;
					result.Deferred += run.Deferred;
					result.Failed += run.Failed;
					if (run.Locked)
						result.Locked++;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					result.Errored++;
					Logging.LogException(ex, $"Shift staffing automation: department {departmentId} pass failed");
				}
			}

			return result;
		}
	}
}
