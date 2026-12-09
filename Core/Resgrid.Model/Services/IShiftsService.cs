using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{

	/// <summary>Interface IShiftsService</summary>
	public interface IShiftsService
	{

		/// <summary>Gets all shifts by department asynchronous.</summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Shift&gt;&gt;.</returns>
		Task<List<Shift>> GetAllShiftsByDepartmentAsync(int departmentId);

		/// <summary>Fresh administrative schedule evidence. Missing sources throw instead of becoming empty rosters.</summary>
		Task<List<ShiftDaySchedule>> ReadSchedulesForAdministrationAsync(int departmentId, DateTime localStart, DateTime localEnd,
			DateTime asOfUtc, int maximumRows, CancellationToken cancellationToken);


		/// <summary>
		/// Gets the shift by identifier asynchronous.
		/// </summary>
		/// <param name="shiftId">The shift identifier.</param>
		/// <returns>Task&lt;Shift&gt;.</returns>
		Task<Shift> GetShiftByIdAsync(int shiftId);


		/// <summary>Saves the shift asynchronous.</summary>
		/// <param name="shift">The shift.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Shift&gt;.</returns>
		Task<Shift> SaveShiftAsync(Shift shift, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Updates just the shift's start day, without cascading into its child collections.</summary>
		/// <param name="shift">The shift.</param>
		/// <param name="startDay">The day the shift starts on.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Shift&gt;.</returns>
		Task<Shift> UpdateShiftStartDayAsync(Shift shift, DateTime startDay, CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Updates the shift personnel.</summary>
		/// <param name="shift">The shift.</param>
		/// <param name="newPersonnel">The new personnel.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> UpdateShiftPersonnel(Shift shift, List<ShiftPerson> newPersonnel,
			ShiftManagementScope scope, CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Updates the shift dates asynchronous.</summary>
		/// <param name="shift">The shift.</param>
		/// <param name="days">The days.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> UpdateShiftDatesAsync(Shift shift, List<ShiftDay> days,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Updates the shift groups asynchronous.</summary>
		/// <param name="shift">The shift.</param>
		/// <param name="groups">The groups.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> UpdateShiftGroupsAsync(Shift shift, List<ShiftGroup> groups,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Deletes the shift.</summary>
		/// <param name="shift">The shift.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteShift(Shift shift, CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Deletes the shift groups by group identifier asynchronous.</summary>
		/// <param name="departmentGroupId">The department group identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteShiftGroupsByGroupIdAsync(int departmentGroupId,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>
		///   <para>
		/// Rejects the trade request asynchronous.
		/// </para>
		/// </summary>
		/// <param name="shiftTradeId">The shift trade identifier.</param>
		/// <param name="userId">The user identifier.</param>
		/// <param name="reason">The reason.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> RejectTradeRequestAsync(int shiftTradeId, string userId, string reason,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Proposes the shift days for trade asynchronous.</summary>
		/// <param name="shiftTradeId">The shift trade identifier.</param>
		/// <param name="userId">The user identifier.</param>
		/// <param name="reason">The reason.</param>
		/// <param name="signups">The signups.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> ProposeShiftDaysForTradeAsync(int shiftTradeId, string userId, string reason, List<int> signups,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Gets the shifts starting next day asynchronous.</summary>
		/// <param name="currentTime">The current time.</param>
		/// <returns>Task&lt;List&lt;Shift&gt;&gt;.</returns>
		Task<List<Shift>> GetShiftsStartingNextDayAsync(DateTime currentTime);


		/// <summary>Gets the shift days for day asynchronous.</summary>
		/// <param name="currentTime">The current time.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;ShiftDay&gt;&gt;.</returns>
		Task<List<ShiftDay>> GetShiftDaysForDayAsync(DateTime currentTime, int departmentId);


		/// <summary>Generates the shift notification text.</summary>
		/// <param name="shift">The shift.</param>
		/// <returns>System.String.</returns>
		string GenerateShiftNotificationText(Shift shift);


		/// <summary>Generates the shift trade notification text.</summary>
		/// <param name="profile">The profile.</param>
		/// <param name="trade">The trade.</param>
		/// <returns>System.String.</returns>
		string GenerateShiftTradeNotificationText(UserProfile profile, ShiftSignupTrade trade);


		/// <summary>Generates the shift trade rejection text.</summary>
		/// <param name="profile">The profile.</param>
		/// <param name="trade">The trade.</param>
		/// <returns>System.String.</returns>
		string GenerateShiftTradeRejectionText(UserProfile profile, ShiftSignupTrade trade);


		/// <summary>Generates the shift trade proposed text.</summary>
		/// <param name="profile">The profile.</param>
		/// <param name="trade">The trade.</param>
		/// <returns>System.String.</returns>
		string GenerateShiftTradeProposedText(UserProfile profile, ShiftSignupTrade trade);


		/// <summary>Generates the shift trade filled text.</summary>
		/// <param name="tradeProfile">The trade profile.</param>
		/// <param name="trade">The trade.</param>
		/// <returns>System.String.</returns>
		string GenerateShiftTradeFilledText(UserProfile tradeProfile, ShiftSignupTrade trade);


		/// <summary>Gets the shift day by identifier asynchronous.</summary>
		/// <param name="shiftDayId">The shift day identifier.</param>
		/// <returns>Task&lt;ShiftDay&gt;.</returns>
		Task<ShiftDay> GetShiftDayByIdAsync(int shiftDayId);


		/// <summary>Determines whether [is shift day filled asynchronous] [the specified shift day identifier].</summary>
		/// <param name="shiftDayId">The shift day identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> IsShiftDayFilledAsync(int shiftDayId);


		/// <summary>Gets the shift day needs asynchronous.</summary>
		/// <param name="shiftDayId">The shift day identifier.</param>
		/// <returns>Task&lt;Dictionary&lt;System.Int32, Dictionary&lt;System.Int32, System.Int32&gt;&gt;&gt;.</returns>
		Task<Dictionary<int, Dictionary<int, int>>> GetShiftDayNeedsAsync(int shiftDayId);


		/// <summary>Signups for shift day asynchronous.</summary>
		/// <param name="shiftId">The shift identifier.</param>
		/// <param name="shiftDay">The shift day.</param>
		/// <param name="departmentGroupId">The department group identifier.</param>
		/// <param name="userId">The user identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;ShiftSignup&gt;.</returns>
		Task<ShiftSignup> SignupForShiftDayAsync(int shiftId, DateTime shiftDay, int departmentGroupId, string userId,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Gets the shift signup by identifier asynchronous.</summary>
		/// <param name="shiftSignupId">The shift signup identifier.</param>
		/// <returns>Task&lt;ShiftSignup&gt;.</returns>
		Task<ShiftSignup> GetShiftSignupByIdAsync(int shiftSignupId);


		/// <summary>Determines whether [is user signed up for shift day asynchronous] [the specified shift day].</summary>
		/// <param name="shiftDay">The shift day.</param>
		/// <param name="userId">The user identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> IsUserSignedUpForShiftDayAsync(ShiftDay shiftDay, string userId, int? departmentGroupId);


		/// <summary>Gets the shift signps for shift day asynchronous.</summary>
		/// <param name="shiftDayId">The shift day identifier.</param>
		/// <returns>Task&lt;List&lt;ShiftSignup&gt;&gt;.</returns>
		Task<List<ShiftSignup>> GetShiftSignpsForShiftDayAsync(int shiftDayId);


		/// <summary>Gets the shift day for signup asynchronous.</summary>
		/// <param name="shiftSignupId">The shift signup identifier.</param>
		/// <returns>Task&lt;ShiftDay&gt;.</returns>
		Task<ShiftDay> GetShiftDayForSignupAsync(int shiftSignupId);


		/// <summary>Gets the shift signups for user asynchronous.</summary>
		/// <param name="userId">The user identifier.</param>
		/// <returns>Task&lt;List&lt;ShiftSignup&gt;&gt;.</returns>
		Task<List<ShiftSignup>> GetShiftSignupsForUserAsync(string userId);


		/// <summary>Deletes the shift signup asynchronous.</summary>
		/// <param name="signup">The signup.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteShiftSignupAsync(ShiftSignup signup,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Saves the trade asynchronous.</summary>
		/// <param name="trade">The trade.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;ShiftSignupTrade&gt;.</returns>
		Task<ShiftSignupTrade> SaveTradeAsync(ShiftSignupTrade trade,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Gets the open trade requests for user asynchronous.</summary>
		/// <param name="userId">The user identifier.</param>
		/// <returns>Task&lt;List&lt;ShiftSignupTrade&gt;&gt;.</returns>
		Task<List<ShiftSignupTrade>> GetOpenTradeRequestsForUserAsync(string userId);


		/// <summary>Gets the shift trade by identifier asynchronous.</summary>
		/// <param name="shiftTradeId">The shift trade identifier.</param>
		/// <returns>Task&lt;ShiftSignupTrade&gt;.</returns>
		Task<ShiftSignupTrade> GetShiftTradeByIdAsync(int shiftTradeId);


		/// <summary>Gets all shift staffings asynchronous.</summary>
		/// <returns>Task&lt;List&lt;ShiftStaffing&gt;&gt;.</returns>
		Task<List<ShiftStaffing>> GetAllShiftStaffingsAsync();


		/// <summary>Gets all shift staffings for department asynchronous.</summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;ShiftStaffing&gt;&gt;.</returns>
		Task<List<ShiftStaffing>> GetAllShiftStaffingsForDepartmentAsync(int departmentId);


		/// <summary>Gets the shift staffing by shift day asynchronous.</summary>
		/// <param name="shiftId">The shift identifier.</param>
		/// <param name="shiftDay">The shift day.</param>
		/// <returns>Task&lt;ShiftStaffing&gt;.</returns>
		Task<ShiftStaffing> GetShiftStaffingByShiftDayAsync(int shiftId, DateTime shiftDay);


		/// <summary>Saves the shift staffing asynchronous.</summary>
		/// <param name="staffing">The staffing.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;ShiftStaffing&gt;.</returns>
		Task<ShiftStaffing> SaveShiftStaffingAsync(ShiftStaffing staffing,
			CancellationToken cancellationToken = default(CancellationToken));


		/// <summary>Gets the shift groups by group identifier asynchronous.</summary>
		/// <param name="departmentGroupId">The department group identifier.</param>
		/// <returns>Task&lt;List&lt;ShiftGroup&gt;&gt;.</returns>
		Task<List<ShiftGroup>> GetShiftGroupsByGroupIdAsync(int departmentGroupId);

		/// <summary>
		/// Populates the shift data.
		/// </summary>
		/// <param name="shift">The shift.</param>
		/// <param name="getDepartment">if set to <c>true</c> [get department].</param>
		/// <param name="getPersonnel">if set to <c>true</c> [get personnel].</param>
		/// <param name="getGroups">if set to <c>true</c> [get groups].</param>
		/// <param name="getSignups">if set to <c>true</c> [get signups].</param>
		/// <param name="getAdmins">if set to <c>true</c> [get admins].</param>
		/// <returns>Task&lt;Shift&gt;.</returns>
		Task<Shift> PopulateShiftData(Shift shift, bool getDepartment, bool getPersonnel, bool getGroups,
			bool getSignups, bool getAdmins);


		/// <summary>
		/// 
		/// </summary>
		/// <param name="shift"></param>
		/// <param name="shiftDay"></param>
		/// <returns></returns>
		Task<bool> IsShiftDayFilledWithObjAsync(Shift shift, ShiftDay shiftDay);

		/// <summary>
		/// 
		/// </summary>
		/// <param name="shift"></param>
		/// <param name="shiftDay"></param>
		/// <returns></returns>
		Task<Dictionary<int, Dictionary<int, int>>> GetShiftDayNeedsObjAsync(Shift shift, ShiftDay shiftDay);


		Task<List<ShiftSignup>> GetShiftSignupsByDepartmentGroupIdAndDayAsync(int departmentGroupId, DateTime shiftDayDate);

		Task<List<ShiftPerson>> GetShiftPersonsForUserAsync(string userId);

		/// <summary>
		/// Everyone on a shift whose window (StartTime to EndTime, or Hours, in the department's local
		/// time) contains <paramref name="utcNow"/>: assigned personnel for assigned shifts, approved
		/// (not denied) signups for signup shifts, with completed trades applied (the resolved roster).
		/// </summary>
		Task<List<OnShiftAssignment>> GetOnShiftPersonnelAsync(int departmentId, DateTime utcNow);
	

		/// <summary>
		/// Saves only the shift row itself (name, times, colour, approval flag...), leaving Days, Groups, Personnel,
		/// Signups and Admins untouched. Use this for detail edits so a loaded collection is never re-synced.
		/// </summary>
		Task<Shift> UpdateShiftAsync(Shift shift, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// SM1 (shifts plan §4.2): sets a shift's start minute of the department-local day and its wall-clock duration (up to 14 days). Days that
		/// have not started take the new times; days that already started keep the times they ran with unless <paramref name="applyToPastDays"/>
		/// (callers audit that choice, SF-18). Returns the validation error, or None.
		/// </summary>
		Task<Resgrid.Model.Roster.ShiftTimeErrors> ChangeShiftTimesAsync(int shiftId, int startMinuteOfDay, int durationMinutes, bool applyToPastDays,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Builds the full schedule (resolved roster, needs, active flag, signups, trades) for one shift day.
		/// Returns null for an unknown day.
		/// </summary>
		Task<ShiftDaySchedule> GetShiftDayScheduleAsync(int shiftDayId);

		/// <summary>One shift day with certification warnings and overlaps on its roster entries (SF-21, SF-22; warn only).</summary>
		Task<ShiftDaySchedule> GetShiftDayScheduleWithChecksAsync(int shiftDayId);

		/// <summary>
		/// Schedules for every shift day in the department whose date is within [startDate, endDate] (department-local
		/// dates, inclusive), optionally for one shift only.
		/// </summary>
		Task<List<ShiftDaySchedule>> GetShiftDaySchedulesForDateRangeAsync(int departmentId, DateTime startDate, DateTime endDate, int? shiftId = null);

		/// <summary>
		/// Schedules for the department's shift days that are running at <paramref name="timestampUtc"/>, including a
		/// night shift that started the previous evening.
		/// </summary>
		Task<List<ShiftDaySchedule>> GetActiveShiftDaySchedulesAsync(int departmentId, DateTime timestampUtc);

		/// <summary>
		/// Schedules for the department's shift days running at any moment of [<paramref name="fromUtc"/>, <paramref name="toUtc"/>], from one
		/// schedule load (shift-driven staffing reads now through its look-ahead, so a short day between the two is never missed). Each
		/// day appears once; rosters (and leave) are as of <paramref name="fromUtc"/>.
		/// </summary>
		Task<List<ShiftDaySchedule>> GetShiftDaySchedulesOverlappingAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>
		/// Across all departments, the shift days that start within the next 24 hours of <paramref name="timestampUtc"/>
		/// (each in its department's local time), with resolved rosters, for the shift reminder worker.
		/// </summary>
		Task<List<ShiftDaySchedule>> GetShiftDaysStartingWithinDayAsync(DateTime timestampUtc);

		/// <summary>
		/// The people on duty for a department group right now: approved roster entries for that group on every
		/// running shift day, plus standing-roster people with no group on that shift who are members of the group.
		/// Empty when no shift covering the group is running.
		/// </summary>
		Task<List<string>> GetOnDutyUserIdsForGroupAsync(int departmentId, int departmentGroupId, DateTime timestampUtc);

		/// <summary>
		/// <see cref="GetOnDutyUserIdsForGroupAsync"/> for several groups off one schedule load: group id to the user
		/// ids on duty for it (an empty list when no running shift covers the group).
		/// </summary>
		Task<Dictionary<int, List<string>>> GetOnDutyUserIdsForGroupsAsync(int departmentId, IEnumerable<int> departmentGroupIds, DateTime timestampUtc);

		/// <summary>
		/// A user signs up for an open slot on a shift day. Validates the day, the group, and existing signups, and
		/// leaves the signup pending when the shift requires approval.
		/// </summary>
		Task<ShiftActionResult<ShiftSignup>> SignupUserForShiftDayAsync(int shiftDayId, int? departmentGroupId, string userId,
			CancellationToken cancellationToken = default(CancellationToken), string laborRuleReason = null);

		/// <summary>
		/// A supervisor puts a person on one shift day (single-day roster edit). Reactivates a day the person had been
		/// taken off. Not subject to approval.
		/// </summary>
		Task<ShiftActionResult<ShiftSignup>> AssignUserToShiftDayAsync(int shiftDayId, string userId, int? departmentGroupId, string assignedByUserId,
			CancellationToken cancellationToken = default(CancellationToken), string laborRuleReason = null);

		/// <summary>
		/// A supervisor takes a person off one shift day. Signups are marked denied (kept for the record) and a
		/// standing-roster person gets a denied signup for that day so the rest of the month is unchanged.
		/// </summary>
		Task<ShiftActionResult<bool>> RemoveUserFromShiftDayAsync(int shiftDayId, string userId, string removedByUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// A supervisor approves or denies a pending signup.
		/// </summary>
		Task<ShiftActionResult<ShiftSignup>> ReviewShiftSignupAsync(int shiftSignupId, bool approve, string reviewerUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Signups waiting for supervisor approval in the department whose day has not passed, with Shift and Group set.
		/// </summary>
		Task<List<ShiftSignup>> GetPendingShiftSignupsAsync(int departmentId);

		/// <summary>
		/// A user asks colleagues to take their slot on a shift day. People on the standing roster get a signup for
		/// that day created so the slot can be traded.
		/// </summary>
		Task<ShiftActionResult<ShiftSignupTrade>> RequestTradeAsync(int shiftDayId, string userId, List<string> userIds, string note,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Starts a trade on an existing signup owned by the caller.
		/// </summary>
		Task<ShiftActionResult<ShiftSignupTrade>> RequestTradeForSignupAsync(int shiftSignupId, string userId, List<string> userIds, string note,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// An invited user accepts (optionally offering their own signups as swap-backs) or declines a trade request.
		/// </summary>
		Task<ShiftActionResult<ShiftSignupTrade>> RespondToTradeAsync(int shiftSignupTradeId, string userId, bool accept, string note, List<int> offeredShiftSignupIds,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// The requester picks an offer: a user taking the slot outright, or one of the offered swap-back signups. On a
		/// shift that requires approval the trade then waits for a supervisor.
		/// </summary>
		Task<ShiftActionResult<ShiftSignupTrade>> FinishTradeAsync(int shiftSignupTradeId, string requesterUserId, string acceptedUserId, int? targetShiftSignupId,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// The requester withdraws a trade that has not taken effect.
		/// </summary>
		Task<ShiftActionResult<bool>> CancelTradeAsync(int shiftSignupTradeId, string requesterUserId,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// A supervisor approves or denies a trade waiting for approval.
		/// </summary>
		Task<ShiftActionResult<ShiftSignupTrade>> ReviewTradeAsync(int shiftSignupTradeId, bool approve, string reviewerUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Trades waiting for supervisor approval in the department, fully loaded.
		/// </summary>
		Task<List<ShiftSignupTrade>> GetPendingTradesAsync(int departmentId);

		/// <summary>
		/// Trades the user started or was asked to take whose day has not long passed, fully loaded.
		/// </summary>
		Task<List<ShiftSignupTrade>> GetTradesForUserAsync(int departmentId, string userId);

		/// <summary>
		/// Asks to trade out of a static shift (workshift) day the user is staffing. Static shift trades are always open
		/// requests: everyone eligible is told and may apply.
		/// </summary>
		Task<ShiftActionResult<ShiftSignupTrade>> RequestWorkshiftTradeAsync(int departmentId, string workshiftDayId, string userId, string note,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Who may take the trade's slot (and why someone may not).</summary>
		Task<ShiftTradeEligibility> GetTradeEligibilityAsync(ShiftSignupTrade trade);

		/// <summary>Everyone who may take the trade's slot: who an open request is sent to.</summary>
		Task<List<string>> GetTradeEligibleUserIdsAsync(ShiftSignupTrade trade);

		/// <summary>
		/// Picks who takes the slot. The requester's pick waits for approval on a shift that requires it; an approver's pick
		/// (<paramref name="asApprover"/>, decided by the caller from the department's trade approver settings) takes effect.
		/// </summary>
		Task<ShiftActionResult<ShiftSignupTrade>> PickTradeOfferAsync(int shiftSignupTradeId, string actingUserId, bool asApprover, string acceptedUserId,
			int? targetShiftSignupId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Withdraws a trade that has not taken effect, as the requester or (<paramref name="asSupervisor"/>) a supervisor of
		/// its slot. The requester and everyone who applied are told.
		/// </summary>
		Task<ShiftActionResult<bool>> CancelTradeAsync(int shiftSignupTradeId, string actingUserId, bool asSupervisor,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Open requests in the department that are still taking applicants.</summary>
		Task<List<ShiftSignupTrade>> GetOpenTradesAsync(int departmentId);

		/// <summary>Static shift day trades that have taken effect, for applying to the day's staffing.</summary>
		Task<List<ShiftSignupTrade>> GetCompletedWorkshiftTradesAsync(int departmentId, DateTime startDate);

		// ---- Shifts SM2 roster changes (VS9) and waitlists (ShiftsService.Standing / ShiftsService.Waitlist) ----

		/// <summary>
		/// "From this day on": applies Add / Remove / Move changes to the effective-dated standing roster from <paramref name="fromLocalDay"/>
		/// (department-local, not before today) in one transaction. Days before it never change; re-running is a no-op (the edit comes back
		/// empty). Assigned shifts only (else InvalidRequest); a group not on the shift is InvalidGroup; adding someone who is not a current
		/// member is NotAllowed. Callers check the actor's scope.
		/// </summary>
		Task<ShiftActionResult<Resgrid.Model.Roster.StandingRosterEdit>> ChangeStandingRosterAsync(int shiftId, DateTime fromLocalDay,
			IReadOnlyList<Resgrid.Model.ShiftWorkspace.RosterChange> changes, string actorUserId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>"This day only": takes the member off one group of the day (a removal in that group), leaving their other groups.</summary>
		Task<ShiftActionResult<bool>> RemoveUserFromShiftDayGroupAsync(int shiftDayId, string userId, int? groupId, string removedByUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>"This day only": moves the member from one group to another on the day (assignment in the new group, removal in the old).</summary>
		Task<ShiftActionResult<ShiftSignup>> MoveUserOnShiftDayAsync(int shiftDayId, string userId, int? fromGroupId, int? toGroupId, string byUserId, string note,
			CancellationToken cancellationToken = default(CancellationToken), string laborRuleReason = null);

		/// <summary>
		/// Puts the member on the day's waitlist for a full group (a <see cref="ShiftSignupKinds.Waitlist"/> row). SeatAvailable when they could
		/// sign up instead; RoleRequired when they hold none of the group's roles; AlreadyWaitlisted / AlreadyOnRoster; DayInPast.
		/// </summary>
		Task<ShiftActionResult<ShiftSignup>> JoinShiftDayWaitlistAsync(int shiftDayId, int? departmentGroupId, string userId,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Takes the member off the day's waitlist (one group, or every group when null). NotOnWaitlist when they were not on it.</summary>
		Task<ShiftActionResult<bool>> LeaveShiftDayWaitlistAsync(int shiftDayId, int? departmentGroupId, string userId,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>The day's waitlist in promotion order (sign-up time, then id), positions per group.</summary>
		Task<List<Resgrid.Model.ShiftWorkspace.ShiftWaitlistEntry>> GetShiftDayWaitlistAsync(int shiftDayId);

		Task<int> RetryWaitlistPromotionsAsync(DateTime utcNow, CancellationToken cancellationToken = default);
	}
}
