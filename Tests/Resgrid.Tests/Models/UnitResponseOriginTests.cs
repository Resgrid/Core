using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Reporting;

namespace Resgrid.Tests.Models
{
	/// <summary>
	/// Where a unit is measured from for dispatch ranking, and the turnout that goes with it. Shared by the run card
	/// engine and the nearest-unit board.
	/// </summary>
	[TestFixture]
	public class UnitResponseOriginTests
	{
		private static readonly GeoMath.GeoPoint Gps = new GeoMath.GeoPoint(50.85, 4.35);
		private static readonly GeoMath.GeoPoint Station = new GeoMath.GeoPoint(50.80, 4.40);

		private static DispatchRecommendationConfig Config() =>
			new DispatchRecommendationConfig { InQuartersTurnoutSeconds = 120, MobileTurnoutSeconds = 30 };

		[Test]
		public void an_in_quarters_unit_is_measured_from_its_station_whatever_its_gps_says()
		{
			var origin = UnitResponseOrigin.Resolve(true, Gps, Station, Config());

			origin.Source.Should().Be(UnitPositionSources.Station);
			origin.Point.Value.Latitude.Should().Be(Station.Latitude);
			origin.TurnoutSeconds.Should().Be(120);
		}

		[Test]
		public void a_unit_that_is_out_is_measured_from_its_gps_with_the_mobile_turnout()
		{
			var origin = UnitResponseOrigin.Resolve(false, Gps, Station, Config());

			origin.Source.Should().Be(UnitPositionSources.Live);
			origin.Point.Value.Latitude.Should().Be(Gps.Latitude);
			origin.TurnoutSeconds.Should().Be(30);
		}

		[Test]
		public void a_unit_with_no_gps_is_taken_to_be_at_its_station()
		{
			var origin = UnitResponseOrigin.Resolve(false, null, Station, Config());

			origin.Source.Should().Be(UnitPositionSources.Station);
			origin.TurnoutSeconds.Should().Be(120);
		}

		[Test]
		public void an_in_quarters_unit_without_a_located_station_falls_back_to_its_gps()
		{
			var origin = UnitResponseOrigin.Resolve(true, Gps, null, Config());

			origin.Source.Should().Be(UnitPositionSources.Live);
			origin.TurnoutSeconds.Should().Be(30);
		}

		[Test]
		public void a_unit_with_neither_gps_nor_a_located_station_has_no_position_and_no_turnout()
		{
			var origin = UnitResponseOrigin.Resolve(true, null, null, Config());

			origin.Source.Should().Be(UnitPositionSources.None);
			origin.Point.Should().BeNull();
			origin.TurnoutSeconds.Should().Be(0);
		}

		[Test]
		public void without_turnouts_configured_nothing_is_added()
		{
			UnitResponseOrigin.Resolve(true, Gps, Station, new DispatchRecommendationConfig()).TurnoutSeconds.Should().Be(0);
			UnitResponseOrigin.Resolve(false, Gps, Station, null).TurnoutSeconds.Should().Be(0);
		}

		[Test]
		public void only_a_custom_status_with_the_in_quarters_base_type_is_in_quarters()
		{
			var details = new Dictionary<int, CustomStateDetail>
			{
				{ 900, new CustomStateDetail { CustomStateDetailId = 900, ButtonText = "In Kazerne", BaseType = (int)ActionBaseTypes.InQuarters } },
				{ 901, new CustomStateDetail { CustomStateDetailId = 901, ButtonText = "Radiofonisch", BaseType = (int)ActionBaseTypes.Available } }
			};

			UnitResponseOrigin.IsInQuarters(900, details).Should().BeTrue();
			UnitResponseOrigin.IsInQuarters(901, details).Should().BeFalse();
			UnitResponseOrigin.IsInQuarters((int)UnitStateTypes.Available, details).Should().BeFalse();
			UnitResponseOrigin.IsInQuarters(900, null).Should().BeFalse();
		}

