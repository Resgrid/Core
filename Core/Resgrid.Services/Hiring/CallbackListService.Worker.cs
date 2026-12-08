using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;

namespace Resgrid.Services
{
	// The worker pass (rides worker 106 with the vacancy service): scheduled resets, membership sync and the weekly ledger verify. Escalation,
	// posting awards and auto-start live in the vacancy service (they act on campaigns).
	public partial class CallbackListService
	{
		/// <summary>The minute of each ten the membership sync runs on.</summary>
		public const int SyncMinute = 2;

		/// <summary>The minute of each hour the ledger verify runs on.</summary>
		public const int VerifyMinute = 35;

		/// <summary>A department's charge ledger is verified again after this long.</summary>
		public static readonly TimeSpan VerifyEvery = TimeSpan.FromDays(7);

		public async Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var changes = 0;
			var licensed = new Dictionary<int, bool>();
			async Task<bool> LicensedAsync(int departmentId)
			{
				if (!licensed.TryGetValue(departmentId, out var on))
					licensed[departmentId] = on = await IsLicensedAsync(departmentId);
				return on;
			}

			changes += await Step("scheduled resets", () => ResetDueAsync(nowUtc, LicensedAsync, cancellationToken));
			if (nowUtc.Minute % 10 == SyncMinute)
				changes += await Step("membership sync", () => SyncAllAsync(nowUtc, LicensedAsync, cancellationToken));
			if (nowUtc.Minute == VerifyMinute)
				changes += await Step("ledger verify", () => VerifyDueAsync(nowUtc, cancellationToken));
			return changes;
		}

		private static async Task<int> Step(string name, Func<Task<int>> step)
		{
			try
			{
				return await step();
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Hiring assistant worker: the {name} step failed.");
				return 0;
			}
		}

		/// <summary>
		/// Lists whose scheduled reset is due: one host claims each (the next reset moves first), then resets it. Read-only (lapsed) departments
		/// wait: the overdue reset runs once the add-on is back in force.
		/// </summary>
		private async Task<int> ResetDueAsync(DateTime nowUtc, Func<int, Task<bool>> licensedAsync, CancellationToken cancellationToken)
		{
			var done = 0;
			foreach (var list in await _lists.GetResetDueAsync(nowUtc, cancellationToken) ?? new List<CallbackList>())
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (list == null || !list.IsActive || !await licensedAsync(list.DepartmentId))
					continue;
				try
				{
					var department = await _departments.GetDepartmentByIdAsync(list.DepartmentId, false);
					var next = NextResetUtc(PolicyOf(list), department, nowUtc.AddMinutes(1));
					if (!await _lists.TryClaimResetAsync(list.DepartmentId, list.CallbackListId, list.NextResetOnUtc, next, nowUtc, cancellationToken))
						continue;
					if (await ResetAsync(list, CallbackResetReasons.Scheduled, null, nowUtc, null, cancellationToken) != null)
						done++;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Hiring assistant worker: list {list.CallbackListId} could not be reset.");
				}
			}
			return done;
		}

		/// <summary>Brings every active list of licensed departments up to its eligible members (placements, removals, re-seeds).</summary>
		private async Task<int> SyncAllAsync(DateTime nowUtc, Func<int, Task<bool>> licensedAsync, CancellationToken cancellationToken)
		{
			var lists = 0;
			foreach (var departmentId in await _lists.GetDepartmentIdsWithActiveListsAsync(cancellationToken) ?? new List<int>())
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (!await licensedAsync(departmentId))
					continue;
				foreach (var list in (await _lists.GetForDepartmentAsync(departmentId, false) ?? new List<CallbackList>()).Where(l => l != null && l.IsActive))
				{
					try
					{
						await StateAsync(list, nowUtc, true, null, cancellationToken);
						lists++;
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Hiring assistant worker: list {list.CallbackListId} could not be synced.");
					}
				}
			}
			return lists;
		}

		/// <summary>Verifies the charge ledger of departments not verified for a week (a bounded number per pass).</summary>
		private async Task<int> VerifyDueAsync(DateTime nowUtc, CancellationToken cancellationToken)
		{
			var verified = 0;
			foreach (var departmentId in await _ledger.GetDepartmentIdsAsync(cancellationToken) ?? new List<int>())
			{
				if (verified >= VerifyDepartmentsPerPass)
					break;
				cancellationToken.ThrowIfCancellationRequested();
				var checkpoint = await _checkpoints.GetAsync(departmentId);
				if (checkpoint != null && checkpoint.VerifiedOn > nowUtc - VerifyEvery)
					continue;
				try
				{
					await VerifyDepartmentChainAsync(departmentId, nowUtc, cancellationToken);
					verified++;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Hiring assistant worker: the charge ledger of department {departmentId} could not be verified.");
				}
			}
			return verified;
		}
	}
}
