using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Coverage;
using Resgrid.Model.Dashboard;
using Resgrid.Model.Dashboard.Widgets.Planning;
using Resgrid.Model.Services;

namespace Resgrid.Services.Dashboard.Widgets.Planning
{
	/// <summary>
	/// shifts.seats (shifts plan SM3 "shortfall alert plus a dashboard tile", §4.5): the open SM4 coverage alerts on SM3 seats, i.e. required
	/// positions and minimum complements (<see cref="ShiftCoverageAlertKinds.Position"/>, <see cref="ShiftCoverageAlertKinds.Complement"/>),
	/// on department-local dates from today through the next days. Reads the alerts worker 105 stored (no roster scan) through
	/// <see cref="IShiftCoverageService.GetOpenAlertsForUserAsync"/>, which applies the viewer's coverage access; a viewer it refuses gets
	/// CanView = false, as the Coverage pages 404 for them. Needs the coverage look-ahead and rotations (seats exist only with Shifts.Rotations).
	/// </summary>
	[DashboardWidget("shifts.seats")]
	public class ShiftSeatsWidgetProvider : IDashboardWidgetDataProvider
	{
		public const string AlertsUrl = "/User/ShiftCoverage/Alerts";

		private readonly IShiftCoverageService _shiftCoverageService;
		private readonly IShiftRotationService _shiftRotationService;

		public ShiftSeatsWidgetProvider(IShiftCoverageService shiftCoverageService, IShiftRotationService shiftRotationService)
		{
			_shiftCoverageService = shiftCoverageService;
			_shiftRotationService = shiftRotationService;
		}

		public async Task<object> GetDataAsync(DashboardWidgetContext context, CancellationToken cancellationToken)
		{
			var departmentId = context.DepartmentId;
			var days = Math.Max(1, context.GetInt("days", 7));
			var data = new ShiftSeatsWidgetData { Days = days, AlertsUrl = AlertsUrl };

			if (!await _shiftCoverageService.IsEnabledAsync(departmentId) || !await _shiftRotationService.IsEnabledAsync(departmentId))
				return data;

			data.Enabled = true;

			// Today through today + days - 1 (the Alerts page's convention), limited to what the viewer may see; null = no coverage access.
			var lookAhead = await _shiftCoverageService.GetOpenAlertsForUserAsync(departmentId, context.UserId, days - 1, cancellationToken);
			if (lookAhead == null)
				return data;

			data.CanView = true;
			Shape(data, lookAhead, departmentId, context.GetInt("maxItems", 5));
			return data;
		}

		/// <summary>A seat need: a required SM3 position or a minimum complement (group role needs are counts, not seats).</summary>
		public static bool IsSeat(int kind) =>
			kind == (int)ShiftCoverageAlertKinds.Position || kind == (int)ShiftCoverageAlertKinds.Complement;

		/// <summary>The shift day's seat view, as the Coverage pages' "Seats" button links it.</summary>
		public static string SeatsUrl(int shiftDayId) => "/User/ShiftRotations/Day/" + shiftDayId.ToString(CultureInfo.InvariantCulture);

		/// <summary>
		/// Keeps the department's open seat alerts still short, orders them by day, then start, then alert, counts them and lists the first
		/// <paramref name="maxItems"/> with their names from the look-ahead's lookups.
		/// </summary>
		public static void Shape(ShiftSeatsWidgetData data, ShiftCoverageLookAhead lookAhead, int departmentId, int maxItems)
		{
			var seats = (lookAhead?.OpenAlerts ?? new List<ShiftCoverageAlert>())
				.Where(a => a != null && a.DepartmentId == departmentId && IsSeat(a.Kind) && a.Shortfall > 0)
				.OrderBy(a => a.Day.Date)
				.ThenBy(a => a.StartsOnUtc)
				.ThenBy(a => a.ShiftCoverageAlertId)
				.ToList();

			data.AlertCount = seats.Count;
			data.SeatsShort = seats.Sum(a => a.Shortfall);
			data.ShiftDayCount = seats.Select(a => a.ShiftDayId).Distinct().Count();
			data.Items = seats.Take(Math.Max(0, maxItems)).Select(a => new ShiftSeatShortfallItem
			{
				AlertId = a.ShiftCoverageAlertId,
				ShiftId = a.ShiftId,
				ShiftDayId = a.ShiftDayId,
				ShiftName = Name(lookAhead.ShiftNames, a.ShiftId),
				Day = ShiftWidgetHelpers.DayKey(a.Day.Date),
				StartUtc = DateTime.SpecifyKind(a.StartsOnUtc, DateTimeKind.Utc),
				EndUtc = DateTime.SpecifyKind(a.EndsOnUtc, DateTimeKind.Utc),
				Kind = a.Kind == (int)ShiftCoverageAlertKinds.Complement ? "complement" : "position",
				ShiftPositionId = a.ShiftPositionId,
				SeatName = a.ShiftPositionId.HasValue ? Name(lookAhead.PositionNames, a.ShiftPositionId.Value) : null,
				GroupName = a.DepartmentGroupId.HasValue ? Name(lookAhead.GroupNames, a.DepartmentGroupId.Value) : null,
				Required = a.Required,
				Filled = a.Filled,
				Shortfall = a.Shortfall,
				Url = SeatsUrl(a.ShiftDayId)
			}).ToList();
		}

		private static string Name(Dictionary<int, string> names, int id) =>
			names != null && names.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;
	}
}
