using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Coverage;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftCoverage;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Coverage look-ahead (Shifts SM4, shifts plan SF-11, VS17, VS18; free): the needs short on the shift days ahead, grouped by day
	/// (each group's required roles, required positions and minimum complements, with how many members said they can work), and the open
	/// alerts the hourly analyzer (worker 105) recorded. Department admins and Create Shift holders see every group, group admins their own.
	/// Every page 404s while the Shifts module or the Shifts.Coverage flag is off, or for a member who supervises no shifts.
	/// <see cref="IShiftCoverageService"/> decides what is short and who sees it; this controller shapes pages.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftCoverageController : SecureBaseController
	{
		/// <summary>The look-ahead the page opens with.</summary>
		public const int DefaultDays = 14;

		/// <summary>The day options of the filter.</summary>
		public static readonly int[] DayOptions = { 7, 14, 21, 28 };

		private readonly IShiftCoverageService _coverage;
		private readonly IShiftRotationService _rotations;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCoverage.ShiftCoverage> _text;

		private ShiftCoverageAccess _access;

		public ShiftCoverageController(IShiftCoverageService coverage, IShiftRotationService rotations, IDepartmentsService departments,
			IDepartmentGroupsService groups, IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCoverage.ShiftCoverage> text)
		{
			_coverage = coverage;
			_rotations = rotations;
			_departments = departments;
			_groups = groups;
			_text = text;
		}

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			// One read decides the gate: GetAccessAsync is off (and CanView false) while the Shifts module or the Shifts.Coverage flag is off.
			_access = await _coverage.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.Enabled || !_access.CanView)
			{
				context.Result = NotFound();
				return;
			}

			await next();
		}

		[HttpGet]
		public async Task<IActionResult> Index(int? days, int? groupId, CancellationToken cancellationToken)
		{
			var span = ClampDays(days);
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				.Where(g => g != null && (_access.AllGroups || _access.GroupIds.Contains(g.DepartmentGroupId)))
				.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			if (groupId.HasValue && !groups.Any(g => g.DepartmentGroupId == groupId.Value))
				groupId = null;

			var lookAhead = await _coverage.GetLookAheadAsync(DepartmentId, UserId, span, groupId, cancellationToken);
			if (lookAhead == null)
				return NotFound();

			var model = new CoverageIndexView
			{
				Days = span,
				GroupId = groupId,
				Groups = groups.Select(g => new KeyValuePair<int, string>(g.DepartmentGroupId, g.Name)).ToList(),
				DayOptions = DayOptionsFor(span),
				RotationsOn = await _rotations.IsEnabledAsync(DepartmentId),
				DaysAhead = BuildDays(lookAhead, department, Text, CultureInfo.CurrentCulture),
				TotalShort = lookAhead.Needs.Sum(n => n.Shortfall),
				ShiftDays = lookAhead.Needs.Select(n => n.ShiftDayId).Distinct().Count()
			};
			return View(model);
		}

		[HttpGet]
		public async Task<IActionResult> Alerts(CancellationToken cancellationToken)
		{
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			// The stored open alerts only (today through the next DefaultDays - 1 days): the page needs no roster scan.
			var alerts = await _coverage.GetOpenAlertsForUserAsync(DepartmentId, UserId, DefaultDays - 1, cancellationToken);
			if (alerts == null)
				return NotFound();

			return View(new CoverageAlertsView
			{
				Alerts = BuildAlerts(alerts, department, Text, CultureInfo.CurrentCulture),
				RotationsOn = await _rotations.IsEnabledAsync(DepartmentId)
			});
		}

		private string Text(string key) => _text[key].Value;

		// ---------------------------------------------------------------- shaping (public static so tests can reach it)

		/// <summary>The look-ahead's day count within the page's bounds.</summary>
		public static int ClampDays(int? days) => Math.Max(1, Math.Min(days ?? DefaultDays, 31));

		/// <summary>The filter's day options with the page's own span among them, so another filter's submit keeps the range shown.</summary>
		public static List<int> DayOptionsFor(int days) => DayOptions.Append(ClampDays(days)).Distinct().OrderBy(d => d).ToList();

		/// <summary>The needs grouped by department-local date, each with its open alert's first seen and notified moments.</summary>
		public static List<CoverageDayView> BuildDays(ShiftCoverageLookAhead lookAhead, Department department, Func<string, string> text, CultureInfo culture)
		{
			culture ??= CultureInfo.CurrentCulture;
			var alerts = (lookAhead?.OpenAlerts ?? new List<ShiftCoverageAlert>()).Where(a => !string.IsNullOrWhiteSpace(a.Fingerprint))
				.GroupBy(a => a.Fingerprint).ToDictionary(g => g.Key, g => g.First());
			var result = new List<CoverageDayView>();
			foreach (var day in (lookAhead?.Needs ?? new List<ShiftCoverageNeed>()).GroupBy(n => n.Day.Date).OrderBy(g => g.Key))
			{
				var view = new CoverageDayView { DayText = day.Key.ToString("D", CultureInfo.CurrentUICulture) };
				foreach (var need in day.OrderBy(n => n.StartsOnUtc).ThenBy(n => n.ShiftName, StringComparer.CurrentCultureIgnoreCase).ThenBy(n => n.Kind))
				{
					alerts.TryGetValue(need.Fingerprint, out var alert);
					view.Rows.Add(new CoverageRowView
					{
						ShiftDayId = need.ShiftDayId,
						ShiftName = need.ShiftName ?? Format(text("UnknownShift"), culture, need.ShiftId),
						Starts = Moment(need.StartsOnUtc, department, culture),
						GroupName = need.GroupId.HasValue ? need.GroupName ?? Format(text("UnknownGroup"), culture, need.GroupId.Value) : text("NoGroup"),
						Kind = need.Kind,
						KindText = KindText(need.Kind, text),
						NeedName = NeedName(need.Kind, need.RoleId, need.RoleName, need.ShiftPositionId, need.PositionName, text, culture),
						Required = need.Required,
						Filled = need.Filled,
						Shortfall = need.Shortfall,
						Available = need.AvailableCount,
						AlertFirstSeen = alert == null ? null : Moment(alert.FirstSeenOn, department, culture),
						AlertNotified = alert?.NotifiedOn == null ? null : Moment(alert.NotifiedOn.Value, department, culture),
						IsSeat = need.Kind != (int)ShiftCoverageAlertKinds.GroupRole,
						SeatAt = need.Kind != (int)ShiftCoverageAlertKinds.GroupRole && need.AtUtc.HasValue
							? DateTime.SpecifyKind(need.AtUtc.Value, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
							: null
					});
				}

				result.Add(view);
			}

			return result;
		}

		/// <summary>The open alerts, soonest first, with their names from the look-ahead's lookups.</summary>
		public static List<CoverageAlertRowView> BuildAlerts(ShiftCoverageLookAhead lookAhead, Department department, Func<string, string> text, CultureInfo culture)
		{
			culture ??= CultureInfo.CurrentCulture;
			string Name(Dictionary<int, string> names, int? id) => id.HasValue && names != null && names.TryGetValue(id.Value, out var name) ? name : null;
			return (lookAhead?.OpenAlerts ?? new List<ShiftCoverageAlert>()).OrderBy(a => a.StartsOnUtc).ThenBy(a => a.ShiftCoverageAlertId).Select(a => new CoverageAlertRowView
			{
				ShiftDayId = a.ShiftDayId,
				DayText = a.Day.ToString("D", CultureInfo.CurrentUICulture),
				ShiftName = Name(lookAhead.ShiftNames, a.ShiftId) ?? Format(text("UnknownShift"), culture, a.ShiftId),
				Starts = Moment(a.StartsOnUtc, department, culture),
				GroupName = a.DepartmentGroupId.HasValue ? Name(lookAhead.GroupNames, a.DepartmentGroupId) ?? Format(text("UnknownGroup"), culture, a.DepartmentGroupId.Value) : text("NoGroup"),
				Kind = a.Kind,
				KindText = KindText(a.Kind, text),
				NeedName = NeedName(a.Kind, a.RoleId, Name(lookAhead.RoleNames, a.RoleId), a.ShiftPositionId, Name(lookAhead.PositionNames, a.ShiftPositionId), text, culture),
				Required = a.Required,
				Filled = a.Filled,
				Shortfall = a.Shortfall,
				FirstSeen = Moment(a.FirstSeenOn, department, culture),
				LastSeen = Moment(a.LastSeenOn, department, culture),
				Notified = a.NotifiedOn.HasValue ? Moment(a.NotifiedOn.Value, department, culture) : null,
				IsSeat = a.Kind != (int)ShiftCoverageAlertKinds.GroupRole
			}).ToList();
		}

		/// <summary>"Role", "Position" or "Minimum complement".</summary>
		public static string KindText(int kind, Func<string, string> text) =>
			Enum.IsDefined(typeof(ShiftCoverageAlertKinds), kind) ? text("Kind." + (ShiftCoverageAlertKinds)kind) : kind.ToString(CultureInfo.InvariantCulture);

		/// <summary>The role's name for a group role need, else the position's name (unknown ids as "Role #3" / "Position #9").</summary>
		public static string NeedName(int kind, int? roleId, string roleName, int? positionId, string positionName, Func<string, string> text, CultureInfo culture)
		{
			if (kind == (int)ShiftCoverageAlertKinds.GroupRole)
				return !string.IsNullOrWhiteSpace(roleName) ? roleName : Format(text("UnknownRole"), culture, roleId ?? 0);
			return !string.IsNullOrWhiteSpace(positionName) ? positionName : Format(text("UnknownPosition"), culture, positionId ?? 0);
		}

		private static string Moment(DateTime utc, Department department, CultureInfo culture)
		{
			if (utc == default)
				return string.Empty;
			var local = DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString("ddd", CultureInfo.CurrentUICulture) + " " + local.ToString("d", culture) + " " +
			       local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", culture);
		}

		private static string Format(string text, CultureInfo culture, params object[] args)
		{
			try
			{
				return string.Format(culture, text ?? string.Empty, args);
			}
			catch (FormatException)
			{
				return text;
			}
		}
	}
}
