using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Resgrid.Console.Models;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Console.Commands
{
	/// <summary>
	///     One-off backfill (shifts plan §4.2, SM1) of <see cref="ShiftDay.StartsOnUtc"/> and <see cref="ShiftDay.EndsOnUtc"/>, the persisted
	///     instants every day gets on save since M0445. Days saved before M0445 are stamped lazily on read; this command stamps them in one
	///     pass so range queries on <c>IX_ShiftDays_StartsOnUtc</c> see every day.
	///     <para>
	///     Dry run by default: it reports what it would change and writes nothing. Pass --Apply to commit. Scope to one department with
	///     --DepartmentId=N. Pass --RecomputeFuture to also re-stamp days that have not started yet from the shift's current times and the
	///     department's current time zone (the one-off job after a department changes its time zone); days that already started are never
	///     moved (SF-18: frozen past).
	///     </para>
	///     <para>Idempotent: a second run finds nothing to stamp.</para>
	/// </summary>
	public sealed class BackfillShiftDayInstantsCommand(
		ILogger<BackfillShiftDayInstantsCommand> logger,
		IDepartmentsService departmentsService,
		IShiftsRepository shiftsRepository,
		IShiftDaysRepository shiftDaysRepository,
		IRosterService rosterService) : ICommandService
	{
		public async Task<ExitCode> ExecuteMainAsync(string[] args, CancellationToken cancellationToken)
		{
			var apply = args.Any(a => a.Equals("--Apply", StringComparison.OrdinalIgnoreCase));
			var recomputeFuture = args.Any(a => a.Equals("--RecomputeFuture", StringComparison.OrdinalIgnoreCase));
			var departmentFilter = ParseDepartmentId(args);

			logger.LogInformation("Resgrid Shift Day Instants Backfill");
			logger.LogInformation(apply
				? "Mode: APPLY - shift days will be stamped."
				: "Mode: DRY RUN - nothing will be written. Pass --Apply to commit.");
			if (recomputeFuture)
				logger.LogInformation("Days that have not started are re-stamped from the shift's current times and the department's time zone.");

			try
			{
				var departments = await departmentsService.GetAllAsync() ?? new List<Department>();
				if (departmentFilter.HasValue)
				{
					departments = departments.Where(d => d.DepartmentId == departmentFilter.Value).ToList();
					if (departments.Count == 0)
					{
						logger.LogError("Department {DepartmentId} was not found.", departmentFilter.Value);
						return ExitCode.Failed;
					}
				}

				var nowUtc = DateTime.UtcNow;
				int stamped = 0, restamped = 0, unchanged = 0, failed = 0;

				foreach (var department in departments)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var shifts = (await shiftsRepository.GetShiftAndDaysByDepartmentIdAsync(department.DepartmentId))?.ToList() ?? new List<Shift>();
					var departmentChanged = false;

					foreach (var shift in shifts.Where(s => s != null))
					{
						foreach (var day in (shift.Days ?? new List<ShiftDay>()).Where(d => d != null))
						{
							var plan = ShiftDayInstantBackfill.Plan(day, shift, department, nowUtc, recomputeFuture);
							if (plan == ShiftDayBackfillActions.None)
							{
								unchanged++;
								continue;
							}

							if (plan == ShiftDayBackfillActions.Stamp) stamped++; else restamped++;
							if (!apply)
								continue;

							try
							{
								ShiftDayInstantBackfill.Apply(day, shift, department);
								day.Shift = null;
								await shiftDaysRepository.SaveOrUpdateAsync(day, cancellationToken);
								departmentChanged = true;
							}
							catch (Exception ex)
							{
								failed++;
								logger.LogError(ex, "Shift day {ShiftDayId} (shift {ShiftId}) could not be stamped.", day.ShiftDayId, shift.ShiftId);
							}
						}
					}

					// Every cached on-duty read moves to a new version so the next read sees the stamped days.
					if (departmentChanged)
						await rosterService.InvalidateAsync(department.DepartmentId);
				}

				logger.LogInformation("Days stamped (had no instants): {Stamped}; re-stamped (not started, --RecomputeFuture): {Restamped}; unchanged: {Unchanged}; failed: {Failed}.",
					stamped, restamped, unchanged, failed);
				if (!apply && stamped + restamped > 0)
					logger.LogInformation("Dry run: pass --Apply to write these changes.");

				return failed > 0 ? ExitCode.Failed : ExitCode.Success;
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "The shift day instants backfill failed.");
				return ExitCode.Failed;
			}
		}

		// The per-day decision and the stamp are pure and tested: Resgrid.Model.Roster.ShiftDayInstantBackfill (ShiftDayInstantBackfillTests).

		private static int? ParseDepartmentId(string[] args)
		{
			var arg = args.FirstOrDefault(a => a.StartsWith("--DepartmentId=", StringComparison.OrdinalIgnoreCase));
			if (arg == null)
				return null;

			return int.TryParse(arg.Substring("--DepartmentId=".Length), out var id) ? id : null;
		}
	}
}
