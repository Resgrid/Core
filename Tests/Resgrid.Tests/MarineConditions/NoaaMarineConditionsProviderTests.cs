using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Providers.Weather;
using Resgrid.Tests.Security.Live;

namespace Resgrid.Tests.MarineConditions
{
	/// <summary>Lifeguard use case G5: the NOAA parsers (NDBC realtime files, CO-OPS JSON, the NWS surf zone forecast text) and the fetch rules.</summary>
	[TestFixture, NonParallelizable]
	public class NoaaMarineConditionsProviderTests
	{
		private const string Ndbc =
			"#YY  MM DD hh mm WDIR WSPD GST  WVHT   DPD   APD MWD   PRES  ATMP  WTMP  DEWP  VIS PTDY  TIDE\n" +
			"#yr  mo dy hr mn degT m/s  m/s     m   sec   sec degT   hPa  degC  degC  degC  nmi  hPa    ft\n" +
			"2026 12 03 14 20 230  2.0  3.0    MM    MM   7.1  MM 1014.0  19.2  22.1  13.8   MM   MM    MM\n" +
			"2026 12 03 14 10 200  2.5  3.5   1.6    11   7.1 264 1014.0  19.1  22.0  13.5   MM   MM    MM\n" +
			"2026 12 03 14 00 230   MM   MM    MM    MM    MM  MM 1013.7  19.0    MM  13.5   MM +1.0    MM\n" +
			"2026 12 03 10 00 180  9.0 11.0   3.0    15   9.0 280 1013.0  15.0  18.0  12.0   MM   MM    MM\n";

		private const string Lox =
			"\n000\nFZUS56 KLOX 031005\nSRFLOX\n\nSurf Zone Forecast\nNational Weather Service Los Angeles/Oxnard\n205 AM PST Thu Dec 3 2026\n\n" +
			"CAZ362-364-040000-\nMalibu Coast-\nLos Angeles County Beaches-\n205 AM PST Thu Dec 3 2026\n\n...HIGH RIP CURRENT RISK...\n\n" +
			".TODAY...\nRip Current Risk*.............High.\nSurf Height...................3 to 5 feet.\nThunderstorm Potential........None expected.\n" +
			"Water Temperature.............70 to 72 degrees.\nAstronomical Tides............High 5.4 feet (MLLW) 05:15 AM PST.\n" +
			"                              Low 0.9 feet (MLLW) 12:00 Noon PST.\nRemarks.......................West swell.\n\n" +
			".FRIDAY...\nRip Current Risk*.............Moderate.\nSurf Height...................2 to 4 feet.\n\n\n&&\n\nRip Current Risks:\n" +
			"* Low Risk - Life threatening rip currents are unlikely but still could occur.\n\n$$\n\n\n" +
			"CAZ354-040000-\nVentura County Beaches-\n205 AM PST Thu Dec 3 2026\n\n.TODAY...\nRip Current Risk*.............Low.\nSurf Height...................1 to 2 feet.\n\n&&\n\n$$\n";

		private const string Mlb =
			"FLZ141-347-447-032100-\nCoastal Volusia-Mainland Northern Brevard-\nNorthern Brevard Barrier Islands-\n" +
			"Including the beaches of Ormond Beach, Daytona Beach, \nNew Smyrna Beach, and Canaveral National Seashore\n300 AM EST Thu Dec 3 2026\n\n" +
			".TODAY...\nRip Current Risk*...........Moderate. \nUV Index**..................Moderate. \n" +
			"Weather.....................Mostly cloudy until 1 PM, then partly \n                            sunny. Areas of dense fog. \n" +
			"Tides...\n   Daytona Beach............Low 0.6 feet (MLLW) 09:32 AM EST.\n                            High 3.8 feet (MLLW) 03:31 PM EST.\n" +
			"Sunrise.....................7:02 AM. \n\n$$\n";

		[SetUp]
		public void SetUp() => NoaaMarineConditionsProvider.ResetBackoff();

