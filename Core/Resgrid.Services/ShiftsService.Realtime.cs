using System;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM1 realtime (EventingTypes 22, hub <c>shiftRosterUpdated</c>): every roster change this service makes sends one
	/// <see cref="ShiftRosterUpdatedEvent"/> after the write and the roster invalidation, so web pages, the board and Omni refetch. A refetch
	/// hint only: ids, the local day and a change code. Best effort: a failed send is logged and never fails the change.
	/// </summary>
	public partial class ShiftsService
	{
		private async Task SendRosterUpdatedAsync(ShiftRosterUpdatedEvent update)
		{
			if (update == null || update.DepartmentId <= 0 || update.ShiftId <= 0 || _eventAggregator == null)
				return;

			try
			{
				await _eventAggregator.SendMessageAsync(update);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shift roster realtime update for department {update.DepartmentId} could not be sent.");
			}
		}

		/// <summary>One day of a schedule changed.</summary>
		private Task RosterDayUpdatedAsync(ShiftDaySchedule schedule, string change)
		{
			if (schedule?.Shift == null || schedule.Day == null)
				return Task.CompletedTask;

			return SendRosterUpdatedAsync(ShiftRosterUpdatedEvent.ForDay(schedule.Shift.DepartmentId, schedule.Shift.ShiftId, schedule.Day.ShiftDayId,
				schedule.Day.Day, change));
		}

		/// <summary>The day of a sign-up changed (the day id is looked up by the sign-up's shift and date; shift-wide when not found).</summary>
		private async Task RosterSignupDayUpdatedAsync(int departmentId, ShiftSignup signup, string change)
		{
			if (signup == null || signup.ShiftId <= 0 || departmentId <= 0)
				return;

			int? shiftDayId = null;
			try
			{
				shiftDayId = ((await _shiftDaysRepository.GetAllShiftDaysByShiftIdAsync(signup.ShiftId)) ?? Enumerable.Empty<ShiftDay>())
					.FirstOrDefault(x => x != null && x.Day.Date == signup.ShiftDay.Date)?.ShiftDayId;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shift roster realtime update: the day of signup {signup.ShiftSignupId} could not be read.");
			}

			await SendRosterUpdatedAsync(shiftDayId.HasValue
				? ShiftRosterUpdatedEvent.ForDay(departmentId, signup.ShiftId, shiftDayId.Value, signup.ShiftDay, change)
				: ShiftRosterUpdatedEvent.ForShift(departmentId, signup.ShiftId, change));
		}

		/// <summary>A trade step changed the days it touches: the traded day and the swap-back day (static shift trades have neither).</summary>
		private async Task RosterTradeDaysUpdatedAsync(int departmentId, ShiftSignupTrade trade)
		{
			if (trade == null)
				return;

			await RosterSignupDayUpdatedAsync(departmentId, trade.SourceShiftSignup, ShiftRosterChanges.Trade);
			if (trade.TargetShiftSignup != null && trade.TargetShiftSignup.ShiftSignupId != trade.SourceShiftSignupId)
				await RosterSignupDayUpdatedAsync(departmentId, trade.TargetShiftSignup, ShiftRosterChanges.Trade);
		}

		/// <summary>The whole shift changed (definition, times, standing roster, days, groups, delete).</summary>
		private Task RosterShiftUpdatedAsync(int departmentId, int shiftId, string change) =>
			SendRosterUpdatedAsync(ShiftRosterUpdatedEvent.ForShift(departmentId, shiftId, change));
	}
}
