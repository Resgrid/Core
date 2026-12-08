using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Reporting;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// The leave balance check on time-off approval (<see cref="ILeaveBalanceCheck"/>, SM4 time off reading the SM7 leave bank). A system read
	/// for the time-off service: no actor, gated on the department (Workforce Pro licensed, Workforce.Timecards and Workforce.Accruals on).
	/// Hours only; the balance never leaves this answer.
	/// </summary>
	public sealed partial class WorkforcePayService : ILeaveBalanceCheck
	{
		public async Task<LeaveBalanceCheckResult> CheckAsync(TimeOffRequest request, string accrualBankId, CancellationToken cancellationToken = default)
		{
			if (request == null || string.IsNullOrWhiteSpace(accrualBankId) || string.IsNullOrWhiteSpace(request.UserId) || request.EndsOnUtc <= request.StartsOnUtc) return null;
			var departmentId = request.DepartmentId;
			var access = await WorkforceProAsync(departmentId);
			if (!access.Offered || !access.Licensed) return null;
			if (!await FlagAsync(FeatureFlagKeys.WorkforceTimecards, departmentId) || !await FlagAsync(FeatureFlagKeys.WorkforceAccruals, departmentId)) return null;
			var bank = (await _rows.GetAsync<WorkforceAccrualBank>(departmentId, accrualBankId));
			if (bank == null || bank.DepartmentId != departmentId || bank.IsArchived) return null;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null) return null;

			var ledger = await LedgerAsync(departmentId, request.UserId);
			var today = Now.TimeConverter(department).Date;
			var balance = AccrualCalculator.Balance(ledger.Where(e => Same(e.BankId, bank.Id) && e.EffectiveOn.Date <= today));

			// Leave already approved on the same bank and not yet on a locked card (its usage is posted at lock): from the end of the member's
			// latest frozen card on. Each counts at the hours it states, else 8 a day (a quick figure; the timecard measures it against the roster).
			var frozenThrough = (await _rows.ListAsync<WorkforceTimecard>(departmentId, new { UserId = request.UserId }, 0, 200, true))
				.Where(c => c.State == (int)TimecardStates.Locked || c.State == (int)TimecardStates.Exported).Select(c => (DateTime?)c.PeriodEnd.Date).DefaultIfEmpty(null).Max();
			var fromUtc = frozenThrough.HasValue ? frozenThrough.Value.AddDays(1).DepartmentLocalToUtc(department) : request.StartsOnUtc.AddYears(-1);
			var types = ((await _timeOff.Value.GetTypesAsync(departmentId, true)) ?? new List<TimeOffType>())
				.Where(t => Same(t.AccrualBankTypeId, bank.Id)).Select(t => t.TimeOffTypeId).ToHashSet();
			var others = ((await _timeOff.Value.GetApprovedInRangeAsync(departmentId, fromUtc, DateTime.UtcNow.AddYears(2), request.UserId)) ?? new List<TimeOffRequest>())
				.Where(r => r.TimeOffRequestId != request.TimeOffRequestId && Same(r.UserId, request.UserId) && types.Contains(r.TimeOffTypeId) && r.EndsOnUtc > fromUtc);
			var pending = others.Sum(r => StatedHours(r, department));

			return new LeaveBalanceCheckResult
			{
				BankId = bank.Id, BalanceHours = AccrualCalculator.Round(balance), PendingHours = AccrualCalculator.Round(pending),
				RequestedHours = AccrualCalculator.Round(await RequestedLeaveHoursAsync(request, department)), AllowNegative = bank.AllowNegative
			};
		}

		/// <summary>A request's hours as it states them: its Hours, else the partial window, else 8 a day.</summary>
		private static decimal StatedHours(TimeOffRequest request, Department department)
		{
			if (request.Hours > 0) return request.Hours;
			if (request.IsPartial) return (decimal)(request.EndsOnUtc - request.StartsOnUtc).TotalHours;
			var start = request.StartsOnUtc.TimeConverter(department);
			var end = request.EndsOnUtc.TimeConverter(department);
			return 8m * (decimal)((end.AddTicks(-1).Date - start.Date).TotalDays + 1);
		}

		/// <summary>The rostered hours the request covers (as the timecard pays leave), else the hours it states.</summary>
		private async Task<decimal> RequestedLeaveHoursAsync(TimeOffRequest request, Department department)
		{
			try
			{
				var fromLocal = request.StartsOnUtc.TimeConverter(department).Date.AddDays(-1);
				var toLocal = request.EndsOnUtc.TimeConverter(department).Date.AddDays(2);
				var report = await _staffing.GetOnShiftHoursAsync(department.DepartmentId, fromLocal, toLocal);
				var entries = (report?.People ?? new List<OnShiftHoursPerson>()).SelectMany(p => (p?.Entries ?? new List<OnShiftHoursEntry>()).Select(e => (Person: p, Entry: e)))
					.Where(x => Same(x.Entry.UserId ?? x.Person.UserId, request.UserId) && x.Entry.End > x.Entry.Start).Select(x => x.Entry).ToList();
				var rostered = entries.Sum(e => Overlap(e.Start.DepartmentLocalToUtc(department), e.End.DepartmentLocalToUtc(department), request.StartsOnUtc, request.EndsOnUtc));
				if (rostered > 0.01d) return (decimal)rostered;
			}
			catch (Exception ex)
			{
				// The roster is only a better measure: without it the request's own hours stand.
				Framework.Logging.LogException(ex);
			}
			return StatedHours(request, department);
		}
	}
}
