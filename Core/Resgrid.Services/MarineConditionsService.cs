using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Marine conditions per station group (lifeguard use case G5). Each source of a station is fetched on its own: a buoy that is down
	/// or a surf zone forecast that is out of season leaves a problem code for that source and the others still show. Readings older
	/// than six hours are not shown (or prefilled) as current.
	/// </summary>
	public class MarineConditionsService : IMarineConditionsService
	{
		/// <summary>A buoy or water temperature reading older than this is stale.</summary>
		public static readonly TimeSpan MaxReadingAge = TimeSpan.FromHours(6);
		public const int MaxNextTides = 4;
		public const int MaxSuggestions = 3;
		/// <summary>Stations farther than this are not suggested.</summary>
		public const double MaxSuggestionKm = 150;
		private static readonly TimeSpan MenuCache = TimeSpan.FromDays(1);
		private static string MenuCacheKey(int departmentId) => "MarineSourcesAny:" + departmentId.ToString(CultureInfo.InvariantCulture);

		private readonly IMarineConditionSourcesRepository _sources;
		private readonly IMarineConditionsProvider _provider;
		private readonly IDepartmentGroupsService _groups;
		private readonly IDepartmentSettingsService _settings;
		private readonly ICacheProvider _cache;
		private readonly IUnitOfWork _unitOfWork;
		private readonly TimeProvider _clock;

		public MarineConditionsService(IMarineConditionSourcesRepository sources, IMarineConditionsProvider provider, IDepartmentGroupsService groups,
			IDepartmentSettingsService settings, ICacheProvider cache, IUnitOfWork unitOfWork, TimeProvider clock)
		{
			_sources = sources;
			_provider = provider;
			_groups = groups;
			_settings = settings;
			_cache = cache;
			_unitOfWork = unitOfWork;
			_clock = clock ?? TimeProvider.System;
		}

		private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

		#region Sources

		private async Task<Dictionary<int, DepartmentGroup>> StationsAsync(int departmentId) =>
			(await _groups.GetAllStationGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == departmentId)
				.GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First());

		public async Task<List<MarineConditionSource>> GetSourcesAsync(int departmentId, bool bypassCache = false) =>
			(await _sources.GetForDepartmentAsync(departmentId) ?? new List<MarineConditionSource>()).Where(s => s.DepartmentId == departmentId && !s.IsEmpty).ToList();

		public async Task<List<MarineSourceSetup>> GetSourceSetupAsync(int departmentId)
		{
			var stations = await StationsAsync(departmentId);
			var sources = (await GetSourcesAsync(departmentId)).GroupBy(s => s.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First());
			return stations.Values
				.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(g => new MarineSourceSetup
				{
					DepartmentGroupId = g.DepartmentGroupId,
					Name = g.Name,
					HasLocation = Coordinates(g).HasValue,
					Source = sources.TryGetValue(g.DepartmentGroupId, out var source) ? source : null
				}).ToList();
		}

		public async Task SaveSourcesAsync(int departmentId, string userId, IReadOnlyList<MarineSourceInput> inputs, CancellationToken cancellationToken = default)
		{
			if (inputs == null || inputs.Count == 0) return;
			var stations = await StationsAsync(departmentId);
			var existing = (await _sources.GetForDepartmentAsync(departmentId) ?? new List<MarineConditionSource>())
				.Where(s => s.DepartmentId == departmentId).GroupBy(s => s.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First());

			// Validate everything before the first write, so a refused row leaves the department's sources as they were.
			var rows = new List<(MarineSourceInput Input, string Buoy, string Tide, string Office, string Zone)>();
			foreach (var input in inputs.Where(i => i != null).GroupBy(i => i.DepartmentGroupId).Select(g => g.Last()))
			{
				if (!stations.ContainsKey(input.DepartmentGroupId))
					throw new MarineConditionsException("unknown-station", "The station is not one of this department's stations.");
				var buoy = MarineSourceFormat.Normalize(input.BuoyStationId);
				var tide = MarineSourceFormat.Normalize(input.TideStationId);
				var office = MarineSourceFormat.Normalize(input.SurfForecastOffice);
				var zone = MarineSourceFormat.Normalize(input.SurfZoneId);
				if (buoy != null && !MarineSourceFormat.IsBuoy(buoy))
					throw new MarineConditionsException("buoy", "A buoy station id is five letters or digits (for example 46025).");
				if (tide != null && !MarineSourceFormat.IsTideStation(tide))
					throw new MarineConditionsException("tide", "A tide station id is seven letters or digits (for example 9410840).");
				if (office != null && !MarineSourceFormat.IsOffice(office))
					throw new MarineConditionsException("office", "A forecast office is three letters (for example LOX).");
				if (zone != null && !MarineSourceFormat.IsZone(zone))
					throw new MarineConditionsException("zone", "A surf zone is two letters, Z and three digits (for example CAZ364).");
				if ((office == null) != (zone == null))
					throw new MarineConditionsException("surf", "A surf zone forecast needs both the forecast office and the zone.");
				rows.Add((input, buoy, tide, office, zone));
			}

			// Every row in one transaction: a failed write leaves the department's sources (and the cached menu answer) as they were.
			var now = UtcNow;
			_unitOfWork.CreateOrGetConnection();
			try
			{
				foreach (var (input, buoy, tide, office, zone) in rows)
				{
					existing.TryGetValue(input.DepartmentGroupId, out var source);
					var blank = buoy == null && tide == null && zone == null;
					if (blank)
					{
						if (source != null) await _sources.DeleteAsync(source, cancellationToken);
						continue;
					}
					if (source != null && source.BuoyStationId == buoy && source.TideStationId == tide && source.SurfForecastOffice == office && source.SurfZoneId == zone)
						continue;

					source ??= new MarineConditionSource { DepartmentId = departmentId, DepartmentGroupId = input.DepartmentGroupId };
					source.BuoyStationId = buoy;
					source.TideStationId = tide;
					source.SurfForecastOffice = office;
					source.SurfZoneId = zone;
					source.UpdatedOn = now;
					source.UpdatedByUserId = userId;
					if (source.MarineConditionSourceId == 0) await _sources.InsertAsync(source, cancellationToken);
					else await _sources.UpdateAsync(source, cancellationToken);
				}

				_unitOfWork.CommitChanges();
			}
			catch
			{
				_unitOfWork.DiscardChanges();
				throw;
			}

			await _cache.RemoveAsync(MenuCacheKey(departmentId));
		}

		public async Task<bool> ShowInMenuAsync(int departmentId, bool departmentAdmin)
		{
			bool any;
			var cached = Config.SystemBehaviorConfig.CacheEnabled ? await _cache.GetStringAsync(MenuCacheKey(departmentId)) : null;
			if (cached == "1" || cached == "0")
				any = cached == "1";
			else
			{
				any = (await GetSourcesAsync(departmentId)).Count > 0;
				if (Config.SystemBehaviorConfig.CacheEnabled)
					await _cache.SetStringAsync(MenuCacheKey(departmentId), any ? "1" : "0", MenuCache);
			}
			if (any || !departmentAdmin) return any;

			var profile = await _settings.GetOperatingProfileAsync(departmentId);
			return profile?.Archetypes?.Contains("lifeguard") == true;
		}

		#endregion

		#region Suggestions

		private static (double Latitude, double Longitude)? Coordinates(DepartmentGroup group)
		{
			if (group == null) return null;
			if (!double.TryParse(group.Latitude, NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
				|| !double.TryParse(group.Longitude, NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) return null;
			if (lat < -90 || lat > 90 || lon < -180 || lon > 180 || (lat == 0 && lon == 0)) return null;
			return (lat, lon);
		}

		/// <summary>Great-circle distance in kilometres.</summary>
		public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
		{
			const double radius = 6371.0088;
			double Rad(double degrees) => degrees * Math.PI / 180;
			var dLat = Rad(lat2 - lat1);
			var dLon = Rad(lon2 - lon1);
			var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
			return radius * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
		}

		public static List<MarineStationSuggestion> Nearest(IEnumerable<MarineStation> stations, double latitude, double longitude, int take = MaxSuggestions) =>
			(stations ?? Enumerable.Empty<MarineStation>())
				.Where(s => s != null && !string.IsNullOrWhiteSpace(s.Id))
				.Select(s => new MarineStationSuggestion { Id = s.Id, Name = s.Name, DistanceKm = Math.Round(DistanceKm(latitude, longitude, s.Latitude, s.Longitude), 1) })
				.Where(s => s.DistanceKm <= MaxSuggestionKm)
				.OrderBy(s => s.DistanceKm).ThenBy(s => s.Id, StringComparer.Ordinal)
				.Take(take).ToList();

		public async Task<MarineSourceSuggestions> SuggestAsync(int departmentId, int departmentGroupId, CancellationToken cancellationToken = default)
		{
			var stations = await StationsAsync(departmentId);
			if (!stations.TryGetValue(departmentGroupId, out var group))
				throw new MarineConditionsException("unknown-station", "The station is not one of this department's stations.");

			var suggestions = new MarineSourceSuggestions { DepartmentGroupId = departmentGroupId };
			var point = Coordinates(group);
			if (!point.HasValue) return suggestions;
			suggestions.HasLocation = true;
			var (lat, lon) = point.Value;

			try { suggestions.Buoys = Nearest(await _provider.GetBuoyStationsAsync(cancellationToken), lat, lon); }
			catch (Exception ex) when (Upstream(ex, cancellationToken)) { Unavailable("buoy station list", ex); suggestions.Incomplete = true; }

			try { suggestions.TideStations = Nearest(await _provider.GetTideStationsAsync(cancellationToken), lat, lon); }
			catch (Exception ex) when (Upstream(ex, cancellationToken)) { Unavailable("tide station list", ex); suggestions.Incomplete = true; }

			try
			{
				suggestions.Office = await _provider.GetForecastOfficeAsync((decimal)lat, (decimal)lon, cancellationToken);
				if (suggestions.Office != null)
				{
					var product = await _provider.GetSurfForecastAsync(suggestions.Office, cancellationToken);
					suggestions.SurfForecastFound = product?.Found == true;
					if (suggestions.SurfForecastFound)
						suggestions.SurfZones = product.Segments
							.SelectMany(s => s.Zones.Select(z => new MarineSurfZoneOption { ZoneId = z, AreaName = s.AreaName }))
							.GroupBy(z => z.ZoneId).Select(z => z.First()).ToList();
				}
			}
			catch (Exception ex) when (Upstream(ex, cancellationToken)) { Unavailable("surf zone forecast lookup", ex); suggestions.Incomplete = true; }

			return suggestions;
		}

		#endregion

		#region Conditions

		public async Task<List<MarineConditionsLocation>> GetConditionsAsync(int departmentId, IReadOnlyCollection<int> departmentGroupIds = null, CancellationToken cancellationToken = default)
		{
			var stations = await StationsAsync(departmentId);
			var sources = (await GetSourcesAsync(departmentId))
				.Where(s => stations.ContainsKey(s.DepartmentGroupId) && (departmentGroupIds == null || departmentGroupIds.Contains(s.DepartmentGroupId)))
				.GroupBy(s => s.DepartmentGroupId).Select(g => g.First()).ToList();

			var now = UtcNow;
			var locations = await Task.WhenAll(sources.Select(s => BuildAsync(s, stations[s.DepartmentGroupId].Name, now, true, cancellationToken)));
			return locations.OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(l => l.DepartmentGroupId).ToList();
		}

		public async Task<MarineConditionsPrefill> GetPrefillAsync(int departmentId, int departmentGroupId, CancellationToken cancellationToken = default)
		{
			var stations = await StationsAsync(departmentId);
			if (!stations.TryGetValue(departmentGroupId, out var group)) return null;
			var source = (await GetSourcesAsync(departmentId)).FirstOrDefault(s => s.DepartmentGroupId == departmentGroupId);
			if (source == null || (source.BuoyStationId == null && source.TideStationId == null)) return null;

			var location = await BuildAsync(source, group.Name, UtcNow, false, cancellationToken);
			var buoy = location.Buoy;
			return new MarineConditionsPrefill
			{
				DepartmentGroupId = departmentGroupId,
				WaterTemperatureC = location.WaterTemperatureC,
				WaterTemperatureSource = location.WaterTemperatureSource,
				WaterTemperatureObservedOnUtc = location.WaterTemperatureC.HasValue ? location.WaterTemperatureObservedOnUtc : null,
				AirTemperatureC = buoy?.AirTemperatureC,
				AirTemperatureObservedOnUtc = buoy?.AirTemperatureC.HasValue == true ? buoy.AirTemperatureObservedOnUtc ?? buoy.ObservedOnUtc : null,
				WindSpeedMs = buoy?.WindSpeedMs,
				Wind = MarineWindCategories.For(buoy?.WindSpeedMs),
				WindObservedOnUtc = buoy?.WindSpeedMs.HasValue == true ? buoy.WindObservedOnUtc ?? buoy.ObservedOnUtc : null,
				ObservedOnUtc = buoy?.ObservedOnUtc ?? location.WaterTemperatureObservedOnUtc,
				BuoyStationId = buoy != null ? source.BuoyStationId : null,
				TideStationId = location.WaterTemperatureSource == MarineSourceKinds.Tides ? source.TideStationId : null
			};
		}

		/// <summary>One station's conditions; every source is caught on its own.</summary>
		private async Task<MarineConditionsLocation> BuildAsync(MarineConditionSource source, string name, DateTime now, bool includeSurf, CancellationToken cancellationToken)
		{
			var location = new MarineConditionsLocation { DepartmentGroupId = source.DepartmentGroupId, Name = name, Source = source };
			void Problem(string kind, string code) => location.Problems.Add(new MarineProblem { Source = kind, Code = code });

			if (source.BuoyStationId != null)
			{
				try
				{
					var buoy = await _provider.GetBuoyObservationAsync(source.BuoyStationId, cancellationToken);
					if (buoy == null || !buoy.Found) Problem(MarineSourceKinds.Buoy, MarineProblemCodes.NotFound);
					else if (!buoy.ObservedOnUtc.HasValue || now - buoy.ObservedOnUtc.Value > MaxReadingAge) Problem(MarineSourceKinds.Buoy, MarineProblemCodes.Stale);
					else
					{
						// The newest row can be current while a measurement in it is "MM" and came from an older row: each one is aged on its own.
						var fresh = FreshMeasurements(buoy, now);
						location.Buoy = fresh;
						if (fresh.WaterTemperatureC.HasValue)
						{
							location.WaterTemperatureC = fresh.WaterTemperatureC;
							location.WaterTemperatureSource = MarineSourceKinds.Buoy;
							location.WaterTemperatureObservedOnUtc = fresh.WaterTemperatureObservedOnUtc ?? fresh.ObservedOnUtc;
						}
					}
				}
				catch (Exception ex) when (Upstream(ex, cancellationToken))
				{
					Unavailable("buoy " + source.BuoyStationId, ex);
					Problem(MarineSourceKinds.Buoy, MarineProblemCodes.Unavailable);
				}
			}

			if (source.TideStationId != null)
			{
				if (includeSurf)
				{
					try
					{
						var tides = await _provider.GetTidePredictionsAsync(source.TideStationId, cancellationToken);
						if (tides == null || !tides.Found) Problem(MarineSourceKinds.Tides, MarineProblemCodes.NotFound);
						else
						{
							var events = tides.Events.OrderBy(e => e.TimeUtc).ToList();
							location.PreviousTide = events.LastOrDefault(e => e.TimeUtc <= now);
							location.NextTides = events.Where(e => e.TimeUtc > now).Take(MaxNextTides).ToList();
							if (location.NextTides.Count == 0) Problem(MarineSourceKinds.Tides, MarineProblemCodes.Stale);
						}
					}
					catch (Exception ex) when (Upstream(ex, cancellationToken))
					{
						Unavailable("tides " + source.TideStationId, ex);
						Problem(MarineSourceKinds.Tides, MarineProblemCodes.Unavailable);
					}
				}

				// Water temperature from the tide station when the buoy gave none. Many tide stations have no sensor: silence, not a problem.
				if (!location.WaterTemperatureC.HasValue)
				{
					try
					{
						var water = await _provider.GetWaterTemperatureAsync(source.TideStationId, cancellationToken);
						if (water != null && water.Found && water.TemperatureC.HasValue && water.ObservedOnUtc.HasValue && now - water.ObservedOnUtc.Value <= MaxReadingAge)
						{
							location.WaterTemperatureC = water.TemperatureC;
							location.WaterTemperatureSource = MarineSourceKinds.Tides;
							location.WaterTemperatureObservedOnUtc = water.ObservedOnUtc;
						}
					}
					catch (Exception ex) when (Upstream(ex, cancellationToken))
					{
						Unavailable("water temperature " + source.TideStationId, ex);
					}
				}
			}

			if (includeSurf && source.SurfForecastOffice != null && source.SurfZoneId != null)
			{
				try
				{
					var product = await _provider.GetSurfForecastAsync(source.SurfForecastOffice, cancellationToken);
					var segment = product?.Found == true ? product.ForZone(source.SurfZoneId) : null;
					if (product == null || !product.Found) Problem(MarineSourceKinds.Surf, MarineProblemCodes.NoneIssued);
					else if (segment == null) Problem(MarineSourceKinds.Surf, MarineProblemCodes.ZoneNotInForecast);
					// Past its UGC expiration with no newer product out (checked here, so a cached product expires on time too).
					else if (segment.ExpiresOnUtc.HasValue && segment.ExpiresOnUtc.Value <= now) Problem(MarineSourceKinds.Surf, MarineProblemCodes.NoneIssued);
					else
					{
						location.Surf = segment;
						location.SurfIssuedOnUtc = product.IssuedOnUtc;
						location.RipCurrentRisk = segment.Periods.FirstOrDefault()?.RipCurrentRisk;
					}
				}
				catch (Exception ex) when (Upstream(ex, cancellationToken))
				{
					Unavailable("surf zone forecast " + source.SurfForecastOffice, ex);
					Problem(MarineSourceKinds.Surf, MarineProblemCodes.Unavailable);
				}
			}

			return location;
		}

		/// <summary>
		/// A copy of the observation without the measurements older than <see cref="MaxReadingAge"/> (each by the time of its own row; a
		/// measurement without one is aged by the newest row). The cached observation is left as it is.
		/// </summary>
		private static MarineBuoyObservation FreshMeasurements(MarineBuoyObservation buoy, DateTime now)
		{
			bool Current(DateTime? at)
			{
				var time = at ?? buoy.ObservedOnUtc;
				return time.HasValue && now - time.Value <= MaxReadingAge;
			}

			var water = Current(buoy.WaterTemperatureObservedOnUtc);
			var air = Current(buoy.AirTemperatureObservedOnUtc);
			var waves = Current(buoy.WavesObservedOnUtc);
			var wind = Current(buoy.WindObservedOnUtc);
			return new MarineBuoyObservation
			{
				StationId = buoy.StationId,
				Found = buoy.Found,
				ObservedOnUtc = buoy.ObservedOnUtc,
				WaterTemperatureC = water ? buoy.WaterTemperatureC : null,
				WaterTemperatureObservedOnUtc = water ? buoy.WaterTemperatureObservedOnUtc : null,
				AirTemperatureC = air ? buoy.AirTemperatureC : null,
				AirTemperatureObservedOnUtc = air ? buoy.AirTemperatureObservedOnUtc : null,
				WaveHeightM = waves ? buoy.WaveHeightM : null,
				DominantWavePeriodS = waves ? buoy.DominantWavePeriodS : null,
				WaveDirectionDegrees = waves ? buoy.WaveDirectionDegrees : null,
				WavesObservedOnUtc = waves ? buoy.WavesObservedOnUtc : null,
				WindSpeedMs = wind ? buoy.WindSpeedMs : null,
				WindGustMs = wind ? buoy.WindGustMs : null,
				WindDirectionDegrees = wind ? buoy.WindDirectionDegrees : null,
				WindObservedOnUtc = wind ? buoy.WindObservedOnUtc : null
			};
		}

		/// <summary>False for the caller's own cancellation, which propagates instead of being reported as a NOAA outage.</summary>
		private static bool Upstream(Exception ex, CancellationToken cancellationToken) =>
			!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested);

		/// <summary>NOAA outages are routine; logged as information, never as an error event.</summary>
		private static void Unavailable(string what, Exception ex) =>
			Framework.Logging.LogInfo($"Marine conditions: NOAA {what} unavailable ({ex.GetType().Name}: {ex.Message}).");

		#endregion
	}
}
