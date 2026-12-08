using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Queue;
using Resgrid.Model.Roster;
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
		public async Task<ShiftActionResult<ShiftSignup>> JoinShiftDayWaitlistAsync(int shiftDayId, int? departmentGroupId, string userId,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			if (String.IsNullOrWhiteSpace(userId))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.InvalidRequest);

			var schedule = await GetShiftDayScheduleAsync(shiftDayId);
			if (schedule == null)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.NotFound);

			if (IsOver(schedule))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.DayInPast);

			var groupId = NormalizeGroupId(departmentGroupId);
			if (ValidateGroup(schedule.Shift, groupId, requireGroupWhenShiftHasGroups: true) != ShiftActionErrors.None)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.InvalidGroup);

			if (!(schedule.Shift.Groups ?? new List<ShiftGroup>()).Any() && schedule.Shift.AssignmentType != (int)ShiftAssignmentTypes.Signup)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.InvalidRequest);

			var member = await _departmentsService.GetDepartmentMemberAsync(userId, schedule.Shift.DepartmentId);
			if (member == null || !DepartmentMemberStateHelper.IsCurrentMember(member, schedule.Shift.DepartmentId))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.NotAllowed);

			var userEntries = schedule.Roster.Where(x => SameUser(x.UserId, userId)).ToList();
			if (userEntries.Any(x => x.DepartmentGroupId == groupId))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.AlreadyOnRoster);

			if (userEntries.Any() && !await _departmentSettingsService.GetAllowSignupsForMultipleShiftGroupsAsync(schedule.Shift.DepartmentId))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.AlreadySignedUp);

			if (WaitlistRows(schedule).Any(x => SameUser(x.UserId, userId) && x.DepartmentGroupId == groupId))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.AlreadyWaitlisted);

			// A waitlist is only for a full group: a seat the member fits means "sign up", a role they lack means no seat will ever fit.
			var group = groupId.HasValue ? schedule.Shift.Groups?.FirstOrDefault(x => x != null && x.DepartmentGroupId == groupId.Value) : null;
			if (ShiftSignupEligibility.SlotsByRole(group).Count == 0 || await _departmentSettingsService.GetAllowShiftOverSignupAsync(schedule.Shift.DepartmentId))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.SeatAvailable);

			var check = new ShiftSignupEligibility
			{
				Group = group,
				Roster = schedule.Roster,
				RoleIdsByUser = await GetRoleIdsByUserAsync(schedule.Shift.DepartmentId),
				AllowOverSignup = false
			}.Check(userId);

			if (check == ShiftActionErrors.None)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.SeatAvailable);
			if (check != ShiftActionErrors.GroupFull)
				return ShiftActionResult<ShiftSignup>.Fail(check);

			var row = new ShiftSignup
			{
				ShiftId = schedule.Shift.ShiftId,
				ShiftDay = schedule.Day.Day,
				SignupTimestamp = DateTime.UtcNow,
				UserId = userId,
				DepartmentGroupId = groupId,
				Kind = (int)ShiftSignupKinds.Waitlist,
				Denied = true,
				ApprovalPending = false
			};

			row = await _shiftSignupRepository.SaveOrUpdateAsync(row, cancellationToken, true);

			// Not a roster change (no notice, no F1); sign-up boards refetch.
			await RosterDayUpdatedAsync(schedule, ShiftRosterChanges.Signup);
			return ShiftActionResult<ShiftSignup>.Ok(row);
		}

		public async Task<ShiftActionResult<bool>> LeaveShiftDayWaitlistAsync(int shiftDayId, int? departmentGroupId, string userId,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var schedule = await GetShiftDayScheduleAsync(shiftDayId);
			if (schedule == null)
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.NotFound);

			var groupId = NormalizeGroupId(departmentGroupId);
			var rows = WaitlistRows(schedule).Where(x => SameUser(x.UserId, userId) && (!groupId.HasValue || x.DepartmentGroupId == groupId)).ToList();
			if (rows.Count == 0)
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.NotOnWaitlist);

			foreach (var row in rows)
				await _shiftSignupRepository.DeleteAsync(row, cancellationToken);

			await RosterDayUpdatedAsync(schedule, ShiftRosterChanges.Signup);
			return ShiftActionResult<bool>.Ok(true);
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
		private static List<ShiftSignup> WaitlistRows(ShiftDaySchedule schedule) =>
			(schedule?.Signups ?? new List<ShiftSignup>())
				.Where(x => x != null && x.Kind == (int)ShiftSignupKinds.Waitlist && schedule.Day != null && x.ShiftDay.Date == schedule.Day.Day.Date)
				.OrderBy(x => x.SignupTimestamp).ThenBy(x => x.ShiftSignupId)
				.ToList();

		/// <summary>A member who signs up (or is assigned) in a group leaves that group's waitlist for the day.</summary>
		private async Task ClearWaitlistRowsAsync(ShiftDaySchedule schedule, string userId, int? groupId, CancellationToken cancellationToken)
		{
			try
			{
				foreach (var row in WaitlistRows(schedule).Where(x => SameUser(x.UserId, userId) && x.DepartmentGroupId == groupId))
					await _shiftSignupRepository.DeleteAsync(row, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ShiftDayId:{schedule?.Day?.ShiftDayId} waitlist clean-up");
			}
		}

		/// <summary>
		/// A seat opened in <paramref name="groupIds"/> on the day: for each group, the first waitlisted member in sign-up order who is still a
		/// current member, not already on the day in that group, and fits a slot, becomes a sign-up (pending when the shift needs approval). One
		/// promotion per group. Best effort: never fails the change that opened the seat.
		/// </summary>
		private async Task PromoteFromWaitlistAsync(int shiftDayId, IEnumerable<int?> groupIds, string actorUserId, CancellationToken cancellationToken)
		{
			try
			{
				var groups = (groupIds ?? Enumerable.Empty<int?>()).Distinct().ToList();
				if (groups.Count == 0)
					return;

				var schedule = await GetShiftDayScheduleAsync(shiftDayId);
				if (schedule?.Day == null || schedule.Shift == null || IsOver(schedule))
					return;

				var rows = WaitlistRows(schedule);
				if (rows.Count == 0)
					return;

				Dictionary<string, List<int>> roles = null;
				var allowOver = await _departmentSettingsService.GetAllowShiftOverSignupAsync(schedule.Shift.DepartmentId);

				foreach (var groupId in groups)
				{
					var candidates = rows.Where(x => x.DepartmentGroupId == groupId).ToList();
					if (candidates.Count == 0)
						continue;

					var group = groupId.HasValue ? schedule.Shift.Groups?.FirstOrDefault(x => x != null && x.DepartmentGroupId == groupId.Value) : null;
					var hasSlots = ShiftSignupEligibility.SlotsByRole(group).Count > 0;
					if (hasSlots && roles == null)
						roles = await GetRoleIdsByUserAsync(schedule.Shift.DepartmentId);

					foreach (var row in candidates)
					{
						if (schedule.Roster.Any(x => SameUser(x.UserId, row.UserId) && x.DepartmentGroupId == groupId))
						{
							// Already on the day in the group (assigned or traded in): the waitlist row is stale.
							await _shiftSignupRepository.DeleteAsync(row, cancellationToken);
							continue;
						}

						var member = await _departmentsService.GetDepartmentMemberAsync(row.UserId, schedule.Shift.DepartmentId);
						if (member == null || !DepartmentMemberStateHelper.IsCurrentMember(member, schedule.Shift.DepartmentId))
							continue;

						if (hasSlots && !allowOver)
						{
							var fit = new ShiftSignupEligibility { Group = group, Roster = schedule.Roster, RoleIdsByUser = roles, AllowOverSignup = false }.Check(row.UserId);
							if (fit == ShiftActionErrors.GroupFull)
								break; // no seat for anyone holding these roles: keep the order
							if (fit != ShiftActionErrors.None)
								continue; // this member no longer holds a role the group needs
						}

						await PromoteRowAsync(schedule, row, actorUserId, cancellationToken);
						break;
					}
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ShiftDayId:{shiftDayId} waitlist promotion");
			}
		}

		private async Task PromoteRowAsync(ShiftDaySchedule schedule, ShiftSignup row, string actorUserId, CancellationToken cancellationToken)
		{
			row.Kind = (int)ShiftSignupKinds.Signup;
			row.Denied = false;
			row.ApprovalPending = schedule.Shift.RequireApproval == true;
			row.AssignedByUserId = null;
			row.ReviewedByUserId = null;
			row.ReviewedOn = null;
			row.ReviewNote = null;

			var saved = await _shiftSignupRepository.SaveOrUpdateAsync(row, cancellationToken, true) ?? row;

			if (saved.ApprovalPending)
			{
				// Approvers decide, as for any sign-up on a shift that needs approval.
				await PublishRosterChangeAsync(schedule.Shift.DepartmentId, ShiftQueueTypes.SignupPendingApproval, schedule.Shift.ShiftId, saved.ShiftSignupId, 0, saved.UserId);
			}
			else
			{
				// The member is on the day now: they are told as for an assignment, and F1 sees them join.
				await PublishRosterChangeAsync(schedule.Shift.DepartmentId, ShiftQueueTypes.DayAssigned, schedule.Shift.ShiftId, saved.ShiftSignupId, 0, actorUserId);
				await PublishMemberAddedAsync(schedule.Shift, schedule.Day, saved.DepartmentGroupId, saved.UserId, WorkflowSource(saved), actorUserId);
			}

			await RosterDayUpdatedAsync(schedule, ShiftRosterChanges.Signup);
		}

		/// <summary>The shift day of a sign-up row (its shift and date), or null.</summary>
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
