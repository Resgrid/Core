using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <summary>
	/// Marine data sources for one station group (lifeguard use case G5, M0436): the NOAA NDBC buoy for water temperature, waves and wind,
	/// the NOAA CO-OPS station for tide predictions (and water temperature when there is no buoy) and the NWS surf zone forecast segment
	/// (forecast office + zone) for rip current risk and surf. All three are optional. United States coverage only (NOAA). One row per
	/// station group; no foreign keys (UnlinkedDepartmentCleanup removes the rows).
	/// </summary>
	public class MarineConditionSource : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int MarineConditionSourceId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>The station group (DepartmentGroups) the sources are for: a beach, a pool, a harbor station.</summary>
		public int DepartmentGroupId { get; set; }

		/// <summary>NDBC station id (5 characters, e.g. 46025 or SMKF1); null = none.</summary>
		[MaxLength(MarineSourceFormat.BuoyMaxLength)]
		public string BuoyStationId { get; set; }

		/// <summary>CO-OPS station id (7 letters or digits, e.g. 9410840 or TWC0405); null = none.</summary>
		[MaxLength(MarineSourceFormat.TideStationLength)]
		public string TideStationId { get; set; }

		/// <summary>NWS forecast office (3 letters, e.g. LOX) that issues the surf zone forecast; null = none.</summary>
		[MaxLength(MarineSourceFormat.OfficeLength)]
		public string SurfForecastOffice { get; set; }

		/// <summary>NWS zone of the surf zone forecast segment (e.g. CAZ364); null = none.</summary>
		[MaxLength(MarineSourceFormat.ZoneLength)]
		public string SurfZoneId { get; set; }

		public DateTime UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		public bool IsEmpty => string.IsNullOrWhiteSpace(BuoyStationId) && string.IsNullOrWhiteSpace(TideStationId) && string.IsNullOrWhiteSpace(SurfZoneId);

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return MarineConditionSourceId; }
			set { MarineConditionSourceId = (int)value; }
		}

		[NotMapped]
		public string TableName => "MarineConditionSources";

		[NotMapped]
		public string IdName => "MarineConditionSourceId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsEmpty" };
	}

	/// <summary>Shapes of the NOAA identifiers a department may enter. Anything else is refused before a URL is built from it.</summary>
	public static class MarineSourceFormat
	{
		public const int BuoyMaxLength = 5;
		public const int TideStationLength = 7;
		public const int OfficeLength = 3;
		public const int ZoneLength = 6;

		private static readonly Regex Buoy = new Regex("^[A-Z0-9]{5}$", RegexOptions.CultureInvariant);
		/// <summary>Seven characters: reference stations are digits (9410840), subordinate tide prediction stations carry letters (TWC0405).</summary>
		private static readonly Regex Tide = new Regex("^[0-9A-Z]{7}$", RegexOptions.CultureInvariant);
		private static readonly Regex Office = new Regex("^[A-Z]{3}$", RegexOptions.CultureInvariant);
		private static readonly Regex Zone = new Regex("^[A-Z]{2}Z[0-9]{3}$", RegexOptions.CultureInvariant);

		/// <summary>Trimmed and upper-cased; null for blank.</summary>
		public static string Normalize(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

		public static bool IsBuoy(string value) => value != null && Buoy.IsMatch(value);
		public static bool IsTideStation(string value) => value != null && Tide.IsMatch(value);
		public static bool IsOffice(string value) => value != null && Office.IsMatch(value);
		public static bool IsZone(string value) => value != null && Zone.IsMatch(value);
	}

	/// <summary>
	/// The latest NDBC observation of a buoy or coastal station (newest value of each measurement within three hours of the newest row).
	/// Each measurement keeps the time of the row it came from: a newer row with "MM" can leave a measurement hours older than
	/// <see cref="ObservedOnUtc"/>, so freshness is decided per measurement.
	/// </summary>
	[ProtoContract]
	public class MarineBuoyObservation
	{
		[ProtoMember(1)] public string StationId { get; set; }
		/// <summary>False: NDBC has no realtime file for the station (wrong id, or retired).</summary>
		[ProtoMember(2)] public bool Found { get; set; }
		[ProtoMember(3, DataFormat = DataFormat.WellKnown)] public DateTime? ObservedOnUtc { get; set; }
		[ProtoMember(4)] public decimal? WaterTemperatureC { get; set; }
		[ProtoMember(5)] public decimal? AirTemperatureC { get; set; }
		/// <summary>Significant wave height offshore at the buoy (not surf height on the beach).</summary>
		[ProtoMember(6)] public decimal? WaveHeightM { get; set; }
		[ProtoMember(7)] public decimal? DominantWavePeriodS { get; set; }
		[ProtoMember(8)] public int? WaveDirectionDegrees { get; set; }
		[ProtoMember(9)] public decimal? WindSpeedMs { get; set; }
		[ProtoMember(10)] public decimal? WindGustMs { get; set; }
		[ProtoMember(11)] public int? WindDirectionDegrees { get; set; }
		[ProtoMember(12, DataFormat = DataFormat.WellKnown)] public DateTime? WavesObservedOnUtc { get; set; }
		/// <summary>The row time of <see cref="WaterTemperatureC"/>.</summary>
		[ProtoMember(13, DataFormat = DataFormat.WellKnown)] public DateTime? WaterTemperatureObservedOnUtc { get; set; }
		/// <summary>The row time of <see cref="AirTemperatureC"/>.</summary>
		[ProtoMember(14, DataFormat = DataFormat.WellKnown)] public DateTime? AirTemperatureObservedOnUtc { get; set; }
		/// <summary>The row time of <see cref="WindSpeedMs"/>.</summary>
		[ProtoMember(15, DataFormat = DataFormat.WellKnown)] public DateTime? WindObservedOnUtc { get; set; }
	}

	/// <summary>CO-OPS high and low tide predictions for a station (UTC, metres above MLLW).</summary>
	[ProtoContract]
	public class MarineTidePredictions
	{
		[ProtoMember(1)] public string StationId { get; set; }
		[ProtoMember(2)] public bool Found { get; set; }
		[ProtoMember(3)] public List<MarineTideEvent> Events { get; set; } = new List<MarineTideEvent>();
	}

	[ProtoContract]
	public class MarineTideEvent
	{
		[ProtoMember(1, DataFormat = DataFormat.WellKnown)] public DateTime TimeUtc { get; set; }
		/// <summary>Metres above mean lower low water.</summary>
		[ProtoMember(2)] public decimal HeightM { get; set; }
		[ProtoMember(3)] public bool High { get; set; }
	}

	/// <summary>The latest water temperature at a CO-OPS station (used when the beach has no buoy).</summary>
	[ProtoContract]
	public class MarineWaterTemperature
	{
		[ProtoMember(1)] public string StationId { get; set; }
		[ProtoMember(2)] public bool Found { get; set; }
		[ProtoMember(3, DataFormat = DataFormat.WellKnown)] public DateTime? ObservedOnUtc { get; set; }
		[ProtoMember(4)] public decimal? TemperatureC { get; set; }
	}

	/// <summary>An office's current surf zone forecast (NWS product SRF), split into its zone segments.</summary>
	[ProtoContract]
	public class MarineSurfForecastProduct
	{
		[ProtoMember(1)] public string Office { get; set; }
		/// <summary>False: the office has no surf zone forecast out (many offices issue it only in season).</summary>
		[ProtoMember(2)] public bool Found { get; set; }
		[ProtoMember(3, DataFormat = DataFormat.WellKnown)] public DateTime? IssuedOnUtc { get; set; }
		[ProtoMember(4)] public List<MarineSurfSegment> Segments { get; set; } = new List<MarineSurfSegment>();

		public MarineSurfSegment ForZone(string zoneId) =>
			string.IsNullOrWhiteSpace(zoneId) ? null : Segments.FirstOrDefault(s => s.Zones.Contains(zoneId, StringComparer.OrdinalIgnoreCase));
	}

	/// <summary>One segment of a surf zone forecast: the zones and area it covers, its headline and its periods (Today, Tonight, Friday...).</summary>
	[ProtoContract]
	public class MarineSurfSegment
	{
		[ProtoMember(1)] public List<string> Zones { get; set; } = new List<string>();
		/// <summary>The area names of the segment (e.g. "Malibu Coast, Los Angeles County Beaches").</summary>
		[ProtoMember(2)] public string AreaName { get; set; }
		/// <summary>The segment headline without dots (e.g. "HIGH RIP CURRENT RISK"); null when none.</summary>
		[ProtoMember(3)] public string Headline { get; set; }
		[ProtoMember(4)] public List<MarineSurfPeriod> Periods { get; set; } = new List<MarineSurfPeriod>();
		/// <summary>When the segment stops being valid (the UGC line's DDHHMM expiration, UTC); null when it could not be read.</summary>
		[ProtoMember(5, DataFormat = DataFormat.WellKnown)] public DateTime? ExpiresOnUtc { get; set; }
	}

	[ProtoContract]
	public class MarineSurfPeriod
	{
		/// <summary>The period as the office wrote it (e.g. "TODAY", "THIS AFTERNOON", "FRIDAY").</summary>
		[ProtoMember(1)] public string Name { get; set; }
		[ProtoMember(2)] public List<MarineSurfItem> Items { get; set; } = new List<MarineSurfItem>();

		/// <summary>low, moderate or high from the period's "Rip Current Risk" line; null when absent or worded otherwise.</summary>
		public string RipCurrentRisk => MarineRipCurrentRisk.Parse(Items.FirstOrDefault(i => i.Label != null && i.Label.StartsWith("Rip Current Risk", StringComparison.OrdinalIgnoreCase))?.Value);

		public string Value(string labelStart) => Items.FirstOrDefault(i => i.Label != null && i.Label.StartsWith(labelStart, StringComparison.OrdinalIgnoreCase))?.Value;
	}

	/// <summary>A labelled line of a period ("Surf Height" / "3 to 5 feet."), in the office's own words; multi-line values keep their line breaks.</summary>
	[ProtoContract]
	public class MarineSurfItem
	{
		[ProtoMember(1)] public string Label { get; set; }
		[ProtoMember(2)] public string Value { get; set; }
	}

	public static class MarineRipCurrentRisk
	{
		public const string Low = "low";
		public const string Moderate = "moderate";
		public const string High = "high";

		public static string Parse(string value)
		{
			if (string.IsNullOrWhiteSpace(value)) return null;
			var word = value.Trim().TrimEnd('.').Trim().Split(' ', '.', ',')[0].ToLowerInvariant();
			return word == Low || word == Moderate || word == High ? word : null;
		}
	}

	/// <summary>A NOAA station from the NDBC or CO-OPS station lists (for suggesting the nearest stations).</summary>
	[ProtoContract]
	public class MarineStation
	{
		[ProtoMember(1)] public string Id { get; set; }
		[ProtoMember(2)] public string Name { get; set; }
		[ProtoMember(3)] public double Latitude { get; set; }
		[ProtoMember(4)] public double Longitude { get; set; }
	}

	[ProtoContract]
	public class MarineStationList
	{
		[ProtoMember(1)] public List<MarineStation> Stations { get; set; } = new List<MarineStation>();
	}

	/// <summary>The NWS forecast office for a point, cached (a wrapper so a miss is never an empty cache entry).</summary>
	[ProtoContract]
	public class MarineForecastOffice
	{
		[ProtoMember(1)] public string Office { get; set; }
	}

	/// <summary>Why a source shows nothing: <see cref="NotFound"/> (NOAA does not know the id), <see cref="NoneIssued"/>,
	/// <see cref="ZoneNotInForecast"/>, <see cref="Stale"/> or <see cref="Unavailable"/> (NOAA did not answer).</summary>
	public static class MarineProblemCodes
	{
		public const string NotFound = "not-found";
		public const string NoneIssued = "none-issued";
		public const string ZoneNotInForecast = "zone-not-in-forecast";
		public const string Stale = "stale";
		public const string Unavailable = "unavailable";
	}

	public static class MarineSourceKinds
	{
		public const string Buoy = "buoy";
		public const string Tides = "tides";
		public const string Surf = "surf";
	}

	public sealed class MarineProblem
	{
		/// <summary><see cref="MarineSourceKinds"/>.</summary>
		public string Source { get; set; }
		/// <summary><see cref="MarineProblemCodes"/>.</summary>
		public string Code { get; set; }
	}

	/// <summary>Marine conditions for one station group, assembled from its sources (each source fetched on its own; one failing never hides the others).</summary>
	public sealed class MarineConditionsLocation
	{
		public int DepartmentGroupId { get; set; }
		public string Name { get; set; }
		public MarineConditionSource Source { get; set; }
		/// <summary>The buoy observation when found and not stale.</summary>
		public MarineBuoyObservation Buoy { get; set; }
		public decimal? WaterTemperatureC { get; set; }
		/// <summary><see cref="MarineSourceKinds.Buoy"/> or <see cref="MarineSourceKinds.Tides"/>: where the water temperature came from.</summary>
		public string WaterTemperatureSource { get; set; }
		public DateTime? WaterTemperatureObservedOnUtc { get; set; }
		/// <summary>The last tide before now and the next ones (up to four), UTC.</summary>
		public MarineTideEvent PreviousTide { get; set; }
		public List<MarineTideEvent> NextTides { get; set; } = new List<MarineTideEvent>();
		/// <summary>The segment of the surf zone forecast for the zone; null when none.</summary>
		public MarineSurfSegment Surf { get; set; }
		public DateTime? SurfIssuedOnUtc { get; set; }
		/// <summary>Rip current risk of the forecast's first period (<see cref="MarineRipCurrentRisk"/>); null when none.</summary>
		public string RipCurrentRisk { get; set; }
		public List<MarineProblem> Problems { get; set; } = new List<MarineProblem>();

		public bool HasProblem(string source) => Problems.Any(p => p.Source == source);
		public string Problem(string source) => Problems.FirstOrDefault(p => p.Source == source)?.Code;
	}

	/// <summary>A station group and its sources, for the sources screen.</summary>
	public sealed class MarineSourceSetup
	{
		public int DepartmentGroupId { get; set; }
		public string Name { get; set; }
		/// <summary>Whether the station has coordinates (needed for suggestions).</summary>
		public bool HasLocation { get; set; }
		public MarineConditionSource Source { get; set; }
	}

	public sealed class MarineSourceInput
	{
		public int DepartmentGroupId { get; set; }
		public string BuoyStationId { get; set; }
		public string TideStationId { get; set; }
		public string SurfForecastOffice { get; set; }
		public string SurfZoneId { get; set; }
	}

	public sealed class MarineStationSuggestion
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public double DistanceKm { get; set; }
	}

	public sealed class MarineSurfZoneOption
	{
		public string ZoneId { get; set; }
		public string AreaName { get; set; }
	}

	/// <summary>Nearest stations and the surf zone segments of the station's forecast office.</summary>
	public sealed class MarineSourceSuggestions
	{
		public int DepartmentGroupId { get; set; }
		public bool HasLocation { get; set; }
		public List<MarineStationSuggestion> Buoys { get; set; } = new List<MarineStationSuggestion>();
		public List<MarineStationSuggestion> TideStations { get; set; } = new List<MarineStationSuggestion>();
		public string Office { get; set; }
		/// <summary>False when the office has no surf zone forecast out right now (zones cannot be listed until it does).</summary>
		public bool SurfForecastFound { get; set; }
		public List<MarineSurfZoneOption> SurfZones { get; set; } = new List<MarineSurfZoneOption>();
		/// <summary>True when NOAA did not answer one of the lookups.</summary>
		public bool Incomplete { get; set; }
	}

	/// <summary>
	/// Values a daily log can start from: measured water and air temperature and a wind category from the wind speed. Never surf
	/// height (a buoy's offshore wave height is not the surf on the beach). The form fills blank fields only; staff check them.
	/// </summary>
	public sealed class MarineConditionsPrefill
	{
		public int DepartmentGroupId { get; set; }
		public decimal? WaterTemperatureC { get; set; }
		public string WaterTemperatureSource { get; set; }
		public decimal? AirTemperatureC { get; set; }
		public decimal? WindSpeedMs { get; set; }
		/// <summary><see cref="MarineWindCategories"/>; null when there is no wind reading.</summary>
		public string Wind { get; set; }
		public DateTime? ObservedOnUtc { get; set; }
		/// <summary>When <see cref="WaterTemperatureC"/> was measured (the buoy's or the tide station's time).</summary>
		public DateTime? WaterTemperatureObservedOnUtc { get; set; }
		public DateTime? AirTemperatureObservedOnUtc { get; set; }
		public DateTime? WindObservedOnUtc { get; set; }
		public string BuoyStationId { get; set; }
		public string TideStationId { get; set; }
		public bool IsEmpty => !WaterTemperatureC.HasValue && !AirTemperatureC.HasValue && Wind == null;
	}

	/// <summary>The daily log's wind options (option keys) from a wind speed: Beaufort 0-1 calm, 2-3 light, 4-5 moderate, 6 and up strong.</summary>
	public static class MarineWindCategories
	{
		public const string Calm = "calm";
		public const string Light = "light";
		public const string Moderate = "moderate";
		public const string Strong = "strong";

		public static string For(decimal? speedMs)
		{
			if (!speedMs.HasValue || speedMs.Value < 0) return null;
			if (speedMs.Value < 1.6m) return Calm;
			if (speedMs.Value < 5.5m) return Light;
			if (speedMs.Value < 10.8m) return Moderate;
			return Strong;
		}
	}

	/// <summary>Record fields a marine prefill fills, by key (the lifeguard daily log's conditions; any definition may use the same keys).</summary>
	public static class MarineFieldKeys
	{
		public const string WaterTemperature = "water_temperature";
		public const string AirTemperature = "air_temperature";
		public const string Wind = "wind";
		public static readonly IReadOnlyList<string> All = Array.AsReadOnly(new[] { WaterTemperature, AirTemperature, Wind });

		/// <summary>Whether a schema has a field a marine prefill can fill (a standard field of a non-repeating section).</summary>
		public static bool Applies(RecordDefinitionSchema schema) =>
			schema?.Sections != null && schema.Sections.Where(s => !s.Repeating).SelectMany(s => s.Fields).Any(f => f.Classification == RmsFieldClassification.Standard && All.Contains(f.Key));

		/// <summary>
		/// The values a prefill gives a schema's marine fields: temperatures (Quantity, temperature family) in the field's default unit,
		/// the wind option whose key is the category. Fields of repeating sections and restricted fields are never filled.
		/// </summary>
		public static List<MarineFieldValue> Values(RecordDefinitionSchema schema, MarineConditionsPrefill prefill)
		{
			var values = new List<MarineFieldValue>();
			if (schema?.Sections == null || prefill == null) return values;
			foreach (var section in schema.Sections.Where(s => !s.Repeating))
			{
				foreach (var field in section.Fields.Where(f => f.Classification == RmsFieldClassification.Standard))
				{
					if (field.Key == WaterTemperature && prefill.WaterTemperatureC.HasValue && IsTemperature(field))
						values.Add(Temperature(section, field, prefill.WaterTemperatureC.Value, prefill.WaterTemperatureSource == MarineSourceKinds.Tides ? "noaa.coops" : "noaa.ndbc",
							prefill.WaterTemperatureSource == MarineSourceKinds.Tides ? prefill.TideStationId : prefill.BuoyStationId, prefill.WaterTemperatureObservedOnUtc));
					else if (field.Key == AirTemperature && prefill.AirTemperatureC.HasValue && IsTemperature(field))
						values.Add(Temperature(section, field, prefill.AirTemperatureC.Value, "noaa.ndbc", prefill.BuoyStationId, prefill.AirTemperatureObservedOnUtc));
					else if (field.Key == Wind && prefill.Wind != null && field.Type == RmsFieldType.SingleSelect && field.Options.Any(o => string.Equals(o.Key, prefill.Wind, StringComparison.OrdinalIgnoreCase)))
						values.Add(new MarineFieldValue { SectionKey = section.Key, FieldKey = field.Key, Value = field.Options.First(o => string.Equals(o.Key, prefill.Wind, StringComparison.OrdinalIgnoreCase)).Key, Source = "noaa.ndbc", SourceId = prefill.BuoyStationId, ObservedOnUtc = prefill.WindObservedOnUtc });
				}
			}
			return values;
		}

		private static bool IsTemperature(RecordFieldSchema field) =>
			field.Type == RmsFieldType.Quantity && string.Equals(field.UnitFamily, "temperature", StringComparison.OrdinalIgnoreCase);

		private static MarineFieldValue Temperature(RecordSectionSchema section, RecordFieldSchema field, decimal celsius, string source, string sourceId, DateTime? observedOnUtc)
		{
			var fahrenheit = string.Equals(field.DefaultUnit, "F", StringComparison.Ordinal);
			var value = fahrenheit ? Math.Round(celsius * 9m / 5m + 32m, 1, MidpointRounding.AwayFromZero) : Math.Round(celsius, 1, MidpointRounding.AwayFromZero);
			return new MarineFieldValue
			{
				SectionKey = section.Key, FieldKey = field.Key, Value = value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
				UnitCode = fahrenheit ? "F" : "C", Source = source, SourceId = sourceId, ObservedOnUtc = observedOnUtc
			};
		}
	}

	/// <summary>One prefilled field value (invariant culture), with where it came from.</summary>
	public sealed class MarineFieldValue
	{
		public string SectionKey { get; set; }
		public string FieldKey { get; set; }
		public string Value { get; set; }
		/// <summary>C or F for temperatures; null for the wind option.</summary>
		public string UnitCode { get; set; }
		/// <summary>noaa.ndbc or noaa.coops.</summary>
		public string Source { get; set; }
		public string SourceId { get; set; }
		/// <summary>When this value was measured at its source; null when the prefill did not say.</summary>
		public DateTime? ObservedOnUtc { get; set; }
	}

	/// <summary>A refused sources change (wrong id shape, unknown station group); the message is safe to show.</summary>
	public sealed class MarineConditionsException : Exception
	{
		public MarineConditionsException(string code, string message) : base(message) { Code = code; }
		public string Code { get; }
	}

	/// <summary>Unit helpers for showing metric readings with their U.S. customary equivalents.</summary>
	public static class MarineUnits
	{
		public static decimal Fahrenheit(decimal celsius) => Math.Round(celsius * 9m / 5m + 32m, 0, MidpointRounding.AwayFromZero);
		public static decimal Feet(decimal metres) => Math.Round(metres / 0.3048m, 1, MidpointRounding.AwayFromZero);
		public static decimal Knots(decimal metresPerSecond) => Math.Round(metresPerSecond * 1.943844m, 0, MidpointRounding.AwayFromZero);
		public static string Compass(int? degrees)
		{
			if (!degrees.HasValue) return null;
			string[] points = { "N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW" };
			return points[(int)Math.Round(((degrees.Value % 360) + 360) % 360 / 22.5, MidpointRounding.AwayFromZero) % 16];
		}
	}
}
