using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	// Shifts SM4 contracts (shifts plan §4.6, §4.12, SM4). The implementations may add members; these are the ones other phases rely on
	// (SM5 vacancies read availability, check labor rules before an offer and open vacancies from coverage shortfalls).

	/// <summary>One concrete availability window in UTC (a one-off row, or one occurrence of a weekly row).</summary>
	public sealed class AvailabilityWindow
	{
		public int MemberAvailabilityId { get; set; }

		public string UserId { get; set; }

		/// <summary><see cref="MemberAvailabilityKinds"/>.</summary>
		public int Kind { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public int? ResponseMinutes { get; set; }

		public int? StaffingLevel { get; set; }

		public bool IsRecurring { get; set; }
	}

	/// <summary>Member availability, stand-by, labor classes and segment adjustments (shifts plan §4.3, §4.6; free).</summary>
	public interface IMemberAvailabilityService
	{
		/// <summary>The Shifts module is on and the Shifts.Availability flag is on for the department.</summary>
		Task<bool> IsEnabledAsync(int departmentId);

		/// <summary>
		/// <see cref="IsEnabledAsync"/> with an unreadable state kept apart: true on, false confirmed off, null when the module setting or the
		/// flag could not be read (<see cref="IsEnabledAsync"/> reads that as off). For callers that must not treat "unknown" as "no windows".
		/// </summary>
		Task<bool?> GetEnabledStateAsync(int departmentId);

		/// <summary>
		/// The department's (or one member's) windows overlapping [fromUtc, toUtc], weekly rows expanded in the department's time zone,
		/// clipped to the range, ordered by start. Deleted, disabled and import-dormant members are left out.
		/// </summary>
		Task<List<AvailabilityWindow>> GetWindowsAsync(int departmentId, DateTime fromUtc, DateTime toUtc, string userId = null);

		/// <summary>
		/// Members who said they can work for the whole of [fromUtc, toUtc] (Available, Preferred or Standby covering it) and have no
		/// Unavailable window overlapping it; one entry per member (the covering window, stand-by preferred for its response time).
		/// </summary>
		Task<List<AvailabilityWindow>> GetAvailableForAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>The labor classes in effect on the department-local date for every member (or one member).</summary>
		Task<List<MemberLaborClass>> GetLaborClassesOnAsync(int departmentId, DateTime localDate, string userId = null);

		// ---- SM4 availability build: access, windows, team view, labor classes, conversion, staffing and segments ----

		/// <summary>What the member may do (own windows always; others' as department admin or group admin of their group; labor classes as admin).</summary>
		Task<Resgrid.Model.Availability.AvailabilityAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>The actor may read and change the member's windows: the member themself, a department admin, or a group admin of a group the member is in.</summary>
		Task<bool> CanSuperviseMemberAsync(int departmentId, string actorUserId, string memberUserId);

		/// <summary>True when the level is one of the department's staffing levels (its active custom levels, else the built-in ones).</summary>
		Task<bool> IsValidStaffingLevelAsync(int departmentId, int staffingLevel);

		/// <summary>The signed-in member's live windows (weekly and one-off); empty when they are not a current member.</summary>
		Task<List<MemberAvailability>> GetMyAvailabilityAsync(int departmentId, string userId);

		/// <summary>Adds or changes one of the signed-in member's windows (Source Member); raises AvailabilityChanged.</summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<MemberAvailability>> SaveMyAvailabilityAsync(MemberAvailability window, string userId,
			CancellationToken cancellationToken = default);

		/// <summary>Removes one of the signed-in member's windows (soft delete); raises AvailabilityChanged.</summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<bool>> DeleteMyAvailabilityAsync(int departmentId, int memberAvailabilityId, string userId,
			CancellationToken cancellationToken = default);

		/// <summary>A member's live windows for someone who supervises them (or the member themself).</summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<List<MemberAvailability>>> GetMemberAvailabilityAsync(int departmentId, string memberUserId, string actorUserId);

		/// <summary>
		/// Adds or changes a member's window (<see cref="MemberAvailability.UserId"/>) as their supervisor (Source Supervisor), audited as
		/// AvailabilitySetBySupervisor; the member themself saves as Member. Raises AvailabilityChanged.
		/// </summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<MemberAvailability>> SaveMemberAvailabilityAsync(MemberAvailability window, string actorUserId,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Removes a member's window as their supervisor (audited) or as the member. Raises AvailabilityChanged. NotFound when the window
		/// is not <paramref name="memberUserId"/>'s (the member the request names; null or blank names none).
		/// </summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<bool>> DeleteMemberAvailabilityAsync(int departmentId, int memberAvailabilityId, string actorUserId,
			string memberUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// The team view for department-local dates [fromLocal, toLocal] (at most 62 days): per day, the count of members per kind and their
		/// windows, for the members the actor supervises (every member for a department admin; the members of their groups for a group admin),
		/// optionally one group's members only.
		/// </summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<List<Resgrid.Model.Availability.AvailabilityTeamDay>>> GetTeamAvailabilityAsync(int departmentId,
			string actorUserId, DateTime fromLocal, DateTime toLocal, int? groupId = null);

		/// <summary>How the department uses availability, stand-by, conversion and labor classes (Admin Assist evidence; no permission check).</summary>
		Task<Resgrid.Model.Availability.AvailabilityUsage> GetUsageAsync(int departmentId);

		/// <summary>Every labor class row of the department (or one member), any dates; empty while availability is off (no permission check: readers decide).</summary>
		Task<List<MemberLaborClass>> GetLaborClassesAsync(int departmentId, string userId = null);

		/// <summary>Adds or changes a member's labor class (department admins only); audited as MemberLaborClassChanged.</summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<MemberLaborClass>> SaveLaborClassAsync(MemberLaborClass laborClass, string actorUserId,
			CancellationToken cancellationToken = default);

		/// <summary>Removes a member's labor class (department admins only); audited as MemberLaborClassChanged.</summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<bool>> DeleteLaborClassAsync(int departmentId, int memberLaborClassId, string actorUserId,
			CancellationToken cancellationToken = default);

		/// <summary>The member's active Staffing Schedules (ScheduledTask UserStaffingLevel) in the department.</summary>
		Task<List<ScheduledTask>> GetStaffingSchedulesAsync(int departmentId, string userId);

		/// <summary>
		/// Turns the member's active Staffing Schedules into availability rows (Source Converted, ScheduledTaskId set, the task's staffing
		/// level; a one-off dated task becomes a one-off window) and deactivates the tasks (never deletes them). The member themself or a
		/// department admin. Returns the rows written.
		/// </summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<List<MemberAvailability>>> ConvertStaffingSchedulesAsync(int departmentId, string userId,
			string actorUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Worker pass (rides the staffing schedule command): writes each member's staffing level for windows carrying one whose occurrence
		/// starts in the staffing scheduler's look-ahead and catch-up interval, skipping departments with the flag off or locked and members who
		/// are deleted, disabled or hidden. Returns the staffing changes written.
		/// </summary>
		Task<int> ApplyStaffingLevelsAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>A shift day's segment adjustments, its instants and members, and what the reader may adjust (any member reads).</summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<Resgrid.Model.Availability.SegmentDay>> GetSegmentDayAsync(int departmentId, int shiftDayId,
			string actorUserId);

		/// <summary>
		/// Records a partial, holdover or early relief on a shift day for a rostered member (the people who may add and remove members on that
		/// day's slot); audited as ShiftSegmentAdjusted; clears the roster cache. A holdover starts at the day's end and an early relief ends at
		/// its start. One live adjustment per member, day and kind (saving another replaces it).
		/// </summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<ShiftSegmentAdjustment>> SaveSegmentAdjustmentAsync(ShiftSegmentAdjustment adjustment,
			string actorUserId, CancellationToken cancellationToken = default);

		/// <summary>Removes a segment adjustment (soft delete); audited; clears the roster cache.</summary>
		Task<Resgrid.Model.Availability.AvailabilityOutcome<bool>> DeleteSegmentAdjustmentAsync(int departmentId, int shiftSegmentAdjustmentId,
			string actorUserId, CancellationToken cancellationToken = default);
	}

	/// <summary>One broken (or noted) labor rule for a proposed piece of work.</summary>
	public sealed class LaborRuleFinding
	{
		public int LaborRuleSetId { get; set; }

		public int RuleSetVersion { get; set; }

		public string PackKey { get; set; }

		public int LaborRuleId { get; set; }

		/// <summary><see cref="LaborRuleKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary><see cref="LaborRuleSeverities"/>.</summary>
		public int Severity { get; set; }

		/// <summary>What the proposal would reach (hours, days or a ratio, by kind).</summary>
		public decimal Measured { get; set; }

		/// <summary>The rule's limit in the same unit.</summary>
		public decimal Limit { get; set; }

		/// <summary>The window the finding is about (UTC).</summary>
		public DateTime? WindowStartUtc { get; set; }

		public DateTime? WindowEndUtc { get; set; }

		/// <summary>What the finding is about beyond its numbers, for its text (a built-in overlap: the other shift's name); null for rules.</summary>
		public string Detail { get; set; }

		/// <summary>"26/24": the measure and limit as stored on an override (numbers only, invariant culture).</summary>
		public string Measure => Measured.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "/" +
			Limit.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
	}

	/// <summary>A labor rule check of one proposal (an assignment, sign-up, trade or offer) for one member.</summary>
	public sealed class LaborRuleCheckInput
	{
		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary>One <see cref="LaborRulePoints"/> bit.</summary>
		public LaborRulePoints Point { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary>"ShiftDay", "Trade", "Offer"...</summary>
		public string SubjectKind { get; set; }

		public string SubjectId { get; set; }

		/// <summary>A shift day the member is already on that the proposal replaces (a trade gives it away): left out of their work.</summary>
		public int? ReplacesShiftDayId { get; set; }

		/// <summary>
		/// Shifts whose standing roster the proposal takes the member off, from <see cref="LeavesFromLocalDate"/> (a shift bid moves them to another
		/// shift): their standing work on those shifts from that day is left out. Sign-ups, trades and earlier days on them still count.
		/// </summary>
		public IReadOnlyCollection<int> LeavesStandingShiftIds { get; set; }

		/// <summary>The department-local day the member leaves <see cref="LeavesStandingShiftIds"/>.</summary>
		public DateTime? LeavesFromLocalDate { get; set; }

		/// <summary>The shift day proposed (sign-up, assignment, trade), when there is one: a segment the member already has on it is not counted twice.</summary>
		public int? ShiftDayId { get; set; }

		/// <summary>Include other work on this day when the proposal adds a separate window to it.</summary>
		public bool IncludesOtherWorkOnShiftDay { get; set; }
	}

	public sealed class LaborRuleCheckResult
	{
		public List<LaborRuleFinding> Findings { get; set; } = new List<LaborRuleFinding>();

		/// <summary>A Block finding: refused unless overridden by someone with Override Labor Rules.</summary>
		public bool IsBlocked { get; set; }

		/// <summary>A RequireReason (or Block) finding: going ahead needs a reason, recorded as an override.</summary>
		public bool NeedsReason { get; set; }

		/// <summary>
		/// The check could not run (the module state or a read failed, or it was cancelled): no rule was evaluated, so "no findings" means
		/// nothing. The gates in front of sign-up, assignment and trade still go ahead; an advisory reader (the schedule assistant) leaves the
		/// proposal out rather than present it as clean.
		/// </summary>
		public bool CheckFailed { get; set; }

		public static LaborRuleCheckResult None => new LaborRuleCheckResult();

		public static LaborRuleCheckResult Failed => new LaborRuleCheckResult { CheckFailed = true };
	}

	/// <summary>Labor rules as data with the free safety packs (shifts plan §4.12; free).</summary>
	public interface ILaborRulesService
	{
		/// <summary>The Shifts module is on and the Shifts.LaborRules flag is on for the department.</summary>
		Task<bool> IsEnabledAsync(int departmentId);

		/// <summary>
		/// <see cref="IsEnabledAsync"/> with an unreadable state kept apart: true on, false confirmed off, null when the module setting or the
		/// flag could not be read (<see cref="IsEnabledAsync"/> reads that as off).
		/// </summary>
		Task<bool?> GetEnabledStateAsync(int departmentId);

		/// <summary>
		/// Checks a proposal against the department's active rule sets that apply to the member's labor classes, at the given point, reading
		/// the member's roster around it. No rule set or the flag off: no findings. A read failure (or an unreadable flag): no findings with
		/// <see cref="LaborRuleCheckResult.CheckFailed"/> set (the failure is logged; scheduling is never stopped by the checker being down).
		/// </summary>
		Task<LaborRuleCheckResult> CheckAsync(LaborRuleCheckInput input, CancellationToken cancellationToken = default);

		/// <summary>
		/// Records going ahead with the result's Block/RequireReason findings (one override row per finding, reason sealed under ADP when the
		/// department is protected), audits it and raises LaborRuleOverridden. Fails (null) when a Block finding is present and the actor
		/// lacks Override Labor Rules for the member, or when the reason is empty.
		/// </summary>
		Task<List<LaborRuleOverride>> RecordOverrideAsync(LaborRuleCheckInput input, LaborRuleCheckResult result, string actorUserId, string reason,
			CancellationToken cancellationToken = default);

		// ---- SM4 labor rules: administration, opt-outs, overrides log and the gate in front of sign-up, assignment and trade.

		/// <summary>What the caller may do (Manage Labor Rules 148, Override Labor Rules 149; department admins hold both).</summary>
		Task<LaborRuleAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>True when the actor may go ahead past a Block finding for the member: holds 149 (for the member's group when locked) and is not the member.</summary>
		Task<bool> CanOverrideForAsync(int departmentId, string actorUserId, string memberUserId);

		/// <summary>The department's live sets (not deleted) with their rules, by name.</summary>
		Task<List<LaborRuleSetView>> GetRuleSetsAsync(int departmentId);

		Task<LaborRuleSetView> GetRuleSetAsync(int departmentId, int laborRuleSetId);

		/// <summary>The preset packs (NWCG, EU WTD, UK WTR, Canada federal, fatigue basics, custom).</summary>
		IReadOnlyList<Resgrid.Model.LaborRules.LaborRulePack> GetPacks();

		/// <summary>Adds an inactive set from a pack (148). Audits LaborRuleSetChanged.</summary>
		Task<LaborRuleOutcome<LaborRuleSet>> AddPackAsync(int departmentId, string packKey, string name, DateTime effectiveFromLocal, string userId,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Saves a set's name, effective date, member classes and active switch (148); turning it on goes through activation. Every change bumps
		/// the version and audits LaborRuleSetChanged.
		/// </summary>
		Task<LaborRuleOutcome<LaborRuleSet>> SaveRuleSetAsync(LaborRuleSet set, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Saves only a set's name, effective date and member classes (148): <see cref="LaborRuleSet.IsActive"/> is ignored, so a details save
		/// never activates or deactivates the set. Bumps the version and audits LaborRuleSetChanged when something changed.
		/// </summary>
		Task<LaborRuleOutcome<LaborRuleSet>> SaveRuleSetDetailsAsync(LaborRuleSet set, string userId, CancellationToken cancellationToken = default);

		/// <summary>Adds (id 0) or changes a rule of a set: parameters, severity, points, active (148). Bumps the set's version; audits LaborRuleSetChanged.</summary>
		Task<LaborRuleOutcome<LaborRule>> SaveRuleAsync(LaborRule rule, string userId, CancellationToken cancellationToken = default);

		/// <summary>Soft-deletes (retires) a set (148). Audits LaborRuleSetChanged.</summary>
		Task<LaborRuleOutcome<bool>> DeleteRuleSetAsync(int departmentId, int laborRuleSetId, string userId, CancellationToken cancellationToken = default);

		/// <summary>Members whose roster segments in the next 28 days would have findings under the set (148; no writes).</summary>
		Task<LaborRuleOutcome<LaborRuleActivationPreview>> PreviewActivationAsync(int departmentId, int laborRuleSetId, string userId,
			CancellationToken cancellationToken = default);

		/// <summary>Activates a set after the 28-day preview (148): audits LaborRuleSetActivated and raises LaborRuleSetActivated (344).</summary>
		Task<LaborRuleOutcome<LaborRuleActivationPreview>> ActivateRuleSetAsync(int departmentId, int laborRuleSetId, string userId,
			CancellationToken cancellationToken = default);

		/// <summary>The department's (or one member's) working-time opt-outs.</summary>
		Task<List<LaborRuleOptOut>> GetOptOutsAsync(int departmentId, string userId = null);

		/// <summary>Records a member's signed opt-out (148): audits WorkingTimeOptOutRecorded.</summary>
		Task<LaborRuleOutcome<LaborRuleOptOut>> RecordOptOutAsync(int departmentId, string memberUserId, int kind, DateTime signedOnLocal, string actorUserId,
			CancellationToken cancellationToken = default);

		/// <summary>Withdraws an opt-out from a department-local date (148): audits WorkingTimeOptOutWithdrawn.</summary>
		Task<LaborRuleOutcome<LaborRuleOptOut>> WithdrawOptOutAsync(int departmentId, int laborRuleOptOutId, DateTime withdrawnOnLocal, string actorUserId,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Overrides of the last <paramref name="days"/> days, newest first: every one for Manage holders and unlocked Override holders, members of
		/// their groups for a locked Override holder, otherwise the viewer's own. The reason is revealed (ADP) to those holders and the member.
		/// </summary>
		Task<List<LaborRuleOverrideView>> GetOverridesAsync(int departmentId, string viewerUserId, int days);

		/// <summary>How many overrides the department recorded in the last <paramref name="days"/> days (Admin Assist "frequent overrides").</summary>
		Task<int> CountOverridesAsync(int departmentId, int days);

		/// <summary>How many live sets are active (Admin Assist "rule sets active").</summary>
		Task<int> CountActiveRuleSetsAsync(int departmentId);

		/// <summary>The check input for putting a member on a shift day (sign-up or assignment), or null when the day is not the department's.</summary>
		Task<LaborRuleCheckInput> BuildShiftDayInputAsync(int departmentId, int shiftDayId, string userId, LaborRulePoints point,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// The checks a trade completing would need: the taker receives the source day (giving away their swap-back day, if any), and on a swap
		/// the requester receives the swap-back day (giving away the source day). Taker and swap-back day default to the trade's pick.
		/// </summary>
		Task<List<LaborRuleCheckInput>> BuildTradeInputsAsync(ShiftSignupTrade trade, string takerUserId, int? targetShiftSignupId,
			CancellationToken cancellationToken = default);

		/// <summary>Checks every input and decides whether the action goes ahead given the actor and the reason. Never throws (a failure is an open gate).</summary>
		Task<LaborRuleGate> GateAsync(IEnumerable<LaborRuleCheckInput> inputs, string actorUserId, string reason, CancellationToken cancellationToken = default);

		/// <summary>After the gated action succeeded: records the overrides its reason covers. Returns the rows written; never throws.</summary>
		Task<int> CompleteGateAsync(LaborRuleGate gate, string actorUserId, CancellationToken cancellationToken = default);
	}

	/// <summary>One need the look-ahead analyzer found short on an upcoming shift day.</summary>
	public sealed class ShiftCoverageNeed
	{
		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public int ShiftDayId { get; set; }

		/// <summary>Department-local date.</summary>
		public DateTime Day { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary><see cref="ShiftCoverageAlertKinds"/>.</summary>
		public int Kind { get; set; }

		public int? GroupId { get; set; }

		public string GroupName { get; set; }

		public int? RoleId { get; set; }

		public string RoleName { get; set; }

		public int? ShiftPositionId { get; set; }

		public string PositionName { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		public int Shortfall => Math.Max(0, Required - Filled);

		/// <summary>Members available for the whole day and not on it (availability, SM4), for the "tonight 4 available" line.</summary>
		public int AvailableCount { get; set; }

		/// <summary>Seat needs: the moment the seat was found shortest (its seat view opens there); null for group role needs.</summary>
		public DateTime? AtUtc { get; set; }

		/// <summary>"{ShiftDayId}:{Kind}:{GroupId|0}:{RoleId|0}:{PositionId|0}" (<see cref="ShiftCoverageAlert.Fingerprint"/>).</summary>
		public string Fingerprint => $"{ShiftDayId}:{Kind}:{GroupId ?? 0}:{RoleId ?? 0}:{ShiftPositionId ?? 0}";
	}

	/// <summary>The look-ahead coverage analyzer and shortfall alerts (shifts plan SM4, SF-11, VS17, VS18; free).</summary>
	public interface IShiftCoverageService
	{
		/// <summary>The Shifts module is on and the Shifts.Coverage flag is on for the department.</summary>
		Task<bool> IsEnabledAsync(int departmentId);

		/// <summary>Computes the shortfalls on shift days starting on department-local dates [fromLocal, toLocal] (no writes).</summary>
		Task<List<ShiftCoverageNeed>> AnalyzeAsync(int departmentId, DateTime fromLocal, DateTime toLocal, CancellationToken cancellationToken = default);

		/// <summary>Open alerts on department-local dates from today through <paramref name="daysAhead"/>.</summary>
		Task<List<ShiftCoverageAlert>> GetOpenAlertsAsync(int departmentId, int daysAhead);

		/// <summary>
		/// Worker pass: for every department with shifts and the flag on, analyzes the look-ahead window, upserts alerts by fingerprint, resolves
		/// filled ones, sends the scheduler digest for new ones and raises ShiftUnderstaffed / ShiftCoverageRestored. Returns alerts changed.
		/// </summary>
		Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>
		/// What the member may see (<see cref="Resgrid.Model.Coverage.ShiftCoverageAccess"/>): department admins and Create Shift holders every
		/// need, group admins their groups' needs. Disabled when the module or the flag is off.
		/// </summary>
		Task<Resgrid.Model.Coverage.ShiftCoverageAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>
		/// The look-ahead page: needs short on shift days not started on department-local dates from today through today + days - 1, and the
		/// open alerts in that range, both limited to what the member may see (and to one group when given), with display names. Null when the
		/// member may not see coverage.
		/// </summary>
		Task<Resgrid.Model.Coverage.ShiftCoverageLookAhead> GetLookAheadAsync(int departmentId, string userId, int days, int? groupId = null,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Open alerts from today through <paramref name="daysAhead"/> (at most 31) the member may see, with display names (no needs: nothing is
		/// analyzed). Null when the member may not see coverage.
		/// </summary>
		Task<Resgrid.Model.Coverage.ShiftCoverageLookAhead> GetOpenAlertsForUserAsync(int departmentId, string userId, int daysAhead,
			CancellationToken cancellationToken = default);
	}
}
