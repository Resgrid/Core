using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Roster;

namespace Resgrid.Services
{
	/// <summary>
	/// F1 "shift_event" workflow events (shifts plan §12.2, triggers 351-355; 356 ShiftDayStarting is raised by worker 107): a shift deleted, days
	/// added to or removed from a shift, a member added to or removed from a shift day and the day's roster changed. Ids, names, counts, kinds and
	/// instants only; never a trade note, review note or reason (D38, §12.2 rule 2). Published after the change is stored and never fatal.
	/// </summary>
	public partial class ShiftsService
	{
		/// <summary>F1 RemovalKind values.</summary>
		public const string RemovalWithdrawn = "Withdrawn";
		public const string RemovalBySupervisor = "RemovedBySupervisor";
		public const string RemovalDenied = "Denied";

		/// <summary>F1 Source of a roster entry (RosterSegmentSources names; the standing roster is "Standing").</summary>
		public static string WorkflowSource(ShiftRosterSources source) =>
			source == ShiftRosterSources.Assigned ? RosterSegmentSources.Standing.ToString() : ((RosterSegmentSources)(int)source).ToString();

		/// <summary>F1 Source of a signup row: a supervisor's assignment or the member's own sign-up.</summary>
		public static string WorkflowSource(ShiftSignup signup) =>
			signup != null && signup.Kind == (int)ShiftSignupKinds.SupervisorAssigned
				? RosterSegmentSources.SupervisorAssigned.ToString()
				: RosterSegmentSources.Signup.ToString();

		/// <summary>A member joined a shift day: ShiftSignupAdded and ShiftRosterChanged (one added).</summary>
		private Task PublishMemberAddedAsync(Shift shift, ShiftDay day, int? groupId, string userId, string source, string actorUserId) =>
			PublishMemberChangeAsync(shift, day, groupId, userId, source, null, actorUserId, true, true);

		/// <summary>
		/// A member left a shift day (or a request for it was denied): ShiftSignupRemoved, and ShiftRosterChanged (one removed) when they were
		/// on the roster (<paramref name="rosterChanged"/>; a denied or withdrawn pending request never was).
		/// </summary>
		private Task PublishMemberRemovedAsync(Shift shift, ShiftDay day, int? groupId, string userId, string source, string removalKind, string actorUserId,
			bool rosterChanged) =>
			PublishMemberChangeAsync(shift, day, groupId, userId, source, removalKind, actorUserId, false, rosterChanged);

		/// <summary>The shift's saved day on a date (stand-in with no id when there is none), for an F1 payload.</summary>
		private async Task<ShiftDay> WorkflowDayAsync(Shift shift, DateTime date)
		{
			try
			{
				return shift == null ? null : await SavedShiftDayAsync(shift, date);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ShiftId:{shift?.ShiftId}");
				return new ShiftDay { Day = date, Shift = shift, ShiftId = shift?.ShiftId ?? 0 };
			}
		}

