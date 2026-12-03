using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Resgrid.Model;
using Resgrid.Model.Providers;

namespace Resgrid.Providers.Weather
{
	/// <summary>
	/// NOAA marine data for the lifeguard use case (G5): NDBC realtime buoy files, CO-OPS tide predictions and water temperature, the NWS
	/// surf zone forecast (product SRF) and the NDBC / CO-OPS station lists. Every answer is cached in Redis; a failed fetch is not
	/// retried for two minutes (per URL family) so a NOAA outage does not turn every page view into an upstream request.
	/// </summary>
	public class NoaaMarineConditionsProvider : IMarineConditionsProvider
	{
		private const string NdbcRealtimeUrl = "https://www.ndbc.noaa.gov/data/realtime2/";
		private const string NdbcStationsUrl = "https://www.ndbc.noaa.gov/activestations.xml";
		private const string CoopsDataUrl = "https://api.tidesandcurrents.noaa.gov/api/prod/datagetter";
		private const string CoopsStationsUrl = "https://api.tidesandcurrents.noaa.gov/mdapi/prod/webapi/stations.json?type=tidepredictions";
		private const string NwsBaseUrl = "https://api.weather.gov";
		private const string UserAgent = "Resgrid/1.0 (team@resgrid.com)";
		private const string CoopsApplication = "Resgrid";

		private static readonly TimeSpan ObservationCache = TimeSpan.FromMinutes(10);
		private static readonly TimeSpan TideCache = TimeSpan.FromHours(12);
		private static readonly TimeSpan SurfCache = TimeSpan.FromMinutes(20);
		private static readonly TimeSpan StationListCache = TimeSpan.FromDays(7);
		private static readonly TimeSpan OfficeCache = TimeSpan.FromDays(30);
		private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(2);
		/// <summary>A surf zone forecast older than this is treated as not issued (offices stop issuing out of season).</summary>
		public static readonly TimeSpan SurfForecastMaxAge = TimeSpan.FromHours(36);
		/// <summary>Measurements older than this relative to the newest row of the file are not used.</summary>
		public static readonly TimeSpan ObservationWindow = TimeSpan.FromHours(3);

		/// <summary>The whole request, headers and body: <see cref="HttpClient.Timeout"/> stops applying once the headers are in.</summary>
		public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

		private static readonly HttpClient SharedHttpClient = new HttpClient { Timeout = RequestTimeout };
		private static readonly ConcurrentDictionary<string, DateTime> FailedUntil = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

		private readonly HttpClient _httpClient;
		private readonly ICacheProvider _cacheProvider;
		private readonly TimeProvider _clock;
		private readonly TimeSpan _requestTimeout;

		public NoaaMarineConditionsProvider(ICacheProvider cacheProvider) : this(SharedHttpClient, cacheProvider, TimeProvider.System)
		{
		}

		/// <summary>Constructor exposed for deterministic provider tests with a stubbed HTTP handler, clock and request deadline.</summary>
		public NoaaMarineConditionsProvider(HttpClient httpClient, ICacheProvider cacheProvider, TimeProvider clock, TimeSpan? requestTimeout = null)
		{
			_httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
			_cacheProvider = cacheProvider ?? throw new ArgumentNullException(nameof(cacheProvider));
			_clock = clock ?? TimeProvider.System;
			_requestTimeout = requestTimeout ?? RequestTimeout;
		}

		private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

		/// <summary>Clears the failure back-off (tests).</summary>
		public static void ResetBackoff() => FailedUntil.Clear();

		#region Fetching

		public Task<MarineBuoyObservation> GetBuoyObservationAsync(string stationId, CancellationToken cancellationToken = default)
		{
			stationId = MarineSourceFormat.Normalize(stationId);
			if (!MarineSourceFormat.IsBuoy(stationId)) throw new ArgumentException("Not an NDBC station id.", nameof(stationId));

			async Task<MarineBuoyObservation> fetch()
			{
				// The realtime file holds 45 days newest first; only the first rows are read.
				var (status, text) = await GetTextAsync("ndbc", NdbcRealtimeUrl + stationId + ".txt", null, 80, cancellationToken);
				if (status == HttpStatusCode.NotFound) return new MarineBuoyObservation { StationId = stationId, Found = false };
				return ParseNdbcRealtime(text, stationId);
			}

			// v2: observations carry a time per measurement (entries cached before that are not read).
			return _cacheProvider.RetrieveAsync("MarineBuoy2:" + stationId, fetch, ObservationCache);
		}