		[Test]
		public void An_ndbc_file_gives_the_newest_value_of_each_measurement_within_three_hours()
		{
			var observation = NoaaMarineConditionsProvider.ParseNdbcRealtime(Ndbc, "46025");

			observation.Found.Should().BeTrue();
			observation.ObservedOnUtc.Should().Be(new DateTime(2026, 12, 3, 14, 20, 0, DateTimeKind.Utc));
			observation.ObservedOnUtc.Value.Kind.Should().Be(DateTimeKind.Utc);
			observation.WaterTemperatureC.Should().Be(22.1m);
			observation.AirTemperatureC.Should().Be(19.2m);
			observation.WindSpeedMs.Should().Be(2.0m);
			observation.WindDirectionDegrees.Should().Be(230);
			observation.WaveHeightM.Should().Be(1.6m, "the newest row has no waves (MM), the 14:10 row does");
			observation.WavesObservedOnUtc.Should().Be(new DateTime(2026, 12, 3, 14, 10, 0, DateTimeKind.Utc));
			observation.DominantWavePeriodS.Should().Be(11m);
			observation.WaveDirectionDegrees.Should().Be(264);
		}

		[Test]
		public void An_ndbc_measurement_older_than_three_hours_is_not_used()
		{
			var text = Ndbc.Split('\n').Take(2).Concat(new[] { "2026 12 03 14 20 230  2.0  3.0    MM    MM   7.1  MM 1014.0  19.2    MM  13.8   MM   MM    MM",
				"2026 12 03 10 00 180  9.0 11.0   3.0    15   9.0 280 1013.0  15.0  18.0  12.0   MM   MM    MM" });
			var observation = NoaaMarineConditionsProvider.ParseNdbcRealtime(string.Join("\n", text), "46025");

			observation.WaterTemperatureC.Should().BeNull();
			observation.WaveHeightM.Should().BeNull();
			observation.WindSpeedMs.Should().Be(2.0m);
		}

		[Test]
		public void An_empty_or_malformed_ndbc_file_gives_no_readings()
		{
			NoaaMarineConditionsProvider.ParseNdbcRealtime("", "46025").ObservedOnUtc.Should().BeNull();
			NoaaMarineConditionsProvider.ParseNdbcRealtime("<html>Not Found</html>", "46025").WaterTemperatureC.Should().BeNull();
			NoaaMarineConditionsProvider.ParseNdbcRealtime("#YY MM DD hh mm WTMP\n2026 13 40 99 99 20.0\n", "46025").ObservedOnUtc.Should().BeNull();
		}

		[Test]
		public void Coops_predictions_and_water_temperature_parse_in_utc_and_an_error_answer_is_not_found()
		{
			var predictions = NoaaMarineConditionsProvider.ParseCoopsPredictions(
				"{ \"predictions\" : [{\"t\":\"2026-12-03 13:17\", \"v\":\"1.634\", \"type\":\"H\"},{\"t\":\"2026-12-03 06:34\", \"v\":\"0.316\", \"type\":\"L\"},{\"t\":\"bad\", \"v\":\"1\", \"type\":\"H\"}]}", "9410840");
			predictions.Found.Should().BeTrue();
			predictions.Events.Should().HaveCount(2);
			predictions.Events[0].Should().BeEquivalentTo(new MarineTideEvent { TimeUtc = new DateTime(2026, 12, 3, 6, 34, 0, DateTimeKind.Utc), HeightM = 0.32m, High = false });
			predictions.Events[1].High.Should().BeTrue();
			predictions.Events[1].TimeUtc.Kind.Should().Be(DateTimeKind.Utc);

			NoaaMarineConditionsProvider.ParseCoopsPredictions("{\"error\": {\"message\":\" The station is not a valid station.\"}}", "1234567").Found.Should().BeFalse();

			var water = NoaaMarineConditionsProvider.ParseCoopsWaterTemperature(
				"{\"metadata\":{\"id\":\"9410840\"},\"data\":[{\"t\":\"2026-12-03 14:48\", \"v\":\"21.2\", \"f\":\"0,0,0\"}]}", "9410840");
			water.Found.Should().BeTrue();
			water.TemperatureC.Should().Be(21.2m);
			water.ObservedOnUtc.Should().Be(new DateTime(2026, 12, 3, 14, 48, 0, DateTimeKind.Utc));
			NoaaMarineConditionsProvider.ParseCoopsWaterTemperature("{\"error\": {\"message\":\"No data was found.\"}}", "9410840").Found.Should().BeFalse();
		}

