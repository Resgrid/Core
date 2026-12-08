using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Shifts;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM1 v4 writes (create, update, delete, days, groups) with the web's rules, and the roster range read. The service sends the
	/// realtime <c>shiftRosterUpdated</c> events after each write.
	/// </summary>
	public partial class ShiftsController
	{
		/// <summary>Most days one request can add, remove or create a shift with.</summary>
		public const int MaxDaysPerRequest = 400;

		/// <summary>Seats are evaluated per day (a schedule read each), so only for a short range.</summary>
		public const int MaxSeatRangeDays = 14;

		/// <summary>Most of one role a group can need.</summary>
		public const int MaxRoleRequired = 99;

		/// <summary>
		/// Creates a shift: name, times, assignment type (0 Assigned, 1 Signup), days, groups with role needs, and an Assigned shift's standing
		/// roster. A member whose only create right is sign-up shifts (D21) creates sign-up shifts only; a group-scoped supervisor needs at
		/// least one group, all their own.
		/// </summary>
		[HttpPost("CreateShift")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status201Created)]
		[Authorize(Policy = ResgridResources.Shift_Create)]
		public async Task<ActionResult<ShiftWriteResult>> CreateShift(CreateShiftInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			var name = input.Name?.Trim();
			if (String.IsNullOrWhiteSpace(name))
				return WriteResult("name_required");

			if (input.AssignmentType != (int)ShiftAssignmentTypes.Assigned && input.AssignmentType != (int)ShiftAssignmentTypes.Signup)
				return WriteResult("invalid_request");

			var timeError = NormalizeTimes(input, null, out var startMinute, out var duration);
			if (timeError != ShiftTimeErrors.None)
				return WriteResult(ToErrorCode(timeError));

			var scope = await _authorizationService.GetShiftManagementScopeAsync(UserId, DepartmentId) ?? ShiftManagementScope.None();
			if (!scope.IsSupervisor && !scope.CanCreateSignupShifts)
				return WriteResult("not_allowed");

			var daysError = TryReadDays(input.Days, out var dates);
			if (daysError != null)
				return WriteResult(daysError);

			var references = await GetWriteReferencesAsync();
			var groupsError = TryReadGroups(input.Groups, references, null, out var groups);
			if (groupsError != null)
				return WriteResult(groupsError);

			var assigned = input.AssignmentType == (int)ShiftAssignmentTypes.Assigned;
			var personnel = new List<ShiftPerson>();
			if (assigned)
			{
				var personnelError = TryReadPersonnel(input.Personnel, references, out personnel);
				if (personnelError != null)
					return WriteResult(personnelError);
			}

			if (scope.SignupShiftsOnly)
			{
				// D21 (SF-12): Create Shift set to "Everyone" lets a member create sign-up shifts, for any of the department's groups, and
				// nothing else. They do not supervise the shift afterwards.
				if (assigned)
					return WriteResult("signup_only");
			}
			else if (!scope.AllGroups)
			{
				// A group-scoped supervisor builds shifts for their own groups only, and needs one of them on it to manage it afterwards.
				if (!groups.Any() || groups.Any(x => !scope.GroupIds.Contains(x.DepartmentGroupId)) ||
				    personnel.Any(x => x.GroupId.HasValue && !scope.GroupIds.Contains(x.GroupId.Value)))
					return WriteResult("groups_outside_scope");
			}

			var department = references.Department;
			var shift = new Shift
			{
				DepartmentId = DepartmentId,
				Name = name,
				Code = input.Code?.Trim(),
				Color = input.Color?.Trim(),
				AssignmentType = input.AssignmentType,
				ScheduleType = (int)ShiftScheduleTypes.Manual,
				RequireApproval = input.RequireApproval
			};
			ShiftTimes.Apply(shift, startMinute, duration, department?.Use24HourTime ?? false);

			if (groups.Any())
				shift.Groups = new Collection<ShiftGroup>(groups);

			if (dates.Any())
			{
				shift.Days = new Collection<ShiftDay>(dates.Select(x => new ShiftDay { Day = x }).ToList());
				shift.StartDay = dates.First();
			}
			else
			{
				shift.StartDay = department != null ? DateTime.UtcNow.TimeConverter(department) : DateTime.UtcNow;
			}

			if (assigned && personnel.Any())
				shift.Personnel = new Collection<ShiftPerson>(personnel);

			var saved = await _shiftsService.SaveShiftAsync(shift, cancellationToken);
			if (saved == null)
				return WriteResult("invalid_request");

			var number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);
			_eventAggregator.SendMessage<ShiftCreatedEvent>(new ShiftCreatedEvent { DepartmentId = DepartmentId, DepartmentNumber = number, Item = saved });

			return WriteResult(null, saved.ShiftId, ResponseHelper.Created, daysAdded: dates.Count);
		}

		/// <summary>
		/// Updates a shift's name, code, colour, approval flag, times (days that started keep the times they ran with unless
		/// ApplyTimesToPastDays) and, for an Assigned shift, the standing roster (null leaves it). Assignment type, days and groups have their
		/// own calls.
		/// </summary>
		[HttpPost("UpdateShift")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<ActionResult<ShiftWriteResult>> UpdateShift(UpdateShiftInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			var (shift, scope, refusal) = await GetManagedShiftAsync(input.ShiftId);
			if (refusal != null)
				return refusal;

			var name = input.Name?.Trim();
			if (String.IsNullOrWhiteSpace(name))
				return WriteResult("name_required");

			var (oldStartMinute, oldDuration) = ShiftTimes.Resolve(shift);
			var timeError = NormalizeTimes(input, shift, out var startMinute, out var duration);
			if (timeError != ShiftTimeErrors.None)
				return WriteResult(ToErrorCode(timeError));

			var references = await GetWriteReferencesAsync();
			var assigned = shift.AssignmentType == (int)ShiftAssignmentTypes.Assigned;
			// SM2 VS9: the standing roster is effective-dated; the save diffs against the rows in effect today (ended and future rows stay).
			var standingToday = Resgrid.Model.Roster.StandingRoster.Current(shift.Personnel, references.Department);
			List<ShiftPerson> personnel = null;
			if (assigned && input.Personnel != null)
			{
				var personnelError = TryReadPersonnel(input.Personnel, references, out personnel);
				if (personnelError != null)
					return WriteResult(personnelError);

				if (!scope.AllGroups)
				{
					if (personnel.Any(x => x.GroupId.HasValue && !scope.GroupIds.Contains(x.GroupId.Value)))
						return WriteResult("groups_outside_scope");

					// People placed in a group the supervisor does not manage stay where they are.
					foreach (var kept in standingToday.Where(x => x != null && x.GroupId.HasValue && !scope.GroupIds.Contains(x.GroupId.Value)))
					{
						if (!personnel.Any(x => SameUser(x.UserId, kept.UserId)))
							personnel.Add(new ShiftPerson { UserId = kept.UserId, GroupId = kept.GroupId });
					}
				}
			}

			var code = input.Code?.Trim();
			var color = input.Color?.Trim();
			var detailsChanged = !String.Equals(shift.Name, name, StringComparison.Ordinal) ||
			                     !String.Equals(shift.Code ?? "", code ?? "", StringComparison.Ordinal) ||
			                     !String.Equals(shift.Color ?? "", color ?? "", StringComparison.OrdinalIgnoreCase) ||
			                     (shift.RequireApproval == true) != input.RequireApproval;
			var timesChanged = startMinute != oldStartMinute || duration != oldDuration;
			var personnelChanged = personnel != null && !SamePersonnel(standingToday, personnel);

			if (detailsChanged)
			{
				shift.Name = name;
				shift.Code = code;
				shift.Color = color;
				shift.RequireApproval = input.RequireApproval;

				// Only the shift row: a cascading save of the loaded instance would re-sync its days, groups and people.
				await _shiftsService.UpdateShiftAsync(shift, cancellationToken);
			}

			if (timesChanged)
			{
				var changeError = await _shiftsService.ChangeShiftTimesAsync(shift.ShiftId, startMinute, duration, input.ApplyTimesToPastDays, cancellationToken);
				if (changeError != ShiftTimeErrors.None)
					return WriteResult(ToErrorCode(changeError), shift.ShiftId);

				// The service saved the new times on its own copy: reload so the update event sees them.
				shift = await _shiftsService.GetShiftByIdAsync(shift.ShiftId) ?? shift;
				_eventAggregator.SendMessage<AuditEvent>(new AuditEvent
				{
					DepartmentId = DepartmentId,
					UserId = UserId,
					Type = AuditLogTypes.ShiftTimesChanged,
					Before = JsonConvert.SerializeObject(new { shift.ShiftId, StartMinuteOfDay = oldStartMinute, DurationMinutes = oldDuration }),
					After = JsonConvert.SerializeObject(new { shift.ShiftId, StartMinuteOfDay = startMinute, DurationMinutes = duration, input.ApplyTimesToPastDays }),
					Successful = true
				});
			}

			if (personnelChanged)
				await _shiftsService.UpdateShiftPersonnel(shift, personnel, cancellationToken);

			// SF-19: members hear about a change only when something changed.
			if (detailsChanged || timesChanged || personnelChanged)
			{
				var number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);
				_eventAggregator.SendMessage<ShiftUpdatedEvent>(new ShiftUpdatedEvent { DepartmentId = DepartmentId, DepartmentNumber = number, Item = shift });
			}

			var result = WriteResult(null, shift.ShiftId, ResponseHelper.Updated);
			result.Value.TimesChanged = timesChanged;
			return result;
		}

		/// <summary>Deletes a shift with its days, sign-ups and trades.</summary>
		[HttpPost("DeleteShift")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_Delete)]
		public async Task<ActionResult<ShiftWriteResult>> DeleteShift(DeleteShiftInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			var (shift, _, refusal) = await GetManagedShiftAsync(input.ShiftId);
			if (refusal != null)
				return refusal;

			await _shiftsService.DeleteShift(shift, cancellationToken);

			return WriteResult(null, shift.ShiftId, ResponseHelper.Deleted);
		}

		/// <summary>Adds days to a shift (dates it already has are skipped). New days take the shift's current times.</summary>
		[HttpPost("AddShiftDays")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<ActionResult<ShiftWriteResult>> AddShiftDays(ShiftDaysInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			var (shift, _, refusal) = await GetManagedShiftAsync(input.ShiftId);
			if (refusal != null)
				return refusal;

			var daysError = TryReadDays(input.Days, out var dates);
			if (daysError != null)
				return WriteResult(daysError);
			if (!dates.Any())
				return WriteResult("no_days");

			var existing = (shift.Days ?? new List<ShiftDay>()).Where(x => x != null).ToList();
			var existingDates = new HashSet<DateTime>(existing.Select(x => x.Day.Date));
			var added = dates.Where(x => !existingDates.Contains(x)).ToList();

			if (added.Any())
			{
				var days = existing.Concat(added.Select(x => new ShiftDay { Day = x })).ToList();
				await _shiftsService.UpdateShiftDatesAsync(shift, days, cancellationToken);

				// A shift's first days set its start day, as creating it with days does.
				if (!existing.Any())
					await _shiftsService.UpdateShiftStartDayAsync(shift, added.First(), cancellationToken);

				var number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);
				_eventAggregator.SendMessage<ShiftDaysAddedEvent>(new ShiftDaysAddedEvent { DepartmentId = DepartmentId, DepartmentNumber = number, Item = shift });
			}

			return WriteResult(null, shift.ShiftId, ResponseHelper.Updated, daysAdded: added.Count);
		}

		/// <summary>
		/// Removes days from a shift (SF-03 guard, D44): days that started or were processed are kept (DaysKept), and a removal that leaves
		/// the shift without an upcoming day needs ConfirmRemoveAll. Dates the shift does not have are ignored.
		/// </summary>
		[HttpPost("RemoveShiftDays")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<ActionResult<ShiftWriteResult>> RemoveShiftDays(ShiftDaysInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			var (shift, _, refusal) = await GetManagedShiftAsync(input.ShiftId);
			if (refusal != null)
				return refusal;

			var daysError = TryReadDays(input.Days, out var dates);
			if (daysError != null)
				return WriteResult(daysError);
			if (!dates.Any())
				return WriteResult("no_days");

			var existing = (shift.Days ?? new List<ShiftDay>()).Where(x => x != null).ToList();
			var removing = new HashSet<DateTime>(dates);
			var asked = existing.Where(x => removing.Contains(x.Day.Date)).ToList();
			if (!asked.Any())
				return WriteResult(null, shift.ShiftId, ResponseHelper.Updated);

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var localNow = department != null ? DateTime.UtcNow.TimeConverter(department) : DateTime.UtcNow;
			var posted = existing.Where(x => !removing.Contains(x.Day.Date)).ToList();
			// The caller names the days to remove, so every upcoming day it leaves is one it saw: the loaded dates are the shift's own.
			var guard = ShiftDayEditGuard.Plan(shift, existing, posted, localNow, input.ConfirmRemoveAll, existing.Select(x => x.Day.Date));

			if (guard.NeedsConfirmation)
				return WriteResult("remove_all_confirm_required", shift.ShiftId);

			var removed = asked.Count - guard.KeptCount;
			if (removed > 0)
				await _shiftsService.UpdateShiftDatesAsync(shift, guard.Days, cancellationToken);

			return WriteResult(null, shift.ShiftId, ResponseHelper.Updated, daysRemoved: removed, daysKept: guard.KeptCount);
		}

		/// <summary>
		/// Replaces a shift's groups and their role needs. A group-scoped supervisor (who manages every group already on the shift) sets
		/// their own groups only, at least one, so they can still manage it afterwards.
		/// </summary>
		[HttpPost("SetShiftGroups")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<ActionResult<ShiftWriteResult>> SetShiftGroups(SetShiftGroupsInput input, CancellationToken cancellationToken)
		{
			if (input == null)
				return BadRequest();

			var (shift, scope, refusal) = await GetManagedShiftAsync(input.ShiftId);
			if (refusal != null)
				return refusal;

			var references = await GetWriteReferencesAsync();
			var groupsError = TryReadGroups(input.Groups, references, shift.Groups, out var groups);
			if (groupsError != null)
				return WriteResult(groupsError);

			if (!scope.AllGroups && (!groups.Any() || groups.Any(x => !scope.GroupIds.Contains(x.DepartmentGroupId))))
				return WriteResult("groups_outside_scope");

			await _shiftsService.UpdateShiftGroupsAsync(shift, groups, cancellationToken);

			return WriteResult(null, shift.ShiftId, ResponseHelper.Updated);
		}

		/// <summary>
		/// The department's shift days on each local date of a range (at most 62 days, default today): each day's needs (the shift's role
		/// needs less who is on it), its roster segments and, with includeSeats on a range of at most 14 days and rotations on, its seats
		/// (SM3). A shift day belongs to its own date even when it runs past midnight; static crew segments (when they count as on duty and
		/// no shift filter is set) belong to the date they start. Every date is present; an empty range is still a success.
		/// </summary>
		/// <param name="start">First day, yyyy-MM-dd (department local)</param>
		/// <param name="end">Last day, yyyy-MM-dd (department local)</param>
		/// <param name="shiftId">Only this shift</param>
		/// <param name="includeSeats">Evaluate SM3 seats (at most 14 days)</param>
		/// <param name="cancellationToken">Cancellation</param>
		[HttpGet("GetRosterRange")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<ActionResult<RosterRangeResult>> GetRosterRange(string start = null, string end = null, int? shiftId = null, bool includeSeats = false,
			CancellationToken cancellationToken = default)
		{
			var result = new RosterRangeResult();
			var lookups = await GetLookupsAsync();
			var department = lookups.Department;

			if (department == null || !TryGetRange(start, end, lookups.LocalNow.Date, 0, out var startDate, out var endDate))
			{
				result.Status = ResponseHelper.Failure;
				ResponseHelper.PopulateV4ResponseData(result);
				return result;
			}

			var fromUtc = DateTime.SpecifyKind(startDate.Date, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
			var toUtc = DateTime.SpecifyKind(endDate.Date.AddDays(1), DateTimeKind.Unspecified).DepartmentLocalToUtc(department);

			RosterWindow window;
			try
			{
				window = await _rosterService.ResolveAsync(DepartmentId, fromUtc, toUtc,
					new RosterResolveOptions { ShiftId = shiftId > 0 ? shiftId : null }, cancellationToken);
			}
			catch (RosterUnavailableException)
			{
				// SF-13: a failed read is never an empty roster.
				result.Status = ResponseHelper.Failure;
				ResponseHelper.PopulateV4ResponseData(result);
				return result;
			}

			window = window ?? new RosterWindow();
			var showHidden = lookups.Scope != null && lookups.Scope.IsSupervisor;
			var segmentsByDay = (window.Segments ?? new List<RosterSegment>())
				.Where(x => x != null && x.ShiftDayId.HasValue)
				.GroupBy(x => x.ShiftDayId.Value)
				.ToDictionary(x => x.Key, x => x.OrderBy(s => s.StartsOnUtc).ThenBy(s => lookups.NameFor(s.UserId), StringComparer.OrdinalIgnoreCase).ToList());

			result.Data.TimeZone = department.TimeZone;
			result.Data.FromUtc = Iso(window.FromUtc == default ? fromUtc : window.FromUtc);
			result.Data.ToUtc = Iso(window.ToUtc == default ? toUtc : window.ToUtc);
			result.Data.StaticCrewsOnDuty = (window.Policy ?? new ShiftRosterPolicy()).StaticCrewsOnDuty;

			var byDate = new Dictionary<DateTime, RosterRangeDayResultData>();
			for (var date = startDate.Date; date <= endDate.Date; date = date.AddDays(1))
			{
				var day = new RosterRangeDayResultData { Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
				byDate[date] = day;
				result.Data.Days.Add(day);
			}

			var schedules = (window.Schedules ?? new List<ShiftDaySchedule>())
				.Where(x => x?.Day != null && x.Shift != null && byDate.ContainsKey(x.Day.Day.Date) && (!(shiftId > 0) || x.Shift.ShiftId == shiftId.Value))
				.GroupBy(x => x.Day.ShiftDayId).Select(x => x.First())
				.ToList();

			// Seats read a schedule per day: only on request, for a short range, and only while rotations answer (null: off).
			var seatsWanted = includeSeats && (endDate.Date - startDate.Date).TotalDays < MaxSeatRangeDays;
			var seatsIncluded = seatsWanted;

			foreach (var schedule in schedules.OrderBy(x => StartsUtc(x, lookups)).ThenBy(x => x.Shift.Name, StringComparer.OrdinalIgnoreCase))
			{
				var data = ToRangeShiftDay(schedule, lookups, segmentsByDay, showHidden);

				if (seatsIncluded)
				{
					var positions = await _shiftPositionsService.EvaluateDayAsync(DepartmentId, schedule.Day.ShiftDayId);
					if (positions == null)
						seatsIncluded = false;
					else
						AddSeats(data, positions, lookups);
				}

				byDate[schedule.Day.Day.Date].ShiftDays.Add(data);
			}

			if (!seatsIncluded)
			{
				foreach (var shiftDay in result.Data.Days.SelectMany(x => x.ShiftDays))
				{
					shiftDay.Seats.Clear();
					shiftDay.RequiredShortfall = 0;
				}
			}

			result.Data.SeatsIncluded = seatsIncluded && schedules.Any();

			if (!(shiftId > 0))
			{
				foreach (var segment in (window.Segments ?? new List<RosterSegment>())
					         .Where(x => x != null && !x.ShiftDayId.HasValue && !String.IsNullOrWhiteSpace(x.WorkshiftId))
					         .OrderBy(x => x.StartsOnUtc).ThenBy(x => lookups.NameFor(x.UserId), StringComparer.OrdinalIgnoreCase))
				{
					var localDate = DateTime.SpecifyKind(segment.StartsOnUtc, DateTimeKind.Utc).TimeConverter(department).Date;
					if (byDate.TryGetValue(localDate, out var day))
						day.StaticSegments.Add(ToSegmentData(segment, lookups, showHidden));
				}
			}

			result.PageSize = result.Data.Days.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		#region Write helpers

		/// <summary>The department's groups, roles and members, to check the ids a write names.</summary>
		private sealed class WriteReferences
		{
			public Department Department { get; set; }
			public HashSet<int> GroupIds { get; set; }
			public HashSet<int> RoleIds { get; set; }
			public HashSet<string> UserIds { get; set; }
		}

		private async Task<WriteReferences> GetWriteReferencesAsync()
		{
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>();
			var roles = await _personnelRolesService.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>();
			var names = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>();

			return new WriteReferences
			{
				Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false),
				GroupIds = new HashSet<int>(groups.Where(x => x != null && x.DepartmentId == DepartmentId).Select(x => x.DepartmentGroupId)),
				RoleIds = new HashSet<int>(roles.Where(x => x != null && x.DepartmentId == DepartmentId).Select(x => x.PersonnelRoleId)),
				UserIds = new HashSet<string>(names.Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId)).Select(x => x.UserId), StringComparer.OrdinalIgnoreCase)
			};
		}

		/// <summary>The department's shift that the caller manages, or the refusal to return (not_found, not_allowed).</summary>
		private async Task<(Shift Shift, ShiftManagementScope Scope, ActionResult<ShiftWriteResult> Refusal)> GetManagedShiftAsync(int shiftId)
		{
			var shift = shiftId > 0 ? await _shiftsService.GetShiftByIdAsync(shiftId) : null;
			if (shift == null || shift.DepartmentId != DepartmentId)
				return (null, null, WriteResult("not_found"));

			var scope = await _authorizationService.GetShiftManagementScopeAsync(UserId, DepartmentId) ?? ShiftManagementScope.None();
			if (!scope.CanManageShift(shift))
				return (null, null, WriteResult("not_allowed", shift.ShiftId));

			return (shift, scope, null);
		}

		/// <summary>
		/// The posted times as a start minute and duration: StartMinuteOfDay with DurationMinutes win; else StartTime with LengthHours or
		/// EndTime. With <paramref name="current"/> (an update) and no times posted, the shift's own times.
		/// </summary>
		public static ShiftTimeErrors NormalizeTimes(ShiftTimesInput input, Shift current, out int startMinute, out int duration)
		{
			if (input.StartMinuteOfDay.HasValue && input.DurationMinutes.HasValue)
			{
				startMinute = input.StartMinuteOfDay.Value;
				duration = input.DurationMinutes.Value;
				if (!ShiftTimes.IsValidStartMinute(startMinute))
					return ShiftTimeErrors.StartTimeInvalid;
				return ShiftTimes.IsValidDuration(duration) ? ShiftTimeErrors.None : ShiftTimeErrors.DurationOutOfRange;
			}

			if (current != null && !input.StartMinuteOfDay.HasValue && !input.DurationMinutes.HasValue && String.IsNullOrWhiteSpace(input.StartTime) &&
			    String.IsNullOrWhiteSpace(input.EndTime) && !input.LengthHours.HasValue)
			{
				(startMinute, duration) = ShiftTimes.Resolve(current);
				return ShiftTimeErrors.None;
			}

			int? lengthMinutes = null;
			if (input.DurationMinutes.HasValue)
				lengthMinutes = input.DurationMinutes.Value;
			else if (input.LengthHours.HasValue)
				lengthMinutes = input.LengthHours.Value < 0m || input.LengthHours.Value > int.MaxValue / 60m ? -1 : (int)Math.Round(input.LengthHours.Value * 60m);

			var startTime = input.StartTime;
			if (String.IsNullOrWhiteSpace(startTime) && input.StartMinuteOfDay.HasValue)
			{
				if (!ShiftTimes.IsValidStartMinute(input.StartMinuteOfDay.Value))
				{
					startMinute = 0;
					duration = ShiftTimes.MinutesPerDay;
					return ShiftTimeErrors.StartTimeInvalid;
				}

				startTime = ShiftTimes.FormatMinute(input.StartMinuteOfDay.Value, true);
			}

			return ShiftTimes.TryNormalize(startTime, input.EndTime, lengthMinutes, out startMinute, out duration);
		}

		public static string ToErrorCode(ShiftTimeErrors error)
		{
			switch (error)
			{
				case ShiftTimeErrors.None: return "";
				case ShiftTimeErrors.StartTimeInvalid: return "start_time_invalid";
				case ShiftTimeErrors.EndTimeInvalid: return "end_time_invalid";
				case ShiftTimeErrors.DurationOutOfRange: return "duration_out_of_range";
				default: return "invalid_request";
			}
		}

		/// <summary>Distinct department-local dates in order, or invalid_date / too_many_days.</summary>
		public static string TryReadDays(IEnumerable<string> values, out List<DateTime> dates)
		{
			dates = new List<DateTime>();
			var seen = new HashSet<DateTime>();

			foreach (var value in (values ?? Enumerable.Empty<string>()))
			{
				if (String.IsNullOrWhiteSpace(value) || !TryParseDate(value, out var date) || date < DateTime.MinValue.AddYears(1) ||
				    date > DateTime.MaxValue.Date.AddYears(-1))
					return "invalid_date";

				if (seen.Add(date))
					dates.Add(date);

				if (dates.Count > MaxDaysPerRequest)
					return "too_many_days";
			}

			dates.Sort();
			return null;
		}

		/// <summary>
		/// The posted groups as shift groups (a group named twice is merged; the same role in it adds up), keeping the ids of the shift's
		/// existing group rows; invalid_group or invalid_role.
		/// </summary>
		private static string TryReadGroups(IEnumerable<ShiftGroupInput> values, WriteReferences references, ICollection<ShiftGroup> existingGroups,
			out List<ShiftGroup> groups)
		{
			groups = new List<ShiftGroup>();

			foreach (var value in (values ?? Enumerable.Empty<ShiftGroupInput>()).Where(x => x != null))
			{
				if (value.GroupId <= 0 || !references.GroupIds.Contains(value.GroupId))
					return "invalid_group";

				var group = groups.FirstOrDefault(x => x.DepartmentGroupId == value.GroupId);
				if (group == null)
				{
					group = new ShiftGroup { DepartmentGroupId = value.GroupId, Roles = new Collection<ShiftGroupRole>() };
					var existing = existingGroups?.FirstOrDefault(x => x != null && x.DepartmentGroupId == value.GroupId);
					if (existing != null)
						group.ShiftGroupId = existing.ShiftGroupId;
					groups.Add(group);
				}

				foreach (var role in (value.Roles ?? new List<ShiftGroupRoleInput>()).Where(x => x != null))
				{
					if (role.RoleId <= 0 || !references.RoleIds.Contains(role.RoleId) || role.Required < 1 || role.Required > MaxRoleRequired)
						return "invalid_role";

					var current = group.Roles.FirstOrDefault(x => x.PersonnelRoleId == role.RoleId);
					if (current == null)
						group.Roles.Add(new ShiftGroupRole { PersonnelRoleId = role.RoleId, Required = role.Required });
					else if (current.Required + role.Required > MaxRoleRequired)
						return "invalid_role";
					else
						current.Required += role.Required;
				}
			}

			return null;
		}

		/// <summary>The posted standing roster (someone named twice keeps their first placement); invalid_user or invalid_group.</summary>
		private static string TryReadPersonnel(IEnumerable<ShiftPersonInput> values, WriteReferences references, out List<ShiftPerson> personnel)
		{
			personnel = new List<ShiftPerson>();

			foreach (var value in (values ?? Enumerable.Empty<ShiftPersonInput>()).Where(x => x != null))
			{
				var userId = value.UserId?.Trim();
				if (String.IsNullOrWhiteSpace(userId) || !references.UserIds.Contains(userId))
					return "invalid_user";

				var groupId = value.GroupId > 0 ? value.GroupId : null;
				if (groupId.HasValue && !references.GroupIds.Contains(groupId.Value))
					return "invalid_group";

				if (!personnel.Any(x => SameUser(x.UserId, userId)))
					personnel.Add(new ShiftPerson { UserId = userId, GroupId = groupId });
			}

			return null;
		}

		private static bool SamePersonnel(IEnumerable<ShiftPerson> current, IEnumerable<ShiftPerson> posted)
		{
			static string Key(ShiftPerson x) => (x.UserId ?? "").ToUpperInvariant() + "|" + (x.GroupId?.ToString(CultureInfo.InvariantCulture) ?? "");

			var before = new HashSet<string>((current ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null).Select(Key));
			var after = new HashSet<string>((posted ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null).Select(Key));
			return before.SetEquals(after);
		}

		private ActionResult<ShiftWriteResult> WriteResult(string errorCode, int shiftId = 0, string status = null, int daysAdded = 0, int daysRemoved = 0,
			int daysKept = 0)
		{
			var result = new ShiftWriteResult
			{
				Id = shiftId > 0 ? shiftId.ToString(CultureInfo.InvariantCulture) : "",
				ErrorCode = errorCode ?? "",
				DaysAdded = daysAdded,
				DaysRemoved = daysRemoved,
				DaysKept = daysKept,
				Status = String.IsNullOrEmpty(errorCode) ? status ?? ResponseHelper.Success : ResponseHelper.Failure
			};

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		#endregion Write helpers

		#region Range helpers

		private static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

		private static DateTime StartsUtc(ShiftDaySchedule schedule, Lookups lookups) =>
			schedule.StartsOnUtc != default ? schedule.StartsOnUtc : lookups.ToUtc(schedule.Day.Start);

		private static DateTime EndsUtc(ShiftDaySchedule schedule, Lookups lookups) =>
			schedule.EndsOnUtc != default ? schedule.EndsOnUtc : lookups.ToUtc(schedule.Day.End);

		private static RosterRangeShiftDayResultData ToRangeShiftDay(ShiftDaySchedule schedule, Lookups lookups, Dictionary<int, List<RosterSegment>> segmentsByDay,
			bool showHidden)
		{
			var shift = schedule.Shift;
			var startsUtc = StartsUtc(schedule, lookups);
			var endsUtc = EndsUtc(schedule, lookups);
			var required = (shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null)
				.GroupBy(x => x.DepartmentGroupId)
				.ToDictionary(x => x.Key, x => x.SelectMany(g => g.Roles ?? new List<ShiftGroupRole>()).Where(r => r != null)
					.GroupBy(r => r.PersonnelRoleId).ToDictionary(r => r.Key, r => r.Sum(v => v.Required)));

			var data = new RosterRangeShiftDayResultData
			{
				ShiftDayId = schedule.Day.ShiftDayId.ToString(CultureInfo.InvariantCulture),
				ShiftId = shift.ShiftId.ToString(CultureInfo.InvariantCulture),
				ShiftName = shift.Name,
				ShiftCode = shift.Code,
				Color = shift.Color,
				AssignmentType = shift.AssignmentType,
				RequireApproval = shift.RequireApproval == true,
				StartsOnUtc = Iso(startsUtc),
				EndsOnUtc = Iso(endsUtc),
				Hours = ShiftTimes.ElapsedHours(startsUtc, endsUtc),
				IsActive = schedule.IsActive,
				Filled = schedule.IsFilled(),
				OpenSlots = schedule.OpenSlots(),
				CanManage = lookups.Scope != null && lookups.Scope.CanSuperviseShift(shift)
			};

			foreach (var need in (schedule.Needs ?? new Dictionary<int, Dictionary<int, int>>()).OrderBy(x => lookups.GroupNameFor(x.Key), StringComparer.OrdinalIgnoreCase))
			{
				required.TryGetValue(need.Key, out var groupRequired);
				data.Needs.Add(new RosterRangeGroupNeedsResultData
				{
					GroupId = need.Key.ToString(CultureInfo.InvariantCulture),
					GroupName = lookups.GroupNameFor(need.Key),
					CanManage = lookups.Scope != null && lookups.Scope.CanManageGroup(need.Key),
					Roles = (need.Value ?? new Dictionary<int, int>()).Select(x => new RosterRangeRoleNeedResultData
					{
						RoleId = x.Key.ToString(CultureInfo.InvariantCulture),
						RoleName = lookups.Roles.TryGetValue(x.Key, out var role) ? role.Name : "",
						Required = groupRequired != null && groupRequired.TryGetValue(x.Key, out var count) ? count : 0,
						Needed = Math.Max(x.Value, 0)
					}).ToList()
				});
			}

			if (segmentsByDay.TryGetValue(schedule.Day.ShiftDayId, out var segments))
				data.Segments.AddRange(segments.Select(x => ToSegmentData(x, lookups, showHidden)));

			return data;
		}

		private static void AddSeats(RosterRangeShiftDayResultData data, Resgrid.Model.Services.ShiftDayPositions positions, Lookups lookups)
		{
			data.RequiredShortfall = positions.RequiredShortfall;

			foreach (var fill in (positions.Positions ?? new List<Resgrid.Model.Rotations.PositionFill>()).Where(x => x?.Position != null)
				         .OrderBy(x => x.Position.SortOrder).ThenBy(x => x.Position.Name, StringComparer.OrdinalIgnoreCase))
			{
				data.Seats.Add(new RosterRangeSeatResultData
				{
					PositionId = fill.Position.ShiftPositionId.ToString(CultureInfo.InvariantCulture),
					Name = fill.Position.Name,
					GroupId = fill.Position.DepartmentGroupId?.ToString(CultureInfo.InvariantCulture) ?? "",
					RoleId = fill.Position.RequiredRoleId?.ToString(CultureInfo.InvariantCulture) ?? "",
					UnitId = fill.Position.UnitId?.ToString(CultureInfo.InvariantCulture) ?? "",
					IsRequired = fill.Position.IsRequired,
					MinimumCount = fill.Position.MinimumCount,
					Active = fill.Active,
					Shortfall = fill.Shortfall,
					Seated = (fill.Seats ?? new List<Resgrid.Model.Rotations.SeatAssignment>()).Where(x => x != null).Select(x => new RosterRangeSeatedResultData
					{
						UserId = x.UserId,
						Name = lookups.NameFor(x.UserId),
						ViaRoleId = x.ViaRoleId?.ToString(CultureInfo.InvariantCulture) ?? "",
						Acting = x.Acting,
						QualificationWarning = x.QualificationWarning
					}).ToList()
				});
			}
		}

		private static RosterSegmentResultData ToSegmentData(RosterSegment segment, Lookups lookups, bool showHidden)
		{
			return new RosterSegmentResultData
			{
				UserId = segment.UserId,
				Name = segment.UserId != null && lookups.Names.TryGetValue(segment.UserId, out var name) ? name : null,
				ShiftId = segment.ShiftId?.ToString(CultureInfo.InvariantCulture),
				ShiftDayId = segment.ShiftDayId?.ToString(CultureInfo.InvariantCulture),
				ShiftName = segment.ShiftName,
				WorkshiftId = segment.WorkshiftId,
				GroupId = segment.GroupId?.ToString(CultureInfo.InvariantCulture),
				RoleId = segment.RoleId?.ToString(CultureInfo.InvariantCulture),
				UnitId = segment.UnitId?.ToString(CultureInfo.InvariantCulture),
				StartsOnUtc = Iso(segment.StartsOnUtc),
				EndsOnUtc = Iso(segment.EndsOnUtc),
				Hours = segment.Hours,
				Source = (int)segment.Source,
				State = (int)segment.State,
				OnDuty = segment.IsOnDuty,
				OnLeave = segment.OnLeave,
				IsHiddenMember = showHidden && segment.IsHiddenMember
			};
		}

		#endregion Range helpers
	}
}