		public Task<MarineTidePredictions> GetTidePredictionsAsync(string stationId, CancellationToken cancellationToken = default)
		{
			stationId = MarineSourceFormat.Normalize(stationId);
			if (!MarineSourceFormat.IsTideStation(stationId)) throw new ArgumentException("Not a CO-OPS station id.", nameof(stationId));
			var begin = UtcNow.Date.AddDays(-1);

			async Task<MarineTidePredictions> fetch()
			{
				var url = $"{CoopsDataUrl}?product=predictions&station={stationId}&begin_date={begin.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}&range=96&datum=MLLW&time_zone=gmt&units=metric&interval=hilo&format=json&application={CoopsApplication}";
				var (_, text) = await GetTextAsync("coops", url, "application/json", 0, cancellationToken);
				return ParseCoopsPredictions(text, stationId);
			}

			return _cacheProvider.RetrieveAsync("MarineTides:" + stationId + ":" + begin.ToString("yyyyMMdd", CultureInfo.InvariantCulture), fetch, TideCache);
		}

		public Task<MarineWaterTemperature> GetWaterTemperatureAsync(string stationId, CancellationToken cancellationToken = default)
		{
			stationId = MarineSourceFormat.Normalize(stationId);
			if (!MarineSourceFormat.IsTideStation(stationId)) throw new ArgumentException("Not a CO-OPS station id.", nameof(stationId));

			async Task<MarineWaterTemperature> fetch()
			{
				var url = $"{CoopsDataUrl}?product=water_temperature&station={stationId}&date=latest&time_zone=gmt&units=metric&format=json&application={CoopsApplication}";
				var (_, text) = await GetTextAsync("coops", url, "application/json", 0, cancellationToken);
				return ParseCoopsWaterTemperature(text, stationId);
			}

			return _cacheProvider.RetrieveAsync("MarineWaterTemp:" + stationId, fetch, ObservationCache);
		}

