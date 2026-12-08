using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Workers.Framework.Workers.ShiftNotifier;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// The 24-hour shift reminder (worker 6). It goes through <see cref="IShiftNotificationService"/> in the Reminders category, so the
	/// department's "reminders" switch, each member's opt-out and quiet hours apply, and the push carries the "SH:{shiftDayId}" code.
	/// </summary>
	public class ShiftNotifierLogic
	{
		public async Task<Tuple<bool, string>> Process(ShiftNotifierQueueItem item)
		{
			if (item == null || item.Shift == null)
				return new Tuple<bool, string>(true, "");

			// Own scope per item: root-scope services would share the process-wide root unit of work.
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			return await ProcessAsync(scope, item);
		}

		/// <summary>The testable core: the services come from <paramref name="scope"/>.</summary>
		public static async Task<Tuple<bool, string>> ProcessAsync(ILifetimeScope scope, ShiftNotifierQueueItem item, DateTime? nowUtc = null)
		{
			if (item == null || item.Shift == null || !ConfigHelper.CanTransmit(item.Shift.DepartmentId))
				return new Tuple<bool, string>(true, "");

			var shiftsService = scope.Resolve<IShiftsService>();
			var departmentSettingsService = scope.Resolve<IDepartmentSettingsService>();
			var departmentsService = scope.Resolve<IDepartmentsService>();
			var notices = scope.Resolve<IShiftNotificationService>();

			var text = shiftsService.GenerateShiftNotificationText(item.Shift);
			string departmentNumber = await departmentSettingsService.GetTextToCallNumberForDepartmentAsync(item.Shift.DepartmentId);
			var department = await departmentsService.GetDepartmentByIdAsync(item.Shift.DepartmentId, false);

			List<string> recipients;
			if (item.UserIds != null)
			{
				// The reminder window is the next 24 hours, so name the day rather than saying "tomorrow".
				if (item.Day != null)
					text = $"Shift ({item.Shift.Name}) starts {item.Day.Start.ToShortDateString()} at {item.Day.Start.ToShortTimeString()}";

				recipients = item.UserIds;
			}
			else
			{
				recipients = LegacyRecipients(item, department);
			}

			recipients = recipients.Where(x => !String.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

			var result = await notices.NotifyAsync(new ShiftNotice
			{
				DepartmentId = item.Shift.DepartmentId,
				Department = department,
				DepartmentNumber = departmentNumber,
				RecipientUserIds = recipients,
				Category = ShiftNotificationCategories.Reminders,
				Urgent = false,
				ShiftId = item.Shift.ShiftId,
				ShiftDayId = item.Day != null && item.Day.ShiftDayId > 0 ? item.Day.ShiftDayId : (int?)null,
				Title = item.Shift.Name,
				Message = text,
				NowUtc = nowUtc
			});

			// Nothing reached anyone and nothing was held or dropped by choice (every channel failed or nobody can be sent to): not done, so
			// the next run tries again. Once anyone has it (or it is held for quiet hours, or opted out of) the day is done.
			if (recipients.Count > 0 && (result == null || result.Handled == 0))
				return new Tuple<bool, string>(false, $"No shift reminder was delivered to any of {recipients.Count} recipient(s).");

			return new Tuple<bool, string>(true, "");
		}

		/// <summary>Items built without a resolved roster: the standing roster plus the sign-ups, with completed trades applied.</summary>
		private static List<string> LegacyRecipients(ShiftNotifierQueueItem item, Department department)
		{
			var ids = new List<string>();

			// SM2 VS9: standing rows are effective-dated; the rows in effect on the day reminded of (today without a day).
			var day = item.Day != null ? item.Day.Day.Date : Resgrid.Model.Roster.StandingRoster.LocalToday(department);
			ids.AddRange(Resgrid.Model.Roster.StandingRoster.On(item.Shift.Personnel, day).Select(x => x.UserId));

			if (item.Signups != null)
			{
				foreach (var signup in item.Signups.Where(x => x != null))
				{
					if (signup.Trade != null && signup.Trade.IsTradeComplete())
					{
						if (!String.IsNullOrWhiteSpace(signup.Trade.UserId))
							ids.Add(signup.Trade.UserId);
						else if (signup.GetTradeType() == ShiftTradeTypes.Source)
							ids.Add(signup.Trade.TargetShiftSignup?.UserId);
						else if (signup.GetTradeType() == ShiftTradeTypes.Target)
							ids.Add(signup.Trade.SourceShiftSignup?.UserId);
					}
					else
					{
						ids.Add(signup.UserId);
					}
				}
			}

			return ids;
		}
	}
}
