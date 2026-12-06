using System;
using System.Collections.Generic;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <summary>Commander-ready current conditions, hourly forecast, and map overlays for an incident location.</summary>
	/// <remarks>
	/// Cached through ICacheProvider (NwsIncidentWeatherProvider), so every type here is a protobuf contract. The *Utc
	/// times are UTC-kinded when built and go straight out as JSON, so they use DataFormat.WellKnown: the default
	/// DateTime format reads back Unspecified on a cache hit, which drops the "Z".
	/// </remarks>
	[ProtoContract]
	public class IncidentWeather
	{
		[ProtoMember(1)]
		public decimal Latitude { get; set; }

		[ProtoMember(2)]
		public decimal Longitude { get; set; }

		[ProtoMember(3)]
		public string Source { get; set; }

		[ProtoMember(4)]
		public string Attribution { get; set; }

		[ProtoMember(5, DataFormat = DataFormat.WellKnown)]
		public DateTime GeneratedAtUtc { get; set; }

		[ProtoMember(6, DataFormat = DataFormat.WellKnown)]
		public DateTime? UpdatedAtUtc { get; set; }

		[ProtoMember(7, DataFormat = DataFormat.WellKnown)]
		public DateTime ExpiresAtUtc { get; set; }

		[ProtoMember(8)]
		public IncidentWeatherObservation Current { get; set; }

		[ProtoMember(9)]
		public List<IncidentWeatherForecastPeriod> HourlyForecast { get; set; } = new List<IncidentWeatherForecastPeriod>();

		[ProtoMember(10)]
		public List<IncidentWeatherOverlay> Overlays { get; set; } = new List<IncidentWeatherOverlay>();
	}

	[ProtoContract]
	public class IncidentWeatherObservation
	{
		[ProtoMember(1)]
		public string StationId { get; set; }

		[ProtoMember(2)]
		public string Description { get; set; }

		[ProtoMember(3, DataFormat = DataFormat.WellKnown)]
		public DateTime? ObservedAtUtc { get; set; }

		[ProtoMember(4)]
		public decimal? TemperatureCelsius { get; set; }

		[ProtoMember(5)]
		public decimal? RelativeHumidityPercent { get; set; }

		[ProtoMember(6)]
		public decimal? WindSpeedKph { get; set; }

		[ProtoMember(7)]
		public decimal? WindGustKph { get; set; }

		[ProtoMember(8)]
		public decimal? WindDirectionDegrees { get; set; }

		[ProtoMember(9)]
		public decimal? BarometricPressureHpa { get; set; }

		[ProtoMember(10)]
		public decimal? VisibilityMeters { get; set; }
	}

	[ProtoContract]
	public class IncidentWeatherForecastPeriod
	{
		[ProtoMember(1)]
		public int Number { get; set; }

		[ProtoMember(2)]
		public string Name { get; set; }

		[ProtoMember(3, DataFormat = DataFormat.WellKnown)]
		public DateTime StartsAtUtc { get; set; }

		[ProtoMember(4, DataFormat = DataFormat.WellKnown)]
		public DateTime EndsAtUtc { get; set; }

		[ProtoMember(5)]
		public bool IsDaytime { get; set; }

		[ProtoMember(6)]
		public decimal? TemperatureCelsius { get; set; }

		[ProtoMember(7)]
		public int? PrecipitationProbabilityPercent { get; set; }

		[ProtoMember(8)]
		public string WindSpeed { get; set; }

		[ProtoMember(9)]
		public string WindDirection { get; set; }

		[ProtoMember(10)]
		public string ShortForecast { get; set; }

		[ProtoMember(11)]
		public string DetailedForecast { get; set; }

		[ProtoMember(12)]
		public string IconUrl { get; set; }
	}

	/// <summary>Map-client overlay manifest. ArcGIS export templates use an EPSG:3857 bounding box.</summary>
	[ProtoContract]
	public class IncidentWeatherOverlay
	{
		[ProtoMember(1)]
		public string Id { get; set; }

		[ProtoMember(2)]
		public string Name { get; set; }

		[ProtoMember(3)]
		public string OverlayType { get; set; }

		[ProtoMember(4)]
		public string ServiceUrl { get; set; }

		[ProtoMember(5)]
		public string ExportUrlTemplate { get; set; }

		[ProtoMember(6)]
		public string LayerIds { get; set; }

		[ProtoMember(7)]
		public decimal DefaultOpacity { get; set; }

		[ProtoMember(8)]
		public int RefreshSeconds { get; set; }

		[ProtoMember(9)]
		public string Attribution { get; set; }
	}
}
