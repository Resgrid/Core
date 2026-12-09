using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Relief (Kelly) day picks from a Workforce Pro bid round (SM8, shifts plan §4.16): a member's pick sets their relief group on the round's
	/// relief rule; a voided pick puts the previous group back. The group change joins the pick's transaction; the relief days are rewritten
	/// after it commits (and by the rotation sweep in any case).
	/// </summary>
	public partial class ShiftRotationService
	{
		public Task<RotationOutcome<int?>> SetReliefGroupAsync(int departmentId, int reliefRuleId, string memberUserId, int? reliefGroup, string actingUserId,
			CancellationToken cancellationToken = default) =>
			SetReliefGroupAsync(departmentId, reliefRuleId, memberUserId, reliefGroup, false, null, cancellationToken);

		public Task<RotationOutcome<int?>> RestoreReliefGroupAsync(int departmentId, int reliefRuleId, string memberUserId, int? pickedGroup, int? previousGroup,
			string actingUserId, CancellationToken cancellationToken = default) =>
			SetReliefGroupAsync(departmentId, reliefRuleId, memberUserId, previousGroup, true, pickedGroup, cancellationToken);

		/// <summary>
		/// Sets the member's group; with <paramref name="onlyFrom"/>, only while their current group is <paramref name="expectedGroup"/> (read in the
		/// write's transaction), else Superseded with nothing written.
		/// </summary>
		private async Task<RotationOutcome<int?>> SetReliefGroupAsync(int departmentId, int reliefRuleId, string memberUserId, int? reliefGroup, bool onlyFrom,
			int? expectedGroup, CancellationToken cancellationToken)
		{
			if (departmentId <= 0 || reliefRuleId <= 0 || string.IsNullOrWhiteSpace(memberUserId))
				return RotationOutcome<int?>.Fail(RotationErrors.NotFound);
			var rule = await _reliefRules.GetByIdForDepartmentAsync(departmentId, reliefRuleId);
			if (rule == null || !rule.IsActive)
				return RotationOutcome<int?>.Fail(RotationErrors.NotFound);
			if (reliefGroup.HasValue && (reliefGroup.Value < 1 || reliefGroup.Value > rule.EveryNthTour))
				return RotationOutcome<int?>.Fail(RotationErrors.InvalidGroups);
			var binding = await _rotations.GetForShiftAsync(departmentId, rule.ShiftId);
			if (binding == null || !binding.IsActive)
				return RotationOutcome<int?>.Fail(RotationErrors.NotARotationShift);

			if (reliefGroup.HasValue)
			{
				var shift = await _shifts.GetShiftByIdAsync(rule.ShiftId);
				if (shift == null || shift.DepartmentId != departmentId)
					return RotationOutcome<int?>.Fail(RotationErrors.NotFound);
				var today = LocalToday(await _departments.GetDepartmentByIdAsync(departmentId, false), DateTime.UtcNow);
				if (!Resgrid.Model.Roster.StandingRoster.OnOrAfter(shift.Personnel, today).Any(p => Same(p.UserId, memberUserId)))
					return RotationOutcome<int?>.Fail(RotationErrors.InvalidGroups);
			}

			return await InTransactionAsync(async () =>
			{
				var members = await _reliefMembers.GetForRuleAsync(departmentId, reliefRuleId) ?? new List<ReliefRuleMember>();
				var current = members.Where(m => Same(m.UserId, memberUserId)).ToList();
				int? previous = current.Count > 0 ? current[0].ReliefGroup : (int?)null;
				if (onlyFrom && (current.Count != (expectedGroup.HasValue ? 1 : 0) || previous != expectedGroup))
					return RotationOutcome<int?>.Fail(RotationErrors.Superseded);
				if (current.Count == (reliefGroup.HasValue ? 1 : 0) && previous == reliefGroup)
					return RotationOutcome<int?>.Ok(previous);

				foreach (var row in current)
					await _reliefMembers.DeleteAsync(row, cancellationToken);
				if (reliefGroup.HasValue)
					await _reliefMembers.InsertAsync(new ReliefRuleMember
					{
						DepartmentId = departmentId,
						ReliefRuleId = reliefRuleId,
						UserId = memberUserId,
						ReliefGroup = reliefGroup.Value
					}, cancellationToken);
				// Not audited here: the caller's transaction may still roll back, and the bid's append-only pick ledger records the change
				// (with the previous group) and is audited by the round.
				return RotationOutcome<int?>.Ok(previous);
			}, cancellationToken);
		}

		public Task<int> ReapplyReliefAsync(int departmentId, int reliefRuleId, string actingUserId, CancellationToken cancellationToken = default) =>
			ReapplyReliefAsync(departmentId, reliefRuleId, actingUserId, null, cancellationToken);

		public Task<int> ReapplyReliefFromAsync(int departmentId, int reliefRuleId, string actingUserId, DateTime fromLocal, CancellationToken cancellationToken = default) =>
			ReapplyReliefAsync(departmentId, reliefRuleId, actingUserId, fromLocal, cancellationToken);

		/// <summary>
		/// Rewrites the rule's relief days from <paramref name="fromLocal"/> (tomorrow when null; never before today). A group change takes effect
		/// from tomorrow (ShiftBidRules: "the rule's relief days from tomorrow on follow it"): a grant for today could not be taken back by a void,
		/// because cancellation leaves today as it is. One clock reading names the day and drives the rewrite.
		/// </summary>
		private async Task<int> ReapplyReliefAsync(int departmentId, int reliefRuleId, string actingUserId, DateTime? fromLocal, CancellationToken cancellationToken)
		{
			var rule = departmentId <= 0 || reliefRuleId <= 0 ? null : await _reliefRules.GetByIdForDepartmentAsync(departmentId, reliefRuleId);
			if (rule == null || !rule.IsActive)
				return 0;
			var binding = await _rotations.GetForShiftAsync(departmentId, rule.ShiftId);
			if (binding == null || !binding.IsActive)
				return 0;
			var shift = await _shifts.GetShiftByIdAsync(rule.ShiftId);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (shift == null || shift.DepartmentId != departmentId || department == null)
				return 0;
			var grid = RotationGrid.Parse(await GetPatternAsync(departmentId, binding.RotationPatternId));
			if (grid == null)
				return 0;
			var utcNow = DateTime.UtcNow;
			var from = fromLocal?.Date ?? LocalToday(department, utcNow).AddDays(1);
			var written = await ApplyReliefAsync(department, shift, binding, grid, from, actingUserId, utcNow, cancellationToken);
			await InvalidateRosterAsync(departmentId);
			return written;
		}
	}
}
