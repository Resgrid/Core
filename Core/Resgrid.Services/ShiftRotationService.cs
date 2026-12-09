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
using Resgrid.Model.Repositories.Queries;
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
	public partial class ShiftRotationService : IShiftRotationService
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
		private readonly IUnitOfWork _unitOfWork;
		// Lazy: time off reads the roster and shifts; a relief rule with a time-off type grants its days as approved time off (§4.4).
		private readonly Lazy<ITimeOffService> _timeOff;

		public ShiftRotationService(IRotationPatternsRepository patterns, IShiftRotationsRepository rotations, IShiftDayExceptionsRepository exceptions,
			IReliefRulesRepository reliefRules, IReliefRuleMembersRepository reliefMembers, IShiftReliefDaysRepository reliefDays, IShiftsService shifts,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IPermissionsService permissions,
			IFeatureToggleService flags, IMemberLeaveService leave, Lazy<IRosterService> roster, IEventAggregator events, IUnitOfWork unitOfWork,
			Lazy<ITimeOffService> timeOff)
		{
			_timeOff = timeOff;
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
			_unitOfWork = unitOfWork;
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

			// A changed grid re-applies every bound shift; a binding still on an older version (an earlier re-apply that failed) is finished
			// on any save of the pattern, changed or not (CR039).
			var bindings = pattern.RotationPatternId > 0
				? (await _rotations.GetForPatternAsync(saved.DepartmentId, saved.RotationPatternId) ?? new List<ShiftRotation>())
					.Where(b => b.IsActive && (shapeChanged || IsPendingPatternVersion(b, saved))).ToList()
				: new List<ShiftRotation>();
			if (shapeChanged || bindings.Count > 0)
			{
				var department = await _departments.GetDepartmentByIdAsync(saved.DepartmentId, false);
				var today = LocalToday(department, now);
				if (shapeChanged)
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

				// Every bound shift follows the new grid from tomorrow (today's days and relief stay as they are, CR037): missing days come
				// in, and days it no longer works go unless someone is signed up. A crew the pattern no longer has stops generating (its days
				// stay). A failed re-apply leaves the binding on the old version, so the nightly run finishes it with removals.
				foreach (var binding in bindings)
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

						await ApplyAsync(department, shift, binding, saved, grid, true, today.AddDays(1), true, userId, now, cancellationToken);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Shifts rotations: re-applying pattern {saved.RotationPatternId} to shift {binding.ShiftId} failed; the nightly run retries it.");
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

		public async Task<RotationOutcome<RotationApplyPreview>> PreviewAsync(ShiftRotation binding, string userId, bool removeOffPatternDays = true)
		{
			var checkedBinding = await CheckBindingAsync(binding, userId);
			if (!checkedBinding.Outcome.Succeeded)
				return checkedBinding.Outcome;

			var (department, shift, pattern, grid) = checkedBinding.Context;
			var preview = await PlanAsync(department, shift, binding, grid, DateTime.UtcNow, removeOffPatternDays, null);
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

			var preview = await ApplyAsync(department, shift, row, pattern, grid, removeOffPatternDays, null, false, userId, now, cancellationToken);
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

				// The run rolls the horizon forward from tomorrow and leaves today as it is (like a pattern edit, CR037): today's days were
				// written by earlier runs or the save that bound the shift, and one a pattern edit left out stays out.
				var tomorrow = LocalToday(dept, utcNow).AddDays(1);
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
						// Additions only, except for a binding a pattern edit could not finish (still on an older version): it gets that
						// edit's removals now, after today and never a day someone signed up for (CR039).
						var applied = await ApplyAsync(dept, shift, binding, pattern, grid, IsPendingPatternVersion(binding, pattern), tomorrow, true, null, utcNow,
							cancellationToken);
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

		/// <summary>
		/// What the binding would change from <paramref name="fromLocal"/> (today, department local, when null or earlier) to its horizon. Off-pattern
		/// days (always after today) are looked up only when <paramref name="includeRemovals"/>: an additions-only run reads no sign-ups.
		/// </summary>
		private async Task<RotationApplyPreview> PlanAsync(Department department, Shift shift, ShiftRotation binding, RotationGrid grid, DateTime utcNow,
			bool includeRemovals, DateTime? fromLocal)
		{
			var today = LocalToday(department, utcNow);
			var from = fromLocal.HasValue && fromLocal.Value.Date > today ? fromLocal.Value.Date : today;
			var horizon = RotationGenerator.Horizon(binding, today);
			var existingDays = (shift.Days ?? new List<ShiftDay>()).Where(d => d != null).ToList();
			var futureMax = existingDays.Select(d => d.Day.Date).DefaultIfEmpty(horizon).Max();
			var exceptions = await _exceptions.GetForShiftAsync(shift.DepartmentId, shift.ShiftId, today, futureMax > horizon ? futureMax : horizon) ?? new List<ShiftDayException>();

			var preview = new RotationApplyPreview
			{
				GenerateThrough = horizon,
				DaysToAdd = RotationGenerator.DaysToAdd(grid, binding, from, horizon, existingDays.Select(d => d.Day), exceptions)
			};
			if (!includeRemovals)
				return preview;

			// OffPatternDays returns days after the date given: today at the earliest, the day before an effective date otherwise.
			foreach (var day in RotationGenerator.OffPatternDays(grid, binding, from > today ? from.AddDays(-1) : today, existingDays.Select(d => d.Day), exceptions))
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
		/// Adds the days the binding works from <paramref name="fromLocal"/> (today when null) to its horizon, removes (when asked) future days
		/// it no longer works that nobody signed up for, records how far it generated and writes the shift's relief days. The date write and
		/// the binding's progress commit together, so a failed write leaves the binding on its old pattern version for a retry (CR039).
		/// </summary>
		private async Task<RotationApplyPreview> ApplyAsync(Department department, Shift shift, ShiftRotation binding, RotationPattern pattern, RotationGrid grid,
			bool removeOffPatternDays, DateTime? fromLocal, bool fromWorker, string userId, DateTime utcNow, CancellationToken cancellationToken)
		{
			var preview = await InTransactionAsync(
				() => ApplyDatesAsync(department, shift, binding, pattern, grid, removeOffPatternDays, fromLocal, utcNow, cancellationToken), cancellationToken);
			await AfterDatesAsync(department, shift, binding, pattern, grid, preview, fromLocal, fromWorker, userId, utcNow, cancellationToken);
			return preview;
		}

		/// <summary>
		/// The date half of <see cref="ApplyAsync"/>: the shift's days and the binding's progress, written on the unit of work (the caller owns
		/// the transaction). The progress write lands only on the binding as it was applied (CR043).
		/// </summary>
		private async Task<RotationApplyPreview> ApplyDatesAsync(Department department, Shift shift, ShiftRotation binding, RotationPattern pattern,
			RotationGrid grid, bool removeOffPatternDays, DateTime? fromLocal, DateTime utcNow, CancellationToken cancellationToken)
		{
			var preview = await PlanAsync(department, shift, binding, grid, utcNow, removeOffPatternDays, fromLocal);
			preview.Rotation = binding;
			var remove = new HashSet<DateTime>(preview.DaysToRemove);

			if (preview.DaysToAdd.Count > 0 || remove.Count > 0)
			{
				var days = (shift.Days ?? new List<ShiftDay>()).Where(d => d != null && !remove.Contains(d.Day.Date)).ToList();
				days.AddRange(preview.DaysToAdd.Select(d => new ShiftDay { ShiftId = shift.ShiftId, Day = d }));
				await _shifts.UpdateShiftDatesAsync(shift, days, cancellationToken);
				shift.Days = days;
			}

			if (binding.ShiftRotationId > 0 && !await _rotations.UpdateGenerationProgressAsync(binding, preview.GenerateThrough, pattern.Version, cancellationToken))
				Logging.LogInfo($"Shifts rotations: shift {shift.ShiftId}'s rotation changed while it was applied; its progress was left to the newer save.");
			binding.GeneratedThrough = preview.GenerateThrough;
			binding.PatternVersion = pattern.Version;
			return preview;
		}

		/// <summary>After the dates commit: the roster cache, the DaysGenerated event and the shift's relief days.</summary>
		private async Task AfterDatesAsync(Department department, Shift shift, ShiftRotation binding, RotationPattern pattern, RotationGrid grid,
			RotationApplyPreview preview, DateTime? fromLocal, bool fromWorker, string userId, DateTime utcNow, CancellationToken cancellationToken)
		{
			if (preview.DaysToAdd.Count > 0 || preview.DaysToRemove.Count > 0)
				await InvalidateRosterAsync(shift.DepartmentId);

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

			preview.ReliefDaysWritten = await ApplyReliefAsync(department, shift, binding, grid, fromLocal, userId, utcNow, cancellationToken);
		}

		/// <summary>
		/// A binding a pattern edit could not finish: it follows an older version of its pattern (0 is a binding never applied, which has no
		/// edit to finish).
		/// </summary>
		private static bool IsPendingPatternVersion(ShiftRotation binding, RotationPattern pattern) =>
			binding != null && pattern != null && binding.PatternVersion > 0 && binding.PatternVersion < pattern.Version;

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
			var now = DateTime.UtcNow;
			row.CreatedOn = now;
			row.CreatedByUserId = userId;

			// The exception and the dates it changes commit together: a failed reconciliation leaves the exception as it was, so the
			// schedule never disagrees with a saved exception that nothing will reconcile again (CR038).
			var (savedRow, reapplied) = await InTransactionAsync(async () =>
			{
				var written = existing == null ? await _exceptions.InsertAsync(row, cancellationToken) : await _exceptions.UpdateAsync(row, cancellationToken);
				return (written, await ReapplyDatesAsync(department, shift, now, cancellationToken));
			}, cancellationToken);
			Audit(savedRow.DepartmentId, userId, AuditLogTypes.ShiftDayExceptionChanged, before, JsonConvert.SerializeObject(ExceptionSnapshot(savedRow)));

			await AfterReapplyAsync(department, shift, reapplied, userId, now, cancellationToken);
			return RotationOutcome<ShiftDayException>.Ok(savedRow);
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

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var now = DateTime.UtcNow;

			// The delete and the dates it changes commit together: once the row is gone nothing would remove a moved day's former
			// destination again (the nightly run only adds), so a failed reconciliation keeps the exception (CR038).
			var reapplied = await InTransactionAsync(async () =>
			{
				await _exceptions.DeleteAsync(row, cancellationToken);
				return await ReapplyDatesAsync(department, shift, now, cancellationToken);
			}, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.ShiftDayExceptionChanged, JsonConvert.SerializeObject(ExceptionSnapshot(row)), null);

			await AfterReapplyAsync(department, shift, reapplied, userId, now, cancellationToken);
			return RotationOutcome<bool>.Ok(true);
		}

		/// <summary>
		/// The date half of re-applying a shift after an exception changed: its future days follow the pattern again (days with sign-ups stay).
		/// Runs inside the caller's transaction; null when the shift is not on an active rotation.
		/// </summary>
		private async Task<(ShiftRotation Binding, RotationPattern Pattern, RotationGrid Grid, RotationApplyPreview Preview)?> ReapplyDatesAsync(Department department,
			Shift shift, DateTime utcNow, CancellationToken cancellationToken)
		{
			var binding = await _rotations.GetForShiftAsync(shift.DepartmentId, shift.ShiftId);
			if (binding == null || !binding.IsActive)
				return null;
			var pattern = await GetPatternAsync(shift.DepartmentId, binding.RotationPatternId);
			var grid = RotationGrid.Parse(pattern);
			if (grid == null || grid.CrewIndex(binding.Crew) < 0)
				return null;
			var preview = await ApplyDatesAsync(department, shift, binding, pattern, grid, true, null, utcNow, cancellationToken);
			return (binding, pattern, grid, preview);
		}

		private async Task AfterReapplyAsync(Department department, Shift shift,
			(ShiftRotation Binding, RotationPattern Pattern, RotationGrid Grid, RotationApplyPreview Preview)? reapplied, string userId, DateTime utcNow,
			CancellationToken cancellationToken)
		{
			if (reapplied.HasValue)
				await AfterDatesAsync(department, shift, reapplied.Value.Binding, reapplied.Value.Pattern, reapplied.Value.Grid, reapplied.Value.Preview, null, false,
					userId, utcNow, cancellationToken);
		}

		#endregion Exceptions

		#region Relief

		public async Task<List<ReliefRule>> GetReliefRulesAsync(int departmentId, int shiftId) =>
			departmentId <= 0 || shiftId <= 0 ? new List<ReliefRule>() : await _reliefRules.GetForShiftAsync(departmentId, shiftId) ?? new List<ReliefRule>();

		public async Task<ReliefRule> GetReliefRuleAsync(int departmentId, int reliefRuleId) =>
			departmentId <= 0 || reliefRuleId <= 0 ? null : await _reliefRules.GetByIdForDepartmentAsync(departmentId, reliefRuleId);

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
			int? timeOffTypeId = rule.TimeOffTypeId.HasValue && rule.TimeOffTypeId.Value > 0 ? rule.TimeOffTypeId : null;
			if (timeOffTypeId.HasValue)
			{
				var type = await _timeOff.Value.GetTypeAsync(rule.DepartmentId, timeOffTypeId.Value);
				if (type == null || type.DepartmentId != rule.DepartmentId || type.IsArchived)
					return RotationOutcome<ReliefRule>.Fail(RotationErrors.InvalidTimeOffType);
			}

			var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			// SM2 VS9: standing rows are effective-dated; members on the shift today or joining it later may be in a relief group.
			var reliefToday = LocalToday(await _departments.GetDepartmentByIdAsync(rule.DepartmentId, false), DateTime.UtcNow);
			var onShift = new HashSet<string>(Resgrid.Model.Roster.StandingRoster.OnOrAfter(shift.Personnel, reliefToday).Select(p => p.UserId),
				StringComparer.OrdinalIgnoreCase);
			foreach (var pair in memberGroups ?? new Dictionary<string, int>())
			{
				if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value == 0)
					continue;
				if (pair.Value < 1 || pair.Value > rule.EveryNthTour || !onShift.Contains(pair.Key))
					return RotationOutcome<ReliefRule>.Fail(RotationErrors.InvalidGroups);
				groups[pair.Key] = pair.Value;
			}

			var now = DateTime.UtcNow;
			ReliefRule existing = null;
			string before = null;
			var typeChanged = false;
			if (rule.ReliefRuleId > 0)
			{
				existing = await _reliefRules.GetByIdForDepartmentAsync(rule.DepartmentId, rule.ReliefRuleId);
				if (existing == null || existing.ShiftId != rule.ShiftId)
					return RotationOutcome<ReliefRule>.Fail(RotationErrors.NotFound);
				typeChanged = existing.TimeOffTypeId != timeOffTypeId;
				before = JsonConvert.SerializeObject(new { Rule = ReliefSnapshot(existing), Members = await _reliefMembers.GetForRuleAsync(rule.DepartmentId, existing.ReliefRuleId) });
			}

			// The rule, the removal of its old groups and the new set commit together: a failure part way keeps the previous rule and groups
			// for generation instead of a rule with some or none of its members (CR040). Relief days are written after the commit.
			var (saved, members) = await InTransactionAsync(async () =>
			{
				ReliefRule written;
				if (existing != null)
				{
					existing.Name = name;
					existing.EveryNthTour = rule.EveryNthTour;
					existing.TimeOffTypeId = timeOffTypeId;
					existing.IsActive = true;
					existing.UpdatedOn = now;
					written = await _reliefRules.UpdateAsync(existing, cancellationToken);
				}
				else
				{
					written = await _reliefRules.InsertAsync(new ReliefRule
					{
						DepartmentId = rule.DepartmentId,
						ShiftId = rule.ShiftId,
						Name = name,
						EveryNthTour = rule.EveryNthTour,
						TimeOffTypeId = timeOffTypeId,
						IsActive = true,
						CreatedOn = now,
						CreatedByUserId = userId
					}, cancellationToken);
				}

				await _reliefMembers.DeleteForRuleAsync(written.DepartmentId, written.ReliefRuleId, cancellationToken);
				var list = new List<ReliefRuleMember>();
				foreach (var pair in groups.OrderBy(g => g.Value).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
					list.Add(await _reliefMembers.InsertAsync(new ReliefRuleMember
					{
						DepartmentId = written.DepartmentId,
						ReliefRuleId = written.ReliefRuleId,
						UserId = pair.Key,
						ReliefGroup = pair.Value
					}, cancellationToken));
				return (written, list);
			}, cancellationToken);

			Audit(saved.DepartmentId, userId, AuditLogTypes.ReliefRuleChanged, before,
				JsonConvert.SerializeObject(new { Rule = ReliefSnapshot(saved), Members = members.Select(m => new { m.UserId, m.ReliefGroup }) }));

			var department = await _departments.GetDepartmentByIdAsync(saved.DepartmentId, false);
			// A new time-off type re-grants the rule's future days in the new form: the system cancels the days not started yet, and the apply
			// below grants them again (a day a person cancelled stays cancelled).
			if (typeChanged && department != null)
			{
				foreach (var day in (await _reliefDays.GetForRuleAsync(saved.DepartmentId, saved.ReliefRuleId, LocalToday(department, now), DateTime.MaxValue.Date) ??
				                     new List<ShiftReliefDay>()).Where(d => !d.IsCancelled))
				{
					if (ShiftTimes.ComputeUtcWindow(day.Day, shift, department).StartUtc > now)
						await CancelReliefRowAsync(day, null, cancellationToken);
				}
			}
			var pattern = await GetPatternAsync(saved.DepartmentId, binding.RotationPatternId);
			var grid = RotationGrid.Parse(pattern);
			if (grid != null)
				await ApplyReliefAsync(department, shift, binding, grid, null, userId, now, cancellationToken);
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

			// A relief day that has started is a record, like the roster around it: cancelling it would put the member back on a tour that is
			// already running or over (CR136). AlreadyCancelled reads "already cancelled or has started".
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var startUtc = department == null ? day.Day.Date : ShiftTimes.ComputeUtcWindow(day.Day, shift, department).StartUtc;
			if (startUtc <= DateTime.UtcNow)
				return RotationOutcome<bool>.Fail(RotationErrors.AlreadyCancelled);

			var before = JsonConvert.SerializeObject(day);
			await CancelReliefRowAsync(day, userId, cancellationToken);
			await InvalidateRosterAsync(departmentId);
			Audit(departmentId, userId, AuditLogTypes.ReliefRuleChanged, before, JsonConvert.SerializeObject(day));
			return RotationOutcome<bool>.Ok(true);
		}

		/// <summary>
		/// Writes the shift's relief days from <paramref name="fromLocal"/> (today when null) through <see cref="ReliefDaysAhead"/> days ahead and
		/// cancels written ones after today the rules no longer grant (a group or pattern change). A day a person cancelled stays cancelled; one
		/// the system cancelled comes back when granted again. Each grant (leave period and ledger row) commits on its own.
		/// </summary>
		private async Task<int> ApplyReliefAsync(Department department, Shift shift, ShiftRotation binding, RotationGrid grid, DateTime? fromLocal, string userId,
			DateTime utcNow, CancellationToken cancellationToken)
		{
			var written = 0;
			var cancelled = 0;
			var rules = (await _reliefRules.GetForShiftAsync(shift.DepartmentId, shift.ShiftId) ?? new List<ReliefRule>()).Where(r => r.IsActive).ToList();
			if (rules.Count == 0 || department == null)
				return 0;

			var today = LocalToday(department, utcNow);
			var from = fromLocal.HasValue && fromLocal.Value.Date > today ? fromLocal.Value.Date : today;
			var through = today.AddDays(ReliefDaysAhead);
			var exceptions = await _exceptions.GetForShiftAsync(shift.DepartmentId, shift.ShiftId, today.AddDays(-grid.CycleDays), through.AddDays(grid.CycleDays)) ?? new List<ShiftDayException>();
			bool? timeOffOn = null;
			foreach (var rule in rules)
			{
				// With a time-off type (and time off on), each day is granted as approved time off of that type, which owns the leave period;
				// otherwise it is plain relief leave.
				if (rule.TimeOffTypeId.HasValue && !timeOffOn.HasValue)
					timeOffOn = await _timeOff.Value.IsEnabledAsync(shift.DepartmentId);
				var asTimeOff = rule.TimeOffTypeId.HasValue && timeOffOn == true;
				// The ledger is read before the groups, so the wanted set is at least as new as the ledger it cancels from: a run racing a newer
				// group change (a bid pick, whose own run writes the new group's days) never cancels a day the current groups want.
				var ledger = (await _reliefDays.GetForRuleAsync(shift.DepartmentId, rule.ReliefRuleId, today, through) ?? new List<ShiftReliefDay>())
					.GroupBy(d => Key(d.UserId, d.Day)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
				var members = await _reliefMembers.GetForRuleAsync(shift.DepartmentId, rule.ReliefRuleId) ?? new List<ReliefRuleMember>();
				var wanted = ReliefCalculator.ReliefDays(grid, binding, rule, members, from, through, exceptions);
				var wantedKeys = new HashSet<string>(wanted.Select(w => Key(w.UserId, w.Day)), StringComparer.Ordinal);

				foreach (var (memberId, day) in wanted)
				{
					ledger.TryGetValue(Key(memberId, day), out var row);
					if (row != null && (!row.IsCancelled || row.CancelledByUserId != null))
						continue;

					// The off-duty period and its ledger row commit together (CR041, CR137): a failed or raced ledger write (the rule, member
					// and day are unique) rolls the period back instead of leaving an off-duty period nothing links to or cancels.
					var window = ShiftTimes.ComputeUtcWindow(day, shift, department);
					var granted = await InTransactionAsync(async () =>
					{
						var leave = asTimeOff
							? await _timeOff.Value.GrantReliefAsync(shift.DepartmentId, memberId, rule.TimeOffTypeId.Value, window.StartUtc, window.EndUtc, userId, cancellationToken)
							: await _leave.SaveReliefAsync(shift.DepartmentId, memberId, window.StartUtc, window.EndUtc, userId, cancellationToken);
						if (leave == null)
							return false;
						var requestId = asTimeOff ? leave.TimeOffRequestId : null;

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
								TimeOffRequestId = requestId,
								CreatedOn = utcNow
							}, cancellationToken);
						}
						else
						{
							row.MemberLeavePeriodId = leave.MemberLeavePeriodId;
							row.TimeOffRequestId = requestId;
							row.CancelledOn = null;
							row.CancelledByUserId = null;
							await _reliefDays.UpdateAsync(row, cancellationToken);
						}

						return true;
					}, cancellationToken);
					if (granted)
						written++;
				}

				foreach (var row in ledger.Values.Where(r => !r.IsCancelled && r.Day.Date > today && !wantedKeys.Contains(Key(r.UserId, r.Day))))
				{
					await CancelReliefRowAsync(row, null, cancellationToken);
					cancelled++;
				}

				// AppliedThrough only, and only while the rule is still on: the whole-row write would turn back on a rule a manager turned
				// off during the run (CR045).
				if (await _reliefRules.UpdateAppliedThroughAsync(shift.DepartmentId, rule.ReliefRuleId, through, cancellationToken))
					rule.AppliedThrough = through;
			}

			// A cancellation-only change (a member's group moved, a tour skipped) changes the roster too (CR123).
			if (written > 0 || cancelled > 0)
				await InvalidateRosterAsync(shift.DepartmentId);
			return written;
		}

		/// <summary>
		/// Cancels a ledger row and removes its leave period, together (a removed period behind a live row would put the member back on duty
		/// with the day still counted as relief). <paramref name="userId"/> null: the system cancelled it.
		/// </summary>
		private Task CancelReliefRowAsync(ShiftReliefDay row, string userId, CancellationToken cancellationToken) =>
			InTransactionAsync(async () =>
			{
				// A day granted as time off is cancelled through its request (which removes the leave period it owns); plain relief leave
				// is removed directly.
				if (row.TimeOffRequestId.HasValue)
					await _timeOff.Value.RevokeReliefAsync(row.DepartmentId, row.TimeOffRequestId.Value, userId, cancellationToken);
				else if (row.MemberLeavePeriodId.HasValue)
					await _leave.RemoveReliefAsync(row.DepartmentId, row.MemberLeavePeriodId.Value, cancellationToken);
				row.MemberLeavePeriodId = null;
				row.TimeOffRequestId = null;
				row.CancelledOn = DateTime.UtcNow;
				row.CancelledByUserId = userId;
				await _reliefDays.UpdateAsync(row, cancellationToken);
				return true;
			}, cancellationToken);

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

				// The effective schedule, like OnDutyNow: the pattern after skip, holiday and move exceptions (CR125). Two cycles find the next
				// tour when the crew's next one is skipped.
				var scheduleEnd = today.AddDays(Math.Max(1, grid.CycleDays) * 2);
				var exceptions = await _exceptions.GetForShiftAsync(departmentId, shift.ShiftId, today, scheduleEnd) ?? new List<ShiftDayException>();
				var schedule = RotationGenerator.ExpectedDays(grid, binding, today, scheduleEnd, exceptions);

				crews.Add(new CrewSummary
				{
					Crew = binding.Crew,
					ShiftId = shift.ShiftId,
					ShiftName = shift.Name,
					RotationPatternId = pattern.RotationPatternId,
					PatternName = pattern.Name,
					WorksToday = schedule.Contains(today),
					OnDutyNow = (shift.Days ?? new List<ShiftDay>()).Any(d => d?.StartsOnUtc != null && d.EndsOnUtc != null && d.StartsOnUtc <= atUtc && d.EndsOnUtc > atUtc),
					NextWorkDay = schedule.Cast<DateTime?>().FirstOrDefault(),
					MemberUserIds = Resgrid.Model.Roster.StandingRoster.On(shift.Personnel, today).Select(p => p.UserId)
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

		/// <summary>
		/// Runs <paramref name="work"/> in one transaction on the scope's unit of work. When a transaction is already open (an outer write of
		/// this service) the work joins it and the outer owner commits or rolls back.
		/// </summary>
		private async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
		{
			var owns = _unitOfWork.Transaction == null;
			if (owns)
				await _unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				var result = await work();
				if (owns)
					_unitOfWork.CommitChanges();
				return result;
			}
			catch
			{
				if (owns)
					_unitOfWork.DiscardChanges();
				throw;
			}
		}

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
