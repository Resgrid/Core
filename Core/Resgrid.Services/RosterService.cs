using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Certifications;
using Resgrid.Model.Helpers;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM1 roster read model (shifts plan §4.3): date-bounded loads (SF-08), resolved by <see cref="RosterResolver"/>, with static
	/// crews (D6) and Dispatcher Desk rows (D7) as sources, certification and overlap warnings for day views (SF-21, SF-22), and a short
	/// versioned cache for the dispatch path. Every load failure is a <see cref="RosterUnavailableException"/> (SF-13).
	/// </summary>
	public class RosterService : IRosterService
	{
		// Every roster write moves the department to a new version; a read keyed by an older version is never read again (RoadClosureService).
		private const string VersionKey = "RosterVersion1_{0}";
		private const string OnDutyKey = "RosterOnDuty1_{0}_{1}_{2}";
		private static readonly TimeSpan VersionLength = TimeSpan.FromDays(30);

		/// <summary>On-duty reads near now are cached per five-minute bucket (leave that starts inside a bucket shows at the next one).</summary>
		public static readonly TimeSpan OnDutyBucket = TimeSpan.FromMinutes(5);
		private static readonly TimeSpan OnDutyLength = TimeSpan.FromMinutes(10);

		private readonly IRosterReadRepository _rosterReads;
		private readonly IShiftsRepository _shiftsRepository;
		private readonly IShiftDaysRepository _shiftDaysRepository;
		private readonly IShiftSignupRepository _shiftSignupRepository;
		private readonly IShiftSignupTradeRepository _shiftSignupTradeRepository;
		private readonly IDepartmentsService _departmentsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IMemberLeaveService _memberLeaveService;
		private readonly ICacheProvider _cacheProvider;
		private readonly IDeploymentPersonnelRepository _deploymentPersonnelRepository;
		private readonly IDeploymentRepository _deploymentRepository;
		// Lazy: each of these reads shifts (and so this service) through IShiftsService.
		private readonly Lazy<IShiftStaffingService> _shiftStaffingService;
		private readonly Lazy<IShiftDispatchersService> _shiftDispatchersService;
		private readonly Lazy<ICertificationService> _certificationService;
		private readonly Lazy<ICalendarService> _calendarService;
		private readonly Lazy<IRosterTrainingBookings> _trainingBookings;
		// SM4 segment adjustments (SF-35): optional so callers that build the roster by hand (tests) need not supply them.
		private readonly IShiftSegmentAdjustmentsRepository _segmentAdjustments;
		private readonly Lazy<IFeatureToggleService> _featureToggles;

		public RosterService(IRosterReadRepository rosterReads, IShiftsRepository shiftsRepository, IShiftDaysRepository shiftDaysRepository, IShiftSignupRepository shiftSignupRepository,
			IShiftSignupTradeRepository shiftSignupTradeRepository, IDepartmentsService departmentsService, IPersonnelRolesService personnelRolesService,
			IDepartmentGroupsService departmentGroupsService, IDepartmentSettingsService departmentSettingsService, IMemberLeaveService memberLeaveService,
			ICacheProvider cacheProvider, IDeploymentPersonnelRepository deploymentPersonnelRepository, IDeploymentRepository deploymentRepository,
			Lazy<IShiftStaffingService> shiftStaffingService, Lazy<IShiftDispatchersService> shiftDispatchersService, Lazy<ICertificationService> certificationService,
			Lazy<ICalendarService> calendarService, Lazy<IRosterTrainingBookings> trainingBookings,
			IShiftSegmentAdjustmentsRepository segmentAdjustments = null, Lazy<IFeatureToggleService> featureToggles = null)
		{
			_rosterReads = rosterReads;
			_shiftsRepository = shiftsRepository;
			_shiftDaysRepository = shiftDaysRepository;
			_shiftSignupRepository = shiftSignupRepository;
			_shiftSignupTradeRepository = shiftSignupTradeRepository;
			_departmentsService = departmentsService;
			_personnelRolesService = personnelRolesService;
			_departmentGroupsService = departmentGroupsService;
			_departmentSettingsService = departmentSettingsService;
			_memberLeaveService = memberLeaveService;
			_cacheProvider = cacheProvider;
			_deploymentPersonnelRepository = deploymentPersonnelRepository;
			_deploymentRepository = deploymentRepository;
			_shiftStaffingService = shiftStaffingService;
			_shiftDispatchersService = shiftDispatchersService;
			_certificationService = certificationService;
			_calendarService = calendarService;
			_trainingBookings = trainingBookings;
			_segmentAdjustments = segmentAdjustments;
			_featureToggles = featureToggles;
		}

		private sealed class RosterData
		{
			public Department Department { get; set; }
			public ShiftRosterPolicy Policy { get; set; } = new ShiftRosterPolicy();
			public List<Shift> Shifts { get; set; } = new List<Shift>();
			public Dictionary<int, List<ShiftDay>> DaysByShift { get; set; } = new Dictionary<int, List<ShiftDay>>();
			public List<ShiftSignup> Signups { get; set; } = new List<ShiftSignup>();
			public List<ShiftSignupTrade> Trades { get; set; } = new List<ShiftSignupTrade>();
			public Dictionary<string, List<PersonnelRole>> Roles { get; set; } = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
			public RosterMembers Members { get; set; }

			/// <summary>Member states were asked for (<see cref="Members"/> may still be null when the read failed).</summary>
			public bool MembersRead { get; set; }
			public List<MemberLeavePeriod> Leave { get; set; } = new List<MemberLeavePeriod>();

			/// <summary>The leave could not be read: nobody is marked on leave, and the schedules say so (<see cref="ShiftDaySchedule.LeaveUnavailable"/>).</summary>
			public bool LeaveUnavailable { get; set; }

			/// <summary>The UTC range <see cref="Leave"/> was read over; null when none was read (no shift days in range).</summary>
			public (DateTime FromUtc, DateTime ToUtc)? LeaveRangeUtc { get; set; }
		}

		#region Policy

		public async Task<ShiftRosterPolicy> GetPolicyAsync(int departmentId, bool bypassCache = false)
		{
			try
			{
				return (await _departmentSettingsService.GetShiftRosterPolicyAsync(departmentId, bypassCache) ?? new ShiftRosterPolicy()).Normalized();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Roster policy for department {departmentId} could not be read; using the defaults.");
				return new ShiftRosterPolicy();
			}
		}

		public async Task<ShiftRosterPolicy> SavePolicyAsync(int departmentId, ShiftRosterPolicy policy, CancellationToken cancellationToken = default)
		{
			var normalized = (policy ?? new ShiftRosterPolicy()).Normalized();
			await _departmentSettingsService.SetShiftRosterPolicyAsync(departmentId, normalized, cancellationToken);
			await InvalidateAsync(departmentId);
			return normalized;
		}

		#endregion Policy

		#region Schedules

		public async Task<List<ShiftDaySchedule>> GetSchedulesForLocalDatesAsync(int departmentId, DateTime fromLocalDate, DateTime toLocalDate, int? shiftId = null,
			RosterChecks checks = RosterChecks.None, CancellationToken cancellationToken = default)
		{
			if (toLocalDate.Date < fromLocalDate.Date)
				(fromLocalDate, toLocalDate) = (toLocalDate, fromLocalDate);

			var department = await GetDepartmentAsync(departmentId);
			if (department == null)
				return new List<ShiftDaySchedule>();

			var nowUtc = DateTime.UtcNow;
			// Overlaps are found across every shift, so a filtered view still sees the member's other shifts.
			var loadShiftId = (checks & RosterChecks.Conflicts) != 0 ? null : shiftId;
			var data = await LoadAsync(department, fromLocalDate.Date, toLocalDate.Date, loadShiftId, null, null, null, cancellationToken);
			var schedules = BuildSchedules(data, nowUtc, (day, window) => true);

			await ApplyChecksAsync(data, schedules, checks, cancellationToken);

			return schedules.Where(x => !shiftId.HasValue || x.Shift.ShiftId == shiftId.Value)
				.OrderBy(x => x.StartsOnUtc).ThenBy(x => x.Shift.Name).ToList();
		}

		public async Task<List<ShiftDaySchedule>> GetSchedulesOverlappingAsync(int departmentId, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
		{
			var window = await ResolveAsync(departmentId, fromUtc, toUtc, new RosterResolveOptions { IncludeStatic = false, NowUtc = Min(fromUtc, toUtc) }, cancellationToken);
			return window.Schedules;
		}

		public async Task<ShiftDaySchedule> GetScheduleForDayAsync(int shiftDayId, RosterChecks checks = RosterChecks.None, CancellationToken cancellationToken = default)
		{
			ShiftDay day;
			int departmentId;
			try
			{
				day = await _shiftDaysRepository.GetShiftDayByIdAsync(shiftDayId);
				if (day == null)
					return null;

				// The day query joins its shift; read the shift when it did not come back with it.
				departmentId = day.Shift?.DepartmentId ?? (await _shiftsRepository.GetByIdAsync(day.ShiftId))?.DepartmentId ?? 0;
			}
			catch (Exception ex)
			{
				throw new RosterUnavailableException(0, ex);
			}

			if (departmentId <= 0)
				return null;

			var schedules = await GetSchedulesForLocalDatesAsync(departmentId, day.Day.Date, day.Day.Date, day.ShiftId, checks, cancellationToken);
			return schedules.FirstOrDefault(x => x.Day.ShiftDayId == shiftDayId);
		}

		public async Task<ShiftDaySchedule> BuildScheduleAsync(Shift shift, ShiftDay day, CancellationToken cancellationToken = default)
		{
			if (shift == null || day == null)
				return null;

			var department = shift.Department ?? await GetDepartmentAsync(shift.DepartmentId);
			if (department == null)
				return null;

			// The caller's shift as loaded (its roster and groups decide), unless it came without them; the caller's day is not re-read.
			var definition = shift;
			if (shift.Personnel == null || shift.Groups == null)
			{
				List<Shift> definitions;
				try
				{
					definitions = await _rosterReads.GetShiftDefinitionsAsync(department.DepartmentId, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					throw new RosterUnavailableException(department.DepartmentId, ex);
				}

				definition = definitions.FirstOrDefault(x => x.ShiftId == shift.ShiftId) ?? shift;
				definition.Personnel = definition.Personnel ?? new List<ShiftPerson>();
				definition.Groups = definition.Groups ?? new List<ShiftGroup>();
			}

			var data = await LoadAsync(department, day.Day.Date, day.Day.Date, shift.ShiftId, new List<Shift> { definition }, new List<ShiftDay> { day }, null, cancellationToken);
			var schedule = RosterResolver.BuildDay(definition, day, data.Signups, data.Trades, data.Roles, data.Leave, department, DateTime.UtcNow, data.Members);
			schedule.LeaveUnavailable = data.LeaveUnavailable;
			return schedule;
		}

		public async Task<RosterWindow> ResolveAsync(int departmentId, DateTime fromUtc, DateTime toUtc, RosterResolveOptions options = null,
			CancellationToken cancellationToken = default)
		{
			options = options ?? new RosterResolveOptions();
			if (toUtc < fromUtc)
				(fromUtc, toUtc) = (toUtc, fromUtc);

			fromUtc = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
			toUtc = DateTime.SpecifyKind(toUtc, DateTimeKind.Utc);

			var result = new RosterWindow { DepartmentId = departmentId, FromUtc = fromUtc, ToUtc = toUtc };
			var department = await GetDepartmentAsync(departmentId);
			if (department == null)
				return result;

			result.TimeZone = department.TimeZone;
			var nowUtc = options.NowUtc.HasValue ? DateTime.SpecifyKind(options.NowUtc.Value, DateTimeKind.Utc) : DateTime.UtcNow;

			List<Shift> definitions;
			try
			{
				definitions = await _rosterReads.GetShiftDefinitionsAsync(departmentId, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				throw new RosterUnavailableException(departmentId, ex);
			}

			// One look-back for every "running at" question: the longest day the department's shifts have (SF-25).
			var lookBack = ShiftTimes.LookBackDays(definitions);
			var localFrom = fromUtc.TimeConverter(department).Date.AddDays(-lookBack);
			var localTo = toUtc.TimeConverter(department).Date;

			// Leave is read through the end of the longest day that can start by toUtc: a day that has not started is off when leave
			// covers any part of it (MemberLeaveRules.IsOffDutyForWindow), not only its start.
			var data = await LoadAsync(department, localFrom, localTo, options.ShiftId, definitions, null,
				(Min(fromUtc, nowUtc).AddDays(-lookBack), Max(toUtc, nowUtc).AddDays(lookBack)), cancellationToken);
			result.Policy = data.Policy;

			result.Schedules = BuildSchedules(data, nowUtc, (day, window) => window.StartUtc <= toUtc && window.EndUtc > fromUtc);
			await ApplyChecksAsync(data, result.Schedules, options.Checks & RosterChecks.Certifications, cancellationToken);

			var segments = result.Schedules.SelectMany(x => RosterResolver.SegmentsOf(x, departmentId)).ToList();
			segments = await ApplySegmentAdjustmentsAsync(data, result.Schedules, segments, fromUtc, toUtc, nowUtc, cancellationToken);

			var includeStatic = options.IncludeStatic ?? data.Policy.StaticCrewsOnDuty;
			if (includeStatic && !options.ShiftId.HasValue)
				segments.AddRange((await LoadStaticSegmentsAsync(data, localFrom, toUtc.TimeConverter(department).AddDays(1), nowUtc))
					.Where(x => x.StartsOnUtc <= toUtc && x.EndsOnUtc > fromUtc));

			if (options.IncludeDispatchers && !options.ShiftId.HasValue)
				segments.AddRange(await LoadDispatcherSegmentsAsync(data, fromUtc, toUtc));

			if ((options.Checks & RosterChecks.Conflicts) != 0 && !data.Policy.HideConflicts)
			{
				RosterResolver.DetectConflicts(segments, await LoadExternalConflictsAsync(departmentId, segments, cancellationToken));
				foreach (var schedule in result.Schedules)
					RosterResolver.CopyConflicts(schedule, segments);
			}

			result.Segments = segments;
			return result;
		}

		#endregion Schedules

		#region On duty

		public async Task<List<RosterSegment>> GetOnDutyAtAsync(int departmentId, DateTime atUtc, CancellationToken cancellationToken = default)
		{
			atUtc = DateTime.SpecifyKind(atUtc, DateTimeKind.Utc);

			async Task<List<RosterSegment>> read(DateTime fromUtc, DateTime toUtc, DateTime nowUtc)
			{
				var window = await ResolveAsync(departmentId, fromUtc, toUtc, new RosterResolveOptions { NowUtc = nowUtc }, cancellationToken);
				return window.Segments.Where(x => RosterResolver.CountsForDispatch(x, window.Policy)).ToList();
			}

			var nearNow = Math.Abs((atUtc - DateTime.UtcNow).TotalMinutes) <= OnDutyLength.TotalMinutes;
			if (!nearNow || !Config.SystemBehaviorConfig.CacheEnabled || _cacheProvider == null)
				return (await read(atUtc, atUtc, atUtc)).Where(x => x.Covers(atUtc)).ToList();

			var version = await GetVersionAsync(departmentId);
			if (string.IsNullOrWhiteSpace(version))
				return (await read(atUtc, atUtc, atUtc)).Where(x => x.Covers(atUtc)).ToList();

			var bucket = new DateTime(atUtc.Ticks - atUtc.Ticks % OnDutyBucket.Ticks, DateTimeKind.Utc);
			var key = string.Format(OnDutyKey, departmentId, version, bucket.Ticks);

			try
			{
				var cached = await _cacheProvider.GetStringAsync(key);
				if (!string.IsNullOrWhiteSpace(cached))
				{
					var parsed = JsonConvert.DeserializeObject<List<RosterSegment>>(cached);
					if (parsed != null)
						return parsed.Where(x => x.Covers(atUtc)).ToList();
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Reading the cached roster for department {departmentId} failed.");
			}

			// Everything that counts at some moment of the bucket, leave checked at the bucket's start for running days.
			var segments = await read(bucket, bucket + OnDutyBucket, bucket);

			try
			{
				await _cacheProvider.SetStringAsync(key, JsonConvert.SerializeObject(segments), OnDutyLength);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Caching the roster for department {departmentId} failed.");
			}

			return segments.Where(x => x.Covers(atUtc)).ToList();
		}

		public async Task<Dictionary<int, List<string>>> GetOnDutyUserIdsForGroupsAsync(int departmentId, IEnumerable<int> departmentGroupIds, DateTime atUtc,
			CancellationToken cancellationToken = default)
		{
			var groupIds = (departmentGroupIds ?? Enumerable.Empty<int>()).Distinct().ToList();
			var result = groupIds.ToDictionary(x => x, x => new List<string>());
			if (groupIds.Count == 0)
				return result;

			var onDuty = await GetOnDutyAtAsync(departmentId, atUtc, cancellationToken);
			if (onDuty.Count == 0)
				return result;

			var anyWithoutGroup = onDuty.Any(x => !x.GroupId.HasValue);
			foreach (var groupId in groupIds)
			{
				// A segment with no group (a standing-roster member placed without one) covers the member's own groups.
				var members = anyWithoutGroup
					? (await _departmentGroupsService.GetAllMembersForGroupAsync(groupId) ?? new List<DepartmentGroupMember>()).Select(x => x.UserId)
					: Enumerable.Empty<string>();
				result[groupId] = RosterResolver.OnDutyForGroup(groupId, onDuty, members);
			}

			return result;
		}

		public async Task<int> GetLookBackDaysAsync(int departmentId)
		{
			try
			{
				return ShiftTimes.LookBackDays(await _rosterReads.GetShiftDefinitionsAsync(departmentId));
			}
			catch (Exception ex)
			{
				throw new RosterUnavailableException(departmentId, ex);
			}
		}

		public async Task InvalidateAsync(int departmentId)
		{
			if (_cacheProvider == null || departmentId <= 0)
				return;

			try
			{
				await _cacheProvider.SetStringAsync(string.Format(VersionKey, departmentId), NewVersion(), VersionLength);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Clearing the cached roster for department {departmentId} failed.");
			}
		}

		#endregion On duty

		#region Loading

		private async Task<Department> GetDepartmentAsync(int departmentId)
		{
			if (departmentId <= 0)
				return null;

			try
			{
				return await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
			}
			catch (Exception ex)
			{
				throw new RosterUnavailableException(departmentId, ex);
			}
		}

		/// <summary>
		/// Loads the shift definitions (unless given), the days whose local date is in [fromLocalDate, toLocalDate] (unless given; given days are
		/// not attached to their shift), and the sign-ups, trades, roles, member states and leave those days need. Leave is read over
		/// <paramref name="leaveRangeUtc"/>, else over the days' windows and now.
		/// </summary>
		private async Task<RosterData> LoadAsync(Department department, DateTime fromLocalDate, DateTime toLocalDate, int? shiftId, List<Shift> definitions,
			List<ShiftDay> givenDays, (DateTime FromUtc, DateTime ToUtc)? leaveRangeUtc, CancellationToken cancellationToken)
		{
			var departmentId = department.DepartmentId;
			var data = new RosterData { Department = department, Policy = await GetPolicyAsync(departmentId) };

			try
			{
				var shifts = definitions ?? await _rosterReads.GetShiftDefinitionsAsync(departmentId, cancellationToken);
				data.Shifts = shifts.Where(x => x != null && (!shiftId.HasValue || x.ShiftId == shiftId.Value)).ToList();

				var shiftIds = new HashSet<int>(data.Shifts.Select(x => x.ShiftId));
				var days = givenDays != null
					? givenDays.Where(x => x != null && shiftIds.Contains(x.ShiftId)).ToList()
					: data.Shifts.Count == 0
						? new List<ShiftDay>()
						: (await _rosterReads.GetShiftDaysInRangeAsync(departmentId, fromLocalDate, toLocalDate, cancellationToken)).Where(x => shiftIds.Contains(x.ShiftId)).ToList();
				data.DaysByShift = days.GroupBy(x => x.ShiftId).ToDictionary(g => g.Key, g => g.ToList());

				foreach (var shift in data.Shifts)
				{
					shift.Department = shift.Department ?? department;
					shift.Personnel = shift.Personnel ?? new List<ShiftPerson>();
					shift.Groups = shift.Groups ?? new List<ShiftGroup>();
					data.DaysByShift.TryGetValue(shift.ShiftId, out var shiftDays);
					foreach (var day in shiftDays ?? new List<ShiftDay>())
						day.Shift = shift;
					// Freshly read definitions carry the range's days (consumers read schedule.Shift.Days); a caller's shift is left as it was.
					if (definitions == null || givenDays == null)
						shift.Days = shiftDays ?? new List<ShiftDay>();
				}

				if (days.Count == 0)
					return data;

				data.Signups = ((await _shiftSignupRepository.GetShiftSignupsByDepartmentIdAndDateRangeAsync(departmentId, fromLocalDate.Date, toLocalDate.Date.AddDays(1)))
					?? Enumerable.Empty<ShiftSignup>()).ToList();
				data.Trades = ((await _shiftSignupTradeRepository.GetShiftSignupTradesByDepartmentIdAsync(departmentId, fromLocalDate.Date))
					?? Enumerable.Empty<ShiftSignupTrade>()).ToList();
				data.Roles = await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>();

				if (!leaveRangeUtc.HasValue)
				{
					var windows = days.Select(x => ShiftTimes.UtcWindow(x, x.Shift, department)).ToList();
					var now = DateTime.UtcNow;
					leaveRangeUtc = (Min(windows.Min(x => x.StartUtc), now), Max(windows.Max(x => x.EndUtc), now).AddMinutes(1));
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				throw new RosterUnavailableException(departmentId, ex);
			}

			data.Members = await LoadMembersAsync(departmentId);
			data.MembersRead = true;
			data.Leave = await LoadLeaveAsync(departmentId, leaveRangeUtc.Value.FromUtc, leaveRangeUtc.Value.ToUtc);
			data.LeaveUnavailable = data.Leave == null;
			data.Leave ??= new List<MemberLeavePeriod>();
			data.LeaveRangeUtc = leaveRangeUtc;
			return data;
		}

		private async Task<RosterMembers> LoadMembersAsync(int departmentId)
		{
			try
			{
				return new RosterMembers(await _departmentsService.GetAllMembersForDepartmentIncludingDeletedAsync(departmentId));
			}
			catch (Exception ex)
			{
				// Without member states nobody is removed (never drop someone on missing evidence); the rest of the roster still resolves.
				Logging.LogException(ex, $"Roster: member states for department {departmentId} could not be read.");
				return null;
			}
		}

		/// <summary>
		/// Member states for segments built outside the shift days (static crews, desk rows). A static- or desk-only roster returns from
		/// <see cref="LoadAsync"/> before members are read; without them deleted and disabled members would stay on those segments.
		/// </summary>
		private async Task EnsureMembersAsync(RosterData data)
		{
			if (data.MembersRead)
				return;

			data.Members = await LoadMembersAsync(data.Department.DepartmentId);
			data.MembersRead = true;
		}

		private async Task<List<MemberLeavePeriod>> LoadLeaveAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			if (_memberLeaveService == null)
				return new List<MemberLeavePeriod>();

			try
			{
				return await _memberLeaveService.GetOffDutyOverlappingAsync(departmentId, fromUtc, toUtc) ?? new List<MemberLeavePeriod>();
			}
			catch (Exception ex)
			{
				// Rosters still build without it: nobody is shown as off rather than nobody being shown at all. Null tells the caller the
				// leave is unknown (ShiftDaySchedule.LeaveUnavailable), not that nobody is on leave.
				Logging.LogException(ex, "Roster: off-duty leave could not be read.");
				return null;
			}
		}

		private List<ShiftDaySchedule> BuildSchedules(RosterData data, DateTime nowUtc, Func<ShiftDay, (DateTime StartUtc, DateTime EndUtc), bool> include)
		{
			var schedules = new List<ShiftDaySchedule>();
			foreach (var shift in data.Shifts)
			{
				data.DaysByShift.TryGetValue(shift.ShiftId, out var days);
				foreach (var day in (days ?? new List<ShiftDay>()).Where(x => x != null))
				{
					if (!include(day, ShiftTimes.UtcWindow(day, shift, data.Department)))
						continue;

					var schedule = RosterResolver.BuildDay(shift, day, data.Signups, data.Trades, data.Roles, data.Leave, data.Department, nowUtc, data.Members);
					schedule.LeaveUnavailable = data.LeaveUnavailable;
					schedules.Add(schedule);
				}
			}

			return schedules;
		}

		private async Task<List<RosterSegment>> LoadStaticSegmentsAsync(RosterData data, DateTime localFrom, DateTime localTo, DateTime nowUtc)
		{
			try
			{
				var staffing = await _shiftStaffingService.Value.GetStaffingForRangeAsync(data.Department.DepartmentId, localFrom, localTo, workshiftsOnly: true);
				if (staffing != null && staffing.Count > 0)
					await EnsureMembersAsync(data);
				var segments = RosterResolver.StaticSegments(staffing, data.Department, data.Members, data.Leave, nowUtc);
				if (segments.Count == 0 || data.LeaveUnavailable)
					return segments;

				// Static workshift days come from unit staffing, not the shift definitions the leave range was sized by (ShiftTimes.LookBackDays),
				// and a static-only roster read no leave at all. An upcoming day is off when leave covers any part of it
				// (MemberLeaveRules.IsOffDutyForWindow), so leave must cover every static window: widen the read when one reaches past it.
				var needFrom = Min(segments.Min(x => x.StartsOnUtc), nowUtc);
				var needTo = Max(segments.Max(x => x.EndsOnUtc), nowUtc).AddMinutes(1);
				var read = data.LeaveRangeUtc;
				if (read.HasValue && read.Value.FromUtc <= needFrom && read.Value.ToUtc >= needTo)
					return segments;

				var leaveFrom = read.HasValue ? Min(read.Value.FromUtc, needFrom) : needFrom;
				var leaveTo = read.HasValue ? Max(read.Value.ToUtc, needTo) : needTo;
				var leave = await LoadLeaveAsync(data.Department.DepartmentId, leaveFrom, leaveTo);
				if (leave == null)
					return segments; // logged; the leave already read still marked them

				data.Leave = leave;
				data.LeaveRangeUtc = (leaveFrom, leaveTo);
				return RosterResolver.StaticSegments(staffing, data.Department, data.Members, data.Leave, nowUtc);
			}
			catch (Exception ex)
			{
				throw new RosterUnavailableException(data.Department.DepartmentId, ex);
			}
		}

		private async Task<List<RosterSegment>> LoadDispatcherSegmentsAsync(RosterData data, DateTime fromUtc, DateTime toUtc)
		{
			try
			{
				var windows = await _shiftDispatchersService.Value.GetDutyWindowsAsync(data.Department.DepartmentId, fromUtc, toUtc);
				if (windows != null && windows.Count > 0)
					await EnsureMembersAsync(data);
				return RosterResolver.DispatcherSegments(windows, data.Department.DepartmentId, data.Members);
			}
			catch (Exception ex)
			{
				throw new RosterUnavailableException(data.Department.DepartmentId, ex);
			}
		}

		/// <summary>
		/// SM4 partial, holdover and early-relief segments (SF-35) while the Shifts.Availability flag is on: one read of the adjustments on the
		/// loaded days, applied by <see cref="RosterResolver.ApplyAdjustments"/>. A holdover of a day that ended before the window (or an early
		/// relief of one starting after it) is built from that day's own roster, then kept only where it overlaps the window. Advisory: a
		/// failed read is logged and the roster resolves without adjustments.
		/// </summary>
		private async Task<List<RosterSegment>> ApplySegmentAdjustmentsAsync(RosterData data, List<ShiftDaySchedule> schedules, List<RosterSegment> segments,
			DateTime fromUtc, DateTime toUtc, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (_segmentAdjustments == null || _featureToggles == null || data?.Department == null || data.DaysByShift.Count == 0)
				return segments;

			var departmentId = data.Department.DepartmentId;
			try
			{
				if (!await _featureToggles.Value.IsEnabledAsync(FeatureFlagKeys.ShiftsAvailability, departmentId, true))
					return segments;

				var dayIds = data.DaysByShift.Values.SelectMany(x => x).Where(x => x != null).Select(x => x.ShiftDayId).Distinct().ToList();
				var adjustments = (await _segmentAdjustments.GetForShiftDaysAsync(departmentId, dayIds) ?? new List<ShiftSegmentAdjustment>())
					.Where(x => x != null && !x.IsDeleted && x.DepartmentId == departmentId).ToList();
				if (adjustments.Count == 0)
					return segments;

				// The adjusted days that are outside the window still lend their roster to a holdover or early relief inside it.
				var resolved = new HashSet<int>(schedules.Where(x => x?.Day != null).Select(x => x.Day.ShiftDayId));
				var context = new List<RosterSegment>();
				foreach (var shift in data.Shifts)
				{
					if (!data.DaysByShift.TryGetValue(shift.ShiftId, out var days))
						continue;
					foreach (var day in days.Where(d => d != null && !resolved.Contains(d.ShiftDayId) && adjustments.Any(a => a.ShiftDayId == d.ShiftDayId)))
					{
						var schedule = RosterResolver.BuildDay(shift, day, data.Signups, data.Trades, data.Roles, data.Leave, data.Department, nowUtc, data.Members);
						context.AddRange(RosterResolver.SegmentsOf(schedule, departmentId));
					}
				}

				var adjusted = RosterResolver.ApplyAdjustments(segments.Concat(context).ToList(), adjustments);
				var contextSet = new HashSet<RosterSegment>(context);
				var result = new List<RosterSegment>();
				foreach (var segment in adjusted)
				{
					var changed = segment.Source == RosterSegmentSources.Partial || segment.Source == RosterSegmentSources.Holdover ||
					              segment.Source == RosterSegmentSources.EarlyRelief;
					if (contextSet.Contains(segment) && !changed)
						continue;
					if (changed)
					{
						if (!(segment.StartsOnUtc <= toUtc && segment.EndsOnUtc > fromUtc))
							continue;
						if (data.Members != null && !data.Members.IsCurrent(segment.UserId))
							continue;
						segment.IsHiddenMember = data.Members != null && data.Members.IsHidden(segment.UserId);
						// Leave is judged on the adjusted window (a holdover past the day's end can run into leave the day did not).
						if (!data.LeaveUnavailable && data.Leave != null)
							segment.OnLeave = MemberLeaveRules.IsOffDutyForWindow(data.Leave, segment.UserId, segment.StartsOnUtc, segment.EndsOnUtc, nowUtc);
					}
					result.Add(segment);
				}
				return result;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Roster: segment adjustments for department {departmentId} could not be read; resolved without them.");
				return segments;
			}
		}

		#endregion Loading

		#region Checks

		private async Task ApplyChecksAsync(RosterData data, List<ShiftDaySchedule> schedules, RosterChecks checks, CancellationToken cancellationToken)
		{
			if (schedules == null || schedules.Count == 0 || checks == RosterChecks.None)
				return;

			if ((checks & RosterChecks.Certifications) != 0)
				await ApplyCertificationChecksAsync(data, schedules);

			if ((checks & RosterChecks.Conflicts) != 0 && !data.Policy.HideConflicts)
			{
				var segments = schedules.SelectMany(x => RosterResolver.SegmentsOf(x, data.Department.DepartmentId)).ToList();
				if (data.Policy.StaticCrewsOnDuty && schedules.Count > 0)
				{
					try
					{
						var from = schedules.Min(x => x.StartsOnUtc);
						var to = schedules.Max(x => x.EndsOnUtc);
						segments.AddRange((await LoadStaticSegmentsAsync(data, from.TimeConverter(data.Department).Date.AddDays(-1), to.TimeConverter(data.Department).AddDays(1), DateTime.UtcNow))
							.Where(x => x.StartsOnUtc < to && x.EndsOnUtc > from));
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, "Roster: static crews could not be read for the overlap check.");
					}
				}

				RosterResolver.DetectConflicts(segments, await LoadExternalConflictsAsync(data.Department.DepartmentId, segments, cancellationToken));
				foreach (var schedule in schedules)
					RosterResolver.CopyConflicts(schedule, segments);
			}
		}

		/// <summary>
		/// Certification currency for the roles a member fills on a day (SF-21, warn): a member holding a role that the day's group requires,
		/// where that role has certification requirements the member does not meet on the day, gets a warning. Advisory: a failure is logged.
		/// </summary>
		private async Task ApplyCertificationChecksAsync(RosterData data, List<ShiftDaySchedule> schedules)
		{
			if (data.Policy.Qualification == RosterQualificationModes.Off)
				return;

			try
			{
				var departmentId = data.Department.DepartmentId;
				var requirements = await _certificationService.Value.GetAllRoleRequirementsAsync(departmentId) ?? new List<PersonnelRoleCertificationRequirement>();
				if (requirements.Count == 0)
					return;

				var rolesWithRequirements = new HashSet<int>(requirements.Select(x => x.PersonnelRoleId));
				var roles = new Dictionary<string, List<PersonnelRole>>(data.Roles ?? new Dictionary<string, List<PersonnelRole>>(), StringComparer.OrdinalIgnoreCase);
				var checks = new List<(ShiftDaySchedule Schedule, ShiftDayRosterEntry Entry, int RoleId)>();

				foreach (var schedule in schedules)
				{
					foreach (var entry in schedule.Roster.Where(x => x != null && !string.IsNullOrWhiteSpace(x.UserId)))
					{
						var group = entry.DepartmentGroupId.HasValue
							? schedule.Shift.Groups?.FirstOrDefault(g => g != null && g.DepartmentGroupId == entry.DepartmentGroupId.Value)
							: null;
						var required = new HashSet<int>((group?.Roles ?? new List<ShiftGroupRole>()).Where(r => r != null && r.Required > 0).Select(r => r.PersonnelRoleId));
						if (required.Count == 0 || !roles.TryGetValue(entry.UserId, out var memberRoles) || memberRoles == null)
							continue;

						foreach (var roleId in memberRoles.Where(r => r != null).Select(r => r.PersonnelRoleId).Distinct()
							         .Where(r => required.Contains(r) && rolesWithRequirements.Contains(r)))
							checks.Add((schedule, entry, roleId));
					}
				}

				if (checks.Count == 0)
					return;

				var userIds = checks.Select(x => x.Entry.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				var records = await _certificationService.Value.GetCertificationsForDepartmentAsync(departmentId, userIds) ?? new List<PersonnelCertification>();
				var recordsByUser = records.Where(x => x?.UserId != null).GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
					.ToDictionary(g => g.Key, g => (IReadOnlyList<PersonnelCertification>)g.ToList(), StringComparer.OrdinalIgnoreCase);
				var types = (await _certificationService.Value.GetAllCertificationTypesByDepartmentAsync(departmentId) ?? new List<DepartmentCertificationType>())
					.GroupBy(x => x.DepartmentCertificationTypeId).ToDictionary(g => g.Key, g => g.First());
				var settings = await _certificationService.Value.GetCertificationSettingsAsync(departmentId);

				foreach (var (schedule, entry, roleId) in checks)
				{
					recordsByUser.TryGetValue(entry.UserId, out var mine);
					var evaluation = CertificationRequirementEvaluator.Evaluate(roleId, entry.UserId, requirements, mine ?? Array.Empty<PersonnelCertification>(), types,
						settings, schedule.Day.Day.Date);
					if (evaluation.Qualified)
						continue;

					entry.CertificationWarnings = entry.CertificationWarnings ?? new List<RosterCertificationWarning>();
					if (entry.CertificationWarnings.Any(x => x.RoleId == roleId))
						continue;

					entry.CertificationWarnings.Add(new RosterCertificationWarning
					{
						RoleId = roleId,
						Reason = string.Join(", ", (evaluation.Violations ?? new List<CertificationRequirementOutcome>())
							.Select(x => x.TypeCode ?? x.TypeName ?? x.DepartmentCertificationTypeId.ToString()).Distinct())
					});
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Roster: certification checks could not run.");
			}
		}

		/// <summary>
		/// The members' deployments, calendar items (signed up or required) and enrolled class sessions overlapping their segments (SF-22, warn).
		/// Each source is advisory: a failed read is logged and skipped.
		/// </summary>
		private async Task<List<(string UserId, RosterConflict Item)>> LoadExternalConflictsAsync(int departmentId, List<RosterSegment> segments,
			CancellationToken cancellationToken)
		{
			var items = new List<(string UserId, RosterConflict Item)>();
			var confirmed = (segments ?? new List<RosterSegment>()).Where(x => x != null && x.State == RosterSegmentStates.Confirmed && !string.IsNullOrWhiteSpace(x.UserId)).ToList();
			if (confirmed.Count == 0)
				return items;

			var userIds = new HashSet<string>(confirmed.Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);
			var fromUtc = confirmed.Min(x => x.StartsOnUtc);
			var toUtc = confirmed.Max(x => x.EndsOnUtc);

			try
			{
				var seats = ((await _deploymentPersonnelRepository.GetActiveAssignmentsForUsersAsync(departmentId, userIds, fromUtc, toUtc, null))
					?? Enumerable.Empty<DeploymentPersonnel>()).Where(x => x?.UserId != null).ToList();
				if (seats.Count > 0)
				{
					var deployments = ((await _deploymentRepository.GetByIdsAsync(departmentId, seats.Select(x => x.DeploymentId).Distinct()))
						?? Enumerable.Empty<Deployment>()).Where(x => x != null).ToDictionary(x => x.DeploymentId, StringComparer.OrdinalIgnoreCase);
					foreach (var seat in seats)
					{
						deployments.TryGetValue(seat.DeploymentId ?? string.Empty, out var deployment);
						var start = deployment?.StartOn ?? seat.AddedOn;
						var end = deployment?.EndOn ?? seat.RemovedOn ?? toUtc;
						if (end <= start)
							end = toUtc;
						items.Add((seat.UserId, new RosterConflict
						{
							Kind = RosterConflictKinds.Deployment,
							SubjectId = seat.DeploymentId,
							Label = deployment?.Name,
							StartsOnUtc = DateTime.SpecifyKind(start, DateTimeKind.Utc),
							EndsOnUtc = DateTime.SpecifyKind(end, DateTimeKind.Utc)
						}));
					}
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Roster: deployments could not be read for the overlap check.");
			}

			try
			{
				foreach (var item in (await _calendarService.Value.GetAllCalendarItemsForDepartmentInRangeAsync(departmentId, fromUtc, toUtc) ?? new List<CalendarItem>())
					         .Where(x => x != null && !x.IsAllDay && x.End > x.Start && x.Attendees != null))
				{
					foreach (var attendee in item.Attendees.Where(a => a?.UserId != null && userIds.Contains(a.UserId) &&
					                                                    (a.AttendeeType == 1 || a.AttendeeType == 2)))
					{
						items.Add((attendee.UserId, new RosterConflict
						{
							Kind = RosterConflictKinds.CalendarItem,
							SubjectId = item.CalendarItemId.ToString(),
							Label = item.Title,
							StartsOnUtc = DateTime.SpecifyKind(item.Start, DateTimeKind.Utc),
							EndsOnUtc = DateTime.SpecifyKind(item.End, DateTimeKind.Utc)
						}));
					}
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Roster: calendar items could not be read for the overlap check.");
			}

			try
			{
				foreach (var booking in await _trainingBookings.Value.GetBookingsAsync(departmentId, fromUtc, toUtc, userIds) ?? new List<RosterTrainingBooking>())
				{
					if (booking?.UserId == null || booking.EndsOnUtc <= booking.StartsOnUtc)
						continue;

					items.Add((booking.UserId, new RosterConflict
					{
						Kind = RosterConflictKinds.TrainingSession,
						SubjectId = booking.SessionId.ToString(),
						Label = booking.Title,
						StartsOnUtc = DateTime.SpecifyKind(booking.StartsOnUtc, DateTimeKind.Utc),
						EndsOnUtc = DateTime.SpecifyKind(booking.EndsOnUtc, DateTimeKind.Utc)
					}));
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Roster: class sessions could not be read for the overlap check.");
			}

			return items;
		}

		#endregion Checks

		private async Task<string> GetVersionAsync(int departmentId)
		{
			try
			{
				return await _cacheProvider.GetOrAddStringAsync(string.Format(VersionKey, departmentId), NewVersion(), VersionLength);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Reading the roster cache version for department {departmentId} failed.");
				return null;
			}
		}

		private static string NewVersion() => Guid.NewGuid().ToString("N");

		private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;

		private static DateTime Max(DateTime a, DateTime b) => a >= b ? a : b;
	}
}