		public Task<MarineSurfForecastProduct> GetSurfForecastAsync(string office, CancellationToken cancellationToken = default)
		{
			office = MarineSourceFormat.Normalize(office);
			if (!MarineSourceFormat.IsOffice(office)) throw new ArgumentException("Not an NWS office id.", nameof(office));

			async Task<MarineSurfForecastProduct> fetch()
			{
				// The /latest route answers 500 for an office with no product, so the list is read first: empty = none issued.
				var (_, listText) = await GetTextAsync("nws", $"{NwsBaseUrl}/products/types/SRF/locations/{office}", "application/ld+json", 0, cancellationToken);
				var newest = NewestProduct(listText);
				if (newest == null || UtcNow - newest.Value.IssuedUtc > SurfForecastMaxAge)
					return new MarineSurfForecastProduct { Office = office, Found = false };

				var (_, productText) = await GetTextAsync("nws", $"{NwsBaseUrl}/products/{Uri.EscapeDataString(newest.Value.Id)}", "application/ld+json", 0, cancellationToken);
				using var doc = JsonDocument.Parse(productText);
				var text = doc.RootElement.TryGetProperty("productText", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
				return ParseSurfZoneForecast(text, office, newest.Value.IssuedUtc);
			}

			// v2: segments carry their UGC expiration (entries cached before that are not read).
			return _cacheProvider.RetrieveAsync("MarineSurf2:" + office, fetch, SurfCache);
		}

		public async Task<string> GetForecastOfficeAsync(decimal latitude, decimal longitude, CancellationToken cancellationToken = default)
		{
			if (latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180) return null;
			var lat = Math.Round(latitude, 3).ToString("0.###", CultureInfo.InvariantCulture);
			var lon = Math.Round(longitude, 3).ToString("0.###", CultureInfo.InvariantCulture);

			async Task<MarineForecastOffice> fetch()
			{
				var (status, text) = await GetTextAsync("nws", $"{NwsBaseUrl}/points/{lat},{lon}", "application/geo+json", 0, cancellationToken, allowNotFound: true);
				if (status == HttpStatusCode.NotFound) return new MarineForecastOffice();
				using var doc = JsonDocument.Parse(text);
				var properties = doc.RootElement.GetProperty("properties");
				var cwa = properties.TryGetProperty("cwa", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
				return new MarineForecastOffice { Office = MarineSourceFormat.IsOffice(cwa) ? cwa : null };
			}

			var answer = await _cacheProvider.RetrieveAsync("MarineOffice:" + lat + ":" + lon, fetch, OfficeCache);
			return answer?.Office;
		}

		public async Task<List<MarineStation>> GetBuoyStationsAsync(CancellationToken cancellationToken = default)
		{
			async Task<MarineStationList> fetch()
			{
				var (_, text) = await GetTextAsync("ndbc", NdbcStationsUrl, "application/xml", 0, cancellationToken);
				return new MarineStationList { Stations = ParseNdbcStations(text) };
			}

			return (await _cacheProvider.RetrieveAsync("MarineNdbcStations", fetch, StationListCache))?.Stations ?? new List<MarineStation>();
		}

		public async Task<List<MarineStation>> GetTideStationsAsync(CancellationToken cancellationToken = default)
		{
			async Task<MarineStationList> fetch()
			{
				var (_, text) = await GetTextAsync("coops", CoopsStationsUrl, "application/json", 0, cancellationToken);
				return new MarineStationList { Stations = ParseCoopsStations(text) };
			}

			return (await _cacheProvider.RetrieveAsync("MarineCoopsStations", fetch, StationListCache))?.Stations ?? new List<MarineStation>();
		}

		/// <summary>
		/// GETs a URL as text. 404 comes back as a status for <paramref name="maxLines"/> reads (NDBC) or when allowed; any other failure
		/// throws. <paramref name="maxLines"/> &gt; 0 stops reading after that many lines. The request deadline covers the body as well as
		/// the headers. A timeout, throttling (429) or an outage (5xx, refused connection, 401/403) starts the family's back-off; a 4xx
		/// about the one request (a station NOAA refuses) does not, and neither does the caller's own cancellation.
		/// </summary>
		private async Task<(HttpStatusCode Status, string Text)> GetTextAsync(string family, string url, string accept, int maxLines, CancellationToken cancellationToken, bool allowNotFound = false)
		{
			var now = UtcNow;
			if (FailedUntil.TryGetValue(family, out var until) && until > now)
				throw new HttpRequestException($"NOAA {family} is in a short back-off after a failed request.");

			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			deadline.CancelAfter(_requestTimeout);
			var token = deadline.Token;
			try
			{
				using var request = new HttpRequestMessage(HttpMethod.Get, url);
				if (!string.IsNullOrEmpty(accept)) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
				request.Headers.UserAgent.ParseAdd(UserAgent);

				using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
				if (response.StatusCode == HttpStatusCode.NotFound && (maxLines > 0 || allowNotFound))
					return (HttpStatusCode.NotFound, null);
				response.EnsureSuccessStatusCode();

				if (maxLines <= 0)
					return (response.StatusCode, await response.Content.ReadAsStringAsync(token));

				await using var stream = await response.Content.ReadAsStreamAsync(token);
				using var reader = new StreamReader(stream, Encoding.UTF8);
				var builder = new StringBuilder();
				for (var i = 0; i < maxLines; i++)
				{
					var line = await reader.ReadLineAsync(token);
					if (line == null) break;
					builder.Append(line).Append('\n');
				}
				return (response.StatusCode, builder.ToString());
			}
			catch (HttpRequestException ex) when (IsRequestSpecific(ex.StatusCode))
			{
				throw;
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				FailedUntil[family] = now.Add(FailureBackoff);
				throw;
			}
		}

		/// <summary>A 4xx about this request alone (a bad or unknown station), as opposed to throttling (429), a timeout (408) or a refusal of every request (401/403).</summary>
		private static bool IsRequestSpecific(HttpStatusCode? status) =>
			status.HasValue && (int)status.Value >= 400 && (int)status.Value < 500
			&& status.Value != HttpStatusCode.RequestTimeout && status.Value != HttpStatusCode.TooManyRequests
			&& status.Value != HttpStatusCode.Unauthorized && status.Value != HttpStatusCode.Forbidden;

		private static (string Id, DateTime IssuedUtc)? NewestProduct(string listJson)
		{
			using var doc = JsonDocument.Parse(listJson);
			if (!doc.RootElement.TryGetProperty("@graph", out var graph) || graph.ValueKind != JsonValueKind.Array) return null;
			(string Id, DateTime IssuedUtc)? newest = null;
			foreach (var item in graph.EnumerateArray())
			{
				var id = item.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
				var issued = item.TryGetProperty("issuanceTime", out var t) && t.ValueKind == JsonValueKind.String
					&& DateTimeOffset.TryParse(t.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed.UtcDateTime : (DateTime?)null;
				if (string.IsNullOrWhiteSpace(id) || !issued.HasValue) continue;
				if (newest == null || issued.Value > newest.Value.IssuedUtc) newest = (id, issued.Value);
			}
			return newest;
		}

		#endregion

		#region Parsers

		/// <summary>The newest value of each measurement within <see cref="ObservationWindow"/> of the newest row ("MM" = missing).</summary>
		public static MarineBuoyObservation ParseNdbcRealtime(string text, string stationId)
		{
			var observation = new MarineBuoyObservation { StationId = stationId, Found = true };
			if (string.IsNullOrWhiteSpace(text)) return observation;

			string[] header = null;
			var rows = new List<(DateTime Time, string[] Cells)>();
			foreach (var raw in text.Replace("\r", string.Empty).Split('\n'))
			{
				if (string.IsNullOrWhiteSpace(raw)) continue;
				var cells = raw.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
				if (raw.StartsWith("#", StringComparison.Ordinal))
				{
					if (header == null) header = cells.Select((c, i) => i == 0 ? c.TrimStart('#') : c).ToArray();
					continue;
				}
				if (header == null || cells.Length < 5) continue;
				if (int.TryParse(cells[0], out var y) && int.TryParse(cells[1], out var mo) && int.TryParse(cells[2], out var d) && int.TryParse(cells[3], out var h) && int.TryParse(cells[4], out var mi)
					&& mo >= 1 && mo <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y < 100 ? 2000 + y : y, mo) && h >= 0 && h < 24 && mi >= 0 && mi < 60)
					rows.Add((new DateTime(y < 100 ? 2000 + y : y, mo, d, h, mi, 0, DateTimeKind.Utc), cells));
			}
			if (header == null || rows.Count == 0) return observation;

			rows = rows.OrderByDescending(r => r.Time).ToList();
			var newest = rows[0].Time;
			observation.ObservedOnUtc = newest;
			var window = rows.Where(r => newest - r.Time <= ObservationWindow).ToList();

			(decimal Value, DateTime Time)? Latest(string column)
			{
				var index = Array.FindIndex(header, c => string.Equals(c, column, StringComparison.OrdinalIgnoreCase));
				if (index < 0) return null;
				foreach (var row in window)
				{
					if (index >= row.Cells.Length) continue;
					var cell = row.Cells[index];
					if (cell == "MM") continue;
					if (decimal.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return (value, row.Time);
				}
				return null;
			}

			var water = Latest("WTMP");
			observation.WaterTemperatureC = water?.Value;
			observation.WaterTemperatureObservedOnUtc = water?.Time;
			var air = Latest("ATMP");
			observation.AirTemperatureC = air?.Value;
			observation.AirTemperatureObservedOnUtc = air?.Time;
			var waves = Latest("WVHT");
			observation.WaveHeightM = waves?.Value;
			observation.WavesObservedOnUtc = waves?.Time;
			observation.DominantWavePeriodS = Latest("DPD")?.Value;
			observation.WaveDirectionDegrees = (int?)Latest("MWD")?.Value;
			var wind = Latest("WSPD");
			observation.WindSpeedMs = wind?.Value;
			observation.WindObservedOnUtc = wind?.Time;
			observation.WindGustMs = Latest("GST")?.Value;
			observation.WindDirectionDegrees = (int?)Latest("WDIR")?.Value;
			return observation;
		}

		/// <summary>CO-OPS hilo predictions (time_zone=gmt, units=metric); an "error" answer means the station has none.</summary>
		public static MarineTidePredictions ParseCoopsPredictions(string json, string stationId)
		{
			var predictions = new MarineTidePredictions { StationId = stationId };
			if (string.IsNullOrWhiteSpace(json)) return predictions;
			using var doc = JsonDocument.Parse(json);
			if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.TryGetProperty("error", out _)
				|| !doc.RootElement.TryGetProperty("predictions", out var items) || items.ValueKind != JsonValueKind.Array)
				return predictions;

			predictions.Found = true;
			foreach (var item in items.EnumerateArray())
			{
				var time = CoopsTime(item);
				var height = item.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var h) ? h : (decimal?)null;
				var type = item.TryGetProperty("type", out var ty) && ty.ValueKind == JsonValueKind.String ? ty.GetString() : null;
				if (!time.HasValue || !height.HasValue || (type != "H" && type != "L")) continue;
				predictions.Events.Add(new MarineTideEvent { TimeUtc = time.Value, HeightM = Math.Round(height.Value, 2), High = type == "H" });
			}
			predictions.Events = predictions.Events.OrderBy(e => e.TimeUtc).ToList();
			return predictions;
		}

		public static MarineWaterTemperature ParseCoopsWaterTemperature(string json, string stationId)
		{
			var temperature = new MarineWaterTemperature { StationId = stationId };
			if (string.IsNullOrWhiteSpace(json)) return temperature;
			using var doc = JsonDocument.Parse(json);
			if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.TryGetProperty("error", out _)
				|| !doc.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array)
				return temperature;

			temperature.Found = true;
			foreach (var item in items.EnumerateArray())
			{
				var time = CoopsTime(item);
				if (!time.HasValue || !item.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.String
					|| !decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) continue;
				if (!temperature.ObservedOnUtc.HasValue || time.Value > temperature.ObservedOnUtc.Value)
				{
					temperature.ObservedOnUtc = time.Value;
					temperature.TemperatureC = value;
				}
			}
			return temperature;
		}