		[Test]
		public void A_surf_zone_forecast_splits_into_segments_with_headline_periods_and_lines()
		{
			var product = NoaaMarineConditionsProvider.ParseSurfZoneForecast(Lox, "LOX", new DateTime(2026, 12, 3, 10, 5, 0, DateTimeKind.Utc));

			product.Found.Should().BeTrue();
			product.Segments.Should().HaveCount(2);
			var la = product.ForZone("CAZ364");
			la.Should().NotBeNull();
			la.Zones.Should().Equal("CAZ362", "CAZ364");
			la.AreaName.Should().Be("Malibu Coast, Los Angeles County Beaches");
			la.Headline.Should().Be("HIGH RIP CURRENT RISK");
			la.Periods.Select(p => p.Name).Should().Equal("TODAY", "FRIDAY");
			var today = la.Periods[0];
			today.RipCurrentRisk.Should().Be(MarineRipCurrentRisk.High);
			today.Value("Surf Height").Should().Be("3 to 5 feet");
			today.Value("Astronomical Tides").Should().Be("High 5.4 feet (MLLW) 05:15 AM PST\nLow 0.9 feet (MLLW) 12:00 Noon PST");
			today.Items.Select(i => i.Label).Should().NotContain(l => l.Contains("Rip Current Risks"), "the footnotes after && are dropped");
			la.Periods[1].RipCurrentRisk.Should().Be(MarineRipCurrentRisk.Moderate);

			product.ForZone("caz354").Periods[0].RipCurrentRisk.Should().Be(MarineRipCurrentRisk.Low);
			product.ForZone("CAZ999").Should().BeNull();
		}

		[Test]
		public void Wrapped_values_sub_labels_and_double_asterisk_labels_are_kept_readable()
		{
			var product = NoaaMarineConditionsProvider.ParseSurfZoneForecast(Mlb, "MLB", null);
			var segment = product.ForZone("FLZ447");

			segment.AreaName.Should().Be("Coastal Volusia, Mainland Northern Brevard, Northern Brevard Barrier Islands");
			var today = segment.Periods.Single();
			today.RipCurrentRisk.Should().Be(MarineRipCurrentRisk.Moderate);
			today.Value("UV Index").Should().Be("Moderate");
			today.Value("Weather").Should().Be("Mostly cloudy until 1 PM, then partly sunny. Areas of dense fog");
			today.Value("Tides").Should().Be("Daytona Beach: Low 0.6 feet (MLLW) 09:32 AM EST\nHigh 3.8 feet (MLLW) 03:31 PM EST");
			today.Value("Sunrise").Should().Be("7:02 AM");
		}

		[TestCase("CAZ040>043-087-CAC037-040000-", new[] { "CAZ040", "CAZ041", "CAZ042", "CAZ043", "CAZ087", "CAC037" })]
		[TestCase("FLZ141-347-447-032100-", new[] { "FLZ141", "FLZ347", "FLZ447" })]
		[TestCase("CAZ354-040000-", new[] { "CAZ354" })]
		[TestCase("", new string[0])]
		public void Ugc_strings_expand_to_their_zones(string ugc, string[] zones) =>
			NoaaMarineConditionsProvider.ExpandUgc(ugc).Should().Equal(zones);

		[TestCase(null, null)]
		[TestCase("High.", "high")]
		[TestCase(" Moderate. ", "moderate")]
		[TestCase("Low", "low")]
		[TestCase("Not expected", null)]
		public void Rip_current_risk_words_are_recognized(string value, string risk) => MarineRipCurrentRisk.Parse(value).Should().Be(risk);

		[Test]
		public void Station_lists_keep_reporting_stations_with_accepted_ids()
		{
			var buoys = NoaaMarineConditionsProvider.ParseNdbcStations(
				"<?xml version=\"1.0\"?><stations><station id=\"46025\" lat=\"33.765\" lon=\"-119.077\" name=\"Santa Monica Basin\" type=\"buoy\" met=\"y\"/>" +
				"<station id=\"13001\" lat=\"12\" lon=\"-23\" name=\"NE Extension\" type=\"buoy\" met=\"n\"/>" +
				"<station id=\"21413\" lat=\"30\" lon=\"152\" name=\"Tsunami\" type=\"dart\" met=\"y\"/>" +
				"<station id=\"smkf1\" lat=\"24.63\" lon=\"-81.11\" name=\"Sombrero Key\" type=\"fixed\" met=\"y\"/>" +
				"<station id=\"TOOLONG1\" lat=\"1\" lon=\"1\" name=\"x\" type=\"fixed\" met=\"y\"/></stations>");
			buoys.Select(b => b.Id).Should().Equal("46025", "SMKF1");
			buoys[0].Latitude.Should().BeApproximately(33.765, 0.0001);

			var tides = NoaaMarineConditionsProvider.ParseCoopsStations(
				"{\"count\":2,\"stations\":[{\"state\":\"CA\",\"id\":\"9410840\",\"name\":\"Santa Monica\",\"lat\":34.0083,\"lng\":-118.5},{\"id\":\"TWC0405\",\"name\":\"x\",\"lat\":1,\"lng\":1}]}");
			tides.Should().ContainSingle().Which.Name.Should().Be("Santa Monica, CA");
		}

