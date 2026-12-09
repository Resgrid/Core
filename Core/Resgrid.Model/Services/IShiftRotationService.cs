using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Rotations;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM3 rotations (free tier D28, shifts plan SM3): patterns and presets, crews bound to shifts (D8), rolling day generation,
	/// exceptions, relief (Kelly) days and crew audiences. Gated by the Shifts.Rotations flag; managing needs Manage Rotations (147).
	/// </summary>
	public interface IShiftRotationService
	{
		Task<bool> IsEnabledAsync(int departmentId);

		/// <summary>The acting member's rights: department-wide (patterns, coverage) and per shift (bindings, exceptions, relief).</summary>
		Task<RotationAccess> GetAccessAsync(int departmentId, string userId);

		Task<List<RotationPattern>> GetPatternsAsync(int departmentId);

		Task<RotationPattern> GetPatternAsync(int departmentId, int rotationPatternId);

		/// <summary>Creates or updates a pattern; a changed grid, cycle or crew list bumps the version and re-applies every bound shift.</summary>
		Task<RotationOutcome<RotationPattern>> SavePatternAsync(RotationPattern pattern, string userId, CancellationToken cancellationToken = default);

		/// <summary>Deletes a pattern no shift is bound to.</summary>
		Task<RotationOutcome<bool>> DeletePatternAsync(int departmentId, int rotationPatternId, string userId, CancellationToken cancellationToken = default);

		Task<List<ShiftRotation>> GetRotationsAsync(int departmentId);

		Task<ShiftRotation> GetRotationForShiftAsync(int departmentId, int shiftId);

		/// <summary>
		/// What binding or re-applying would do to the shift's future days, without writing. With <paramref name="removeOffPatternDays"/> false
		/// (the save keeps off-pattern days) nothing is planned for removal, as the save with the same option would do.
		/// </summary>
		Task<RotationOutcome<RotationApplyPreview>> PreviewAsync(ShiftRotation binding, string userId, bool removeOffPatternDays = true);

		/// <summary>
		/// Binds the shift to a pattern crew (or updates the binding) and applies it: future days the pattern works are added to the horizon,
		/// and with <paramref name="removeOffPatternDays"/> future days it no longer works are removed unless someone is signed up.
		/// </summary>
		Task<RotationOutcome<RotationApplyPreview>> SaveRotationAsync(ShiftRotation binding, bool removeOffPatternDays, string userId,
			CancellationToken cancellationToken = default);

		/// <summary>Stops generating days for the shift; days already generated stay.</summary>
		Task<RotationOutcome<bool>> RemoveRotationAsync(int departmentId, int shiftId, string userId, CancellationToken cancellationToken = default);

		/// <summary>The daily worker: extends every active binding to its horizon and writes relief days. Never rewrites past days.</summary>
		Task<RotationSweepResult> GenerateAllAsync(DateTime utcNow, CancellationToken cancellationToken = default);

		Task<List<ShiftDayException>> GetExceptionsAsync(int departmentId, int shiftId, DateTime fromLocal, DateTime toLocal);

		/// <summary>Saves a skip, holiday or move (one per shift and date) and re-applies the shift's rotation.</summary>
		Task<RotationOutcome<ShiftDayException>> SaveExceptionAsync(ShiftDayException exception, string userId, CancellationToken cancellationToken = default);

		Task<RotationOutcome<bool>> DeleteExceptionAsync(int departmentId, int shiftDayExceptionId, string userId, CancellationToken cancellationToken = default);

		Task<List<ReliefRule>> GetReliefRulesAsync(int departmentId, int shiftId);

		/// <summary>One relief rule of the department (null when it is not the department's).</summary>
		Task<ReliefRule> GetReliefRuleAsync(int departmentId, int reliefRuleId);

		Task<List<ReliefRuleMember>> GetReliefMembersAsync(int departmentId, int reliefRuleId);

		/// <summary>Saves a relief rule and its member groups (user id → group 1..N), then writes the relief days ahead.</summary>
		Task<RotationOutcome<ReliefRule>> SaveReliefRuleAsync(ReliefRule rule, IDictionary<string, int> memberGroups, string userId,
			CancellationToken cancellationToken = default);

		/// <summary>Turns a rule off and cancels its relief days after today.</summary>
		Task<RotationOutcome<bool>> DeleteReliefRuleAsync(int departmentId, int reliefRuleId, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Workforce Pro SM8 relief picks: puts one member in relief group <paramref name="reliefGroup"/> (1..N) of an active relief rule, or takes
		/// them out (null). A system write with no shift-manager check (the bid round is the authority); the member must be on the rule's shift
		/// today or later. Joins the caller's transaction and returns the member's previous group (null when they had none). Idempotent. The
		/// relief days are rewritten by <see cref="ReapplyReliefAsync"/> once the caller commits.
		/// </summary>
		Task<RotationOutcome<int?>> SetReliefGroupAsync(int departmentId, int reliefRuleId, string memberUserId, int? reliefGroup, string actingUserId,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Workforce Pro SM8 void of a relief pick: puts the member back in <paramref name="previousGroup"/> (null: out of the rule) only while they
		/// are still in <paramref name="pickedGroup"/>, the group the pick gave them. A later change of their group wins: Superseded, nothing
		/// written. Otherwise as <see cref="SetReliefGroupAsync"/> (joins the caller's transaction; returns the group they had).
		/// </summary>
		Task<RotationOutcome<int?>> RestoreReliefGroupAsync(int departmentId, int reliefRuleId, string memberUserId, int? pickedGroup, int? previousGroup, string actingUserId,
			CancellationToken cancellationToken = default);

		/// <summary>Rewrites the relief days ahead of the rule's shift from its current groups (after <see cref="SetReliefGroupAsync"/>), from tomorrow
		/// in the department's time (a group change never grants or cancels today's relief). Days written.</summary>
		Task<int> ReapplyReliefAsync(int departmentId, int reliefRuleId, string actingUserId, CancellationToken cancellationToken = default);

		/// <summary><see cref="ReapplyReliefAsync"/> from <paramref name="fromLocal"/> (never before today): a refresh retried after the day it was
		/// first due (a bid round's pending relief refresh).</summary>
		Task<int> ReapplyReliefFromAsync(int departmentId, int reliefRuleId, string actingUserId, DateTime fromLocal, CancellationToken cancellationToken = default);

		Task<List<ShiftReliefDay>> GetReliefDaysAsync(int departmentId, DateTime fromLocal, DateTime toLocal);

		/// <summary>Cancels one relief day: the member is back on the roster; the ledger row stays, marked cancelled.</summary>
		Task<RotationOutcome<bool>> CancelReliefDayAsync(int departmentId, int shiftReliefDayId, string userId, CancellationToken cancellationToken = default);

		/// <summary>Crews bound to shifts, with whether each is on duty at <paramref name="atUtc"/> and who is on it.</summary>
		Task<List<CrewSummary>> GetCrewsAsync(int departmentId, DateTime atUtc);

		/// <summary>
		/// A crew label as an audience (D28): the members of the crew's shifts, or with <paramref name="onDutyOnly"/> those on duty at
		/// <paramref name="atUtc"/> through the roster resolver. A null crew with onDutyOnly means "the on-duty crew" (every crew on duty).
		/// </summary>
		Task<List<string>> ResolveCrewAsync(int departmentId, string crew, bool onDutyOnly, DateTime atUtc);
	}

	/// <summary>Why a rotation write was refused.</summary>
	public enum RotationErrors
	{
		None = 0,
		Disabled = 1,
		NotAllowed = 2,
		NotFound = 3,
		InvalidName = 4,
		InvalidGrid = 5,
		PatternInUse = 6,
		InvalidCrew = 7,
		InvalidCode = 8,
		InvalidAnchor = 9,
		InvalidHorizon = 10,
		InvalidException = 11,
		InvalidRule = 12,
		InvalidGroups = 13,
		NotARotationShift = 14,
		AlreadyCancelled = 15,

		/// <summary>A seat override for a member the seat does not keep out (not on the day, cannot sit, Warn mode or qualified).</summary>
		NotBlocked = 16,

		/// <summary>A relief rule's time-off type is not one of the department's active types.</summary>
		InvalidTimeOffType = 17,

		/// <summary>An undo found the member's relief group changed since the change it undoes (the later change stands).</summary>
		Superseded = 18
	}

	public sealed class RotationOutcome<T>
	{
		public T Value { get; set; }

		public RotationErrors Error { get; set; }

		/// <summary>The grid's error when <see cref="Error"/> is InvalidGrid.</summary>
		public RotationGridErrors GridError { get; set; }

		public bool Succeeded => Error == RotationErrors.None;

		public static RotationOutcome<T> Ok(T value) => new RotationOutcome<T> { Value = value };

		public static RotationOutcome<T> Fail(RotationErrors error, RotationGridErrors gridError = RotationGridErrors.None) =>
			new RotationOutcome<T> { Error = error, GridError = gridError };
	}

	/// <summary>A member's rotation rights.</summary>
	public sealed class RotationAccess
	{
		public bool Enabled { get; set; }

		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Holds Manage Rotations (147).</summary>
		public bool CanManage { get; set; }

		public bool LockedToGroup { get; set; }

		/// <summary>The member's own group and the groups they administer.</summary>
		public HashSet<int> GroupIds { get; set; } = new HashSet<int>();

		/// <summary>Patterns and the coverage hierarchy are department-wide: department admins, or holders not locked to a group.</summary>
		public bool CanManageDepartment => Enabled && (IsDepartmentAdmin || (CanManage && !LockedToGroup));

		/// <summary>A shift's binding, exceptions, relief and positions: department-wide managers, or locked holders when the shift has one of their groups.</summary>
		public bool CanManageShift(IEnumerable<int> shiftGroupIds)
		{
			if (!Enabled)
				return false;
			if (CanManageDepartment)
				return true;
			if (!CanManage)
				return false;
			foreach (var id in shiftGroupIds ?? Array.Empty<int>())
				if (GroupIds.Contains(id))
					return true;
			return false;
		}
	}

	/// <summary>What applying a binding changes on the shift's future days.</summary>
	public sealed class RotationApplyPreview
	{
		public List<DateTime> DaysToAdd { get; set; } = new List<DateTime>();

		/// <summary>Future days the pattern no longer works and nobody is signed up for.</summary>
		public List<DateTime> DaysToRemove { get; set; } = new List<DateTime>();

		/// <summary>Future days the pattern no longer works that stay because someone is signed up.</summary>
		public List<DateTime> DaysKept { get; set; } = new List<DateTime>();

		public DateTime GenerateThrough { get; set; }

		public int ReliefDaysWritten { get; set; }

		public ShiftRotation Rotation { get; set; }
	}

	public sealed class RotationSweepResult
	{
		public int Bindings { get; set; }

		public int DaysAdded { get; set; }

		public int ReliefDaysWritten { get; set; }

		public int Failures { get; set; }
	}

	/// <summary>A crew label bound to a shift, for crew audiences, Omni labels and the roster.</summary>
	public sealed class CrewSummary
	{
		public string Crew { get; set; }

		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		public int RotationPatternId { get; set; }

		public string PatternName { get; set; }

		/// <summary>
		/// The crew works the department-local date of <c>atUtc</c> on its effective schedule: the pattern after skip, holiday and move exceptions.
		/// </summary>
		public bool WorksToday { get; set; }

		/// <summary>A shift day of the crew is running at <c>atUtc</c>.</summary>
		public bool OnDutyNow { get; set; }

		/// <summary>
		/// The crew's next work date on or after today (department local) on its effective schedule, looking two cycles ahead; null when none.
		/// </summary>
		public DateTime? NextWorkDay { get; set; }

		/// <summary>Members on the crew's shift (standing roster).</summary>
		public List<string> MemberUserIds { get; set; } = new List<string>();
	}
}
