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
using Resgrid.Model.Availability;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.Availability;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM4 availability for the apps (shifts plan §4.3, §4.6, SF-35; free): the caller's availability and stand-by windows, a supervised
	/// member's windows, the team view, member labor classes, a shift day's partial, holdover and early-relief segments and the conversion of
	/// Staffing Schedules into windows. Every action is 404 while the Shifts module or the department's Shifts.Availability flag is off;
	/// <see cref="IMemberAvailabilityService"/> decides every right.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class AvailabilityController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private const string DateFormat = "yyyy-MM-dd";

		/// <summary>The team view's default length when no end date is given.</summary>
		public const int TeamDefaultDays = 14;

		private readonly IMemberAvailabilityService _availability;
		private readonly IDepartmentsService _departmentsService;

		/// <summary>Shifts availability for the apps.</summary>
		public AvailabilityController(IMemberAvailabilityService availability, IDepartmentsService departmentsService)
		{
			_availability = availability;
			_departmentsService = departmentsService;
		}
		#endregion Members and Constructors

		#region Access and windows

		/// <summary>What the caller may do with availability.</summary>
		[HttpGet("GetAvailabilityAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetAvailabilityAccessResult>> GetAvailabilityAccess()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var access = await _availability.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.IsMember)
				return NotFound();
			return Reply(new GetAvailabilityAccessResult
			{
				Data = new AvailabilityAccessResultData
				{
					Enabled = access.Enabled,
					IsDepartmentAdmin = access.IsDepartmentAdmin,
					CanSupervise = access.CanSupervise,
					CanManageLaborClasses = access.CanManageLaborClasses,
					AdminOfGroupIds = access.AdminOfGroupIds.OrderBy(g => g).ToList(),
					StaffingSchedulesToConvert = (await _availability.GetStaffingSchedulesAsync(DepartmentId, UserId)).Count
				}
			});
		}

		/// <summary>The caller's windows, or (userId) a supervised member's.</summary>
		[HttpGet("GetMyAvailability")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetMyAvailabilityResult>> GetMyAvailability(string userId = null)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			List<MemberAvailability> rows;
			if (IsSelf(userId))
			{
				rows = await _availability.GetMyAvailabilityAsync(DepartmentId, UserId);
			}
			else
			{
				var outcome = await _availability.GetMemberAvailabilityAsync(DepartmentId, userId.Trim(), UserId);
				if (!outcome.Succeeded)
					return NotFound();
				rows = outcome.Value;
			}
			var result = new GetMyAvailabilityResult { Data = rows.Select(WindowData).ToList() };
			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// Creates or updates a window: the caller's own, or (UserId) a supervised member's. Weekly: DaysOfWeek bits, StartMinuteOfDay and
		/// DurationMinutes department-local; one-off (DaysOfWeek 0): StartsOnUtc and EndsOnUtc.
		/// </summary>
		[HttpPost("SaveAvailability")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<AvailabilityActionResult>> SaveAvailability([FromBody] AvailabilityWindowData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var self = IsSelf(input.UserId);
			var (window, error) = ToWindow(input, DepartmentId, self ? UserId : input.UserId.Trim());
			if (error != AvailabilityErrors.None)
				return ActionReply(error, null);
			var outcome = self
				? await _availability.SaveMyAvailabilityAsync(window, UserId, cancellationToken)
				: await _availability.SaveMemberAvailabilityAsync(window, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.Value?.MemberAvailabilityId);
		}

		/// <summary>Removes a window: the caller's own, or (UserId) a supervised member's.</summary>
		[HttpPost("DeleteAvailability")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<AvailabilityActionResult>> DeleteAvailability([FromBody] DeleteAvailabilityInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = IsSelf(input.UserId)
				? await _availability.DeleteMyAvailabilityAsync(DepartmentId, input.MemberAvailabilityId, UserId, cancellationToken)
				: await _availability.DeleteMemberAvailabilityAsync(DepartmentId, input.MemberAvailabilityId, UserId, input.UserId.Trim(), cancellationToken);
			return ActionReply(outcome.Error, outcome.Succeeded ? input.MemberAvailabilityId : (int?)null);
		}

		/// <summary>
		/// Supervisors: each department-local day from..to (yyyy-MM-dd; default today and the next 13 days, at most 62 days) with the members
		/// available, unavailable, preferring or on stand-by, optionally for one group.
		/// </summary>
		[HttpGet("GetTeamAvailability")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetTeamAvailabilityResult>> GetTeamAvailability(string from = null, string to = null, int? groupId = null)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var today = AvailabilityExpander.LocalDate(DateTime.UtcNow, department);
			if (!TryRange(from, to, today, out var start, out var end))
				return BadRequest("from and to are yyyy-MM-dd dates.");

			var outcome = await _availability.GetTeamAvailabilityAsync(DepartmentId, UserId, start, end, groupId > 0 ? groupId : null);
			if (outcome.Error == AvailabilityErrors.NotAllowed || outcome.Error == AvailabilityErrors.Disabled)
				return NotFound();
			if (!outcome.Succeeded)
				return BadRequest(Code(outcome.Error));

			var names = await NamesAsync();
			var result = new GetTeamAvailabilityResult { Data = outcome.Value.Select(d => TeamDayData(d, names)).ToList() };
			return Reply(result, result.Data.Count);
		}

		/// <summary>Converts the caller's (or, for department admins, a member's) active Staffing Schedules into weekly windows and turns them off.</summary>
		[HttpPost("ConvertStaffingSchedules")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<AvailabilityActionResult>> ConvertStaffingSchedules([FromBody] ConvertStaffingSchedulesInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var member = IsSelf(input?.UserId) ? UserId : input.UserId.Trim();
			var outcome = await _availability.ConvertStaffingSchedulesAsync(DepartmentId, member, UserId, cancellationToken);
			var reply = ActionReply(outcome.Error, null);
			if (outcome.Succeeded && reply.Result is OkObjectResult ok && ok.Value is AvailabilityActionResult body)
				body.Data.Windows = (outcome.Value ?? new List<MemberAvailability>()).Select(WindowData).ToList();
			return reply;
		}

		#endregion Access and windows

		#region Labor classes

		/// <summary>Labor classes: department admins read everyone's (or userId's); other members read their own.</summary>
		[HttpGet("GetLaborClasses")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetLaborClassesResult>> GetLaborClasses(string userId = null)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var access = await _availability.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.IsMember)
				return NotFound();
			string member;
			if (access.CanManageLaborClasses)
				member = String.IsNullOrWhiteSpace(userId) ? null : userId.Trim();
			else if (IsSelf(userId))
				member = UserId;
			else
				return NotFound();

			var names = await NamesAsync();
			var result = new GetLaborClassesResult
			{
				Data = (await _availability.GetLaborClassesAsync(DepartmentId, member)).Select(c => LaborClassOf(c, names)).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>Department admins: creates or updates a member's labor class.</summary>
		[HttpPost("SaveLaborClass")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<AvailabilityActionResult>> SaveLaborClass([FromBody] LaborClassData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var (laborClass, error) = ToLaborClass(input, DepartmentId);
			if (error != AvailabilityErrors.None)
				return ActionReply(error, null);
			var outcome = await _availability.SaveLaborClassAsync(laborClass, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.Value?.MemberLaborClassId);
		}

		/// <summary>Department admins: removes a labor class.</summary>
		[HttpPost("DeleteLaborClass")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<AvailabilityActionResult>> DeleteLaborClass([FromBody] DeleteLaborClassInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _availability.DeleteLaborClassAsync(DepartmentId, input.MemberLaborClassId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.Succeeded ? input.MemberLaborClassId : (int?)null);
		}

		#endregion Labor classes

		#region Segments

		/// <summary>A shift day's times, roster members (with whether the caller may adjust each) and its segment adjustments.</summary>
		[HttpGet("GetSegmentAdjustments")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetSegmentAdjustmentsResult>> GetSegmentAdjustments(int shiftDayId)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _availability.GetSegmentDayAsync(DepartmentId, shiftDayId, UserId);
			if (!outcome.Succeeded)
				return NotFound();
			var names = await NamesAsync();
			var day = outcome.Value;
			var result = new GetSegmentAdjustmentsResult
			{
				Data = new SegmentDayData
				{
					ShiftId = day.ShiftId,
					ShiftDayId = day.ShiftDayId,
					ShiftName = day.ShiftName,
					Day = Date(day.Day),
					StartsOnUtc = day.StartsOnUtc,
					EndsOnUtc = day.EndsOnUtc,
					CanAdjust = day.CanAdjust,
					Members = day.Members.Select(m => new SegmentMemberData
					{
						UserId = m.UserId,
						Name = NameFor(names, m.UserId),
						DepartmentGroupId = m.GroupId,
						CanAdjust = m.CanAdjust
					}).ToList(),
					Adjustments = day.Adjustments.Select(a => SegmentOf(a, names)).ToList()
				}
			};
			return Reply(result, result.Data.Adjustments.Count);
		}

		/// <summary>
		/// Shift managers: adds or changes a member's partial (StartsOnUtc..EndsOnUtc inside the day), holdover (EndsOnUtc after the day's end, up
		/// to 24 hours) or early relief (StartsOnUtc before the day's start, up to 24 hours).
		/// </summary>
		[HttpPost("SaveSegmentAdjustment")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<AvailabilityActionResult>> SaveSegmentAdjustment([FromBody] SegmentAdjustmentData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			if (String.IsNullOrWhiteSpace(input.UserId))
				return ActionReply(AvailabilityErrors.NotOnShiftDay, null);
			var outcome = await _availability.SaveSegmentAdjustmentAsync(ToAdjustment(input, DepartmentId), UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.Value?.ShiftSegmentAdjustmentId);
		}

		/// <summary>Shift managers: removes a segment adjustment.</summary>
		[HttpPost("DeleteSegmentAdjustment")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<AvailabilityActionResult>> DeleteSegmentAdjustment([FromBody] DeleteSegmentAdjustmentInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _availability.DeleteSegmentAdjustmentAsync(DepartmentId, input.ShiftSegmentAdjustmentId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.Succeeded ? input.ShiftSegmentAdjustmentId : (int?)null);
		}

		#endregion Segments

		#region Helpers

		private async Task<bool> IsEnabledAsync() => await _availability.IsEnabledAsync(DepartmentId);

		private bool IsSelf(string userId) => String.IsNullOrWhiteSpace(userId) || String.Equals(userId.Trim(), UserId, StringComparison.OrdinalIgnoreCase);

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
			DateTime.TryParseExact((value ?? String.Empty).Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

		private static DateTime AsUtc(DateTime value) =>
			value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

		/// <summary>InvalidStartMinute → invalid_start_minute.</summary>
		public static string Code<T>(T value) where T : struct, Enum =>
			Regex.Replace(value.ToString(), "(?<!^)([A-Z])", "_$1").ToLowerInvariant();

		/// <summary>
		/// The team view's range: from (default today) to (default from + 13 days, at most the last representable date); unreadable text is
		/// refused. Both are read before the default is worked out, so a late from cannot overflow it; a range the service cannot read (one
		/// ending on 9999-12-31) is refused there as invalid_range.
		/// </summary>
		public static bool TryRange(string from, string to, DateTime today, out DateTime start, out DateTime end)
		{
			start = today.Date;
			end = start;
			DateTime? last = null;
			if (!String.IsNullOrWhiteSpace(from))
			{
				if (!TryDate(from, out var f))
					return false;
				start = f.Date;
			}
			if (!String.IsNullOrWhiteSpace(to))
			{
				if (!TryDate(to, out var t))
					return false;
				last = t.Date;
			}
			end = last ?? (start <= DateTime.MaxValue.Date.AddDays(-(TeamDefaultDays - 1)) ? start.AddDays(TeamDefaultDays - 1) : DateTime.MaxValue.Date);
			return true;
		}

		/// <summary>A posted window as the service's row (instants normalized to UTC; unreadable effective dates refused here).</summary>
		public static (MemberAvailability Window, AvailabilityErrors Error) ToWindow(AvailabilityWindowData input, int departmentId, string userId)
		{
			input ??= new AvailabilityWindowData();
			var window = new MemberAvailability
			{
				MemberAvailabilityId = Math.Max(0, input.MemberAvailabilityId),
				DepartmentId = departmentId,
				UserId = userId,
				Kind = input.Kind,
				DaysOfWeek = input.DaysOfWeek,
				ResponseMinutes = input.ResponseMinutes,
				StaffingLevel = input.StaffingLevel
			};
			if (input.DaysOfWeek == 0)
			{
				window.StartsOnUtc = input.StartsOnUtc.HasValue ? AsUtc(input.StartsOnUtc.Value) : (DateTime?)null;
				window.EndsOnUtc = input.EndsOnUtc.HasValue ? AsUtc(input.EndsOnUtc.Value) : (DateTime?)null;
				return (window, AvailabilityErrors.None);
			}

			window.StartMinuteOfDay = input.StartMinuteOfDay;
			window.DurationMinutes = input.DurationMinutes;
			if (!String.IsNullOrWhiteSpace(input.EffectiveFrom))
			{
				if (!TryDate(input.EffectiveFrom, out var from))
					return (window, AvailabilityErrors.InvalidEffectiveDates);
				window.EffectiveFrom = from;
			}
			if (!String.IsNullOrWhiteSpace(input.EffectiveTo))
			{
				if (!TryDate(input.EffectiveTo, out var to))
					return (window, AvailabilityErrors.InvalidEffectiveDates);
				window.EffectiveTo = to;
			}
			return (window, AvailabilityErrors.None);
		}

		/// <summary>A posted labor class as the service's row (unreadable dates refused here).</summary>
		public static (MemberLaborClass LaborClass, AvailabilityErrors Error) ToLaborClass(LaborClassData input, int departmentId)
		{
			input ??= new LaborClassData();
			var laborClass = new MemberLaborClass
			{
				MemberLaborClassId = Math.Max(0, input.MemberLaborClassId),
				DepartmentId = departmentId,
				UserId = input.UserId?.Trim(),
				ClassKind = input.ClassKind,
				CustomName = input.CustomName
			};
			if (!String.IsNullOrWhiteSpace(input.EffectiveFrom))
			{
				if (!TryDate(input.EffectiveFrom, out var from))
					return (laborClass, AvailabilityErrors.InvalidLaborClass);
				laborClass.EffectiveFrom = from;
			}
			if (!String.IsNullOrWhiteSpace(input.EffectiveTo))
			{
				if (!TryDate(input.EffectiveTo, out var to))
					return (laborClass, AvailabilityErrors.InvalidLaborClass);
				laborClass.EffectiveTo = to;
			}
			return (laborClass, AvailabilityErrors.None);
		}

		/// <summary>A posted segment as the service's adjustment (the service anchors a holdover's start and an early relief's end).</summary>
		public static ShiftSegmentAdjustment ToAdjustment(SegmentAdjustmentData input, int departmentId)
		{
			input ??= new SegmentAdjustmentData();
			return new ShiftSegmentAdjustment
			{
				ShiftSegmentAdjustmentId = Math.Max(0, input.ShiftSegmentAdjustmentId),
				DepartmentId = departmentId,
				ShiftDayId = input.ShiftDayId,
				UserId = input.UserId?.Trim(),
				DepartmentGroupId = input.DepartmentGroupId > 0 ? input.DepartmentGroupId : null,
				Kind = input.Kind,
				StartsOnUtc = input.StartsOnUtc.HasValue ? AsUtc(input.StartsOnUtc.Value) : default,
				EndsOnUtc = input.EndsOnUtc.HasValue ? AsUtc(input.EndsOnUtc.Value) : default
			};
		}

		public static AvailabilityWindowData WindowData(MemberAvailability w) => new AvailabilityWindowData
		{
			MemberAvailabilityId = w.MemberAvailabilityId,
			UserId = w.UserId,
			Kind = w.Kind,
			DaysOfWeek = w.DaysOfWeek,
			StartMinuteOfDay = w.DaysOfWeek == 0 ? null : w.StartMinuteOfDay,
			DurationMinutes = w.DaysOfWeek == 0 ? null : w.DurationMinutes,
			EffectiveFrom = w.DaysOfWeek == 0 ? null : Date(w.EffectiveFrom),
			EffectiveTo = w.DaysOfWeek == 0 ? null : Date(w.EffectiveTo),
			StartsOnUtc = w.DaysOfWeek == 0 && w.StartsOnUtc.HasValue ? DateTime.SpecifyKind(w.StartsOnUtc.Value, DateTimeKind.Utc) : (DateTime?)null,
			EndsOnUtc = w.DaysOfWeek == 0 && w.EndsOnUtc.HasValue ? DateTime.SpecifyKind(w.EndsOnUtc.Value, DateTimeKind.Utc) : (DateTime?)null,
			ResponseMinutes = w.Kind == (int)MemberAvailabilityKinds.Standby ? w.ResponseMinutes : null,
			StaffingLevel = w.StaffingLevel,
			Source = w.Source,
			ScheduledTaskId = w.ScheduledTaskId
		};

		/// <summary>A team view day with its per-kind member counts.</summary>
		public static TeamAvailabilityDayData TeamDayData(AvailabilityTeamDay day, Dictionary<string, string> names)
		{
			int Count(MemberAvailabilityKinds kind) => day.Counts != null && day.Counts.TryGetValue((int)kind, out var c) ? c : 0;
			return new TeamAvailabilityDayData
			{
				Date = Date(day.Date),
				StartsOnUtc = DateTime.SpecifyKind(day.StartsOnUtc, DateTimeKind.Utc),
				EndsOnUtc = DateTime.SpecifyKind(day.EndsOnUtc, DateTimeKind.Utc),
				Available = Count(MemberAvailabilityKinds.Available),
				Unavailable = Count(MemberAvailabilityKinds.Unavailable),
				Preferred = Count(MemberAvailabilityKinds.Preferred),
				Standby = Count(MemberAvailabilityKinds.Standby),
				Windows = (day.Windows ?? new List<AvailabilityWindow>()).Select(w => new TeamAvailabilityWindowData
				{
					MemberAvailabilityId = w.MemberAvailabilityId,
					UserId = w.UserId,
					Name = NameFor(names, w.UserId),
					Kind = w.Kind,
					StartsOnUtc = DateTime.SpecifyKind(w.StartsOnUtc, DateTimeKind.Utc),
					EndsOnUtc = DateTime.SpecifyKind(w.EndsOnUtc, DateTimeKind.Utc),
					ResponseMinutes = w.ResponseMinutes,
					StaffingLevel = w.StaffingLevel,
					IsRecurring = w.IsRecurring
				}).ToList()
			};
		}

		private static LaborClassData LaborClassOf(MemberLaborClass c, Dictionary<string, string> names) => new LaborClassData
		{
			MemberLaborClassId = c.MemberLaborClassId,
			UserId = c.UserId,
			Name = NameFor(names, c.UserId),
			ClassKind = c.ClassKind,
			CustomName = c.CustomName,
			EffectiveFrom = Date(c.EffectiveFrom),
			EffectiveTo = Date(c.EffectiveTo)
		};

		private static SegmentAdjustmentData SegmentOf(ShiftSegmentAdjustment a, Dictionary<string, string> names) => new SegmentAdjustmentData
		{
			ShiftSegmentAdjustmentId = a.ShiftSegmentAdjustmentId,
			ShiftDayId = a.ShiftDayId,
			UserId = a.UserId,
			Name = NameFor(names, a.UserId),
			DepartmentGroupId = a.DepartmentGroupId,
			Kind = a.Kind,
			StartsOnUtc = DateTime.SpecifyKind(a.StartsOnUtc, DateTimeKind.Utc),
			EndsOnUtc = DateTime.SpecifyKind(a.EndsOnUtc, DateTimeKind.Utc)
		};

		private ActionResult<AvailabilityActionResult> ActionReply(AvailabilityErrors error, int? id)
		{
			if (error == AvailabilityErrors.Disabled)
				return NotFound();
			var success = error == AvailabilityErrors.None;
			var result = new AvailabilityActionResult
			{
				Data = new AvailabilityActionResultData { Success = success, Error = success ? null : Code(error), Id = success ? id : null },
				PageSize = 1,
				Status = success ? ResponseHelper.Success : ResponseHelper.Failure
			};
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
