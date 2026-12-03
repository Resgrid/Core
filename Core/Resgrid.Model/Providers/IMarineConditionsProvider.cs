using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Providers
{
	/// <summary>
	/// NOAA marine data (lifeguard use case G5): NDBC buoy observations, CO-OPS tide predictions and water temperature, the NWS surf zone
	/// forecast and the station lists used to suggest the nearest stations. Answers are cached; a station or product NOAA does not have
	/// comes back with Found = false. A NOAA failure throws (HttpRequestException, TaskCanceledException, JsonException) and is not
	/// retried for a short back-off, so callers degrade the one source and keep the others.
	/// </summary>
	public interface IMarineConditionsProvider
	{
		Task<MarineBuoyObservation> GetBuoyObservationAsync(string stationId, CancellationToken cancellationToken = default);

		/// <summary>High and low tides from the start of yesterday (UTC) for four days.</summary>
		Task<MarineTidePredictions> GetTidePredictionsAsync(string stationId, CancellationToken cancellationToken = default);

		Task<MarineWaterTemperature> GetWaterTemperatureAsync(string stationId, CancellationToken cancellationToken = default);

		/// <summary>The office's most recent surf zone forecast; Found = false when it has none out (or the newest is more than 36 hours old).</summary>
		Task<MarineSurfForecastProduct> GetSurfForecastAsync(string office, CancellationToken cancellationToken = default);

		/// <summary>The NWS forecast office for a point; null outside NWS coverage.</summary>
		Task<string> GetForecastOfficeAsync(decimal latitude, decimal longitude, CancellationToken cancellationToken = default);

		/// <summary>NDBC stations that report meteorological or wave data.</summary>
		Task<List<MarineStation>> GetBuoyStationsAsync(CancellationToken cancellationToken = default);

		/// <summary>CO-OPS stations with tide predictions.</summary>
		Task<List<MarineStation>> GetTideStationsAsync(CancellationToken cancellationToken = default);
	}
}
