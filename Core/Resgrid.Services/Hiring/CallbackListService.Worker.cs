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

		/// <summary>How long a host holds a due list's reset before another host may take it again (a reset takes seconds).</summary>
		public static readonly TimeSpan ResetLease = TimeSpan.FromMinutes(15);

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
		/// Lists whose scheduled reset is due: one host claims each for <see cref="ResetLease"/> (the next reset moves to the lease's end, so no
		/// other host takes it), resets it, and only once the Reset row has committed moves the next reset on (with LastResetOn). A reset that
		/// fails, or a host that stops mid-reset, leaves the lease to run out and the list falls due again; the retry finds a Reset row already
		/// written for this period (keyed by the next reset, <see cref="CallbackListCharge.SortValue"/>) and only moves the schedule on.
		/// Read-only (lapsed) departments wait: the overdue reset runs once the add-on is back in force.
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
					var lease = new DateTime((nowUtc + ResetLease).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
					if (!await _lists.TryClaimResetAsync(list.DepartmentId, list.CallbackListId, list.NextResetOnUtc, lease, null, cancellationToken))
						continue;
					// Read again after the claim: the version moved with it, and the lease as stored is what the last step compares.
					var leased = await _lists.GetByIdForDepartmentAsync(list.DepartmentId, list.CallbackListId);
					if (leased == null || !leased.IsActive)
						continue;
					var (row, appended) = await ResetAsync(leased, CallbackResetReasons.Scheduled, null, nowUtc, null, cancellationToken, next?.Ticks);
					if (row == null)
						continue;
					await _lists.TryClaimResetAsync(leased.DepartmentId, leased.CallbackListId, leased.NextResetOnUtc, next, row.OccurredUtc, cancellationToken);
					if (appended)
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

		/// <summary>
		/// Verifies the charge ledger of departments not verified for a week (a bounded number per pass): departments with ledger rows, and
		/// departments with a checkpoint but no rows left (a ledger emptied under its checkpoint is a break the verify must see).
		/// </summary>
		private async Task<int> VerifyDueAsync(DateTime nowUtc, CancellationToken cancellationToken)
		{
			var verified = 0;
			var departments = new SortedSet<int>(await _ledger.GetDepartmentIdsAsync(cancellationToken) ?? new List<int>());
			departments.UnionWith(await _checkpoints.GetDepartmentIdsAsync(cancellationToken) ?? new List<int>());
			foreach (var departmentId in departments)
			{
				if (verified >= VerifyDepartmentsPerPass)
					break;
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					// Inside the department's try: a checkpoint that cannot be read skips this department, not the rest of the pass.
					var checkpoint = await _checkpoints.GetAsync(departmentId);
					if (checkpoint != null && checkpoint.VerifiedOn > nowUtc - VerifyEvery)
						continue;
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
