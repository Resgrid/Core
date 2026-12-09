using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using Npgsql;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM3 positions and the role coverage hierarchy (shifts plan SM3). The seat fill is computed on read from the roster resolver's day
	/// (who is on duty, by group) and the members' roles; nothing about who sits where is stored.
	/// </summary>
	public class ShiftPositionsService : IShiftPositionsService
	{
		/// <summary>Off-duty members whose certifications are read per seat when suggestions are asked for (route order; the rest show a warning).</summary>
		public const int SuggestionQualificationReads = 15;

		private readonly IShiftPositionsRepository _positions;
		private readonly IPersonnelRoleCoveragesRepository _coverages;
		private readonly IShiftSeatOverridesRepository _overrides;
		private readonly IShiftRotationService _rotations;
		private readonly IShiftsService _shifts;
		private readonly IPersonnelRolesService _roles;
		private readonly IUnitsService _units;
		private readonly Lazy<IRosterService> _roster;
		private readonly Lazy<ICertificationService> _certifications;
		private readonly IEventAggregator _events;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IMemberLeaveService _leave;
		private readonly Lazy<IMemberAvailabilityService> _availability;
		private readonly IWorkforceRowRepository _workforceRows;

		public ShiftPositionsService(IShiftPositionsRepository positions, IPersonnelRoleCoveragesRepository coverages, IShiftSeatOverridesRepository overrides,
			IShiftRotationService rotations, IShiftsService shifts, IPersonnelRolesService roles, IUnitsService units, Lazy<IRosterService> roster,
			Lazy<ICertificationService> certifications, IEventAggregator events, IDepartmentsService departments, IDepartmentGroupsService groups,
			IMemberLeaveService leave, Lazy<IMemberAvailabilityService> availability, IWorkforceRowRepository workforceRows = null)
		{
			_workforceRows = workforceRows;
			_positions = positions;
			_coverages = coverages;
			_overrides = overrides;
			_departments = departments;
			_groups = groups;
			_leave = leave;
			_availability = availability;
			_rotations = rotations;
			_shifts = shifts;
			_roles = roles;
			_units = units;
			_roster = roster;
			_certifications = certifications;
			_events = events;
		}

		public async Task<List<ShiftPosition>> GetPositionsAsync(int departmentId, int shiftId) =>
			departmentId <= 0 || shiftId <= 0 ? new List<ShiftPosition>() : await _positions.GetForShiftAsync(departmentId, shiftId) ?? new List<ShiftPosition>();

		public async Task<RotationOutcome<ShiftPosition>> SavePositionAsync(ShiftPosition position, string userId, CancellationToken cancellationToken = default)
		{
			if (position == null)
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.NotFound);
			var access = await _rotations.GetAccessAsync(position.DepartmentId, userId);
			if (!access.Enabled)
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.Disabled);
			var shift = await _shifts.GetShiftByIdAsync(position.ShiftId);
			if (shift == null || shift.DepartmentId != position.DepartmentId)
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift((shift.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId)))
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.NotAllowed);

			var name = (position.Name ?? string.Empty).Trim();
			if (name.Length == 0 || name.Length > ShiftPosition.MaxNameLength)
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.InvalidName);
			// Insert only: an edit keeps the key the seat was added with (M0464 holds one live seat per department, shift and key).
			var presetKey = string.IsNullOrWhiteSpace(position.PresetKey) ? null : position.PresetKey.Trim().ToLowerInvariant();
			if (presetKey != null && presetKey.Length > ShiftPosition.MaxPresetKeyLength)
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.InvalidRule);
			if (position.MinimumCount < 0 || position.MinimumCount > ShiftPosition.MaxMinimumCount || !Enum.IsDefined(typeof(SeatQualificationModes), position.QualificationMode))
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.InvalidRule);
			if (position.ActiveFromMinute.HasValue != position.ActiveToMinute.HasValue || Outside(position.ActiveFromMinute) || Outside(position.ActiveToMinute) ||
			    (position.ActiveFromMinute.HasValue && position.ActiveFromMinute == position.ActiveToMinute))
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.InvalidRule);
			if (position.DepartmentGroupId.HasValue && !(shift.Groups ?? new List<ShiftGroup>()).Any(g => g.DepartmentGroupId == position.DepartmentGroupId))
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.InvalidGroups);
			if (position.RequiredRoleId.HasValue &&
			    !(await _roles.GetRolesForDepartmentAsync(position.DepartmentId) ?? new List<PersonnelRole>()).Any(r => r.PersonnelRoleId == position.RequiredRoleId))
				return RotationOutcome<ShiftPosition>.Fail(RotationErrors.InvalidRule);
			if (position.UnitId.HasValue)
			{
				var unit = await _units.GetUnitByIdAsync(position.UnitId.Value);
				if (unit == null || unit.DepartmentId != position.DepartmentId)
					return RotationOutcome<ShiftPosition>.Fail(RotationErrors.InvalidRule);
			}

			var now = DateTime.UtcNow;
			ShiftPosition saved;
			string before = null;
			var modeChanged = false;
			if (position.ShiftPositionId > 0)
			{
				var existing = await _positions.GetByIdForDepartmentAsync(position.DepartmentId, position.ShiftPositionId);
				if (existing == null || existing.IsDeleted || existing.ShiftId != position.ShiftId)
					return RotationOutcome<ShiftPosition>.Fail(RotationErrors.NotFound);
				before = JsonConvert.SerializeObject(Snapshot(existing));
				modeChanged = existing.QualificationMode != position.QualificationMode;
				Copy(position, existing, name);
				existing.UpdatedOn = now;
				saved = await _positions.UpdateAsync(existing, cancellationToken);
			}
			else
			{
				var row = new ShiftPosition
				{
					DepartmentId = position.DepartmentId, ShiftId = position.ShiftId, PresetKey = presetKey, CreatedOn = now, CreatedByUserId = userId
				};
				Copy(position, row, name);
				// A second live seat with the same preset key throws the store's unique violation; the pack that set the key reads it as "exists".
				saved = await _positions.InsertAsync(row, cancellationToken);
			}

			Audit(saved.DepartmentId, userId, AuditLogTypes.ShiftPositionChanged, before, JsonConvert.SerializeObject(Snapshot(saved)));
			if (modeChanged)
				Audit(saved.DepartmentId, userId, AuditLogTypes.SeatQualificationModeChanged, before, JsonConvert.SerializeObject(Snapshot(saved)));
			return RotationOutcome<ShiftPosition>.Ok(saved);
		}

		public async Task<RotationOutcome<bool>> DeletePositionAsync(int departmentId, int shiftPositionId, string userId, CancellationToken cancellationToken = default)
		{
			var row = departmentId <= 0 ? null : await _positions.GetByIdForDepartmentAsync(departmentId, shiftPositionId);
			if (row == null || row.IsDeleted)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			var access = await _rotations.GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return RotationOutcome<bool>.Fail(RotationErrors.Disabled);
			var shift = await _shifts.GetShiftByIdAsync(row.ShiftId);
			if (shift == null || !access.CanManageShift((shift.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId)))
				return RotationOutcome<bool>.Fail(RotationErrors.NotAllowed);

			var before = JsonConvert.SerializeObject(Snapshot(row));
			row.IsDeleted = true;
			row.UpdatedOn = DateTime.UtcNow;
			await _positions.UpdateAsync(row, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.ShiftPositionChanged, before, null);
			return RotationOutcome<bool>.Ok(true);
		}

		public async Task<List<PersonnelRoleCoverage>> GetCoveragesAsync(int departmentId) =>
			departmentId <= 0 ? new List<PersonnelRoleCoverage>() : await _coverages.GetForDepartmentAsync(departmentId) ?? new List<PersonnelRoleCoverage>();

		public async Task<RotationOutcome<PersonnelRoleCoverage>> SaveCoverageAsync(PersonnelRoleCoverage coverage, string userId, CancellationToken cancellationToken = default)
		{
			if (coverage == null)
				return RotationOutcome<PersonnelRoleCoverage>.Fail(RotationErrors.NotFound);
			var access = await _rotations.GetAccessAsync(coverage.DepartmentId, userId);
			if (!access.Enabled)
				return RotationOutcome<PersonnelRoleCoverage>.Fail(RotationErrors.Disabled);
			if (!access.CanManageDepartment)
				return RotationOutcome<PersonnelRoleCoverage>.Fail(RotationErrors.NotAllowed);
			var roleIds = new HashSet<int>((await _roles.GetRolesForDepartmentAsync(coverage.DepartmentId) ?? new List<PersonnelRole>()).Select(r => r.PersonnelRoleId));
			if (coverage.RoleId == coverage.CoversRoleId || !roleIds.Contains(coverage.RoleId) || !roleIds.Contains(coverage.CoversRoleId))
				return RotationOutcome<PersonnelRoleCoverage>.Fail(RotationErrors.InvalidRule);
			var payCode = string.IsNullOrWhiteSpace(coverage.PayCode) ? null : coverage.PayCode.Trim();
			if (payCode != null && payCode.Length > PersonnelRoleCoverage.MaxPayCodeLength)
				return RotationOutcome<PersonnelRoleCoverage>.Fail(RotationErrors.InvalidCode);

			var all = await GetCoveragesAsync(coverage.DepartmentId);
			var existing = all.FirstOrDefault(c => c.PersonnelRoleCoverageId == coverage.PersonnelRoleCoverageId && coverage.PersonnelRoleCoverageId > 0)
			               ?? all.FirstOrDefault(c => c.RoleId == coverage.RoleId && c.CoversRoleId == coverage.CoversRoleId);
			// An edit that moves a row onto a pair another row already holds is refused (the unique department + role + covered role index).
			if (existing != null && all.Any(c => c.PersonnelRoleCoverageId != existing.PersonnelRoleCoverageId && c.RoleId == coverage.RoleId &&
			                                     c.CoversRoleId == coverage.CoversRoleId))
				return RotationOutcome<PersonnelRoleCoverage>.Fail(RotationErrors.InvalidRule);
			var before = existing == null ? null : JsonConvert.SerializeObject(existing);
			var row = existing ?? new PersonnelRoleCoverage { DepartmentId = coverage.DepartmentId, CreatedOn = DateTime.UtcNow, CreatedByUserId = userId };
			row.RoleId = coverage.RoleId;
			row.CoversRoleId = coverage.CoversRoleId;
			row.IsActing = coverage.IsActing;
			row.PayCode = coverage.IsActing ? payCode : null;
			try
			{
				row = existing == null ? await _coverages.InsertAsync(row, cancellationToken) : await _coverages.UpdateAsync(row, cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// Another save took the pair between the read and the write (UX_PersonnelRoleCoverages_Dept_Role_Covers).
				return RotationOutcome<PersonnelRoleCoverage>.Fail(RotationErrors.InvalidRule);
			}
			Audit(row.DepartmentId, userId, AuditLogTypes.RoleCoverageChanged, before, JsonConvert.SerializeObject(row));
			return RotationOutcome<PersonnelRoleCoverage>.Ok(row);
		}

		public async Task<RotationOutcome<bool>> DeleteCoverageAsync(int departmentId, int personnelRoleCoverageId, string userId, CancellationToken cancellationToken = default)
		{
			var row = departmentId <= 0 ? null : await _coverages.GetByIdForDepartmentAsync(departmentId, personnelRoleCoverageId);
			if (row == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			var access = await _rotations.GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return RotationOutcome<bool>.Fail(RotationErrors.Disabled);
			if (!access.CanManageDepartment)
				return RotationOutcome<bool>.Fail(RotationErrors.NotAllowed);

			await _coverages.DeleteAsync(row, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.RoleCoverageChanged, JsonConvert.SerializeObject(row), null);
			return RotationOutcome<bool>.Ok(true);
		}

		public async Task<ShiftDayPositions> EvaluateDayAsync(int departmentId, int shiftDayId, DateTime? atUtc = null, bool includeSuggestions = false)
		{
			if (departmentId <= 0 || shiftDayId <= 0 || !await _rotations.IsEnabledAsync(departmentId))
				return null;

			var schedule = await _roster.Value.GetScheduleForDayAsync(shiftDayId);
			if (schedule?.Shift == null || schedule.Shift.DepartmentId != departmentId)
				return null;

			var positions = await GetPositionsAsync(departmentId, schedule.Shift.ShiftId);
			if (positions.Count == 0) return EmptyDay(schedule, shiftDayId);
			return await EvaluateScheduleAsync(departmentId, schedule, shiftDayId, positions,
				RoleIndex(await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId)),
				await _roster.Value.GetPolicyAsync(departmentId) ?? new ShiftRosterPolicy(), await GetCoveragesAsync(departmentId),
				await _overrides.GetForDayAsync(departmentId, shiftDayId) ?? new List<ShiftSeatOverride>(),
				await ReadHoldersAsync(departmentId, new[] { schedule.Shift.ShiftId }), atUtc, includeSuggestions);
		}

		private static ShiftDayPositions EmptyDay(ShiftDaySchedule schedule, int dayId) => new ShiftDayPositions
		{
			ShiftId = schedule.Shift.ShiftId, ShiftDayId = dayId, StartsOnUtc = schedule.StartsOnUtc, EndsOnUtc = schedule.EndsOnUtc
		};

		public async Task<Dictionary<int, ShiftDayPositions>> EvaluateRangeAsync(int departmentId, IReadOnlyCollection<ShiftDaySchedule> schedules, ShiftRosterPolicy policy, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || schedules.Any(s => s?.Day == null || s.Shift?.DepartmentId != departmentId)
				|| !await _rotations.IsEnabledAsync(departmentId)) return null;

			var days = schedules.ToDictionary(s => s.Day.ShiftDayId, s => EmptyDay(s, s.Day.ShiftDayId));
			var positions = (await _positions.GetForShiftsAsync(departmentId, schedules.Select(s => s.Shift.ShiftId).Distinct().ToArray()))
				.ToLookup(p => p.ShiftId);
			var staffed = schedules.Where(s => positions.Contains(s.Shift.ShiftId)).ToList();
			if (staffed.Count == 0) return days;

			var roles = RoleIndex(await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId));
			policy ??= await _roster.Value.GetPolicyAsync(departmentId) ?? new ShiftRosterPolicy();
			var coverages = await GetCoveragesAsync(departmentId);
			var overrides = (await _overrides.GetForDaysAsync(departmentId, staffed.Select(s => s.Day.ShiftDayId).ToArray())).ToLookup(o => o.ShiftDayId);
			var holders = await ReadHoldersAsync(departmentId, positions.Select(g => g.Key).ToArray());
			foreach (var schedule in staffed)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var id = schedule.Day.ShiftDayId;
				days[id] = await EvaluateScheduleAsync(departmentId, schedule, id, positions[schedule.Shift.ShiftId].ToList(),
					roles, policy, coverages, overrides[id].ToList(), holders, null, false);
			}
			return days;
		}

		private async Task<ShiftDayPositions> EvaluateScheduleAsync(int departmentId, ShiftDaySchedule schedule, int shiftDayId,
			List<ShiftPosition> positions, Dictionary<string, List<int>> rolesByUser, ShiftRosterPolicy policy,
			List<PersonnelRoleCoverage> coverages, List<ShiftSeatOverride> overrides, ILookup<int, WorkforcePositionHolder> holders,
			DateTime? atUtc, bool includeSuggestions)
		{
			var result = EmptyDay(schedule, shiftDayId);
			List<SeatCandidate> candidates;
			if (atUtc.HasValue && schedule.StartsOnUtc != default && atUtc.Value >= schedule.StartsOnUtc && atUtc.Value < schedule.EndsOnUtc)
			{
				// A moment of the day: who is on duty then, from the resolved segments (partial days, holdovers and early relief applied, leave
				// checked at that moment), not the whole-day roster.
				var moment = DateTime.SpecifyKind(atUtc.Value, DateTimeKind.Utc);
				var window = await _roster.Value.ResolveAsync(departmentId, moment, moment.AddMinutes(1),
					new RosterResolveOptions { ShiftId = schedule.Shift.ShiftId, NowUtc = moment });
				candidates = (window?.Segments ?? new List<RosterSegment>())
					.Where(s => s != null && s.ShiftDayId == shiftDayId && !string.IsNullOrWhiteSpace(s.UserId) && s.IsOnDuty && s.Covers(moment))
					.OrderBy(s => s.StartsOnUtc).ThenBy(s => s.GroupId ?? 0)
					.Select(s => new SeatCandidate { UserId = s.UserId, GroupId = s.GroupId, RoleIds = RolesOf(rolesByUser, s.UserId) })
					.ToList();
			}
			else
			{
				candidates = (schedule.Roster ?? new List<ShiftDayRosterEntry>()).Where(r => r != null && r.IsOnDuty() && (!atUtc.HasValue || r.Covers(atUtc.Value))).Select(r => new SeatCandidate
				{
					UserId = r.UserId,
					GroupId = r.DepartmentGroupId,
					RoleIds = RolesOf(rolesByUser, r.UserId)
				}).ToList();
			}

			// The department's roster certification checks (Roster Settings, SM1) bound every seat: Off skips the reads (every member qualifies),
			// Block makes every seat Block whatever the position says, Warn leaves each position's own mode.
			if (policy.Qualification == RosterQualificationModes.Block)
				positions = positions.Select(AsBlock).ToList();

			var day = schedule.StartsOnUtc == default ? DateTime.UtcNow : schedule.StartsOnUtc;
			var cache = new Dictionary<string, SeatQualification>(StringComparer.OrdinalIgnoreCase);
			// Qualification is read once per member and role before the pure evaluator runs.
			foreach (var position in positions.Where(p => p.RequiredRoleId.HasValue && policy.Qualification != RosterQualificationModes.Off))
				foreach (var candidate in candidates)
					foreach (var roleId in candidate.RoleIds.Append(position.RequiredRoleId.Value).Distinct())
					{
						var key = candidate.UserId + "|" + roleId;
						if (!cache.ContainsKey(key))
							cache[key] = await QualificationAsync(departmentId, roleId, candidate.UserId, day);
					}

			var at = atUtc ?? schedule.StartsOnUtc;
			int? minute = null;
			if (schedule.StartsOnUtc != default && at >= schedule.StartsOnUtc)
				minute = (int)((at - schedule.StartsOnUtc).TotalMinutes % 1440);

			result.SeatHoldersUnavailable = holders == null;
			var effective = holders == null || schedule.Day == null ? new List<(int, string)>()
				: holders[schedule.Shift.ShiftId].Where(h => h.IsEffectiveOn(schedule.Day.Day.Date)).Select(h => (h.ShiftPositionId, h.UserId)).ToList();
			result.Positions = ShiftPositionEvaluator.Evaluate(positions, candidates, coverages,
				(userId, roleId) => cache.TryGetValue(userId + "|" + roleId, out var q) ? q : SeatQualification.Qualified, minute, overrides, effective);
			result.RequiredShortfall = ShiftPositionEvaluator.RequiredShortfall(result.Positions);

			if (includeSuggestions && result.Positions.Any(f => f.Active && f.Shortfall > 0))
				await SuggestAsync(departmentId, schedule, result, candidates, coverages, policy, cache, day);
			return result;
		}

		internal const int SeatHolderPage = 5000;

		// Read each shift's standing holders once. Apply effective dates separately for each day.
		private async Task<ILookup<int, WorkforcePositionHolder>> ReadHoldersAsync(int departmentId, int[] shiftIds)
		{
			var rows = new List<WorkforcePositionHolder>();
			if (_workforceRows == null) return rows.ToLookup(h => h.ShiftId);
			try
			{
				var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var chunk in shiftIds.Chunk(1000))
				{
					for (var skip = 0; ; skip += SeatHolderPage)
					{
						var page = await _workforceRows.ListAsync<WorkforcePositionHolder>(departmentId, new { ShiftId = chunk }, skip, SeatHolderPage)
							?? new List<WorkforcePositionHolder>();
						rows.AddRange(page.Where(h => h != null && (h.Id == null || seen.Add(h.Id))));
						if (page.Count < SeatHolderPage) break;
					}
				}
				return rows.ToLookup(h => h.ShiftId);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shift positions: the standing seat holders could not be read; seats are filled without them.");
				return null;
			}
		}

		/// <summary>
		/// Move-up and backfill suggestions (§4.5) for the day's short seats. Off duty means an active member who is not on this day, not on
		/// off-duty leave over the day, not rostered anywhere over it and not marked Unavailable; stand-by members (Available for the whole
		/// day) come first. Certifications are read for the first <see cref="SuggestionQualificationReads"/> eligible members per relevant seat.
		/// A read that fails leaves the suggestions out (the seats still show).
		/// </summary>
		private async Task SuggestAsync(int departmentId, ShiftDaySchedule schedule, ShiftDayPositions result, List<SeatCandidate> candidates,
			List<PersonnelRoleCoverage> coverages, ShiftRosterPolicy policy, Dictionary<string, SeatQualification> cache, DateTime day)
		{
			try
			{
				var starts = schedule.StartsOnUtc == default ? DateTime.UtcNow : schedule.StartsOnUtc;
				var ends = schedule.EndsOnUtc > starts ? schedule.EndsOnUtc : starts.AddHours(24);
				var present = new HashSet<string>(candidates.Select(c => c.UserId), StringComparer.OrdinalIgnoreCase);
				var away = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var period in await _leave.GetOffDutyOverlappingAsync(departmentId, starts, ends) ?? new List<MemberLeavePeriod>())
					if (!string.IsNullOrWhiteSpace(period?.UserId))
						away.Add(period.UserId);
				var window = await _roster.Value.ResolveAsync(departmentId, starts, ends, new RosterResolveOptions { NowUtc = DateTime.UtcNow });
				foreach (var segment in window?.Segments ?? new List<RosterSegment>())
					if (segment != null && segment.IsOnDuty && !string.IsNullOrWhiteSpace(segment.UserId) && segment.Overlaps(starts, ends))
						away.Add(segment.UserId);
				var standBy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				if (await _availability.Value.IsEnabledAsync(departmentId))
				{
					foreach (var w in await _availability.Value.GetWindowsAsync(departmentId, starts, ends) ?? new List<AvailabilityWindow>())
						if (w != null && w.Kind == (int)MemberAvailabilityKinds.Unavailable && w.StartsOnUtc < ends && w.EndsOnUtc > starts && !string.IsNullOrWhiteSpace(w.UserId))
							away.Add(w.UserId);
					foreach (var w in await _availability.Value.GetAvailableForAsync(departmentId, starts, ends) ?? new List<AvailabilityWindow>())
						if (!string.IsNullOrWhiteSpace(w?.UserId))
							standBy.Add(w.UserId);
				}

				var rolesByUser = RoleIndex(await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId));
				var groupOf = new Dictionary<string, int>(await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>(),
					StringComparer.OrdinalIgnoreCase);
				var offDuty = (await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>())
					.Where(u => !string.IsNullOrWhiteSpace(u) && !present.Contains(u) && !away.Contains(u))
					.Select(u => new SeatCandidate { UserId = u, GroupId = groupOf.TryGetValue(u, out var g) ? g : (int?)null, RoleIds = RolesOf(rolesByUser, u) })
					.ToList();

				// Certifications for the off-duty members the suggestions can reach: the short seats, and the seats a move-up would leave.
				if (policy.Qualification != RosterQualificationModes.Off)
				{
					var shortSeats = result.Positions.Where(f => f.Active && f.Shortfall > 0).Select(f => f.Position).ToList();
					var byUser = candidates.ToDictionary(c => c.UserId, StringComparer.OrdinalIgnoreCase);
					var relevant = new List<ShiftPosition>(shortSeats);
					foreach (var fill in result.Positions.Where(f => f.Active && !shortSeats.Contains(f.Position)))
						if (fill.Seats.Any(seat => byUser.TryGetValue(seat.UserId, out var person) &&
						                           shortSeats.Any(p => ShiftPositionEvaluator.ViaRole(p, person, coverages).HasValue)))
							relevant.Add(fill.Position);
					foreach (var position in relevant.Where(p => p.RequiredRoleId.HasValue))
						foreach (var userId in ShiftPositionEvaluator.Eligible(position, offDuty, coverages).Take(SuggestionQualificationReads))
						{
							var person = offDuty.First(o => string.Equals(o.UserId, userId, StringComparison.OrdinalIgnoreCase));
							var via = ShiftPositionEvaluator.ViaRole(position, person, coverages) ?? position.RequiredRoleId.Value;
							var key = userId + "|" + via;
							if (!cache.ContainsKey(key))
								cache[key] = await QualificationAsync(departmentId, via, userId, day);
						}
				}

				ShiftPositionEvaluator.Suggest(result.Positions, candidates, offDuty, coverages,
					(userId, roleId) => policy.Qualification == RosterQualificationModes.Off ? SeatQualification.Qualified
						: cache.TryGetValue(userId + "|" + roleId, out var q) ? q : SeatQualification.Warning,
					standBy);
				result.HasSuggestions = true;
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts positions: seat suggestions could not be worked out.");
			}
		}

		public async Task<RotationOutcome<ShiftSeatOverride>> OverrideSeatAsync(int departmentId, int shiftDayId, int shiftPositionId, string memberUserId,
			string userId, string ipAddress = null, string userAgent = null, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || shiftDayId <= 0 || shiftPositionId <= 0 || string.IsNullOrWhiteSpace(memberUserId))
				return RotationOutcome<ShiftSeatOverride>.Fail(RotationErrors.NotFound);
			var access = await _rotations.GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return RotationOutcome<ShiftSeatOverride>.Fail(RotationErrors.Disabled);
			var day = await _shifts.GetShiftDayByIdAsync(shiftDayId);
			var shift = day == null ? null : await _shifts.GetShiftByIdAsync(day.ShiftId);
			if (shift == null || shift.DepartmentId != departmentId)
				return RotationOutcome<ShiftSeatOverride>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift((shift.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId)))
				return RotationOutcome<ShiftSeatOverride>.Fail(RotationErrors.NotAllowed);
			var position = (await GetPositionsAsync(departmentId, shift.ShiftId)).FirstOrDefault(p => p.ShiftPositionId == shiftPositionId);
			if (position == null)
				return RotationOutcome<ShiftSeatOverride>.Fail(RotationErrors.NotFound);

			// Only a member the seat keeps out on the day: on the day's roster, able to sit through their roles, Block in force and a qualification
			// that is not current. Anyone else needs no override.
			var schedule = await _roster.Value.GetScheduleForDayAsync(shiftDayId);
			var entry = (schedule?.Roster ?? new List<ShiftDayRosterEntry>())
				.FirstOrDefault(r => r != null && r.IsOnDuty() && string.Equals(r.UserId, memberUserId, StringComparison.OrdinalIgnoreCase));
			if (entry == null)
				return RotationOutcome<ShiftSeatOverride>.Fail(RotationErrors.NotFound);
			var policy = await _roster.Value.GetPolicyAsync(departmentId) ?? new ShiftRosterPolicy();
			var block = policy.Qualification == RosterQualificationModes.Block ||
			            (policy.Qualification != RosterQualificationModes.Off && position.QualificationMode == (int)SeatQualificationModes.Block);
			var person = new SeatCandidate
			{
				UserId = entry.UserId, GroupId = entry.DepartmentGroupId,
				RoleIds = RolesOf(RoleIndex(await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId)), entry.UserId)
			};
			var coverages = await GetCoveragesAsync(departmentId);
			var via = ShiftPositionEvaluator.ViaRole(position, person, coverages);
			if (!via.HasValue || !position.RequiredRoleId.HasValue)
				return RotationOutcome<ShiftSeatOverride>.Fail(RotationErrors.NotBlocked);
			var onDate = schedule.StartsOnUtc == default ? DateTime.UtcNow : schedule.StartsOnUtc;
			if (!block || await QualificationAsync(departmentId, via.Value, entry.UserId, onDate) != SeatQualification.Unqualified)
				return RotationOutcome<ShiftSeatOverride>.Fail(RotationErrors.NotBlocked);

			var existing = (await _overrides.GetForDayAsync(departmentId, shiftDayId) ?? new List<ShiftSeatOverride>())
				.FirstOrDefault(o => o.ShiftPositionId == shiftPositionId && string.Equals(o.UserId, entry.UserId, StringComparison.OrdinalIgnoreCase));
			if (existing != null)
				return RotationOutcome<ShiftSeatOverride>.Ok(existing);

			ShiftSeatOverride saved;
			try
			{
				saved = await _overrides.InsertAsync(new ShiftSeatOverride
				{
					DepartmentId = departmentId, ShiftDayId = shiftDayId, ShiftPositionId = shiftPositionId, UserId = entry.UserId,
					CreatedOn = DateTime.UtcNow, CreatedByUserId = userId
				}, cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// Another supervisor overrode the same seat between the read and the write.
				saved = (await _overrides.GetForDayAsync(departmentId, shiftDayId) ?? new List<ShiftSeatOverride>())
					.FirstOrDefault(o => o.ShiftPositionId == shiftPositionId && string.Equals(o.UserId, entry.UserId, StringComparison.OrdinalIgnoreCase));
				if (saved == null)
					throw;
				return RotationOutcome<ShiftSeatOverride>.Ok(saved);
			}

			AuditOverride(departmentId, userId, null, saved, ipAddress, userAgent);
			return RotationOutcome<ShiftSeatOverride>.Ok(saved);
		}

		public async Task<RotationOutcome<bool>> RemoveSeatOverrideAsync(int departmentId, int shiftSeatOverrideId, string userId, string ipAddress = null,
			string userAgent = null, CancellationToken cancellationToken = default)
		{
			var row = departmentId <= 0 ? null : await _overrides.GetByIdForDepartmentAsync(departmentId, shiftSeatOverrideId);
			if (row == null)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			var access = await _rotations.GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return RotationOutcome<bool>.Fail(RotationErrors.Disabled);
			var day = await _shifts.GetShiftDayByIdAsync(row.ShiftDayId);
			var shift = day == null ? null : await _shifts.GetShiftByIdAsync(day.ShiftId);
			if (shift == null || shift.DepartmentId != departmentId)
				return RotationOutcome<bool>.Fail(RotationErrors.NotFound);
			if (!access.CanManageShift((shift.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId)))
				return RotationOutcome<bool>.Fail(RotationErrors.NotAllowed);

			await _overrides.DeleteAsync(row, cancellationToken);
			AuditOverride(departmentId, userId, row, null, ipAddress, userAgent);
			return RotationOutcome<bool>.Ok(true);
		}

		private void AuditOverride(int departmentId, string userId, ShiftSeatOverride before, ShiftSeatOverride after, string ipAddress, string userAgent)
		{
			static string Snap(ShiftSeatOverride o) => o == null ? null
				: JsonConvert.SerializeObject(new { o.ShiftSeatOverrideId, o.ShiftDayId, o.ShiftPositionId, o.UserId, o.CreatedOn, o.CreatedByUserId });
			_events?.SendMessage(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = userId,
				Type = AuditLogTypes.SeatQualificationOverridden,
				Before = Snap(before),
				After = Snap(after),
				Successful = true,
				TargetUserId = (after ?? before)?.UserId,
				IpAddress = ipAddress,
				UserAgent = userAgent,
				ServerName = Environment.MachineName
			});
		}

		/// <summary>A copy of the position with its seats in Block mode (the stored row is never changed).</summary>
		internal static ShiftPosition AsBlock(ShiftPosition position)
		{
			if (position == null || position.QualificationMode == (int)SeatQualificationModes.Block)
				return position;
			return new ShiftPosition
			{
				ShiftPositionId = position.ShiftPositionId, DepartmentId = position.DepartmentId, ShiftId = position.ShiftId,
				DepartmentGroupId = position.DepartmentGroupId, Name = position.Name, RequiredRoleId = position.RequiredRoleId, UnitId = position.UnitId,
				MinimumCount = position.MinimumCount, IsRequired = position.IsRequired, QualificationMode = (int)SeatQualificationModes.Block,
				ActiveFromMinute = position.ActiveFromMinute, ActiveToMinute = position.ActiveToMinute, SortOrder = position.SortOrder,
				IsDeleted = position.IsDeleted, CreatedOn = position.CreatedOn, CreatedByUserId = position.CreatedByUserId, UpdatedOn = position.UpdatedOn
			};
		}

		private async Task<SeatQualification> QualificationAsync(int departmentId, int roleId, string userId, DateTime onDate)
		{
			try
			{
				var evaluation = await _certifications.Value.EvaluateUserForRoleAsync(departmentId, roleId, userId, onDate);
				if (evaluation == null || (evaluation.Qualified && (evaluation.Violations == null || evaluation.Violations.Count == 0)))
					return SeatQualification.Qualified;
				return evaluation.Qualified || evaluation.WarningsOnly ? SeatQualification.Warning : SeatQualification.Unqualified;
			}
			catch (Exception ex)
			{
				// A certification read that fails never blocks a seat; the seat shows a warning instead.
				Logging.LogException(ex, "Shifts positions: a seat qualification could not be read.");
				return SeatQualification.Warning;
			}
		}

		/// <summary>Each member's role ids, keyed case-insensitively; the first of two keys that differ only in case wins.</summary>
		public static Dictionary<string, List<int>> RoleIndex(Dictionary<string, List<PersonnelRole>> rolesByUser)
		{
			var index = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
			foreach (var pair in rolesByUser ?? new Dictionary<string, List<PersonnelRole>>())
				if (pair.Key != null)
					index.TryAdd(pair.Key, (pair.Value ?? new List<PersonnelRole>()).Where(r => r != null).Select(r => r.PersonnelRoleId).Distinct().ToList());
			return index;
		}

		private static List<int> RolesOf(Dictionary<string, List<int>> index, string userId) =>
			userId != null && index.TryGetValue(userId, out var ids) ? ids.ToList() : new List<int>();

		private static bool IsUniqueViolation(Exception ex)
		{
			for (var current = ex; current != null; current = current.InnerException)
			{
				if (current is PostgresException postgres)
					return postgres.SqlState == "23505";
				if (current is SqlException sql)
					return sql.Number == 2601 || sql.Number == 2627;
			}

			return false;
		}

		private static bool Outside(int? minute) => minute.HasValue && (minute < 0 || minute > 1439);

		private static void Copy(ShiftPosition from, ShiftPosition to, string name)
		{
			to.Name = name;
			to.DepartmentGroupId = from.DepartmentGroupId;
			to.RequiredRoleId = from.RequiredRoleId;
			to.UnitId = from.UnitId;
			to.MinimumCount = from.MinimumCount;
			to.IsRequired = from.IsRequired;
			to.QualificationMode = from.QualificationMode;
			to.ActiveFromMinute = from.ActiveFromMinute;
			to.ActiveToMinute = from.ActiveToMinute;
			to.SortOrder = from.SortOrder;
		}

		private static object Snapshot(ShiftPosition p) => new
		{
			p.ShiftPositionId, p.ShiftId, p.DepartmentGroupId, p.Name, p.RequiredRoleId, p.UnitId, p.MinimumCount, p.IsRequired, p.QualificationMode,
			p.ActiveFromMinute, p.ActiveToMinute, p.SortOrder, p.PresetKey, p.IsDeleted
		};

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
	}
}
