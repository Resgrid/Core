using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// A call printed at a station showed driving directions drawn by script in the browser. The printout runs no scripts and
	/// fetches nothing, so its directions are now worked out on the server through the department's routing provider.
	/// </summary>
	[TestFixture]
	public class CallPrintDirectionsServiceTests
	{
		private const int DepartmentId = 42;

		private Mock<IRoutingService> _routing;
		private Mock<IRoadClosureService> _closures;
		private Mock<IAddressService> _addresses;
		private Mock<IGeoLocationProvider> _geo;
		private RouteRequest _sent;

		private static readonly string ValhallaRoute =
			"{\"distance\":5230.4,\"duration\":412.0,\"legs\":[{\"distance\":5230.4,\"duration\":412.0,\"steps\":[" +
			"{\"distance\":120.0,\"name\":\"Station Rd\",\"maneuver\":{\"type\":\"depart\",\"instruction\":\"Drive north on Station Rd.\"}}," +
			"{\"distance\":3.0,\"name\":\"\",\"maneuver\":{\"type\":\"turn\",\"modifier\":\"left\",\"instruction\":\"Turn left.\"}}," +
			"{\"distance\":5107.4,\"name\":\"Main St\",\"maneuver\":{\"type\":\"turn\",\"modifier\":\"right\",\"instruction\":\"Turn right onto Main St.\"}}," +
			"{\"distance\":0.0,\"name\":\"Main St\",\"maneuver\":{\"type\":\"arrive\",\"instruction\":\"You have arrived at your destination.\"}}]}]}";

		private static readonly string OsrmRoute =
			"{\"legs\":[{\"steps\":[{\"distance\":800.0,\"name\":\"Oak Ave\",\"maneuver\":{\"type\":\"depart\"}}," +
			"{\"distance\":0,\"name\":\"\",\"maneuver\":{\"type\":\"arrive\"}}]}]}";

		[SetUp]
		public void SetUp()
		{
			_sent = null;
			_routing = new Mock<IRoutingService>();
			_routing.Setup(r => r.GetRouteAsync(It.IsAny<RouteRequest>(), It.IsAny<CancellationToken>()))
				.Callback((RouteRequest request, CancellationToken _) => _sent = request)
				.ReturnsAsync(new RouteResult { Successful = true, Provider = RoutingProviderNames.Valhalla, Attribution = "© OpenStreetMap contributors",
					DistanceMeters = 5230.4, DurationSeconds = 412, NormalizedJson = ValhallaRoute });
			_closures = new Mock<IRoadClosureService>();
			_closures.Setup(c => c.GetRoutingClosuresAsync(DepartmentId, It.IsAny<UnitTravelModes>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<RoutingClosure> { new RoutingClosure() });
			_addresses = new Mock<IAddressService>();
			_geo = new Mock<IGeoLocationProvider>();
		}

		private CallPrintDirectionsService Service() => new CallPrintDirectionsService(_routing.Object, _closures.Object, _addresses.Object, _geo.Object);

		private static Call CallAt(string position) => new Call { CallId = 900, DepartmentId = DepartmentId, GeoLocationData = position };

		private static DepartmentGroup Station(string latitude = "41.60", string longitude = "-93.61", Address address = null) =>
			new DepartmentGroup { DepartmentGroupId = 7, DepartmentId = DepartmentId, Name = "Station 7", Latitude = latitude, Longitude = longitude, Address = address };

		private static Department In(string country) => new Department { DepartmentId = DepartmentId, Address = new Address { Country = country } };

		[Test]
		public async Task The_route_runs_from_the_station_to_the_call_with_steps_and_the_departments_closures()
		{
			var directions = await Service().GetStationDirectionsAsync(CallAt("41.58,-93.70"), Station(), In("United States"));

			directions.Should().NotBeNull();
			_sent.DepartmentId.Should().Be(DepartmentId);
			_sent.Steps.Should().BeTrue();
			_sent.Waypoints.Select(w => (w.Latitude, w.Longitude)).Should().Equal((41.60, -93.61), (41.58, -93.70));
			_sent.Closures.Should().HaveCount(1);
			_sent.Units.Should().Be(RoutingUnits.Imperial);
			directions.Metric.Should().BeFalse();
			directions.Attribution.Should().Be("© OpenStreetMap contributors");
		}

		[Test]
		public async Task A_station_with_no_position_is_located_from_its_address()
		{
			_geo.Setup(g => g.GetLatLonFromAddress(It.IsAny<string>())).ReturnsAsync("41.55,-93.50");

			await Service().GetStationDirectionsAsync(CallAt("41.58,-93.70"), Station(null, null, new Address { Address1 = "1 Station Rd", City = "Ames" }), In("US"));

			_sent.Waypoints[0].Latitude.Should().Be(41.55);
			_sent.Waypoints[0].Longitude.Should().Be(-93.50);
		}

		[Test]
		public async Task Kilometres_outside_the_countries_that_sign_miles()
		{
			var directions = await Service().GetStationDirectionsAsync(CallAt("50.85,4.35"), Station("50.80", "4.30"), In("Belgium"));

			directions.Metric.Should().BeTrue();
			_sent.Units.Should().Be(RoutingUnits.Metric);
		}

		[Test]
		public async Task The_departments_country_is_read_when_its_address_is_not_loaded()
		{
			_addresses.Setup(a => a.GetAddressByIdAsync(11)).ReturnsAsync(new Address { Country = "Germany" });

			var directions = await Service().GetStationDirectionsAsync(CallAt("52.52,13.40"), Station("52.50", "13.38"),
				new Department { DepartmentId = DepartmentId, AddressId = 11 });

			directions.Metric.Should().BeTrue();
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("not a position")]
		public async Task A_call_with_no_position_prints_no_directions(string position)
		{
			(await Service().GetStationDirectionsAsync(CallAt(position), Station(), In("US"))).Should().BeNull();
			_routing.Verify(r => r.GetRouteAsync(It.IsAny<RouteRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task An_encrypted_call_position_is_never_sent_to_a_routing_provider()
		{
			(await Service().GetStationDirectionsAsync(CallAt(ProtectedDataEnvelope.Prefix + "abc"), Station(), In("US"))).Should().BeNull();
			_routing.Verify(r => r.GetRouteAsync(It.IsAny<RouteRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_station_with_no_position_or_address_prints_no_directions()
		{
			(await Service().GetStationDirectionsAsync(CallAt("41.58,-93.70"), Station(null, null), In("US"))).Should().BeNull();
		}

		[Test]
		public async Task A_routing_failure_prints_without_directions_instead_of_failing_the_printout()
		{
			_routing.Setup(r => r.GetRouteAsync(It.IsAny<RouteRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("provider down"));
			_closures.Setup(c => c.GetRoutingClosuresAsync(It.IsAny<int>(), It.IsAny<UnitTravelModes>(), It.IsAny<DateTime>())).ThrowsAsync(new TimeoutException());

			(await Service().GetStationDirectionsAsync(CallAt("41.58,-93.70"), Station(), In("US"))).Should().BeNull();
		}

		[Test]
		public async Task A_slow_route_is_given_up_on_and_the_printout_goes_out_without_it()
		{
			_routing.Setup(r => r.GetRouteAsync(It.IsAny<RouteRequest>(), It.IsAny<CancellationToken>()))
				.Returns(async (RouteRequest _, CancellationToken token) =>
				{
					await Task.Delay(Timeout.Infinite, token);
					return null;
				});
			var service = Service();
			service.RouteTimeout = TimeSpan.FromMilliseconds(100);

			(await service.GetStationDirectionsAsync(CallAt("41.58,-93.70"), Station(), In("US"))).Should().BeNull();
		}

		[Test]
		public void The_providers_own_wording_is_printed_and_tiny_steps_are_dropped()
		{
			var directions = CallPrintDirectionsService.BuildDirections(new RouteResult
			{
				Successful = true, Provider = RoutingProviderNames.Valhalla, DistanceMeters = 5230.4, DurationSeconds = 412, NormalizedJson = ValhallaRoute
			}, metric: false);

			directions.Steps.Select(s => s.Instruction).Should().Equal("Drive north on Station Rd.", "Turn right onto Main St.", "You have arrived at your destination.");
			directions.Steps.Select(s => s.ManeuverType).Should().Equal("depart", "turn", "arrive");
		}

		[Test]
		public void A_provider_without_wording_prints_the_road_names()
		{
			var directions = CallPrintDirectionsService.BuildDirections(new RouteResult { Successful = true, Provider = RoutingProviderNames.Osrm, NormalizedJson = OsrmRoute }, true);

			directions.Steps.Should().HaveCount(2);
			directions.Steps[0].Instruction.Should().BeNull();
			directions.Steps[0].Name.Should().Be("Oak Ave");
			directions.Steps[1].Name.Should().BeNull("a blank road name is left out");
		}

		[Test]
		public void A_failed_route_or_a_straight_line_estimate_prints_no_directions()
		{
			CallPrintDirectionsService.BuildDirections(null, true).Should().BeNull();
			CallPrintDirectionsService.BuildDirections(new RouteResult { Successful = false }, true).Should().BeNull();
			CallPrintDirectionsService.BuildDirections(new RouteResult { Successful = true, Provider = RoutingProviderNames.Estimate, DistanceMeters = 4000 }, true).Should().BeNull();
		}

		[Test]
		public void A_route_without_steps_still_prints_its_totals()
		{
			var directions = CallPrintDirectionsService.BuildDirections(new RouteResult { Successful = true, Provider = RoutingProviderNames.Google, DistanceMeters = 1609.344, DurationSeconds = 90 }, false);

			directions.Steps.Should().BeEmpty();
			CallPrintDirectionsService.FormatDistance(directions.DistanceMeters, false).Should().Be(1.0.ToString("0.0"));
			CallPrintDirectionsService.FormatMinutes(directions.DurationSeconds).Should().Be(2);
		}

		[Test]
		public void A_very_long_route_lists_at_most_the_step_limit()
		{
			var steps = string.Join(",", Enumerable.Range(0, 400).Select(i => "{\"distance\":100,\"name\":\"Road " + i + "\",\"maneuver\":{\"type\":\"turn\"}}"));
			var json = "{\"legs\":[{\"steps\":[" + steps + "]}]}";

			CallPrintDirectionsService.BuildDirections(new RouteResult { Successful = true, Provider = RoutingProviderNames.Osrm, NormalizedJson = json }, true)
				.Steps.Should().HaveCount(CallPrintDirectionsService.MaximumSteps);
		}

		[TestCase("United States", false)]
		[TestCase("USA", false)]
		[TestCase(" us ", false)]
		[TestCase("United Kingdom", false)]
		[TestCase("Liberia", false)]
		[TestCase("", false)]
		[TestCase(null, false)]
		[TestCase("Canada", true)]
		[TestCase("Germany", true)]
		[TestCase("Australia", true)]
		public void Countries_that_sign_roads_in_miles_print_miles(string country, bool kilometres)
		{
			CallPrintDirectionsService.UsesKilometres(country).Should().Be(kilometres);
		}

		[Test]
		public void Short_distances_never_print_as_zero_and_durations_are_at_least_a_minute()
		{
			CallPrintDirectionsService.FormatDistance(3, true).Should().Be(0.1.ToString("0.0"));
			CallPrintDirectionsService.FormatDistance(2480, true).Should().Be(2.5.ToString("0.0"));
			CallPrintDirectionsService.FormatMinutes(5).Should().Be(1);
			CallPrintDirectionsService.FormatMinutes(412).Should().Be(7);
		}
	}
}
