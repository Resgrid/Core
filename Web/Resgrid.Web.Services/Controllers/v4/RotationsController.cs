using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.Rotations;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM3 rotations and positions for the apps (free tier D28, shifts plan SM3): presets and patterns, a shift's crew binding with its
	/// exceptions and relief (Kelly) rules, relief days, crews on duty (crew labels), positions, the role coverage hierarchy and a shift day's
	/// seat fill with the acting badge. Every action is 404 while the department's Shifts.Rotations flag is off;
	/// <see cref="IShiftRotationService"/> and <see cref="IShiftPositionsService"/> decide every right (Manage Rotations, 147).
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class RotationsController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private const string DateFormat = "yyyy-MM-dd";

		private readonly IShiftRotationService _rotations;
		private readonly IShiftPositionsService _positions;
		private readonly IShiftsService _shiftsService;
		private readonly IPersonnelRolesService _rolesService;
		private readonly IDepartmentsService _departmentsService;
		private readonly ITimeOffService _timeOffService;

		/// <summary>Shifts rotations and positions for the apps.</summary>
		public RotationsController(IShiftRotationService rotations, IShiftPositionsService positions, IShiftsService shiftsService,
			IPersonnelRolesService rolesService, IDepartmentsService departmentsService, ITimeOffService timeOffService)
		{
			_rotations = rotations;
			_positions = positions;
			_shiftsService = shiftsService;
			_rolesService = rolesService;
			_departmentsService = departmentsService;
			_timeOffService = timeOffService;
		}
		#endregion Members and Constructors

		#region Access, presets and patterns

		/// <summary>What the caller may do with rotations.</summary>
		[HttpGet("GetRotationAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetRotationAccessResult>> GetRotationAccess()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var access = await _rotations.GetAccessAsync(DepartmentId, UserId);
			return Reply(new GetRotationAccessResult
			{
				Data = new RotationAccessResultData
				{
					Enabled = access.Enabled,
					CanManageDepartment = access.CanManageDepartment,
					CanManage = access.Enabled && access.CanManage,
					LockedToGroup = access.LockedToGroup
				}
			});
		}

		/// <summary>The built-in rotation presets (24/48, 24/72, 48/96, California, Kelly, 2-2-3, DuPont, 4-on/4-off, 5/2).</summary>
		[HttpGet("GetRotationPresets")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetRotationPresetsResult>> GetRotationPresets()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var result = new GetRotationPresetsResult
			{
				Data = RotationPresets.All.Select(p => new RotationPresetResultData
				{
					Key = p.Key,
					CycleDays = p.CycleDays,
					Crews = p.Crews.ToList(),
					Rows = p.Rows.Select(r => r.ToList()).ToList(),
					HoursPerTour = p.HoursPerTour,
					StartTimes = new Dictionary<string, string>(p.StartTimes),
					SuggestedReliefEveryNthTour = p.SuggestedReliefEveryNthTour,
					Segment = p.Segment
				}).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>The department's rotation patterns.</summary>
		[HttpGet("GetRotationPatterns")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetRotationPatternsResult>> GetRotationPatterns()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var result = new GetRotationPatternsResult { Data = (await _rotations.GetPatternsAsync(DepartmentId)).Select(PatternData).ToList() };
			return Reply(result, result.Data.Count);
		}

		/// <summary>Creates or updates a pattern (Rows: one token list per crew). A changed grid re-applies every bound shift from tomorrow.</summary>
		[HttpPost("SaveRotationPattern")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> SaveRotationPattern([FromBody] RotationPatternData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _rotations.SavePatternAsync(new RotationPattern
			{
				RotationPatternId = input.RotationPatternId,
				DepartmentId = DepartmentId,
				Name = input.Name,
				CycleDays = input.CycleDays,
				Crews = string.Join(",", input.Crews ?? new List<string>()),
				Grid = RotationGrid.Serialize(input.Rows ?? new List<List<string>>()),
				PresetKey = input.PresetKey
			}, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, outcome.Value?.RotationPatternId);
		}

		/// <summary>Deletes a pattern no shift is bound to.</summary>
		[HttpPost("DeleteRotationPattern")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> DeleteRotationPattern(int rotationPatternId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _rotations.DeletePatternAsync(DepartmentId, rotationPatternId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, rotationPatternId);
		}

		#endregion Access, presets and patterns

		#region Shift rotation, exceptions and relief

		/// <summary>
		/// A shift's rotation binding (null when the shift is not on a rotation or its rotation was removed), its exceptions from yesterday to 90
		/// days ahead (department-local dates) and its relief rules.
		/// </summary>
		[HttpGet("GetShiftRotation")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetShiftRotationResult>> GetShiftRotation(int shiftId)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);
			if (shift == null || shift.DepartmentId != DepartmentId)
				return NotFound();

			var access = await _rotations.GetAccessAsync(DepartmentId, UserId);
			var binding = await _rotations.GetRotationForShiftAsync(DepartmentId, shiftId);
			// Department-local dates, as generation and the exception rules use (CR130).
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var today = department == null ? DateTime.UtcNow.Date : DateTime.UtcNow.TimeConverter(department).Date;
			var data = new ShiftRotationDetailData
			{
				// A removed rotation (inactive row) is no rotation: it generates nothing and the shift can be bound again (CR131).
				Rotation = binding == null || !binding.IsActive ? null : RotationData(binding),
				Exceptions = (await _rotations.GetExceptionsAsync(DepartmentId, shiftId, today.AddDays(-1), today.AddDays(90))).Select(ExceptionData).ToList(),
				CanManage = access.CanManageShift((shift.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId))
			};
			var rules = await _rotations.GetReliefRulesAsync(DepartmentId, shiftId);
			var typeNames = rules.Any(r => r.TimeOffTypeId.HasValue)
				? (await _timeOffService.GetTypesAsync(DepartmentId, true) ?? new List<TimeOffType>()).GroupBy(t => t.TimeOffTypeId).ToDictionary(t => t.Key, t => t.First().Name)
				: new Dictionary<int, string>();
			foreach (var rule in rules)
			{
				var item = ReliefData(rule);
				item.TimeOffTypeName = rule.TimeOffTypeId.HasValue && typeNames.TryGetValue(rule.TimeOffTypeId.Value, out var typeName) ? typeName : null;
				foreach (var member in await _rotations.GetReliefMembersAsync(DepartmentId, rule.ReliefRuleId))
					item.MemberGroups[member.UserId] = member.ReliefGroup;
				data.ReliefRules.Add(item);
			}

			return Reply(new GetShiftRotationResult { Data = data });
		}

		/// <summary>
		/// What binding (or re-applying) a shift's rotation would change, without writing. RemoveOffPatternDays false plans no removals, as the
		/// save with the same input would do. Data.Id is the ShiftId (nothing is saved).
		/// </summary>
		[HttpPost("PreviewShiftRotation")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> PreviewShiftRotation([FromBody] SaveShiftRotationInput input)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var binding = Binding(input);
			if (binding == null)
				return ActionReply(RotationErrors.InvalidAnchor, RotationGridErrors.None, null);
			var outcome = await _rotations.PreviewAsync(binding, UserId, input.RemoveOffPatternDays);
			return ActionReply(outcome.Error, outcome.GridError, input.ShiftId, outcome.Value);
		}

		/// <summary>
		/// Binds a shift to a pattern crew and applies it (future days only; days with sign-ups always stay). Data.Id is the ShiftId (a shift has
		/// one rotation).
		/// </summary>
		[HttpPost("SaveShiftRotation")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> SaveShiftRotation([FromBody] SaveShiftRotationInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var binding = Binding(input);
			if (binding == null)
				return ActionReply(RotationErrors.InvalidAnchor, RotationGridErrors.None, null);
			var outcome = await _rotations.SaveRotationAsync(binding, input.RemoveOffPatternDays, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, input.ShiftId, outcome.Value);
		}

		/// <summary>Stops generating a shift's days (days already generated stay).</summary>
		[HttpPost("RemoveShiftRotation")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> RemoveShiftRotation(int shiftId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _rotations.RemoveRotationAsync(DepartmentId, shiftId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, shiftId);
		}

		/// <summary>Records a skip, holiday or move for a rotation day (today or later) and re-applies the shift.</summary>
		[HttpPost("SaveDayException")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> SaveDayException([FromBody] DayExceptionData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null || !TryDate(input.Day, out var day))
				return ActionReply(RotationErrors.InvalidException, RotationGridErrors.None, null);
			DateTime? moved = null;
			if (!string.IsNullOrWhiteSpace(input.MovedToDay))
			{
				if (!TryDate(input.MovedToDay, out var movedTo))
					return ActionReply(RotationErrors.InvalidException, RotationGridErrors.None, null);
				moved = movedTo;
			}

			var outcome = await _rotations.SaveExceptionAsync(new ShiftDayException
			{
				DepartmentId = DepartmentId,
				ShiftId = input.ShiftId,
				Day = day,
				Kind = input.Kind,
				MovedToDay = moved,
				Note = input.Note
			}, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, outcome.Value?.ShiftDayExceptionId);
		}

		/// <summary>Removes a day exception and re-applies the shift.</summary>
		[HttpPost("DeleteDayException")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> DeleteDayException(int shiftDayExceptionId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _rotations.DeleteExceptionAsync(DepartmentId, shiftDayExceptionId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, shiftDayExceptionId);
		}

		/// <summary>Saves a relief (Kelly) rule and its member groups, then writes the relief days ahead.</summary>
		[HttpPost("SaveReliefRule")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> SaveReliefRule([FromBody] ReliefRuleData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _rotations.SaveReliefRuleAsync(new ReliefRule
			{
				ReliefRuleId = input.ReliefRuleId,
				DepartmentId = DepartmentId,
				ShiftId = input.ShiftId,
				Name = input.Name,
				EveryNthTour = input.EveryNthTour,
				TimeOffTypeId = input.TimeOffTypeId
			}, input.MemberGroups ?? new Dictionary<string, int>(), UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, outcome.Value?.ReliefRuleId);
		}

		/// <summary>Turns a relief rule off and cancels its relief days after today.</summary>
		[HttpPost("DeleteReliefRule")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> DeleteReliefRule(int reliefRuleId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _rotations.DeleteReliefRuleAsync(DepartmentId, reliefRuleId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, reliefRuleId);
		}

		/// <summary>Relief days on department-local dates in [from, to] (yyyy-MM-dd; at most 400 days).</summary>
		[HttpGet("GetReliefDays")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetReliefDaysResult>> GetReliefDays(string from, string to)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (!TryDate(from, out var fromDate) || !TryDate(to, out var toDate) || toDate < fromDate || (toDate - fromDate).TotalDays > 400)
				return BadRequest("from and to are yyyy-MM-dd, at most 400 days apart.");
			var names = await NamesAsync();
			var result = new GetReliefDaysResult
			{
				Data = (await _rotations.GetReliefDaysAsync(DepartmentId, fromDate, toDate)).Select(d => new ReliefDayData
				{
					ShiftReliefDayId = d.ShiftReliefDayId,
					ReliefRuleId = d.ReliefRuleId,
					ShiftId = d.ShiftId,
					UserId = d.UserId,
					Name = NameFor(names, d.UserId),
					Day = Date(d.Day),
					Cancelled = d.IsCancelled,
					TimeOffRequestId = d.TimeOffRequestId
				}).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>Cancels one relief day: the member is back on the roster (the ledger row stays, marked cancelled).</summary>
		[HttpPost("CancelReliefDay")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> CancelReliefDay(int shiftReliefDayId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _rotations.CancelReliefDayAsync(DepartmentId, shiftReliefDayId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, shiftReliefDayId);
		}

		/// <summary>Crews bound to shifts: whether each works today and is on duty now (crew labels for the apps).</summary>
		[HttpGet("GetCrews")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetCrewsResult>> GetCrews()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var result = new GetCrewsResult
			{
				Data = (await _rotations.GetCrewsAsync(DepartmentId, DateTime.UtcNow)).Select(c => new CrewData
				{
					Crew = c.Crew,
					ShiftId = c.ShiftId,
					ShiftName = c.ShiftName,
					PatternName = c.PatternName,
					WorksToday = c.WorksToday,
					OnDutyNow = c.OnDutyNow,
					NextWorkDay = Date(c.NextWorkDay),
					MemberCount = c.MemberUserIds.Count
				}).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		#endregion Shift rotation, exceptions and relief

		#region Positions and coverage

		/// <summary>A shift's positions in sort order.</summary>
		[HttpGet("GetShiftPositions")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetShiftPositionsResult>> GetShiftPositions(int shiftId)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);
			if (shift == null || shift.DepartmentId != DepartmentId)
				return NotFound();
			var result = new GetShiftPositionsResult { Data = (await _positions.GetPositionsAsync(DepartmentId, shiftId)).Select(PositionData).ToList() };
			return Reply(result, result.Data.Count);
		}

		/// <summary>Creates or updates a position.</summary>
		[HttpPost("SaveShiftPosition")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> SaveShiftPosition([FromBody] ShiftPositionData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _positions.SavePositionAsync(new ShiftPosition
			{
				ShiftPositionId = input.ShiftPositionId,
				DepartmentId = DepartmentId,
				ShiftId = input.ShiftId,
				DepartmentGroupId = input.DepartmentGroupId,
				Name = input.Name,
				RequiredRoleId = input.RequiredRoleId,
				UnitId = input.UnitId,
				MinimumCount = input.MinimumCount,
				IsRequired = input.IsRequired,
				QualificationMode = input.QualificationMode,
				ActiveFromMinute = input.ActiveFromMinute,
				ActiveToMinute = input.ActiveToMinute,
				SortOrder = input.SortOrder
			}, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, outcome.Value?.ShiftPositionId);
		}

		/// <summary>Removes a position.</summary>
		[HttpPost("DeleteShiftPosition")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> DeleteShiftPosition(int shiftPositionId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _positions.DeletePositionAsync(DepartmentId, shiftPositionId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, shiftPositionId);
		}

		/// <summary>The department's role coverage hierarchy.</summary>
		[HttpGet("GetRoleCoverages")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetRoleCoveragesResult>> GetRoleCoverages()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var result = new GetRoleCoveragesResult
			{
				Data = (await _positions.GetCoveragesAsync(DepartmentId)).Select(c => new RoleCoverageData
				{
					PersonnelRoleCoverageId = c.PersonnelRoleCoverageId,
					RoleId = c.RoleId,
					CoversRoleId = c.CoversRoleId,
					IsActing = c.IsActing,
					PayCode = c.PayCode
				}).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>Creates or updates a coverage row (one per role and covered role).</summary>
		[HttpPost("SaveRoleCoverage")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> SaveRoleCoverage([FromBody] RoleCoverageData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _positions.SaveCoverageAsync(new PersonnelRoleCoverage
			{
				PersonnelRoleCoverageId = input.PersonnelRoleCoverageId,
				DepartmentId = DepartmentId,
				RoleId = input.RoleId,
				CoversRoleId = input.CoversRoleId,
				IsActing = input.IsActing,
				PayCode = input.PayCode
			}, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, outcome.Value?.PersonnelRoleCoverageId);
		}

		/// <summary>Removes a coverage row.</summary>
		[HttpPost("DeleteRoleCoverage")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> DeleteRoleCoverage(int personnelRoleCoverageId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _positions.DeleteCoverageAsync(DepartmentId, personnelRoleCoverageId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, personnelRoleCoverageId);
		}

		/// <summary>
		/// A shift day's seats and who fills them (acting badge, qualification warnings, overrides, shortfall). suggestions=true adds move-up and
		/// backfill suggestions for each short, active seat when the caller can manage the shift (on demand: it reads the department's off-duty
		/// members, availability and certifications). Suggestions assign nothing.
		/// </summary>
		[HttpGet("GetShiftDayPositions")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetShiftDayPositionsResult>> GetShiftDayPositions(int shiftDayId, bool suggestions = false)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var shiftDay = await _shiftsService.GetShiftDayByIdAsync(shiftDayId);
			var shift = shiftDay == null ? null : await _shiftsService.GetShiftByIdAsync(shiftDay.ShiftId);
			if (shift == null || shift.DepartmentId != DepartmentId)
				return NotFound();
			var access = await _rotations.GetAccessAsync(DepartmentId, UserId);
			var canManage = access != null && access.CanManageShift((shift.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId));
			var day = await _positions.EvaluateDayAsync(DepartmentId, shiftDayId, null, suggestions && canManage);
			if (day == null)
				return NotFound();

			var names = await NamesAsync();
			var roles = (await _rolesService.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).GroupBy(r => r.PersonnelRoleId).ToDictionary(r => r.Key, r => r.First().Name);
			string RoleName(int? id) => id.HasValue && roles.TryGetValue(id.Value, out var name) ? name : null;
			var positionNames = day.Positions.Where(f => f.Position != null).GroupBy(f => f.Position.ShiftPositionId).ToDictionary(f => f.Key, f => f.First().Position.Name);
			return Reply(new GetShiftDayPositionsResult
			{
				Data = new ShiftDayPositionsData
				{
					ShiftId = day.ShiftId,
					ShiftDayId = day.ShiftDayId,
					RequiredShortfall = day.RequiredShortfall,
					CanManage = canManage,
					HasSuggestions = day.HasSuggestions,
					Positions = day.Positions.Select(f => new PositionFillData
					{
						Position = PositionData(f.Position),
						RoleName = RoleName(f.Position.RequiredRoleId),
						Active = f.Active,
						Shortfall = f.Shortfall,
						BlockedCount = f.BlockedUserIds.Count,
						Blocked = f.BlockedUserIds.Select(u => new SeatMemberData { UserId = u, Name = NameFor(names, u) }).ToList(),
						Seats = f.Seats.Select(s => new SeatData
						{
							UserId = s.UserId,
							Name = NameFor(names, s.UserId),
							Acting = s.Acting,
							ViaRoleName = RoleName(s.ViaRoleId),
							QualificationWarning = s.QualificationWarning,
							Overridden = s.Overridden,
							ShiftSeatOverrideId = s.ShiftSeatOverrideId,
							PayCode = s.PayCode
						}).ToList(),
						Suggestions = (f.Suggestions ?? new List<SeatSuggestion>()).Select(g => new SeatSuggestionData
						{
							Kind = (int)g.Kind,
							UserId = g.UserId,
							Name = NameFor(names, g.UserId),
							ViaRoleName = RoleName(g.ViaRoleId),
							Acting = g.Acting,
							PayCode = g.PayCode,
							QualificationWarning = g.QualificationWarning,
							StandBy = g.StandBy,
							FromShiftPositionId = g.FromShiftPositionId,
							FromPositionName = g.FromShiftPositionId.HasValue && positionNames.TryGetValue(g.FromShiftPositionId.Value, out var from) ? from : null,
							FromOptionalSeat = g.FromOptionalSeat,
							BackfillUserId = g.BackfillUserId,
							BackfillName = NameFor(names, g.BackfillUserId),
							BackfillOnDuty = g.BackfillOnDuty
						}).ToList()
					}).ToList()
				}
			});
		}

		/// <summary>
		/// Seats a member the seat's Block mode keeps out (qualification not current) on one shift day, with a warning and the "Overridden" badge.
		/// Manage Rotations for the shift; audited (Seat Qualification Overridden). not_blocked: the member is not on the day's roster, cannot sit
		/// the seat, or the seat would not keep them out (Warn mode, or qualified). Data.Id is the override id (an existing one is returned).
		/// </summary>
		[HttpPost("OverrideSeat")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> OverrideSeat([FromBody] OverrideSeatInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _positions.OverrideSeatAsync(DepartmentId, input.ShiftDayId, input.ShiftPositionId, input.UserId, UserId,
				IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString(), cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, outcome.Value?.ShiftSeatOverrideId);
		}

		/// <summary>Removes a seat override: the member is kept out of the seat again (audited).</summary>
		[HttpPost("RemoveSeatOverride")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RotationActionResult>> RemoveSeatOverride(int shiftSeatOverrideId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _positions.RemoveSeatOverrideAsync(DepartmentId, shiftSeatOverrideId, UserId,
				IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString(), cancellationToken);
			return ActionReply(outcome.Error, outcome.GridError, shiftSeatOverrideId);
		}

		#endregion Positions and coverage

		#region Helpers

		private async Task<bool> IsEnabledAsync() => await _rotations.IsEnabledAsync(DepartmentId);

		private ShiftRotation Binding(SaveShiftRotationInput input)
		{
			if (input == null || !TryDate(input.AnchorDate, out var anchor))
				return null;
			return new ShiftRotation
			{
				DepartmentId = DepartmentId,
				ShiftId = input.ShiftId,
				RotationPatternId = input.RotationPatternId,
				Crew = input.Crew,
				ShiftCode = input.ShiftCode,
				AnchorDate = anchor,
				GenerateDaysAhead = input.GenerateDaysAhead
			};
		}

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				if (name != null && !String.IsNullOrWhiteSpace(name.UserId))
					names.TryAdd(name.UserId, name.Name);
			return names;
		}

		private static string NameFor(Dictionary<string, string> names, string userId) =>
			String.IsNullOrWhiteSpace(userId) ? null : names != null && names.TryGetValue(userId, out var name) ? name : null;

		private static string Date(DateTime? date) => date?.ToString(DateFormat, CultureInfo.InvariantCulture);

		private static bool TryDate(string value, out DateTime date) =>
			DateTime.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

		/// <summary>InvalidGrid → invalid_grid.</summary>
		internal static string Code<T>(T value) where T : struct, Enum =>
			Regex.Replace(value.ToString(), "(?<!^)([A-Z])", "_$1").ToLowerInvariant();

		private static RotationPatternData PatternData(RotationPattern p)
		{
			var grid = RotationGrid.Parse(p);
			return new RotationPatternData
			{
				RotationPatternId = p.RotationPatternId,
				Name = p.Name,
				CycleDays = p.CycleDays,
				Crews = RotationGrid.SplitCrews(p.Crews),
				Rows = (p.Grid ?? string.Empty).Split('|').Select(r => r.Split(',').Select(RotationGrid.NormalizeToken).ToList()).ToList(),
				PresetKey = p.PresetKey,
				Version = p.Version,
				GapDays = grid?.GapDays() ?? new List<int>()
			};
		}

		private static ShiftRotationData RotationData(ShiftRotation b) => new ShiftRotationData
		{
			ShiftId = b.ShiftId,
			RotationPatternId = b.RotationPatternId,
			Crew = b.Crew,
			ShiftCode = b.ShiftCode,
			AnchorDate = Date(b.AnchorDate),
			GenerateDaysAhead = b.GenerateDaysAhead,
			GeneratedThrough = Date(b.GeneratedThrough),
			IsActive = b.IsActive
		};

		private static DayExceptionData ExceptionData(ShiftDayException e) => new DayExceptionData
		{
			ShiftDayExceptionId = e.ShiftDayExceptionId,
			ShiftId = e.ShiftId,
			Day = Date(e.Day),
			Kind = e.Kind,
			MovedToDay = Date(e.MovedToDay),
			Note = e.Note
		};

		private static ReliefRuleData ReliefData(ReliefRule r) => new ReliefRuleData
		{
			ReliefRuleId = r.ReliefRuleId,
			ShiftId = r.ShiftId,
			Name = r.Name,
			EveryNthTour = r.EveryNthTour,
			TimeOffTypeId = r.TimeOffTypeId,
			IsActive = r.IsActive
		};

		private static ShiftPositionData PositionData(ShiftPosition p) => new ShiftPositionData
		{
			ShiftPositionId = p.ShiftPositionId,
			ShiftId = p.ShiftId,
			DepartmentGroupId = p.DepartmentGroupId,
			Name = p.Name,
			RequiredRoleId = p.RequiredRoleId,
			UnitId = p.UnitId,
			MinimumCount = p.MinimumCount,
			IsRequired = p.IsRequired,
			QualificationMode = p.QualificationMode,
			ActiveFromMinute = p.ActiveFromMinute,
			ActiveToMinute = p.ActiveToMinute,
			SortOrder = p.SortOrder
		};

		/// <summary>
		/// Every write's reply (CR129): the outcome travels in the envelope, so a refused or invalid write (not_allowed, invalid_name, not_found…)
		/// is HTTP 200 with Status "Failure", Data.Success false and Data.Error set. HTTP 400 is only a missing or unreadable body and 404 the
		/// feature turned off.
		/// </summary>
		private ActionResult<RotationActionResult> ActionReply(RotationErrors error, RotationGridErrors gridError, int? id, RotationApplyPreview preview = null)
		{
			var success = error == RotationErrors.None;
			var data = new RotationActionResultData
			{
				Success = success,
				Error = success ? null : Code(error),
				GridError = error == RotationErrors.InvalidGrid ? Code(gridError) : null,
				Id = success ? id : null
			};
			if (preview != null)
			{
				data.DaysAdded = preview.DaysToAdd.Select(d => Date(d)).ToList();
				data.DaysRemoved = preview.DaysToRemove.Select(d => Date(d)).ToList();
				data.DaysKept = preview.DaysKept.Select(d => Date(d)).ToList();
				data.ReliefDaysWritten = preview.ReliefDaysWritten;
			}

			var result = new RotationActionResult { Data = data, PageSize = 1, Status = success ? ResponseHelper.Success : ResponseHelper.Failure };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private OkObjectResult Reply<T>(T result, int count = 1) where T : StandardApiResponseV4Base
		{
			result.PageSize = count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}
		#endregion Helpers
	}
}
