using System;
using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>Where a unit is measured from and how long it needs before it is moving.</summary>
	public readonly struct UnitResponseOriginResult
	{
		public UnitResponseOriginResult(GeoMath.GeoPoint? point, UnitPositionSources source, int turnoutSeconds)
		{
			Point = point;
			Source = source;
			TurnoutSeconds = turnoutSeconds;
		}

		public GeoMath.GeoPoint? Point { get; }

		public UnitPositionSources Source { get; }

		public int TurnoutSeconds { get; }
	}

	/// <summary>What a unit's latest status says about where it stands and how fast it gets moving.</summary>
	public readonly struct UnitStatusPlacement
	{
		public UnitStatusPlacement(bool inQuarters, int? namedStationGroupId, int? turnoutSeconds)
		{
			InQuarters = inQuarters;
			NamedStationGroupId = namedStationGroupId;
			TurnoutSeconds = turnoutSeconds;
		}

		/// <summary>The status is a custom status with the In Quarters base type.</summary>
		public bool InQuarters { get; }

		/// <summary>The station picked with the status (Set Status, the apps), not yet checked against the department's groups.</summary>
		public int? NamedStationGroupId { get; }

		/// <summary>The status option's own turnout (<see cref="CustomStateDetail.TurnoutSeconds"/>); null uses the department's.</summary>
		public int? TurnoutSeconds { get; }
	}

	/// <summary>
	/// Places a unit and times its turnout for dispatch ranking. The run card engine and the nearest-unit board both
	/// rank on this, so a unit is measured the same way in each: response time = turnout + travel.
	/// </summary>
	public static class UnitResponseOrigin
	{
		/// <summary>Roads run roughly a third longer than the straight line between two points.</summary>
		public const double EstimatedRoadDistanceFactor = 1.3;

		/// <summary>A blended urban/suburban response speed (40 km/h) for straight-line travel estimates.</summary>
		public const double EstimatedSpeedMetersPerSecond = 40000d / 3600d;

		/// <summary>
		/// True when the unit's current status is a custom status whose base type is In Quarters. Built-in statuses are
		/// never in quarters: only ids found among the department's custom status details count.
		/// </summary>
		public static bool IsInQuarters(int stateId, IReadOnlyDictionary<int, CustomStateDetail> customDetails)
		{
			return customDetails != null
				&& customDetails.TryGetValue(stateId, out var detail)
				&& detail != null
				&& detail.BaseType == (int)ActionBaseTypes.InQuarters;
		}

		/// <summary>
		/// Reads the unit's latest status: whether it is in quarters, the station it was set with, and the status option's
		/// own turnout. A unit with no status yet has none of these.
		/// </summary>
		public static UnitStatusPlacement ReadStatus(UnitState state, IReadOnlyDictionary<int, CustomStateDetail> customDetails)
		{
			if (state == null)
				return default;

			CustomStateDetail detail = null;
			customDetails?.TryGetValue(state.State, out detail);

			return new UnitStatusPlacement(IsInQuarters(state.State, customDetails), NamedStation(state, detail),
				detail?.TurnoutSeconds is int seconds ? Math.Clamp(seconds, 0, DispatchRecommendationConfig.MaximumTurnoutSeconds) : null);
		}

		/// <summary>
		/// The station a status was set with. Rows written without a destination type count only when the option offers
		/// stations and nothing else: otherwise the id could be a call's or a POI's.
		/// </summary>
		private static int? NamedStation(UnitState state, CustomStateDetail detail)
		{
			if (state.DestinationId.GetValueOrDefault() <= 0)
				return null;

			var type = state.DestinationType.ToDestinationEntityType();

			if (type == DestinationEntityTypes.Station || type == DestinationEntityTypes.None && detail?.DetailType == (int)CustomStateDetailTypes.Stations)
				return state.DestinationId;

			return null;
		}

		/// <summary>
		/// The station the unit works from right now: the one its latest status was set with, while that is still a group of
		/// the department (<paramref name="groupsById"/>), else the unit's own station. Units that move between stations
		/// during the day are placed, and counted for their station, where the status says they are.
		/// </summary>
		public static int? OperatingStationId(Unit unit, UnitStatusPlacement placement, IReadOnlyDictionary<int, DepartmentGroup> groupsById)
		{
			return placement.NamedStationGroupId.HasValue && groupsById != null && groupsById.ContainsKey(placement.NamedStationGroupId.Value)
				? placement.NamedStationGroupId
				: unit?.StationGroupId;
		}

		/// <summary>
		/// A unit in an In Quarters status is measured from its station whatever its GPS says: a tablet on a desk or a
		/// crew phone that went home is not where the vehicle is. Otherwise its live fix wins, and a unit with no fix is
		/// taken to be at its station. The turnout follows the position: from a station the crew still has to get to the
		/// vehicle and out the door; a unit already out only has to turn toward the call. A turnout set on the status
		/// itself (<paramref name="statusTurnoutSeconds"/>: "crew at station" against "crew at home") replaces both.
		/// </summary>
		public static UnitResponseOriginResult Resolve(bool inQuarters, GeoMath.GeoPoint? liveFix, GeoMath.GeoPoint? station,
			DispatchRecommendationConfig config, int? statusTurnoutSeconds = null)
		{
			var inQuartersTurnout = Math.Max(0, statusTurnoutSeconds ?? config?.InQuartersTurnoutSeconds ?? 0);
			var mobileTurnout = Math.Max(0, statusTurnoutSeconds ?? config?.MobileTurnoutSeconds ?? 0);

			if (inQuarters && station.HasValue)
				return new UnitResponseOriginResult(station, UnitPositionSources.Station, inQuartersTurnout);

			if (liveFix.HasValue)
				return new UnitResponseOriginResult(liveFix, UnitPositionSources.Live, mobileTurnout);

			if (station.HasValue)
				return new UnitResponseOriginResult(station, UnitPositionSources.Station, inQuartersTurnout);

			return new UnitResponseOriginResult(null, UnitPositionSources.None, 0);
		}

		/// <summary>Straight-line travel time at <see cref="EstimatedSpeedMetersPerSecond"/> over a road-adjusted distance.</summary>
		public static double EstimateTravelSeconds(double distanceMeters)
		{
			return Math.Round(distanceMeters * EstimatedRoadDistanceFactor / EstimatedSpeedMetersPerSecond);
		}

		/// <summary>
		/// The response time a closest-unit ranking orders on: whole seconds, rounded as the dispatch screens show them
		/// (m:ss, half up), so the order always agrees with the times on screen. Resources level on the second then go
		/// nearest first (straight-line distance) in every ranking: units sharing a station share its drive time, and a
		/// router's fraction of a second is not a reason to send the farther one. Thresholds (time conditions,
		/// waiting-call limits) still compare the unrounded seconds.
		/// </summary>
		public static double RankingSeconds(double responseSeconds)
		{
			return Math.Round(responseSeconds, MidpointRounding.AwayFromZero);
		}

		/// <summary><see cref="RankingSeconds(double)"/>, with no time ranking last.</summary>
		public static double RankingSeconds(double? responseSeconds)
		{
			return responseSeconds.HasValue ? RankingSeconds(responseSeconds.Value) : double.MaxValue;
		}
	}
}
