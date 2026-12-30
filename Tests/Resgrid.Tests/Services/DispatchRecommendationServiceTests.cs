using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Tests.Helpers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public partial class DispatchRecommendationServiceTests
	{
		private const int DepartmentId = 1;
		private const int EngineTypeId = 100;
		private const int LadderTypeId = 101;
		private const int FirefighterRoleId = 200;
		private const int StationAId = 10;
		private const int StationBId = 20;

		private Mock<IRunCardsService> _runCardsService;
		private Mock<IUnitsService> _unitsService;
		private Mock<IActionLogsService> _actionLogsService;
		private Mock<IUserStateService> _userStateService;
		private Mock<IPersonnelRolesService> _personnelRolesService;
		private Mock<ICustomStateService> _customStateService;
		private Mock<IDepartmentGroupsService> _departmentGroupsService;
		private Mock<IDepartmentSettingsService> _departmentSettingsService;
		private Mock<IGeoService> _geoService;
		private Mock<IPersonnelLocationResolver> _personnelLocationResolver;
		private Mock<IShiftsService> _shiftsService;
		private Mock<Resgrid.Model.Repositories.IRunCardActivationsRepository> _runCardActivationsRepository;
		private Mock<Resgrid.Model.Providers.IEventAggregator> _eventAggregator;
		private Mock<IDepartmentsService> _departmentsService;
		private Mock<IResponsePackagesService> _responsePackagesService;
		private Mock<Resgrid.Model.Repositories.IRunCardDecisionsRepository> _runCardDecisionsRepository;
		private Mock<IFeatureToggleService> _featureToggleService;
		private Mock<IOutstandingRequirementsService> _outstandingRequirementsService;
		private Mock<ICallsService> _callsService;
		private DispatchRecommendationService _service;

		private DepartmentGroup _stationA;
		private DepartmentGroup _stationB;
		private DispatchRecommendationConfig _config;

		[SetUp]
		public void SetUp()
		{
			_runCardsService = new Mock<IRunCardsService>();
			_unitsService = new Mock<IUnitsService>();
			_actionLogsService = new Mock<IActionLogsService>();
			_userStateService = new Mock<IUserStateService>();
			_personnelRolesService = new Mock<IPersonnelRolesService>();
			_customStateService = new Mock<ICustomStateService>();
			_departmentGroupsService = new Mock<IDepartmentGroupsService>();
			_departmentSettingsService = new Mock<IDepartmentSettingsService>();
			_geoService = new Mock<IGeoService>();
			_geoService.BridgeTravelEstimates();
			_personnelLocationResolver = new Mock<IPersonnelLocationResolver>();
			_shiftsService = new Mock<IShiftsService>();
			_runCardActivationsRepository = new Mock<Resgrid.Model.Repositories.IRunCardActivationsRepository>();
			_eventAggregator = new Mock<Resgrid.Model.Providers.IEventAggregator>();
			_departmentsService = new Mock<IDepartmentsService>();
			_responsePackagesService = new Mock<IResponsePackagesService>();
			_runCardDecisionsRepository = new Mock<Resgrid.Model.Repositories.IRunCardDecisionsRepository>();
			_featureToggleService = new Mock<IFeatureToggleService>();
			_outstandingRequirementsService = new Mock<IOutstandingRequirementsService>();
			_callsService = new Mock<ICallsService>();

			_stationA = new DepartmentGroup { DepartmentGroupId = StationAId, DepartmentId = DepartmentId, Name = "Station 1", Type = (int)DepartmentGroupTypes.Station };
			_stationB = new DepartmentGroup { DepartmentGroupId = StationBId, DepartmentId = DepartmentId, Name = "Station 2", Type = (int)DepartmentGroupTypes.Station };
			_config = new DispatchRecommendationConfig();

			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.StationBased);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationAutoDispatchAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(false);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationConfigAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(() => _config);
			_departmentSettingsService.Setup(x => x.GetDispatchShiftInsteadOfGroupAsync(DepartmentId))
				.ReturnsAsync(false);

			_unitsService.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(DepartmentId))
				.ReturnsAsync(new List<Unit>
				{
					new Unit { UnitId = 1, DepartmentId = DepartmentId, Name = "Engine 1", Type = "Engine", StationGroupId = StationAId, StationGroup = _stationA },
					new Unit { UnitId = 2, DepartmentId = DepartmentId, Name = "Engine 2", Type = "Engine", StationGroupId = StationBId, StationGroup = _stationB },
					new Unit { UnitId = 3, DepartmentId = DepartmentId, Name = "Ladder 1", Type = "Ladder", StationGroupId = StationAId, StationGroup = _stationA }
				});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId))
				.ReturnsAsync(new List<UnitState>());
			_unitsService.Setup(x => x.GetUnitTypesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<UnitType>
				{
					new UnitType { UnitTypeId = EngineTypeId, DepartmentId = DepartmentId, Type = "Engine" },
					new UnitType { UnitTypeId = LadderTypeId, DepartmentId = DepartmentId, Type = "Ladder" }
				});
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>());
			_unitsService.Setup(x => x.GetUnitStaffingForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<int, UnitRoleStaffingResult>());

			_customStateService.Setup(x => x.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<CustomState>());
			_customStateService.Setup(x => x.GetActivePersonnelStateForDepartmentAsync(DepartmentId))
				.ReturnsAsync((CustomState)null);
			_customStateService.Setup(x => x.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId))
				.ReturnsAsync((CustomState)null);

			_personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
				{
					{ "user-1", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = FirefighterRoleId, Name = "Firefighter" } } },
					{ "user-2", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = FirefighterRoleId, Name = "Firefighter" } } }
				});
			_actionLogsService.Setup(x => x.GetLastActionLogsForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<ActionLog>());
			_userStateService.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new List<UserState>());
			_departmentGroupsService.Setup(x => x.GetAllDepartmentGroupsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<string, DepartmentGroup>
				{
					{ "user-1", _stationA },
					{ "user-2", _stationB }
				});
			_departmentGroupsService.Setup(x => x.GetGroupByIdAsync(StationAId, It.IsAny<bool>())).ReturnsAsync(_stationA);
			_departmentGroupsService.Setup(x => x.GetGroupByIdAsync(StationBId, It.IsAny<bool>())).ReturnsAsync(_stationB);
			_departmentGroupsService.Setup(x => x.GetAllGroupsForDepartmentUnlimitedAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentGroup> { _stationA, _stationB });

			_geoService.Setup(x => x.OrderStationsByDistanceAsync(DepartmentId, It.IsAny<double>(), It.IsAny<double>()))
				.ReturnsAsync(new List<StationDistanceResult>
				{
					new StationDistanceResult { Station = _stationA, Latitude = 39.75, Longitude = -104.95, DistanceMeters = 100, ContainsPoint = true, HasGeofence = true },
					new StationDistanceResult { Station = _stationB, Latitude = 39.70, Longitude = -104.90, DistanceMeters = 5000, ContainsPoint = false, HasGeofence = true }
				});
			_geoService.Setup(x => x.GetStationCoordinatesAsync(It.IsAny<DepartmentGroup>()))
				.ReturnsAsync(new GeoMath.GeoPoint(39.75, -104.95));

			_personnelLocationResolver.Setup(x => x.GetLatestLocationsAsync(DepartmentId, It.IsAny<int>(), It.IsAny<DateTime?>()))
				.ReturnsAsync(new Dictionary<string, ResolvedPersonnelLocation>());

			_runCardsService.Setup(x => x.GetLastUnitDispatchTimesAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<int, DateTime>());
			_runCardsService.Setup(x => x.GetLastUserDispatchTimesAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<string, DateTime>());
			_runCardsService.Setup(x => x.GetStationCoverageRequirementsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<StationCoverageRequirement>());

			_service = new DispatchRecommendationService(
				_runCardsService.Object,
				_unitsService.Object,
				_actionLogsService.Object,
				_userStateService.Object,
				_personnelRolesService.Object,
				_customStateService.Object,
				_departmentGroupsService.Object,
				_departmentSettingsService.Object,
				_geoService.Object,
				_personnelLocationResolver.Object,
				_shiftsService.Object,
				_runCardActivationsRepository.Object,
				_eventAggregator.Object,
				_departmentsService.Object,
				_responsePackagesService.Object,
				_runCardDecisionsRepository.Object,
				_featureToggleService.Object,
				_outstandingRequirementsService.Object,
				Mock.Of<IDispatchTriggerFactsService>(),
				_callsService.Object);
		}

		private RunCard BuildCard(int engineCount = 0, int roleCount = 0, int alarmLevel = 1)
		{
			var level = new RunCardAlarmLevel
			{
				RunCardAlarmLevelId = 50,
				RunCardId = 5,
				AlarmLevel = alarmLevel,
				UnitRequirements = new List<RunCardUnitRequirement>(),
				RoleRequirements = new List<RunCardRoleRequirement>()
			};

			if (engineCount > 0)
				level.UnitRequirements.Add(new RunCardUnitRequirement { RunCardUnitRequirementId = 1000, RunCardAlarmLevelId = 50, UnitTypeId = EngineTypeId, RequiredCount = engineCount });

			if (roleCount > 0)
				level.RoleRequirements.Add(new RunCardRoleRequirement { RunCardRoleRequirementId = 2000, RunCardAlarmLevelId = 50, PersonnelRoleId = FirefighterRoleId, RequiredCount = roleCount });

			var card = new RunCard
			{
				RunCardId = 5,
				DepartmentId = DepartmentId,
				Name = "Structure Fire",
				AlarmLevels = new List<RunCardAlarmLevel> { level },
				Triggers = new List<RunCardTrigger>(),
				AvailabilitySelections = new List<RunCardAvailabilitySelection>()
			};

			_runCardsService.Setup(x => x.GetMatchingRunCardAsync(DepartmentId, It.IsAny<DispatchTriggerFacts>()))
				.ReturnsAsync(card);

			return card;
		}

		private static DispatchRecommendationRequest BuildRequest(double? lat = 39.75, double? lon = -104.95)
		{
			return new DispatchRecommendationRequest
			{
				DepartmentId = DepartmentId,
				Priority = 3,
				CallTypeName = "Structure Fire",
				Latitude = lat,
				Longitude = lon,
				TargetAlarmLevel = 1
			};
		}

		[Test]
		public async Task returns_noop_result_when_no_card_matches()
		{
			_runCardsService.Setup(x => x.GetMatchingRunCardAsync(DepartmentId, It.IsAny<DispatchTriggerFacts>()))
				.ReturnsAsync((RunCard)null);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.MatchedRunCardId.Should().BeNull();
			result.HasRecommendations.Should().BeFalse();
		}

		[Test]
		public async Task station_based_fills_from_containing_station_then_cascades()
		{
			BuildCard(engineCount: 2);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().HaveCount(2);
			result.Units[0].UnitId.Should().Be(1);
			result.Units[0].SelectionReason.Should().Be(RecommendationSelectionReasons.InGeofence);
			result.Units[0].CascadeDepth.Should().Be(0);
			result.Units[1].UnitId.Should().Be(2);
			result.Units[1].SelectionReason.Should().Be(RecommendationSelectionReasons.CascadeStation);
			result.Units[1].CascadeDepth.Should().Be(1);
			result.Shortfalls.Should().BeEmpty();
		}

		[Test]
		public async Task station_based_reports_shortfall_when_stations_exhausted()
		{
			BuildCard(engineCount: 3);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().HaveCount(2);
			result.Shortfalls.Should().ContainSingle(s =>
				s.IsUnitRequirement && s.RequiredCount == 3 && s.FilledCount == 2 && s.Reason == RequirementShortfallReasons.StationsExhausted);
		}

		[Test]
		public async Task committed_units_are_not_candidates()
		{
			BuildCard(engineCount: 2);

			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId))
				.ReturnsAsync(new List<UnitState>
				{
					new UnitState { UnitId = 1, State = (int)UnitStateTypes.Committed, Timestamp = DateTime.UtcNow }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle(u => u.UnitId == 2);
			result.Shortfalls.Should().ContainSingle(s => s.FilledCount == 1);
		}

		[Test]
		public async Task custom_status_selections_override_matrix_availability()
		{
			var card = BuildCard(engineCount: 2);

			// The card only counts built-in Available as dispatchable; Engine 2 sits
			// Delayed which the matrix would allow but the selection set excludes.
			card.AvailabilitySelections.Add(new RunCardAvailabilitySelection
			{
				RunCardId = 5,
				SelectionType = (int)RunCardSelectionTypes.UnitStatus,
				IsCustomState = false,
				StateId = (int)UnitStateTypes.Available
			});

			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId))
				.ReturnsAsync(new List<UnitState>
				{
					new UnitState { UnitId = 2, State = (int)UnitStateTypes.Delayed, Timestamp = DateTime.UtcNow }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle(u => u.UnitId == 1);
		}

		[Test]
		public async Task no_location_and_no_home_station_shortfalls_everything()
		{
			BuildCard(engineCount: 1, roleCount: 1);

			var result = await _service.GetRecommendationAsync(BuildRequest(lat: null, lon: null));

			result.Units.Should().BeEmpty();
			result.Personnel.Should().BeEmpty();
			result.Shortfalls.Should().HaveCount(2);
			result.Shortfalls.Should().OnlyContain(s => s.Reason == RequirementShortfallReasons.NoLocationData);
		}

		[Test]
		public async Task staffing_gate_excludes_understaffed_units_but_unknown_passes()
		{
			BuildCard(engineCount: 2);
			_config.UnitMinimumStaffingLevel = (int)UnitStaffingLevel.FullyStaffed;

			_unitsService.Setup(x => x.GetUnitStaffingForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<int, UnitRoleStaffingResult>
				{
					{ 1, new UnitRoleStaffingResult { UnitId = 1, Level = UnitStaffingLevel.NotStaffed, DefinedRoleCount = 4 } }
					// Unit 2 has no entry -> Unknown -> passes.
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle(u => u.UnitId == 2);
			result.Shortfalls.Should().ContainSingle(s => s.Reason == RequirementShortfallReasons.UnitsNotStaffed);
		}

		[Test]
		public async Task rest_period_prefers_rested_unit_from_farther_station()
		{
			BuildCard(engineCount: 1);
			_config.RestPeriodMinutes = 60;

			_runCardsService.Setup(x => x.GetLastUnitDispatchTimesAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<int, DateTime>
				{
					{ 1, DateTime.UtcNow.AddMinutes(-10) } // Engine 1 dispatched 10 minutes ago.
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle(u => u.UnitId == 2 && u.SelectionReason == RecommendationSelectionReasons.CascadeStation);
		}

		[Test]
		public async Task rest_period_unit_still_picked_when_nothing_else_can_fill()
		{
			BuildCard(engineCount: 2);
			_config.RestPeriodMinutes = 60;

			_runCardsService.Setup(x => x.GetLastUnitDispatchTimesAsync(DepartmentId))
				.ReturnsAsync(new Dictionary<int, DateTime>
				{
					{ 1, DateTime.UtcNow.AddMinutes(-10) }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().HaveCount(2);
			result.Units.Should().ContainSingle(u => u.UnitId == 1 && u.SelectionReason == RecommendationSelectionReasons.RestPeriodOverridden);
		}

		[Test]
		public async Task already_dispatched_units_are_excluded_for_escalation()
		{
			BuildCard(engineCount: 1);

			var request = BuildRequest();
			request.AlreadyDispatchedUnitIds.Add(1);

			var result = await _service.GetRecommendationAsync(request);

			result.Units.Should().ContainSingle(u => u.UnitId == 2);
		}

		[Test]
		public async Task station_based_fills_role_requirements_from_group_membership()
		{
			BuildCard(roleCount: 2);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Personnel.Should().HaveCount(2);
			result.Personnel.Should().ContainSingle(p => p.UserId == "user-1" && p.SelectionReason == RecommendationSelectionReasons.InGeofence);
			result.Personnel.Should().ContainSingle(p => p.UserId == "user-2" && p.SelectionReason == RecommendationSelectionReasons.CascadeStation);
		}

		[Test]
		public async Task shift_dispatch_falls_back_to_whole_groups_when_the_roster_cannot_be_read()
		{
			// SF-13: a failed roster read (null) is not an empty station; the dispatch callers' fallback is the whole group.
			BuildCard(roleCount: 2);
			_departmentSettingsService.Setup(x => x.GetDispatchShiftInsteadOfGroupAsync(DepartmentId)).ReturnsAsync(true);
			_shiftsService.Setup(x => x.GetOnDutyUserIdsForGroupsAsync(DepartmentId, It.IsAny<IEnumerable<int>>(), It.IsAny<DateTime>()))
				.ReturnsAsync((Dictionary<int, List<string>>)null);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Personnel.Select(p => p.UserId).Should().BeEquivalentTo(new[] { "user-1", "user-2" });
			result.Notes.Should().Contain(n => n.Contains("shift roster could not be read"));
		}

		[Test]
		public async Task shift_dispatch_with_nobody_on_duty_recommends_nobody_from_the_stations()
		{
			BuildCard(roleCount: 2);
			_departmentSettingsService.Setup(x => x.GetDispatchShiftInsteadOfGroupAsync(DepartmentId)).ReturnsAsync(true);
			_shiftsService.Setup(x => x.GetOnDutyUserIdsForGroupsAsync(DepartmentId, It.IsAny<IEnumerable<int>>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new Dictionary<int, List<string>>());

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Personnel.Should().BeEmpty();
			result.Notes.Should().NotContain(n => n.Contains("shift roster could not be read"));
		}

		[Test]
		public async Task closest_unit_orders_by_distance_and_flags_radius_exclusions()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);

			var now = DateTime.UtcNow;
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					// Engine 2 is much closer to the call than Engine 1.
					new UnitsLocation { UnitId = 1, Latitude = 40.5m, Longitude = -105.5m, Timestamp = now },
					new UnitsLocation { UnitId = 2, Latitude = 39.7501m, Longitude = -104.9501m, Timestamp = now }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle(u => u.UnitId == 2 && u.SelectionReason == RecommendationSelectionReasons.ClosestByDistance);

			// Now cap the radius so tight that nothing qualifies.
			_config.MaxRadiusMeters = 1;

			var capped = await _service.GetRecommendationAsync(BuildRequest());

			capped.Units.Should().BeEmpty();
			capped.Shortfalls.Should().ContainSingle(s => s.Reason == RequirementShortfallReasons.OutsideRadius);
		}

		[Test]
		public async Task closest_unit_excludes_stale_fixes_unless_configured_in()
		{
			BuildCard(engineCount: 2);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.MaxLocationAgeSeconds = 600;

			var now = DateTime.UtcNow;
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 1, Latitude = 39.7501m, Longitude = -104.9501m, Timestamp = now.AddHours(-2) },
					new UnitsLocation { UnitId = 2, Latitude = 39.76m, Longitude = -104.96m, Timestamp = now }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle(u => u.UnitId == 2);
			result.Shortfalls.Should().ContainSingle(s => s.Reason == RequirementShortfallReasons.LocationsTooStale);

			_config.IncludeStaleLocations = true;

			var withStale = await _service.GetRecommendationAsync(BuildRequest());

			withStale.Units.Should().HaveCount(2);
			withStale.Units.Should().ContainSingle(u => u.UnitId == 1 && u.LocationIsStale);
		}

		[Test]
		public async Task closest_unit_places_a_unit_without_gps_at_its_station()
		{
			BuildCard(engineCount: 2);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);

			// Engine 1 reports no GPS and sits at Station A, on top of the call; Engine 2 is out ~5.5 km away.
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 2, Latitude = 39.80m, Longitude = -104.95m, Timestamp = DateTime.UtcNow }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			// It used to be dropped as unlocated, leaving a shortfall with a unit standing in the closest station.
			result.Units.Select(u => u.UnitId).Should().Equal(1, 2);
			result.Units[0].PositionSource.Should().Be(UnitPositionSources.Station);
			result.Units[0].DistanceMeters.Should().BeApproximately(0, 1);
			result.Units[0].LocationIsStale.Should().BeFalse();
			result.Units[1].PositionSource.Should().Be(UnitPositionSources.Live);
			result.Shortfalls.Should().BeEmpty();
		}

		[Test]
		public async Task closest_unit_measures_an_in_quarters_unit_from_its_station_not_its_gps()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);

			_customStateService.Setup(x => x.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<CustomState>
				{
					new CustomState
					{
						CustomStateId = 90,
						DepartmentId = DepartmentId,
						Type = (int)CustomStateTypes.Unit,
						Details = new List<CustomStateDetail>
						{
							new CustomStateDetail { CustomStateDetailId = 900, CustomStateId = 90, ButtonText = "In Kazerne", BaseType = (int)ActionBaseTypes.InQuarters }
						}
					}
				});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId))
				.ReturnsAsync(new List<UnitState>
				{
					new UnitState { UnitId = 1, State = 900, Timestamp = DateTime.UtcNow }
				});

			// Engine 1's tracker reports a position far away (a tablet that went home); Engine 2 is out ~3 km away.
			var now = DateTime.UtcNow;
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 1, Latitude = 40.5m, Longitude = -105.5m, Timestamp = now },
					new UnitsLocation { UnitId = 2, Latitude = 39.78m, Longitude = -104.95m, Timestamp = now }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var engine = result.Units.Should().ContainSingle().Subject;
			engine.UnitId.Should().Be(1);
			engine.PositionSource.Should().Be(UnitPositionSources.Station);
			engine.DistanceMeters.Should().BeApproximately(0, 1);
			engine.CurrentStatusText.Should().Be("In Kazerne");
		}

		[Test]
		public async Task closest_unit_carries_the_status_colours_the_department_set_up()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);

			_customStateService.Setup(x => x.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<CustomState>
				{
					new CustomState
					{
						CustomStateId = 90,
						DepartmentId = DepartmentId,
						Type = (int)CustomStateTypes.Unit,
						Details = new List<CustomStateDetail>
						{
							new CustomStateDetail { CustomStateDetailId = 900, CustomStateId = 90, ButtonText = "Standplaats", ButtonColor = "#FF0000", TextColor = "#000000", BaseType = (int)ActionBaseTypes.InQuarters }
						}
					}
				});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId))
				.ReturnsAsync(new List<UnitState>
				{
					new UnitState { UnitId = 1, State = 900, Timestamp = DateTime.UtcNow }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var engine = result.Units.Should().ContainSingle().Subject;
			engine.CurrentStatusText.Should().Be("Standplaats");
			engine.CurrentStatusColor.Should().Be("#FF0000");
			engine.CurrentStatusTextColor.Should().Be("#000000");
		}

		[Test]
		public async Task station_based_units_on_a_built_in_status_carry_the_built_in_colours()
		{
			BuildCard(engineCount: 2);
			_customStateService.Setup(x => x.GetDefaultUnitStatuses()).Returns(new List<CustomStateDetail>
			{
				new CustomStateDetail { CustomStateDetailId = (int)UnitStateTypes.Available, ButtonText = "Available", ButtonColor = "#d1dade", TextColor = "#5E5E5E" }
			});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().HaveCount(2);
			result.Units.Should().OnlyContain(u => u.CurrentStatusColor == "#d1dade" && u.CurrentStatusTextColor == "#5E5E5E");
		}

		[Test]
		public async Task closest_unit_ranks_on_turnout_plus_travel()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);

			// Engine 1 is in its station on top of the call; Engine 2 is out and available ~500 m away.
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 2, Latitude = 39.7545m, Longitude = -104.95m, Timestamp = DateTime.UtcNow }
				});

			var nearest = await _service.GetRecommendationAsync(BuildRequest());
			nearest.Units.Should().ContainSingle(u => u.UnitId == 1 && u.TurnoutSeconds == 0 && u.ResponseSeconds == 0);

			// Belgian EMS: 2 minutes to leave the station, 30 seconds when already out.
			_config.InQuartersTurnoutSeconds = 120;
			_config.MobileTurnoutSeconds = 30;

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var engine = result.Units.Should().ContainSingle().Subject;
			engine.UnitId.Should().Be(2);
			engine.TurnoutSeconds.Should().Be(30);
			engine.ResponseSeconds.Should().Be(30 + UnitResponseOrigin.EstimateTravelSeconds(engine.DistanceMeters.Value));
			engine.ResponseSeconds.Should().BeLessThan(120);
		}

		[Test]
		public async Task closest_unit_adds_the_turnout_to_routed_etas()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;
			_config.InQuartersTurnoutSeconds = 120;
			_config.MobileTurnoutSeconds = 30;

			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 2, Latitude = 39.76m, Longitude = -104.95m, Timestamp = DateTime.UtcNow }
				});

			// Station A drives in 60 s (+120 turnout = 180); Engine 2 drives in 100 s (+30 = 130).
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.75,-104.95", It.IsAny<string>())).ReturnsAsync(60);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.76,-104.95", It.IsAny<string>())).ReturnsAsync(100);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var engine = result.Units.Should().ContainSingle().Subject;
			engine.UnitId.Should().Be(2);
			engine.SelectionReason.Should().Be(RecommendationSelectionReasons.ClosestByEta);
			engine.EtaSeconds.Should().Be(100);
			engine.ResponseSeconds.Should().Be(130);
		}

		[TestCase(359, Description = "5:01 beats a nearer 5:59")]
		[TestCase(329, Description = "5:01 beats a nearer 5:29, though both read 5 min in whole minutes")]
		public async Task closest_unit_ranks_routed_times_to_the_second(double nearerSeconds)
		{
			// Belgian EMS, 2026-11-12: whole minutes on screen hid why a unit showing 17 min ranked behind others showing
			// 17 min. Ranking is to the second and the screens show m:ss; there is no minute cut-off.
			BuildCard(engineCount: 2);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;

			// Engine 1 is ~12.6 km out and routes in 5:01; Engine 2 is nearer (~10 km) but slower by road.
			PlaceUnits((1, 39.8633, -104.95), (2, 39.84, -104.95));
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.8633,-104.95", It.IsAny<string>())).ReturnsAsync(301);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.84,-104.95", It.IsAny<string>())).ReturnsAsync(nearerSeconds);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Select(u => u.UnitId).Should().Equal(1, 2);
			result.Units.Should().OnlyContain(u => u.SelectionReason == RecommendationSelectionReasons.ClosestByEta);
			result.Units[0].ResponseSeconds.Should().Be(301);
		}

		[Test]
		public async Task closest_unit_level_on_the_second_goes_nearest_first()
		{
			BuildCard(engineCount: 2);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;

			// Both show 17:10. The router has the farther Engine 1 a fraction of a second quicker, which is no reason to send it.
			PlaceUnits((1, 39.8633, -104.95), (2, 39.84, -104.95));
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.8633,-104.95", It.IsAny<string>())).ReturnsAsync(1029.6);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.84,-104.95", It.IsAny<string>())).ReturnsAsync(1030.2);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Select(u => u.UnitId).Should().Equal(2, 1);
		}

		[Test]
		public async Task closest_role_ranks_routed_times_to_the_second_and_ties_go_nearest_first()
		{
			BuildCard(roleCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;

			var now = DateTime.UtcNow;
			_personnelLocationResolver.Setup(x => x.GetLatestLocationsAsync(DepartmentId, It.IsAny<int>(), It.IsAny<DateTime?>()))
				.ReturnsAsync(new Dictionary<string, ResolvedPersonnelLocation>
				{
					{ "user-1", new ResolvedPersonnelLocation { UserId = "user-1", Latitude = 39.8633, Longitude = -104.95, Timestamp = now } },
					{ "user-2", new ResolvedPersonnelLocation { UserId = "user-2", Latitude = 39.84, Longitude = -104.95, Timestamp = now } }
				});
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.8633,-104.95", It.IsAny<string>())).ReturnsAsync(301);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.84,-104.95", It.IsAny<string>())).ReturnsAsync(329);

			var faster = await _service.GetRecommendationAsync(BuildRequest());
			faster.Personnel.Should().ContainSingle().Which.UserId.Should().Be("user-1", "5:01 beats the nearer 5:29");

			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.84,-104.95", It.IsAny<string>())).ReturnsAsync(301.3);

			var level = await _service.GetRecommendationAsync(BuildRequest());
			level.Personnel.Should().ContainSingle().Which.UserId.Should().Be("user-2", "both show 5:01, so the nearer goes");
		}

		[TestCase(0, 0)]
		[TestCase(301, 301)]
		[TestCase(301.4, 301)]
		[TestCase(301.5, 302, Description = "half a second rounds up, as the screens' Math.round does")]
		[TestCase(1029.6, 1030)]
		public void ranking_seconds_round_as_the_screens_show_them(double seconds, double expected)
		{
			UnitResponseOrigin.RankingSeconds(seconds).Should().Be(expected);
		}

		[Test]
		public void ranking_seconds_put_no_time_last()
		{
			UnitResponseOrigin.RankingSeconds((double?)null).Should().Be(double.MaxValue);
		}

		[Test]
		public async Task closest_unit_ranked_by_distance_picks_the_nearest_unit_whatever_its_turnout()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.ClosestUnitRanking = ClosestUnitRankingModes.ShortestDistance;
			_config.InQuartersTurnoutSeconds = 120;
			_config.MobileTurnoutSeconds = 30;

			// The same two engines as closest_unit_ranks_on_turnout_plus_travel, where the response ranking sends Engine 2.
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 2, Latitude = 39.7545m, Longitude = -104.95m, Timestamp = DateTime.UtcNow }
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var engine = result.Units.Should().ContainSingle().Subject;
			engine.UnitId.Should().Be(1);
			engine.SelectionReason.Should().Be(RecommendationSelectionReasons.ClosestByDistance);
			engine.TurnoutSeconds.Should().Be(120, "the turnout is still reported, it just doesn't rank");
		}

		[Test]
		public async Task closest_unit_ranked_by_distance_shows_routed_etas_without_reranking_on_them()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.ClosestUnitRanking = ClosestUnitRankingModes.ShortestDistance;
			_config.UseRoutedEta = true;

			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 2, Latitude = 39.76m, Longitude = -104.95m, Timestamp = DateTime.UtcNow }
				});
			// Engine 2 drives faster, which would move it first when ranking by response.
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.75,-104.95", It.IsAny<string>())).ReturnsAsync(600);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.76,-104.95", It.IsAny<string>())).ReturnsAsync(60);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var engine = result.Units.Should().ContainSingle().Subject;
			engine.UnitId.Should().Be(1);
			engine.EtaSeconds.Should().Be(600, "the drive time is still shown");
			engine.ResponseSeconds.Should().Be(600);
			engine.SelectionReason.Should().Be(RecommendationSelectionReasons.ClosestByDistance);
		}

		[Test]
		public async Task closest_role_ranked_by_distance_shows_routed_etas_without_reranking_on_them()
		{
			BuildCard(roleCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.ClosestUnitRanking = ClosestUnitRankingModes.ShortestDistance;
			_config.UseRoutedEta = true;

			var now = DateTime.UtcNow;
			_personnelLocationResolver.Setup(x => x.GetLatestLocationsAsync(DepartmentId, It.IsAny<int>(), It.IsAny<DateTime?>()))
				.ReturnsAsync(new Dictionary<string, ResolvedPersonnelLocation>
				{
					{ "user-1", new ResolvedPersonnelLocation { UserId = "user-1", Latitude = 39.751, Longitude = -104.95, Timestamp = now } },
					{ "user-2", new ResolvedPersonnelLocation { UserId = "user-2", Latitude = 39.76, Longitude = -104.95, Timestamp = now } }
				});
			// user-2 drives faster, which would move them first when ranking by response.
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.751,-104.95", It.IsAny<string>())).ReturnsAsync(600);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.76,-104.95", It.IsAny<string>())).ReturnsAsync(60);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var person = result.Personnel.Should().ContainSingle().Subject;
			person.UserId.Should().Be("user-1");
			person.EtaSeconds.Should().Be(600);
			person.SelectionReason.Should().Be(RecommendationSelectionReasons.ClosestByDistance);
		}

		[Test]
		public async Task closest_unit_ranks_a_unit_whose_routed_eta_failed_on_its_estimate()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;
			_config.InQuartersTurnoutSeconds = 120;
			_config.MobileTurnoutSeconds = 30;

			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 2, Latitude = 39.76m, Longitude = -104.95m, Timestamp = DateTime.UtcNow }
				});

			// Station A is on top of the call but its route lookup fails: estimate 120 + 0 = 120.
			// Engine 2 routes in 300 s (+30 = 330). The failure used to sort Engine 1 last and pick Engine 2.
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.75,-104.95", It.IsAny<string>())).ReturnsAsync(-1);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.76,-104.95", It.IsAny<string>())).ReturnsAsync(300);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var engine = result.Units.Should().ContainSingle().Subject;
			engine.UnitId.Should().Be(1);
			engine.SelectionReason.Should().Be(RecommendationSelectionReasons.ClosestByDistance);
			engine.EtaSeconds.Should().BeNull();
			engine.ResponseSeconds.Should().Be(120);
		}

		[Test]
		public async Task closest_unit_keeps_a_unit_whose_routed_eta_failed_behind_a_faster_routed_unit()
		{
			BuildCard(engineCount: 2);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;
			_config.InQuartersTurnoutSeconds = 120;
			_config.MobileTurnoutSeconds = 30;

			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 2, Latitude = 39.77m, Longitude = -104.95m, Timestamp = DateTime.UtcNow }
				});

			// Station A routes in 60 s (+120 = 180); Engine 2's lookup fails and its estimate is 30 + ~2.2 km of travel.
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.75,-104.95", It.IsAny<string>())).ReturnsAsync(60);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.77,-104.95", It.IsAny<string>())).ReturnsAsync(-1);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Select(u => u.UnitId).Should().Equal(1, 2);
			result.Units[0].SelectionReason.Should().Be(RecommendationSelectionReasons.ClosestByEta);
			result.Units[0].ResponseSeconds.Should().Be(180);
			result.Units[1].SelectionReason.Should().Be(RecommendationSelectionReasons.ClosestByDistance);
			result.Units[1].EtaSeconds.Should().BeNull();
			result.Units[1].ResponseSeconds.Should().Be(30 + UnitResponseOrigin.EstimateTravelSeconds(result.Units[1].DistanceMeters.Value));
			result.Units[1].ResponseSeconds.Should().BeGreaterThan(180);
		}

		[Test]
		public async Task closest_unit_keeps_the_estimate_order_when_every_routed_eta_fails()
		{
			BuildCard(engineCount: 2);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;
			_config.InQuartersTurnoutSeconds = 120;
			_config.MobileTurnoutSeconds = 30;

			// Engine 1 is in its station on top of the call (120 s); Engine 2 is out ~500 m away (30 s + travel),
			// so the estimate order differs from distance order.
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 2, Latitude = 39.7545m, Longitude = -104.95m, Timestamp = DateTime.UtcNow }
				});

			_geoService.Setup(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(-1);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Select(u => u.UnitId).Should().Equal(2, 1);
			result.Units.Should().OnlyContain(u => u.SelectionReason == RecommendationSelectionReasons.ClosestByDistance && u.EtaSeconds == null);
			result.Units[0].ResponseSeconds.Should().Be(30 + UnitResponseOrigin.EstimateTravelSeconds(result.Units[0].DistanceMeters.Value));
			result.Units[1].ResponseSeconds.Should().Be(120);
		}

		[Test]
		public async Task closest_unit_ranks_a_responder_whose_routed_eta_failed_on_the_estimate()
		{
			BuildCard(roleCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;

			var now = DateTime.UtcNow;
			_personnelLocationResolver.Setup(x => x.GetLatestLocationsAsync(DepartmentId, It.IsAny<int>(), It.IsAny<DateTime?>()))
				.ReturnsAsync(new Dictionary<string, ResolvedPersonnelLocation>
				{
					{ "user-1", new ResolvedPersonnelLocation { UserId = "user-1", Latitude = 39.7501, Longitude = -104.9501, Timestamp = now } },
					{ "user-2", new ResolvedPersonnelLocation { UserId = "user-2", Latitude = 39.76, Longitude = -104.95, Timestamp = now } }
				});

			// user-1 is a few metres from the call but the route lookup fails; user-2 routes in 300 s.
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.7501,-104.9501", It.IsAny<string>())).ReturnsAsync(-1);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("39.76,-104.95", It.IsAny<string>())).ReturnsAsync(300);

			var result = await _service.GetRecommendationAsync(BuildRequest());

			var person = result.Personnel.Should().ContainSingle().Subject;
			person.UserId.Should().Be("user-1");
			person.SelectionReason.Should().Be(RecommendationSelectionReasons.ClosestByDistance);
			person.EtaSeconds.Should().BeNull();
		}

		[Test]
		public async Task closest_unit_without_a_call_location_measures_from_the_home_station_and_says_so()
		{
			var card = BuildCard(engineCount: 1);
			card.HomeStationGroupId = StationAId;
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);

			var result = await _service.GetRecommendationAsync(BuildRequest(lat: null, lon: null));

			result.Units.Should().ContainSingle(u => u.UnitId == 1);
			result.Notes.Should().Contain(n => n.Contains("home station 'Station 1'"));
		}

		[Test]
		public async Task move_up_pass_flags_station_coverage_gap_with_donor()
		{
			BuildCard(engineCount: 1);
			_config.MoveUpRecommendationsEnabled = true;

			_runCardsService.Setup(x => x.GetStationCoverageRequirementsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<StationCoverageRequirement>
				{
					new StationCoverageRequirement
					{
						StationCoverageRequirementId = 1,
						DepartmentId = DepartmentId,
						DepartmentGroupId = StationAId,
						UnitTypeId = EngineTypeId,
						MinimumAvailableCount = 1,
						IsEnabled = true
					}
				});

			// Engine 1 (Station A's only engine) gets recommended for the call, leaving
			// Station A at zero engines -> move-up from Station B.
			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Units.Should().ContainSingle(u => u.UnitId == 1);
			result.MoveUps.Should().ContainSingle(m =>
				m.StationGroupId == StationAId && m.SuggestedUnitId == 2 && m.FromStationGroupId == StationBId);
		}

		[Test]
		public void cancelling_the_request_stops_routed_eta_lookups()
		{
			BuildCard(engineCount: 1);
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);
			_config.UseRoutedEta = true;

			var now = DateTime.UtcNow;
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId))
				.ReturnsAsync(new List<UnitsLocation>
				{
					new UnitsLocation { UnitId = 1, Latitude = 39.7501m, Longitude = -104.9501m, Timestamp = now },
					new UnitsLocation { UnitId = 2, Latitude = 39.76m, Longitude = -104.96m, Timestamp = now }
				});

			// The caller gives up while the first routed ETA lookup is in flight; the loop
			// must not keep calling the mapping provider for the rest of the shortlist.
			var cancellation = new CancellationTokenSource();
			_geoService.Setup(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), It.IsAny<string>()))
				.ReturnsAsync(() =>
				{
					cancellation.Cancel();
					return 120d;
				});

			Assert.ThrowsAsync<OperationCanceledException>(async () =>
				await _service.GetRecommendationAsync(BuildRequest(), cancellation.Token));

			_geoService.Verify(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task move_up_pass_measures_role_coverage_by_radius_in_closest_unit_mode()
		{
			BuildCard(roleCount: 1);
			_config.MoveUpRecommendationsEnabled = true;
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationModeAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(DispatchRecommendationModes.ClosestUnit);

			// user-1 sits at Station A, user-2 is 100km away. Station A requires one
			// firefighter within 5km; user-1 gets dispatched to the call, so the radius
			// leaves the station uncovered even though user-2 is still available.
			var now = DateTime.UtcNow;
			_personnelLocationResolver.Setup(x => x.GetLatestLocationsAsync(DepartmentId, It.IsAny<int>(), It.IsAny<DateTime?>()))
				.ReturnsAsync(new Dictionary<string, ResolvedPersonnelLocation>
				{
					{ "user-1", new ResolvedPersonnelLocation { UserId = "user-1", Latitude = 39.7501, Longitude = -104.9501, Timestamp = now } },
					{ "user-2", new ResolvedPersonnelLocation { UserId = "user-2", Latitude = 40.75, Longitude = -104.95, Timestamp = now } }
				});

			_runCardsService.Setup(x => x.GetStationCoverageRequirementsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<StationCoverageRequirement>
				{
					new StationCoverageRequirement
					{
						StationCoverageRequirementId = 1,
						DepartmentId = DepartmentId,
						DepartmentGroupId = StationAId,
						PersonnelRoleId = FirefighterRoleId,
						MinimumAvailableCount = 1,
						RadiusMeters = 5000,
						IsEnabled = true
					}
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Personnel.Should().ContainSingle(p => p.UserId == "user-1");
			result.MoveUps.Should().ContainSingle(m => m.StationGroupId == StationAId
				&& m.PersonnelRoleId == FirefighterRoleId && m.AvailableAfterDispatch == 0);
		}

		[Test]
		public async Task move_up_pass_ignores_radius_for_role_coverage_in_station_based_mode()
		{
			BuildCard(roleCount: 1);
			_config.MoveUpRecommendationsEnabled = true;

			// Same requirement, but the department dispatches station-based, where "at this
			// station" means group assignment. user-2 is assigned to Station B, so Station A
			// is genuinely uncovered once user-1 goes on the call; the radius is not applied.
			_runCardsService.Setup(x => x.GetStationCoverageRequirementsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<StationCoverageRequirement>
				{
					new StationCoverageRequirement
					{
						StationCoverageRequirementId = 1,
						DepartmentId = DepartmentId,
						DepartmentGroupId = StationAId,
						PersonnelRoleId = FirefighterRoleId,
						MinimumAvailableCount = 1,
						RadiusMeters = 5000,
						IsEnabled = true
					}
				});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.MoveUps.Should().ContainSingle(m => m.StationGroupId == StationAId
				&& m.SuggestedUserId == "user-2" && m.FromStationGroupId == StationBId);
		}

		[Test]
		public async Task a_member_released_from_the_call_is_not_picked_but_still_covers_their_station()
		{
			BuildCard(roleCount: 1);
			_config.MoveUpRecommendationsEnabled = true;
			_runCardsService.Setup(x => x.GetStationCoverageRequirementsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<StationCoverageRequirement>
				{
					new StationCoverageRequirement
					{
						StationCoverageRequirementId = 1,
						DepartmentId = DepartmentId,
						DepartmentGroupId = StationAId,
						PersonnelRoleId = FirefighterRoleId,
						MinimumAvailableCount = 1,
						IsEnabled = true
					}
				});

			// user-1 (Station A) was released from this call: the call gets user-2 instead, and user-1, back at Station A,
			// keeps it covered, so no move-up is suggested for it.
			var request = BuildRequest();
			request.ExcludedUserIds = new List<string> { "USER-1" };

			var result = await _service.GetRecommendationAsync(request);

			result.Personnel.Should().ContainSingle(p => p.UserId == "user-2");
			result.Personnel.Should().NotContain(p => p.UserId == "user-1");
			result.MoveUps.Should().NotContain(m => m.StationGroupId == StationAId);
			result.Notes.Should().NotContain(n => n.Contains("drops below minimum coverage"));
		}

		[Test]
		public async Task enrich_call_adds_dispatch_rows_without_duplicates_and_stamps_run_card()
		{
			BuildCard(engineCount: 2, roleCount: 1);

			var call = new Call
			{
				CallId = 77,
				DepartmentId = DepartmentId,
				Priority = 3,
				Type = "Structure Fire",
				GeoLocationData = "39.75,-104.95",
				AlarmLevel = 0,
				UnitDispatches = new System.Collections.ObjectModel.Collection<CallDispatchUnit>
				{
					new CallDispatchUnit { CallId = 77, UnitId = 1 } // Engine 1 already on the call.
				}
			};

			var result = await _service.EnrichCallForDispatchAsync(call, 1);

			result.MatchedRunCardId.Should().Be(5);
			call.ActiveRunCardId.Should().Be(5);
			call.AlarmLevel.Should().Be(1);

			// Engine 1 was excluded from recommendations (already dispatched) and must not
			// be duplicated; Engine 2 gets added.
			call.UnitDispatches.Should().HaveCount(2);
			call.UnitDispatches.Count(d => d.UnitId == 1).Should().Be(1);
			call.UnitDispatches.Should().Contain(d => d.UnitId == 2);
			call.Dispatches.Should().NotBeNull();
			call.Dispatches.Should().ContainSingle(d => d.UserId == "user-1");
		}

		// Adding resources to a call already out (Belgian EMS, 2026-10-07): the units and people on the call fill the
		// level first, so the dispatcher is only offered what the run card still needs.
		[Test]
		public async Task adding_resources_counts_units_on_the_call_toward_the_level()
		{
			BuildCard(engineCount: 2);

			var request = BuildRequest();
			request.AlreadyDispatchedUnitIds.Add(1);
			request.CountDispatchedTowardRequirements = true;

			var result = await _service.GetRecommendationAsync(request);

			result.Units.Should().ContainSingle(u => u.UnitId == 2);
			result.Shortfalls.Should().BeEmpty();
			result.Notes.Should().Contain("1 of 2 required 'Engine' unit(s) already on the call.");
		}

		[Test]
		public async Task adding_resources_recommends_nothing_when_the_call_already_covers_the_level()
		{
			BuildCard(engineCount: 1, roleCount: 1);

			var request = BuildRequest();
			request.AlreadyDispatchedUnitIds.Add(2);
			request.AlreadyDispatchedUserIds.Add("user-2");
			request.CountDispatchedTowardRequirements = true;

			var result = await _service.GetRecommendationAsync(request);

			result.MatchedRunCardId.Should().Be(5);
			result.HasRecommendations.Should().BeFalse();
			result.Shortfalls.Should().BeEmpty();
			result.Notes.Should().Contain(n => n.Contains("already cover alarm level 1"));
		}

		[Test]
		public async Task adding_resources_counts_people_on_the_call_toward_role_requirements()
		{
			BuildCard(roleCount: 2);

			var request = BuildRequest();
			request.AlreadyDispatchedUserIds.Add("user-1");
			request.CountDispatchedTowardRequirements = true;

			var result = await _service.GetRecommendationAsync(request);

			result.Personnel.Should().ContainSingle(p => p.UserId == "user-2");
			result.Shortfalls.Should().BeEmpty();
		}

		[Test]
		public async Task a_unit_on_the_call_counts_toward_one_requirement_only()
		{
			var card = BuildCard(engineCount: 1);
			card.AlarmLevels.First().UnitRequirements.Add(new RunCardUnitRequirement
			{
				RunCardUnitRequirementId = 1001, RunCardAlarmLevelId = 50, UnitTypeId = EngineTypeId, RequiredCount = 1, SortOrder = 1
			});

			var request = BuildRequest();
			request.AlreadyDispatchedUnitIds.Add(1);
			request.CountDispatchedTowardRequirements = true;

			var result = await _service.GetRecommendationAsync(request);

			result.Units.Should().ContainSingle(u => u.UnitId == 2 && u.SatisfiesRequirementId == 1001);
			card.AlarmLevels.First().UnitRequirements.Should().OnlyContain(r => r.RequiredCount == 1, "the card itself is never modified");
		}

		[Test]
		public async Task escalation_still_fills_the_level_in_full()
		{
			BuildCard(engineCount: 2);

			var request = BuildRequest();
			request.AlreadyDispatchedUnitIds.Add(1);

			var result = await _service.GetRecommendationAsync(request);

			result.Units.Should().ContainSingle(u => u.UnitId == 2);
			result.Shortfalls.Should().ContainSingle(s => s.RequiredCount == 2 && s.FilledCount == 1);
		}

		// The Update Call panel lists recommended people and shortfalls by name (PR #546 review).
		[Test]
		public async Task recommended_people_and_their_role_are_named()
		{
			BuildCard(roleCount: 2);
			_departmentsService.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = "user-1", FirstName = "Matthew", LastName = "Casey" },
				new PersonName { UserId = "user-2", FirstName = "Kelly", LastName = "Severide" }
			});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Personnel.Should().HaveCount(2);
			result.Personnel.Should().ContainSingle(p => p.UserId == "user-1" && p.Name == "Matthew Casey" && p.RoleName == "Firefighter");
			result.Personnel.Should().ContainSingle(p => p.UserId == "user-2" && p.Name == "Kelly Severide" && p.RoleName == "Firefighter");
		}

		[Test]
		public async Task shortfalls_name_a_role_nobody_holds_and_a_unit_type_with_no_available_unit()
		{
			var card = BuildCard(engineCount: 1);
			const int ParamedicRoleId = 201;
			card.AlarmLevels.First().RoleRequirements.Add(new RunCardRoleRequirement { RunCardRoleRequirementId = 2001, RunCardAlarmLevelId = 50, PersonnelRoleId = ParamedicRoleId, RequiredCount = 1 });
			card.AlarmLevels.First().UnitRequirements.Add(new RunCardUnitRequirement { RunCardUnitRequirementId = 1001, RunCardAlarmLevelId = 50, UnitTypeId = LadderTypeId, RequiredCount = 1 });
			_personnelRolesService.Setup(x => x.GetRolesForDepartmentUnlimitedAsync(DepartmentId)).ReturnsAsync(new List<PersonnelRole>
			{
				new PersonnelRole { PersonnelRoleId = FirefighterRoleId, DepartmentId = DepartmentId, Name = "Firefighter" },
				new PersonnelRole { PersonnelRoleId = ParamedicRoleId, DepartmentId = DepartmentId, Name = "Paramedic" }
			});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>
			{
				new UnitState { UnitId = 3, State = (int)UnitStateTypes.OutOfService, Timestamp = DateTime.UtcNow }
			});

			var result = await _service.GetRecommendationAsync(BuildRequest());

			result.Shortfalls.Should().ContainSingle(s => !s.IsUnitRequirement && s.TypeOrRoleId == ParamedicRoleId && s.TypeOrRoleName == "Paramedic");
			result.Shortfalls.Should().ContainSingle(s => s.IsUnitRequirement && s.TypeOrRoleId == LadderTypeId && s.TypeOrRoleName == "Ladder");
			_departmentsService.Verify(x => x.GetAllPersonnelNamesForDepartmentAsync(It.IsAny<int>()), Times.Never, "nobody was recommended");
		}
	}
}
