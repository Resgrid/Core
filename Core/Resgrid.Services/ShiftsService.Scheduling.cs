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
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Day-level scheduling on top of the shift definitions: resolved rosters, open needs, who is on duty now, signups
	/// with supervisor approval, single-day roster edits and trades. Rosters come from <see cref="IRosterService"/> (SM1), whose
	/// rules live in <see cref="RosterResolver"/> and <see cref="ShiftRosterBuilder"/>; this part applies the workflow.
	/// </summary>
	public partial class ShiftsService
	{
		/// <summary>The roster read model every schedule and on-duty question goes through (SM1).</summary>
		private IRosterService Roster => _roster?.Value ?? throw new InvalidOperationException("ShiftsService needs IRosterService for schedules.");

		#region Schedules

		public Task<ShiftDaySchedule> GetShiftDayScheduleAsync(int shiftDayId) => Roster.GetScheduleForDayAsync(shiftDayId);

		/// <summary>A day with certification warnings and overlaps (SF-21, SF-22) for the day view.</summary>
		public Task<ShiftDaySchedule> GetShiftDayScheduleWithChecksAsync(int shiftDayId) => Roster.GetScheduleForDayAsync(shiftDayId, RosterChecks.All);

		public Task<List<ShiftDaySchedule>> GetShiftDaySchedulesForDateRangeAsync(int departmentId, DateTime startDate, DateTime endDate, int? shiftId = null) =>
			Roster.GetSchedulesForLocalDatesAsync(departmentId, startDate, endDate, shiftId);

		/// <summary>
		/// The shortest look-back the "running now" questions use (a day the department's longest shift started that many days ago can still run);
		/// the roster derives the real one from the shifts' durations (SF-25).
		/// </summary>
		public const int ActiveShiftLookBackDays = 7;

		public Task<List<ShiftDaySchedule>> GetActiveShiftDaySchedulesAsync(int departmentId, DateTime timestampUtc) =>
			Roster.GetSchedulesOverlappingAsync(departmentId, timestampUtc, timestampUtc);

		public Task<List<ShiftDaySchedule>> GetShiftDaySchedulesOverlappingAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
			Roster.GetSchedulesOverlappingAsync(departmentId, fromUtc, toUtc);

		public async Task<List<ShiftDaySchedule>> GetShiftDaysStartingWithinDayAsync(DateTime timestampUtc)
		{
			var schedules = new List<ShiftDaySchedule>();

			// The upcoming query covers two UTC calendar days from its reference; asking from today and tomorrow covers
			// "the next 24 hours local" for every time zone.
			var shifts = new Dictionary<int, Shift>();
			foreach (var reference in new[] { timestampUtc, timestampUtc.AddDays(1) })
			{
				foreach (var shift in (await _shiftsRepository.GetUpcomingShiftAndDaysAsync(reference)) ?? Enumerable.Empty<Shift>())
				{
					if (shift != null && !shifts.ContainsKey(shift.ShiftId))
						shifts.Add(shift.ShiftId, shift);
				}
			}

			foreach (var shift in shifts.Values)
			{
				try
				{
					shift.Department = shift.Department ?? await _departmentsService.GetDepartmentByIdAsync(shift.DepartmentId, false);

					if (shift.Department == null || shift.Days == null)
						continue;

					foreach (var day in shift.Days.Where(x => x != null))
					{
						day.Shift = shift;
						var (startUtc, _) = ShiftTimes.UtcWindow(day, shift, shift.Department);

						if (startUtc > timestampUtc && startUtc <= timestampUtc.AddHours(24))
							schedules.Add(await Roster.BuildScheduleAsync(shift, day));
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"DepartmentId:{shift.DepartmentId} ShiftId:{shift.ShiftId}");
				}
			}

			return schedules;
		}

		public async Task<List<string>> GetOnDutyUserIdsForGroupAsync(int departmentId, int departmentGroupId, DateTime timestampUtc)
		{
			var onDuty = await GetOnDutyUserIdsForGroupsAsync(departmentId, new[] { departmentGroupId }, timestampUtc);

			return onDuty != null && onDuty.TryGetValue(departmentGroupId, out var userIds) ? userIds : new List<string>();
		}

		/// <summary>
		/// On-duty members per group from the resolver (static crews included when the department chose it, D6). A failed roster read returns
		/// null, never an empty roster (SF-13): every dispatch caller then applies its one fallback (page the whole group).
		/// </summary>
		public async Task<Dictionary<int, List<string>>> GetOnDutyUserIdsForGroupsAsync(int departmentId, IEnumerable<int> departmentGroupIds, DateTime timestampUtc)
		{
			try
			{
				return await Roster.GetOnDutyUserIdsForGroupsAsync(departmentId, departmentGroupIds, timestampUtc);
			}
			catch (RosterUnavailableException ex)
			{
				Logging.LogException(ex, $"On duty for department {departmentId}: the roster could not be read; callers fall back to whole groups.");
				return null;
			}
		}

		#endregion Schedules

		#region Signups and single-day edits

		public Task<ShiftActionResult<ShiftSignup>> SignupUserForShiftDayAsync(int shiftDayId, int? departmentGroupId, string userId,
			CancellationToken cancellationToken = default, string laborRuleReason = null) =>
			AdmitAsync(shiftDayId, departmentGroupId, userId, ShiftAdmissionKind.Signup, userId, laborRuleReason, cancellationToken);

		public Task<ShiftActionResult<ShiftSignup>> AssignUserToShiftDayAsync(int shiftDayId, string userId, int? departmentGroupId, string assignedByUserId,
			CancellationToken cancellationToken = default, string laborRuleReason = null) =>
			AdmitAsync(shiftDayId, departmentGroupId, userId, ShiftAdmissionKind.Assign, assignedByUserId, laborRuleReason, cancellationToken);

		private async Task<ShiftActionResult<ShiftSignup>> AdmitAsync(int dayId, int? groupId, string member, ShiftAdmissionKind kind,
			string actor, string reason, CancellationToken token)
		{
			var (schedule, result) = await _admission.AdmitAsync(dayId, groupId, member, kind, actor, reason, token);
			if (!result.Success) return result;

			await _admission.AfterCommitAsync(() => PublishAdmissionAsync(schedule, result.Item, kind, actor));
			return result;
		}

		private async Task PublishAdmissionAsync(ShiftDaySchedule schedule, ShiftSignup signup, ShiftAdmissionKind kind, string actor)
		{
			var shift = schedule.Shift;
			var assigned = kind == ShiftAdmissionKind.Assign || kind == ShiftAdmissionKind.Promote;
			if (signup.ApprovalPending)
				await PublishRosterChangeAsync(shift.DepartmentId, ShiftQueueTypes.SignupPendingApproval, shift.ShiftId, signup.ShiftSignupId, 0, signup.UserId);
			else if (kind != ShiftAdmissionKind.JoinWaitlist && kind != ShiftAdmissionKind.LeaveWaitlist)
			{
				if (assigned)
					await PublishRosterChangeAsync(shift.DepartmentId, ShiftQueueTypes.DayAssigned, shift.ShiftId, signup.ShiftSignupId, 0, actor);
				else
					await InvalidateRosterAsync(shift.DepartmentId);
				await PublishMemberAddedAsync(shift, schedule.Day, signup.DepartmentGroupId, signup.UserId, WorkflowSource(signup), actor);
			}
			await RosterDayUpdatedAsync(schedule, assigned && !signup.ApprovalPending ? ShiftRosterChanges.Assigned : ShiftRosterChanges.Signup);
		}

		public async Task<ShiftActionResult<bool>> RemoveUserFromShiftDayAsync(int shiftDayId, string userId, string removedByUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var schedule = await GetShiftDayScheduleAsync(shiftDayId);

			if (schedule == null)
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.NotFound);

			var entries = schedule.Roster.Where(x => SameUser(x.UserId, userId)).ToList();

			if (!entries.Any())
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.NotOnShift);

			var now = DateTime.UtcNow;
			ShiftSignup marker = null;

			foreach (var entry in entries)
			{
				if (entry.ShiftSignupId.HasValue)
				{
					// The slot's signup is marked denied rather than deleted so the person can see what happened. For a
					// trade replacement this is the original owner's signup: the slot is left open, not handed back.
					var signup = schedule.Signups.FirstOrDefault(x => x.ShiftSignupId == entry.ShiftSignupId.Value);

					if (signup == null)
						continue;

					MarkRemoved(signup, removedByUserId, note, now);
					marker = await _shiftSignupRepository.SaveOrUpdateAsync(signup, cancellationToken, true);

					await CloseOpenTradesForSignupAsync(signup.ShiftSignupId, schedule.Trades, removedByUserId, note, now, cancellationToken);
				}
				else
				{
					// Standing roster: a removal for just this day, in this slot's group only (D20), takes them off it and leaves the rest of the month.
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
			// F1 (SM1): the member taking themselves off withdrew; anyone else removed them.
			await PublishMemberRemovedAsync(schedule.Shift, schedule.Day, entries[0].DepartmentGroupId, userId, WorkflowSource(entries[0].Source),
				SameUser(removedByUserId, userId) ? RemovalWithdrawn : RemovalBySupervisor, removedByUserId, true);
			await RosterDayUpdatedAsync(schedule, ShiftRosterChanges.Removed);
			await PromoteFromWaitlistAsync(schedule.Day.ShiftDayId, entries.Select(x => x.DepartmentGroupId), removedByUserId, cancellationToken); // SM2 waitlist

			return ShiftActionResult<bool>.Ok(true);
		}

		public async Task<ShiftActionResult<ShiftSignup>> ReviewShiftSignupAsync(int shiftSignupId, bool approve, string reviewerUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var signup = await _shiftSignupRepository.GetByIdAsync(shiftSignupId);

			if (signup == null)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.NotFound);

			if (!signup.ApprovalPending || signup.Denied)
				return ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.NotPending);

			var shift = await _shiftsRepository.GetByIdAsync(signup.ShiftId);

			signup.ApprovalPending = false;
			signup.Denied = !approve;
			signup.ReviewedByUserId = reviewerUserId;
			signup.ReviewedOn = DateTime.UtcNow;
			signup.ReviewNote = note;

			signup = await _shiftSignupRepository.SaveOrUpdateAsync(signup, cancellationToken, true);

			if (shift != null)
			{
				await PublishRosterChangeAsync(shift.DepartmentId, ShiftQueueTypes.SignupReviewed, shift.ShiftId, signup.ShiftSignupId, 0, reviewerUserId);
				// F1 (SM1): an approval puts the member on the day; a denial removes the request (it was never on the roster).
				var reviewedDay = await WorkflowDayAsync(shift, signup.ShiftDay);
				if (approve)
					await PublishMemberAddedAsync(shift, reviewedDay, signup.DepartmentGroupId, signup.UserId, WorkflowSource(signup), reviewerUserId);
				else
					await PublishMemberRemovedAsync(shift, reviewedDay, signup.DepartmentGroupId, signup.UserId, WorkflowSource(signup), RemovalDenied, reviewerUserId, false);
				await RosterSignupDayUpdatedAsync(shift.DepartmentId, signup, ShiftRosterChanges.Reviewed);
				if (!approve)
					await PromoteAfterSignupLeftAsync(signup, reviewerUserId, cancellationToken); // SM2 waitlist: the pending request held a slot
			}

			return ShiftActionResult<ShiftSignup>.Ok(signup);
		}

		public async Task<List<ShiftSignup>> GetPendingShiftSignupsAsync(int departmentId)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);

			if (department == null)
				return new List<ShiftSignup>();

			var localToday = DateTime.UtcNow.TimeConverter(department).Date;
			var signups = await _shiftSignupRepository.GetShiftSignupsByDepartmentIdAndDateRangeAsync(departmentId, localToday.AddDays(-1), localToday.AddYears(2));
			var pending = (signups ?? Enumerable.Empty<ShiftSignup>()).Where(x => x.ApprovalPending && !x.Denied).ToList();

			if (!pending.Any())
				return pending;

			var shifts = (await GetAllShiftsByDepartmentAsync(departmentId)).ToDictionary(x => x.ShiftId);
			var groups = (await _departmentGroupsService.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>()).ToDictionary(x => x.DepartmentGroupId);

			foreach (var signup in pending)
			{
				if (shifts.TryGetValue(signup.ShiftId, out var shift))
					signup.Shift = shift;

				if (signup.DepartmentGroupId.HasValue && groups.TryGetValue(signup.DepartmentGroupId.Value, out var group))
					signup.Group = group;
			}

			return pending.Where(x => x.Shift != null).OrderBy(x => x.ShiftDay).ToList();
		}

		#endregion Signups and single-day edits

		#region Trades

		public async Task<ShiftActionResult<ShiftSignupTrade>> RequestTradeAsync(int shiftDayId, string userId, List<string> userIds, string note,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var schedule = await GetShiftDayScheduleAsync(shiftDayId);

			if (schedule == null)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotFound);

			var entry = schedule.Roster.FirstOrDefault(x => SameUser(x.UserId, userId) && x.IsOnDuty());

			if (entry == null)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotOnShift);

			// A slot someone traded to you is still backed by their signup; trading it on again is not supported.
			if (entry.Source == ShiftRosterSources.Trade)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidRequest);

			var signupId = entry.ShiftSignupId;

			if (!signupId.HasValue)
			{
				if (IsOver(schedule))
					return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.DayInPast);

				// People on the standing roster have no row for a single day. Give them one, in the group they are
				// scheduled for, so the day can be traded without touching the rest of the month.
				var slot = await _shiftSignupRepository.SaveOrUpdateAsync(new ShiftSignup
				{
					ShiftId = schedule.Shift.ShiftId,
					ShiftDay = schedule.Day.Day,
					SignupTimestamp = DateTime.UtcNow,
					UserId = entry.UserId,
					DepartmentGroupId = entry.DepartmentGroupId
				}, cancellationToken, true);

				signupId = slot.ShiftSignupId;
			}

			return await RequestTradeForSignupAsync(signupId.Value, userId, userIds, note, cancellationToken);
		}

		public async Task<ShiftActionResult<ShiftSignupTrade>> RequestTradeForSignupAsync(int shiftSignupId, string userId, List<string> userIds, string note,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var signup = await GetShiftSignupByIdAsync(shiftSignupId);

			if (signup == null)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotFound);

			if (!SameUser(signup.UserId, userId))
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotAllowed);

			if (!signup.IsActive())
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidRequest);

			var shift = await GetShiftByIdAsync(signup.ShiftId);

			if (shift == null)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotFound);

			shift.Department = shift.Department ?? await _departmentsService.GetDepartmentByIdAsync(shift.DepartmentId, false);

			// The saved occurrence: a day already running when the shift's times were edited keeps its stored window (both checks below use it).
			var sourceDay = await SavedShiftDayAsync(shift, signup.ShiftDay);

			if (IsOver(sourceDay, shift.Department, shift))
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.DayInPast);

			var existing = await _shiftSignupTradeRepository.GetShiftSignupTradeBySourceShiftSignupIdAsync(shiftSignupId);

			if (existing != null && !existing.Denied)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.TradeExists);

			// A day this user took as a swap-back is worked by the other person now.
			var swappedAway = await _shiftSignupTradeRepository.GetShiftSignupTradeByTargetShiftSignupIdAsync(shiftSignupId);

			if (swappedAway != null && swappedAway.IsTradeComplete())
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotOnShift);

			// Naming nobody opens the request to everyone eligible for the slot; naming people asks only them.
			var invited = NormalizeUserIds(userIds, userId);

			if (invited.Any())
			{
				var members = await _departmentsService.GetAllMembersForDepartmentAsync(shift.DepartmentId) ?? new List<DepartmentMember>();
				var memberIds = new HashSet<string>(members.Where(x => !x.IsDeleted).Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);

				if (invited.Any(x => !memberIds.Contains(x)))
					return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotAllowed);
			}

			// The department's trade rules (SM4 trade ledger): lead time before the shift, open requests and hours owed.
			var sourceStartUtc = shift.Department != null
				? ShiftTimes.UtcWindow(sourceDay, shift, shift.Department).StartUtc
				: ShiftTradeLedgerService.ToUtc(ShiftTimeWindow.GetWindow(signup.ShiftDay, shift).Start, null);
			var ruleCheck = await CheckTradeRulesAsync(shift.DepartmentId, userId, sourceStartUtc);

			if (ruleCheck != ShiftActionErrors.None)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ruleCheck);

			var trade = new ShiftSignupTrade
			{
				SourceShiftSignupId = signup.ShiftSignupId,
				DepartmentId = shift.DepartmentId,
				SourceUserId = signup.UserId,
				SourceDay = signup.ShiftDay.Date,
				IsOpen = !invited.Any(),
				RequestedOn = DateTime.UtcNow,
				Note = note,
				Users = invited.Select(x => new ShiftSignupTradeUser { UserId = x }).ToList()
			};

			trade = await _shiftSignupTradeRepository.SaveOrUpdateAsync(trade, cancellationToken);

			await PublishAsync(shift.DepartmentId, number => _eventAggregator.SendMessage<ShiftTradeRequestedEvent>(new ShiftTradeRequestedEvent
			{
				DepartmentId = shift.DepartmentId,
				DepartmentNumber = number,
				ShiftSignupTradeId = trade.ShiftSignupTradeId
			}));

			return ShiftActionResult<ShiftSignupTrade>.Ok(trade);
		}

		public async Task<ShiftActionResult<ShiftSignupTrade>> RequestWorkshiftTradeAsync(int departmentId, string workshiftDayId, string userId, string note,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var staffing = _shiftStaffingService != null ? await _shiftStaffingService.Value.GetWorkshiftDayStaffingAsync(workshiftDayId) : null;

			if (staffing == null || _workShiftsService == null)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotFound);

			var workshift = await _workShiftsService.Value.GetWorkshiftByIdAsync(staffing.WorkshiftId);

			if (workshift == null || workshift.DepartmentId != departmentId)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotFound);

			if (staffing.IsOver)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.DayInPast);

			var entry = staffing.Personnel.FirstOrDefault(x => SameUser(x.UserId, userId));

			if (entry == null)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotOnShift);

			// A slot traded to you belongs to the person who traded it; trading it on again is not supported.
			if (entry.RosterSource == ShiftRosterSources.Trade)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidRequest);

			var localToday = staffing.Day.Date;
			var existing = (await _shiftSignupTradeRepository.GetShiftSignupTradesByDepartmentIdAsync(departmentId, localToday) ?? Enumerable.Empty<ShiftSignupTrade>())
				.FirstOrDefault(x => x.IsWorkshiftTrade() && x.WorkshiftDayId == workshiftDayId && SameUser(x.SourceUserId, userId) && !x.Denied);

			if (existing != null)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.TradeExists);

			var workshiftDepartment = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
			var ruleCheck = await CheckTradeRulesAsync(departmentId, userId, ShiftTradeLedgerService.ToUtc(staffing.Start, workshiftDepartment));

			if (ruleCheck != ShiftActionErrors.None)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ruleCheck);

			var trade = await _shiftSignupTradeRepository.SaveOrUpdateAsync(new ShiftSignupTrade
			{
				DepartmentId = departmentId,
				SourceUserId = entry.UserId,
				SourceDay = staffing.Day.Date,
				WorkshiftId = workshift.WorkshiftId,
				WorkshiftDayId = staffing.WorkshiftDayId,
				UnitId = entry.UnitId,
				DepartmentGroupId = entry.DepartmentGroupId,
				IsOpen = true,
				RequestedOn = DateTime.UtcNow,
				Note = note
			}, cancellationToken);

			await PublishAsync(departmentId, number => _eventAggregator.SendMessage<ShiftTradeRequestedEvent>(new ShiftTradeRequestedEvent
			{
				DepartmentId = departmentId,
				DepartmentNumber = number,
				ShiftSignupTradeId = trade.ShiftSignupTradeId
			}));

			return ShiftActionResult<ShiftSignupTrade>.Ok(trade);
		}

		public async Task<ShiftTradeEligibility> GetTradeEligibilityAsync(ShiftSignupTrade trade)
		{
			var departmentId = trade?.GetDepartmentId();

			if (trade == null || !departmentId.HasValue)
				return null;

			var eligibility = new ShiftTradeEligibility { SourceUserId = trade.GetSourceUserId() };
			var members = await _departmentsService.GetAllMembersForDepartmentAsync(departmentId.Value) ?? new List<DepartmentMember>();

			foreach (var member in members.Where(x => x != null && !x.IsDeleted && x.IsDisabled != true && !String.IsNullOrWhiteSpace(x.UserId)))
				eligibility.MemberIds.Add(member.UserId);

			eligibility.RoleIdsByUser = await GetRoleIdsByUserAsync(departmentId.Value);

			if (trade.IsWorkshiftTrade())
			{
				var staffing = _shiftStaffingService != null ? await _shiftStaffingService.Value.GetWorkshiftDayStaffingAsync(trade.WorkshiftDayId) : null;

				foreach (var person in staffing?.Personnel ?? new List<ShiftDayStaffingPerson>())
					eligibility.OnDayUserIds.Add(person.UserId);

				return eligibility;
			}

			var source = trade.SourceShiftSignup;
			var shift = source != null ? await GetShiftByIdAsync(source.ShiftId) : null;
			var day = shift?.Days?.FirstOrDefault(x => x != null && x.Day.Date == source.ShiftDay.Date);

			if (day != null)
			{
				var schedule = await BuildScheduleForDayAsync(shift, day);

				foreach (var entry in schedule.Roster)
					eligibility.OnDayUserIds.Add(entry.UserId);
			}

			// The slot needs what its group requires of the person leaving it, no more.
			var group = shift?.Groups?.FirstOrDefault(x => x != null && x.DepartmentGroupId == source.DepartmentGroupId);

			if (group?.Roles != null && eligibility.RoleIdsByUser.TryGetValue(eligibility.SourceUserId ?? "", out var sourceRoles))
				eligibility.RequiredRoleIds = group.Roles.Where(x => x != null).Select(x => x.PersonnelRoleId).Where(sourceRoles.Contains).Distinct().ToList();

			return eligibility;
		}

		/// <summary>Each department member's personnel role ids; trade and sign-up role checks read the same map.</summary>
		private async Task<Dictionary<string, List<int>>> GetRoleIdsByUserAsync(int departmentId)
		{
			var result = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
			var roles = await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>();

			foreach (var pair in roles.Where(x => x.Key != null))
				result[pair.Key] = (pair.Value ?? new List<PersonnelRole>()).Where(x => x != null).Select(x => x.PersonnelRoleId).Distinct().ToList();

			return result;
		}

		/// <summary>
		/// May the picked person still take the slot. Someone the requester invited by name was never held to the slot's roles (the requester
		/// chose them), so only their membership and being free that day are checked again.
		/// </summary>
		private static ShiftActionErrors CheckTaker(ShiftSignupTrade trade, ShiftTradeEligibility eligibility, string takerUserId)
		{
			var check = eligibility?.Check(takerUserId) ?? ShiftActionErrors.NotAllowed;

			return check == ShiftActionErrors.NotEligible && !trade.IsOpen ? ShiftActionErrors.None : check;
		}

		/// <summary>
		/// A signup can pay for a trade as the swap-back day: it is a day of this department that has not ended, and no other trade already
		/// gives it away or takes it.
		/// </summary>
		private async Task<bool> CanSwapBackAsync(ShiftSignup signup, ShiftSignupTrade trade, int departmentId)
		{
			var shift = await GetShiftByIdAsync(signup.ShiftId);

			if (shift == null || shift.DepartmentId != departmentId)
				return false;

			var department = shift.Department ?? await _departmentsService.GetDepartmentByIdAsync(departmentId, false);

			if (IsOver(await SavedShiftDayAsync(shift, signup.ShiftDay), department, shift))
				return false;

			bool Claims(ShiftSignupTrade other) => other != null && other.ShiftSignupTradeId != trade.ShiftSignupTradeId && other.HasSelection() && !other.Denied;

			return !Claims(await _shiftSignupTradeRepository.GetShiftSignupTradeByTargetShiftSignupIdAsync(signup.ShiftSignupId)) &&
				!Claims(await _shiftSignupTradeRepository.GetShiftSignupTradeBySourceShiftSignupIdAsync(signup.ShiftSignupId));
		}

		public async Task<List<string>> GetTradeEligibleUserIdsAsync(ShiftSignupTrade trade)
		{
			var eligibility = await GetTradeEligibilityAsync(trade);

			return eligibility?.EligibleUserIds() ?? new List<string>();
		}

		public async Task<ShiftActionResult<ShiftSignupTrade>> RespondToTradeAsync(int shiftSignupTradeId, string userId, bool accept, string note, List<int> offeredShiftSignupIds,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var trade = await GetShiftTradeByIdAsync(shiftSignupTradeId);
			var departmentId = trade != null && HasTradeSubject(trade) ? trade.GetDepartmentId() : null;

			if (!departmentId.HasValue)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotFound);

			// Declining a request whose day was taken away from its owner is harmless; offering to take it is not possible.
			if ((trade.HasSelection() && !trade.Denied) || (accept && !trade.IsOpenForOffers()))
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidRequest);

			var participant = trade.Users?.FirstOrDefault(x => SameUser(x.UserId, userId));

			if (participant == null)
			{
				// Anyone eligible may apply for an open request; applying makes them a participant.
				if (!trade.IsOpen || !accept)
					return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotAllowed);

				if (await IsTradeDayOverAsync(trade))
					return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.DayInPast);

				var eligibility = await GetTradeEligibilityAsync(trade);
				var check = eligibility?.Check(userId) ?? ShiftActionErrors.NotAllowed;

				if (check != ShiftActionErrors.None)
					return ShiftActionResult<ShiftSignupTrade>.Fail(check);

				await _shiftSignupTradeUserRepository.SaveOrUpdateAsync(new ShiftSignupTradeUser
				{
					ShiftSignupTradeId = trade.ShiftSignupTradeId,
					UserId = userId,
					RespondedOn = DateTime.UtcNow
				}, cancellationToken, true);
			}

			if (!accept)
			{
				// Nothing was saved (the participant row went away): report that rather than an answer nobody recorded.
				if (!await RejectTradeRequestAsync(shiftSignupTradeId, userId, note, cancellationToken))
					return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotAllowed);

				await PublishAsync(departmentId.Value, number => _eventAggregator.SendMessage<ShiftTradeRejectedEvent>(new ShiftTradeRejectedEvent
				{
					DepartmentId = departmentId.Value,
					DepartmentNumber = number,
					ShiftSignupTradeId = shiftSignupTradeId,
					UserId = userId
				}));

				return ShiftActionResult<ShiftSignupTrade>.Ok(await GetShiftTradeByIdAsync(shiftSignupTradeId));
			}

			var offers = (offeredShiftSignupIds ?? new List<int>()).Distinct().ToList();

			// A static shift day has no signup to swap back against; applicants simply take it.
			if (trade.IsWorkshiftTrade() && offers.Any())
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidOffer);

			foreach (var offerId in offers)
			{
				var offered = await _shiftSignupRepository.GetByIdAsync(offerId);

				if (offered == null || !SameUser(offered.UserId, userId) || !offered.IsActive() || offered.ShiftSignupId == trade.SourceShiftSignupId ||
					!await CanSwapBackAsync(offered, trade, departmentId.Value))
					return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidOffer);
			}

			if (!await ProposeShiftDaysForTradeAsync(shiftSignupTradeId, userId, note, offers, cancellationToken))
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotAllowed);

			await PublishAsync(departmentId.Value, number => _eventAggregator.SendMessage<ShiftTradeProposedEvent>(new ShiftTradeProposedEvent
			{
				DepartmentId = departmentId.Value,
				DepartmentNumber = number,
				ShiftSignupTradeId = shiftSignupTradeId,
				UserId = userId
			}));

			return ShiftActionResult<ShiftSignupTrade>.Ok(await GetShiftTradeByIdAsync(shiftSignupTradeId));
		}

		public Task<ShiftActionResult<ShiftSignupTrade>> FinishTradeAsync(int shiftSignupTradeId, string requesterUserId, string acceptedUserId, int? targetShiftSignupId,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			return PickTradeOfferAsync(shiftSignupTradeId, requesterUserId, false, acceptedUserId, targetShiftSignupId, cancellationToken);
		}

		public async Task<ShiftActionResult<ShiftSignupTrade>> PickTradeOfferAsync(int shiftSignupTradeId, string actingUserId, bool asApprover, string acceptedUserId,
			int? targetShiftSignupId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var trade = await GetShiftTradeByIdAsync(shiftSignupTradeId);
			var departmentId = trade != null && HasTradeSubject(trade) ? trade.GetDepartmentId() : null;

			if (!departmentId.HasValue)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotFound);

			var isRequester = SameUser(trade.GetSourceUserId(), actingUserId);

			if (!asApprover && !isRequester)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotAllowed);

			// Once picked, the choice stands unless a supervisor denied it, in which case another offer can be picked. A trade closed because its
			// owner was taken off the day is denied too, but there is nothing left to give away.
			if (!trade.IsOpenForOffers())
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidRequest);

			if (await IsTradeDayOverAsync(trade))
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.DayInPast);

			var offeredUsers = (trade.Users ?? new List<ShiftSignupTradeUser>()).Where(x => x.Offered && !x.Declined).ToList();
			string takerUserId;
			int? swapBackSignupId = null;

			if (targetShiftSignupId.HasValue && targetShiftSignupId.Value > 0)
			{
				// Only a signup a participant actually put up for this trade can be taken as the swap-back day.
				var offeringUser = offeredUsers.FirstOrDefault(x => x.Shifts != null && x.Shifts.Any(y => y.ShiftSignupId == targetShiftSignupId.Value));
				var target = offeringUser != null && !trade.IsWorkshiftTrade() ? await _shiftSignupRepository.GetByIdAsync(targetShiftSignupId.Value) : null;

				if (target == null || !target.IsActive() || !SameUser(target.UserId, offeringUser.UserId) || !await CanSwapBackAsync(target, trade, departmentId.Value))
					return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidOffer);

				swapBackSignupId = target.ShiftSignupId;
				takerUserId = target.UserId;
			}
			else if (!String.IsNullOrWhiteSpace(acceptedUserId))
			{
				var accepted = offeredUsers.FirstOrDefault(x => SameUser(x.UserId, acceptedUserId));

				if (accepted == null)
					return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidOffer);

				takerUserId = accepted.UserId;
			}
			else
			{
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.InvalidRequest);
			}

			// The taker offered some time ago: they may have left, been put on that day or lost the role since.
			var takerCheck = CheckTaker(trade, await GetTradeEligibilityAsync(trade), takerUserId);

			if (takerCheck != ShiftActionErrors.None)
				return ShiftActionResult<ShiftSignupTrade>.Fail(takerCheck);

			trade.TargetShiftSignupId = swapBackSignupId;
			trade.UserId = swapBackSignupId.HasValue ? null : takerUserId;

			var shift = trade.SourceShiftSignup?.Shift;

			trade.Denied = false;

			if (asApprover)
			{
				// An approver's pick is the approval.
				trade.ApprovalPending = false;
				trade.ReviewedByUserId = actingUserId;
				trade.ReviewedOn = DateTime.UtcNow;
				trade.ReviewNote = null;
			}
			else
			{
				// The shift's own setting, or the department's trade rules (every trade, or above an hours-owed threshold).
				trade.ApprovalPending = await TradeNeedsApprovalAsync(trade, shift?.RequireApproval == true);
			}

			await _shiftSignupTradeRepository.SaveOrUpdateAsync(trade, cancellationToken, true);

			if (trade.ApprovalPending)
			{
				await PublishRosterChangeAsync(departmentId.Value, ShiftQueueTypes.TradePendingApproval, shift?.ShiftId ?? 0, trade.SourceShiftSignupId ?? 0, trade.ShiftSignupTradeId, actingUserId);
			}
			else
			{
				await PublishAsync(departmentId.Value, number => _eventAggregator.SendMessage<ShiftTradeFilledEvent>(new ShiftTradeFilledEvent
				{
					DepartmentId = departmentId.Value,
					DepartmentNumber = number,
					ShiftSignupTradeId = trade.ShiftSignupTradeId,
					UserId = takerUserId
				}));
				await PublishTradeCompletedAsync(trade, takerUserId, actingUserId); // F1 (SM1)

				await RecordTradeLedgerAsync(departmentId.Value, trade.ShiftSignupTradeId, actingUserId);
			}

			await RosterTradeDaysUpdatedAsync(departmentId.Value, trade);

			return ShiftActionResult<ShiftSignupTrade>.Ok(await GetShiftTradeByIdAsync(shiftSignupTradeId));
		}

		public Task<ShiftActionResult<bool>> CancelTradeAsync(int shiftSignupTradeId, string requesterUserId,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			return CancelTradeAsync(shiftSignupTradeId, requesterUserId, false, cancellationToken);
		}

		public async Task<ShiftActionResult<bool>> CancelTradeAsync(int shiftSignupTradeId, string actingUserId, bool asSupervisor,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var trade = await GetShiftTradeByIdAsync(shiftSignupTradeId);
			var departmentId = trade != null && HasTradeSubject(trade) ? trade.GetDepartmentId() : null;

			if (!departmentId.HasValue)
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.NotFound);

			var sourceUserId = trade.GetSourceUserId();

			if (!asSupervisor && !SameUser(sourceUserId, actingUserId))
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.NotAllowed);

			if (trade.IsTradeComplete())
				return ShiftActionResult<bool>.Fail(ShiftActionErrors.InvalidRequest);

			// The trade row is deleted below, so the worker gets who to tell from the event itself.
			var notify = (trade.Users ?? new List<ShiftSignupTradeUser>())
				.Where(x => x != null && !x.Declined && !String.IsNullOrWhiteSpace(x.UserId))
				.Select(x => x.UserId)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();

			// Trade users and their offered days cascade with the trade.
			await _shiftSignupTradeRepository.DeleteAsync(trade, cancellationToken);

			await PublishAsync(departmentId.Value, number => _eventAggregator.SendMessage<ShiftRosterChangedEvent>(new ShiftRosterChangedEvent
			{
				DepartmentId = departmentId.Value,
				DepartmentNumber = number,
				ChangeType = ShiftQueueTypes.TradeCancelled,
				ShiftId = trade.SourceShiftSignup?.ShiftId ?? 0,
				ShiftSignupId = trade.SourceShiftSignupId ?? 0,
				ShiftSignupTradeId = trade.ShiftSignupTradeId,
				UserId = actingUserId,
				WorkshiftDayId = trade.WorkshiftDayId,
				SourceUserId = sourceUserId,
				UserIds = notify
			}));
			await RosterTradeDaysUpdatedAsync(departmentId.Value, trade);

			return ShiftActionResult<bool>.Ok(true);
		}

		public async Task<ShiftActionResult<ShiftSignupTrade>> ReviewTradeAsync(int shiftSignupTradeId, bool approve, string reviewerUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var trade = await GetShiftTradeByIdAsync(shiftSignupTradeId);
			var departmentId = trade != null && HasTradeSubject(trade) ? trade.GetDepartmentId() : null;

			if (!departmentId.HasValue)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotFound);

			if (!trade.ApprovalPending || trade.Denied)
				return ShiftActionResult<ShiftSignupTrade>.Fail(ShiftActionErrors.NotPending);

			trade.ApprovalPending = false;
			trade.Denied = !approve;
			trade.ReviewedByUserId = reviewerUserId;
			trade.ReviewedOn = DateTime.UtcNow;
			trade.ReviewNote = note;

			await _shiftSignupTradeRepository.SaveOrUpdateAsync(trade, cancellationToken, true);

			await PublishRosterChangeAsync(departmentId.Value, ShiftQueueTypes.TradeReviewed, trade.SourceShiftSignup?.ShiftId ?? 0, trade.SourceShiftSignupId ?? 0,
				trade.ShiftSignupTradeId, reviewerUserId);
			if (approve)
				await PublishTradeCompletedAsync(trade, trade.GetPickedUserId(), reviewerUserId); // F1 (SM1)

			await RecordTradeLedgerAsync(departmentId.Value, trade.ShiftSignupTradeId, reviewerUserId);
			await RosterTradeDaysUpdatedAsync(departmentId.Value, trade);

			return ShiftActionResult<ShiftSignupTrade>.Ok(await GetShiftTradeByIdAsync(shiftSignupTradeId));
		}

		public async Task<List<ShiftSignupTrade>> GetPendingTradesAsync(int departmentId)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);

			if (department == null)
				return new List<ShiftSignupTrade>();

			var localToday = DateTime.UtcNow.TimeConverter(department).Date;
			var trades = await _shiftSignupTradeRepository.GetShiftSignupTradesByDepartmentIdAsync(departmentId, localToday.AddDays(-1));

			return await LoadTradesAsync((trades ?? Enumerable.Empty<ShiftSignupTrade>()).Where(x => x.ApprovalPending && !x.Denied).Select(x => x.ShiftSignupTradeId));
		}

		public async Task<List<ShiftSignupTrade>> GetOpenTradesAsync(int departmentId)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);

			if (department == null)
				return new List<ShiftSignupTrade>();

			var localToday = DateTime.UtcNow.TimeConverter(department).Date;
			var trades = await _shiftSignupTradeRepository.GetShiftSignupTradesByDepartmentIdAsync(departmentId, localToday.AddDays(-1));
			var loaded = await LoadTradesAsync((trades ?? Enumerable.Empty<ShiftSignupTrade>()).Where(x => x.IsOpen && x.IsOpenForOffers()).Select(x => x.ShiftSignupTradeId));

			return loaded.Where(x => x.GetDepartmentId() == departmentId && x.IsOpenForOffers()).ToList();
		}

		public async Task<List<ShiftSignupTrade>> GetTradesForUserAsync(int departmentId, string userId)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);

			if (department == null)
				return new List<ShiftSignupTrade>();

			var localToday = DateTime.UtcNow.TimeConverter(department).Date;
			var departmentTrades = await _shiftSignupTradeRepository.GetShiftSignupTradesByDepartmentIdAsync(departmentId, localToday.AddDays(-1)) ?? Enumerable.Empty<ShiftSignupTrade>();
			var incoming = await _shiftSignupTradeRepository.GetAllOpenTradeRequestsByUserIdAsync(userId) ?? Enumerable.Empty<ShiftSignupTrade>();

			var ids = departmentTrades.Where(x => SameUser(x.GetSourceUserId(), userId)).Select(x => x.ShiftSignupTradeId)
				.Concat(incoming.Select(x => x.ShiftSignupTradeId));

			var trades = await LoadTradesAsync(ids);

			return trades.Where(x => HasTradeSubject(x) && x.GetDepartmentId() == departmentId).ToList();
		}

		public async Task<List<ShiftSignupTrade>> GetCompletedWorkshiftTradesAsync(int departmentId, DateTime startDate)
		{
			var trades = await _shiftSignupTradeRepository.GetShiftSignupTradesByDepartmentIdAsync(departmentId, startDate.Date) ?? Enumerable.Empty<ShiftSignupTrade>();

			return trades.Where(x => x != null && x.IsWorkshiftTrade() && x.IsTradeComplete()).ToList();
		}

		#endregion Trades

		#region Helpers

		/// <summary>A day of an already-loaded shift, resolved (the caller's shift and day as they are).</summary>
		private Task<ShiftDaySchedule> BuildScheduleForDayAsync(Shift shift, ShiftDay day) => Roster.BuildScheduleAsync(shift, day);

		private async Task<List<ShiftSignupTrade>> LoadTradesAsync(IEnumerable<int> tradeIds)
		{
			var trades = new List<ShiftSignupTrade>();

			foreach (var tradeId in tradeIds.Distinct())
			{
				var trade = await GetShiftTradeByIdAsync(tradeId);

				if (trade != null)
					trades.Add(trade);
			}

			return trades.OrderBy(x => x.SourceShiftSignup?.ShiftDay).ToList();
		}

		/// <summary>
		/// Clears the two non-cascading references to a signup: a trade using it as the swap-back day goes back to
		/// having no pick, and any offer that put it up is withdrawn.
		/// </summary>
		private async Task ReleaseTradeReferencesToSignupAsync(int shiftSignupId, CancellationToken cancellationToken)
		{
			for (var guard = 0; guard < 25; guard++)
			{
				var targeting = await _shiftSignupTradeRepository.GetShiftSignupTradeByTargetShiftSignupIdAsync(shiftSignupId);

				if (targeting == null)
					break;

				targeting.TargetShiftSignupId = null;
				targeting.ApprovalPending = false;
				await _shiftSignupTradeRepository.SaveOrUpdateAsync(targeting, cancellationToken, true);
			}

			var offers = await _shiftSignupTradeUserShiftsRepository.GetShiftSignupTradeUserShiftsBySignupIdAsync(shiftSignupId);

			foreach (var offer in offers ?? Enumerable.Empty<ShiftSignupTradeUserShift>())
				await _shiftSignupTradeUserShiftsRepository.DeleteAsync(offer, cancellationToken);
		}

		/// <summary>
		/// A person taken off a day can no longer hand that day to someone else, so an open or pending trade on the
		/// slot is closed as denied.
		/// </summary>
		private async Task CloseOpenTradesForSignupAsync(int shiftSignupId, IEnumerable<ShiftSignupTrade> trades, string userId, string note, DateTime now,
			CancellationToken cancellationToken)
		{
			foreach (var trade in trades.Where(x => x.SourceShiftSignupId == shiftSignupId && !x.Denied && !x.IsTradeComplete()))
			{
				trade.ApprovalPending = false;
				trade.Denied = true;
				trade.ReviewedByUserId = userId;
				trade.ReviewedOn = now;
				trade.ReviewNote = note;

				await _shiftSignupTradeRepository.SaveOrUpdateAsync(trade, cancellationToken, true);
			}
		}

		/// <summary>
		/// D20 (SF-05): a removal is its own kind, scoped to the row's group. Denied stays set so older clients still show the person as
		/// not on; the roster reads <see cref="ShiftSignup.Kind"/>.
		/// </summary>
		private static void MarkRemoved(ShiftSignup signup, string userId, string note, DateTime now)
		{
			signup.Kind = (int)ShiftSignupKinds.Removal;
			signup.Denied = true;
			signup.ApprovalPending = false;
			signup.ReviewedByUserId = userId;
			signup.ReviewedOn = now;
			signup.ReviewNote = note;
		}

		/// <summary>
		/// The trade's subject is loaded: the source signup and its shift, or for a static shift day its day and department.
		/// </summary>
		private static bool HasTradeSubject(ShiftSignupTrade trade)
		{
			if (trade == null)
				return false;

			if (trade.IsWorkshiftTrade())
				return trade.DepartmentId.HasValue;

			return trade.SourceShiftSignup?.Shift != null;
		}

		/// <summary>
		/// The department's trade rules for a new request (SM4 trade ledger). Fails open, by design: a rule that cannot be read never blocks the
		/// request (it is logged). A request is not a trade yet: the pick that completes it passes <see cref="TradeNeedsApprovalAsync"/>, which
		/// fails closed to an approver, so an outage of these reads never lets a trade complete with no one checking it.
		/// </summary>
		private async Task<ShiftActionErrors> CheckTradeRulesAsync(int departmentId, string userId, DateTime? shiftStartUtc)
		{
			if (_tradeLedger == null)
				return ShiftActionErrors.None;

			try
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
				var localToday = department != null ? DateTime.UtcNow.TimeConverter(department).Date : DateTime.UtcNow.Date;
				var trades = await _shiftSignupTradeRepository.GetShiftSignupTradesByDepartmentIdAsync(departmentId, localToday.AddDays(-1)) ?? Enumerable.Empty<ShiftSignupTrade>();
				var open = trades.Count(x => x != null && !x.Denied && !x.IsTradeComplete() && SameUser(x.GetSourceUserId(), userId));

				return await _tradeLedger.Value.CheckRequestAsync(departmentId, userId, shiftStartUtc, open);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts trade ledger: the trade rules could not be checked; the request goes ahead.");
				return ShiftActionErrors.None;
			}
		}

		/// <summary>
		/// Whether a pick waits for an approver: the shift's setting, or the department's trade rules. Fails closed: when the rules cannot be
		/// read, the pick waits for an approver (a person checks what the rule would have; nothing is blocked).
		/// </summary>
		private async Task<bool> TradeNeedsApprovalAsync(ShiftSignupTrade trade, bool shiftRequiresApproval)
		{
			if (shiftRequiresApproval || _tradeLedger == null)
				return shiftRequiresApproval;

			try
			{
				return await _tradeLedger.Value.NeedsApprovalAsync(trade, false);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts trade ledger: the trade approval rule could not be read; the pick waits for an approver.");
				return true;
			}
		}

		/// <summary>Records a completed trade in the ledger. Best effort: the ledger sweep records anything this misses.</summary>
		private async Task RecordTradeLedgerAsync(int departmentId, int shiftSignupTradeId, string actorUserId)
		{
			if (_tradeLedger == null)
				return;

			try
			{
				await _tradeLedger.Value.SyncTradeAsync(departmentId, shiftSignupTradeId, actorUserId, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts trade ledger: the trade could not be recorded; the ledger sweep records it.");
			}
		}

		private async Task<bool> IsTradeDayOverAsync(ShiftSignupTrade trade)
		{
			if (trade.IsWorkshiftTrade())
			{
				var staffing = _shiftStaffingService != null ? await _shiftStaffingService.Value.GetWorkshiftDayStaffingAsync(trade.WorkshiftDayId) : null;

				return staffing == null || staffing.IsOver;
			}

			var source = trade.SourceShiftSignup;
			var shift = source?.Shift;

			if (shift == null)
				return true;

			var department = shift.Department ?? await _departmentsService.GetDepartmentByIdAsync(shift.DepartmentId, false);

			return IsOver(await SavedShiftDayAsync(shift, source.ShiftDay), department, shift);
		}

		/// <summary>
		/// The shift's saved day on a date (with its stored instants), from the shift's loaded days or else the repository; a stand-in day with no
		/// stored instants (so the shift's times decide) when the shift has no day on that date.
		/// </summary>
		private async Task<ShiftDay> SavedShiftDayAsync(Shift shift, DateTime shiftDay)
		{
			var day = shift.Days?.FirstOrDefault(x => x != null && x.Day.Date == shiftDay.Date);

			if (day == null && shift.ShiftId > 0)
				day = ((await _shiftDaysRepository.GetAllShiftDaysByShiftIdAsync(shift.ShiftId)) ?? Enumerable.Empty<ShiftDay>())
					.FirstOrDefault(x => x != null && x.Day.Date == shiftDay.Date);

			return day ?? new ShiftDay { Day = shiftDay, Shift = shift, ShiftId = shift.ShiftId };
		}

		internal static bool IsOver(ShiftDaySchedule schedule)
		{
			return IsOver(schedule.Day, schedule.Shift.Department, schedule.Shift);
		}

		/// <summary>The occurrence has ended in department-local time: its stored window when it has one, else the shift's times.</summary>
		private static bool IsOver(ShiftDay day, Department department, Shift shift)
		{
			if (department == null)
				return false;

			return DateTime.UtcNow.TimeConverter(department) >= ShiftTimes.OccurrenceLocalWindow(day, shift ?? day.Shift, department).End;
		}

		private static int? NormalizeGroupId(int? departmentGroupId)
		{
			return departmentGroupId.HasValue && departmentGroupId.Value > 0 ? departmentGroupId : null;
		}

		internal static ShiftActionErrors ValidateGroup(Shift shift, int? groupId, bool requireGroupWhenShiftHasGroups)
		{
			var groups = shift.Groups ?? new List<ShiftGroup>();

			if (groupId.HasValue)
				return groups.Any(x => x.DepartmentGroupId == groupId.Value) ? ShiftActionErrors.None : ShiftActionErrors.InvalidGroup;

			if (requireGroupWhenShiftHasGroups && groups.Any())
				return ShiftActionErrors.InvalidGroup;

			return ShiftActionErrors.None;
		}

		private static List<string> NormalizeUserIds(IEnumerable<string> userIds, string excludeUserId)
		{
			return (userIds ?? Enumerable.Empty<string>())
				.Where(x => !String.IsNullOrWhiteSpace(x) && !SameUser(x, excludeUserId))
				.Select(x => x.Trim())
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
		}

		private static bool SameUser(string a, string b)
		{
			return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
		}

		private Task PublishRosterChangeAsync(int departmentId, ShiftQueueTypes type, int shiftId, int shiftSignupId, int shiftSignupTradeId, string userId)
		{
			return PublishAsync(departmentId, number => _eventAggregator.SendMessage<ShiftRosterChangedEvent>(new ShiftRosterChangedEvent
			{
				DepartmentId = departmentId,
				DepartmentNumber = number,
				ChangeType = type,
				ShiftId = shiftId,
				ShiftSignupId = shiftSignupId,
				ShiftSignupTradeId = shiftSignupTradeId,
				UserId = userId
			}));
		}

		/// <summary>
		/// Notifications are best effort: the roster change has already been saved, so a failure to queue a
		/// notification is logged rather than surfaced as a failed action.
		/// </summary>
		private async Task PublishAsync(int departmentId, Action<string> send)
		{
			// Every roster change and trade step comes through here: cached on-duty reads move to a new version first.
			await InvalidateRosterAsync(departmentId);

			try
			{
				var number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(departmentId);
				send(number);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"DepartmentId:{departmentId}");
			}
		}

		#endregion Helpers
	}
}
