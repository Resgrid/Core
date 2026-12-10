using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Services
{
	/// <summary>
	/// Shift day waitlists (shifts plan SM2, §5.3 sign-up board): a <see cref="ShiftSignupKinds.Waitlist"/> row per member and group, stored
	/// with Denied set (as a removal) so every older reader and client treats it as not on the day. Never on the roster, never filling a need,
	/// never a sign-up. When a seat opens in the group (a withdrawal, a removal, a denied request), the first waitlisted member in sign-up order
	/// who still fits is moved onto the day as a sign-up, pending when the shift needs approval.
	/// </summary>
	public partial class ShiftsService
	{
		private static readonly int[] WaitlistRetryDelaysMs = [250, 1000, 3000];
		public Task<ShiftActionResult<ShiftSignup>> JoinShiftDayWaitlistAsync(int shiftDayId, int? departmentGroupId, string userId,
			CancellationToken cancellationToken = default) =>
			AdmitAsync(shiftDayId, departmentGroupId, userId, ShiftAdmissionKind.JoinWaitlist, userId, null, cancellationToken);

		public async Task<ShiftActionResult<bool>> LeaveShiftDayWaitlistAsync(int shiftDayId, int? departmentGroupId, string userId,
			CancellationToken cancellationToken = default)
		{
			var result = await AdmitAsync(shiftDayId, departmentGroupId, userId, ShiftAdmissionKind.LeaveWaitlist, userId, null, cancellationToken);
			return result.Success ? ShiftActionResult<bool>.Ok(true) : ShiftActionResult<bool>.Fail(result.Error);
		}

		public async Task<List<ShiftWaitlistEntry>> GetShiftDayWaitlistAsync(int shiftDayId)
		{
			var schedule = await GetShiftDayScheduleAsync(shiftDayId);
			if (schedule?.Day == null)
				return new List<ShiftWaitlistEntry>();

			return WaitlistOf(schedule);
		}

		/// <summary>The day's waitlist in promotion order, positions counted per group.</summary>
		public static List<ShiftWaitlistEntry> WaitlistOf(ShiftDaySchedule schedule)
		{
			var result = new List<ShiftWaitlistEntry>();
			if (schedule?.Day == null || schedule.Shift == null)
				return result;

			foreach (var group in WaitlistRows(schedule).GroupBy(x => x.DepartmentGroupId))
			{
				var position = 0;
				foreach (var row in group)
				{
					result.Add(new ShiftWaitlistEntry
					{
						ShiftSignupId = row.ShiftSignupId,
						ShiftId = schedule.Shift.ShiftId,
						ShiftDayId = schedule.Day.ShiftDayId,
						UserId = row.UserId,
						GroupId = row.DepartmentGroupId,
						Position = ++position,
						SignedUpOnUtc = row.SignupTimestamp
					});
				}
			}

			return result.OrderBy(x => x.GroupId ?? 0).ThenBy(x => x.Position).ToList();
		}

		/// <summary>The day's waitlist rows, first come first served (sign-up time, then id).</summary>
		internal static List<ShiftSignup> WaitlistRows(ShiftDaySchedule schedule) =>
			(schedule?.Signups ?? new List<ShiftSignup>())
				.Where(x => x != null && x.Kind == (int)ShiftSignupKinds.Waitlist && schedule.Day != null && x.ShiftDay.Date == schedule.Day.Day.Date)
				.OrderBy(x => x.SignupTimestamp).ThenBy(x => x.ShiftSignupId)
				.ToList();

		/// <summary>A member who signs up (or is assigned) in a group leaves that group's waitlist for the day.</summary>
		// Each group gets a fresh locked roster, including any promotions made for preceding groups.
		private async Task PromoteFromWaitlistAsync(int shiftDayId, IEnumerable<int?> groupIds, string actorUserId, CancellationToken cancellationToken)
		{
			foreach (var group in (groupIds ?? Enumerable.Empty<int?>()).Distinct())
			{
				try
				{
					var result = await AdmitAsync(shiftDayId, group, null, ShiftAdmissionKind.Promote, actorUserId, null, cancellationToken);
					foreach (var delay in WaitlistRetryDelaysMs)
					{
						if (result.Error != ShiftActionErrors.RetryAdmission) break;
						// Re-enter admission with a fresh transaction and read capacity and eligibility under the day lock.
						await Task.Delay(delay, CancellationToken.None);
						result = await AdmitAsync(shiftDayId, group, null, ShiftAdmissionKind.Promote, actorUserId, null, CancellationToken.None);
					}
					if (result.Error == ShiftActionErrors.RetryAdmission)
						Logging.LogInfo($"ShiftDayId:{shiftDayId} waitlist promotion deferred to the next worker pass.");
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					Logging.LogException(ex, $"ShiftDayId:{shiftDayId} waitlist promotion");
				}
			}
		}

		/// <summary>Revisits persisted waitlists so an interruption or exhausted retry cannot strand an eligible member.</summary>
		public async Task<int> RetryWaitlistPromotionsAsync(DateTime utcNow, CancellationToken cancellationToken = default)
		{
			const int pageSize = 200;
			var afterDayId = 0;
			var promoted = 0;
			// Dates are department-local. Include previous days for time-zone differences and overnight shifts.
			var fromDate = DateTime.SpecifyKind(utcNow.Date.AddDays(-1 - ShiftTimes.MaxDurationMinutes / ShiftTimes.MinutesPerDay), DateTimeKind.Unspecified);
			while (true)
			{
				var dayIds = await _shiftDaysRepository.GetDaysWithWaitlistsAsync(fromDate, afterDayId, pageSize, cancellationToken);
				if (dayIds == null || dayIds.Count == 0)
					return promoted;

				foreach (var dayId in dayIds)
				{
					cancellationToken.ThrowIfCancellationRequested();
					afterDayId = dayId;
					try
					{
						var schedule = await Roster.GetScheduleForDayAsync(dayId, cancellationToken: cancellationToken);
						if (schedule?.Day == null || IsOver(schedule))
							continue;
						foreach (var group in WaitlistRows(schedule).Select(row => row.DepartmentGroupId).Distinct())
						{
							var result = await AdmitAsync(dayId, group, null, ShiftAdmissionKind.Promote, null, null, cancellationToken);
							if (result.Success)
								promoted++;
						}
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						Logging.LogException(ex, $"ShiftDayId:{dayId} waitlist worker promotion");
					}
				}
				if (dayIds.Count < pageSize)
					return promoted;
			}
		}

		private async Task<int?> ShiftDayIdOfAsync(ShiftSignup signup)
		{
			if (signup == null || signup.ShiftId <= 0)
				return null;

			return ((await _shiftDaysRepository.GetAllShiftDaysByShiftIdAsync(signup.ShiftId)) ?? Enumerable.Empty<ShiftDay>())
				.FirstOrDefault(x => x != null && x.Day.Date == signup.ShiftDay.Date)?.ShiftDayId;
		}

		/// <summary>After a sign-up row left the day (withdrawn or denied) its seat may go to the group's waitlist.</summary>
		private async Task PromoteAfterSignupLeftAsync(ShiftSignup signup, string actorUserId, CancellationToken cancellationToken)
		{
			try
			{
				var shiftDayId = await ShiftDayIdOfAsync(signup);
				if (shiftDayId.HasValue)
					await PromoteFromWaitlistAsync(shiftDayId.Value, new[] { signup.DepartmentGroupId }, actorUserId, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ShiftSignupId:{signup?.ShiftSignupId} waitlist promotion");
			}
		}
	}
}
