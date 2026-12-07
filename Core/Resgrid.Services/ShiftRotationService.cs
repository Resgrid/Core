using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM3 rotations (free tier D28, shifts plan SM3). A platoon is an ordinary Shift bound to a pattern crew (D8), so every roster,
	/// dispatch and paging reader keeps working unchanged: this service only adds and removes the shift's days. Days before today (department
	/// local) are never added or removed; future days with someone signed up are never removed. Relief (Kelly) days are a ledger plus an
	/// off-duty leave period per member and tour, written ahead for <see cref="ReliefDaysAhead"/> days.
	/// </summary>
	public class ShiftRotationService : IShiftRotationService
	{
		/// <summary>How far ahead relief days are written (the roster reads them as off-duty leave).</summary>
		public const int ReliefDaysAhead = 120;

		private static readonly Regex CodePattern = new Regex("^[A-Z0-9]{1," + RotationGrid.MaxTokenLength + "}$", RegexOptions.CultureInvariant);

		private readonly IRotationPatternsRepository _patterns;
		private readonly IShiftRotationsRepository _rotations;
		private readonly IShiftDayExceptionsRepository _exceptions;
		private readonly IReliefRulesRepository _reliefRules;
		private readonly IReliefRuleMembersRepository _reliefMembers;
		private readonly IShiftReliefDaysRepository _reliefDays;
		private readonly IShiftsService _shifts;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IFeatureToggleService _flags;
		private readonly IMemberLeaveService _leave;
		private readonly Lazy<IRosterService> _roster;
		private readonly IEventAggregator _events;

		public ShiftRotationService(IRotationPatternsRepository patterns, IShiftRotationsRepository rotations, IShiftDayExceptionsRepository exceptions,
			IReliefRulesRepository reliefRules, IReliefRuleMembersRepository reliefMembers, IShiftReliefDaysRepository reliefDays, IShiftsService shifts,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IPermissionsService permissions,
			IFeatureToggleService flags, IMemberLeaveService leave, Lazy<IRosterService> roster, IEventAggregator events)
		{
			_patterns = patterns;
			_rotations = rotations;
			_exceptions = exceptions;
			_reliefRules = reliefRules;
			_reliefMembers = reliefMembers;
			_reliefDays = reliefDays;
			_shifts = shifts;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_flags = flags;
			_leave = leave;
			_roster = roster;
			_events = events;
		}

		#region Flag and access

		public async Task<bool> IsEnabledAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsRotations, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts rotations: the feature flag could not be read; rotations stay off.");
				return false;
			}
		}

		public async Task<RotationAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new RotationAccess { Enabled = await IsEnabledAsync(departmentId) };
			if (!access.Enabled || string.IsNullOrWhiteSpace(userId))
				return access;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
				return access;

			access.IsMember = true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			access.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;
			if (access.IsDepartmentAdmin)
			{
				access.CanManage = true;
				return access;
			}

			var groupOfUser = await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>();
			foreach (var pair in groupOfUser)
				if (Same(pair.Key, userId) && pair.Value > 0)
					access.GroupIds.Add(pair.Value);
			var adminOf = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
				.Where(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId))
				.Select(a => a.DepartmentGroupId).Distinct().ToList();
			foreach (var group in adminOf)
				access.GroupIds.Add(group);

			var roles = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageRotations);
			var descriptor = RotationPermissionCatalog.Get(PermissionTypes.ManageRotations);
			access.CanManage = RecordPermissionEvaluation.IsSatisfied(permission?.Action ?? (int)descriptor.NoRowDefault, permission?.Data, false, adminOf.Count > 0, roles);
			access.LockedToGroup = permission?.LockToGroup ?? descriptor.NoRowLockToGroup;
			return access;
		}

		private async Task<(RotationAccess Access, Shift Shift)> ShiftAccessAsync(int departmentId, int shiftId, string userId)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return (access, null);
			var shift = shiftId > 0 ? await _shifts.GetShiftByIdAsync(shiftId) : null;
			if (shift == null || shift.DepartmentId != departmentId)
				return (access, null);
			return (access, shift);
		}

		private static IEnumerable<int> GroupIdsOf(Shift shift) =>
			(shift?.Groups ?? new List<ShiftGroup>()).Where(g => g != null).Select(g => g.DepartmentGroupId);

		#endregion Flag and access

		#region Patterns

		public async Task<List<RotationPattern>> GetPatternsAsync(int departmentId) =>
			departmentId <= 0 ? new List<RotationPattern>() : await _patterns.GetForDepartmentAsync(departmentId) ?? new List<RotationPattern>();

		public async Task<RotationPattern> GetPatternAsync(int departmentId, int rotationPatternId)
		{
			var pattern = departmentId <= 0 || rotationPatternId <= 0 ? null : await _patterns.GetByIdForDepartmentAsync(departmentId, rotationPatternId);
			return pattern == null || pattern.IsDeleted ? null : pattern;
		}

		public async Task<RotationOutcome<RotationPattern>> SavePatternAsync(RotationPattern pattern, string userId, CancellationToken cancellationToken = default)
		{
			if (pattern == null)
				return RotationOutcome<RotationPattern>.Fail(RotationErrors.NotFound);
			var access = await GetAccessAsync(pattern.DepartmentId, userId);
			if (!access.Enabled)
				return RotationOutcome<RotationPattern>.Fail(RotationErrors.Disabled);
			if (!access.CanManageDepartment)
				return RotationOutcome<RotationPattern>.Fail(RotationErrors.NotAllowed);

			var name = (pattern.Name ?? string.Empty).Trim();
			if (name.Length == 0 || name.Length > RotationPattern.MaxNameLength)
				return RotationOutcome<RotationPattern>.Fail(RotationErrors.InvalidName);

			var crews = string.Join(",", RotationGrid.SplitCrews(pattern.Crews));
			var gridError = RotationGrid.TryParse(pattern.CycleDays, crews, pattern.Grid, out var grid);
			if (gridError != RotationGridErrors.None)
				return RotationOutcome<RotationPattern>.Fail(RotationErrors.InvalidGrid, gridError);
			var gridText = grid.Serialize();
			var presetKey = RotationPresets.Find(pattern.PresetKey)?.Key;
			var now = DateTime.UtcNow;

			RotationPattern saved;
			string before = null;
			var shapeChanged = false;
			if (pattern.RotationPatternId > 0)
			{
				var existing = await _patterns.GetByIdForDepartmentAsync(pattern.DepartmentId, pattern.RotationPatternId);
				if (existing == null || existing.IsDeleted)
					return RotationOutcome<RotationPattern>.Fail(RotationErrors.NotFound);
				before = JsonConvert.SerializeObject(PatternSnapshot(existing));
				shapeChanged = existing.CycleDays != grid.CycleDays || existing.Crews != crews || existing.Grid != gridText;
				existing.Name = name;
				existing.CycleDays = grid.CycleDays;
				existing.Crews = crews;
				existing.Grid = gridText;
				existing.PresetKey = presetKey;
				if (shapeChanged)
					existing.Version++;
				existing.UpdatedOn = now;
				existing.UpdatedByUserId = userId;
				saved = await _patterns.UpdateAsync(existing, cancellationToken);
			}
			else
			{
				saved = await _patterns.InsertAsync(new RotationPattern
				{
					DepartmentId = pattern.DepartmentId,
					Name = name,
					CycleDays = grid.CycleDays,
					Crews = crews,
					Grid = gridText,
					PresetKey = presetKey,
					Version = 1,
					CreatedOn = now,
					CreatedByUserId = userId
				}, cancellationToken);
			}

			Audit(saved.DepartmentId, userId, AuditLogTypes.ShiftPatternChanged, before, JsonConvert.SerializeObject(PatternSnapshot(saved)));

			if (shapeChanged)
			{
				var department = await _departments.GetDepartmentByIdAsync(saved.DepartmentId, false);
				var today = LocalToday(department, now);
				ContentWorkflowContext.Publish(_events, new RotationWorkflowEvent
				{
					DepartmentId = saved.DepartmentId,
					Change = RotationWorkflowChanges.PatternChanged,
					PatternId = saved.RotationPatternId,
					PatternVersion = saved.Version,
					EffectiveFrom = today.AddDays(1),
					ActorUserId = userId,
					OccurredOn = now
				});

				// Every bound shift follows the new grid from tomorrow: missing days come in, and days it no longer works go unless someone
				// is signed up. A crew the pattern no longer has stops generating (its days stay).
				foreach (var binding in (await _rotations.GetForPatternAsync(saved.DepartmentId, saved.RotationPatternId) ?? new List<ShiftRotation>()).Where(b => b.IsActive))
				{
					try
					{
						var shift = await _shifts.GetShiftByIdAsync(binding.ShiftId);
						if (shift == null || shift.DepartmentId != saved.DepartmentId)
							continue;
						if (grid.CrewIndex(binding.Crew) < 0)
						{
							binding.IsActive = false;
							binding.UpdatedOn = now;
							await _rotations.UpdateAsync(binding, cancellationToken);
							continue;
						}

						await ApplyAsync(department, shift, binding, saved, grid, true, true, userId, now, cancellationToken);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Shifts rotations: re-applying pattern {saved.RotationPatternId} to shift {binding.ShiftId} failed.");
					}
				}
			}

			return RotationOutcome<RotationPattern>.Ok(saved);
		}

		public async Task<RotationOutcome<bool>> DeletePatternAsync(int departmentId, int rotationPatternId, string userId, CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return RotationOutcome<bool>.Fail(RotationErrors.Disabled);
			if (!access.CanManageDepartment)
				return RotationOutcome<bool>.Fail(RotationErrors.NotAllowed);
			var pattern = await GetPatternAsync(departmentId, rotationPatternId);
			if (pattern == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			if ((await _rotations.GetForPatternAsync(departmentId, rotationPatternId) ?? new List<ShiftRotation>()).Any(b => b.IsActive))
				return RotationOutcome<bool>.Fail(RotationErrors.PatternInUse);

			var before = JsonConvert.SerializeObject(PatternSnapshot(pattern));
			pattern.IsDeleted = true;
			pattern.UpdatedOn = DateTime.UtcNow;
			pattern.UpdatedByUserId = userId;
			await _patterns.UpdateAsync(pattern, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.ShiftPatternChanged, before, null);
			return RotationOutcome<bool>.Ok(true);
		}

		#endregion Patterns

		#region Bindings and generation

		public async Task<List<ShiftRotation>> GetRotationsAsync(int departmentId) =>
			departmentId <= 0 ? new List<ShiftRotation>() : await _rotations.GetForDepartmentAsync(departmentId) ?? new List<ShiftRotation>();

		public async Task<ShiftRotation> GetRotationForShiftAsync(int departmentId, int shiftId) =>
			departmentId <= 0 || shiftId <= 0 ? null : await _rotations.GetForShiftAsync(departmentId, shiftId);

		public async Task<RotationOutcome<RotationApplyPreview>> PreviewAsync(ShiftRotation binding, string userId)
		{
			var checkedBinding = await CheckBindingAsync(binding, userId);
			if (!checkedBinding.Outcome.Succeeded)
				return checkedBinding.Outcome;

			var (department, shift, pattern, grid) = checkedBinding.Context;
			var preview = await PlanAsync(department, shift, binding, grid, DateTime.UtcNow);
			preview.Rotation = binding;
			return RotationOutcome<RotationApplyPreview>.Ok(preview);
		}

		public async Task<RotationOutcome<RotationApplyPreview>> SaveRotationAsync(ShiftRotation binding, bool removeOffPatternDays, string userId,
			CancellationToken cancellationToken = default)
		{
			var checkedBinding = await CheckBindingAsync(binding, userId);
			if (!checkedBinding.Outcome.Succeeded)
				return checkedBinding.Outcome;

			var (department, shift, pattern, grid) = checkedBinding.Context;
			var now = DateTime.UtcNow;
			var existing = await _rotations.GetForShiftAsync(binding.DepartmentId, binding.ShiftId);
			var before = existing == null ? null : JsonConvert.SerializeObject(BindingSnapshot(existing));
			var row = existing ?? new ShiftRotation { DepartmentId = binding.DepartmentId, ShiftId = binding.ShiftId, CreatedOn = now, CreatedByUserId = userId };
			row.RotationPatternId = pattern.RotationPatternId;
			row.Crew = grid.Crews[grid.CrewIndex(binding.Crew)];
			row.ShiftCode = string.IsNullOrWhiteSpace(binding.ShiftCode) ? null : RotationGrid.NormalizeToken(binding.ShiftCode);
			row.AnchorDate = binding.AnchorDate.Date;
			row.GenerateDaysAhead = binding.GenerateDaysAhead <= 0 ? ShiftRotation.DefaultDaysAhead : binding.GenerateDaysAhead;
			row.IsActive = true;
			row.UpdatedOn = existing == null ? (DateTime?)null : now;
			row = existing == null ? await _rotations.InsertAsync(row, cancellationToken) : await _rotations.UpdateAsync(row, cancellationToken);

			var preview = await ApplyAsync(department, shift, row, pattern, grid, removeOffPatternDays, false, userId, now, cancellationToken);
			Audit(row.DepartmentId, userId, AuditLogTypes.ShiftPatternRegenerated, before, JsonConvert.SerializeObject(new
			{
				Rotation = BindingSnapshot(row),
				Added = preview.DaysToAdd.Count,
				Removed = removeOffPatternDays ? preview.DaysToRemove.Count : 0,
				Kept = preview.DaysKept.Count
			}));
			return RotationOutcome<RotationApplyPreview>.Ok(preview);
		}

		public async Task<RotationOutcome<bool>> RemoveRotationAsync(int departmentId, int shiftId, string userId, CancellationToken cancellationToken = default)
		{
			var (access, shift) = await ShiftAccessAsync(departmentId, shiftId, userId);
			if (!access.Enabled)
				return RotationOutcome<bool>.Fail(RotationErrors.Disabled);
			if (shift == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift(GroupIdsOf(shift)))
				return RotationOutcome<bool>.Fail(RotationErrors.NotAllowed);
			var binding = await _rotations.GetForShiftAsync(departmentId, shiftId);
			if (binding == null || !binding.IsActive)
				return RotationOutcome<bool>.Fail(RotationErrors.NotARotationShift);

			var before = JsonConvert.SerializeObject(BindingSnapshot(binding));
			binding.IsActive = false;
			binding.UpdatedOn = DateTime.UtcNow;
			await _rotations.UpdateAsync(binding, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.ShiftPatternRegenerated, before, JsonConvert.SerializeObject(BindingSnapshot(binding)));
			return RotationOutcome<bool>.Ok(true);
		}

		public async Task<RotationSweepResult> GenerateAllAsync(DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var result = new RotationSweepResult();
			var bindings = await _rotations.GetActiveAsync(cancellationToken) ?? new List<ShiftRotation>();
			foreach (var department in bindings.GroupBy(b => b.DepartmentId))
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (!await IsEnabledAsync(department.Key))
					continue;
				Department dept;
				try
				{
					dept = await _departments.GetDepartmentByIdAsync(department.Key, false);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts rotations: department {department.Key} could not be read.");
					result.Failures++;
					continue;
				}

				if (dept == null)
					continue;

				foreach (var binding in department)
				{
					result.Bindings++;
					try
					{
						var pattern = await GetPatternAsync(binding.DepartmentId, binding.RotationPatternId);
						var grid = RotationGrid.Parse(pattern);
						var shift = grid == null ? null : await _shifts.GetShiftByIdAsync(binding.ShiftId);
						if (shift == null || shift.DepartmentId != binding.DepartmentId || grid.CrewIndex(binding.Crew) < 0)
							continue;
						var applied = await ApplyAsync(dept, shift, binding, pattern, grid, false, true, null, utcNow, cancellationToken);
						result.DaysAdded += applied.DaysToAdd.Count;
						result.ReliefDaysWritten += applied.ReliefDaysWritten;
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						result.Failures++;
						Logging.LogException(ex, $"Shifts rotations: generating shift {binding.ShiftId} failed.");
					}
				}
			}

			return result;
		}

		private async Task<(RotationOutcome<RotationApplyPreview> Outcome, (Department, Shift, RotationPattern, RotationGrid) Context)> CheckBindingAsync(
			ShiftRotation binding, string userId)
		{
			(RotationOutcome<RotationApplyPreview>, (Department, Shift, RotationPattern, RotationGrid)) Fail(RotationErrors error, RotationGridErrors grid = RotationGridErrors.None) =>
				(RotationOutcome<RotationApplyPreview>.Fail(error, grid), default);

			if (binding == null)
				return Fail(RotationErrors.NotFound);
			var (access, shift) = await ShiftAccessAsync(binding.DepartmentId, binding.ShiftId, userId);
			if (!access.Enabled)
				return Fail(RotationErrors.Disabled);
			if (shift == null)
				return Fail(RotationErrors.NotFound);
			if (!access.CanManageShift(GroupIdsOf(shift)))
				return Fail(RotationErrors.NotAllowed);

			var pattern = await GetPatternAsync(binding.DepartmentId, binding.RotationPatternId);
			if (pattern == null)
				return Fail(RotationErrors.NotFound);
			var gridError = RotationGrid.TryParse(pattern.CycleDays, pattern.Crews, pattern.Grid, out var grid);
			if (gridError != RotationGridErrors.None)
				return Fail(RotationErrors.InvalidGrid, gridError);
			if (grid.CrewIndex(binding.Crew) < 0)
				return Fail(RotationErrors.InvalidCrew);
			if (!string.IsNullOrWhiteSpace(binding.ShiftCode))
			{
				var code = RotationGrid.NormalizeToken(binding.ShiftCode);
				if (!CodePattern.IsMatch(code) || code == RotationGrid.Off || !grid.Codes().Contains(code))
					return Fail(RotationErrors.InvalidCode);
			}

			if (binding.AnchorDate.Year < 2000 || binding.AnchorDate.Year > 2100)
				return Fail(RotationErrors.InvalidAnchor);
			if (binding.GenerateDaysAhead < 0 || binding.GenerateDaysAhead > ShiftRotation.MaxDaysAhead)
				return Fail(RotationErrors.InvalidHorizon);
			if (grid.WorkDaysPerCycle(binding.Crew, binding.ShiftCode) == 0)
				return Fail(RotationErrors.InvalidCode);

			var department = await _departments.GetDepartmentByIdAsync(binding.DepartmentId, false);
			return (RotationOutcome<RotationApplyPreview>.Ok(null), (department, shift, pattern, grid));
		}

		/// <summary>What the binding would change from today (department local) to its horizon.</summary>
		private async Task<RotationApplyPreview> PlanAsync(Department department, Shift shift, ShiftRotation binding, RotationGrid grid, DateTime utcNow)
		{
			var today = LocalToday(department, utcNow);
			var horizon = RotationGenerator.Horizon(binding, today);
			var existingDays = (shift.Days ?? new List<ShiftDay>()).Where(d => d != null).ToList();
			var futureMax = existingDays.Select(d => d.Day.Date).DefaultIfEmpty(horizon).Max();
			var exceptions = await _exceptions.GetForShiftAsync(shift.DepartmentId, shift.ShiftId, today, futureMax > horizon ? futureMax : horizon) ?? new List<ShiftDayException>();

			var preview = new RotationApplyPreview
			{
				GenerateThrough = horizon,
				DaysToAdd = RotationGenerator.DaysToAdd(grid, binding, today, horizon, existingDays.Select(d => d.Day), exceptions)
			};

			foreach (var day in RotationGenerator.OffPatternDays(grid, binding, today, existingDays.Select(d => d.Day), exceptions))
			{
				var shiftDay = existingDays.First(d => d.Day.Date == day);
				var signups = await _shifts.GetShiftSignpsForShiftDayAsync(shiftDay.ShiftDayId) ?? new List<ShiftSignup>();
				if (signups.Any(s => s != null && !s.Denied))
					preview.DaysKept.Add(day);
				else
					preview.DaysToRemove.Add(day);
			}

			return preview;
		}

		/// <summary>
		/// Adds the days the binding works to its horizon, removes (when asked) future days it no longer works that nobody signed up for,
		/// records how far it generated and writes the shift's relief days.
		/// </summary>
		private async Task<RotationApplyPreview> ApplyAsync(Department department, Shift shift, ShiftRotation binding, RotationPattern pattern, RotationGrid grid,
			bool removeOffPatternDays, bool fromWorker, string userId, DateTime utcNow, CancellationToken cancellationToken)
		{
			var preview = await PlanAsync(department, shift, binding, grid, utcNow);
			preview.Rotation = binding;
			var remove = removeOffPatternDays ? new HashSet<DateTime>(preview.DaysToRemove) : new HashSet<DateTime>();
			if (!removeOffPatternDays)
				preview.DaysToRemove.Clear();

			if (preview.DaysToAdd.Count > 0 || remove.Count > 0)
			{
				var days = (shift.Days ?? new List<ShiftDay>()).Where(d => d != null && !remove.Contains(d.Day.Date)).ToList();
				days.AddRange(preview.DaysToAdd.Select(d => new ShiftDay { ShiftId = shift.ShiftId, Day = d }));
				await _shifts.UpdateShiftDatesAsync(shift, days, cancellationToken);
				shift.Days = days;
				await InvalidateRosterAsync(shift.DepartmentId);
			}

			binding.GeneratedThrough = preview.GenerateThrough;
			binding.PatternVersion = pattern.Version;
			if (binding.ShiftRotationId > 0)
				await _rotations.UpdateAsync(binding, cancellationToken);

			if (preview.DaysToAdd.Count > 0)
				ContentWorkflowContext.Publish(_events, new RotationWorkflowEvent
				{
					DepartmentId = shift.DepartmentId,
					Change = RotationWorkflowChanges.DaysGenerated,
					PatternId = pattern.RotationPatternId,
					PatternVersion = pattern.Version,
					ShiftId = shift.ShiftId,
					Crew = binding.Crew,
					DaysGenerated = preview.DaysToAdd.Count,
					GeneratedThrough = preview.GenerateThrough,
					EffectiveFrom = preview.DaysToAdd.Min(),
					ActorUserId = fromWorker ? null : userId,
					OccurredOn = utcNow
				});

			preview.ReliefDaysWritten = await ApplyReliefAsync(department, shift, binding, grid, userId, utcNow, cancellationToken);
			return preview;
		}

		#endregion Bindings and generation

		#region Exceptions

		public async Task<List<ShiftDayException>> GetExceptionsAsync(int departmentId, int shiftId, DateTime fromLocal, DateTime toLocal) =>
			departmentId <= 0 || shiftId <= 0 ? new List<ShiftDayException>() : await _exceptions.GetForShiftAsync(departmentId, shiftId, fromLocal, toLocal) ?? new List<ShiftDayException>();

		public async Task<RotationOutcome<ShiftDayException>> SaveExceptionAsync(ShiftDayException exception, string userId, CancellationToken cancellationToken = default)
		{
			if (exception == null)
				return RotationOutcome<ShiftDayException>.Fail(RotationErrors.NotFound);
			var (access, shift) = await ShiftAccessAsync(exception.DepartmentId, exception.ShiftId, userId);
			if (!access.Enabled)
				return RotationOutcome<ShiftDayException>.Fail(RotationErrors.Disabled);
			if (shift == null)
				return RotationOutcome<ShiftDayException>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift(GroupIdsOf(shift)))
				return RotationOutcome<ShiftDayException>.Fail(RotationErrors.NotAllowed);
			if (!Enum.IsDefined(typeof(ShiftDayExceptionKinds), exception.Kind))
				return RotationOutcome<ShiftDayException>.Fail(RotationErrors.InvalidException);
			if (exception.Kind == (int)ShiftDayExceptionKinds.Moved && (!exception.MovedToDay.HasValue || exception.MovedToDay.Value.Date == exception.Day.Date))
				return RotationOutcome<ShiftDayException>.Fail(RotationErrors.InvalidException);

			var department = await _departments.GetDepartmentByIdAsync(exception.DepartmentId, false);
			var today = LocalToday(department, DateTime.UtcNow);
			// The past is a record: an exception changes today or later only.
			if (exception.Day.Date < today || (exception.MovedToDay.HasValue && exception.MovedToDay.Value.Date < today))
				return RotationOutcome<ShiftDayException>.Fail(RotationErrors.InvalidException);

			var note = string.IsNullOrWhiteSpace(exception.Note) ? null : exception.Note.Trim();
			if (note != null && note.Length > ShiftDayException.MaxNoteLength)
				note = note.Substring(0, ShiftDayException.MaxNoteLength);

			var existing = (await _exceptions.GetForShiftAsync(exception.DepartmentId, exception.ShiftId, exception.Day.Date, exception.Day.Date) ?? new List<ShiftDayException>())
				.FirstOrDefault(e => e.Day.Date == exception.Day.Date);
			var before = existing == null ? null : JsonConvert.SerializeObject(ExceptionSnapshot(existing));
			var row = existing ?? new ShiftDayException { DepartmentId = exception.DepartmentId, ShiftId = exception.ShiftId, Day = exception.Day.Date };
			row.Kind = exception.Kind;
			row.MovedToDay = exception.Kind == (int)ShiftDayExceptionKinds.Moved ? exception.MovedToDay?.Date : null;
			row.Note = note;
			row.CreatedOn = DateTime.UtcNow;
			row.CreatedByUserId = userId;
			row = existing == null ? await _exceptions.InsertAsync(row, cancellationToken) : await _exceptions.UpdateAsync(row, cancellationToken);
			Audit(row.DepartmentId, userId, AuditLogTypes.ShiftDayExceptionChanged, before, JsonConvert.SerializeObject(ExceptionSnapshot(row)));

			await ReapplyShiftAsync(department, shift, userId, cancellationToken);
			return RotationOutcome<ShiftDayException>.Ok(row);
		}

		public async Task<RotationOutcome<bool>> DeleteExceptionAsync(int departmentId, int shiftDayExceptionId, string userId, CancellationToken cancellationToken = default)
		{
			var row = departmentId <= 0 ? null : await _exceptions.GetByIdForDepartmentAsync(departmentId, shiftDayExceptionId);
			if (row == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			var (access, shift) = await ShiftAccessAsync(departmentId, row.ShiftId, userId);
			if (!access.Enabled)
				return RotationOutcome<bool>.Fail(RotationErrors.Disabled);
			if (shift == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift(GroupIdsOf(shift)))
				return RotationOutcome<bool>.Fail(RotationErrors.NotAllowed);

			await _exceptions.DeleteAsync(row, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.ShiftDayExceptionChanged, JsonConvert.SerializeObject(ExceptionSnapshot(row)), null);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			await ReapplyShiftAsync(department, shift, userId, cancellationToken);
			return RotationOutcome<bool>.Ok(true);
		}

		/// <summary>After an exception changes, the shift's future days follow the pattern again (days with sign-ups stay).</summary>
		private async Task ReapplyShiftAsync(Department department, Shift shift, string userId, CancellationToken cancellationToken)
		{
			var binding = await _rotations.GetForShiftAsync(shift.DepartmentId, shift.ShiftId);
			if (binding == null || !binding.IsActive)
				return;
			var pattern = await GetPatternAsync(shift.DepartmentId, binding.RotationPatternId);
			var grid = RotationGrid.Parse(pattern);
			if (grid == null || grid.CrewIndex(binding.Crew) < 0)
				return;
			await ApplyAsync(department, shift, binding, pattern, grid, true, false, userId, DateTime.UtcNow, cancellationToken);
		}

		#endregion Exceptions

		#region Relief

		public async Task<List<ReliefRule>> GetReliefRulesAsync(int departmentId, int shiftId) =>
			departmentId <= 0 || shiftId <= 0 ? new List<ReliefRule>() : await _reliefRules.GetForShiftAsync(departmentId, shiftId) ?? new List<ReliefRule>();

		public async Task<List<ReliefRuleMember>> GetReliefMembersAsync(int departmentId, int reliefRuleId) =>
			departmentId <= 0 || reliefRuleId <= 0 ? new List<ReliefRuleMember>() : await _reliefMembers.GetForRuleAsync(departmentId, reliefRuleId) ?? new List<ReliefRuleMember>();

		public async Task<RotationOutcome<ReliefRule>> SaveReliefRuleAsync(ReliefRule rule, IDictionary<string, int> memberGroups, string userId,
			CancellationToken cancellationToken = default)
		{
			if (rule == null)
				return RotationOutcome<ReliefRule>.Fail(RotationErrors.NotFound);
			var (access, shift) = await ShiftAccessAsync(rule.DepartmentId, rule.ShiftId, userId);
			if (!access.Enabled)
				return RotationOutcome<ReliefRule>.Fail(RotationErrors.Disabled);
			if (shift == null)
				return RotationOutcome<ReliefRule>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift(GroupIdsOf(shift)))
				return RotationOutcome<ReliefRule>.Fail(RotationErrors.NotAllowed);
			var binding = await _rotations.GetForShiftAsync(rule.DepartmentId, rule.ShiftId);
			if (binding == null || !binding.IsActive)
				return RotationOutcome<ReliefRule>.Fail(RotationErrors.NotARotationShift);

			var name = (rule.Name ?? string.Empty).Trim();
			if (name.Length == 0 || name.Length > ReliefRule.MaxNameLength)
				return RotationOutcome<ReliefRule>.Fail(RotationErrors.InvalidName);
			if (rule.EveryNthTour < ReliefRule.MinEveryNthTour || rule.EveryNthTour > ReliefRule.MaxEveryNthTour)
				return RotationOutcome<ReliefRule>.Fail(RotationErrors.InvalidRule);

			var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var onShift = new HashSet<string>((shift.Personnel ?? new List<ShiftPerson>()).Where(p => p?.UserId != null).Select(p => p.UserId), StringComparer.OrdinalIgnoreCase);
			foreach (var pair in memberGroups ?? new Dictionary<string, int>())
			{
				if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value == 0)
					continue;
				if (pair.Value < 1 || pair.Value > rule.EveryNthTour || !onShift.Contains(pair.Key))
					return RotationOutcome<ReliefRule>.Fail(RotationErrors.InvalidGroups);
				groups[pair.Key] = pair.Value;
			}

			var now = DateTime.UtcNow;
			ReliefRule saved;
			string before = null;
			if (rule.ReliefRuleId > 0)
			{
				var existing = await _reliefRules.GetByIdForDepartmentAsync(rule.DepartmentId, rule.ReliefRuleId);
				if (existing == null || existing.ShiftId != rule.ShiftId)
					return RotationOutcome<ReliefRule>.Fail(RotationErrors.NotFound);
				before = JsonConvert.SerializeObject(new { Rule = ReliefSnapshot(existing), Members = await _reliefMembers.GetForRuleAsync(rule.DepartmentId, existing.ReliefRuleId) });
				existing.Name = name;
				existing.EveryNthTour = rule.EveryNthTour;
				existing.TimeOffTypeId = rule.TimeOffTypeId;
				existing.IsActive = true;
				existing.UpdatedOn = now;
				saved = await _reliefRules.UpdateAsync(existing, cancellationToken);
			}
			else
			{
				saved = await _reliefRules.InsertAsync(new ReliefRule
				{
					DepartmentId = rule.DepartmentId,
					ShiftId = rule.ShiftId,
					Name = name,
					EveryNthTour = rule.EveryNthTour,
					TimeOffTypeId = rule.TimeOffTypeId,
					IsActive = true,
					CreatedOn = now,
					CreatedByUserId = userId
				}, cancellationToken);
			}

			await _reliefMembers.DeleteForRuleAsync(saved.DepartmentId, saved.ReliefRuleId, cancellationToken);
			var members = new List<ReliefRuleMember>();
			foreach (var pair in groups.OrderBy(g => g.Value).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
				members.Add(await _reliefMembers.InsertAsync(new ReliefRuleMember
				{
					DepartmentId = saved.DepartmentId,
					ReliefRuleId = saved.ReliefRuleId,
					UserId = pair.Key,
					ReliefGroup = pair.Value
				}, cancellationToken));

			Audit(saved.DepartmentId, userId, AuditLogTypes.ReliefRuleChanged, before,
				JsonConvert.SerializeObject(new { Rule = ReliefSnapshot(saved), Members = members.Select(m => new { m.UserId, m.ReliefGroup }) }));

			var department = await _departments.GetDepartmentByIdAsync(saved.DepartmentId, false);
			var pattern = await GetPatternAsync(saved.DepartmentId, binding.RotationPatternId);
			var grid = RotationGrid.Parse(pattern);
			if (grid != null)
				await ApplyReliefAsync(department, shift, binding, grid, userId, now, cancellationToken);
			return RotationOutcome<ReliefRule>.Ok(saved);
		}

		public async Task<RotationOutcome<bool>> DeleteReliefRuleAsync(int departmentId, int reliefRuleId, string userId, CancellationToken cancellationToken = default)
		{
			var rule = departmentId <= 0 ? null : await _reliefRules.GetByIdForDepartmentAsync(departmentId, reliefRuleId);
			if (rule == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			var (access, shift) = await ShiftAccessAsync(departmentId, rule.ShiftId, userId);
			if (!access.Enabled)
				return RotationOutcome<bool>.Fail(RotationErrors.Disabled);
			if (shift == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift(GroupIdsOf(shift)))
				return RotationOutcome<bool>.Fail(RotationErrors.NotAllowed);

			var before = JsonConvert.SerializeObject(ReliefSnapshot(rule));
			rule.IsActive = false;
			rule.UpdatedOn = DateTime.UtcNow;
			await _reliefRules.UpdateAsync(rule, cancellationToken);

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var today = LocalToday(department, DateTime.UtcNow);
			foreach (var day in (await _reliefDays.GetForRuleAsync(departmentId, rule.ReliefRuleId, today.AddDays(1), DateTime.MaxValue.Date) ?? new List<ShiftReliefDay>())
				         .Where(d => !d.IsCancelled))
				await CancelReliefRowAsync(day, null, cancellationToken);
			await InvalidateRosterAsync(departmentId);

			Audit(departmentId, userId, AuditLogTypes.ReliefRuleChanged, before, JsonConvert.SerializeObject(ReliefSnapshot(rule)));
			return RotationOutcome<bool>.Ok(true);
		}

		public async Task<List<ShiftReliefDay>> GetReliefDaysAsync(int departmentId, DateTime fromLocal, DateTime toLocal) =>
			departmentId <= 0 ? new List<ShiftReliefDay>() : await _reliefDays.GetForDepartmentAsync(departmentId, fromLocal, toLocal) ?? new List<ShiftReliefDay>();

		public async Task<RotationOutcome<bool>> CancelReliefDayAsync(int departmentId, int shiftReliefDayId, string userId, CancellationToken cancellationToken = default)
		{
			var day = departmentId <= 0 ? null : await _reliefDays.GetByIdForDepartmentAsync(departmentId, shiftReliefDayId);
			if (day == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			var (access, shift) = await ShiftAccessAsync(departmentId, day.ShiftId, userId);
			if (!access.Enabled)
				return RotationOutcome<bool>.Fail(RotationErrors.Disabled);
			if (shift == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift(GroupIdsOf(shift)))
				return RotationOutcome<bool>.Fail(RotationErrors.NotAllowed);
			if (day.IsCancelled)
				return RotationOutcome<bool>.Fail(RotationErrors.AlreadyCancelled);

			var before = JsonConvert.SerializeObject(day);
			await CancelReliefRowAsync(day, userId, cancellationToken);
			await InvalidateRosterAsync(departmentId);
			Audit(departmentId, userId, AuditLogTypes.ReliefRuleChanged, before, JsonConvert.SerializeObject(day));
			return RotationOutcome<bool>.Ok(true);
		}

		/// <summary>
		/// Writes the shift's relief days from today for <see cref="ReliefDaysAhead"/> days and cancels written ones the rules no longer
		/// grant (a group or pattern change). A day a person cancelled stays cancelled; one the system cancelled comes back when granted again.
		/// </summary>
		private async Task<int> ApplyReliefAsync(Department department, Shift shift, ShiftRotation binding, RotationGrid grid, string userId, DateTime utcNow,
			CancellationToken cancellationToken)
		{
			var written = 0;
			var rules = (await _reliefRules.GetForShiftAsync(shift.DepartmentId, shift.ShiftId) ?? new List<ReliefRule>()).Where(r => r.IsActive).ToList();
			if (rules.Count == 0 || department == null)
				return 0;

			var today = LocalToday(department, utcNow);
			var through = today.AddDays(ReliefDaysAhead);
			var exceptions = await _exceptions.GetForShiftAsync(shift.DepartmentId, shift.ShiftId, today.AddDays(-grid.CycleDays), through.AddDays(grid.CycleDays)) ?? new List<ShiftDayException>();
			foreach (var rule in rules)
			{
				var members = await _reliefMembers.GetForRuleAsync(shift.DepartmentId, rule.ReliefRuleId) ?? new List<ReliefRuleMember>();
				var wanted = ReliefCalculator.ReliefDays(grid, binding, rule, members, today, through, exceptions);
				var ledger = (await _reliefDays.GetForRuleAsync(shift.DepartmentId, rule.ReliefRuleId, today, through) ?? new List<ShiftReliefDay>())
					.GroupBy(d => Key(d.UserId, d.Day)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
				var wantedKeys = new HashSet<string>(wanted.Select(w => Key(w.UserId, w.Day)), StringComparer.Ordinal);

				foreach (var (memberId, day) in wanted)
				{
					ledger.TryGetValue(Key(memberId, day), out var row);
					if (row != null && (!row.IsCancelled || row.CancelledByUserId != null))
						continue;

					var window = ShiftTimes.ComputeUtcWindow(day, shift, department);
					var leave = await _leave.SaveReliefAsync(shift.DepartmentId, memberId, window.StartUtc, window.EndUtc, userId, cancellationToken);
					if (leave == null)
						continue;

					if (row == null)
					{
						await _reliefDays.InsertAsync(new ShiftReliefDay
						{
							DepartmentId = shift.DepartmentId,
							ReliefRuleId = rule.ReliefRuleId,
							ShiftId = shift.ShiftId,
							UserId = leave.UserId,
							Day = day,
							MemberLeavePeriodId = leave.MemberLeavePeriodId,
							CreatedOn = utcNow
						}, cancellationToken);
					}
					else
					{
						row.MemberLeavePeriodId = leave.MemberLeavePeriodId;
						row.CancelledOn = null;
						row.CancelledByUserId = null;
						await _reliefDays.UpdateAsync(row, cancellationToken);
					}

					written++;
				}

				foreach (var row in ledger.Values.Where(r => !r.IsCancelled && r.Day.Date > today && !wantedKeys.Contains(Key(r.UserId, r.Day))))
					await CancelReliefRowAsync(row, null, cancellationToken);

				rule.AppliedThrough = through;
				await _reliefRules.UpdateAsync(rule, cancellationToken);
			}

			if (written > 0)
				await InvalidateRosterAsync(shift.DepartmentId);
			return written;
		}

		/// <summary>Cancels a ledger row and removes its leave period. <paramref name="userId"/> null: the system cancelled it.</summary>
		private async Task CancelReliefRowAsync(ShiftReliefDay row, string userId, CancellationToken cancellationToken)
		{
			if (row.MemberLeavePeriodId.HasValue)
				await _leave.RemoveReliefAsync(row.DepartmentId, row.MemberLeavePeriodId.Value, cancellationToken);
			row.MemberLeavePeriodId = null;
			row.CancelledOn = DateTime.UtcNow;
			row.CancelledByUserId = userId;
			await _reliefDays.UpdateAsync(row, cancellationToken);
		}

		private static string Key(string userId, DateTime day) => (userId ?? string.Empty).ToUpperInvariant() + "|" + day.Date.ToString("yyyy-MM-dd");

		#endregion Relief

		#region Crews

		public async Task<List<CrewSummary>> GetCrewsAsync(int departmentId, DateTime atUtc)
		{
			var crews = new List<CrewSummary>();
			if (departmentId <= 0 || !await IsEnabledAsync(departmentId))
				return crews;

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var today = LocalToday(department, atUtc);
			var patterns = (await GetPatternsAsync(departmentId)).ToDictionary(p => p.RotationPatternId);
			foreach (var binding in (await GetRotationsAsync(departmentId)).Where(b => b.IsActive))
			{
				if (!patterns.TryGetValue(binding.RotationPatternId, out var pattern))
					continue;
				var grid = RotationGrid.Parse(pattern);
				var shift = grid == null ? null : await _shifts.GetShiftByIdAsync(binding.ShiftId);
				if (shift == null || shift.DepartmentId != departmentId)
					continue;

				crews.Add(new CrewSummary
				{
					Crew = binding.Crew,
					ShiftId = shift.ShiftId,
					ShiftName = shift.Name,
					RotationPatternId = pattern.RotationPatternId,
					PatternName = pattern.Name,
					WorksToday = grid.Works(binding.Crew, binding.ShiftCode, binding.AnchorDate, today),
					OnDutyNow = (shift.Days ?? new List<ShiftDay>()).Any(d => d?.StartsOnUtc != null && d.EndsOnUtc != null && d.StartsOnUtc <= atUtc && d.EndsOnUtc > atUtc),
					NextWorkDay = grid.WorkDays(binding.Crew, binding.ShiftCode, binding.AnchorDate, today, today.AddDays(grid.CycleDays)).Cast<DateTime?>().FirstOrDefault(),
					MemberUserIds = (shift.Personnel ?? new List<ShiftPerson>()).Where(p => p?.UserId != null).Select(p => p.UserId)
						.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
				});
			}

			return crews.OrderBy(c => c.Crew, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.ShiftName, StringComparer.OrdinalIgnoreCase).ToList();
		}

		public async Task<List<string>> ResolveCrewAsync(int departmentId, string crew, bool onDutyOnly, DateTime atUtc)
		{
			var crews = (await GetCrewsAsync(departmentId, atUtc)).Where(c => crew == null || Same(c.Crew, crew?.Trim())).ToList();
			if (crews.Count == 0)
				return new List<string>();
			if (!onDutyOnly)
				return crews.SelectMany(c => c.MemberUserIds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

			// On duty: the roster resolver (sign-ups, trades, removals and leave), limited to the crews' shifts.
			var shiftIds = new HashSet<int>(crews.Select(c => c.ShiftId));
			var segments = await _roster.Value.GetOnDutyAtAsync(departmentId, atUtc) ?? new List<RosterSegment>();
			return segments.Where(s => s?.UserId != null && s.ShiftId.HasValue && shiftIds.Contains(s.ShiftId.Value)).Select(s => s.UserId)
				.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		}

		#endregion Crews

		#region Helpers

		internal static DateTime LocalToday(Department department, DateTime utcNow) =>
			department == null ? utcNow.Date : TimeConverterHelper.TimeConverter(utcNow, department).Date;

		private async Task InvalidateRosterAsync(int departmentId)
		{
			try
			{
				await _roster.Value.InvalidateAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts rotations: the roster cache could not be cleared.");
			}
		}

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static object PatternSnapshot(RotationPattern p) =>
			new { p.RotationPatternId, p.Name, p.CycleDays, p.Crews, p.Grid, p.PresetKey, p.Version, p.IsDeleted };

		private static object BindingSnapshot(ShiftRotation b) =>
			new { b.ShiftRotationId, b.ShiftId, b.RotationPatternId, b.Crew, b.ShiftCode, b.AnchorDate, b.GenerateDaysAhead, b.GeneratedThrough, b.PatternVersion, b.IsActive };

		private static object ExceptionSnapshot(ShiftDayException e) =>
			new { e.ShiftDayExceptionId, e.ShiftId, e.Day, e.Kind, e.MovedToDay, e.Note };

		private static object ReliefSnapshot(ReliefRule r) =>
			new { r.ReliefRuleId, r.ShiftId, r.Name, r.EveryNthTour, r.TimeOffTypeId, r.IsActive };

		private void Audit(int departmentId, string userId, AuditLogTypes type, string before, string after)
		{
			_events?.SendMessage(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = userId,
				Type = type,
				Before = before,
				After = after,
				Successful = true
			});
		}

		#endregion Helpers
	}
}
