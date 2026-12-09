using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM9 ECC pack (see <see cref="IEccPackService"/>): console presets become SM3 positions through the positions service, the CTO/trainee
	/// pairing check reads the SM1 roster (and the SM3 seat fill when the same position is asked for), and the RETAINS-style calculator is pure
	/// arithmetic on the department's own figures.
	/// </summary>
	public class EccPackService : IEccPackService
	{
		/// <summary>The pairing look-ahead's bounds (days, today first).</summary>
		public const int MinPairingDays = 1;
		public const int MaxPairingDays = 28;
		public const int DefaultPairingDays = 14;

		/// <summary>Shift days whose seats one findings read evaluates (same-position checks).</summary>
		public const int MaxSeatEvaluations = 120;

		private readonly IShiftPacksService _packs;
		private readonly IShiftPositionsService _positions;
		private readonly IShiftsService _shifts;
		private readonly IPersonnelRolesService _roles;
		private readonly IRosterService _roster;
		private readonly IDepartmentsService _departments;
		private readonly IUserProfileService _profiles;

		public EccPackService(IShiftPacksService packs, IShiftPositionsService positions, IShiftsService shifts, IPersonnelRolesService roles,
			IRosterService roster, IDepartmentsService departments, IUserProfileService profiles)
		{
			_packs = packs;
			_positions = positions;
			_shifts = shifts;
			_roles = roles;
			_roster = roster;
			_departments = departments;
			_profiles = profiles;
		}

		public async Task<EccPackView> GetAsync(int departmentId, string userId)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.Ecc);
			var (settings, revision) = await _packs.GetSettingsAsync<EccPackSettings>(departmentId, ShiftPackKeys.Ecc);
			settings = Normalize(settings);
			NetAvailableHoursResult result = null;
			if (settings.Calculator.Validate().Count == 0)
				result = NetAvailableHoursCalculator.Calculate(settings.Calculator);
			return new EccPackView
			{
				Settings = settings, Revision = revision, Calculator = result, ConsolePresets = EccPresets.ConsolePositions, Source = EccPresets.RetainsSource
			};
		}

		public async Task<int> SaveSettingsAsync(int departmentId, string userId, EccPackSettings settings, int? expectedRevision, string ipAddress = null,
			string userAgent = null)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.Ecc);
			if (settings == null)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "Settings" });
			settings = Normalize(settings);

			var errors = new List<string>(settings.Calculator.Validate());
			if (settings.TraineeRoleIds.Count > 50 || settings.CtoRoleIds.Count > 50 || settings.ShiftIds.Count > 200)
				errors.Add("TooMany");
			var roleIds = new HashSet<int>((await _roles.GetRolesForDepartmentAsync(departmentId) ?? new List<PersonnelRole>())
				.Where(r => r != null && r.DepartmentId == departmentId).Select(r => r.PersonnelRoleId));
			if (settings.TraineeRoleIds.Concat(settings.CtoRoleIds).Any(id => !roleIds.Contains(id)))
				errors.Add("RoleIds");
			if (settings.TraineeRoleIds.Intersect(settings.CtoRoleIds).Any())
				errors.Add("SameRole");
			if (settings.PairingEnabled && (settings.TraineeRoleIds.Count == 0 || settings.CtoRoleIds.Count == 0))
				errors.Add("PairingRoles");
			if (settings.ShiftIds.Count > 0)
			{
				var shiftIds = new HashSet<int>((await _shifts.GetAllShiftsByDepartmentAsync(departmentId) ?? new List<Shift>())
					.Where(s => s != null && s.DepartmentId == departmentId).Select(s => s.ShiftId));
				if (settings.ShiftIds.Any(id => !shiftIds.Contains(id)))
					errors.Add("ShiftIds");
			}
			OperationalPackGate.ThrowIfInvalid(errors);
			return await _packs.SaveSettingsAsync(departmentId, userId, ShiftPackKeys.Ecc, settings, expectedRevision, ipAddress, userAgent);
		}

		public NetAvailableHoursResult Calculate(NetAvailableHoursInput input)
		{
			if (input == null)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "Calculator" });
			OperationalPackGate.ThrowIfInvalid(input.Validate());
			return NetAvailableHoursCalculator.Calculate(input);
		}

		public async Task<EccPositionsResult> AddConsolePositionsAsync(int departmentId, string userId, int shiftId, IReadOnlyCollection<string> presetKeys,
			CancellationToken cancellationToken = default)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.Ecc);
			var keys = (presetKeys ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim())
				.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (shiftId <= 0 || keys.Count == 0 || keys.Count > 20)
				throw new ShiftPackException(400, "InvalidSettings", new[] { shiftId <= 0 ? "ShiftId" : "PresetKeys" });
			var shift = await _shifts.GetShiftByIdAsync(shiftId);
			if (shift == null || shift.DepartmentId != departmentId)
				throw new ShiftPackException(404, "ShiftNotFound");

			var result = new EccPositionsResult { ShiftId = shiftId };
			var existing = (await _positions.GetPositionsAsync(departmentId, shiftId) ?? new List<ShiftPosition>()).Where(p => p != null && !p.IsDeleted).ToList();
			var names = new HashSet<string>(existing.Select(p => (p.Name ?? string.Empty).Trim()), StringComparer.CurrentCultureIgnoreCase);
			var nextOrder = existing.Count == 0 ? 0 : existing.Max(p => p.SortOrder) + 1;
			foreach (var key in keys)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var preset = EccPresets.ConsolePositions.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
				if (preset == null)
				{
					result.Positions.Add(new EccPositionOutcome { Key = key, Outcome = EccPositionOutcomes.Unknown });
					continue;
				}
				if (names.Contains(preset.Name))
				{
					result.Positions.Add(new EccPositionOutcome
					{
						Key = preset.Key, Name = preset.Name, Outcome = EccPositionOutcomes.Exists,
						ShiftPositionId = existing.FirstOrDefault(p => string.Equals((p.Name ?? string.Empty).Trim(), preset.Name, StringComparison.CurrentCultureIgnoreCase))?.ShiftPositionId
					});
					continue;
				}

				var outcome = await _positions.SavePositionAsync(new ShiftPosition
				{
					DepartmentId = departmentId, ShiftId = shiftId, Name = preset.Name, MinimumCount = Math.Max(0, preset.MinimumCount), IsRequired = preset.IsRequired,
					QualificationMode = 0, SortOrder = nextOrder
				}, userId, cancellationToken);
				if (outcome == null || !outcome.Succeeded)
				{
					result.Positions.Add(new EccPositionOutcome
					{
						Key = preset.Key, Name = preset.Name, Outcome = EccPositionOutcomes.Failed, Error = (outcome?.Error ?? RotationErrors.NotAllowed).ToString()
					});
					// Rotations off or not allowed: every other preset would be refused the same way.
					if (outcome == null || outcome.Error == RotationErrors.Disabled || outcome.Error == RotationErrors.NotAllowed)
						break;
					continue;
				}
				names.Add(preset.Name);
				nextOrder++;
				var addedId = outcome.Value?.ShiftPositionId;
				var kept = await KeptPositionAsync(departmentId, shiftId, preset.Name, addedId, userId, cancellationToken);
				result.Positions.Add(kept.HasValue
					? new EccPositionOutcome { Key = preset.Key, Name = preset.Name, Outcome = EccPositionOutcomes.Exists, ShiftPositionId = kept.Value }
					: new EccPositionOutcome { Key = preset.Key, Name = preset.Name, Outcome = EccPositionOutcomes.Added, ShiftPositionId = addedId });
			}
			return result;
		}

		/// <summary>
		/// Positions have no unique name, so two admins adding the same preset at once can both insert it. After an insert the shift is read again:
		/// the first row with the preset's name (lowest id) is the one kept, and a later row this request inserted is removed again. Returns the kept
		/// position's id when this request's row lost (reported as <see cref="EccPositionOutcomes.Exists"/>, as for a repeat), else null.
		/// </summary>
		private async Task<int?> KeptPositionAsync(int departmentId, int shiftId, string name, int? addedId, string userId, CancellationToken cancellationToken)
		{
			if (!addedId.HasValue)
				return null;
			try
			{
				var first = (await _positions.GetPositionsAsync(departmentId, shiftId) ?? new List<ShiftPosition>())
					.Where(p => p != null && !p.IsDeleted && string.Equals((p.Name ?? string.Empty).Trim(), name, StringComparison.CurrentCultureIgnoreCase))
					.OrderBy(p => p.ShiftPositionId).FirstOrDefault();
				if (first == null || first.ShiftPositionId == addedId.Value)
					return null;
				var removed = await _positions.DeletePositionAsync(departmentId, addedId.Value, userId, cancellationToken);
				if (removed == null || !removed.Succeeded)
				{
					Logging.LogError($"ECC pack: shift {shiftId} got the console position \"{name}\" twice and the second could not be removed ({removed?.Error}).");
					return null;
				}
				return first.ShiftPositionId;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// The insert stands; only the duplicate check failed.
				Logging.LogException(ex, $"ECC pack: shift {shiftId}'s positions could not be read again after adding a console position.");
				return null;
			}
		}

		public async Task<EccPairingView> GetPairingFindingsAsync(int departmentId, string userId, int days, CancellationToken cancellationToken = default)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.Ecc);
			days = ClampDays(days);
			var (saved, _) = await _packs.GetSettingsAsync<EccPackSettings>(departmentId, ShiftPackKeys.Ecc);
			var settings = Normalize(saved);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var todayLocal = DateTime.UtcNow.TimeConverter(department).Date;
			var view = new EccPairingView
			{
				Days = days, FromLocal = todayLocal, ToLocal = todayLocal.AddDays(days),
				Configured = settings.PairingEnabled && settings.TraineeRoleIds.Count > 0 && settings.CtoRoleIds.Count > 0
			};
			if (!view.Configured)
				return view;

			var window = await _roster.ResolveAsync(departmentId, todayLocal.DepartmentLocalToUtc(department), todayLocal.AddDays(days).DepartmentLocalToUtc(department),
				new RosterResolveOptions { IncludeStatic = false, IncludeDispatchers = true }, cancellationToken);
			var rolesByUser = await RolesByUserAsync(departmentId);
			var names = await NamesAsync(departmentId);
			var pairingDays = BuildDays(window, rolesByUser, names, settings.ShiftIds);
			view.ShiftDays = pairingDays.Count;

			if (settings.SamePosition)
			{
				var evaluated = 0;
				foreach (var day in pairingDays.Where(d => d.Members.Any(m => m.RoleIds.Overlaps(settings.TraineeRoleIds))))
				{
					cancellationToken.ThrowIfCancellationRequested();
					// Past the read limit, and on a day whose seats could not be read, the day is checked by day only (the page says so); the days
					// whose seats were read keep same-position matching.
					if (evaluated >= MaxSeatEvaluations)
					{
						day.PositionsUnavailable = true;
						view.PositionsUnavailable = true;
						continue;
					}
					evaluated++;
					var seats = await SeatsAsync(departmentId, day.ShiftDayId);
					if (seats == null)
					{
						day.PositionsUnavailable = true;
						view.PositionsUnavailable = true;
						continue;
					}
					foreach (var member in day.Members)
						member.PositionId = seats.TryGetValue(member.UserId ?? string.Empty, out var positionId) ? positionId : (int?)null;
				}
			}

			view.Findings = EccPairingChecker.Check(settings, pairingDays);
			return view;
		}

		// ---------------------------------------------------------------- helpers (public static where the tests reach them)

		public static int ClampDays(int days) => days <= 0 ? DefaultPairingDays : Math.Max(MinPairingDays, Math.Min(MaxPairingDays, days));

		/// <summary>Settings with every list present and a calculator (the defaults when none was saved).</summary>
		public static EccPackSettings Normalize(EccPackSettings settings)
		{
			settings ??= new EccPackSettings();
			settings.TraineeRoleIds = (settings.TraineeRoleIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList();
			settings.CtoRoleIds = (settings.CtoRoleIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList();
			settings.ShiftIds = (settings.ShiftIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList();
			settings.Calculator ??= EccPresets.DefaultCalculator();
			settings.Calculator.Deductions ??= new List<NetHoursDeduction>();
			settings.Calculator.Positions ??= new List<CoveragePosition>();
			return settings;
		}

		/// <summary>
		/// The roster window's shift days as pairing days: each day's on-duty members (confirmed, not on leave; shift-day, callback, holdover,
		/// early relief, partial and dispatcher-desk segments) with their roles. Days of other shifts are left out when <paramref name="shiftIds"/> is set.
		/// </summary>
		public static List<PairingDay> BuildDays(RosterWindow window, IReadOnlyDictionary<string, HashSet<int>> rolesByUser, IReadOnlyDictionary<string, string> names,
			IReadOnlyCollection<int> shiftIds)
		{
			var days = new List<PairingDay>();
			if (window == null)
				return days;
			var filter = new HashSet<int>(shiftIds ?? Array.Empty<int>());
			var segments = (window.Segments ?? new List<RosterSegment>())
				.Where(s => s != null && s.ShiftDayId.HasValue && s.IsOnDuty && s.Source != RosterSegmentSources.Static && !string.IsNullOrWhiteSpace(s.UserId))
				.GroupBy(s => s.ShiftDayId.Value).ToDictionary(g => g.Key, g => g.ToList());
			foreach (var schedule in (window.Schedules ?? new List<ShiftDaySchedule>()).Where(s => s?.Day != null))
			{
				var shiftId = schedule.Shift?.ShiftId ?? schedule.Day.ShiftId;
				if (filter.Count > 0 && !filter.Contains(shiftId))
					continue;
				var day = new PairingDay { ShiftDayId = schedule.Day.ShiftDayId, ShiftId = shiftId, ShiftName = schedule.Shift?.Name, Day = schedule.Day.Day.Date };
				if (segments.TryGetValue(schedule.Day.ShiftDayId, out var onDay))
				{
					foreach (var userId in onDay.Select(s => s.UserId).Distinct(StringComparer.OrdinalIgnoreCase))
					{
						day.Members.Add(new PairingDayMember
						{
							UserId = userId,
							Name = names != null && names.TryGetValue(userId, out var name) ? name : null,
							RoleIds = rolesByUser != null && rolesByUser.TryGetValue(userId, out var roles) ? new HashSet<int>(roles) : new HashSet<int>()
						});
					}
				}
				days.Add(day);
			}
			return days.OrderBy(d => d.Day).ThenBy(d => d.ShiftName, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		private async Task<Dictionary<string, HashSet<int>>> RolesByUserAsync(int departmentId)
		{
			var result = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
			foreach (var pair in await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>())
			{
				if (string.IsNullOrWhiteSpace(pair.Key))
					continue;
				if (!result.TryGetValue(pair.Key, out var set))
					result[pair.Key] = set = new HashSet<int>();
				foreach (var role in pair.Value ?? new List<PersonnelRole>())
					if (role != null && role.DepartmentId == departmentId)
						set.Add(role.PersonnelRoleId);
			}
			return result;
		}

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId)
		{
			var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var pair in await _profiles.GetAllProfilesForDepartmentAsync(departmentId) ?? new Dictionary<string, UserProfile>())
					if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value != null)
						result[pair.Key] = pair.Value.FullName.AsFirstNameLastName;
			}
			catch (Exception ex)
			{
				// Names label the findings; without them the findings still stand (ids only).
				Logging.LogException(ex, "ECC pack: member names could not be read for the pairing findings.");
			}
			return result;
		}

		/// <summary>
		/// The day's seated members → position id; null when the seat fill could not be read, or was filled without the standing seat holders
		/// (their read failed, so a trainee or CTO may show in another member's seat).
		/// </summary>
		private async Task<Dictionary<string, int>> SeatsAsync(int departmentId, int shiftDayId)
		{
			try
			{
				var fill = await _positions.EvaluateDayAsync(departmentId, shiftDayId);
				if (fill == null || fill.SeatHoldersUnavailable)
					return null;
				var seats = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				foreach (var position in fill.Positions ?? new List<PositionFill>())
					foreach (var seat in position?.Seats ?? new List<SeatAssignment>())
						if (position?.Position != null && !string.IsNullOrWhiteSpace(seat?.UserId))
							seats.TryAdd(seat.UserId, position.Position.ShiftPositionId);
				return seats;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ECC pack: the seats of shift day {shiftDayId} could not be read for the pairing check.");
				return null;
			}
		}
	}
}
