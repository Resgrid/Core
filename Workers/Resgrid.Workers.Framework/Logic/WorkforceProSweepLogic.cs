using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>What one run of worker 103 did.</summary>
	public sealed class WorkforceProSweepRunResult
	{
		/// <summary>Departments the task sweep visited (an open task due within the horizon).</summary>
		public int TaskDepartments { get; set; }
		/// <summary>Departments skipped this run because a department operation lock (ADP migration) is held; the next tick retries.</summary>
		public int Deferred { get; set; }
		public int RemindersSent { get; set; }
		public int Escalations { get; set; }
		public int OverdueRaised { get; set; }
		public int OwnersInactive { get; set; }
		/// <summary>Departments with a Workforce Pro add-on state row the announcer checked.</summary>
		public int AddonDepartments { get; set; }
		public int Announcements { get; set; }
		/// <summary>Departments the SM11 review sweep visited (a pending review past due), and the reviews raised overdue.</summary>
		public int ReviewDepartments { get; set; }
		public int ReviewsOverdue { get; set; }
		/// <summary>Departments the SM12 shift-log sweep visited (an active log anchor), and the logs it opened for windows that started.</summary>
		public int ShiftLogDepartments { get; set; }
		public int ShiftLogsOpened { get; set; }
		/// <summary>Departments the SM7 pay sweep visited (hourly), the open timecards it rebuilt, and the leave grants and year-end expiries it posted.</summary>
		public int PayDepartments { get; set; }
		public int TimecardsRefreshed { get; set; }
		public int AccrualGrants { get; set; }
		public int YearEndEntries { get; set; }
		/// <summary>Departments the SM8 bid pass visited (every tick), and the rounds it opened, turns started, turns timed out and rounds closed.</summary>
		public int BidDepartments { get; set; }
		public int BidRoundsOpened { get; set; }
		public int BidTurnsStarted { get; set; }
		public int BidTimeouts { get; set; }
		public int BidRoundsClosed { get; set; }
		/// <summary>Departments (or page queries) that failed; each is logged and the run goes on.</summary>
		public int Failures { get; set; }

		public bool DidWork => RemindersSent > 0 || Escalations > 0 || OverdueRaised > 0 || OwnersInactive > 0 || Announcements > 0 || ReviewsOverdue > 0 || ShiftLogsOpened > 0 || TimecardsRefreshed > 0 ||
			AccrualGrants > 0 || YearEndEntries > 0 || BidRoundsOpened > 0 || BidTurnsStarted > 0 || BidTimeouts > 0 || BidRoundsClosed > 0 || Deferred > 0 || Failures > 0;

		public override string ToString() =>
			$"task departments {TaskDepartments}, reminders {RemindersSent}, escalations {Escalations}, overdue {OverdueRaised}, owners inactive {OwnersInactive}, " +
			$"deferred {Deferred}, add-on departments {AddonDepartments}, announcements {Announcements}, " +
			$"review departments {ReviewDepartments}, reviews overdue {ReviewsOverdue}, " +
			$"shift-log departments {ShiftLogDepartments}, shift logs opened {ShiftLogsOpened}, " +
			$"pay departments {PayDepartments}, timecards refreshed {TimecardsRefreshed}, accrual grants {AccrualGrants}, year-end entries {YearEndEntries}, " +
			$"bid departments {BidDepartments}, bid rounds opened {BidRoundsOpened}, bid turns started {BidTurnsStarted}, bid timeouts {BidTimeouts}, " +
			$"bid rounds closed {BidRoundsClosed}, failures {Failures}";
	}

	/// <summary>
	/// Worker 103, the Workforce Pro sweep (shifts-scheduling-modernization-plan.md §11.4 "Reminders and escalation", §11.7), every 5
	/// minutes. Two passes, each paged by department id:
	/// <list type="number">
	/// <item>Tasks: the departments <see cref="IDepartmentTasksService.SweepDepartmentsAsync"/> names (an open task due within the horizon),
	/// each through <see cref="IDepartmentTasksService.SweepDepartmentAsync"/>: due-soon, due and overdue reminders and the category's
	/// escalation rungs, each once (task events), TaskOverdue raised once, owners that became inactive flagged. The service skips departments
	/// that are not licensed or have Workforce.Tasks off before any task query, and never backfills. A department under an operation lock
	/// (ADP migration) is deferred to the next tick, as every department-scoped worker write is.</item>
	/// <item>Add-on state: the departments <see cref="IWorkforceProStateAnnouncer.DepartmentsAsync"/> names, each through
	/// <see cref="IWorkforceProStateAnnouncer.AnnounceAsync"/> (dunning grace, lapse to read-only, reactivation; once each by
	/// compare-and-set).</item>
	/// <item>Reviews (SM11): the departments <see cref="IChecklistReviewService.SweepDepartmentsAsync"/> names (a pending review past its
	/// due time), each through <see cref="IChecklistReviewService.SweepDepartmentAsync"/> (ChecklistReviewOverdue raised once; licensed
	/// departments only). Deferred under a department lock like the task pass.</item>
	/// <item>Shift logs (SM12): the departments <see cref="IShiftLogService.SweepDepartmentsAsync"/> names, each through
	/// <see cref="IShiftLogService.SweepDepartmentAsync"/> (one log per anchor window that started, idempotent on its unique key; licensed
	/// departments only; no backfill). Deferred under a department lock.</item>
	/// <item>Time and pay (SM7), on the first tick of each hour: the departments the add-on announcer names, each through
	/// <see cref="IWorkforcePayService.SweepAsync"/> (open cards of the current and previous pay period rebuilt from the roster, time off
	/// and punches; monthly and annual leave grants and fiscal-year expiry, idempotent by ledger key; licensed departments with
	/// Workforce.Timecards on only). Deferred under a department lock.</item>
	/// <item>Bids (SM8), every tick: the departments the add-on announcer names, each through <see cref="IShiftBidService.SweepAsync"/>
	/// (scheduled rounds open, turns that ran out are skipped or moved to the end with their reason, the next turns start, rounds close at
	/// the deadline or when every bidder finished; licensed departments with Workforce.Bids on only). Deferred under a department lock.</item>
	/// </list>
	/// One failing department is logged and never stops the run; the second pass runs even when the first failed.
	/// </summary>
	public class WorkforceProSweepLogic
	{
		public const int PageSize = 500;

		public async Task<Tuple<bool, string>> Process(CancellationToken cancellationToken = default)
		{
			try
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				var result = await Process(scope.Resolve<IDepartmentTasksService>(), scope.Resolve<IWorkforceProStateAnnouncer>(),
					DepartmentLockGuard.IsDepartmentLockedAsync, cancellationToken, PageSize, scope.Resolve<IChecklistReviewService>(),
					scope.Resolve<IShiftLogService>(), scope.Resolve<IWorkforcePayService>(), DateTime.UtcNow, scope.Resolve<IShiftBidService>());
				return new Tuple<bool, string>(result.Failures == 0, result.DidWork ? result.ToString() : "");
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

		/// <summary>The run itself, with its services passed in (tests). <paramref name="isDepartmentLocked"/> null: no department is locked.</summary>
		public static async Task<WorkforceProSweepRunResult> Process(IDepartmentTasksService tasks, IWorkforceProStateAnnouncer announcer,
			Func<int, Task<bool>> isDepartmentLocked, CancellationToken cancellationToken = default, int pageSize = PageSize,
			IChecklistReviewService reviews = null, IShiftLogService shiftLogs = null, IWorkforcePayService pay = null, DateTime? utcNow = null,
			IShiftBidService bids = null)
		{
			var result = new WorkforceProSweepRunResult();
			if (pageSize <= 0)
				pageSize = PageSize;

			await ForEachDepartmentAsync("task sweep", after => tasks.SweepDepartmentsAsync(after, pageSize), pageSize, result, async departmentId =>
			{
				if (isDepartmentLocked != null && await isDepartmentLocked(departmentId))
				{
					result.Deferred++;
					return;
				}

				result.TaskDepartments++;
				var swept = await tasks.SweepDepartmentAsync(departmentId, cancellationToken);
				if (swept == null)
					return;
				result.RemindersSent += swept.RemindersSent;
				result.Escalations += swept.Escalations;
				result.OverdueRaised += swept.OverdueRaised;
				result.OwnersInactive += swept.OwnersInactive;
			}, cancellationToken);

			await ForEachDepartmentAsync("add-on state", after => announcer.DepartmentsAsync(after, pageSize), pageSize, result, async departmentId =>
			{
				result.AddonDepartments++;
				if (await announcer.AnnounceAsync(departmentId, cancellationToken))
					result.Announcements++;
			}, cancellationToken);

			if (reviews != null)
				await ForEachDepartmentAsync("review sweep", after => reviews.SweepDepartmentsAsync(after, pageSize), pageSize, result, async departmentId =>
				{
					if (isDepartmentLocked != null && await isDepartmentLocked(departmentId))
					{
						result.Deferred++;
						return;
					}

					result.ReviewDepartments++;
					result.ReviewsOverdue += await reviews.SweepDepartmentAsync(departmentId, cancellationToken);
				}, cancellationToken);

			if (shiftLogs != null)
				await ForEachDepartmentAsync("shift-log sweep", after => shiftLogs.SweepDepartmentsAsync(after, pageSize), pageSize, result, async departmentId =>
				{
					if (isDepartmentLocked != null && await isDepartmentLocked(departmentId))
					{
						result.Deferred++;
						return;
					}

					result.ShiftLogDepartments++;
					var swept = await shiftLogs.SweepDepartmentAsync(departmentId, cancellationToken);
					if (swept == null)
						return;
					result.ShiftLogsOpened += swept.Opened;
					result.Failures += swept.Failed;
				}, cancellationToken);

			var now = utcNow ?? DateTime.UtcNow;
			if (pay != null && PaySweepDue(now))
				await ForEachDepartmentAsync("pay sweep", after => announcer.SweepDepartmentsAsync(after, pageSize), pageSize, result, async departmentId =>
				{
					if (isDepartmentLocked != null && await isDepartmentLocked(departmentId))
					{
						result.Deferred++;
						return;
					}

					result.PayDepartments++;
					var swept = await pay.SweepAsync(departmentId, now, cancellationToken);
					if (swept == null)
						return;
					result.TimecardsRefreshed += swept.TimecardsRefreshed;
					result.AccrualGrants += swept.AccrualGrants;
					result.YearEndEntries += swept.YearEndEntries;
				}, cancellationToken);

			// Turn timers need every tick (a turn is minutes to days long). The tick's timestamp is only a floor for the bid pass: the service reads
			// its own clock again for each round's due check and under the round's lock, so a pass reached minutes into the run never starts a turn
			// that is already late (the round's deadline still caps every turn).
			if (bids != null)
				await ForEachDepartmentAsync("bid sweep", after => announcer.SweepDepartmentsAsync(after, pageSize), pageSize, result, async departmentId =>
				{
					if (isDepartmentLocked != null && await isDepartmentLocked(departmentId))
					{
						result.Deferred++;
						return;
					}

					result.BidDepartments++;
					var swept = await bids.SweepAsync(departmentId, now, cancellationToken);
					if (swept == null)
						return;
					result.BidRoundsOpened += swept.RoundsOpened;
					result.BidTurnsStarted += swept.TurnsStarted;
					result.BidTimeouts += swept.TimedOut;
					result.BidRoundsClosed += swept.RoundsClosed;
					// Rounds the service could not move on (it went on with the others and kept their counts) fail the run.
					result.Failures += swept.Failed;
				}, cancellationToken);

			return result;
		}

		/// <summary>The pay pass runs on the first five-minute tick of each hour (it is idempotent, so a missed hour catches up on the next).</summary>
		public static bool PaySweepDue(DateTime utcNow) => utcNow.Minute < 5;

		/// <summary>
		/// Pages through department ids after a watermark (ascending), running <paramref name="step"/> for each; a failing department is
		/// logged and counted, a failing page query ends that pass only. Stops on a short page, or when a page does not move the watermark.
		/// </summary>
		private static async Task ForEachDepartmentAsync(string pass, Func<int, Task<List<int>>> page, int pageSize, WorkforceProSweepRunResult result,
			Func<int, Task> step, CancellationToken cancellationToken)
		{
			var after = 0;
			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();

				List<int> departments;
				try
				{
					departments = await page(after) ?? new List<int>();
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Workforce Pro sweep: the {pass} department page after {after} could not be read.");
					result.Failures++;
					return;
				}

				var ids = departments.Where(id => id > after).Distinct().OrderBy(id => id).ToList();
				foreach (var departmentId in ids)
				{
					cancellationToken.ThrowIfCancellationRequested();
					try
					{
						await step(departmentId);
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Workforce Pro sweep: the {pass} for department {departmentId} failed.");
						result.Failures++;
					}
				}

				if (departments.Count < pageSize || ids.Count == 0)
					return;
				after = ids[ids.Count - 1];
			}
		}
	}
}
