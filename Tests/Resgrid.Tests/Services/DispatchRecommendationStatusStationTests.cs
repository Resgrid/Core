using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Units that move between stations during the day: the station picked with the unit's status (Set Status) is where a run
	/// card places it, not the station it was set up with; and a status option's own turnout replaces the department's.
	/// </summary>
	public partial class DispatchRecommendationServiceTests
	{
		private const int CrewAtStation = 900;
		private const int CrewAtHome = 901;

		private void SeedInQuartersStatuses(params UnitState[] states)
		{
			_customStateService.Setup(x => x.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CustomState>
			{
				new CustomState
				{
					CustomStateId = 90, DepartmentId = DepartmentId, Type = (int)CustomStateTypes.Unit,
					Details = new List<CustomStateDetail>
					{
						new CustomStateDetail { CustomStateDetailId = CrewAtStation, CustomStateId = 90, ButtonText = "Crew at station", BaseType = (int)ActionBaseTypes.InQuarters, TurnoutSeconds = 180 },
						new CustomStateDetail { CustomStateDetailId = CrewAtHome, CustomStateId = 90, ButtonText = "Crew at home", BaseType = (int)ActionBaseTypes.InQuarters, TurnoutSeconds = 420 }
					}
				}
			});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(states.ToList());
			_geoService.Setup(x => x.GetStationCoordinatesAsync(It.Is<DepartmentGroup>(g => g.DepartmentGroupId == StationBId)))
				.ReturnsAsync(new GeoMath.GeoPoint(39.70, -104.90));
		}

		private static UnitState At(int unitId, int state, int? stationId) => new UnitState
		{
			UnitId = unitId, State = state, Timestamp = DateTime.UtcNow, DestinationId = stationId, DestinationType = stationId.HasValue ? (int)DestinationEntityTypes.Station : (int?)null
		};

		private void UseClosestUnit() => _departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
			.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);

		[Test]
		public async Task closest_unit_measures_from_the_station_set_with_the_status()
		{
			BuildCard(engineCount: 1);
			UseClosestUnit();
			// The engines swapped stations: Engine 2 stands at station A, on top of the call.
			SeedInQuartersStatuses(At(1, CrewAtStation, StationBId), At(2, CrewAtStation, StationAId));

			var engine = (await _service.GetRecommendationAsync(BuildRequest())).Units.Should().ContainSingle().Subject;

			engine.UnitId.Should().Be(2);
			engine.PositionSource.Should().Be(UnitPositionSources.Station);
			engine.DistanceMeters.Should().BeApproximately(0, 1);
		}

		[Test]
		public async Task station_based_takes_a_unit_from_the_station_set_with_the_status()
		{
			BuildCard(engineCount: 2);
			SeedInQuartersStatuses(At(1, CrewAtStation, StationBId), At(2, CrewAtStation, StationAId));

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Select(u => (u.UnitId, u.SelectionReason)).Should().Equal(
				(2, RecommendationSelectionReasons.InGeofence), (1, RecommendationSelectionReasons.CascadeStation));
		}

		[Test]
		public async Task a_status_without_a_station_or_with_an_unknown_one_keeps_the_units_own_station()
		{
			BuildCard(engineCount: 1);
			UseClosestUnit();
			SeedInQuartersStatuses(At(1, CrewAtStation, 9999), At(2, CrewAtStation, null));

			var engine = (await _service.GetRecommendationAsync(BuildRequest())).Units.Should().ContainSingle().Subject;

			engine.UnitId.Should().Be(1);
			engine.DistanceMeters.Should().BeApproximately(0, 1);
		}

		[Test]
		public async Task the_statuss_turnout_replaces_the_departments_and_decides_a_tie()
		{
			BuildCard(engineCount: 1);
			UseClosestUnit();
			_config.InQuartersTurnoutSeconds = 60;
			// Both at station A; Engine 1's crew still has to come from home.
			SeedInQuartersStatuses(At(1, CrewAtHome, StationAId), At(2, CrewAtStation, StationAId));

			var engine = (await _service.GetRecommendationAsync(BuildRequest())).Units.Should().ContainSingle().Subject;

			engine.UnitId.Should().Be(2);
			engine.TurnoutSeconds.Should().Be(180);
			engine.ResponseSeconds.Should().Be(180);
		}
	}
}
