using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Coverage;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.Coverage;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM4 coverage look-ahead for the apps (free; shifts plan SM4, SF-11, VS17, VS18): what the caller may read, the needs short on
	/// the shift days ahead (group roles, positions, minimum complements, with the available count) and the open shortfall alerts the hourly
	/// analyzer recorded. Every route is 404 while the Shifts module or the Shifts.Coverage flag is off (department admins included).
	/// GetCoverageAccess then answers 200 with CanView false for a member who supervises no shifts; the data routes (GetLookAhead,
	/// GetOpenAlerts) answer 403 for that member. Each request takes one access decision (<see cref="IShiftCoverageService.GetAccessAsync"/>).
	/// <see cref="IShiftCoverageService"/> decides what is short and who sees it (department admins and Create Shift holders every group,
	/// group admins their own).
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class CoverageController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private const string DateFormat = "yyyy-MM-dd";

		/// <summary>The most days GetLookAhead and GetOpenAlerts read.</summary>
		public const int MaxDays = 31;

		private readonly IShiftCoverageService _coverage;

		/// <summary>Shifts coverage look-ahead for the apps.</summary>
		public CoverageController(IShiftCoverageService coverage)
		{
			_coverage = coverage;
		}
		#endregion Members and Constructors

		/// <summary>What the caller may read of coverage: 200 with CanView false for a member who supervises no shifts; 404 while coverage is off.</summary>
		[HttpGet("GetCoverageAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetCoverageAccessResult>> GetCoverageAccess()
		{
			var access = await _coverage.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.Enabled)
				return NotFound();
			return Reply(new GetCoverageAccessResult
			{
				Data = new CoverageAccessResultData
				{
					Enabled = access.Enabled,
					CanView = access.CanView,
					AllGroups = access.AllGroups,
					GroupIds = (access.GroupIds ?? new HashSet<int>()).OrderBy(x => x).ToList()
				}
			});
		}

		/// <summary>
		/// The needs short on shift days not started from today (department local) through today + days - 1 (1–31, default 14), optionally for
		/// one group (its needs and the shift-wide needs of shifts that have it), with the open alerts in that range.
		/// </summary>
		[HttpGet("GetLookAhead")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetCoverageLookAheadResult>> GetLookAhead(int days = 14, int? groupId = null, CancellationToken cancellationToken = default)
		{
			var access = await _coverage.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.Enabled)
				return NotFound();
			if (days < 1 || days > MaxDays)
				return BadRequest();
			if (!access.CanView)
				return Forbid();

			var lookAhead = await _coverage.GetLookAheadAsync(DepartmentId, UserId, days, groupId, cancellationToken);
			if (lookAhead == null)
				return await RefusedAsync();

			var alertIds = lookAhead.OpenAlerts.Where(a => !string.IsNullOrWhiteSpace(a.Fingerprint)).GroupBy(a => a.Fingerprint)
				.ToDictionary(g => g.Key, g => g.First().ShiftCoverageAlertId);
			var data = new CoverageLookAheadResultData
			{
				FromDate = Date(lookAhead.FromLocal),
				ToDate = Date(lookAhead.ToLocal),
				Needs = lookAhead.Needs.Select(n => NeedData(n, alertIds)).ToList(),
				OpenAlerts = lookAhead.OpenAlerts.Select(a => AlertData(a, lookAhead)).ToList()
			};
			return Reply(new GetCoverageLookAheadResult { Data = data }, data.Needs.Count);
		}

		/// <summary>The open shortfall alerts from today (department local) through today + daysAhead (0–31, default 7) the caller may see.</summary>
		[HttpGet("GetOpenAlerts")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetCoverageAlertsResult>> GetOpenAlerts(int daysAhead = 7, CancellationToken cancellationToken = default)
		{
			var access = await _coverage.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.Enabled)
				return NotFound();
			if (daysAhead < 0 || daysAhead > MaxDays)
				return BadRequest();
			if (!access.CanView)
				return Forbid();

			var alerts = await _coverage.GetOpenAlertsForUserAsync(DepartmentId, UserId, daysAhead, cancellationToken);
			if (alerts == null)
				return await RefusedAsync();

			var result = new GetCoverageAlertsResult { Data = alerts.OpenAlerts.Select(a => AlertData(a, alerts)).ToList() };
			return Reply(result, result.Data.Count);
		}

		#region Helpers
		/// <summary>The read refused after access was granted (coverage turned off or the member's scope changed in between): 404 when off, else 403.</summary>
		private async Task<ActionResult> RefusedAsync() => await _coverage.IsEnabledAsync(DepartmentId) ? (ActionResult)Forbid() : NotFound();

		private static string Date(DateTime date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		private static string Name(Dictionary<int, string> names, int? id) =>
			id.HasValue && names != null && names.TryGetValue(id.Value, out var name) ? name : null;

		private static CoverageNeedResultData NeedData(ShiftCoverageNeed n, IReadOnlyDictionary<string, int> alertIds) => new CoverageNeedResultData
		{
			ShiftId = n.ShiftId,
			ShiftName = n.ShiftName,
			ShiftDayId = n.ShiftDayId,
			Day = Date(n.Day),
			StartsOn = Utc(n.StartsOnUtc),
			EndsOn = Utc(n.EndsOnUtc),
			Kind = n.Kind,
			GroupId = n.GroupId,
			GroupName = n.GroupName,
			RoleId = n.RoleId,
			RoleName = n.RoleName,
			PositionId = n.ShiftPositionId,
			PositionName = n.PositionName,
			Required = n.Required,
			Filled = n.Filled,
			Shortfall = n.Shortfall,
			AvailableCount = n.AvailableCount,
			Fingerprint = n.Fingerprint,
			AlertId = alertIds != null && alertIds.TryGetValue(n.Fingerprint, out var id) ? id : null
		};

		private static CoverageAlertResultData AlertData(ShiftCoverageAlert a, ShiftCoverageLookAhead names) => new CoverageAlertResultData
		{
			AlertId = a.ShiftCoverageAlertId,
			ShiftId = a.ShiftId,
			ShiftName = Name(names?.ShiftNames, a.ShiftId),
			ShiftDayId = a.ShiftDayId,
			Day = Date(a.Day),
			StartsOn = Utc(a.StartsOnUtc),
			EndsOn = Utc(a.EndsOnUtc),
			Kind = a.Kind,
			GroupId = a.DepartmentGroupId,
			GroupName = Name(names?.GroupNames, a.DepartmentGroupId),
			RoleId = a.RoleId,
			RoleName = Name(names?.RoleNames, a.RoleId),
			PositionId = a.ShiftPositionId,
			PositionName = Name(names?.PositionNames, a.ShiftPositionId),
			Required = a.Required,
			Filled = a.Filled,
			Shortfall = a.Shortfall,
			FirstSeenOn = Utc(a.FirstSeenOn),
			LastSeenOn = Utc(a.LastSeenOn),
			NotifiedOn = a.NotifiedOn.HasValue ? Utc(a.NotifiedOn.Value) : null
		};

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
