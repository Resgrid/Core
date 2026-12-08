using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.Checklists;
using Resgrid.Model.Helpers;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public sealed class UnavailableChecklistAssetSource : IChecklistAssetSource
	{
		public Task<bool> IsAvailableAsync(int departmentId) => Task.FromResult(false);
		public Task<List<ChecklistAssetTarget>> ListAsync(ChecklistActor actor) => Task.FromResult(new List<ChecklistAssetTarget>());
		public Task<ChecklistAssetTarget> GetAsync(ChecklistActor actor, string id) => Task.FromResult<ChecklistAssetTarget>(null);
		public Task<ChecklistAssetTarget> RoutingAsync(int departmentId, string id) => Task.FromResult<ChecklistAssetTarget>(null);
		public Task<bool> CanReceiveReminderAsync(int departmentId, string userId, string id) => Task.FromResult(false);
	}
	public sealed class ChecklistAssignmentService : IChecklistAssignmentService
	{
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IUnitsService _units;
		private readonly IPersonnelRolesService _roles;
		/// <summary>Shifts SM3 crew audiences (Crew, OnDutyCrew). Lazy: the rotation service reaches the shift and roster services.</summary>
		private readonly Lazy<IShiftRotationService> _rotations;
		private readonly TimeProvider _clock;
		public ChecklistAssignmentService(IDepartmentsService departments, IDepartmentGroupsService groups, IUnitsService units, IPersonnelRolesService roles,
			Lazy<IShiftRotationService> rotations = null, TimeProvider clock = null)
		{ _departments = departments; _groups = groups; _units = units; _roles = roles; _rotations = rotations; _clock = clock ?? TimeProvider.System; }
		private DateTime Now => _clock.GetUtcNow().UtcDateTime;
		private static bool IsCrew(int type) => type == (int)ChecklistAssignmentType.Crew || type == (int)ChecklistAssignmentType.OnDutyCrew;
		/// <summary>The department's crew labels now; none while Shifts.Rotations is off.</summary>
		private async Task<List<string>> CrewLabelsAsync(int departmentId) =>
			_rotations == null ? new List<string>() : CrewAudience.Labels(await _rotations.Value.GetCrewsAsync(departmentId, Now));
		public async Task ValidateAsync(int departmentId, int type, string id)
		{
			if (type == (int)ChecklistAssignmentType.Automatic && string.IsNullOrEmpty(id)) return;
			if (!Enum.IsDefined(typeof(ChecklistAssignmentType), type) || string.IsNullOrWhiteSpace(id) || id.Length > 128) throw new ChecklistException(400, "AssignmentUnavailable");
			var valid = false;
			if (type == (int)ChecklistAssignmentType.User) { var m = await _departments.GetDepartmentMemberAsync(id, departmentId, true); valid = m?.DepartmentId == departmentId && !m.IsDeleted && m.IsDisabled != true; }
			else if (IsCrew(type))
			{
				// A label must name a crew bound to a shift now; "*" (the on-duty crew, any crew) needs at least one crew and is OnDutyCrew only.
				var labels = await CrewLabelsAsync(departmentId);
				valid = CrewAudience.IsOnDutyCrew(id) ? type == (int)ChecklistAssignmentType.OnDutyCrew && labels.Count > 0 : labels.Contains(id.Trim(), StringComparer.OrdinalIgnoreCase);
			}
			else if (int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric))
			{
				valid = (ChecklistAssignmentType)type switch { ChecklistAssignmentType.Role => (await _roles.GetRoleByIdAsync(numeric))?.DepartmentId == departmentId,
					ChecklistAssignmentType.Group => (await _groups.GetGroupByIdAsync(numeric, true))?.DepartmentId == departmentId, ChecklistAssignmentType.Unit => (await _units.GetUnitByIdAsync(numeric))?.DepartmentId == departmentId, _ => false };
			}
			if (!valid) throw new ChecklistException(400, "AssignmentUnavailable");
		}
		private async Task<HashSet<string>> CurrentMembersAsync(int departmentId) =>
			(await _departments.GetAllMembersForDepartmentUnlimitedAsync(departmentId, true)).Where(m => m.DepartmentId == departmentId && !m.IsDeleted && m.IsDisabled != true).Select(m => m.UserId).ToHashSet(StringComparer.Ordinal);
		public async Task<HashSet<string>> MembersAsync(int departmentId, int type, string id)
		{
			if (IsCrew(type)) return await CrewMembersAsync(departmentId, type, id);
			try { await ValidateAsync(departmentId, type, id); } catch (ChecklistException) { return new HashSet<string>(); }
			var current = await CurrentMembersAsync(departmentId);
			IEnumerable<string> assigned = (ChecklistAssignmentType)type switch
			{
				ChecklistAssignmentType.Automatic => current, ChecklistAssignmentType.User => new[] { id },
				ChecklistAssignmentType.Role => (await _roles.GetAllMembersOfRoleAsync(int.Parse(id, CultureInfo.InvariantCulture))).Select(m => m.UserId),
				ChecklistAssignmentType.Group => (await _groups.GetAllMembersForGroupAsync(int.Parse(id, CultureInfo.InvariantCulture))).Where(m => m.DepartmentId == departmentId).Select(m => m.UserId),
				ChecklistAssignmentType.Unit => (await _units.GetActiveRolesForUnitAsync(int.Parse(id, CultureInfo.InvariantCulture))).Where(m => m.DepartmentId == departmentId).Select(m => m.UserId),
				_ => Array.Empty<string>()
			};
			current.IntersectWith(assigned); return current;
		}
		/// <summary>
		/// A crew audience at the moment of use (D28): Crew is the crew's members, OnDutyCrew those of the crew on duty ("*": every crew on
		/// duty) through the roster resolver; always current active members. A label that names no crew (or rotations turned off) resolves to
		/// nobody, which is the same answer validation would give, so no separate validation read is made.
		/// </summary>
		private async Task<HashSet<string>> CrewMembersAsync(int departmentId, int type, string id)
		{
			if (_rotations == null || string.IsNullOrWhiteSpace(id) || id.Length > 128) return new HashSet<string>();
			var onDuty = type == (int)ChecklistAssignmentType.OnDutyCrew;
			if (CrewAudience.IsOnDutyCrew(id) && !onDuty) return new HashSet<string>();
			var crew = await _rotations.Value.ResolveCrewAsync(departmentId, CrewAudience.IsOnDutyCrew(id) ? null : id.Trim(), onDuty, Now) ?? new List<string>();
			var assigned = new HashSet<string>(crew.Where(u => !string.IsNullOrWhiteSpace(u)), StringComparer.OrdinalIgnoreCase);
			if (assigned.Count == 0) return new HashSet<string>();
			var current = await CurrentMembersAsync(departmentId);
			current.RemoveWhere(u => !assigned.Contains(u)); return current;
		}
		public async Task<bool> CanPerformAsync(ChecklistActor actor, ChecklistSchedule schedule) => schedule != null && schedule.DepartmentId == actor.DepartmentId && (schedule.AssignmentType == 0 || (await MembersAsync(actor.DepartmentId, schedule.AssignmentType, schedule.AssignmentId)).Contains(actor.UserId));
		public async Task<List<ChecklistAssignmentChoice>> ChoicesAsync(ChecklistActor actor)
		{
			var choices = new List<ChecklistAssignmentChoice>();
			// Pickers offer active members only; hidden members can still perform what they are already assigned (MembersAsync).
			foreach (var member in (await _departments.GetAllMembersForDepartmentUnlimitedAsync(actor.DepartmentId, true)).Where(m => DepartmentMemberStateHelper.IsActiveMember(m, actor.DepartmentId)))
				choices.Add(new ChecklistAssignmentChoice { Type = 1, Id = member.UserId, Name = member.User?.UserName ?? member.UserId });
			foreach (var role in (await _roles.GetRolesForDepartmentUnlimitedAsync(actor.DepartmentId)).Where(r => r.DepartmentId == actor.DepartmentId)) choices.Add(new ChecklistAssignmentChoice { Type = 2, Id = role.PersonnelRoleId.ToString(CultureInfo.InvariantCulture), Name = role.Name });
			foreach (var group in (await _groups.GetAllGroupsForDepartmentUnlimitedThinAsync(actor.DepartmentId)).Where(g => g.DepartmentId == actor.DepartmentId)) choices.Add(new ChecklistAssignmentChoice { Type = 3, Id = group.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), Name = group.Name });
			foreach (var unit in (await _units.GetUnitsForDepartmentAsync(actor.DepartmentId)).Where(u => u.DepartmentId == actor.DepartmentId)) choices.Add(new ChecklistAssignmentChoice { Type = 4, Id = unit.UnitId.ToString(CultureInfo.InvariantCulture), Name = unit.Name });
			choices.AddRange(await CrewChoicesAsync(actor.DepartmentId));
			return choices;
		}
		/// <summary>
		/// One Crew and one OnDutyCrew choice per crew label, plus the on-duty crew of any crew (id "*", whose name is the token: pages show
		/// their own text for it). Crew choices are optional: a failed rotation read lists none rather than failing every assignment picker.
		/// </summary>
		private async Task<List<ChecklistAssignmentChoice>> CrewChoicesAsync(int departmentId)
		{
			var choices = new List<ChecklistAssignmentChoice>();
			List<string> labels;
			try { labels = await CrewLabelsAsync(departmentId); }
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Resgrid.Framework.Logging.LogException(ex, "Checklist assignment choices: the crews could not be read; no crew choices are offered.");
				return choices;
			}
			if (labels.Count == 0) return choices;
			foreach (var label in labels) choices.Add(new ChecklistAssignmentChoice { Type = (int)ChecklistAssignmentType.Crew, Id = label, Name = label });
			choices.Add(new ChecklistAssignmentChoice { Type = (int)ChecklistAssignmentType.OnDutyCrew, Id = CrewAudience.OnDutyCrew, Name = CrewAudience.OnDutyCrew });
			foreach (var label in labels) choices.Add(new ChecklistAssignmentChoice { Type = (int)ChecklistAssignmentType.OnDutyCrew, Id = label, Name = label });
			return choices;
		}
	}
}
