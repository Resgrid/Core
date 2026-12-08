using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// The time clock's place checks (shifts plan SM7 §7.3, M0458): the rule set's optional geofence against the department's stations, and
	/// station kiosks. A kiosk is a supervisor's station screen showing a code that rotates every 30 seconds; a member types or scans it on
	/// their own signed-in device, so the punch is theirs (no shared PIN, no device token) and is placed at that station without a position.
	/// </summary>
	public sealed partial class WorkforcePayService
	{
		/// <summary>The rule set in force today for the member's clock (null when none governs them).</summary>
		private async Task<WorkforcePayRuleSet> ClockRuleSetAsync(Ctx ctx, string userId)
		{
			try
			{
				var setup = await SetupAsync(ctx.DepartmentId);
				var roleIds = ((await _roles.GetRolesForUserAsync(userId, ctx.DepartmentId)) ?? new List<PersonnelRole>()).Select(r => r.PersonnelRoleId).ToArray();
				return RuleSetFor(setup, await PayMemberAsync(ctx.DepartmentId, userId), roleIds, TodayLocal(ctx.Department));
			}
			catch (WorkforcePayException) { throw; }
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return null;
			}
		}

		/// <summary>
		/// Where a member's own punch was made. A kiosk code (current or the previous 30-second slice) places it at the kiosk's station. Otherwise,
		/// with a geofence on the member's rule set, the position is checked against every station with a point (inside any is inside; the
		/// accuracy reported widens the radius up to its own size). Require refuses a punch without a position ("LocationRequired") or outside
		/// every station ("OutsideGeofence"); a department with no station points cannot be checked, and the punch is kept as NoStation.
		/// </summary>
		private async Task<(PunchGeofenceResults? Result, decimal? Distance, string KioskId)> PlaceOfPunchAsync(Ctx ctx, string userId, WorkforcePunchInput input)
		{
			if (!string.IsNullOrWhiteSpace(input.KioskCode))
			{
				var code = input.KioskCode.Trim();
				var kiosks = (await _rows.ListAsync<WorkforceTimeClockKiosk>(ctx.DepartmentId, new { IsArchived = false }, 0, 500))
					.Where(k => string.IsNullOrWhiteSpace(input.KioskId) || Same(k.Id, input.KioskId)).ToList();
				var kiosk = kiosks.FirstOrDefault(k => !string.IsNullOrWhiteSpace(k.CodeSecret) && TimeClockKioskCodes.IsValid(k.CodeSecret, code, Now));
				if (kiosk == null) throw Fail(400, "KioskCodeInvalid");
				return (PunchGeofenceResults.Kiosk, null, kiosk.Id);
			}

			var ruleSet = await ClockRuleSetAsync(ctx, userId);
			var mode = (TimeClockGeofenceModes)(ruleSet?.GeofenceMode ?? (int)TimeClockGeofenceModes.Off);
			if (mode == TimeClockGeofenceModes.Off) return (null, null, null);
			if (!TimeClockGeofence.IsValidPosition(input.Latitude, input.Longitude))
			{
				if (mode == TimeClockGeofenceModes.Require) throw Fail(400, "LocationRequired");
				return (PunchGeofenceResults.NoLocation, null, null);
			}

			List<(int DepartmentGroupId, GeoMath.GeoPoint Point)> stations;
			try { stations = _sources == null ? new List<(int, GeoMath.GeoPoint)>() : await _sources.GetStationPointsAsync(ctx.DepartmentId) ?? new List<(int, GeoMath.GeoPoint)>(); }
			catch (Exception ex)
			{
				// The check cannot run: Require fails closed (no punch is placed it cannot verify), Record keeps the punch unchecked.
				Framework.Logging.LogException(ex);
				if (mode == TimeClockGeofenceModes.Require) throw Fail(503, "TimeClockUnavailable");
				return (PunchGeofenceResults.NoStation, null, null);
			}
			if (stations.Count == 0) return (PunchGeofenceResults.NoStation, null, null);

			decimal? nearest = null;
			foreach (var station in stations)
			{
				var (result, distance) = TimeClockGeofence.Evaluate(station.Point, input.Latitude, input.Longitude, input.AccuracyMeters, ruleSet.GeofenceRadiusMeters);
				if (result == PunchGeofenceResults.Inside) return (PunchGeofenceResults.Inside, distance, null);
				if (distance.HasValue && (!nearest.HasValue || distance < nearest)) nearest = distance;
			}
			if (mode == TimeClockGeofenceModes.Require) throw Fail(400, "OutsideGeofence");
			return (PunchGeofenceResults.Outside, nearest, null);
		}

		public async Task<List<WorkforceTimeClockKiosk>> GetKiosksAsync(WorkforcePayActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.HoldsManagePay && !ctx.HoldsApprove) throw Fail(403, "PermissionRequired");
			var kiosks = await _rows.ListAsync<WorkforceTimeClockKiosk>(ctx.DepartmentId, null, 0, 500);
			foreach (var kiosk in kiosks) kiosk.CodeSecret = null;
			return kiosks.OrderBy(k => k.IsArchived).ThenBy(k => k.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		public async Task<WorkforceTimeClockKiosk> SaveKioskAsync(WorkforcePayActor actor, WorkforceTimeClockKiosk kiosk)
		{
			if (kiosk == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			if (!ctx.TimeClock) throw Fail(404, "TimeClockUnavailable");
			var name = Text(kiosk.Name, 100, true);
			if (kiosk.DepartmentGroupId.HasValue)
			{
				var group = await _groups.GetGroupByIdAsync(kiosk.DepartmentGroupId.Value, false);
				if (group == null || group.DepartmentId != ctx.DepartmentId) throw Fail(400, "InvalidInput");
			}
			var saved = await SaveConfigAsync(ctx, kiosk, (i, r) =>
			{
				r.Name = name; r.DepartmentGroupId = i.DepartmentGroupId; r.IsArchived = i.IsArchived;
				if (string.IsNullOrWhiteSpace(r.CodeSecret)) r.CodeSecret = TimeClockKioskCodes.NewSecret();
			});
			saved.CodeSecret = null;
			return saved;
		}

		public async Task<WorkforceKioskScreen> GetKioskScreenAsync(WorkforcePayActor actor, string kioskId)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.TimeClock || !ctx.Licensed) throw Fail(404, "TimeClockUnavailable");
			if (!ctx.HoldsManagePay && !ctx.HoldsApprove) throw Fail(403, "PermissionRequired");
			var kiosk = string.IsNullOrWhiteSpace(kioskId) ? null : await _rows.GetAsync<WorkforceTimeClockKiosk>(ctx.DepartmentId, kioskId);
			if (kiosk == null || kiosk.DepartmentId != ctx.DepartmentId || kiosk.IsArchived || string.IsNullOrWhiteSpace(kiosk.CodeSecret)) throw Fail(404, "KioskNotFound");
			string station = null;
			if (kiosk.DepartmentGroupId.HasValue)
			{
				var group = await _groups.GetGroupByIdAsync(kiosk.DepartmentGroupId.Value, false);
				if (group?.DepartmentId == ctx.DepartmentId) station = group.Name;
			}
			var now = Now;
			return new WorkforceKioskScreen
			{
				KioskId = kiosk.Id, Name = kiosk.Name, StationName = station, Code = TimeClockKioskCodes.Current(kiosk.CodeSecret, now), SecondsLeft = TimeClockKioskCodes.SecondsLeft(now)
			};
		}
	}
}