		[Test]
		public void Cached_marine_types_round_trip_through_the_cache_serializer_with_utc_times()
		{
			var observation = NoaaMarineConditionsProvider.ParseNdbcRealtime(Ndbc, "46025");
			var copy = ObjectSerialization.Deserialize<MarineBuoyObservation>(ObjectSerialization.Serialize(observation));
			copy.Should().BeEquivalentTo(observation);
			copy.ObservedOnUtc.Value.Kind.Should().Be(DateTimeKind.Utc);

			var product = NoaaMarineConditionsProvider.ParseSurfZoneForecast(Lox, "LOX", new DateTime(2026, 12, 3, 10, 5, 0, DateTimeKind.Utc));
			var productCopy = ObjectSerialization.Deserialize<MarineSurfForecastProduct>(ObjectSerialization.Serialize(product));
			productCopy.Should().BeEquivalentTo(product);
			productCopy.IssuedOnUtc.Value.Kind.Should().Be(DateTimeKind.Utc);

			var tides = new MarineTidePredictions { StationId = "9410840", Found = true, Events = { new MarineTideEvent { TimeUtc = new DateTime(2026, 12, 3, 6, 34, 0, DateTimeKind.Utc), HeightM = 0m, High = false } } };
			var tidesCopy = ObjectSerialization.Deserialize<MarineTidePredictions>(ObjectSerialization.Serialize(tides));
			tidesCopy.Should().BeEquivalentTo(tides);
			tidesCopy.Events[0].TimeUtc.Kind.Should().Be(DateTimeKind.Utc);

			ObjectSerialization.Deserialize<MarineWaterTemperature>(ObjectSerialization.Serialize(new MarineWaterTemperature { StationId = "9410840", Found = true, TemperatureC = 21.2m }))
				.TemperatureC.Should().Be(21.2m);
			ObjectSerialization.Deserialize<MarineStationList>(ObjectSerialization.Serialize(new MarineStationList { Stations = { new MarineStation { Id = "46025", Name = "x", Latitude = 1.5, Longitude = -2.5 } } }))
				.Stations.Single().Longitude.Should().Be(-2.5);
			ObjectSerialization.Deserialize<MarineForecastOffice>(ObjectSerialization.Serialize(new MarineForecastOffice { Office = "LOX" })).Office.Should().Be("LOX");
		}

		private sealed class StubHandler : HttpMessageHandler
		{
			public readonly List<string> Requests = new List<string>();
			public Func<HttpRequestMessage, HttpResponseMessage> Answer;

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Requests.Add(request.RequestUri.ToString());
				return Task.FromResult(Answer(request));
			}
		}

		private static (NoaaMarineConditionsProvider Provider, StubHandler Handler) Create(DateTime now)
		{
			var handler = new StubHandler();
			var clock = new Moq.Mock<TimeProvider>();
			clock.Setup(c => c.GetUtcNow()).Returns(new DateTimeOffset(now));
			return (new NoaaMarineConditionsProvider(new HttpClient(handler), new InMemoryCacheProvider(), clock.Object), handler);
		}

		private static HttpResponseMessage Text(string body, HttpStatusCode status = HttpStatusCode.OK) => new HttpResponseMessage(status) { Content = new StringContent(body) };

