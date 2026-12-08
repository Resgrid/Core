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
	/// Shifts SM2 VS9 "From this day on" on the effective-dated standing roster (ShiftPersons.EffectiveFrom / EffectiveTo, M0455), and
	/// "This day only" moves and group-scoped removals. The standing roster is never deleted and re-inserted: a change ends a row the day before
	/// and starts another on the day (<see cref="StandingRoster.Plan"/>), so days before it keep the roster they had.
	/// </summary>
	public partial class ShiftsService
	{
		public async Task<ShiftActionResult<StandingRosterEdit>> ChangeStandingRosterAsync(int shiftId, DateTime fromLocalDay, IReadOnlyList<RosterChange> changes,
			string actorUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var list = (changes ?? new List<RosterChange>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId)).ToList();
			if (list.Count == 0)
				return ShiftActionResult<StandingRosterEdit>.Fail(ShiftActionErrors.InvalidRequest);

			var shift = await GetShiftByIdAsync(shiftId);
			if (shift == null)
				return ShiftActionResult<StandingRosterEdit>.Fail(ShiftActionErrors.NotFound);

			// Only an Assigned shift has a standing roster (New Shift / Edit Shift write one only for it).
			if (shift.AssignmentType != (int)ShiftAssignmentTypes.Assigned)
				return ShiftActionResult<StandingRosterEdit>.Fail(ShiftActionErrors.InvalidRequest);

			var department = await DepartmentOfAsync(shift);
			if (fromLocalDay.Date < StandingRoster.LocalToday(department))
				return ShiftActionResult<StandingRosterEdit>.Fail(ShiftActionErrors.DayInPast);

			foreach (var change in list)
			{
				if (change.Kind != RosterChangeKinds.Add && change.Kind != RosterChangeKinds.Remove && change.Kind != RosterChangeKinds.Move)
					return ShiftActionResult<StandingRosterEdit>.Fail(ShiftActionErrors.InvalidRequest);

				change.FromGroupId = NormalizeGroupId(change.FromGroupId);
				change.ToGroupId = NormalizeGroupId(change.ToGroupId);

				if (change.Kind != RosterChangeKinds.Remove)
				{
					// Joining a group: the group is on the shift (required when the shift has groups) and the member is a current member.
					if (ValidateGroup(shift, change.ToGroupId, requireGroupWhenShiftHasGroups: true) != ShiftActionErrors.None)
						return ShiftActionResult<StandingRosterEdit>.Fail(ShiftActionErrors.InvalidGroup);

					var member = await _departmentsService.GetDepartmentMemberAsync(change.UserId, shift.DepartmentId);
					if (member == null || !DepartmentMemberStateHelper.IsCurrentMember(member, shift.DepartmentId))
						return ShiftActionResult<StandingRosterEdit>.Fail(ShiftActionErrors.NotAllowed);
				}
			}

			var edit = StandingRoster.Plan(shift.ShiftId, shift.Personnel, fromLocalDay, list);
			if (edit.IsEmpty)
				return ShiftActionResult<StandingRosterEdit>.Ok(edit);

			await WriteStandingEditAsync(edit, cancellationToken);
			await PublishStandingEditAsync(shift, edit, actorUserId, cancellationToken);

			return ShiftActionResult<StandingRosterEdit>.Ok(edit);
		}

		/// <summary>One transaction: deletes, date changes, inserts.</summary>
		private async Task WriteStandingEditAsync(StandingRosterEdit edit, CancellationToken cancellationToken)
		{
			await InTransactionAsync(async () =>
			{
				foreach (var row in edit.Deletes)
					await _shiftPersonRepository.DeleteAsync(Detached(row), cancellationToken);

				foreach (var row in edit.Updates)
					await _shiftPersonRepository.SaveOrUpdateAsync(Detached(row), cancellationToken, true);

				foreach (var row in edit.Inserts)
				{
					var saved = await _shiftPersonRepository.SaveOrUpdateAsync(Detached(row), cancellationToken, true);
					if (saved != null)
						row.ShiftPersonId = saved.ShiftPersonId;
				}
			}, cancellationToken);
		}

		private static ShiftPerson Detached(ShiftPerson row) => new ShiftPerson
		{
			ShiftPersonId = row.ShiftPersonId,
			ShiftId = row.ShiftId,
			UserId = row.UserId,
			GroupId = row.GroupId,
			EffectiveFrom = row.EffectiveFrom?.Date,
			EffectiveTo = row.EffectiveTo?.Date
		};

		/// <summary>After a standing change: on-duty reads move on, audiences are re-checked, pages refetch, and F1 sees who joined or left.</summary>
		private async Task PublishStandingEditAsync(Shift shift, StandingRosterEdit edit, string actorUserId, CancellationToken cancellationToken)
		{
			await InvalidateRosterAsync(shift.DepartmentId);

			try
			{
				if (_audienceChanges != null)
					await _audienceChanges.EnqueueManyAsync(shift.DepartmentId, edit.Added.Select(x => x.UserId).Concat(edit.Removed.Select(x => x.UserId)),
						ContentAudienceChangeSources.Shift, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ShiftId:{shift.ShiftId} standing roster audience re-check");
			}

			await RosterShiftUpdatedAsync(shift.DepartmentId, shift.ShiftId, ShiftRosterChanges.Standing);

			var day = await WorkflowDayAsync(shift, edit.FromLocalDay);
			var standing = RosterSegmentSources.Standing.ToString();
			foreach (var removed in edit.Removed)
				await PublishMemberRemovedAsync(shift, day, removed.GroupId, removed.UserId, standing, RemovalBySupervisor, actorUserId, true);
			foreach (var added in edit.Added)
				await PublishMemberAddedAsync(shift, day, added.GroupId, added.UserId, standing, actorUserId);
		}

		/// <summary>
		/// The classic Edit Shift standing roster save (<see cref="UpdateShiftPersonnel"/>) as a diff from the department's today: rows that
		/// ended before today and rows that start later stay as they are; a member and group no longer listed ends yesterday (or the row is
		/// deleted when it starts today); a new one starts today. The past is never rewritten (VS9).
		/// </summary>
		private async Task<StandingRosterEdit> PlanStandingSaveAsync(Shift dbShift, List<ShiftPerson> newPersonnel)
		{
			var department = await DepartmentOfAsync(dbShift);
			var wanted = (newPersonnel ?? new List<ShiftPerson>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId))
				.Select(x => new StandingRosterMember(x.UserId, x.GroupId));
			return StandingRoster.PlanReplace(dbShift.ShiftId, dbShift.Personnel, StandingRoster.LocalToday(department), wanted);
		}

		public async Task<ShiftActionResult<bool>> RemoveUserFromShiftDayGroupAsync(int shiftDayId, string userId, int? groupId, string removedByUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var schedule = await GetShiftDayScheduleAsync(shiftDayId);

			if (schedule == null)
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.NotFound);

			var group = NormalizeGroupId(groupId);
			var entries = schedule.Roster.Where(x => SameUser(x.UserId, userId) && x.DepartmentGroupId == group).ToList();

			if (!entries.Any())
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.NotOnShift);

			// The member's only group: the whole-day removal says the same thing and keeps one code path for notices.
			if (schedule.Roster.Count(x => SameUser(x.UserId, userId)) == entries.Count)
				return await RemoveUserFromShiftDayAsync(shiftDayId, userId, removedByUserId, note, cancellationToken);

			var now = DateTime.UtcNow;
			ShiftSignup marker = null;

			foreach (var entry in entries)
			{
				if (entry.ShiftSignupId.HasValue)
				{
					var signup = schedule.Signups.FirstOrDefault(x => x.ShiftSignupId == entry.ShiftSignupId.Value);
					if (signup == null)
						continue;

					MarkRemoved(signup, removedByUserId, note, now);
					marker = await _shiftSignupRepository.SaveOrUpdateAsync(signup, cancellationToken, true);
					await CloseOpenTradesForSignupAsync(signup.ShiftSignupId, schedule.Trades, removedByUserId, note, now, cancellationToken);
				}
				else
				{
					var exclusion = new ShiftSignup
					{
						ShiftId = schedule.Shift.ShiftId,
						ShiftDay = schedule.Day.Day,
						SignupTimestamp = now,
						UserId = entry.UserId,
						DepartmentGroupId = entry.DepartmentGroupId,
						AssignedByUserId = removedByUserId
					};

					MarkRemoved(exclusion, removedByUserId, note, now);
					marker = await _shiftSignupRepository.SaveOrUpdateAsync(exclusion, cancellationToken, true);
				}
			}

			await PublishRosterChangeAsync(schedule.Shift.DepartmentId, ShiftQueueTypes.DayRemoved, schedule.Shift.ShiftId, marker?.ShiftSignupId ?? 0, 0, removedByUserId);
			await PublishMemberRemovedAsync(schedule.Shift, schedule.Day, group, userId, WorkflowSource(entries[0].Source),
				SameUser(removedByUserId, userId) ? RemovalWithdrawn : RemovalBySupervisor, removedByUserId, true);
			await RosterDayUpdatedAsync(schedule, ShiftRosterChanges.Removed);
			await PromoteFromWaitlistAsync(schedule.Day.ShiftDayId, new[] { group }, removedByUserId, cancellationToken);

			return ShiftActionResult<bool>.Ok(true);
		}

		public async Task<ShiftActionResult<ShiftSignup>> MoveUserOnShiftDayAsync(int shiftDayId, string userId, int? fromGroupId, int? toGroupId, string byUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var from = NormalizeGroupId(fromGroupId);
			var to = NormalizeGroupId(toGroupId);

			if (String.IsNullOrWhiteSpace(userId) || from == to)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.InvalidRequest);

			var schedule = await GetShiftDayScheduleAsync(shiftDayId);
			if (schedule == null)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.NotFound);

			if (IsOver(schedule))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.DayInPast);

			if (ValidateGroup(schedule.Shift, to, requireGroupWhenShiftHasGroups: false) != ShiftActionErrors.None)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.InvalidGroup);

			if (!schedule.Roster.Any(x => SameUser(x.UserId, userId) && x.DepartmentGroupId == from))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.NotOnShift);

			if (schedule.Roster.Any(x => SameUser(x.UserId, userId) && x.DepartmentGroupId == to && x.IsOnDuty()))
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.AlreadyOnRoster);

			// Add first, then take the old slot: a failure part way leaves the member on the day (in both groups) rather than off it.
			var assigned = await AssignUserToShiftDayAsync(shiftDayId, userId, to, byUserId, cancellationToken);
			if (!assigned.Success)
				return assigned;

			var removed = await RemoveUserFromShiftDayGroupAsync(shiftDayId, userId, from, byUserId, note, cancellationToken);
			return removed.Success ? assigned : ShiftActionResult<ShiftSignup>.Fail(removed.Error);
		}
	}
}
