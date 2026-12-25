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
	/// External groups (another organization's resources) in run cards: with own resources first they fill only what the
	/// department's own cannot; with it off they rank with everything else. Station 1, on the call, is the external one.
	/// </summary>
	public partial class DispatchRecommendationServiceTests
	{
		private void MakeStationOneExternal(bool ownFirst = true)
		{
			_stationA.IsExternal = true;
			_config.OwnResourcesFirst = ownFirst;
		}

		private void UseClosestUnitMode()
		{
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
		}

		[TestCase(false, 1, TestName = "Closest external unit goes when own resources first is off")]
		[TestCase(true, 2, TestName = "Farther own unit goes when own resources first is on")]
		public async Task closest_unit_ranking_follows_the_setting(bool ownFirst, int expectedUnitId)
		{
			BuildCard(engineCount: 1);
			UseClosestUnitMode();
			MakeStationOneExternal(ownFirst);
			PlaceUnits((1, 39.7501, -104.9501), (2, 39.80, -104.95));

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle().Which.UnitId.Should().Be(expectedUnitId);
			result.Shortfalls.Should().BeEmpty();
		}

		[Test]
		public async Task external_units_fill_what_own_units_cannot()
		{
			BuildCard(engineCount: 2);
			UseClosestUnitMode();
			MakeStationOneExternal();
			PlaceUnits((1, 39.7501, -104.9501), (2, 39.80, -104.95));

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Select(u => u.UnitId).Should().Equal(2, 1);
			result.Shortfalls.Should().BeEmpty();
		}

		[Test]
		public async Task a_routed_drive_time_does_not_put_an_external_unit_ahead()
		{
			BuildCard(engineCount: 1);
			UseClosestUnitMode();
			MakeStationOneExternal();
			_config.UseRoutedEta = true;
			PlaceUnits((1, 39.7501, -104.9501), (2, 39.80, -104.95));
			_geoService.Setup(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(900);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.7501,-104.9501", It.IsAny<string>())).ReturnsAsync(30);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle().Which.UnitId.Should().Be(2);
		}

		[Test]
		public async Task an_own_unit_in_its_rest_period_still_goes_before_an_external_one()
		{
			BuildCard(engineCount: 1);
			UseClosestUnitMode();
			MakeStationOneExternal();
			_config.RestPeriodMinutes = 60;
			_runCardsService.Setup(x => x.GetLastUnitDispatchTimesAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<int, DateTime> { { 2, DateTime.UtcNow.AddMinutes(-5) } });
			PlaceUnits((1, 39.7501, -104.9501), (2, 39.80, -104.95));

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle().Which.UnitId.Should().Be(2);
		}

		[Test]
		public async Task station_based_fill_uses_every_own_station_before_an_external_one()
		{
			BuildCard(engineCount: 1, roleCount: 2);
			MakeStationOneExternal();

			var result = await _service.GetRecommendationAsync(BuildRequest());

			// The call sits in external Station 1's area; Station 2 is the department's own.
			result.Units.Should().ContainSingle().Which.UnitId.Should().Be(2);
			result.Personnel.Select(p => p.UserId).Should().Equal("user-2", "user-1");
			result.Shortfalls.Should().BeEmpty();
		}

		[Test]
		public async Task a_group_above_the_station_makes_its_units_external_wherever_they_work_from()
		{
			BuildCard(engineCount: 1);
			UseClosestUnitMode();
			_config.OwnResourcesFirst = true;
			var partner = new DepartmentGroup { DepartmentGroupId = 99, DepartmentId = DepartmentId, Name = "Partners", Type = (int)DepartmentGroupTypes.Orginizational, IsExternal = true };
			_stationA.ParentDepartmentGroupId = 99;
			_departmentGroupsService.Setup(x => x.GetAllGroupsForDepartmentUnlimitedAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentGroup> { partner, _stationA, _stationB });
			// Engine 1 reported from Station 2 (the department's own) today: it is still the partner's.
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId))
				.ReturnsAsync(new List<UnitState>
				{
					new UnitState { UnitId = 1, State = (int)UnitStateTypes.Available, DestinationId = StationBId, DestinationType = (int)DestinationEntityTypes.Station, Timestamp = DateTime.UtcNow }
				});
			PlaceUnits((1, 39.7501, -104.9501), (2, 39.80, -104.95));

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle().Which.UnitId.Should().Be(2);
		}

		[Test]
		public async Task conditional_count_and_first_arriving_rows_take_own_units_first()
		{
			var card = BuildCard();
			card.AlarmLevels.First().ResponsePackageId = EnginePackageId;
			var first = new ResponsePackageRow { ResponsePackageRowId = 9010, Label = "Closest resource", FillMode = (int)RequirementFillModes.EnsureFirstArriving, Targets = new List<RunCardTarget> { AnyUnitTarget() } };
			EnableConditions(Package(EnginePackageId, "Engine", PackageRow(9002, "Engine", 1, UnitTypeTarget(EngineTypeId)), first));
			MakeStationOneExternal();
			PlaceUnits((1, 39.7501, -104.9501), (2, 39.80, -104.95), (3, 39.7502, -104.9502));

			var ownFirst = await _service.GetRecommendationAsync(BuildRequest());

			// The external engine and ladder are both nearer, and would both be sent with the setting off.
			ownFirst.Units.Select(u => u.UnitId).Should().Equal(2);
			ownFirst.Decision.FirstArriving.Should().ContainSingle(f => f.AlreadyIncluded && f.ResourceName == "Engine 2");

			_config.OwnResourcesFirst = false;

			var together = await _service.GetRecommendationAsync(BuildRequest());

			together.Units.Select(u => u.UnitId).Should().Equal(1);
		}

		[Test]
		public async Task an_external_unit_is_never_a_move_up_donor()
		{
			BuildCard(engineCount: 1);
			_stationB.IsExternal = true;
			_config.MoveUpRecommendationsEnabled = true;
			_runCardsService.Setup(x => x.GetStationCoverageRequirementsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<StationCoverageRequirement>
				{
					new StationCoverageRequirement { StationCoverageRequirementId = 1, DepartmentId = DepartmentId, DepartmentGroupId = StationAId, UnitTypeId = EngineTypeId, MinimumAvailableCount = 1, IsEnabled = true }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			// The gap is still reported; only the partner's Engine 2 is not offered to fill it.
			result.MoveUps.Should().ContainSingle(m => m.StationGroupId == StationAId && m.SuggestedUnitId == null);
		}
	}
}