		[Test]
		public async Task A_buoy_noaa_does_not_have_is_not_found_and_a_bad_id_never_reaches_a_url()
		{
			var (provider, handler) = Create(new DateTime(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc));
			handler.Answer = _ => Text("<html>404</html>", HttpStatusCode.NotFound);

			(await provider.GetBuoyObservationAsync("99999")).Found.Should().BeFalse();
			handler.Requests.Should().Equal("https://www.ndbc.noaa.gov/data/realtime2/99999.txt");

			Func<Task> bad = () => provider.GetBuoyObservationAsync("../x");
			await bad.Should().ThrowAsync<ArgumentException>();
			Func<Task> badTide = () => provider.GetTidePredictionsAsync("12345678");
			await badTide.Should().ThrowAsync<ArgumentException>();
			Func<Task> badOffice = () => provider.GetSurfForecastAsync("L0X");
			await badOffice.Should().ThrowAsync<ArgumentException>();
			handler.Requests.Should().HaveCount(1);
		}

		[Test]
		public async Task Tide_predictions_are_asked_from_the_start_of_yesterday_in_utc_metres()
		{
			var (provider, handler) = Create(new DateTime(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc));
			handler.Answer = _ => Text("{\"predictions\":[{\"t\":\"2026-12-03 13:17\",\"v\":\"1.634\",\"type\":\"H\"}]}");

			var tides = await provider.GetTidePredictionsAsync("9410840");

			tides.Events.Should().ContainSingle();
			handler.Requests.Single().Should().Contain("station=9410840").And.Contain("begin_date=20261202").And.Contain("range=96")
				.And.Contain("time_zone=gmt").And.Contain("units=metric").And.Contain("interval=hilo").And.Contain("datum=MLLW");
		}

		[Test]
		public async Task A_surf_zone_forecast_comes_from_the_newest_product_and_none_or_an_old_one_is_not_found()
		{
			var now = new DateTime(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc);
			var (provider, handler) = Create(now);
			handler.Answer = request => request.RequestUri.AbsolutePath.EndsWith("/locations/LOX")
				? Text("{\"@graph\":[{\"id\":\"old\",\"issuanceTime\":\"2026-12-02T21:42:00+00:00\"},{\"id\":\"new\",\"issuanceTime\":\"2026-12-03T10:05:00+00:00\"}]}")
				: request.RequestUri.AbsolutePath.EndsWith("/products/new") ? Text("{\"productText\":" + Newtonsoft.Json.JsonConvert.SerializeObject(Lox) + "}")
				: request.RequestUri.AbsolutePath.EndsWith("/locations/OKX") ? Text("{\"@graph\":[]}")
				: request.RequestUri.AbsolutePath.EndsWith("/locations/MHX") ? Text("{\"@graph\":[{\"id\":\"stale\",\"issuanceTime\":\"2026-11-30T10:00:00+00:00\"}]}")
				: Text("{}", HttpStatusCode.InternalServerError);

			var lox = await provider.GetSurfForecastAsync("lox");
			lox.Found.Should().BeTrue();
			lox.IssuedOnUtc.Should().Be(new DateTime(2026, 12, 3, 10, 5, 0, DateTimeKind.Utc));
			lox.ForZone("CAZ364").Should().NotBeNull();
			handler.Requests.Should().Contain("https://api.weather.gov/products/new").And.NotContain("https://api.weather.gov/products/old");

			(await provider.GetSurfForecastAsync("OKX")).Found.Should().BeFalse("the office has no surf zone forecast out");
			(await provider.GetSurfForecastAsync("MHX")).Found.Should().BeFalse("the newest one is more than 36 hours old");
			handler.Requests.Should().NotContain("https://api.weather.gov/products/stale");
		}

		[Test]
		public async Task A_failed_request_starts_a_short_back_off_for_that_noaa_service_only()
		{
			var (provider, handler) = Create(new DateTime(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc));
			handler.Answer = request => request.RequestUri.Host == "api.weather.gov"
				? Text("{}", HttpStatusCode.InternalServerError)
				: Text(Ndbc);

			Func<Task> first = () => provider.GetSurfForecastAsync("LOX");
			await first.Should().ThrowAsync<HttpRequestException>();
			Func<Task> second = () => provider.GetSurfForecastAsync("LOX");
			await second.Should().ThrowAsync<HttpRequestException>();
			handler.Requests.Count(r => r.Contains("api.weather.gov")).Should().Be(1, "the second call is refused during the back-off");

			(await provider.GetBuoyObservationAsync("46025")).WaterTemperatureC.Should().Be(22.1m, "NDBC is not in the NWS back-off");
		}
	}
}
