using System;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	// Which people and units an incident may name. The ids come from the client, so each must belong to the command's department or be
	// shared with it by an accepted, enabled department link; otherwise the board would read back another department's names and phones.
	public partial class IncidentCommandService
	{
		private IDepartmentsService DepartmentLookup => _departmentsService?.Value ?? throw new InvalidOperationException("Department members are unavailable.");
		private IDepartmentLinksService LinkLookup => _departmentLinksService?.Value ?? throw new InvalidOperationException("Department links are unavailable.");

		/// <summary>The stored row a client-supplied id points at, or null.</summary>
		private static async Task<T> StoredAsync<T>(IRepository<T> repository, string id) where T : class, IEntity =>
			string.IsNullOrWhiteSpace(id) ? null : await repository.GetByIdAsync(id);

		/// <summary>
		/// True when the department may name this user as commander, lead, role holder or resource: nobody named (an external lead), a
		/// current member, a member an accepted link shares, or the user already stored there (an offline replay, or a member who has left
		/// since). <paramref name="storedUserIds"/> is read only when the others say no.
		/// </summary>
		private async Task<bool> CanNameUserAsync(int departmentId, string userId, Func<Task<string[]>> storedUserIds)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return true;
			if (DepartmentMemberStateHelper.IsCurrentMember(await DepartmentLookup.GetDepartmentMemberAsync(userId, departmentId, false), departmentId))
				return true;
			if ((await storedUserIds())?.Any(stored => string.Equals(stored, userId, StringComparison.OrdinalIgnoreCase)) == true)
				return true;

			return await IsSharedMemberAsync(departmentId, userId);
		}

		private async Task<bool> SharesContactAsync(int departmentId, string userId) =>
			DepartmentMemberStateHelper.IsCurrentMember(await DepartmentLookup.GetDepartmentMemberAsync(userId, departmentId, false), departmentId)
			|| await IsSharedMemberAsync(departmentId, userId);

		/// <summary>A current member of a department whose accepted, enabled link shares its personnel with this one.</summary>
		private async Task<bool> IsSharedMemberAsync(int departmentId, string userId)
		{
			foreach (var link in await LinkLookup.GetAllLinksForDepartmentAsync(departmentId) ?? new System.Collections.Generic.List<DepartmentLink>())
			{
				if (!TrySharing(link, departmentId, out var otherDepartmentId, out _, out var sharesPersonnel) || !sharesPersonnel)
					continue;
				if (DepartmentMemberStateHelper.IsCurrentMember(await DepartmentLookup.GetDepartmentMemberAsync(userId, otherDepartmentId, false), otherDepartmentId))
					return true;
			}

			return false;
		}

		/// <summary>True when an accepted, enabled link shares the other department's units with this one.</summary>
		private async Task<bool> SharesUnitsAsync(int departmentId, int unitDepartmentId) =>
			(await LinkLookup.GetAllLinksForDepartmentAsync(departmentId))?.Any(link =>
				TrySharing(link, departmentId, out var otherDepartmentId, out var sharesUnits, out _) && sharesUnits && otherDepartmentId == unitDepartmentId) == true;

		/// <summary>The other side of a live link and what it shares toward <paramref name="departmentId"/> (the flags are per direction, as in MutualAidService).</summary>
		private static bool TrySharing(DepartmentLink link, int departmentId, out int otherDepartmentId, out bool sharesUnits, out bool sharesPersonnel)
		{
			otherDepartmentId = 0;
			sharesUnits = sharesPersonnel = false;
			if (link == null || !link.LinkEnabled || link.LinkAccepted == null)
				return false;

			if (link.DepartmentId == departmentId)
			{
				otherDepartmentId = link.LinkedDepartmentId;
				sharesUnits = link.LinkedDepartmentShareUnits;
				sharesPersonnel = link.LinkedDepartmentSharePersonnel;
				return true;
			}
			if (link.LinkedDepartmentId != departmentId)
				return false;

			otherDepartmentId = link.DepartmentId;
			sharesUnits = link.DepartmentShareUnits;
			sharesPersonnel = link.DepartmentSharePersonnel;
			return true;
		}

		/// <summary>
		/// Whether the assignment's unit or person may be put on this incident. A unit that no longer exists passes (its label is only
		/// "Unit {id}"), and so does a stored assignment sent again unchanged, so an offline replay is not refused after a unit or link went.
		/// </summary>
		private async Task<bool> CanAssignResourceAsync(ResourceAssignment assignment)
		{
			async Task<ResourceAssignment> storedSame()
			{
				var stored = await StoredAsync(_resourceAssignmentRepository, assignment.ResourceAssignmentId);
				return stored != null && stored.DepartmentId == assignment.DepartmentId && stored.ResourceKind == assignment.ResourceKind ? stored : null;
			}

			switch ((ResourceAssignmentKind)assignment.ResourceKind)
			{
				case ResourceAssignmentKind.RealUnit:
				case ResourceAssignmentKind.LinkedDeptUnit:
					if (!int.TryParse(assignment.ResourceId, out var unitId))
						return true;
					var unit = await _unitsService.GetUnitByIdAsync(unitId);
					if (unit == null || unit.DepartmentId == assignment.DepartmentId)
						return true;
					return (await storedSame())?.ResourceId == assignment.ResourceId || await SharesUnitsAsync(assignment.DepartmentId, unit.DepartmentId);
				case ResourceAssignmentKind.RealPersonnel:
				case ResourceAssignmentKind.LinkedDeptPersonnel:
					return await CanNameUserAsync(assignment.DepartmentId, assignment.ResourceId, async () => new[] { (await storedSame())?.ResourceId });
				default:
					return true;
			}
		}
	}
}
