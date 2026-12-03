using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Tests.Security.Live;

namespace Resgrid.Tests.MarineConditions
{
	/// <summary>
	/// Lifeguard use case G5: the marine conditions service. Saving each station's NOAA sources (validated before any write), building a
	/// station's conditions with every source failing on its own, the record prefill, nearest-station suggestions and the menu rule.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class MarineConditionsServiceTests
	{
		private const int DepartmentId = 7;
		private const int NorthBeach = 11;
		private const int SouthBeach = 12;
		private const int Pool = 13;
		private const int OtherDepartmentStation = 99;

		private sealed class Harness
		{
			public readonly List<MarineConditionSource> Sources = new List<MarineConditionSource>();
			public readonly List<string> Writes = new List<string>();
			public readonly Mock<IMarineConditionsProvider> Provider = new Mock<IMarineConditionsProvider>();
			public readonly InMemoryCacheProvider Cache = new InMemoryCacheProvider();
			public readonly List<DepartmentGroup> Stations;
			public DepartmentOperatingProfile Profile;
			public DateTime Now = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc);
			public readonly MarineConditionsService Service;

			public Harness()
			{
				Stations = new List<DepartmentGroup>
				{
					new DepartmentGroup { DepartmentGroupId = NorthBeach, DepartmentId = DepartmentId, Name = "North Beach", Type = 2, Latitude = "34.0259", Longitude = "-118.7798" },
					new DepartmentGroup { DepartmentGroupId = SouthBeach, DepartmentId = DepartmentId, Name = "South Beach", Type = 2, Latitude = "33.8847", Longitude = "-118.4109" },
					new DepartmentGroup { DepartmentGroupId = Pool, DepartmentId = DepartmentId, Name = "City Pool", Type = 2 },
					new DepartmentGroup { DepartmentGroupId = OtherDepartmentStation, DepartmentId = 8, Name = "Elsewhere", Type = 2 }
				};

				var repository = new Mock<IMarineConditionSourcesRepository>();
				repository.Setup(r => r.GetForDepartmentAsync(It.IsAny<int>())).ReturnsAsync((int d) => Sources.Where(s => s.DepartmentId == d).OrderBy(s => s.DepartmentGroupId).ToList());
				repository.Setup(r => r.InsertAsync(It.IsAny<MarineConditionSource>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((MarineConditionSource s, CancellationToken _, bool __) => { s.MarineConditionSourceId = Sources.Count + 1; Sources.Add(s); Writes.Add("insert " + s.DepartmentGroupId); return s; });
				repository.Setup(r => r.UpdateAsync(It.IsAny<MarineConditionSource>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((MarineConditionSource s, CancellationToken _, bool __) => { Writes.Add("update " + s.DepartmentGroupId); return s; });
				repository.Setup(r => r.DeleteAsync(It.IsAny<MarineConditionSource>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((MarineConditionSource s, CancellationToken _) => { Sources.Remove(s); Writes.Add("delete " + s.DepartmentGroupId); return true; });

				var groups = new Mock<IDepartmentGroupsService>();
				// The department's own stations only would be the real answer; the stray one proves the service filters by department too.
				groups.Setup(g => g.GetAllStationGroupsForDepartmentAsync(It.IsAny<int>())).ReturnsAsync(() => Stations.ToList());

				var settings = new Mock<IDepartmentSettingsService>();
				settings.Setup(s => s.GetOperatingProfileAsync(DepartmentId)).ReturnsAsync(() => Profile);

				var clock = new Mock<TimeProvider>();
				clock.Setup(c => c.GetUtcNow()).Returns(() => new DateTimeOffset(Now));

				Service = new MarineConditionsService(repository.Object, Provider.Object, groups.Object, settings.Object, Cache, clock.Object);
			}

			public MarineConditionSource Add(int groupId, string buoy = null, string tide = null, string office = null, string zone = null)
			{
				var source = new MarineConditionSource
				{
					MarineConditionSourceId = Sources.Count + 1, DepartmentId = DepartmentId, DepartmentGroupId = groupId,
					BuoyStationId = buoy, TideStationId = tide, SurfForecastOffice = office, SurfZoneId = zone
				};
				Sources.Add(source);
				return source;
			}

			public void Buoy(string id, DateTime? observed, decimal? water = 21.5m, decimal? air = 18.2m, decimal? wind = 4.1m) =>
				Provider.Setup(p => p.GetBuoyObservationAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new MarineBuoyObservation
				{
					StationId = id, Found = true, ObservedOnUtc = observed, WaterTemperatureC = water, AirTemperatureC = air, WindSpeedMs = wind, WaveHeightM = 1.2m, DominantWavePeriodS = 11m
				});

			public void Tides(string id) =>
				Provider.Setup(p => p.GetTidePredictionsAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new MarineTidePredictions
				{
					StationId = id, Found = true,
					Events = Enumerable.Range(-2, 8).Select(i => new MarineTideEvent { TimeUtc = Now.AddHours(i * 6 + 1), HeightM = i % 2 == 0 ? 1.5m : 0.2m, High = i % 2 == 0 }).ToList()
				});

			public void Surf(string office, params MarineSurfSegment[] segments) =>
				Provider.Setup(p => p.GetSurfForecastAsync(office, It.IsAny<CancellationToken>())).ReturnsAsync(new MarineSurfForecastProduct
				{
					Office = office, Found = true, IssuedOnUtc = Now.AddHours(-4), Segments = segments.ToList()
				});
		}

		private static MarineSurfSegment Segment(string zone, string risk) => new MarineSurfSegment
		{
			Zones = new List<string> { zone },
			AreaName = "Los Angeles County Beaches",
			Periods = new List<MarineSurfPeriod> { new MarineSurfPeriod { Name = "TODAY", Items = new List<MarineSurfItem> { new MarineSurfItem { Label = "Rip Current Risk", Value = risk } } } }
		};

		private static string Code(Func<Task> act)
		{
			try { act().GetAwaiter().GetResult(); return null; }
			catch (MarineConditionsException ex) { return ex.Code; }
		}

		#region Sources

		[TestCase("../x", null, null, null, "buoy")]
		[TestCase("4602", null, null, null, "buoy")]
		[TestCase(null, "941084", null, null, "tide")]
		[TestCase(null, null, "L0X", "CAZ364", "office")]
		[TestCase(null, null, "LOX", "CA364", "zone")]
		[TestCase(null, null, "LOX", null, "surf")]
		[TestCase(null, null, null, "CAZ364", "surf")]
		public void A_refused_row_names_its_problem_and_nothing_is_written(string buoy, string tide, string office, string zone, string code)
		{
			var h = new Harness();
			var rows = new List<MarineSourceInput>
			{
				new MarineSourceInput { DepartmentGroupId = NorthBeach, BuoyStationId = "46025" },
				new MarineSourceInput { DepartmentGroupId = SouthBeach, BuoyStationId = buoy, TideStationId = tide, SurfForecastOffice = office, SurfZoneId = zone }
			};

			Code(() => h.Service.SaveSourcesAsync(DepartmentId, "admin", rows)).Should().Be(code);
			h.Writes.Should().BeEmpty("the valid first row is not saved when a later row is refused");
		}

		[Test]
		public void Another_departments_station_is_refused()
		{
			var h = new Harness();
			Code(() => h.Service.SaveSourcesAsync(DepartmentId, "admin", new[] { new MarineSourceInput { DepartmentGroupId = OtherDepartmentStation, BuoyStationId = "46025" } }))
				.Should().Be("unknown-station");
			Code(() => h.Service.SaveSourcesAsync(DepartmentId, "admin", new[] { new MarineSourceInput { DepartmentGroupId = 12345, BuoyStationId = "46025" } }))
				.Should().Be("unknown-station");
			h.Writes.Should().BeEmpty();
		}

		[Test]
		public async Task Saving_inserts_updates_deletes_blank_rows_skips_unchanged_ones_and_clears_the_menu_answer()
		{
			var h = new Harness();
			var north = h.Add(NorthBeach, buoy: "46025");
			h.Add(Pool, tide: "9410840");
			await h.Cache.SetStringAsync("MarineSourcesAny:" + DepartmentId, "0", TimeSpan.FromDays(1));

			await h.Service.SaveSourcesAsync(DepartmentId, "admin", new[]
			{
				new MarineSourceInput { DepartmentGroupId = NorthBeach, BuoyStationId = " 46025 ", TideStationId = "9410840", SurfForecastOffice = "lox", SurfZoneId = "caz364" },
				new MarineSourceInput { DepartmentGroupId = SouthBeach, BuoyStationId = "46221" },
				new MarineSourceInput { DepartmentGroupId = Pool, BuoyStationId = " ", TideStationId = "" }
			});

			h.Writes.Should().Equal("update " + NorthBeach, "insert " + SouthBeach, "delete " + Pool);
			north.TideStationId.Should().Be("9410840");
			north.SurfForecastOffice.Should().Be("LOX");
			north.SurfZoneId.Should().Be("CAZ364");
			north.UpdatedByUserId.Should().Be("admin");
			north.UpdatedOn.Should().Be(h.Now);
			h.Sources.Single(s => s.DepartmentGroupId == SouthBeach).DepartmentId.Should().Be(DepartmentId);
			(await h.Cache.GetStringAsync("MarineSourcesAny:" + DepartmentId)).Should().BeNull("the menu answer is worked out again after a save");

			h.Writes.Clear();
			await h.Service.SaveSourcesAsync(DepartmentId, "admin", new[] { new MarineSourceInput { DepartmentGroupId = NorthBeach, BuoyStationId = "46025", TideStationId = "9410840", SurfForecastOffice = "LOX", SurfZoneId = "CAZ364" } });
			h.Writes.Should().BeEmpty("an unchanged row is not written");
		}

		[Test]
		public async Task The_sources_screen_lists_the_departments_stations_by_name_with_their_sources()
		{
			var h = new Harness();
			h.Add(SouthBeach, buoy: "46221");

			var rows = await h.Service.GetSourceSetupAsync(DepartmentId);

			rows.Select(r => r.Name).Should().Equal("City Pool", "North Beach", "South Beach");
			rows.Single(r => r.DepartmentGroupId == SouthBeach).Source.BuoyStationId.Should().Be("46221");
			rows.Single(r => r.DepartmentGroupId == NorthBeach).Source.Should().BeNull();
			rows.Single(r => r.DepartmentGroupId == Pool).HasLocation.Should().BeFalse();
			rows.Single(r => r.DepartmentGroupId == NorthBeach).HasLocation.Should().BeTrue();
		}

		#endregion

		#region Conditions

		[Test]
		public async Task A_station_with_every_source_gets_readings_tides_and_the_rip_current_risk()
		{
			var h = new Harness();
			h.Add(NorthBeach, "46025", "9410840", "LOX", "CAZ364");
			h.Buoy("46025", h.Now.AddMinutes(-30));
			h.Tides("9410840");
			h.Surf("LOX", Segment("CAZ362", "Low"), Segment("CAZ364", "High"));

			var north = (await h.Service.GetConditionsAsync(DepartmentId)).Single();

			north.Name.Should().Be("North Beach");
			north.Problems.Should().BeEmpty();
			north.WaterTemperatureC.Should().Be(21.5m);
			north.WaterTemperatureSource.Should().Be(MarineSourceKinds.Buoy);
			north.Buoy.WaveHeightM.Should().Be(1.2m);
			north.PreviousTide.TimeUtc.Should().Be(h.Now.AddHours(-5));
			north.NextTides.Should().HaveCount(MarineConditionsService.MaxNextTides);
			north.NextTides.Should().OnlyContain(t => t.TimeUtc > h.Now);
			north.Surf.Zones.Should().Equal("CAZ364");
			north.SurfIssuedOnUtc.Should().Be(h.Now.AddHours(-4));
			north.RipCurrentRisk.Should().Be(MarineRipCurrentRisk.High);
			h.Provider.Verify(p => p.GetWaterTemperatureAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never(), "the buoy gave a water temperature");
		}

		[Test]
		public async Task Each_source_fails_on_its_own_with_a_problem_code()
		{
			var h = new Harness();
			h.Add(NorthBeach, "46025", "9410840", "LOX", "CAZ364");
			h.Add(SouthBeach, "46221", "9410660", "SGX", "CAZ552");
			h.Add(Pool, buoy: "46222", office: "MTR", zone: "CAZ529");
			h.Provider.Setup(p => p.GetBuoyObservationAsync("46025", It.IsAny<CancellationToken>())).ReturnsAsync(new MarineBuoyObservation { StationId = "46025", Found = false });
			h.Provider.Setup(p => p.GetTidePredictionsAsync("9410840", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
			h.Provider.Setup(p => p.GetSurfForecastAsync("LOX", It.IsAny<CancellationToken>())).ReturnsAsync(new MarineSurfForecastProduct { Office = "LOX", Found = false });
			h.Buoy("46221", h.Now.AddHours(-7));
			h.Provider.Setup(p => p.GetTidePredictionsAsync("9410660", It.IsAny<CancellationToken>())).ReturnsAsync(new MarineTidePredictions { StationId = "9410660", Found = false });
			h.Surf("SGX", Segment("CAZ043", "Low"));
			h.Provider.Setup(p => p.GetBuoyObservationAsync("46222", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
			h.Provider.Setup(p => p.GetSurfForecastAsync("MTR", It.IsAny<CancellationToken>())).ThrowsAsync(new TaskCanceledException("timeout"));

			var all = await h.Service.GetConditionsAsync(DepartmentId);

			all.Select(l => l.Name).Should().Equal("City Pool", "North Beach", "South Beach");
			var north = all.Single(l => l.DepartmentGroupId == NorthBeach);
			north.Problem(MarineSourceKinds.Buoy).Should().Be(MarineProblemCodes.NotFound);
			north.Problem(MarineSourceKinds.Tides).Should().Be(MarineProblemCodes.Unavailable);
			north.Problem(MarineSourceKinds.Surf).Should().Be(MarineProblemCodes.NoneIssued);
			var south = all.Single(l => l.DepartmentGroupId == SouthBeach);
			south.Problem(MarineSourceKinds.Buoy).Should().Be(MarineProblemCodes.Stale);
			south.Buoy.Should().BeNull("a reading older than six hours is not shown");
			south.Problem(MarineSourceKinds.Tides).Should().Be(MarineProblemCodes.NotFound);
			south.Problem(MarineSourceKinds.Surf).Should().Be(MarineProblemCodes.ZoneNotInForecast);
			var pool = all.Single(l => l.DepartmentGroupId == Pool);
			pool.Problem(MarineSourceKinds.Buoy).Should().Be(MarineProblemCodes.Unavailable);
			pool.Problem(MarineSourceKinds.Surf).Should().Be(MarineProblemCodes.Unavailable);
			pool.HasProblem(MarineSourceKinds.Tides).Should().BeFalse("the pool has no tide station");
		}

		[Test]
		public async Task Water_temperature_falls_back_to_a_current_tide_station_reading()
		{
			var h = new Harness();
			h.Add(NorthBeach, "46025", "9410840");
			h.Add(SouthBeach, tide: "9410660");
			h.Buoy("46025", h.Now.AddMinutes(-20), water: null);
			h.Tides("9410840");
			h.Tides("9410660");
			h.Provider.Setup(p => p.GetWaterTemperatureAsync("9410840", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new MarineWaterTemperature { StationId = "9410840", Found = true, TemperatureC = 20.1m, ObservedOnUtc = h.Now.AddMinutes(-12) });
			h.Provider.Setup(p => p.GetWaterTemperatureAsync("9410660", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new MarineWaterTemperature { StationId = "9410660", Found = true, TemperatureC = 19m, ObservedOnUtc = h.Now.AddHours(-9) });

			var all = await h.Service.GetConditionsAsync(DepartmentId);

			var north = all.Single(l => l.DepartmentGroupId == NorthBeach);
			north.WaterTemperatureC.Should().Be(20.1m);
			north.WaterTemperatureSource.Should().Be(MarineSourceKinds.Tides);
			north.WaterTemperatureObservedOnUtc.Should().Be(h.Now.AddMinutes(-12));
			var south = all.Single(l => l.DepartmentGroupId == SouthBeach);
			south.WaterTemperatureC.Should().BeNull("the tide station's reading is nine hours old");
			south.Problems.Should().BeEmpty("a tide station without a current water sensor is not a problem");
		}

		[Test]
		public async Task Conditions_can_be_limited_to_some_stations_and_skip_sources_of_stations_gone_from_the_department()
		{
			var h = new Harness();
			h.Add(NorthBeach, buoy: "46025");
			h.Add(SouthBeach, buoy: "46221");
			h.Add(404, buoy: "46222");
			h.Buoy("46025", h.Now);
			h.Buoy("46221", h.Now);

			(await h.Service.GetConditionsAsync(DepartmentId, new[] { SouthBeach })).Select(l => l.DepartmentGroupId).Should().Equal(SouthBeach);
			(await h.Service.GetConditionsAsync(DepartmentId)).Select(l => l.DepartmentGroupId).Should().Equal(NorthBeach, SouthBeach);
			h.Provider.Verify(p => p.GetBuoyObservationAsync("46222", It.IsAny<CancellationToken>()), Times.Never());
		}

		#endregion

		#region Prefill

		[Test]
		public async Task The_prefill_gives_the_buoys_readings_and_wind_category_without_asking_for_tides_or_surf()
		{
			var h = new Harness();
			h.Add(NorthBeach, "46025", "9410840", "LOX", "CAZ364");
			h.Buoy("46025", h.Now.AddMinutes(-30), wind: 6.2m);

			var prefill = await h.Service.GetPrefillAsync(DepartmentId, NorthBeach);

			prefill.WaterTemperatureC.Should().Be(21.5m);
			prefill.WaterTemperatureSource.Should().Be(MarineSourceKinds.Buoy);
			prefill.AirTemperatureC.Should().Be(18.2m);
			prefill.WindSpeedMs.Should().Be(6.2m);
			prefill.Wind.Should().Be(MarineWindCategories.Moderate);
			prefill.ObservedOnUtc.Should().Be(h.Now.AddMinutes(-30));
			prefill.BuoyStationId.Should().Be("46025");
			prefill.TideStationId.Should().BeNull("the water temperature came from the buoy");
			h.Provider.Verify(p => p.GetTidePredictionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
			h.Provider.Verify(p => p.GetSurfForecastAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
		}

		[Test]
		public async Task The_prefill_uses_the_tide_station_when_the_buoy_is_stale_and_is_null_without_a_buoy_or_tide_station()
		{
			var h = new Harness();
			h.Add(NorthBeach, "46025", "9410840");
			h.Add(SouthBeach, office: "LOX", zone: "CAZ364");
			h.Buoy("46025", h.Now.AddHours(-8));
			h.Provider.Setup(p => p.GetWaterTemperatureAsync("9410840", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new MarineWaterTemperature { StationId = "9410840", Found = true, TemperatureC = 20.1m, ObservedOnUtc = h.Now.AddMinutes(-6) });

			var north = await h.Service.GetPrefillAsync(DepartmentId, NorthBeach);
			north.WaterTemperatureC.Should().Be(20.1m);
			north.AirTemperatureC.Should().BeNull("the buoy reading is stale");
			north.Wind.Should().BeNull();
			north.BuoyStationId.Should().BeNull();
			north.TideStationId.Should().Be("9410840");
			north.ObservedOnUtc.Should().Be(h.Now.AddMinutes(-6));

			(await h.Service.GetPrefillAsync(DepartmentId, SouthBeach)).Should().BeNull("a surf zone alone gives nothing to fill");
			(await h.Service.GetPrefillAsync(DepartmentId, Pool)).Should().BeNull("no sources");
			(await h.Service.GetPrefillAsync(DepartmentId, OtherDepartmentStation)).Should().BeNull();
		}

		[TestCase(null, null)]
		[TestCase(-1.0, null)]
		[TestCase(0.0, MarineWindCategories.Calm)]
		[TestCase(1.5, MarineWindCategories.Calm)]
		[TestCase(1.6, MarineWindCategories.Light)]
		[TestCase(5.4, MarineWindCategories.Light)]
		[TestCase(5.5, MarineWindCategories.Moderate)]
		[TestCase(10.7, MarineWindCategories.Moderate)]
		[TestCase(10.8, MarineWindCategories.Strong)]
		public void Wind_speeds_map_to_the_daily_logs_categories(double? speed, string category) =>
			MarineWindCategories.For(speed.HasValue ? (decimal)speed.Value : (decimal?)null).Should().Be(category);

		private static RecordFieldSchema Temperature(string key, string unit, RmsFieldClassification classification = RmsFieldClassification.Standard) =>
			new RecordFieldSchema { Key = key, Label = key, Type = RmsFieldType.Quantity, UnitFamily = "temperature", DefaultUnit = unit, Classification = classification };

		[Test]
		public void Field_values_follow_each_fields_unit_and_skip_restricted_repeating_and_mismatched_fields()
		{
			var schema = new RecordDefinitionSchema
			{
				Sections = new List<RecordSectionSchema>
				{
					new RecordSectionSchema { Key = "conditions", Fields = new List<RecordFieldSchema>
					{
						Temperature(MarineFieldKeys.WaterTemperature, "C"),
						Temperature(MarineFieldKeys.AirTemperature, "C", RmsFieldClassification.Restricted),
						new RecordFieldSchema { Key = MarineFieldKeys.Wind, Type = RmsFieldType.SingleSelect, Classification = RmsFieldClassification.Standard,
							Options = new List<RecordOptionSchema> { new RecordOptionSchema { Key = "calm" }, new RecordOptionSchema { Key = "light" } } }
					} },
					new RecordSectionSchema { Key = "rows", Repeating = true, Fields = new List<RecordFieldSchema> { Temperature(MarineFieldKeys.AirTemperature, "C") } }
				}
			};
			var prefill = new MarineConditionsPrefill { WaterTemperatureC = 20.06m, WaterTemperatureSource = MarineSourceKinds.Tides, TideStationId = "9410840", AirTemperatureC = 18m, Wind = MarineWindCategories.Strong, BuoyStationId = "46025" };

			var values = MarineFieldKeys.Values(schema, prefill);

			values.Should().ContainSingle("air temperature is restricted or repeating, and the wind field has no 'strong' option");
			values[0].Should().BeEquivalentTo(new MarineFieldValue { SectionKey = "conditions", FieldKey = MarineFieldKeys.WaterTemperature, Value = "20.1", UnitCode = "C", Source = "noaa.coops", SourceId = "9410840" });

			prefill.Wind = MarineWindCategories.Light;
			MarineFieldKeys.Values(schema, prefill).Should().Contain(v => v.FieldKey == MarineFieldKeys.Wind && v.Value == "light" && v.Source == "noaa.ndbc" && v.SourceId == "46025");

			var lengthField = new RecordDefinitionSchema { Sections = new List<RecordSectionSchema> { new RecordSectionSchema { Key = "s", Fields = new List<RecordFieldSchema>
			{
				new RecordFieldSchema { Key = MarineFieldKeys.WaterTemperature, Type = RmsFieldType.Quantity, UnitFamily = "length", DefaultUnit = "m", Classification = RmsFieldClassification.Standard }
			} } } };
			MarineFieldKeys.Values(lengthField, prefill).Should().BeEmpty("a water_temperature field that is not a temperature quantity is left alone");
			MarineFieldKeys.Applies(lengthField).Should().BeTrue();
			MarineFieldKeys.Applies(null).Should().BeFalse();
			MarineFieldKeys.Applies(new RecordDefinitionSchema { Sections = new List<RecordSectionSchema> { schema.Sections[1] } }).Should().BeFalse("only a repeating section has the key");
			MarineFieldKeys.Values(schema, null).Should().BeEmpty();
		}

		#endregion

		#region Suggestions and menu

		[Test]
		public async Task Suggestions_list_the_nearest_stations_within_range_and_the_offices_surf_zones()
		{
			var h = new Harness();
			h.Provider.Setup(p => p.GetBuoyStationsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<MarineStation>
			{
				new MarineStation { Id = "46025", Name = "Santa Monica Basin", Latitude = 33.755, Longitude = -119.045 },
				new MarineStation { Id = "46221", Name = "Santa Monica Bay", Latitude = 33.86, Longitude = -118.633 },
				new MarineStation { Id = "46268", Name = "Topanga Nearshore", Latitude = 34.022, Longitude = -118.578 },
				new MarineStation { Id = "46222", Name = "San Pedro", Latitude = 33.618, Longitude = -118.317 },
				new MarineStation { Id = "46026", Name = "San Francisco", Latitude = 37.754, Longitude = -122.839 }
			});
			h.Provider.Setup(p => p.GetTideStationsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
			h.Provider.Setup(p => p.GetForecastOfficeAsync(It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>())).ReturnsAsync("LOX");
			h.Surf("LOX", new MarineSurfSegment { Zones = new List<string> { "CAZ362", "CAZ364" }, AreaName = "Malibu Coast, Los Angeles County Beaches" }, Segment("CAZ364", "Low"));

			var suggestions = await h.Service.SuggestAsync(DepartmentId, NorthBeach);

			suggestions.HasLocation.Should().BeTrue();
			suggestions.Buoys.Select(b => b.Id).Should().Equal("46268", "46221", "46025");
			suggestions.Buoys[0].DistanceKm.Should().BeLessThan(25);
			suggestions.Buoys.Should().NotContain(b => b.Id == "46026", "San Francisco is beyond 150 km");
			suggestions.TideStations.Should().BeEmpty();
			suggestions.Incomplete.Should().BeTrue("the tide station list did not load");
			suggestions.Office.Should().Be("LOX");
			suggestions.SurfForecastFound.Should().BeTrue();
			suggestions.SurfZones.Select(z => z.ZoneId).Should().Equal("CAZ362", "CAZ364");
		}

		[Test]
		public async Task A_station_without_coordinates_gets_no_suggestions_and_an_unknown_one_is_refused()
		{
			var h = new Harness();

			var pool = await h.Service.SuggestAsync(DepartmentId, Pool);
			pool.HasLocation.Should().BeFalse();
			h.Provider.VerifyNoOtherCalls();

			Code(() => h.Service.SuggestAsync(DepartmentId, OtherDepartmentStation)).Should().Be("unknown-station");
		}

		[Test]
		public void Distances_are_great_circle_kilometres()
		{
			MarineConditionsService.DistanceKm(34.0522, -118.2437, 37.7749, -122.4194).Should().BeApproximately(559, 2);
			MarineConditionsService.DistanceKm(34, -118, 34, -118).Should().Be(0);
			MarineConditionsService.Nearest(null, 34, -118).Should().BeEmpty();
		}

		[Test]
		public async Task The_menu_shows_for_departments_with_sources_and_for_admins_of_lifeguard_departments()
		{
			var previous = Resgrid.Config.SystemBehaviorConfig.CacheEnabled;
			try
			{
				Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
				var h = new Harness { Profile = new DepartmentOperatingProfile { Archetypes = new List<string> { "lifeguard" } } };
				(await h.Service.ShowInMenuAsync(DepartmentId, departmentAdmin: false)).Should().BeFalse("no sources yet and not an admin");
				(await h.Service.ShowInMenuAsync(DepartmentId, departmentAdmin: true)).Should().BeTrue("an admin of a lifeguard department sees it to set it up");
				(await h.Cache.GetStringAsync("MarineSourcesAny:" + DepartmentId)).Should().Be("0");

				h.Profile = new DepartmentOperatingProfile { Archetypes = new List<string> { "fire" } };
				(await h.Service.ShowInMenuAsync(DepartmentId, departmentAdmin: true)).Should().BeFalse();

				h.Add(NorthBeach, buoy: "46025");
				(await h.Service.ShowInMenuAsync(DepartmentId, departmentAdmin: false)).Should().BeFalse("the cached answer stands until a save clears it");
				await h.Service.SaveSourcesAsync(DepartmentId, "admin", new[] { new MarineSourceInput { DepartmentGroupId = SouthBeach, BuoyStationId = "46221" } });
				(await h.Service.ShowInMenuAsync(DepartmentId, departmentAdmin: false)).Should().BeTrue();
				(await h.Cache.GetStringAsync("MarineSourcesAny:" + DepartmentId)).Should().Be("1");
			}
			finally
			{
				Resgrid.Config.SystemBehaviorConfig.CacheEnabled = previous;
			}
		}

		#endregion
	}
}