		private static readonly Dictionary<int, CustomStateDetail> StatusDetails = new Dictionary<int, CustomStateDetail>
		{
			{ 900, new CustomStateDetail { CustomStateDetailId = 900, BaseType = (int)ActionBaseTypes.InQuarters, DetailType = (int)CustomStateDetailTypes.Stations, TurnoutSeconds = 420 } },
			{ 901, new CustomStateDetail { CustomStateDetailId = 901, BaseType = (int)ActionBaseTypes.Available, DetailType = (int)CustomStateDetailTypes.CallsAndStations } },
			{ 902, new CustomStateDetail { CustomStateDetailId = 902, TurnoutSeconds = int.MaxValue } }
		};

		[Test]
		public void a_status_names_the_station_it_was_set_with_and_carries_its_own_turnout()
		{
			var placement = UnitResponseOrigin.ReadStatus(new UnitState { State = 900, DestinationId = 12, DestinationType = (int)DestinationEntityTypes.Station }, StatusDetails);

			placement.InQuarters.Should().BeTrue();
			placement.NamedStationGroupId.Should().Be(12);
			placement.TurnoutSeconds.Should().Be(420);
			UnitResponseOrigin.ReadStatus(new UnitState { State = 902 }, StatusDetails).TurnoutSeconds.Should().Be(DispatchRecommendationConfig.MaximumTurnoutSeconds);
			UnitResponseOrigin.ReadStatus(null, StatusDetails).Should().Be(default(UnitStatusPlacement));
			UnitResponseOrigin.ReadStatus(new UnitState { State = (int)UnitStateTypes.Available }, null).TurnoutSeconds.Should().BeNull();
		}

		[TestCase(900, null, 12, TestName = "an untyped destination counts when the option offers only stations")]
		[TestCase(901, null, null, TestName = "an untyped destination could be a call when the option offers both")]
		[TestCase(901, (int)DestinationEntityTypes.Station, 12, TestName = "a typed station counts whatever the option offers")]
		[TestCase(900, (int)DestinationEntityTypes.Call, null, TestName = "a call is not a station")]
		public void only_a_destination_known_to_be_a_station_names_one(int state, int? destinationType, int? station)
		{
			UnitResponseOrigin.ReadStatus(new UnitState { State = state, DestinationId = 12, DestinationType = destinationType }, StatusDetails)
				.NamedStationGroupId.Should().Be(station);
		}

		[Test]
		public void a_unit_works_from_the_named_station_only_while_the_department_has_it()
		{
			var unit = new Unit { UnitId = 1, StationGroupId = 10 };
			var groups = new Dictionary<int, DepartmentGroup> { { 10, new DepartmentGroup() }, { 12, new DepartmentGroup() } };

			UnitResponseOrigin.OperatingStationId(unit, new UnitStatusPlacement(true, 12, null), groups).Should().Be(12);
			UnitResponseOrigin.OperatingStationId(unit, new UnitStatusPlacement(true, 99, null), groups).Should().Be(10, "a deleted or foreign group is ignored");
			UnitResponseOrigin.OperatingStationId(unit, default, groups).Should().Be(10);
		}

		[Test]
		public void a_turnout_on_the_status_replaces_both_department_turnouts()
		{
			UnitResponseOrigin.Resolve(true, Gps, Station, Config(), 420).TurnoutSeconds.Should().Be(420);
			UnitResponseOrigin.Resolve(false, Gps, Station, Config(), 0).TurnoutSeconds.Should().Be(0, "zero is a turnout, not an unset one");
			UnitResponseOrigin.Resolve(false, Gps, Station, Config(), null).TurnoutSeconds.Should().Be(30);
		}

		[Test]
		public void in_quarters_is_an_available_status_that_puts_a_unit_back_in_service()
		{
			AvailabilityMatrix.ForCustomBaseType((int)ActionBaseTypes.InQuarters).Should().Be(AvailabilityClass.Available);

			var baseTypes = new Dictionary<int, int> { { 900, (int)ActionBaseTypes.InQuarters } };
			CallStatusLinkage.ResolveUnitStateKind(900, baseTypes).Should().Be(UnitStateTypes.Available);
			CallStatusLinkage.IsClearingPersonnelStatus(900, baseTypes).Should().BeTrue();
		}

		[Test]
		public void travel_is_estimated_over_a_road_adjusted_distance_at_40_kmh()
		{
			// 1 km straight line = 1.3 km of road at 40 km/h = 117 s.
			UnitResponseOrigin.EstimateTravelSeconds(1000).Should().Be(117);
		}
	}
}
