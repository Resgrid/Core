using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>What one department's pass did.</summary>
	public sealed class ShiftStaffingAutomationRunResult
	{
		public int DepartmentId { get; set; }

		/// <summary>Staffing rows written.</summary>
		public int Applied { get; set; }

		/// <summary>Starts and ends decided without a staffing change (already set, protected, still on duty, and so on).</summary>
		public int Skipped { get; set; }

		/// <summary>Ends waiting for a member to come off a call.</summary>
		public int Deferred { get; set; }

		/// <summary>Changes that failed this pass (retried on later passes).</summary>
		public int Failed { get; set; }

		/// <summary>The pass stopped before a staffing write because an ADP department lock was taken during it (caught up later).</summary>
		public bool Locked { get; set; }
	}

	/// <summary>One change the next hours will bring (the Preview tab).</summary>
	public sealed class ShiftStaffingPreviewItem
	{
		public DateTime DueUtc { get; set; }

		/// <summary>True for a start, false for an end.</summary>
		public bool IsStart { get; set; }

		public string UserId { get; set; }

		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		/// <summary>The staffing it sets; null when the target matches none of the department's levels.</summary>
		public int? TargetStaffing { get; set; }

		/// <summary>What it is expected to do, from the member's staffing now.</summary>
		public ShiftDutyStaffingOutcomes ExpectedOutcome { get; set; }
	}

	/// <summary>Other staffing automation that can fight shift-driven staffing (D43).</summary>
	public sealed class ShiftStaffingAutomationConflicts
	{
		/// <summary>Department Staffing Reset is set.</summary>
		public bool DepartmentStaffingResetOn { get; set; }

		/// <summary>Active Staffing Schedules (TaskTypes.UserStaffingLevel) on the department's members.</summary>
		public int MemberStaffingSchedules { get; set; }

		public bool Any => DepartmentStaffingResetOn || MemberStaffingSchedules > 0;
	}

	/// <summary>
	/// Shift-driven staffing (shifts plan §13, slice SA): a member's staffing follows the shift roster at each shift day's start and
	/// end. The rules are <see cref="ShiftDutyStaffingPlanner"/>'s; this service loads what it needs, applies its plan and keeps the
	/// history. Free for every department (D32).
	/// </summary>
	public interface IShiftStaffingAutomationService
	{
		Task<ShiftStaffingAutomationConfig> GetConfigAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// The stored setting (uncached) with its revision (<see cref="ShiftStaffingAutomationConfig.RevisionOf"/>); the revision is null
		/// when the department has never saved one.
		/// </summary>
		Task<(ShiftStaffingAutomationConfig Config, string Revision)> GetConfigWithRevisionAsync(int departmentId);

		/// <summary>
		/// Stores the department's choices (normalised) when the stored setting is still at <paramref name="expectedRevision"/> (null: none
		/// stored yet) and returns what was stored; null, storing nothing, when it changed since it was read.
		/// </summary>
		Task<ShiftStaffingAutomationConfig> SaveConfigAsync(int departmentId, ShiftStaffingAutomationConfig config, string expectedRevision,
			CancellationToken cancellationToken = default);

		/// <summary>Adds or removes one shift from the chosen shifts (the New / Edit Shift checkbox); the rest of the setting is kept.</summary>
		Task<ShiftStaffingAutomationConfig> SetShiftCoveredAsync(int departmentId, int shiftId, bool covered, CancellationToken cancellationToken = default);

		/// <summary>Departments with a saved setting (on or off: an off department still closes its open windows).</summary>
		Task<List<int>> GetDepartmentIdsToRunAsync(CancellationToken cancellationToken = default);

		/// <summary>
		/// One pass for one department at <paramref name="utcNow"/>. The caller checks the ADP department lock first; the pass checks it
		/// again before each staffing write and stops (<see cref="ShiftStaffingAutomationRunResult.Locked"/>) when it was taken meanwhile.
		/// </summary>
		Task<ShiftStaffingAutomationRunResult> RunDepartmentAsync(int departmentId, DateTime utcNow, CancellationToken cancellationToken = default);

		/// <summary>The starts and ends due in the next <paramref name="horizon"/>, as the member's staffing now would decide them.</summary>
		Task<List<ShiftStaffingPreviewItem>> PreviewAsync(int departmentId, DateTime utcNow, TimeSpan horizon);

		/// <summary>
		/// The department's duty windows that started in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>), newest first, at most
		/// <paramref name="take"/>; the member and shift filters apply before the limit.
		/// </summary>
		Task<List<ShiftDutyStaffingChange>> GetHistoryAsync(int departmentId, DateTime fromUtc, DateTime toUtc, int take = 500, string userId = null,
			int? shiftId = null);

		/// <summary>Every member and every shift with a duty window that started in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>) (the History filters).</summary>
		Task<(List<string> UserIds, List<int> ShiftIds)> GetHistoryFiltersAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		Task<ShiftStaffingAutomationConflicts> GetConflictsAsync(int departmentId);

		/// <summary>Deletes closed windows older than the retention (180 days); the count deleted.</summary>
		Task<int> PruneAsync(DateTime utcNow, CancellationToken cancellationToken = default);
	}
}