		private static DateTime? CoopsTime(JsonElement item) =>
			item.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String
			&& DateTime.TryParseExact(t.GetString(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
				? DateTime.SpecifyKind(time, DateTimeKind.Utc) : (DateTime?)null;

		/// <summary>NDBC active stations reporting meteorological/wave data, with an id of the accepted shape.</summary>
		public static List<MarineStation> ParseNdbcStations(string xml)
		{
			var stations = new List<MarineStation>();
			if (string.IsNullOrWhiteSpace(xml)) return stations;
			var doc = XDocument.Parse(xml);
			foreach (var element in doc.Descendants("station"))
			{
				var id = MarineSourceFormat.Normalize((string)element.Attribute("id"));
				if (!MarineSourceFormat.IsBuoy(id) || !string.Equals((string)element.Attribute("met"), "y", StringComparison.OrdinalIgnoreCase)) continue;
				var type = (string)element.Attribute("type");
				if (string.Equals(type, "dart", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "tao", StringComparison.OrdinalIgnoreCase)) continue;
				if (!double.TryParse((string)element.Attribute("lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
					|| !double.TryParse((string)element.Attribute("lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
				stations.Add(new MarineStation { Id = id, Name = (string)element.Attribute("name"), Latitude = lat, Longitude = lon });
			}
			return stations;
		}

		public static List<MarineStation> ParseCoopsStations(string json)
		{
			var stations = new List<MarineStation>();
			if (string.IsNullOrWhiteSpace(json)) return stations;
			using var doc = JsonDocument.Parse(json);
			if (!doc.RootElement.TryGetProperty("stations", out var items) || items.ValueKind != JsonValueKind.Array) return stations;
			foreach (var item in items.EnumerateArray())
			{
				var id = item.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
				if (!MarineSourceFormat.IsTideStation(id)) continue;
				if (!item.TryGetProperty("lat", out var la) || la.ValueKind != JsonValueKind.Number || !item.TryGetProperty("lng", out var lo) || lo.ValueKind != JsonValueKind.Number) continue;
				var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
				var state = item.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
				stations.Add(new MarineStation { Id = id, Name = string.IsNullOrWhiteSpace(state) ? name : name + ", " + state, Latitude = la.GetDouble(), Longitude = lo.GetDouble() });
			}
			return stations;
		}

		private static readonly Regex UgcStart = new Regex(@"^[A-Z]{2}[CZ][0-9]{3}[0-9A-Z>\-]*-$", RegexOptions.CultureInvariant);
		private static readonly Regex UgcContinuation = new Regex(@"^[0-9A-Z>\-]+-$", RegexOptions.CultureInvariant);
		/// <summary>The terminal DDHHMM- token that closes a UGC block (zone tokens are three digits, never six).</summary>
		private static readonly Regex UgcExpiry = new Regex(@"(?:^|-)(?<d>[0-9]{2})(?<h>[0-9]{2})(?<m>[0-9]{2})-$", RegexOptions.CultureInvariant);
		private static readonly Regex IssuedLine = new Regex(@"^[0-9]{3,4} (AM|PM) [A-Z]{3,4} [A-Za-z]{3} [A-Za-z]{3} [0-9]{1,2} [0-9]{4}$", RegexOptions.CultureInvariant);
		private static readonly Regex Headline = new Regex(@"^\.\.\.(?<text>.+?)\.\.\.$", RegexOptions.CultureInvariant);
		private static readonly Regex PeriodLine = new Regex(@"^\.(?<name>[A-Z][A-Z0-9 /'&-]*?)\.\.\.(?<rest>.*)$", RegexOptions.CultureInvariant);
		private static readonly Regex ItemLine = new Regex(@"^(?<label>[A-Za-z][A-Za-z0-9 /()'&,+-]*?)\**\.{2,}\s*(?<value>.*)$", RegexOptions.CultureInvariant);
		private static readonly Regex DotLeader = new Regex(@"\s*\.{3,}\s*", RegexOptions.CultureInvariant);

		/// <summary>
		/// Splits a surf zone forecast into its segments (UGC line, area names, headline, periods of labelled lines). Labels and values stay
		/// in the office's own words; continuation lines join the previous value (a new line after a full stop, else a space). Footnotes
		/// after "&amp;&amp;" are dropped.
		/// </summary>
		public static MarineSurfForecastProduct ParseSurfZoneForecast(string productText, string office, DateTime? issuedOnUtc)
		{
			var product = new MarineSurfForecastProduct { Office = office, Found = true, IssuedOnUtc = issuedOnUtc };
			if (string.IsNullOrWhiteSpace(productText)) return product;

			var lines = productText.Replace("\r", string.Empty).Split('\n');
			var i = 0;
			while (i < lines.Length)
			{
				var line = lines[i].TrimEnd();
				if (!UgcStart.IsMatch(line)) { i++; continue; }

				// A wrapped UGC block runs to its DDHHMM- expiration; a continuation line may start with a full zone id (WAZ021-031100-).
				var ugc = new StringBuilder(line);
				i++;
				while (!UgcExpiry.IsMatch(ugc.ToString()) && i < lines.Length && UgcContinuation.IsMatch(lines[i].TrimEnd()) && !lines[i].TrimEnd().Contains(' '))
				{
					ugc.Append(lines[i].TrimEnd());
					i++;
				}

				var segment = new MarineSurfSegment { Zones = ExpandUgc(ugc.ToString()), ExpiresOnUtc = UgcExpiration(ugc.ToString(), issuedOnUtc) };
				var areas = new List<string>();
				while (i < lines.Length && !IssuedLine.IsMatch(lines[i].Trim()) && lines[i].Trim() != "$$" && !lines[i].StartsWith(".", StringComparison.Ordinal))
				{
					var area = lines[i].Trim();
					if (area.EndsWith("-", StringComparison.Ordinal))
						areas.AddRange(area.Split('-').Select(a => a.Trim()).Where(a => a.Length > 0));
					i++;
				}
				segment.AreaName = string.Join(", ", areas);

				MarineSurfPeriod period = null;
				MarineSurfItem item = null;
				var inFootnotes = false;
				for (; i < lines.Length; i++)
				{
					var raw = lines[i].TrimEnd();
					var trimmed = raw.Trim();
					if (trimmed == "$$") { i++; break; }
					if (inFootnotes) continue;
					if (trimmed == "&&") { inFootnotes = true; continue; }
					if (trimmed.Length == 0) { item = null; continue; }
					if (IssuedLine.IsMatch(trimmed)) continue;

					var headline = Headline.Match(trimmed);
					if (period == null && headline.Success && raw[0] == '.')
					{
						if (segment.Headline == null) segment.Headline = headline.Groups["text"].Value.Trim();
						continue;
					}

					var periodMatch = PeriodLine.Match(raw);
					if (periodMatch.Success && !raw.StartsWith("...", StringComparison.Ordinal))
					{
						period = new MarineSurfPeriod { Name = periodMatch.Groups["name"].Value.Trim() };
						segment.Periods.Add(period);
						var rest = periodMatch.Groups["rest"].Value.Trim();
						item = null;
						if (rest.Length > 0)
						{
							item = new MarineSurfItem { Label = string.Empty, Value = rest };
							period.Items.Add(item);
						}
						continue;
					}
					if (period == null) continue;

					var itemMatch = char.IsWhiteSpace(raw[0]) ? Match.Empty : ItemLine.Match(raw);
					if (itemMatch.Success)
					{
						item = new MarineSurfItem { Label = itemMatch.Groups["label"].Value.Trim(), Value = CleanValue(itemMatch.Groups["value"].Value) };
						period.Items.Add(item);
						continue;
					}

					var continuation = CleanValue(DotLeader.Replace(trimmed, ": "));
					if (item == null)
					{
						item = new MarineSurfItem { Label = string.Empty, Value = continuation };
						period.Items.Add(item);
					}
					else if (string.IsNullOrEmpty(item.Value))
						item.Value = continuation;
					else
						item.Value += (EndsSentence(item.Value) ? "\n" : " ") + continuation;
				}

				foreach (var p in segment.Periods)
					foreach (var it in p.Items)
						it.Value = TrimFinalStop(it.Value);
				if (segment.Zones.Count > 0)
					product.Segments.Add(segment);
			}

			return product;
		}

		private static string CleanValue(string value) => value?.Trim() ?? string.Empty;

		/// <summary>The raw value keeps its full stops while lines are joined (they mark where a new line starts); the final one goes.</summary>
		private static bool EndsSentence(string value) => value.EndsWith(".", StringComparison.Ordinal);

		private static string TrimFinalStop(string value)
		{
			if (string.IsNullOrEmpty(value)) return value;
			var lines = value.Split('\n').Select(l => l.TrimEnd()).Select(l => l.EndsWith(".", StringComparison.Ordinal) && !l.EndsWith("..", StringComparison.Ordinal) ? l.Substring(0, l.Length - 1) : l);
			return string.Join("\n", lines);
		}

		/// <summary>
		/// The UTC expiration of a UGC block from its DDHHMM- token: the day is in the month of issue, or the next month when it is
		/// earlier than the day of issue. Null without an issue time or a readable token.
		/// </summary>
		public static DateTime? UgcExpiration(string ugc, DateTime? issuedOnUtc)
		{
			if (!issuedOnUtc.HasValue || string.IsNullOrWhiteSpace(ugc)) return null;
			var match = UgcExpiry.Match(ugc.Replace("\n", string.Empty).Replace(" ", string.Empty));
			if (!match.Success
				|| !int.TryParse(match.Groups["d"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var day)
				|| !int.TryParse(match.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var hour)
				|| !int.TryParse(match.Groups["m"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minute)
				|| day < 1 || hour > 23 || minute > 59)
				return null;

			var issued = issuedOnUtc.Value;
			var month = new DateTime(issued.Year, issued.Month, 1, 0, 0, 0, DateTimeKind.Utc);
			if (day < issued.Day) month = month.AddMonths(1);
			if (day > DateTime.DaysInMonth(month.Year, month.Month)) return null;
			return new DateTime(month.Year, month.Month, day, hour, minute, 0, DateTimeKind.Utc);
		}

		/// <summary>Expands a UGC string ("CAZ040>043-087-CAC037-040000-") to its codes (CAZ040, CAZ041, CAZ042, CAZ043, CAZ087, CAC037).</summary>
		public static List<string> ExpandUgc(string ugc)
		{
			var codes = new List<string>();
			if (string.IsNullOrWhiteSpace(ugc)) return codes;
			string prefix = null;
			foreach (var token in ugc.Replace("\n", string.Empty).Replace(" ", string.Empty).Split('-'))
			{
				if (token.Length == 0) continue;
				var full = Regex.Match(token, @"^(?<p>[A-Z]{2}[CZ])(?<a>[0-9]{3})(>(?<b>[0-9]{3}))?$", RegexOptions.CultureInvariant);
				Match part = full.Success ? full : Regex.Match(token, @"^(?<a>[0-9]{3})(>(?<b>[0-9]{3}))?$", RegexOptions.CultureInvariant);
				if (full.Success) prefix = full.Groups["p"].Value;
				if (!part.Success || prefix == null) continue;
				var from = int.Parse(part.Groups["a"].Value, CultureInfo.InvariantCulture);
				var to = part.Groups["b"].Success ? int.Parse(part.Groups["b"].Value, CultureInfo.InvariantCulture) : from;
				if (to < from || to - from > 200) to = from;
				for (var n = from; n <= to; n++)
				{
					var code = prefix + n.ToString("000", CultureInfo.InvariantCulture);
					if (!codes.Contains(code)) codes.Add(code);
				}
			}
			return codes;
		}

		#endregion
	}
}