		private async Task PublishMemberChangeAsync(Shift shift, ShiftDay day, int? groupId, string userId, string source, string removalKind, string actorUserId,
			bool added, bool rosterChanged)
		{
			try
			{
				if (shift == null || day == null || String.IsNullOrWhiteSpace(userId))
					return;

				var (startsOn, endsOn) = await WorkflowWindowAsync(shift, day);
				var now = DateTime.UtcNow;

				ShiftWorkflowEvent Make(ShiftWorkflowChanges change) => new ShiftWorkflowEvent
				{
					DepartmentId = shift.DepartmentId,
					Change = change,
					ShiftId = shift.ShiftId,
					ShiftDayId = day.ShiftDayId > 0 ? day.ShiftDayId : (int?)null,
					ShiftName = shift.Name,
					ShiftCode = shift.Code,
					AssignmentType = ((ShiftAssignmentTypes)shift.AssignmentType).ToString(),
					GroupId = groupId.HasValue && groupId.Value > 0 ? groupId : null,
					StartsOn = startsOn,
					EndsOn = endsOn,
					MemberUserId = userId,
					Source = source,
					ActorUserId = actorUserId,
					OccurredOn = now
				};

				var member = Make(added ? ShiftWorkflowChanges.ShiftSignupAdded : ShiftWorkflowChanges.ShiftSignupRemoved);
				if (!added)
					member.RemovalKind = removalKind;
				ContentWorkflowContext.Publish(_eventAggregator, member);

				if (rosterChanged)
				{
					var roster = Make(ShiftWorkflowChanges.ShiftRosterChanged);
					roster.MembersAdded = added ? 1 : 0;
					roster.MembersRemoved = added ? 0 : 1;
					if (!added)
						roster.RemovalKind = removalKind;
					ContentWorkflowContext.Publish(_eventAggregator, roster);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts: the workflow event for shift {shift?.ShiftId} could not be published.");
			}
		}

		/// <summary>
		/// A completed trade (picked without approval, or approved): the taker joins the day in the trader's slot. ShiftSignupAdded (Source Trade)
		/// and ShiftRosterChanged (one added, one removed). Static (unit) shift trades have no shift day and raise nothing.
		/// </summary>
		private async Task PublishTradeCompletedAsync(ShiftSignupTrade trade, string takerUserId, string actorUserId)
		{
			try
			{
				var source = trade?.SourceShiftSignup;
				if (source == null || trade.IsWorkshiftTrade() || String.IsNullOrWhiteSpace(takerUserId))
					return;

				var shift = source.Shift ?? await _shiftsRepository.GetByIdAsync(source.ShiftId);
				var day = await WorkflowDayAsync(shift, source.ShiftDay);
				if (shift == null || day == null)
					return;

				var (startsOn, endsOn) = await WorkflowWindowAsync(shift, day);
				var now = DateTime.UtcNow;

				ShiftWorkflowEvent Make(ShiftWorkflowChanges change) => new ShiftWorkflowEvent
				{
					DepartmentId = shift.DepartmentId,
					Change = change,
					ShiftId = shift.ShiftId,
					ShiftDayId = day.ShiftDayId > 0 ? day.ShiftDayId : (int?)null,
					ShiftName = shift.Name,
					ShiftCode = shift.Code,
					AssignmentType = ((ShiftAssignmentTypes)shift.AssignmentType).ToString(),
					GroupId = source.DepartmentGroupId.HasValue && source.DepartmentGroupId.Value > 0 ? source.DepartmentGroupId : null,
					StartsOn = startsOn,
					EndsOn = endsOn,
					MemberUserId = takerUserId,
					Source = RosterSegmentSources.Trade.ToString(),
					ActorUserId = actorUserId,
					OccurredOn = now
				};

				ContentWorkflowContext.Publish(_eventAggregator, Make(ShiftWorkflowChanges.ShiftSignupAdded));
				var roster = Make(ShiftWorkflowChanges.ShiftRosterChanged);
				roster.MembersAdded = 1;
				roster.MembersRemoved = 1;
				ContentWorkflowContext.Publish(_eventAggregator, roster);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts: the workflow event for trade {trade?.ShiftSignupTradeId} could not be published.");
			}
		}

		/// <summary>
		/// Days were added to or removed from a shift (the days editor, the v4 day calls and rotation generation all go through
		/// UpdateShiftDatesAsync): one ShiftDaysChanged with the counts and the first and last date changed; nothing when no date changed.
		/// </summary>
		private void PublishDaysChanged(Shift shift, IEnumerable<ShiftDay> before, IEnumerable<ShiftDay> after)
		{
			try
			{
				if (shift == null)
					return;

				var beforeDates = new HashSet<DateTime>((before ?? Enumerable.Empty<ShiftDay>()).Where(x => x != null).Select(x => x.Day.Date));
				var afterDates = new HashSet<DateTime>((after ?? Enumerable.Empty<ShiftDay>()).Where(x => x != null).Select(x => x.Day.Date));
				var added = afterDates.Where(x => !beforeDates.Contains(x)).ToList();
				var removed = beforeDates.Where(x => !afterDates.Contains(x)).ToList();

				if (added.Count == 0 && removed.Count == 0)
					return;

				var changed = added.Concat(removed).ToList();
				ContentWorkflowContext.Publish(_eventAggregator, new ShiftWorkflowEvent
				{
					DepartmentId = shift.DepartmentId,
					Change = ShiftWorkflowChanges.ShiftDaysChanged,
					ShiftId = shift.ShiftId,
					ShiftName = shift.Name,
					ShiftCode = shift.Code,
					AssignmentType = ((ShiftAssignmentTypes)shift.AssignmentType).ToString(),
					DaysAdded = added.Count,
					DaysRemoved = removed.Count,
					FirstDay = changed.Min(),
					LastDay = changed.Max(),
					OccurredOn = DateTime.UtcNow
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts: the days-changed workflow event for shift {shift?.ShiftId} could not be published.");
			}
		}

		/// <summary>The shift was deleted: ShiftDeleted (351).</summary>
		private void PublishShiftDeleted(Shift shift)
		{
			if (shift == null)
				return;

			ContentWorkflowContext.Publish(_eventAggregator, new ShiftWorkflowEvent
			{
				DepartmentId = shift.DepartmentId,
				Change = ShiftWorkflowChanges.ShiftDeleted,
				ShiftId = shift.ShiftId,
				ShiftName = shift.Name,
				ShiftCode = shift.Code,
				AssignmentType = ((ShiftAssignmentTypes)shift.AssignmentType).ToString(),
				OccurredOn = DateTime.UtcNow
			});
		}

		private async Task<(DateTime? StartsOn, DateTime? EndsOn)> WorkflowWindowAsync(Shift shift, ShiftDay day)
		{
			var department = await DepartmentOfAsync(shift);
			if (department == null)
				return (null, null);

			var (start, end) = ShiftTimes.UtcWindow(day, shift, department);
			return (start, end);
		}
	}
}
