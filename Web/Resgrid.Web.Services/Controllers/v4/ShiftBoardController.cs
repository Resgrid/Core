using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Providers.Claims;
using Resgrid.Web.Helpers;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.ShiftBoard;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;
using LaborRuleApi = Resgrid.Web.Services.Controllers.v4.LaborRulesController;
using ShiftsApi = Resgrid.Web.Services.Controllers.v4.ShiftsController;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// The roster board (Shifts SM2, shifts plan §5.3): reads shift days over a department-local range with groups, role needs, seats, the
	/// members on each day and their resolver segments; and changes a day's roster (assign, move, remove, seat) for the groups the caller
	/// supervises. The web board and the Omni day board use it. Behind the Shifts.Workspace flag (staged rollout).
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class ShiftBoardController : V4AuthenticatedApiControllerbase
	{
		/// <summary>Longest range one board read covers (a month view).</summary>
		public const int MaxRangeDays = 31;

		/// <summary>Seats are evaluated per day; a range read includes them up to this many days.</summary>
		public const int MaxPositionDays = 7;

		/// <summary>And up to this many shift days.</summary>
		public const int MaxPositionShiftDays = 60;

		private readonly IShiftsService _shiftsService;
		private readonly IRosterService _rosterService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IAuthorizationService _authorizationService;
		private readonly IShiftPositionsService _positionsService;
		private readonly ILaborRulesService _laborRulesService;
		private readonly IUnitsService _unitsService;
		private readonly IWorkShiftsService _workShiftsService;
		private readonly IFeatureToggleService _featureToggleService;
		private readonly IShiftRosterChangesService _rosterChangesService;

		public ShiftBoardController(IShiftsService shiftsService, IRosterService rosterService, IDepartmentsService departmentsService,
			IDepartmentGroupsService departmentGroupsService, IPersonnelRolesService personnelRolesService, IAuthorizationService authorizationService,
			IShiftPositionsService positionsService, ILaborRulesService laborRulesService, IUnitsService unitsService, IWorkShiftsService workShiftsService,
			IFeatureToggleService featureToggleService, IShiftRosterChangesService rosterChangesService)
		{
			_rosterChangesService = rosterChangesService;
			_shiftsService = shiftsService;
			_rosterService = rosterService;
			_departmentsService = departmentsService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_authorizationService = authorizationService;
			_positionsService = positionsService;
			_laborRulesService = laborRulesService;
			_unitsService = unitsService;
			_workShiftsService = workShiftsService;
			_featureToggleService = featureToggleService;
		}

		#region Reads

		/// <summary>
		/// The board for department-local days <paramref name="start"/>..<paramref name="end"/> (inclusive, at most 31 days; default today
		/// and the next 6 days), optionally one shift and one group.
		/// </summary>
		[HttpGet("GetBoard")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<ShiftBoardResult>> GetBoard(string start = null, string end = null, int? shiftId = null, int? groupId = null,
			CancellationToken cancellationToken = default)
		{
			if (!await IsWorkspaceOnAsync())
				return NotFound();

			var result = new ShiftBoardResult();
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var today = department != null ? DateTime.UtcNow.TimeConverter(department).Date : DateTime.UtcNow.Date;

			if (department == null || !TryGetRange(start, end, today, out var startDate, out var endDate))
				return Failure(result);

			try
			{
				result.Data = await BuildAsync(department, startDate, endDate, shiftId > 0 ? shiftId : null, groupId > 0 ? groupId : null, null,
					RosterChecks.None, cancellationToken);
			}
			catch (RosterUnavailableException)
			{
				// SF-13: a failed read is never an empty board.
				return Failure(result);
			}

			result.PageSize = result.Data.Days.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>One shift day on the board, with certification and conflict checks and its seats.</summary>
		[HttpGet("GetBoardDay")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<ShiftBoardResult>> GetBoardDay(int shiftDayId, CancellationToken cancellationToken = default)
		{
			if (!await IsWorkspaceOnAsync())
				return NotFound();

			var result = new ShiftBoardResult();
			var day = await GetDepartmentShiftDayAsync(shiftDayId);
			var department = day == null ? null : await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

			if (day == null || department == null)
			{
				result.Status = ResponseHelper.NotFound;
				ResponseHelper.PopulateV4ResponseData(result);
				return result;
			}

			try
			{
				result.Data = await BuildAsync(department, day.Day.Date, day.Day.Date, day.ShiftId, null, day.ShiftDayId, RosterChecks.All, cancellationToken);
			}
			catch (RosterUnavailableException)
			{
				return Failure(result);
			}

			result.PageSize = result.Data.Days.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		#endregion Reads

		#region Writes

		/// <summary>Puts a member on a shift day (this day only) or on the standing roster from this day on.</summary>
		[HttpPost("AssignMember")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<ShiftBoardActionResult>> AssignMember(BoardAssignInput input, CancellationToken cancellationToken)
		{
			if (input == null || String.IsNullOrWhiteSpace(input.UserId))
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (!IsKnownScope(input.Scope))
				return await ActionAsync("invalid_scope", input.ShiftDayId);

			var target = await GetTargetAsync(input.ShiftDayId, cancellationToken);
			if (target.Error != null)
				return await ActionAsync(target.Error, input.ShiftDayId);

			var groupId = input.GroupId > 0 ? input.GroupId : null;
			if (!target.Scope.CanManageShiftGroup(target.Shift, groupId))
				return await ActionAsync("not_allowed", input.ShiftDayId);

			if (input.Scope == (int)BoardChangeScopes.FromThisDayOn)
				return await FromThisDayOnAsync(target, RosterChange.Add(input.UserId, groupId), input.LaborRuleReason, null, cancellationToken);

			var gate = await LaborRuleGateAsync(input.ShiftDayId, input.UserId, input.LaborRuleReason, cancellationToken);
			if (!gate.Proceeds)
				return await RefusalAsync(gate, input.ShiftDayId);

			var assigned = await _shiftsService.AssignUserToShiftDayAsync(input.ShiftDayId, input.UserId, groupId, UserId, cancellationToken);
			if (!assigned.Success)
				return await ActionAsync(ShiftsApi.ToErrorCode(assigned.Error), input.ShiftDayId);

			await _laborRulesService.CompleteGateAsync(gate, UserId, cancellationToken);
			return await ActionAsync(null, input.ShiftDayId, assigned.Item?.ShiftSignupId.ToString(CultureInfo.InvariantCulture), gate);
		}

		/// <summary>Moves a member from one group to another on a shift day (this day only).</summary>
		[HttpPost("MoveMember")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<ShiftBoardActionResult>> MoveMember(BoardMoveInput input, CancellationToken cancellationToken)
		{
			if (input == null || String.IsNullOrWhiteSpace(input.UserId))
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (!IsKnownScope(input.Scope))
				return await ActionAsync("invalid_scope", input.ShiftDayId);

			var target = await GetTargetAsync(input.ShiftDayId, cancellationToken);
			if (target.Error != null)
				return await ActionAsync(target.Error, input.ShiftDayId);

			var fromGroupId = input.FromGroupId > 0 ? input.FromGroupId : null;
			var toGroupId = input.ToGroupId > 0 ? input.ToGroupId : null;
			if (fromGroupId == toGroupId)
				return await ActionAsync("invalid_request", input.ShiftDayId);

			var entries = target.Schedule.Roster.Where(x => SameUser(x.UserId, input.UserId)).ToList();
			if (!entries.Any(x => x.DepartmentGroupId == fromGroupId))
				return await ActionAsync("not_on_shift", input.ShiftDayId);

			// The move takes the member out of the from-group only (a removal there) and puts them in the to-group: the caller manages both.
			if (!target.Scope.CanManageShiftGroup(target.Shift, fromGroupId) || !target.Scope.CanManageShiftGroup(target.Shift, toGroupId))
				return await ActionAsync("not_allowed", input.ShiftDayId);

			if (input.Scope == (int)BoardChangeScopes.FromThisDayOn)
				return await FromThisDayOnAsync(target, RosterChange.Move(input.UserId, fromGroupId, toGroupId), input.LaborRuleReason, input.Note,
					cancellationToken);

			var gate = await LaborRuleGateAsync(input.ShiftDayId, input.UserId, input.LaborRuleReason, cancellationToken);
			if (!gate.Proceeds)
				return await RefusalAsync(gate, input.ShiftDayId);

			var moved = await _shiftsService.MoveUserOnShiftDayAsync(input.ShiftDayId, input.UserId, fromGroupId, toGroupId, UserId, input.Note, cancellationToken);
			if (!moved.Success)
				return await ActionAsync(ShiftsApi.ToErrorCode(moved.Error), input.ShiftDayId);

			await _laborRulesService.CompleteGateAsync(gate, UserId, cancellationToken);
			return await ActionAsync(null, input.ShiftDayId, moved.Item?.ShiftSignupId.ToString(CultureInfo.InvariantCulture), gate);
		}

		/// <summary>Takes a member off a shift day (this day only) or off the standing roster from this day on.</summary>
		[HttpPost("RemoveMember")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<ShiftBoardActionResult>> RemoveMember(BoardRemoveInput input, CancellationToken cancellationToken)
		{
			if (input == null || String.IsNullOrWhiteSpace(input.UserId))
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			if (!IsKnownScope(input.Scope))
				return await ActionAsync("invalid_scope", input.ShiftDayId);

			var target = await GetTargetAsync(input.ShiftDayId, cancellationToken);
			if (target.Error != null)
				return await ActionAsync(target.Error, input.ShiftDayId);

			// With a group: that group's entry only; without: every entry the member has on the day.
			var groupId = input.GroupId > 0 ? input.GroupId : null;
			var entries = target.Schedule.Roster.Where(x => SameUser(x.UserId, input.UserId) && (!input.GroupId.HasValue || x.DepartmentGroupId == groupId)).ToList();
			if (!entries.Any())
				return await ActionAsync("not_on_shift", input.ShiftDayId);

			if (!entries.All(x => target.Scope.CanManageShiftGroup(target.Shift, x.DepartmentGroupId)))
				return await ActionAsync("not_allowed", input.ShiftDayId);

			if (input.Scope == (int)BoardChangeScopes.FromThisDayOn)
				return await FromThisDayOnAsync(target, RosterChange.Remove(input.UserId, input.GroupId.HasValue ? groupId : null), null, input.Note,
					cancellationToken);

			var removed = input.GroupId.HasValue
				? await _shiftsService.RemoveUserFromShiftDayGroupAsync(input.ShiftDayId, input.UserId, groupId, UserId, input.Note, cancellationToken)
				: await _shiftsService.RemoveUserFromShiftDayAsync(input.ShiftDayId, input.UserId, UserId, input.Note, cancellationToken);
			return await ActionAsync(removed.Success ? null : ShiftsApi.ToErrorCode(removed.Error), input.ShiftDayId);
		}

		/// <summary>
		/// Puts a member on a shift day in a seat's group (this day only) so the seat evaluator seats them. A member already on the day in the
		/// seat's group is left as is.
		/// </summary>
		[HttpPost("AssignSeat")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<ShiftBoardActionResult>> AssignSeat(BoardSeatInput input, CancellationToken cancellationToken)
		{
			if (input == null || String.IsNullOrWhiteSpace(input.UserId) || input.ShiftPositionId <= 0)
				return BadRequest();

			if (!await IsWorkspaceOnAsync())
				return NotFound();

			var target = await GetTargetAsync(input.ShiftDayId, cancellationToken);
			if (target.Error != null)
				return await ActionAsync(target.Error, input.ShiftDayId);

			var positions = await _positionsService.GetPositionsAsync(DepartmentId, target.Shift.ShiftId) ?? new List<ShiftPosition>();
			var position = positions.FirstOrDefault(x => x != null && x.ShiftPositionId == input.ShiftPositionId && !x.IsDeleted && x.DepartmentId == DepartmentId);
			if (position == null)
				return await ActionAsync("not_found", input.ShiftDayId);

			if (!target.Scope.CanManageShiftGroup(target.Shift, position.DepartmentGroupId))
				return await ActionAsync("not_allowed", input.ShiftDayId);

			if (target.Schedule.Roster.Any(x => SameUser(x.UserId, input.UserId) && x.DepartmentGroupId == position.DepartmentGroupId && x.IsOnDuty()))
				return await ActionAsync(null, input.ShiftDayId);

			var gate = await LaborRuleGateAsync(input.ShiftDayId, input.UserId, input.LaborRuleReason, cancellationToken);
			if (!gate.Proceeds)
				return await RefusalAsync(gate, input.ShiftDayId);

			var assigned = await _shiftsService.AssignUserToShiftDayAsync(input.ShiftDayId, input.UserId, position.DepartmentGroupId, UserId, cancellationToken);
			if (!assigned.Success)
				return await ActionAsync(ShiftsApi.ToErrorCode(assigned.Error), input.ShiftDayId);

			await _laborRulesService.CompleteGateAsync(gate, UserId, cancellationToken);
			return await ActionAsync(null, input.ShiftDayId, assigned.Item?.ShiftSignupId.ToString(CultureInfo.InvariantCulture), gate);
		}

		#endregion Writes

		#region Building

		private sealed class Target
		{
			public string Error { get; init; }
			public Shift Shift { get; init; }
			public ShiftDaySchedule Schedule { get; init; }
			public ShiftManagementScope Scope { get; init; }
		}

		private async Task<Target> GetTargetAsync(int shiftDayId, CancellationToken cancellationToken)
		{
			var day = await GetDepartmentShiftDayAsync(shiftDayId);
			if (day == null)
				return new Target { Error = "not_found" };

			var schedule = await _shiftsService.GetShiftDayScheduleAsync(shiftDayId);
			if (schedule?.Shift == null || schedule.Shift.DepartmentId != DepartmentId)
				return new Target { Error = "not_found" };

			var scope = await _authorizationService.GetShiftManagementScopeAsync(UserId, DepartmentId) ?? ShiftManagementScope.None();
			if (!scope.CanSuperviseShift(schedule.Shift))
				return new Target { Error = "not_allowed" };

			if (schedule.EndsOnUtc != default && schedule.EndsOnUtc <= DateTime.UtcNow)
				return new Target { Error = "day_in_past" };

			return new Target { Shift = schedule.Shift, Schedule = schedule, Scope = scope };
		}

		private async Task<ShiftBoardData> BuildAsync(Department department, DateTime startDate, DateTime endDate, int? shiftId, int? groupId,
			int? shiftDayId, RosterChecks checks, CancellationToken cancellationToken)
		{
			var fromUtc = DateTime.SpecifyKind(startDate.Date, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
			var toUtc = DateTime.SpecifyKind(endDate.Date.AddDays(1), DateTimeKind.Unspecified).DepartmentLocalToUtc(department);

			// One resolver read for the whole window (SM1): the days for needs and the roster entries, the segments for partial, holdover and
			// early relief windows and static crews. Static crews come only from a read that is not narrowed to one shift.
			var window = await _rosterService.ResolveAsync(DepartmentId, fromUtc, toUtc,
				new RosterResolveOptions { Checks = checks, ShiftId = shiftDayId.HasValue ? shiftId : null }, cancellationToken);

			var scope = await _authorizationService.GetShiftManagementScopeAsync(UserId, DepartmentId) ?? ShiftManagementScope.None();
			var lookups = new BoardLookups
			{
				Department = department,
				Scope = scope,
				UserId = UserId,
				NowUtc = DateTime.UtcNow,
				Names = ToNames(await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)),
				Groups = (await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
					.Where(x => x != null).GroupBy(x => x.DepartmentGroupId).ToDictionary(x => x.Key, x => x.First()),
				Roles = (await _personnelRolesService.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>())
					.Where(x => x != null).GroupBy(x => x.PersonnelRoleId).ToDictionary(x => x.Key, x => x.First()),
				RolesByUser = ToRolesByUser(await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(DepartmentId)),
				Shifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>()
			};

			if (scope.IsSupervisor)
				lookups.Members = await _departmentsService.GetAllMembersForDepartmentAsync(DepartmentId) ?? new List<DepartmentMember>();

			// The names list is cached for a day, the members and the roster are not: a member added (or whose profile was written) since the
			// list was cached has no name, so the pool would leave them out and their roster rows would read blank. One fresh read repairs the
			// cached list for every later reader.
			var named = (window?.Segments ?? new List<RosterSegment>()).Where(s => s != null).Select(s => s.UserId)
				.Concat((lookups.Members ?? new List<DepartmentMember>()).Where(ShiftBoardMapper.InPool).Select(m => m.UserId));
			if (named.Any(id => !String.IsNullOrWhiteSpace(id) && lookups.NameFor(id) == null))
			{
				_departmentsService.InvalidatePersonnelNamesInCache(DepartmentId);
				lookups.Names = ToNames(await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId));
			}

			var data = ShiftBoardMapper.Map(window, lookups, startDate, endDate, shiftId, groupId, shiftDayId);

			// The requested shift with no day in the range still shows its groups (an empty board to fill).
			if (shiftId.HasValue && data.Shifts.All(x => x.ShiftId != shiftId.Value))
			{
				var shift = await _shiftsService.GetShiftByIdAsync(shiftId.Value);
				if (shift != null && shift.DepartmentId == DepartmentId)
					data.Shifts.Add(ShiftBoardMapper.MapShift(shift, lookups));
			}

			if (data.StaticCrewsOnDuty && data.StaticCrews.Count > 0)
			{
				var workshifts = (await _workShiftsService.GetAllWorkshiftsByDepartmentAsync(DepartmentId) ?? new List<Workshift>())
					.Where(x => x != null && !String.IsNullOrWhiteSpace(x.WorkshiftId)).GroupBy(x => x.WorkshiftId, StringComparer.OrdinalIgnoreCase)
					.ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
				var units = (await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId) ?? new List<Unit>())
					.Where(x => x != null).GroupBy(x => x.UnitId).ToDictionary(x => x.Key, x => x.First().Name);
				ShiftBoardMapper.NameStaticCrews(data.StaticCrews, workshifts, units);
			}

			// Seats (SM3) per day: a day read, or a short range.
			var dayCount = (endDate.Date - startDate.Date).Days + 1;
			if (shiftDayId.HasValue || (dayCount <= MaxPositionDays && data.Days.Count <= MaxPositionShiftDays))
			{
				foreach (var day in data.Days)
				{
					var positions = await _positionsService.EvaluateDayAsync(DepartmentId, day.ShiftDayId);
					if (positions == null)
						continue;

					data.PositionsIncluded = true;
					day.RequiredShortfall = positions.RequiredShortfall;
					day.Positions = positions.Positions.Where(x => x?.Position != null).Select(ShiftBoardMapper.MapPosition).ToList();
				}
			}

			return data;
		}

		#endregion Building

		#region Helpers

		private async Task<bool> IsWorkspaceOnAsync()
		{
			try
			{
				return await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, true);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "The Shifts.Workspace flag could not be read for the roster board.");
				return false;
			}
		}

		private async Task<ShiftDay> GetDepartmentShiftDayAsync(int shiftDayId)
		{
			if (shiftDayId <= 0)
				return null;

			var day = await _shiftsService.GetShiftDayByIdAsync(shiftDayId);
			if (day == null)
				return null;

			var shift = day.Shift ?? await _shiftsService.GetShiftByIdAsync(day.ShiftId);
			return shift != null && shift.DepartmentId == DepartmentId ? day : null;
		}

		/// <summary>
		/// From this day on (VS9): the change goes to the effective-dated standing roster from the day, through the roster-change service
		/// (labor rules over the next 28 days, audits, realtime). It edits the standing roster, so it needs Shift_Update as Edit Shift does.
		/// </summary>
		private async Task<ActionResult<ShiftBoardActionResult>> FromThisDayOnAsync(Target target, RosterChange change, string laborRuleReason, string note,
			CancellationToken cancellationToken)
		{
			var shiftDayId = target.Schedule.Day.ShiftDayId;
			if (!User.HasClaim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update))
				return await ActionAsync("not_allowed", shiftDayId);

			var actor = new RosterChangeActor
			{
				DepartmentId = DepartmentId,
				UserId = UserId,
				Scope = target.Scope,
				IpAddress = RequestIp(),
				UserAgent = HttpContext?.Request?.Headers["User-Agent"].ToString()
			};
			var request = new RosterChangeRequest
			{
				ShiftId = target.Shift.ShiftId,
				Scope = RosterChangeScopes.FromThisDayOn,
				Dates = new List<DateTime> { target.Schedule.Day.Day.Date },
				Changes = new List<RosterChange> { change },
				LaborRuleReason = laborRuleReason,
				Note = note
			};

			var outcome = await _rosterChangesService.ApplyBulkAsync(actor, request, cancellationToken) ?? RosterChangeOutcome.Fail(null);
			var item = outcome.Items?.FirstOrDefault();
			var error = !outcome.Success ? outcome.Error
				: item != null && (item.State == RosterChangeItemStates.Skipped || item.State == RosterChangeItemStates.Blocked || item.State == RosterChangeItemStates.Failed)
					? (String.IsNullOrEmpty(item.Reason) ? "invalid_request" : item.Reason)
					: null;

			var reply = await ActionAsync(error, shiftDayId, null, outcome.LaborGate);
			reply.Value.RequiresReason = outcome.RequiresReason;
			if (outcome.LaborGate != null && (outcome.LaborGate.HasFindings || !String.IsNullOrEmpty(error)))
				reply.Value.LaborRuleFindings = LaborRuleApi.FindingsData(outcome.LaborGate);
			return reply;
		}

		private async Task<LaborRuleGate> LaborRuleGateAsync(int shiftDayId, string memberUserId, string reason, CancellationToken cancellationToken)
		{
			var input = await _laborRulesService.BuildShiftDayInputAsync(DepartmentId, shiftDayId, memberUserId, LaborRulePoints.Assign, cancellationToken);
			return input == null
				? LaborRuleGate.Open
				: await _laborRulesService.GateAsync(new[] { input }, UserId, reason, cancellationToken) ?? LaborRuleGate.Open;
		}

		private async Task<ActionResult<ShiftBoardActionResult>> RefusalAsync(LaborRuleGate gate, int shiftDayId)
		{
			var reply = await ActionAsync(ShiftsApi.LaborRuleErrorCode(gate), shiftDayId);
			reply.Value.RequiresReason = gate.Outcome == LaborRuleGateOutcomes.ReasonRequired;
			reply.Value.LaborRuleFindings = LaborRuleApi.FindingsData(gate);
			return reply;
		}

		/// <summary>The reply of a change: the error (null on success) and the day as it is now, so the board replaces it without a reload.</summary>
		private async Task<ActionResult<ShiftBoardActionResult>> ActionAsync(string error, int shiftDayId, string id = null, LaborRuleGate gate = null)
		{
			var result = new ShiftBoardActionResult
			{
				Id = id ?? "",
				ErrorCode = error ?? "",
				Status = String.IsNullOrEmpty(error) ? ResponseHelper.Success : ResponseHelper.Failure
			};

			if (gate != null && gate.HasFindings)
				result.LaborRuleFindings = LaborRuleApi.FindingsData(gate);

			if (error != "not_found")
			{
				try
				{
					var day = await GetDepartmentShiftDayAsync(shiftDayId);
					var department = day == null ? null : await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
					if (day != null && department != null)
					{
						var data = await BuildAsync(department, day.Day.Date, day.Day.Date, day.ShiftId, null, day.ShiftDayId, RosterChecks.All, CancellationToken.None);
						result.Data = data.Days.FirstOrDefault(x => x.ShiftDayId == shiftDayId);
					}
				}
				catch (RosterUnavailableException)
				{
					// The change stands; the board reloads the day itself.
				}
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>The caller's IP for the audit, or null when it cannot be told (the helper throws; a board change never fails for it).</summary>
		private string RequestIp()
		{
			try
			{
				return HttpContext?.Request == null ? null : IpAddressHelper.GetRequestIP(HttpContext.Request, true);
			}
			catch (Exception)
			{
				return null;
			}
		}

		/// <summary>A failed read carries no board, so a client never draws an empty board for a read that did not happen.</summary>
		private static ActionResult<ShiftBoardResult> Failure(ShiftBoardResult result)
		{
			result.Data = null;
			result.Status = ResponseHelper.Failure;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		private static bool IsKnownScope(int scope) => scope == (int)BoardChangeScopes.DayOnly || scope == (int)BoardChangeScopes.FromThisDayOn;

		/// <summary>Parses the department-local range: yyyy-MM-dd, end inclusive, at most <see cref="MaxRangeDays"/> days.</summary>
		public static bool TryGetRange(string start, string end, DateTime today, out DateTime startDate, out DateTime endDate)
		{
			startDate = today.Date;
			endDate = today.Date.AddDays(6);

			if (!String.IsNullOrWhiteSpace(start) && !TryParseDate(start, out startDate))
				return false;

			if (!String.IsNullOrWhiteSpace(end))
			{
				if (!TryParseDate(end, out endDate))
					return false;
			}
			else
			{
				endDate = startDate.AddDays(6);
			}

			if (endDate < startDate)
				return false;

			if (startDate < DateTime.MinValue.AddYears(1) || endDate > DateTime.MaxValue.Date.AddYears(-1))
				return false;

			return (endDate - startDate).TotalDays < MaxRangeDays;
		}

		private static bool TryParseDate(string value, out DateTime date)
		{
			if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
			{
				date = date.Date;
				return true;
			}

			return false;
		}

		private static Dictionary<string, string> ToNames(IEnumerable<PersonName> names) =>
			(names ?? Enumerable.Empty<PersonName>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId))
			.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(x => x.Key, x => x.First().Name, StringComparer.OrdinalIgnoreCase);

		private static Dictionary<string, List<int>> ToRolesByUser(Dictionary<string, List<PersonnelRole>> roles)
		{
			var result = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
			foreach (var pair in roles ?? new Dictionary<string, List<PersonnelRole>>())
			{
				if (pair.Key == null)
					continue;
				result[pair.Key] = (pair.Value ?? new List<PersonnelRole>()).Where(x => x != null).Select(x => x.PersonnelRoleId).Distinct().ToList();
			}

			return result;
		}

		private static bool SameUser(string a, string b) => String.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		#endregion Helpers
	}

	/// <summary>What the board mapper reads besides the resolved window.</summary>
	public sealed class BoardLookups
	{
		public Department Department { get; set; }
		public ShiftManagementScope Scope { get; set; } = ShiftManagementScope.None();
		public string UserId { get; set; }
		public DateTime NowUtc { get; set; }
		public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<int, DepartmentGroup> Groups { get; set; } = new Dictionary<int, DepartmentGroup>();
		public Dictionary<int, PersonnelRole> Roles { get; set; } = new Dictionary<int, PersonnelRole>();
		public Dictionary<string, List<int>> RolesByUser { get; set; } = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
		public List<Shift> Shifts { get; set; } = new List<Shift>();

		/// <summary>Department members for the pool; null for callers who do not supervise (they get only the members on the days).</summary>
		public List<DepartmentMember> Members { get; set; }

		public string NameFor(string userId) => userId != null && Names.TryGetValue(userId, out var name) ? name : null;

		public List<int> RoleIdsFor(string userId) => userId != null && RolesByUser.TryGetValue(userId, out var ids) ? ids : new List<int>();
	}

	/// <summary>Pure mapping of a resolved roster window to the board shape (unit tested).</summary>
	public static class ShiftBoardMapper
	{
		private static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

		private static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

		/// <summary>A member a supervisor can add from the pool: not deleted, disabled or waiting on an import.</summary>
		public static bool InPool(DepartmentMember member) =>
			member != null && !member.IsDeleted && member.IsDisabled != true && !member.IsImportDormant && !String.IsNullOrWhiteSpace(member.UserId);

		public static ShiftBoardData Map(RosterWindow window, BoardLookups lookups, DateTime startDate, DateTime endDate, int? shiftId, int? groupId,
			int? shiftDayId)
		{
			var scope = lookups.Scope ?? ShiftManagementScope.None();
			var data = new ShiftBoardData
			{
				Start = Day(startDate),
				End = Day(endDate),
				TimeZone = window?.TimeZone ?? lookups.Department?.TimeZone,
				Today = Day(lookups.Department != null ? lookups.NowUtc.TimeConverter(lookups.Department).Date : lookups.NowUtc.Date),
				GeneratedOnUtc = Iso(lookups.NowUtc),
				CanManage = scope.IsSupervisor,
				StaticCrewsOnDuty = (window?.Policy ?? new ShiftRosterPolicy()).StaticCrewsOnDuty
			};

			data.ShiftOptions = lookups.Shifts.Where(x => x != null)
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(x => new BoardShiftOptionData { ShiftId = x.ShiftId, Name = x.Name, Color = x.Color, AssignmentType = x.AssignmentType })
				.ToList();

			var schedules = (window?.Schedules ?? new List<ShiftDaySchedule>())
				.Where(x => x?.Day != null && x.Shift != null)
				.Where(x => x.Day.Day.Date >= startDate.Date && x.Day.Day.Date <= endDate.Date)
				.Where(x => !shiftId.HasValue || x.Shift.ShiftId == shiftId.Value)
				.Where(x => !shiftDayId.HasValue || x.Day.ShiftDayId == shiftDayId.Value)
				.Where(x => !groupId.HasValue || (x.Shift.Groups ?? new List<ShiftGroup>()).Any(g => g != null && g.DepartmentGroupId == groupId.Value))
				.OrderBy(x => x.Day.Day).ThenBy(x => x.StartsOnUtc).ThenBy(x => x.Shift.Name, StringComparer.CurrentCultureIgnoreCase)
				.ToList();

			var segments = (window?.Segments ?? new List<RosterSegment>()).Where(x => x != null).ToList();
			var onBoard = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var groupIds = new HashSet<int>();
			var roleIds = new HashSet<int>();

			foreach (var schedule in schedules)
			{
				if (data.Shifts.All(x => x.ShiftId != schedule.Shift.ShiftId))
					data.Shifts.Add(MapShift(schedule.Shift, lookups));

				var day = new BoardDayData
				{
					ShiftDayId = schedule.Day.ShiftDayId,
					ShiftId = schedule.Shift.ShiftId,
					Date = Day(schedule.Day.Day),
					StartsOnUtc = Iso(schedule.StartsOnUtc),
					EndsOnUtc = Iso(schedule.EndsOnUtc),
					IsActive = schedule.IsActive,
					IsPast = schedule.EndsOnUtc != default && schedule.EndsOnUtc <= lookups.NowUtc,
					LeaveUnavailable = schedule.LeaveUnavailable,
					OpenSlots = schedule.OpenSlots()
				};

				// Groups: every group of the shift (even empty ones, so there is somewhere to drop), then any group a member sits in.
				var dayGroups = new List<int>();
				foreach (var group in (schedule.Shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null))
					if (!dayGroups.Contains(group.DepartmentGroupId))
						dayGroups.Add(group.DepartmentGroupId);
				foreach (var entry in schedule.Roster.Where(x => x != null))
				{
					var id = entry.DepartmentGroupId ?? 0;
					if (!dayGroups.Contains(id))
						dayGroups.Add(id);
				}

				foreach (var id in dayGroups.Where(x => !groupId.HasValue || x == groupId.Value))
				{
					var dayGroup = new BoardDayGroupData { GroupId = id };
					if (schedule.Needs != null && schedule.Needs.TryGetValue(id, out var needs))
						dayGroup.Needs = needs.OrderBy(x => x.Key).Select(x => new BoardNeedData { RoleId = x.Key, Needed = Math.Max(0, x.Value) }).ToList();
					foreach (var need in dayGroup.Needs)
						roleIds.Add(need.RoleId);

					foreach (var entry in schedule.Roster.Where(x => x != null && (x.DepartmentGroupId ?? 0) == id))
					{
						// The board is an internal view, so hidden members are named as on the v4 Shifts roster; only supervisors see the flag
						// (SF-02 keeps them off shared views: links, displays, feeds).
						var mayReadChecks = scope.CanSuperviseShift(schedule.Shift) || String.Equals(entry.UserId, lookups.UserId, StringComparison.OrdinalIgnoreCase);
						var member = new BoardMemberData
						{
							UserId = entry.UserId,
							Name = lookups.NameFor(entry.UserId) ?? "",
							GroupId = id,
							Source = (int)entry.Source,
							ShiftSignupId = entry.ShiftSignupId,
							Pending = entry.ApprovalPending,
							OnLeave = entry.OnLeave,
							Hidden = entry.IsHiddenMember && scope.IsSupervisor,
							TradedFromUserId = entry.TradedFromUserId,
							RoleIds = lookups.RoleIdsFor(entry.UserId)
						};

						member.Segments = segments
							.Where(s => s.ShiftDayId == schedule.Day.ShiftDayId && String.Equals(s.UserId, entry.UserId, StringComparison.OrdinalIgnoreCase)
							            && (s.GroupId ?? 0) == id)
							.OrderBy(s => s.StartsOnUtc)
							.Select(s => new BoardSegmentData { StartsOnUtc = Iso(s.StartsOnUtc), EndsOnUtc = Iso(s.EndsOnUtc), Source = (int)s.Source })
							.ToList();

						if (mayReadChecks)
						{
							member.CertificationWarnings = (entry.CertificationWarnings ?? new List<RosterCertificationWarning>())
								.Where(w => w != null).Select(w => new BoardCertificationWarningData { RoleId = w.RoleId, Reason = w.Reason }).ToList();
							member.Conflicts = (entry.Conflicts ?? new List<RosterConflict>())
								.Where(c => c != null)
								.Select(c => new BoardConflictData { Kind = (int)c.Kind, Label = c.Label, StartsOnUtc = Iso(c.StartsOnUtc), EndsOnUtc = Iso(c.EndsOnUtc) })
								.ToList();
						}

						foreach (var role in member.RoleIds)
							roleIds.Add(role);
						onBoard.Add(entry.UserId);
						dayGroup.Members.Add(member);
					}

					dayGroup.Members = dayGroup.Members.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
					if (id > 0)
						groupIds.Add(id);
					day.Groups.Add(dayGroup);
				}

				data.Days.Add(day);
			}

			foreach (var shift in data.Shifts)
				foreach (var group in shift.Groups)
				{
					groupIds.Add(group.GroupId);
					foreach (var role in group.Roles)
						roleIds.Add(role.RoleId);
				}

			// Static crews (SF-26): the resolver's static segments, one card per static shift day; units named by the caller.
			if (data.StaticCrewsOnDuty && !shiftDayId.HasValue && !shiftId.HasValue)
			{
				foreach (var crewDay in segments.Where(x => x.Source == RosterSegmentSources.Static && !String.IsNullOrWhiteSpace(x.WorkshiftDayId))
					         .GroupBy(x => x.WorkshiftDayId, StringComparer.OrdinalIgnoreCase))
				{
					var first = crewDay.OrderBy(x => x.StartsOnUtc).First();
					var localDay = lookups.Department != null ? first.StartsOnUtc.TimeConverter(lookups.Department).Date : first.StartsOnUtc.Date;
					if (localDay < startDate.Date || localDay > endDate.Date)
						continue;

					var crew = new BoardStaticCrewDayData
					{
						WorkshiftId = first.WorkshiftId,
						WorkshiftDayId = first.WorkshiftDayId,
						Name = first.ShiftName,
						Date = Day(localDay),
						StartsOnUtc = Iso(crewDay.Min(x => x.StartsOnUtc)),
						EndsOnUtc = Iso(crewDay.Max(x => x.EndsOnUtc))
					};

					foreach (var unit in crewDay.GroupBy(x => x.UnitId ?? 0).OrderBy(x => x.Key))
					{
						crew.Units.Add(new BoardStaticUnitData
						{
							UnitId = unit.Key,
							Members = unit
								.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
								.Select(x => new BoardStaticMemberData { UserId = x.Key, Name = lookups.NameFor(x.Key) ?? "", OnLeave = x.All(s => s.OnLeave) })
								.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
								.ToList()
						});
						foreach (var member in unit)
							onBoard.Add(member.UserId);
					}

					data.StaticCrews.Add(crew);
				}

				data.StaticCrews = data.StaticCrews.OrderBy(x => x.Date, StringComparer.Ordinal).ThenBy(x => x.StartsOnUtc, StringComparer.Ordinal).ToList();
			}

			// The pool: supervisors get every active member (so they can add anyone); others only the members already on the board.
			if (lookups.Members != null)
			{
				foreach (var member in lookups.Members.Where(InPool))
				{
					if (data.Members.Any(x => String.Equals(x.UserId, member.UserId, StringComparison.OrdinalIgnoreCase)))
						continue;
					var name = lookups.NameFor(member.UserId);
					if (String.IsNullOrWhiteSpace(name))
						continue;
					data.Members.Add(PoolMember(member.UserId, name, member.IsHidden == true, lookups));
				}
			}
			else
			{
				foreach (var userId in onBoard)
					data.Members.Add(PoolMember(userId, lookups.NameFor(userId) ?? "", false, lookups));
			}

			data.Members = data.Members.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			foreach (var member in data.Members)
			{
				if (member.GroupId > 0)
					groupIds.Add(member.GroupId);
				foreach (var role in member.RoleIds)
					roleIds.Add(role);
			}

			data.Groups = groupIds.Where(x => lookups.Groups.ContainsKey(x))
				.Select(x => new BoardGroupData { GroupId = x, Name = lookups.Groups[x].Name })
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			data.Roles = roleIds.Where(x => lookups.Roles.ContainsKey(x))
				.Select(x => new BoardRoleData { RoleId = x, Name = lookups.Roles[x].Name })
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

			return data;
		}

		private static BoardPoolMemberData PoolMember(string userId, string name, bool hidden, BoardLookups lookups)
		{
			var group = lookups.Groups.Values.FirstOrDefault(g => g.Members != null && g.Members.Any(m => String.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase)));
			return new BoardPoolMemberData
			{
				UserId = userId,
				Name = name,
				GroupId = group?.DepartmentGroupId ?? 0,
				RoleIds = lookups.RoleIdsFor(userId),
				Hidden = hidden
			};
		}

		public static BoardShiftData MapShift(Shift shift, BoardLookups lookups)
		{
			var scope = lookups.Scope ?? ShiftManagementScope.None();
			var times = ShiftTimes.Resolve(shift);
			var data = new BoardShiftData
			{
				ShiftId = shift.ShiftId,
				Name = shift.Name,
				Code = shift.Code,
				Color = shift.Color,
				StartMinuteOfDay = times.StartMinute,
				DurationMinutes = times.DurationMinutes,
				AssignmentType = shift.AssignmentType,
				CanManage = scope.CanManageShift(shift)
			};

			foreach (var group in (shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null))
			{
				data.Groups.Add(new BoardShiftGroupData
				{
					GroupId = group.DepartmentGroupId,
					Name = group.DepartmentGroup?.Name ?? (lookups.Groups.TryGetValue(group.DepartmentGroupId, out var g) ? g.Name : ""),
					CanManage = scope.CanManageGroup(group.DepartmentGroupId),
					Roles = (group.Roles ?? new List<ShiftGroupRole>()).Where(x => x != null)
						.Select(x => new BoardGroupRoleData { RoleId = x.PersonnelRoleId, Required = x.Required }).ToList()
				});
			}

			data.Groups = data.Groups.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			return data;
		}

		public static BoardPositionData MapPosition(Resgrid.Model.Rotations.PositionFill fill) => new BoardPositionData
		{
			ShiftPositionId = fill.Position.ShiftPositionId,
			Name = fill.Position.Name,
			GroupId = fill.Position.DepartmentGroupId ?? 0,
			RoleId = fill.Position.RequiredRoleId ?? 0,
			UnitId = fill.Position.UnitId ?? 0,
			MinimumCount = fill.Position.MinimumCount,
			IsRequired = fill.Position.IsRequired,
			Active = fill.Active,
			Shortfall = fill.Shortfall,
			Seats = (fill.Seats ?? new List<Resgrid.Model.Rotations.SeatAssignment>()).Where(x => x != null)
				.Select(x => new BoardSeatData { UserId = x.UserId, ViaRoleId = x.ViaRoleId ?? 0, Acting = x.Acting, QualificationWarning = x.QualificationWarning })
				.ToList(),
			BlockedUserIds = (fill.BlockedUserIds ?? new List<string>()).ToList()
		};

		public static void NameStaticCrews(List<BoardStaticCrewDayData> crews, IDictionary<string, Workshift> workshifts, IDictionary<int, string> units)
		{
			foreach (var crew in crews)
			{
				if (crew.WorkshiftId != null && workshifts.TryGetValue(crew.WorkshiftId, out var workshift))
				{
					crew.Name = String.IsNullOrWhiteSpace(crew.Name) ? workshift.Name : crew.Name;
					crew.Color = workshift.Color;
				}

				foreach (var unit in crew.Units)
					unit.Name = unit.UnitId > 0 && units.TryGetValue(unit.UnitId, out var name) ? name : "";
			}
		}
	}
}
