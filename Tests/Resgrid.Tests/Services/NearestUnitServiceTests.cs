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
using Resgrid.Model.Identity;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// The nearest available unit board. A unit is whatever the department dispatches: here a crisis team,
	/// an apparatus and an individual clinician set up as a unit. Every unit in scope is ranked with its
	/// status, position, ETA, crew shift coverage and crew role mix side by side.
	/// </summary>
	[TestFixture]
	public class NearestUnitServiceTests
	{
		private const int DepartmentId = 1;
		private const string Viewer = "dispatcher";

		// Service Area 1 contains the incident; stations A and B sit under it. Service Area 2 is ~20 km north
		// with station C, and station D in between.
		private const int ServiceArea1 = 10;
		private const int StationA = 11;
		private const int StationB = 12;
		private const int ServiceArea2 = 20;
		private const int StationC = 21;
		private const int StationD = 22;

		private const int TeamUnit = 1;        // crisis team with an assigned crew, ~1 km away
		private const int FarTeamUnit = 2;     // crisis team with no seats filled, ~20 km away
		private const int ApparatusUnit = 3;   // on scene elsewhere
		private const int IndividualUnit = 4;  // a clinician set up as a unit, no GPS

		private const int ClinicianRoleId = 300;
		private const int PeerRoleId = 301;

		private const double IncidentLat = 34.05;
		private const double IncidentLon = -118.25;

		private Mock<IDispatchScopeService> _dispatchScopeService;
		private Mock<IDepartmentGroupsService> _departmentGroupsService;
		private Mock<IUnitsService> _unitsService;
		private Mock<IUsersService> _usersService;
		private Mock<IPersonnelRolesService> _personnelRolesService;
		private Mock<IActionLogsService> _actionLogsService;
		private Mock<IUserStateService> _userStateService;
		private Mock<ICustomStateService> _customStateService;
		private Mock<IPersonnelLocationResolver> _personnelLocationResolver;
		private Mock<IShiftsService> _shiftsService;
		private Mock<IDepartmentSettingsService> _departmentSettingsService;
		private Mock<IGeoService> _geoService;
		private Mock<IAuthorizationService> _authorizationService;
		private Mock<IDepartmentsService> _departmentsService;

		private DispatchScope _scope;
		private DispatchRecommendationConfig _config;

		[SetUp]
		public void SetUp()
		{
			_dispatchScopeService = new Mock<IDispatchScopeService>();
			_departmentGroupsService = new Mock<IDepartmentGroupsService>();
			_unitsService = new Mock<IUnitsService>();
			_usersService = new Mock<IUsersService>();
			_personnelRolesService = new Mock<IPersonnelRolesService>();
			_actionLogsService = new Mock<IActionLogsService>();
			_userStateService = new Mock<IUserStateService>();
			_customStateService = new Mock<ICustomStateService>();
			_personnelLocationResolver = new Mock<IPersonnelLocationResolver>();
			_shiftsService = new Mock<IShiftsService>();
			_departmentSettingsService = new Mock<IDepartmentSettingsService>();
			_geoService = new Mock<IGeoService>();
			_geoService.BridgeTravelEstimates();
			_authorizationService = new Mock<IAuthorizationService>();
			_departmentsService = new Mock<IDepartmentsService>();

			var now = DateTime.UtcNow;

			_scope = DispatchScope.DepartmentWide(DepartmentId, Viewer, DispatchScopeReasons.DepartmentWideRole);
			_dispatchScopeService.Setup(x => x.GetScopeForUserAsync(DepartmentId, Viewer)).ReturnsAsync(() => _scope);

			_config = new DispatchRecommendationConfig();
			_departmentSettingsService.Setup(x => x.GetDispatchRecommendationConfigAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _config);

			_departmentGroupsService.Setup(x => x.GetAllGroupsForDepartmentUnlimitedAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = ServiceArea1, Name = "Service Area 1", Type = (int)DepartmentGroupTypes.Orginizational, Geofence = Square(34.00, 34.10) },
				new DepartmentGroup { DepartmentGroupId = StationA, Name = "Station A", Type = (int)DepartmentGroupTypes.Station, ParentDepartmentGroupId = ServiceArea1, Latitude = "34.04", Longitude = "-118.24" },
				new DepartmentGroup { DepartmentGroupId = StationB, Name = "Station B", Type = (int)DepartmentGroupTypes.Station, ParentDepartmentGroupId = ServiceArea1 },
				new DepartmentGroup { DepartmentGroupId = ServiceArea2, Name = "Service Area 2", Type = (int)DepartmentGroupTypes.Orginizational, Geofence = Square(34.20, 34.30) },
				new DepartmentGroup { DepartmentGroupId = StationC, Name = "Station C", Type = (int)DepartmentGroupTypes.Station, ParentDepartmentGroupId = ServiceArea2 },
				new DepartmentGroup { DepartmentGroupId = StationD, Name = "Station D", Type = (int)DepartmentGroupTypes.Station, ParentDepartmentGroupId = ServiceArea2, Latitude = "34.15", Longitude = "-118.25" }
			});

			_unitsService.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(DepartmentId)).ReturnsAsync(new List<Unit>
			{
				new Unit { UnitId = TeamUnit, DepartmentId = DepartmentId, Name = "PMRT A1", Type = "Crisis Team", StationGroupId = StationA },
				new Unit { UnitId = FarTeamUnit, DepartmentId = DepartmentId, Name = "PMRT C1", Type = "Crisis Team", StationGroupId = StationC },
				new Unit { UnitId = ApparatusUnit, DepartmentId = DepartmentId, Name = "Medic B1", Type = "Ambulance", StationGroupId = StationB },
				new Unit { UnitId = IndividualUnit, DepartmentId = DepartmentId, Name = "Dr. Diaz", Type = "Individual", StationGroupId = StationD }
			});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>
			{
				new UnitState { UnitId = TeamUnit, State = (int)UnitStateTypes.Available, Timestamp = now },
				new UnitState { UnitId = FarTeamUnit, State = (int)UnitStateTypes.Available, Timestamp = now },
				new UnitState { UnitId = ApparatusUnit, State = (int)UnitStateTypes.OnScene, Timestamp = now },
				new UnitState { UnitId = IndividualUnit, State = (int)UnitStateTypes.Available, Timestamp = now }
			});
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId)).ReturnsAsync(new List<UnitsLocation>
			{
				new UnitsLocation { UnitId = TeamUnit, Latitude = 34.059m, Longitude = -118.25m, Timestamp = now },
				new UnitsLocation { UnitId = FarTeamUnit, Latitude = 34.23m, Longitude = -118.25m, Timestamp = now },
				new UnitsLocation { UnitId = ApparatusUnit, Latitude = 34.051m, Longitude = -118.25m, Timestamp = now }
			});
			_unitsService.Setup(x => x.GetAllActiveRolesForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitActiveRole>
			{
				new UnitActiveRole { UnitId = TeamUnit, UserId = "clin-a", Role = "Clinician" },
				new UnitActiveRole { UnitId = TeamUnit, UserId = "peer-a", Role = "Peer" },
				new UnitActiveRole { UnitId = ApparatusUnit, UserId = "medic-b", Role = "Medic" }
			});
			_customStateService.Setup(x => x.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CustomState>());
			_customStateService.Setup(x => x.GetActivePersonnelStateForDepartmentAsync(DepartmentId)).ReturnsAsync((CustomState)null);
			_customStateService.Setup(x => x.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId)).ReturnsAsync((CustomState)null);

			_usersService.Setup(x => x.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, false, false, false)).ReturnsAsync(new List<UserGroupRole>
			{
				new UserGroupRole { UserId = "clin-a", DepartmentGroupId = StationA, FirstName = "Ana", LastName = "Clinician" },
				new UserGroupRole { UserId = "peer-a", DepartmentGroupId = StationA, FirstName = "Pat", LastName = "Peer" },
				new UserGroupRole { UserId = "medic-b", DepartmentGroupId = StationB, FirstName = "Bo", LastName = "Medic" },
				new UserGroupRole { UserId = "night-c", DepartmentGroupId = StationC, FirstName = "Nia", LastName = "Night" }
			});
			// The dispatch lists' member set (plan-limited); everyone fits the plan here.
			_departmentsService.Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, false, false))
				.ReturnsAsync(() => new[] { "clin-a", "peer-a", "medic-b", "night-c" }.Select(id => new IdentityUser { Id = id }).ToList());
			_personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(DepartmentId)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
			{
				{ "clin-a", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = ClinicianRoleId, Name = "Clinician" } } },
				{ "peer-a", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = PeerRoleId, Name = "Peer Support" } } },
				{ "night-c", new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = ClinicianRoleId, Name = "Clinician" } } }
			});
			_actionLogsService.Setup(x => x.GetLastActionLogsForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<ActionLog>
			{
				new ActionLog { UserId = "medic-b", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = now }
			});
			_userStateService.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>());
			_personnelLocationResolver.Setup(x => x.GetLatestLocationsAsync(DepartmentId, It.IsAny<int>(), It.IsAny<DateTime?>()))
				.ReturnsAsync(new Dictionary<string, ResolvedPersonnelLocation>
				{
					{ "clin-a", new ResolvedPersonnelLocation { UserId = "clin-a", Latitude = 34.068, Longitude = -118.25, Timestamp = now } }
				});

			// Ana is on the day shift at station A; Nia is on the night shift at station C, where no unit seats are filled.
			_shiftsService.Setup(x => x.GetOnShiftPersonnelAsync(DepartmentId, It.IsAny<DateTime>())).ReturnsAsync(new List<OnShiftAssignment>
			{
				new OnShiftAssignment { UserId = "clin-a", ShiftId = 7, ShiftName = "Day Shift", DepartmentGroupId = StationA },
				new OnShiftAssignment { UserId = "night-c", ShiftId = 8, ShiftName = "Night Shift", DepartmentGroupId = StationC }
			});

			_geoService.Setup(x => x.GetStationCoordinatesAsync(It.IsAny<DepartmentGroup>()))
				.ReturnsAsync((DepartmentGroup g) => GeoMath.ParseCoordinatePair(g.Latitude, g.Longitude));

			_authorizationService.Setup(x => x.CanUserViewUnitViaMatrixAsync(It.IsAny<int>(), Viewer, DepartmentId)).ReturnsAsync(true);
			_authorizationService.Setup(x => x.CanUserViewUnitLocationViaMatrixAsync(It.IsAny<int>(), Viewer, DepartmentId)).ReturnsAsync(true);
			_authorizationService.Setup(x => x.CanUserViewPersonViaMatrixAsync(It.IsAny<string>(), Viewer, DepartmentId)).ReturnsAsync(true);
			_authorizationService.Setup(x => x.CanUserViewPersonLocationViaMatrixAsync(It.IsAny<string>(), Viewer, DepartmentId)).ReturnsAsync(true);
		}

		private NearestUnitService BuildService()
		{
			return new NearestUnitService(_dispatchScopeService.Object, _departmentGroupsService.Object, _unitsService.Object, _usersService.Object,
				_personnelRolesService.Object, _actionLogsService.Object, _userStateService.Object, _customStateService.Object,
				_personnelLocationResolver.Object, _shiftsService.Object, _departmentSettingsService.Object, _geoService.Object,
				_authorizationService.Object, _departmentsService.Object);
		}

		private Task<NearestUnitBoard> GetBoardAsync(bool? useRoadEta = null)
		{
			return BuildService().GetBoardAsync(new NearestUnitRequest
			{
				DepartmentId = DepartmentId,
				UserId = Viewer,
				Latitude = IncidentLat,
				Longitude = IncidentLon,
				UseRoadEta = useRoadEta
			});
		}

		private static string Square(double south, double north)
		{
			return FormattableString.Invariant(
				$"[{{\"lat\":{south},\"lng\":-118.30}},{{\"lat\":{north},\"lng\":-118.30}},{{\"lat\":{north},\"lng\":-118.20}},{{\"lat\":{south},\"lng\":-118.20}}]");
		}

		private static NearestUnitResult UnitRow(NearestUnitBoard board, int unitId) => board.Units.Single(u => u.UnitId == unitId);

		[Test]
		public async Task every_unit_is_ranked_available_first_then_by_eta_whatever_kind_of_unit_it_is()
		{
			var board = await GetBoardAsync();

			// A crisis team, an individual and another team are available; the ambulance is on scene.
			board.Units.Select(u => u.UnitId).Should().Equal(TeamUnit, IndividualUnit, FarTeamUnit, ApparatusUnit);
			UnitRow(board, ApparatusUnit).IsAvailable.Should().BeFalse();
			UnitRow(board, ApparatusUnit).StatusText.Should().Be(UnitStateTypes.OnScene.ToString());
		}

		[Test]
		public async Task a_unit_row_carries_its_type_station_area_and_boundary()
		{
			var team = UnitRow(await GetBoardAsync(), TeamUnit);

			team.Name.Should().Be("PMRT A1");
			team.UnitType.Should().Be("Crisis Team");
			team.GroupName.Should().Be("Station A");
			team.ParentGroupName.Should().Be("Service Area 1");
			team.IncidentInGroupBoundary.Should().BeFalse("station A has no boundary of its own");
			team.IncidentInParentBoundary.Should().BeTrue();
		}

		[Test]
		public async Task a_unit_with_assigned_seats_takes_its_crew_shift_coverage_and_role_mix_from_them()
		{
			var team = UnitRow(await GetBoardAsync(), TeamUnit);

			team.CrewSource.Should().Be(UnitCrewSources.Assigned);
			team.Crew.Should().Equal("Ana Clinician", "Pat Peer");
			team.CrewCount.Should().Be(2);
			team.CrewAvailableCount.Should().Be(2);
			team.OnShiftCount.Should().Be(1);
			team.ShiftNames.Should().Equal("Day Shift");
			team.RoleMix.Select(r => (r.Name, r.Count)).Should().Equal(("Clinician", 1), ("Peer Support", 1));
		}

		[Test]
		public async Task a_unit_with_no_seats_filled_takes_its_crew_from_the_shift_running_at_its_station()
		{
			var board = await GetBoardAsync();
			var farTeam = UnitRow(board, FarTeamUnit);

			farTeam.CrewSource.Should().Be(UnitCrewSources.StationShift);
			farTeam.Crew.Should().Equal("Nia Night");
			farTeam.OnShiftCount.Should().Be(1);
			farTeam.ShiftNames.Should().Equal("Night Shift");
			farTeam.RoleMix.Should().ContainSingle(r => r.Name == "Clinician");

			UnitRow(board, IndividualUnit).CrewSource.Should().Be(UnitCrewSources.None);
		}

		[Test]
		public async Task the_eta_comes_from_the_units_live_position()
		{
			var team = UnitRow(await GetBoardAsync(), TeamUnit);

			team.PositionSource.Should().Be(UnitPositionSources.Live);
			team.Latitude.Should().Be(34.059);
			team.DistanceMeters.Should().BeApproximately(1000, 50);
			team.EtaSource.Should().Be(EtaSources.Estimated);
			team.EtaSeconds.Should().Be(NearestUnitService.EstimateEtaSeconds(team.DistanceMeters.Value));
		}

		[Test]
		public async Task a_unit_without_gps_is_placed_at_its_station()
		{
			var individual = UnitRow(await GetBoardAsync(), IndividualUnit);

			individual.PositionSource.Should().Be(UnitPositionSources.Station);
			individual.Latitude.Should().Be(34.15);
			individual.EtaSource.Should().Be(EtaSources.Estimated);
			individual.DistanceMeters.Should().BeApproximately(11100, 200);
		}

		[Test]
		public async Task an_in_quarters_unit_is_placed_at_its_station_whatever_its_gps_says()
		{
			_customStateService.Setup(x => x.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CustomState>
			{
				new CustomState
				{
					CustomStateId = 90,
					DepartmentId = DepartmentId,
					Type = (int)CustomStateTypes.Unit,
					Details = new List<CustomStateDetail>
					{
						new CustomStateDetail { CustomStateDetailId = 900, CustomStateId = 90, ButtonText = "At Station", BaseType = (int)ActionBaseTypes.InQuarters }
					}
				}
			});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>
			{
				new UnitState { UnitId = TeamUnit, State = 900, Timestamp = DateTime.UtcNow }
			});

			var team = UnitRow(await GetBoardAsync(), TeamUnit);

			team.StatusText.Should().Be("At Station");
			team.IsAvailable.Should().BeTrue();
			team.PositionSource.Should().Be(UnitPositionSources.Station);
			team.Latitude.Should().Be(34.04, "station A, not the GPS fix at 34.059");
			team.PositionTimestamp.Should().BeNull();
			team.PositionIsStale.Should().BeFalse();
		}

		[Test]
		public async Task a_unit_set_in_quarters_at_another_station_is_placed_there_with_the_statuss_turnout()
		{
			_config.InQuartersTurnoutSeconds = 120;
			_customStateService.Setup(x => x.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CustomState>
			{
				new CustomState
				{
					CustomStateId = 90,
					DepartmentId = DepartmentId,
					Type = (int)CustomStateTypes.Unit,
					Details = new List<CustomStateDetail>
					{
						new CustomStateDetail { CustomStateDetailId = 900, CustomStateId = 90, ButtonText = "Crew at home", BaseType = (int)ActionBaseTypes.InQuarters, TurnoutSeconds = 420 }
					}
				}
			});
			var status = new UnitState { UnitId = TeamUnit, State = 900, Timestamp = DateTime.UtcNow, DestinationId = StationD, DestinationType = (int)DestinationEntityTypes.Station };
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState> { status });

			var team = UnitRow(await GetBoardAsync(), TeamUnit);

			team.Latitude.Should().Be(34.15, "station D, picked with the status, not the unit's own station A");
			team.GroupName.Should().Be("Station D");
			team.TurnoutSeconds.Should().Be(420);

			// A station that no longer exists leaves the unit at its own.
			status.DestinationId = 9999;
			UnitRow(await GetBoardAsync(), TeamUnit).Latitude.Should().Be(34.04);
		}

		[Test]
		public async Task a_unit_row_carries_its_status_colours_as_the_department_set_them_up()
		{
			_customStateService.Setup(x => x.GetAllActiveUnitStatesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CustomState>
			{
				new CustomState
				{
					CustomStateId = 90,
					DepartmentId = DepartmentId,
					Type = (int)CustomStateTypes.Unit,
					Details = new List<CustomStateDetail>
					{
						new CustomStateDetail { CustomStateDetailId = 900, CustomStateId = 90, ButtonText = "Standplaats", ButtonColor = "#FF0000", TextColor = "#000000", BaseType = (int)ActionBaseTypes.InQuarters },
						new CustomStateDetail { CustomStateDetailId = 901, CustomStateId = 90, ButtonText = "Radiofonisch", ButtonColor = " #0000ff ", TextColor = "#000000" },
						new CustomStateDetail { CustomStateDetailId = 902, CustomStateId = 90, ButtonText = "Legacy", ButtonColor = "label-danger", TextColor = "" },
						new CustomStateDetail { CustomStateDetailId = 903, CustomStateId = 90, ButtonText = "Odd", ButtonColor = "label-primary", TextColor = "red;display:none" }
					}
				}
			});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>
			{
				new UnitState { UnitId = TeamUnit, State = 900, Timestamp = DateTime.UtcNow },
				new UnitState { UnitId = FarTeamUnit, State = 901, Timestamp = DateTime.UtcNow },
				new UnitState { UnitId = ApparatusUnit, State = 902, Timestamp = DateTime.UtcNow },
				new UnitState { UnitId = IndividualUnit, State = 903, Timestamp = DateTime.UtcNow }
			});

			var board = await GetBoardAsync();

			UnitRow(board, TeamUnit).StatusColor.Should().Be("#FF0000");
			UnitRow(board, TeamUnit).StatusTextColor.Should().Be("#000000");
			UnitRow(board, FarTeamUnit).StatusColor.Should().Be("#0000ff");
			UnitRow(board, ApparatusUnit).StatusColor.Should().Be("#ff0000", "an older option's label class maps to its colour");
			UnitRow(board, ApparatusUnit).StatusTextColor.Should().BeNull();
			UnitRow(board, IndividualUnit).StatusColor.Should().BeNull("a class with no known colour is left to the page");
			UnitRow(board, IndividualUnit).StatusTextColor.Should().BeNull("only a hex colour is passed on");
		}

		[Test]
		public async Task a_unit_on_a_built_in_status_takes_the_built_in_colours()
		{
			_customStateService.Setup(x => x.GetDefaultUnitStatuses()).Returns(new List<CustomStateDetail>
			{
				new CustomStateDetail { CustomStateDetailId = (int)UnitStateTypes.Available, ButtonText = "Available", ButtonColor = "#d1dade", TextColor = "#5E5E5E" },
				new CustomStateDetail { CustomStateDetailId = (int)UnitStateTypes.OnScene, ButtonText = "On Scene", ButtonColor = "#69BB7B", TextColor = "#ffffff" }
			});

			var board = await GetBoardAsync();

			UnitRow(board, TeamUnit).StatusColor.Should().Be("#d1dade");
			UnitRow(board, TeamUnit).StatusTextColor.Should().Be("#5E5E5E");
			UnitRow(board, ApparatusUnit).StatusColor.Should().Be("#69BB7B");
			UnitRow(board, ApparatusUnit).StatusTextColor.Should().Be("#ffffff");
		}

		[Test]
		public async Task a_built_in_status_with_no_option_has_no_colours()
		{
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>
			{
				new UnitState { UnitId = TeamUnit, State = (int)UnitStateTypes.Delayed, Timestamp = DateTime.UtcNow }
			});

			var team = UnitRow(await GetBoardAsync(), TeamUnit);

			team.StatusColor.Should().BeNull();
			team.StatusTextColor.Should().BeNull();
		}

		[Test]
		public async Task a_stale_fix_is_flagged_on_the_row_not_ranked_below_fresh_units()
		{
			_config.MaxLocationAgeSeconds = 600;
			var now = DateTime.UtcNow;
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId)).ReturnsAsync(new List<UnitsLocation>
			{
				new UnitsLocation { UnitId = TeamUnit, Latitude = 34.059m, Longitude = -118.25m, Timestamp = now.AddHours(-2) },
				new UnitsLocation { UnitId = FarTeamUnit, Latitude = 34.23m, Longitude = -118.25m, Timestamp = now },
				new UnitsLocation { UnitId = ApparatusUnit, Latitude = 34.051m, Longitude = -118.25m, Timestamp = now }
			});

			var board = await GetBoardAsync();

			// The team is ~2 minutes out; a stale fix used to sort it below every fresh unit.
			board.Units.Select(u => u.UnitId).Should().Equal(TeamUnit, IndividualUnit, FarTeamUnit, ApparatusUnit);
			UnitRow(board, TeamUnit).PositionIsStale.Should().BeTrue();
		}

		[Test]
		public async Task the_board_ranks_on_turnout_plus_travel()
		{
			// Leaving a station takes 20 minutes here, so the far team that is already out beats the individual sitting
			// at station D (~11 km) for the first time.
			_config.InQuartersTurnoutSeconds = 1200;
			_config.MobileTurnoutSeconds = 30;

			var board = await GetBoardAsync();

			board.Units.Select(u => u.UnitId).Should().Equal(TeamUnit, FarTeamUnit, IndividualUnit, ApparatusUnit);

			var individual = UnitRow(board, IndividualUnit);
			individual.TurnoutSeconds.Should().Be(1200);
			individual.ResponseSeconds.Should().Be(individual.EtaSeconds + 1200, "the ETA stays travel only");

			var team = UnitRow(board, TeamUnit);
			team.TurnoutSeconds.Should().Be(30);
			team.ResponseSeconds.Should().Be(team.EtaSeconds + 30);
		}

		[Test]
		public async Task individual_responders_are_listed_with_the_unit_they_are_on()
		{
			var board = await GetBoardAsync();

			board.Personnel.Should().HaveCount(4);
			var ana = board.Personnel.Single(p => p.UserId == "clin-a");
			ana.UnitId.Should().Be(TeamUnit);
			ana.UnitName.Should().Be("PMRT A1");
			ana.IsOnShift.Should().BeTrue();
			board.Personnel.Single(p => p.UserId == "night-c").UnitId.Should().BeNull();
			board.Personnel.Single(p => p.UserId == "medic-b").IsAvailable.Should().BeFalse();
		}

		[Test]
		public async Task a_member_outside_the_plans_personnel_limit_is_left_off_the_board_as_the_dispatch_lists_leave_them_off()
		{
			// Over its plan's limit, the department's dispatch lists stop at the first three members; Nia is past the cap.
			_departmentsService.Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, false, false))
				.ReturnsAsync(new[] { "clin-a", "peer-a", "medic-b" }.Select(id => new IdentityUser { Id = id }).ToList());

			var board = await GetBoardAsync();

			board.Personnel.Select(p => p.UserId).Should().BeEquivalentTo(new[] { "clin-a", "peer-a", "medic-b" });
			// Nor is she crew: the far team's station shift has nobody left on it.
			UnitRow(board, FarTeamUnit).CrewSource.Should().Be(UnitCrewSources.None);
			UnitRow(board, FarTeamUnit).Crew.Should().BeEmpty();
		}

		[Test]
		public async Task responders_carry_their_status_and_staffing_as_the_lists_show_them()
		{
			var board = await GetBoardAsync();

			var medic = board.Personnel.Single(p => p.UserId == "medic-b");
			medic.StatusText.Should().Be("On Scene", "the built-in status's name, not the enum's");
			medic.StatusColor.Should().Be("#000", "label-inverse");
			medic.StaffingText.Should().Be("Available");
			medic.StaffingColor.Should().Be("#777");

			var ana = board.Personnel.Single(p => p.UserId == "clin-a");
			ana.StatusText.Should().Be("Standing By", "no status inside the auto-available hour on the built-in statuses");
			ana.StatusColor.Should().Be("#777");
		}

		[Test]
		public async Task responders_with_no_recent_status_show_the_departments_own_available_option()
		{
			_customStateService.Setup(x => x.GetDefaultPersonnelStatusAsync(DepartmentId))
				.ReturnsAsync(new CustomStateDetail { CustomStateDetailId = 19721, ButtonText = "Available", ButtonColor = "#2f9e44", BaseType = (int)ActionBaseTypes.Available });
			_customStateService.Setup(x => x.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId)).ReturnsAsync(new CustomState
			{
				CustomStateId = 4548,
				DepartmentId = DepartmentId,
				Type = (int)CustomStateTypes.Staffing,
				Details = new List<CustomStateDetail> { new CustomStateDetail { CustomStateDetailId = 19801, CustomStateId = 4548, ButtonText = "On Duty", ButtonColor = "#1971c2", BaseType = (int)StaffingBaseTypes.Available } }
			});
			_userStateService.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new List<UserState> { new UserState { UserId = "clin-a", State = 19801, Timestamp = DateTime.UtcNow } });

			var board = await GetBoardAsync();

			var ana = board.Personnel.Single(p => p.UserId == "clin-a");
			ana.StatusText.Should().Be("Available");
			ana.StatusColor.Should().Be("#2f9e44");
			ana.StaffingText.Should().Be("On Duty");
			ana.StaffingColor.Should().Be("#1971c2");
		}

		[Test]
		public async Task boundaries_containing_the_incident_are_listed()
		{
			var board = await GetBoardAsync();

			board.ContainingBoundaries.Select(b => b.DepartmentGroupId).Should().Equal(ServiceArea1);
		}

		[Test]
		public async Task a_scoped_supervisor_sees_only_their_areas_units()
		{
			_scope = new DispatchScope
			{
				DepartmentId = DepartmentId,
				UserId = Viewer,
				Reason = DispatchScopeReasons.GroupAdmin,
				AnchorGroupId = ServiceArea1,
				GroupIds = new HashSet<int> { ServiceArea1, StationA, StationB }
			};

			var board = await GetBoardAsync();

			board.IsDepartmentWide.Should().BeFalse();
			board.Units.Select(u => u.UnitId).Should().BeEquivalentTo(new[] { TeamUnit, ApparatusUnit });
			board.Personnel.Should().NotContain(p => p.UserId == "night-c");
			board.ContainingBoundaries.Should().ContainSingle(b => b.DepartmentGroupId == ServiceArea1);
		}

		[Test]
		public async Task road_etas_go_to_each_unit_types_fastest_units_then_the_closest_responders_and_failures_keep_the_estimate()
		{
			_config.EtaShortlistSize = 1;
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.059,-118.25", "34.05,-118.25")).ReturnsAsync(180);
			_geoService.Setup(x => x.GetEtaInSecondsAsync(It.Is<string>(s => s != "34.059,-118.25"), "34.05,-118.25")).ReturnsAsync(-1);

			var board = await GetBoardAsync(useRoadEta: true);

			// One per type: the nearer crisis team (not the far one) and the individual at station D; then the closest
			// responder. The ambulance is on scene, so it is not shortlisted.
			_geoService.Verify(x => x.GetEtaInSecondsAsync("34.059,-118.25", "34.05,-118.25"), Times.Once);
			_geoService.Verify(x => x.GetEtaInSecondsAsync("34.15,-118.25", "34.05,-118.25"), Times.Once);
			_geoService.Verify(x => x.GetEtaInSecondsAsync("34.068,-118.25", "34.05,-118.25"), Times.Once);
			_geoService.Verify(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(3));

			UnitRow(board, TeamUnit).EtaSeconds.Should().Be(180);
			UnitRow(board, TeamUnit).EtaSource.Should().Be(EtaSources.Road);
			UnitRow(board, IndividualUnit).EtaSource.Should().Be(EtaSources.Estimated, "its lookup failed");
			UnitRow(board, FarTeamUnit).EtaSource.Should().Be(EtaSources.Estimated, "it is not its type's fastest");
		}

		[Test]
		public async Task a_walking_unit_is_estimated_at_walking_pace_and_looked_up_as_a_walker()
		{
			// M0314: a BLS team on foot is measured the way it travels, not at driving speed.
			_config.EtaShortlistSize = 1;
			_unitsService.Setup(x => x.GetTravelProfilesForUnitsAsync(DepartmentId, It.IsAny<IEnumerable<Unit>>()))
				.ReturnsAsync(new Dictionary<int, UnitTravelProfile> { [TeamUnit] = new UnitTravelProfile(UnitTravelModes.Walking, null) });

			var estimated = UnitRow(await GetBoardAsync(useRoadEta: false), TeamUnit);

			estimated.TravelMode.Should().Be(UnitTravelModes.Walking);
			estimated.EtaSource.Should().Be(EtaSources.Estimated);
			estimated.EtaSeconds.Should().Be(new UnitTravelProfile(UnitTravelModes.Walking, null).EstimateSeconds(estimated.DistanceMeters.Value));

			_geoService.Setup(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(-1);
			await GetBoardAsync(useRoadEta: true);

			_geoService.Verify(x => x.GetTravelEstimateAsync("34.059,-118.25", "34.05,-118.25",
				It.Is<TravelLookup>(l => l.Travel.Mode == UnitTravelModes.Walking && l.DepartmentId == DepartmentId && l.Vehicle == null), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task an_air_unit_gets_its_straight_line_time_and_is_never_routed()
		{
			_config.EtaShortlistSize = 1;
			_unitsService.Setup(x => x.GetTravelProfilesForUnitsAsync(DepartmentId, It.IsAny<IEnumerable<Unit>>()))
				.ReturnsAsync(new Dictionary<int, UnitTravelProfile> { [TeamUnit] = new UnitTravelProfile(UnitTravelModes.Air, 180) });
			_geoService.Setup(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(-1);

			var team = UnitRow(await GetBoardAsync(useRoadEta: true), TeamUnit);

			team.EtaSource.Should().Be(EtaSources.Direct);
			team.TravelMode.Should().Be(UnitTravelModes.Air);
			team.EtaSeconds.Should().Be(new UnitTravelProfile(UnitTravelModes.Air, 180).EstimateSeconds(team.DistanceMeters.Value));
			_geoService.Verify(x => x.GetTravelEstimateAsync("34.059,-118.25", It.IsAny<string>(), It.IsAny<TravelLookup>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task an_air_unit_gets_no_head_start_when_every_time_is_an_estimate()
		{
			// PR 585: with routed ETAs off nothing is looked up, so a slow air unit 20 km out ranks on its time against the
			// team's 1 km estimate instead of jumping its type's queue as a "looked up" time.
			_unitsService.Setup(x => x.GetTravelProfilesForUnitsAsync(DepartmentId, It.IsAny<IEnumerable<Unit>>()))
				.ReturnsAsync(new Dictionary<int, UnitTravelProfile> { [FarTeamUnit] = new UnitTravelProfile(UnitTravelModes.Air, 180) });

			var board = await GetBoardAsync(useRoadEta: false);

			var air = UnitRow(board, FarTeamUnit);
			var team = UnitRow(board, TeamUnit);
			air.EtaSource.Should().Be(EtaSources.Direct);
			air.EtaSeconds.Should().BeGreaterThan(team.EtaSeconds.Value);
			var order = board.Units.Select(u => u.UnitId).ToList();
			order.IndexOf(TeamUnit).Should().BeLessThan(order.IndexOf(FarTeamUnit));
		}

		[Test]
		public async Task road_closures_a_drive_time_met_are_shown_on_the_unit_and_noted_once()
		{
			_config.EtaShortlistSize = 1;
			_geoService.Setup(x => x.GetTravelEstimateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TravelLookup>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new TravelEstimate
				{
					Seconds = 400,
					Source = EtaSources.Road,
					ClosureDelaySeconds = 120,
					Closures = new List<RouteClosureEffect> { new RouteClosureEffect { ClosureId = "c1", Name = "Marathon", Effect = RouteClosureEffects.Slowed, DelaySeconds = 120 } }
				});

			var board = await GetBoardAsync(useRoadEta: true);

			UnitRow(board, TeamUnit).RoadClosureDelaySeconds.Should().Be(120);
			UnitRow(board, TeamUnit).RoadClosures.Should().Equal("Marathon");
			board.Notes.Should().ContainSingle(n => n.Contains("Marathon"));
		}

		[Test]
		public async Task a_unit_with_a_vehicle_size_is_routed_with_its_limits()
		{
			// Owner Q2 (MapLibre plan §10.3): an apparatus is never ranked on a road it cannot physically use.
			_config.EtaShortlistSize = 1;
			var apparatus = new VehicleProfile { HeightMeters = 3.9, GrossWeightKg = 30000 };
			_unitsService.Setup(x => x.GetVehicleProfilesForUnitsAsync(DepartmentId, It.IsAny<IEnumerable<Unit>>()))
				.ReturnsAsync(new Dictionary<int, VehicleProfile> { [TeamUnit] = apparatus });
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.059,-118.25", "34.05,-118.25", apparatus)).ReturnsAsync(240);
			_geoService.Setup(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), "34.05,-118.25")).ReturnsAsync(-1);

			var board = await GetBoardAsync(useRoadEta: true);

			_geoService.Verify(x => x.GetEtaInSecondsAsync("34.059,-118.25", "34.05,-118.25", apparatus), Times.Once);
			_geoService.Verify(x => x.GetEtaInSecondsAsync("34.059,-118.25", "34.05,-118.25"), Times.Never);
			UnitRow(board, TeamUnit).EtaSeconds.Should().Be(240);
			UnitRow(board, TeamUnit).EtaSource.Should().Be(EtaSources.Road);
		}

		[Test]
		public async Task a_types_looked_up_units_rank_ahead_of_its_estimates_as_a_run_card_shortlist_does()
		{
			// The near team's drive time (50 min) is worse than the far team's straight-line estimate (~39 min): a run card
			// for a crisis team re-ranks only its shortlist, so it still sends the near team, and the board agrees.
			_config.EtaShortlistSize = 1;
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.059,-118.25", "34.05,-118.25")).ReturnsAsync(3000);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.15,-118.25", "34.05,-118.25")).ReturnsAsync(1500);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.068,-118.25", "34.05,-118.25")).ReturnsAsync(-1);

			var board = await GetBoardAsync(useRoadEta: true);

			UnitRow(board, FarTeamUnit).ResponseSeconds.Should().BeLessThan(3000);
			// Types merge on their next unit's response: the individual (25 min) leads, then the crisis teams in their own order.
			board.Units.Select(u => u.UnitId).Should().Equal(IndividualUnit, TeamUnit, FarTeamUnit, ApparatusUnit);
		}

		[Test]
		public async Task units_rank_to_the_second_and_units_level_on_the_second_go_nearest_first()
		{
			// Belgian EMS, 2026-11-12: an ambulance showing 17 min at 10.0 km was listed after two showing 17 min at 12.6 km,
			// which the router had at 16:35 against its 17:10; whole minutes on screen hid why. The board ranks to the second
			// (and shows m:ss), and only units level on the second go nearest first.
			var now = DateTime.UtcNow;
			_unitsService.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(DepartmentId)).ReturnsAsync(new List<Unit>
			{
				new Unit { UnitId = 11, DepartmentId = DepartmentId, Name = "Medic 1", Type = "Ambulance" },
				new Unit { UnitId = 14, DepartmentId = DepartmentId, Name = "Medic 4", Type = "Ambulance" },
				new Unit { UnitId = 15, DepartmentId = DepartmentId, Name = "Medic 5", Type = "Ambulance" },
				new Unit { UnitId = 17, DepartmentId = DepartmentId, Name = "Medic 7", Type = "Ambulance" },
				new Unit { UnitId = 18, DepartmentId = DepartmentId, Name = "Medic 8", Type = "Ambulance" }
			});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId))
				.ReturnsAsync(new[] { 11, 14, 15, 17, 18 }.Select(id => new UnitState { UnitId = id, State = (int)UnitStateTypes.Available, Timestamp = now }).ToList());
			_unitsService.Setup(x => x.GetLatestUnitLocationsAsync(DepartmentId)).ReturnsAsync(new List<UnitsLocation>
			{
				new UnitsLocation { UnitId = 11, Latitude = 34.084m, Longitude = -118.25m, Timestamp = now },   // ~3.8 km, 9 min
				new UnitsLocation { UnitId = 14, Latitude = 34.1633m, Longitude = -118.25m, Timestamp = now },  // ~12.6 km, 16:35
				new UnitsLocation { UnitId = 15, Latitude = 34.1633m, Longitude = -118.25m, Timestamp = now },  // same post
				new UnitsLocation { UnitId = 17, Latitude = 34.14m, Longitude = -118.25m, Timestamp = now },    // ~10.0 km, 17:10
				new UnitsLocation { UnitId = 18, Latitude = 34.12m, Longitude = -118.25m, Timestamp = now }     // ~7.8 km, 17:10 too
			});
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.084,-118.25", "34.05,-118.25")).ReturnsAsync(540);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.1633,-118.25", "34.05,-118.25")).ReturnsAsync(995);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.14,-118.25", "34.05,-118.25")).ReturnsAsync(1029.8);
			_geoService.Setup(x => x.GetEtaInSecondsAsync("34.12,-118.25", "34.05,-118.25")).ReturnsAsync(1030.3);

			var board = await GetBoardAsync(useRoadEta: true);

			// 9:00, then the 16:35 pair (same post, by name), then the two at 17:10 nearest first, though the router had the
			// farther one half a second quicker.
			board.Units.Select(u => u.UnitId).Should().Equal(11, 14, 15, 18, 17);
			board.Units.Should().OnlyContain(u => u.EtaSource == EtaSources.Road);
			UnitRow(board, 17).ResponseSeconds.Should().Be(1029.8, "the row carries the unrounded routed seconds");
		}

		[Test]
		public async Task units_at_the_same_position_share_one_drive_time_lookup()
		{
			var now = DateTime.UtcNow;
			_unitsService.Setup(x => x.GetUnitsForDepartmentUnlimitedAsync(DepartmentId)).ReturnsAsync(new List<Unit>
			{
				new Unit { UnitId = TeamUnit, DepartmentId = DepartmentId, Name = "PMRT A1", Type = "Crisis Team", StationGroupId = StationA },
				new Unit { UnitId = IndividualUnit, DepartmentId = DepartmentId, Name = "Dr. Diaz", Type = "Individual", StationGroupId = StationD },
				new Unit { UnitId = 5, DepartmentId = DepartmentId, Name = "Medic D1", Type = "Ambulance", StationGroupId = StationD }
			});
			_unitsService.Setup(x => x.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<UnitState>
			{
				new UnitState { UnitId = TeamUnit, State = (int)UnitStateTypes.Available, Timestamp = now },
				new UnitState { UnitId = IndividualUnit, State = (int)UnitStateTypes.Available, Timestamp = now },
				new UnitState { UnitId = 5, State = (int)UnitStateTypes.Available, Timestamp = now }
			});
			_geoService.Setup(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), "34.05,-118.25")).ReturnsAsync(600);

			var board = await GetBoardAsync(useRoadEta: true);

			// Both station D units are their type's fastest; the station is looked up once and both take its drive time.
			_geoService.Verify(x => x.GetEtaInSecondsAsync("34.15,-118.25", "34.05,-118.25"), Times.Once);
			UnitRow(board, IndividualUnit).EtaSource.Should().Be(EtaSources.Road);
			UnitRow(board, 5).EtaSource.Should().Be(EtaSources.Road);
			UnitRow(board, 5).EtaSeconds.Should().Be(600);
		}

		[Test]
		public async Task a_department_ranking_by_distance_gets_the_nearest_units_first_whatever_their_turnout()
		{
			// The turnouts of the_board_ranks_on_turnout_plus_travel, where the far team that is already out beats the
			// individual sitting at station D: by distance the individual (~11 km) comes before the far team (~20 km).
			_config.InQuartersTurnoutSeconds = 1200;
			_config.MobileTurnoutSeconds = 30;
			_config.ClosestUnitRanking = ClosestUnitRankingModes.ShortestDistance;

			var board = await GetBoardAsync();

			board.Units.Select(u => u.UnitId).Should().Equal(TeamUnit, IndividualUnit, FarTeamUnit, ApparatusUnit);
			UnitRow(board, IndividualUnit).TurnoutSeconds.Should().Be(1200, "the turnout is still shown");
		}

		[Test]
		public async Task without_routing_no_lookups_are_made()
		{
			var board = await GetBoardAsync();

			_geoService.Verify(x => x.GetEtaInSecondsAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			board.Notes.Should().NotBeEmpty();
		}

		[Test]
		public async Task a_hidden_unit_location_is_withheld_with_its_distance_and_eta()
		{
			// Security > See Unit Locations: a distance or ETA would give the position away (trilateration).
			_authorizationService.Setup(x => x.CanUserViewUnitLocationViaMatrixAsync(TeamUnit, Viewer, DepartmentId)).ReturnsAsync(false);

			var team = UnitRow(await GetBoardAsync(), TeamUnit);

			team.LocationHidden.Should().BeTrue();
			team.Latitude.Should().BeNull();
			team.DistanceMeters.Should().BeNull();
			team.EtaSeconds.Should().BeNull();
		}

		[Test]
		public async Task crew_the_viewer_cannot_see_count_toward_the_unit_but_are_not_named()
		{
			_authorizationService.Setup(x => x.CanUserViewPersonViaMatrixAsync("peer-a", Viewer, DepartmentId)).ReturnsAsync(false);

			var board = await GetBoardAsync();
			var team = UnitRow(board, TeamUnit);

			team.CrewCount.Should().Be(2);
			team.Crew.Should().Equal("Ana Clinician");
			board.Personnel.Should().NotContain(p => p.UserId == "peer-a");
		}

		[Test]
		public async Task units_the_viewer_cannot_see_are_left_off()
		{
			_authorizationService.Setup(x => x.CanUserViewUnitViaMatrixAsync(TeamUnit, Viewer, DepartmentId)).ReturnsAsync(false);

			var board = await GetBoardAsync();

			board.Units.Should().NotContain(u => u.UnitId == TeamUnit);
		}

		[Test]
		public async Task an_incident_without_a_location_returns_an_empty_board()
		{
			var board = await BuildService().GetBoardAsync(new NearestUnitRequest { DepartmentId = DepartmentId, UserId = Viewer, Latitude = 0, Longitude = 0 });

			board.Units.Should().BeEmpty();
			board.Notes.Should().ContainSingle();
			_dispatchScopeService.Verify(x => x.GetScopeForUserAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task units_and_people_under_an_external_group_are_marked_and_still_ranked()
		{
			var groups = await _departmentGroupsService.Object.GetAllGroupsForDepartmentUnlimitedAsync(DepartmentId);
			groups.Single(g => g.DepartmentGroupId == ServiceArea2).IsExternal = true;

			var board = await GetBoardAsync();

			board.Units.Where(u => u.IsExternal).Select(u => u.UnitId).Should().BeEquivalentTo(new[] { FarTeamUnit, IndividualUnit });
			board.Units.Should().HaveCount(4);
			board.Personnel.Where(p => p.IsExternal).Select(p => p.UserId).Should().BeEquivalentTo(new[] { "night-c" });
		}
	}
}
